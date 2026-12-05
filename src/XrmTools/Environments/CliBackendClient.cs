#nullable enable
namespace XrmTools.Environments;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Options;

[Export]
internal sealed class CliBackendClient : IDisposable
{
    private readonly object lifecycle = new();
    private Session? session;
    private bool disposed;

    public Task<JsonElement> CallAsync(string operation, object arguments, CancellationToken token) =>
        CallAsync(operation, arguments, null, token);

    public async Task<JsonElement> CallAsync(string operation, object arguments, Func<JsonElement, Task>? onEvent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var active = await GetSessionAsync(token).ConfigureAwait(false);
        return await active.CallAsync(operation, arguments, onEvent, token).ConfigureAwait(false);
    }

    internal static Exception GetOperationError(JsonElement reply, CancellationToken token)
    {
        var code = reply.GetProperty("code").GetString();
        if (code == "cancelled")
            return new OperationCanceledException("The Dataverse operation was cancelled.", token);
        var message = reply.GetProperty("message").GetString();
        if (code == "missingCredential" && reply.TryGetProperty("credentialReference", out var reference))
            return new CliCredentialException(reply.GetProperty("environment").GetString(), reference.GetProperty("source").GetInt32(),
                reference.GetProperty("name").GetString(), message);
        return new CliBackendException(code, message);
    }

