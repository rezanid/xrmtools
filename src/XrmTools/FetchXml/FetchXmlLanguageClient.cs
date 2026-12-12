#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using StreamJsonRpc;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.CodeCompletion;
using XrmTools.Options;

internal static class FetchXmlLspContentType
{
    public const string Name = "XrmTools.FetchXmlLsp";

    [Export, Name(Name), BaseDefinition(CodeRemoteContentDefinition.CodeRemoteBaseTypeName)]
    internal static readonly ContentTypeDefinition Definition = null!;

    [Export, FileExtension(".fetch"), ContentType(Name)]
    internal static readonly FileExtensionToContentTypeDefinition FetchExtension = null!;

    [Export, FileExtension(".fetchxml"), ContentType(Name)]
    internal static readonly FileExtensionToContentTypeDefinition FetchXmlExtension = null!;
}

[Export(typeof(ILanguageClient))]
[Export(typeof(FetchXmlLanguageClient))]
[ContentType(FetchXmlLspContentType.Name)]
internal sealed class FetchXmlLanguageClient : ILanguageClient, ILanguageClientCustomMessage2
{
    private readonly object gate = new();
    private JsonRpc? rpc;
    private bool ready;
    private long selectionRevision;

    [Import] private IEnvironmentSelection Environments { get; set; } = null!;

    public string Name => "Xrm Tools FetchXML";
    public IEnumerable<string> ConfigurationSections => [];
    public object? InitializationOptions => null;
    public IEnumerable<string> FilesToWatch => [];
    public bool ShowNotificationOnInitializeFailed => true;
    public object MiddleLayer => DataverseCompletionMiddleLayer.Instance;
    public object? CustomMessageTarget => null;
    public event AsyncEventHandler<EventArgs>? StartAsync;
    // Visual Studio owns the connection and requests shutdown.
    public event AsyncEventHandler<EventArgs>? StopAsync { add { } remove { } }

    public Task OnLoadedAsync() => StartAsync?.InvokeAsync(this, EventArgs.Empty) ?? Task.CompletedTask;

    internal (JsonRpc Connection, long SelectionRevision)? ReadyConnection
    {
        get
        {
            lock (gate)
                return ready && rpc is { } connection ? (connection, selectionRevision) : null;
        }
    }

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
                    if (!ReferenceEquals(rpc, connection))
                        return;
                    StopTrackingSelection();
                    rpc = null;
                }
            };
        }
        return Task.CompletedTask;
    }

    public Task OnServerInitializedAsync()
    {
        lock (gate)
        {
            if (rpc is null || ready)
                return Task.CompletedTask;

            ready = true;
            DataverseEnvironmentProvider.EnvironmentChanged += EnvironmentChanged;
            SendInitialSelectionAsync(rpc, selectionRevision).Forget();
            return Task.CompletedTask;
        }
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
            if (!ReferenceEquals(rpc, connection) || revision != selectionRevision)
                return;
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
        var environment = selected?.IsValid == true ? selected : null;
        try
        {
            await connection.NotifyWithParameterObjectAsync("xrmtools/fetchxml/setEnvironment", new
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
        if (ready)
            DataverseEnvironmentProvider.EnvironmentChanged -= EnvironmentChanged;
        ready = false;
    }

    public Task<InitializationFailureContext?> OnServerInitializeFailedAsync(ILanguageClientInitializationInfo state)
        => Task.FromResult<InitializationFailureContext?>(new InitializationFailureContext
        {
            FailureMessage = state.InitializationException?.Message ?? state.StatusMessage
        });

    public async Task<Connection?> ActivateAsync(CancellationToken cancellationToken)
    {
        var options = await GeneralOptions.GetLiveInstanceAsync();
        await TaskScheduler.Default;
        cancellationToken.ThrowIfCancellationRequested();

        var settings = CliBackendClient.CreateBundledStartInfo("fetchxml lsp --stdio");
        CliBackendClient.ConfigureHostEnvironment(settings, options.Proxy);
        var process = Process.Start(settings)
            ?? throw new InvalidOperationException("Could not start the Xrm Tools FetchXML language server.");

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
