using Microsoft.VisualStudio.Threading;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using System.Text.Json;
using System.Text.Json.Serialization;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.FetchXml;

namespace XrmTools.Cli.FetchXml;

internal sealed partial class FetchXmlLanguageServer(JsonRpc rpc, SynchronizationContext dispatcher,
    ODataMetadataCache<ODataEnvironment, Dictionary<string, DataverseTableSuggestion>>? tables,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), DataverseTableMetadata>? tableDetails,
    ODataMetadataCache<(ODataEnvironment Environment, DataverseChoiceColumn Column, string MetadataType), DataverseChoiceOptions>? choices,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), IReadOnlyDictionary<string, string?>>? dateBehaviors,
    Func<string, AuthenticationRevision>? revisions = null)
{
    private readonly Dictionary<string, FetchXmlEditorDocument> documents = new(StringComparer.Ordinal);
    private readonly HashSet<Task> observedLoads = [];
    private readonly TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly EditorEnvironment selectedEnvironment = new(revisions);
    private bool identityRefresh;
    private ODataEnvironment? environment
    {
        get
        {
            var current = selectedEnvironment.Get(out bool changed);
            identityRefresh |= changed;
            return current;
        }
    }
    private bool initialized;
    private bool shutdown;

    internal static async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken,
        Func<ODataEnvironment, CancellationToken, Task<DataverseTableSuggestion[]>>? loadTables = null,
        Func<ODataEnvironment, string, CancellationToken, Task<DataverseTableMetadata>>? loadTable = null,
        Func<ODataEnvironment, DataverseChoiceColumn, string, CancellationToken, Task<DataverseChoiceOptions>>? loadChoices = null,
        Func<ODataEnvironment, string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<string, AuthenticationRevision>? revisions = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var dispatcher = new NonConcurrentSynchronizationContext(sticky: true);
        using var formatter = new LspFormatter
        {
            JsonSerializerOptions =
            {
                TypeInfoResolver = FetchXmlProtocolJson.Default,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }
        };
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(output, input, formatter)
        {
            SubType = "vscode-jsonrpc"
        })
        {
            SynchronizationContext = dispatcher
        };
        var server = new FetchXmlLanguageServer(rpc, dispatcher,
            loadTables is null ? null : new(async (environment, token) => (await loadTables(environment, token))
                .ToDictionary(table => table.Name, StringComparer.Ordinal), lifetime.Token),
            loadTable is null ? null : new((key, token) => loadTable(key.Environment, key.Table, token), lifetime.Token, capacity: 128),
            loadChoices is null ? null : new((key, token) => loadChoices(key.Environment, key.Column, key.MetadataType, token),
                lifetime.Token, capacity: 128),
            loadDateBehaviors is null ? null : new((key, token) => loadDateBehaviors(key.Environment, key.Table, token),
                lifetime.Token, capacity: 128), revisions);
        rpc.AddLocalRpcTarget(server);
        rpc.StartListening();
        var monitor = revisions is null ? Task.Delay(Timeout.Infinite, lifetime.Token)
            : EnvironmentRevisionMonitor.RunAsync(dispatcher, server.RefreshIdentityAsync, lifetime.Token);

        try
        {
            var completed = await Task.WhenAny(rpc.Completion, server.exit.Task, monitor).WaitAsync(cancellationToken);
            if (completed == monitor) await monitor;
            if (!server.exit.Task.IsCompletedSuccessfully)
                await rpc.Completion;
            else if (!await server.exit.Task)
                throw new ConnectionException("The FetchXML language server received exit before shutdown.");
        }
        finally
        {
            lifetime.Cancel();
            try { await monitor; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(JsonElement parameters = default)
    {
        if (initialized)
            throw new LocalRpcException("The language server is already initialized.") { ErrorCode = -32600 };

        initialized = true;
        return new(new("utf-16", new(true, 1), new(["<", ">", "/", " ", "'", "\"", "."]),
            FoldingRangeProvider: true, DocumentFormattingProvider: true, DocumentRangeFormattingProvider: true,
            HoverProvider: true), new("Xrm Tools FetchXML"));
    }

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        if (!initialized)
            throw new LocalRpcException("The language server is not initialized.") { ErrorCode = -32002 };
        if (shutdown)
            throw new LocalRpcException("The language server has already shut down.") { ErrorCode = -32600 };

        shutdown = true;
        documents.Clear();
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => exit.TrySetResult(shutdown);

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task DidOpen(OpenDocument notification)
    {
        var document = notification.TextDocument;
        if (!initialized || shutdown || documents.ContainsKey(document.Uri))
            return Task.CompletedTask;

        return UpdateDocumentAsync(document.Uri, document.Version, document.Text);
    }

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task DidChange(ChangeDocument notification)
    {
        var document = notification.TextDocument;
        if (!initialized || shutdown || !documents.TryGetValue(document.Uri, out var previous) ||
            document.Version <= previous.Version || notification.ContentChanges.Length == 0)
            return Task.CompletedTask;

        return UpdateDocumentAsync(document.Uri, document.Version, notification.ContentChanges[^1].Text);
    }

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public Task DidClose(CloseDocument notification)
    {
        var uri = notification.TextDocument.Uri;
        return documents.Remove(uri)
            ? rpc.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics", new DiagnosticNotification(uri, []))
            : Task.CompletedTask;
    }

    [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
    public async Task<CompletionItem[]> Complete(CompletionRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = await CompleteCore(request, cancellationToken);
        return environment == selected ? result : [];
    }

    private async Task<CompletionItem[]> CompleteCore(CompletionRequest request, CancellationToken cancellationToken)
    {
        var uri = request.TextDocument.Uri;
        if (!documents.TryGetValue(uri, out var document))
            return [];

        var selected = environment;
        Task? pending = null;
        var items = GetItems();
        if (items.Length != 0 || pending is null)
            return items;

        // The first quote can trigger before the catalogue or table details finish loading.
        // Keep the request alive briefly so the editor can show the first result without a second keystroke.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(750));
        while (items.Length == 0 && pending is { } load)
        {
            try { await load.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { break; }
            catch (Exception) when (load.IsFaulted) { break; }

            if (environment != selected || !documents.TryGetValue(uri, out var current) || !ReferenceEquals(document, current))
                return [];
            items = GetItems();
        }
        return items;

        CompletionItem[] GetItems()
        {
            pending = null;
            return document.Complete(request.Position, BindMetadata(load => pending ??= load));
        }
    }

    [JsonRpcMethod("textDocument/foldingRange", UseSingleObjectParameterDeserialization = true)]
    public FoldingRange[] Fold(DocumentRequest request) =>
        documents.TryGetValue(request.TextDocument.Uri, out var document) ? document.Fold() : [];

    [JsonRpcMethod("textDocument/formatting", UseSingleObjectParameterDeserialization = true)]
    public TextEdit[] Format(FormattingRequest request, CancellationToken cancellationToken) =>
        documents.TryGetValue(request.TextDocument.Uri, out var document)
            ? document.Format(request.Options, null, cancellationToken) : [];

    [JsonRpcMethod("textDocument/rangeFormatting", UseSingleObjectParameterDeserialization = true)]
    public TextEdit[] FormatRange(RangeFormattingRequest request, CancellationToken cancellationToken) =>
        documents.TryGetValue(request.TextDocument.Uri, out var document)
            ? document.Format(request.Options, request.Range, cancellationToken) : [];

    [JsonRpcMethod("textDocument/hover", UseSingleObjectParameterDeserialization = true)]
    public async Task<HoverResult?> Hover(CompletionRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = await HoverCore(request, cancellationToken);
        return environment == selected ? result : null;
    }

    private async Task<HoverResult?> HoverCore(CompletionRequest request, CancellationToken cancellationToken)
    {
        var uri = request.TextDocument.Uri;
        if (!documents.TryGetValue(uri, out var document))
            return null;

        var selected = environment;
        Task? pending = null;
        var result = GetHover();
        if (pending is null)
            return result;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(400));
        while (pending is { } load)
        {
            try { await load.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { break; }
            catch (Exception) when (load.IsFaulted) { break; }

            if (environment != selected || !documents.TryGetValue(uri, out var current) || !ReferenceEquals(document, current))
                return null;
            result = GetHover();
        }
        return result;

        HoverResult? GetHover()
        {
            pending = null;
            return document.Hover(request.Position, () => BindMetadata(load => pending ??= load));
        }
    }

    [JsonRpcMethod("xrmtools/fetchxml/relationships", UseSingleObjectParameterDeserialization = true)]
    public async Task<FetchXmlRelationshipChoice[]?> Relationships(RelationshipRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = await RelationshipsCore(request, cancellationToken);
        return environment == selected ? result : null;
    }

    private async Task<FetchXmlRelationshipChoice[]?> RelationshipsCore(RelationshipRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        if (selected is null || shutdown)
            return null;

        while (true)
        {
            Task? pending = null;
            var choices = BindMetadata(load => pending ??= load)?.RelationshipChoices(request.Parent, request.Linked);
            if (pending is null)
                return choices;

            try { await pending.WaitAsync(cancellationToken); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested && (pending.IsCanceled || pending.IsFaulted))
            {
                return null;
            }
            if (shutdown || selected != environment)
                return null;
        }
    }

    [JsonRpcMethod("xrmtools/fetchxml/setEnvironment", UseSingleObjectParameterDeserialization = true)]
    public Task SetEnvironment(EnvironmentSelection selection)
    {
        if (!initialized || shutdown)
            return Task.CompletedTask;

        ODataEnvironment? selected = null;
        if (!string.IsNullOrWhiteSpace(selection.Name) && !string.IsNullOrWhiteSpace(selection.OrganizationUrl))
        {
            try { selected = new(selection.Name, EnvironmentProfile.ParseOrganizationUrl(selection.OrganizationUrl)); }
            catch (Exception exception) when (exception is ConnectionConfigurationException or ArgumentException) { }
        }
        var previous = environment;
        selectedEnvironment.Select(selected);
        selected = environment;
        if (previous == selected)
            return Task.CompletedTask;
        identityRefresh = false;
        if (selected is not null)
            _ = BindMetadata();
        return RefreshDiagnosticsAsync();
    }

    private Task RefreshIdentityAsync()
    {
        if (shutdown) return Task.CompletedTask;
        selectedEnvironment.RecoverIfInterrupted();
        var selected = environment;
        if (!identityRefresh) return Task.CompletedTask;
        identityRefresh = false;
        if (selected is not null)
            _ = BindMetadata();
        return RefreshDiagnosticsAsync();
    }

    private FetchXmlMetadataBinding? BindMetadata(Action<Task>? onMissing = null)
    {
        if (environment is not { } selected || tables is null)
            return null;

        var catalog = tables.GetOrLoad(selected);
        ObserveLoad(catalog.Pending, selected, null);
        return new(catalog.Value, name =>
        {
            // Wait for the authoritative catalogue before requesting details for names being edited.
            if (catalog.Value is null)
                AwaitCatalog();
            if (catalog.Value?.ContainsKey(name) != true || tableDetails is null)
                return null;
            var detail = tableDetails.GetOrLoad((selected, name));
            ObserveLoad(detail.Pending, selected, name);
            if (detail.Value is null && detail.Pending is { } pending)
                onMissing?.Invoke(pending);
            return detail.Value;
        }, AwaitCatalog, choices is null ? null : (column, metadataType) =>
        {
            var options = choices.GetOrLoad((selected, column, metadataType));
            if (options.Value is null && options.Pending is { } pending)
                onMissing?.Invoke(pending);
            return options.Value;
        }, dateBehaviors is null || onMissing is null ? null : (table, column) =>
        {
            var behavior = dateBehaviors.GetOrLoad((selected, table));
            if (behavior.Value is null && behavior.Pending is { } pending)
                onMissing(pending);
            return behavior.Value?.GetValueOrDefault(column);
        });

        void AwaitCatalog()
        {
            if (catalog.Pending is { } pending)
                onMissing?.Invoke(pending);
        }
    }

    private void ObserveLoad(Task? pending, ODataEnvironment selected, string? table)
    {
        if (pending is not null && observedLoads.Add(pending))
            _ = ObserveAsync(pending, selected, table);
    }

    private async Task ObserveAsync(Task pending, ODataEnvironment selected, string? table)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) when (pending.IsCanceled || pending.IsFaulted) { }
        dispatcher.Post(async _ =>
        {
            observedLoads.Remove(pending);
            if (shutdown || selected != environment || rpc.Completion.IsCompleted)
                return;
            try { await RefreshDiagnosticsAsync(table); }
            catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException) { }
        }, null);
    }

    private Task RefreshDiagnosticsAsync(string? table = null) =>
        Task.WhenAll(documents.Where(pair => table is null || pair.Value.ReferencesTable(table))
            .Select(pair => PublishDiagnosticsAsync(pair.Key, pair.Value)));

    private Task UpdateDocumentAsync(string uri, int version, string text)
    {
        var document = new FetchXmlEditorDocument(version, text);
        documents[uri] = document;
        return PublishDiagnosticsAsync(uri, document);
    }

    private Task PublishDiagnosticsAsync(string uri, FetchXmlEditorDocument document)
    {
        var selected = environment;
        var diagnostics = document.Document.Diagnostics.Select(diagnostic => ToWire(diagnostic, 1)).ToList();
        if (document.Document.Diagnostics.Count == 0 && BindMetadata() is { } binding)
        {
            var metadataDiagnostics = new List<FetchXmlDiagnostic>();
            binding.Validate(document.Document.Root, metadataDiagnostics);
            diagnostics.AddRange(metadataDiagnostics.Select(diagnostic => ToWire(diagnostic, 2)));
        }

        if (environment != selected || !document.UpdateDiagnostics(diagnostics))
            return Task.CompletedTask;
        return rpc.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics",
            new DiagnosticNotification(uri, diagnostics.ToArray(), document.Version));

        Diagnostic ToWire(FetchXmlDiagnostic diagnostic, int severity) => new(
            new(document.PositionAt(diagnostic.Start), document.PositionAt(diagnostic.Start + diagnostic.Length)),
            diagnostic.Code, diagnostic.Message, severity);
    }

    public sealed record InitializeResult(ServerCapabilities Capabilities, ServerInfo ServerInfo);
    public sealed record ServerCapabilities(string PositionEncoding, TextDocumentSync TextDocumentSync,
        CompletionOptions CompletionProvider, bool FoldingRangeProvider, bool DocumentFormattingProvider,
        bool DocumentRangeFormattingProvider, bool HoverProvider);
    public sealed record CompletionOptions(string[] TriggerCharacters);
    public sealed record ServerInfo(string Name);
    public sealed record TextDocumentSync(bool OpenClose, int Change);
    public sealed record OpenDocument(TextDocumentItem TextDocument);
    public sealed record TextDocumentItem(string Uri, int Version, string Text);
    public sealed record ChangeDocument(VersionedDocument TextDocument, TextChange[] ContentChanges);
    public sealed record VersionedDocument(string Uri, int Version);
    public sealed record TextChange(string Text);
    public sealed record CloseDocument(DocumentIdentifier TextDocument);
    public sealed record DocumentIdentifier(string Uri);
    public sealed record CompletionRequest(DocumentIdentifier TextDocument, Position Position);
    public sealed record DocumentRequest(DocumentIdentifier TextDocument);
    public sealed record FormattingRequest(DocumentIdentifier TextDocument, FormattingOptions Options);
    public sealed record RangeFormattingRequest(DocumentIdentifier TextDocument, Range Range, FormattingOptions Options);
    public sealed record FormattingOptions(int TabSize, bool InsertSpaces);
    public sealed record HoverResult(Range Range, MarkupContent Contents);
    public sealed record MarkupContent(string Kind, string Value);
    internal sealed record CompletionItem(string Label, int Kind, TextEdit TextEdit, string? Detail = null, string? SortText = null,
        DataverseCompletionData? Data = null, string? FilterText = null, TextEdit[]? AdditionalTextEdits = null);
    public sealed record EnvironmentSelection(string? Name, string? OrganizationUrl);
    public sealed record RelationshipRequest(string Parent, string Linked);
    public sealed record TextEdit(Range Range, string NewText);
    public sealed record FoldingRange(int StartLine, int EndLine, string? Kind);
    internal sealed record DiagnosticNotification(string Uri, Diagnostic[] Diagnostics, int? Version = null);
    internal sealed record Diagnostic(Range Range, string Code, string Message, int Severity = 1, string Source = "FetchXML");
    public readonly record struct Position(int Line, int Character);
    public readonly record struct Range(Position Start, Position End);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(int))]
    [JsonSerializable(typeof(CommonErrorData))]
    [JsonSerializable(typeof(RequestId))]
    [JsonSerializable(typeof(InitializeResult))]
    [JsonSerializable(typeof(JsonElement))]
    [JsonSerializable(typeof(OpenDocument))]
    [JsonSerializable(typeof(ChangeDocument))]
    [JsonSerializable(typeof(CloseDocument))]
    [JsonSerializable(typeof(DiagnosticNotification))]
    [JsonSerializable(typeof(CompletionRequest))]
    [JsonSerializable(typeof(DocumentRequest))]
    [JsonSerializable(typeof(CompletionItem[]))]
    [JsonSerializable(typeof(EnvironmentSelection))]
    [JsonSerializable(typeof(RelationshipRequest))]
    [JsonSerializable(typeof(FetchXmlRelationshipChoice[]))]
    [JsonSerializable(typeof(FoldingRange[]))]
    [JsonSerializable(typeof(FormattingRequest))]
    [JsonSerializable(typeof(RangeFormattingRequest))]
    [JsonSerializable(typeof(TextEdit[]))]
    [JsonSerializable(typeof(HoverResult))]
    internal sealed partial class FetchXmlProtocolJson : JsonSerializerContext;
}
