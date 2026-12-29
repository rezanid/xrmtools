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
using Microsoft.VisualStudio.Threading;
using XrmTools.Options;

/// <summary>The request/reply channel to the bundled backend. Tests substitute it; production uses <see cref="CliBackendClient"/>.</summary>
internal interface ICliBackend
{
    Task<JsonElement> CallAsync(string operation, object arguments, Func<JsonElement, Task>? onEvent, CancellationToken token);
}

[Export]
[Export(typeof(ICliBackend))]
internal sealed class CliBackendClient : ICliBackend, IDisposable
{
    /// <summary>The private protocol shared with the bundled backend. Both ship in the same VSIX.</summary>
    internal const int ProtocolVersion = 2;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private readonly object lifecycle = new();
    private Session? session;
    private CliBackendException? incompatible;
    private bool disposed;

    public Task<JsonElement> CallAsync(string operation, object arguments, CancellationToken token) =>
        CallAsync(operation, arguments, null, token);

    public async Task<JsonElement> CallAsync(string operation, object arguments, Func<JsonElement, Task>? onEvent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var active = await GetSessionAsync(token).ConfigureAwait(false);
        try { await active.Ready.WithCancellation(token).ConfigureAwait(false); }
        catch (CliBackendException error) when (error.Code == "protocolMismatch")
        {
            // A mismatched installation stays mismatched. Do not relaunch the backend for every caller.
            lock (lifecycle)
            {
                incompatible = error;
                if (ReferenceEquals(session, active))
                {
                    session = null;
                    active.Dispose();
                }
            }
            throw;
        }
        return await active.CallAsync(operation, arguments, onEvent, token).ConfigureAwait(false);
    }

    internal static Exception GetOperationError(JsonElement reply, CancellationToken token)
    {
        var code = reply.GetProperty("code").GetString();
        if (code == "cancelled")
            return new OperationCanceledException("The Dataverse operation was cancelled.", token);
        var message = reply.GetProperty("message").GetString();
        CliBackendException error = code == "missingCredential" && reply.TryGetProperty("credentialReference", out var reference)
            ? new CliCredentialException(reply.GetProperty("environment").GetString(), reference.GetProperty("source").GetInt32(),
                reference.GetProperty("name").GetString(), message)
            : new CliBackendException(code, message);
        error.Outcome = reply.TryGetProperty("outcome", out var outcome) ? outcome.GetString() : null;
        error.HttpStatus = reply.TryGetProperty("httpStatus", out var status) ? status.GetInt32() : null;
        error.CorrelationId = reply.TryGetProperty("correlationId", out var correlation) ? correlation.GetGuid() : null;
        error.Reason = reply.TryGetProperty("reason", out var reason) ? reason.GetString() : null;
        error.Account = reply.TryGetProperty("account", out var account) ? account.GetString() : null;
        return error;
    }

    internal static CliBackendException ProtocolMismatch() => new("protocolMismatch",
        "Visual Studio and the bundled Xrm Tools CLI use different backend protocol versions. Reinstall or update Xrm Tools, then restart Visual Studio.");

    private async Task<Session> GetSessionAsync(CancellationToken token)
    {
        lock (lifecycle)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(CliBackendClient));
            if (incompatible is not null)
                throw new CliBackendException(incompatible.Code, incompatible.Message);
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
            if (incompatible is not null)
                throw new CliBackendException(incompatible.Code, incompatible.Message);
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
            Ready = HandshakeAsync();
        }

        /// <summary>Completes once the backend confirms the protocol. Every other request waits for it.</summary>
        public Task Ready { get; }

        public bool IsRunning => !stopped && !process.HasExited;

        private async Task HandshakeAsync()
        {
            using var timeout = new CancellationTokenSource(HandshakeTimeout);
            JsonElement reply;
            try { reply = await CallAsync("hello", new { version = ProtocolVersion }, null, timeout.Token).ConfigureAwait(false); }
            catch (CliBackendException error) when (error.Code == "protocolMismatch") { throw ProtocolMismatch(); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Dispose();
                throw new CliBackendException("backendUnavailable", "The Dataverse CLI backend did not start in time. Check the Xrm Tools output for details.");
            }
            // An older backend ignores the requested version and reports its own.
            if (!reply.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                version.GetInt32() != ProtocolVersion)
                throw ProtocolMismatch();
        }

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
    /// <summary><c>notDispatched</c>, <c>responded</c> or <c>unknown</c> when the backend reported the Dataverse outcome.</summary>
    public string? Outcome { get; internal set; }
    public int? HttpStatus { get; internal set; }
    public Guid? CorrelationId { get; internal set; }
    /// <summary>On <c>signInRequired</c>: why interaction is needed, for example <c>noSession</c> or <c>additionalAction</c>.</summary>
    public string? Reason { get; internal set; }
    /// <summary>On <c>signInRequired</c>: the cached account's display name, when the backend knows it.</summary>
    public string? Account { get; internal set; }
    /// <summary>Set once request content started streaming. Such a request cannot be sent again.</summary>
    public bool InputConsumed { get; internal set; }
    /// <summary>True only when no Dataverse request was sent and the request can be rebuilt unchanged.</summary>
    public bool IsReplayable => Outcome == "notDispatched" && !InputConsumed;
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