    private async Task<Session> GetSessionAsync(CancellationToken token)
    {
        lock (lifecycle)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(CliBackendClient));
            if (session?.IsRunning == true)
                return session;
        }
        var options = await GeneralOptions.GetLiveInstanceAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return GetOrStartSession(options.Proxy);
    }

    private Session GetOrStartSession(string? proxy)
    {
        lock (lifecycle)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(CliBackendClient));
            if (session?.IsRunning != true)
            {
                session?.Dispose();
                session = new Session(Start(proxy));
            }
            return session;
        }
    }

    private static Process Start(string? proxy)
    {
        var settings = CreateBundledStartInfo("backend serve");
        settings.StandardOutputEncoding = Encoding.UTF8;
        settings.StandardErrorEncoding = Encoding.UTF8;
        ConfigureHostEnvironment(settings, proxy);
        return Process.Start(settings) ?? throw new CliBackendException("backendUnavailable", "Could not start the Dataverse CLI backend.");
    }

    internal static ProcessStartInfo CreateBundledStartInfo(string arguments)
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        var runtime = architecture switch
        {
            Architecture.X64 => "win-x64",
            Architecture.Arm64 => "win-arm64",
            _ => throw new CliBackendException("backendUnavailable", $"The Xrm Tools CLI is unavailable for Visual Studio running as {architecture}."),
        };
        var directory = Path.GetDirectoryName(typeof(CliBackendClient).Assembly.Location)!;
        var cliDirectory = Path.Combine(directory, "cli", runtime);
        var host = Path.Combine(cliDirectory, "dotnet", "dotnet.exe");
        var assembly = Path.Combine(cliDirectory, "xrmtools.dll");
        if (!File.Exists(host) || !File.Exists(assembly))
            throw new CliBackendException("backendUnavailable", $"The {runtime} CLI or its bundled .NET runtime is missing. Reinstall Xrm Tools.");

        return new ProcessStartInfo(host, $"\"{assembly}\" {arguments}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
    }

    internal static void ConfigureHostEnvironment(ProcessStartInfo settings, string? proxy)
    {
        settings.EnvironmentVariables.Remove("XRMTOOLS_CLIENT_ID");
        settings.EnvironmentVariables.Remove("XRMTOOLS_TENANT_ID");
        settings.EnvironmentVariables["XRMTOOLS_VS_HOST"] = "1";
        if (!string.IsNullOrWhiteSpace(proxy))
            settings.EnvironmentVariables["XRMTOOLS_VS_PROXY"] = proxy;
        else
            settings.EnvironmentVariables.Remove("XRMTOOLS_VS_PROXY");
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            disposed = true;
            session?.Dispose();
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly Process process;
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private readonly ConcurrentDictionary<Guid, PendingCall> pending = new();
        private volatile bool stopped;

        public Session(Process process)
        {
            this.process = process;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            _ = ReadAsync();
        }

        public bool IsRunning => !stopped && !process.HasExited;

        public async Task<JsonElement> CallAsync(string operation, object arguments, Func<JsonElement, Task>? onEvent, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var id = Guid.NewGuid();
            var call = new PendingCall();
            pending.TryAdd(id, call);
            try
            {
                var request = JsonSerializer.SerializeToElement(arguments);
                var fields = new Dictionary<string, object> { ["id"] = id, ["operation"] = operation };
                foreach (var property in request.EnumerateObject())
                    fields.Add(property.Name, property.Value);
                await WriteAsync(JsonSerializer.Serialize(fields), token).ConfigureAwait(false);
                using var registration = token.Register(() => { _ = CancelAsync(id); });
                while (true)
                {
                    var reply = await call.TakeAsync(token).ConfigureAwait(false);
                    switch (reply.GetProperty("kind").GetString())
                    {
                        case "complete":
                            return reply;
                        case "error":
                            throw GetOperationError(reply, token);
                        default:
                            if (onEvent is not null)
                                await onEvent(reply).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch
            {
                if (!token.IsCancellationRequested)
                    _ = CancelAsync(id);
                throw;
            }
            finally
            {
                pending.TryRemove(id, out _);
            }
        }

        private async Task WriteAsync(string line, CancellationToken token)
        {
            await writeLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (stopped)
                    throw Disconnected();
                // Once a line starts, finish it before writing another request.
                await process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            finally { writeLock.Release(); }
        }

        private async Task CancelAsync(Guid id)
        {
            try { await WriteAsync(JsonSerializer.Serialize(new { id, operation = "cancel" }), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }

        private async Task ReadAsync()
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    using var document = JsonDocument.Parse(line);
                    var message = document.RootElement;
                    var id = message.GetProperty("id").GetGuid();
                    if (pending.TryGetValue(id, out var call))
                        call.Add(message.Clone());
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or FormatException or KeyNotFoundException)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception stopError) when (stopError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            finally
            {
                stopped = true;
                foreach (var call in pending.Values)
                    call.Fail();
            }
        }

        public void Dispose()
        {
            stopped = true;
            foreach (var call in pending.Values)
                call.Fail();
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }

        private static CliBackendException Disconnected() =>
            new("backendUnavailable", "The Dataverse CLI backend exited before replying. Check the Xrm Tools output for details.");

        private sealed class PendingCall
        {
            private readonly ConcurrentQueue<JsonElement> messages = new();
            private readonly SemaphoreSlim available = new(0);
            private volatile bool failed;

            public void Add(JsonElement reply)
            {
                messages.Enqueue(reply);
                available.Release();
            }

            public void Fail()
            {
                failed = true;
                available.Release();
            }

            public async Task<JsonElement> TakeAsync(CancellationToken token)
            {
                await available.WaitAsync(token).ConfigureAwait(false);
                if (messages.TryDequeue(out var reply))
                    return reply;
                if (failed)
                    throw Disconnected();
                throw new InvalidOperationException("The Dataverse CLI backend returned an invalid response.");
            }
        }
    }
}

internal class CliBackendException(string? code, string? message)
    : InvalidOperationException(message ?? "The Dataverse CLI backend could not complete the operation.")
{
    public string? Code { get; } = code;
}

internal sealed class CliCredentialException(string? environment, int source, string? referenceName, string? message)
    : CliBackendException("missingCredential", source switch
    {
        1 => $"Environment '{environment}' needs the '{referenceName}' environment variable. Set it and try again.",
        2 => $"Environment '{environment}' needs the '{referenceName}' Windows Credential Manager entry. Set it up and try again.",
        _ => $"{environment}: {message}"
    })
{
    public string? EnvironmentName { get; } = environment;
    public int CredentialSource { get; } = source;
    public string? ReferenceName { get; } = referenceName;
}
