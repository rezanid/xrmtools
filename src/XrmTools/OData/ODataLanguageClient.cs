#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using StreamJsonRpc;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.Options;

[Export(typeof(ILanguageClient))]
[ContentType(ODataContentType.Name)]
internal sealed class ODataLanguageClient : ILanguageClient, ILanguageClientCustomMessage2
{
    private readonly object gate = new();
    private JsonRpc? rpc;
    private bool ready;
    private long selectionRevision;

    [Import] private IEnvironmentSelection Environments { get; set; } = null!;

    public string Name => "Xrm Tools OData";
    public IEnumerable<string> ConfigurationSections => [];
    public object? InitializationOptions => null;
    public IEnumerable<string> FilesToWatch => [];
    public bool ShowNotificationOnInitializeFailed => true;
    public object MiddleLayer => ODataCompletionMiddleLayer.Instance;
    public object? CustomMessageTarget => null;
    public event AsyncEventHandler<EventArgs>? StartAsync;
    // Visual Studio owns the connection and requests shutdown.
    public event AsyncEventHandler<EventArgs>? StopAsync { add { } remove { } }

    public Task OnLoadedAsync() => StartAsync?.InvokeAsync(this, EventArgs.Empty) ?? Task.CompletedTask;
    public Task AttachForCustomMessageAsync(JsonRpc connection)
    {
        lock (gate)
        {
            StopTrackingSelection();
            rpc = connection;
            connection.Disconnected += (_, _) =>
            {
                lock (gate)
                {
                    if (!ReferenceEquals(rpc, connection)) return;
                    StopTrackingSelection();
                    rpc = null;
                }
            };
        }
        return Task.CompletedTask;
    }

    public Task OnServerInitializedAsync()
    {
        JsonRpc connection;
        long revision;
        lock (gate)
        {
            if (rpc is null || ready) return Task.CompletedTask;
            connection = rpc;
            revision = selectionRevision;
            ready = true;
            DataverseEnvironmentProvider.EnvironmentChanged += EnvironmentChanged;
        }
        SendInitialSelectionAsync(connection, revision).Forget();
        return Task.CompletedTask;
    }

    private async Task SendInitialSelectionAsync(JsonRpc connection, long revision)
    {
        DataverseEnvironment? selected;
        try { selected = await Environments.GetSelectedEnvironmentAsync().ConfigureAwait(false); }
        catch (Exception exception)
        {
            Trace.WriteLine(exception.Message, Name);
            return;
        }

        Task update;
        lock (gate)
        {
            if (!ReferenceEquals(rpc, connection) || revision != selectionRevision) return;
            update = SendSelectionAsync(connection, selected);
        }
        await update.ConfigureAwait(false);
    }

    private void EnvironmentChanged(DataverseEnvironment selected)
    {
        lock (gate)
        {
            selectionRevision++;
            if (ready && rpc is { } connection)
                SendSelectionAsync(connection, selected).Forget();
        }
    }

    private async Task SendSelectionAsync(JsonRpc connection, DataverseEnvironment? selected)
    {
        try
        {
            var environment = selected?.IsValid == true ? selected : null;
            await connection.NotifyWithParameterObjectAsync("xrmtools/odata/setEnvironment", new
            {
                name = environment?.Name,
                organizationUrl = environment?.Url
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ConnectionLostException)
        {
            Trace.WriteLine(exception.Message, Name);
        }
    }

    private void StopTrackingSelection()
    {
        if (ready) DataverseEnvironmentProvider.EnvironmentChanged -= EnvironmentChanged;
        ready = false;
    }
    public Task<InitializationFailureContext> OnServerInitializeFailedAsync(ILanguageClientInitializationInfo state)
        => Task.FromResult(new InitializationFailureContext
        {
            FailureMessage = state.InitializationException?.Message ?? state.StatusMessage
        });

    public async Task<Connection> ActivateAsync(CancellationToken cancellationToken)
    {
        var options = await GeneralOptions.GetLiveInstanceAsync();
        await TaskScheduler.Default;
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(typeof(ODataLanguageClient).Assembly.Location)!;
        var server = Path.Combine(directory, "cli", "xrmtools.dll");
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (!File.Exists(server))
            throw new InvalidOperationException("The OData language server is missing from the Xrm Tools installation.");
        if (!File.Exists(dotnet))
            throw new InvalidOperationException("Install the .NET 11 runtime to use the Xrm Tools OData language server.");

        var settings = new ProcessStartInfo(dotnet, $"\"{server}\" odata lsp --stdio")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        CliBackendClient.ConfigureHostEnvironment(settings, options.Proxy);
        var process = Process.Start(settings) ?? throw new InvalidOperationException("Could not start the Xrm Tools OData language server.");
        var connection = new Connection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { } message)
                Trace.WriteLine(message, Name);
        };
        process.BeginErrorReadLine();
        process.Exited += (_, _) => process.Dispose();
        process.EnableRaisingEvents = true;
        return connection;
    }
}
