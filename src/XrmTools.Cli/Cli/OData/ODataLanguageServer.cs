using Microsoft.VisualStudio.Threading;
using StreamJsonRpc;
using System.Text.Json;
using System.Text.Json.Serialization;
using XrmTools.Connections;
using XrmTools.OData;

namespace XrmTools.Cli;

internal sealed partial class ODataLanguageServer(JsonRpc rpc, ODataMetadataCache<ODataEnvironment, DataverseODataSchema> metadata,
    ODataMetadataCache<ODataEnvironment, DataverseAlternateKeys>? alternateKeys,
    ODataMetadataCache<(ODataEnvironment Environment, DataverseChoiceColumn Column), DataverseChoiceOptions>? choices,
    ODataMetadataCache<(ODataEnvironment Environment, DataverseChoiceColumn Column), DataverseColumnDetails>? columnDetails,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), IReadOnlyDictionary<string, string?>>? dateBehaviors,
    ODataMetadataCache<ODataEnvironment, Dictionary<string, DataverseTableSuggestion>>? tableCatalog,
    SynchronizationContext dispatcher,
    Func<string, AuthenticationRevision>? revisions = null)
{
    private readonly Dictionary<string, OpenSnapshot> documents = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool initialized;
    private bool snippets;
    private bool completionEditRangeDefaults;
    private bool hierarchicalSymbols;
    private bool versionedWorkspaceEdits;
    private bool shutdown;
    private bool signInNoticeShown;
    private readonly EditorEnvironment selectedEnvironment = new(revisions);
    private bool identityRefresh;
    private ODataEnvironment? environment
    {
        get
        {
            var current = selectedEnvironment.Get(out bool changed);
            if (changed)
            {
                identityRefresh = true;
                storedSchema = null;
                signInNoticeShown = false;
                observedLoad = null;
                observedKeyLoad = null;
            }
            return current;
        }
    }
    private DataverseODataSchema? storedSchema;
    private DataverseODataSchema? schema
    {
        get { _ = environment; return storedSchema; }
        set => storedSchema = value;
    }
    private Task? observedLoad;
    private Task? observedKeyLoad;

    public static async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken,
        Func<ODataEnvironment, CancellationToken, Task<DataverseODataSchema>> loadMetadata,
        Func<ODataEnvironment, CancellationToken, Task<DataverseAlternateKeys>>? loadAlternateKeys = null,
        Func<ODataEnvironment, DataverseChoiceColumn, CancellationToken, Task<DataverseChoiceOptions>>? loadChoices = null,
        Func<ODataEnvironment, DataverseChoiceColumn, CancellationToken, Task<DataverseColumnDetails>>? loadColumnDetails = null,
        Func<ODataExecutionSession>? createExecutionSession = null,
        Func<ODataEnvironment, string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<ODataEnvironment, CancellationToken, Task<DataverseTableSuggestion[]>>? loadTables = null,
        Func<string, AuthenticationRevision>? revisions = null)
    {
        using var formatter = new LspFormatter
        {
            JsonSerializerOptions =
            {
                TypeInfoResolver = ProtocolJson.Default,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }
        };
        var dispatcher = new NonConcurrentSynchronizationContext(sticky: true);
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(output, input, formatter)
        {
            SubType = "vscode-jsonrpc"
        })
        {
            SynchronizationContext = dispatcher
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var server = new ODataLanguageServer(rpc, new(loadMetadata, lifetime.Token),
            loadAlternateKeys is null ? null : new(loadAlternateKeys, lifetime.Token),
            loadChoices is null ? null : new((key, token) => loadChoices(key.Environment, key.Column, token),
                lifetime.Token, capacity: 128),
            loadColumnDetails is null ? null : new((key, token) => loadColumnDetails(key.Environment, key.Column, token),
                lifetime.Token, capacity: 128),
            loadDateBehaviors is null ? null : new((key, token) => loadDateBehaviors(key.Environment, key.Table, token),
                lifetime.Token, capacity: 128),
            loadTables is null ? null : new(async (environment, token) => (await loadTables(environment, token))
                .Where(table => !string.IsNullOrEmpty(table.EntitySetName))
                .ToDictionary(table => table.EntitySetName!, StringComparer.Ordinal), lifetime.Token),
            dispatcher, revisions) { createExecutionSession = createExecutionSession };
        rpc.AddLocalRpcTarget(server);
        rpc.StartListening();
        var monitor = revisions is null ? Task.Delay(Timeout.Infinite, lifetime.Token)
            : EnvironmentRevisionMonitor.RunAsync(dispatcher, server.RefreshIdentityAsync, lifetime.Token);

        try
        {
            var completed = await Task.WhenAny(rpc.Completion, server.exit.Task, monitor).WaitAsync(cancellationToken);
            if (completed == monitor) await monitor;
            if (server.exit.Task.IsCompletedSuccessfully)
            {
                if (!await server.exit.Task)
                    throw new ConnectionException("The OData language server received exit before shutdown.");
            }
            else
            {
                await rpc.Completion;
            }
        }
        finally
        {
            lifetime.Cancel();
            try { await monitor; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.Post(_ =>
            {
                server.CloseExecutionSessions();
                closed.TrySetResult();
            }, null);
            await closed.Task;
        }
    }

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(InitializeRequest? parameters = null)
    {
        if (initialized)
            throw new LocalRpcException("The language server is already initialized.") { ErrorCode = -32600 };
        initialized = true;
        var client = parameters?.Capabilities?.TextDocument;
        snippets = client?.Completion?.CompletionItem?.SnippetSupport == true;
        completionEditRangeDefaults = client?.Completion?.CompletionList?.ItemDefaults?.Contains("editRange", StringComparer.Ordinal) == true;
        hierarchicalSymbols = client?.DocumentSymbol?.HierarchicalDocumentSymbolSupport == true;
        bool prepareRename = client?.Rename?.PrepareSupport == true;
        versionedWorkspaceEdits = parameters?.Capabilities?.Workspace?.WorkspaceEdit?.DocumentChanges == true;
        return new(new ServerCapabilities(
            PositionEncoding: "utf-16",
            TextDocumentSync: new(OpenClose: true, Change: 1),
            DocumentFormattingProvider: true,
            DocumentOnTypeFormattingProvider: new("\n"),
            RenameProvider: prepareRename ? new RenameOptions(PrepareProvider: true) : true,
            HoverProvider: true,
            SignatureHelpProvider: new(["(", ",", "="]),
            CodeActionProvider: new(["quickfix"]),
            FoldingRangeProvider: true,
            DocumentSymbolProvider: true,
            CompletionProvider: new(["?", "&", "$", "/", "=", ",", "(", ";", ".", "{", "[", "'", "\"", ":"])),
            new("Xrm Tools OData"));
    }

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        if (!initialized)
            throw new LocalRpcException("The language server is not initialized.") { ErrorCode = -32002 };
        if (shutdown)
            throw new LocalRpcException("The language server has already shut down.") { ErrorCode = -32600 };
        shutdown = true;
        CloseExecutionSessions();
        documents.Clear();
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => exit.TrySetResult(shutdown);

    [JsonRpcMethod("xrmtools/odata/setEnvironment", UseSingleObjectParameterDeserialization = true)]
    public Task SetEnvironment(EnvironmentSelection selection)
    {
        if (!initialized || shutdown) return Task.CompletedTask;
        var previous = environment;
        var requested = string.IsNullOrWhiteSpace(selection.Name) || string.IsNullOrWhiteSpace(selection.OrganizationUrl)
            ? null : new ODataEnvironment(selection.Name, EnvironmentProfile.ParseOrganizationUrl(selection.OrganizationUrl));
        selectedEnvironment.Select(requested);
        var selected = environment;
        bool changed = selected != previous || identityRefresh;
        identityRefresh = false;
        if (changed)
        {
            signInNoticeShown = false;
            observedLoad = null;
            observedKeyLoad = null;
        }
        var state = selected is null ? default : metadata.GetOrLoad(selected, retryFailure: !changed);
        ObserveLoad(state.Pending);
        return UpdateSchemaAsync(state.Value, changed);
    }

    private Task RefreshIdentityAsync()
    {
        if (shutdown) return Task.CompletedTask;
        selectedEnvironment.RecoverIfInterrupted();
        var selected = environment;
        if (!identityRefresh) return Task.CompletedTask;
        identityRefresh = false;
        var state = selected is null ? default : metadata.GetOrLoad(selected);
        ObserveLoad(state.Pending);
        return UpdateSchemaAsync(state.Value, environmentChanged: true);
    }

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task DidOpen(OpenDocument notification)
    {
        var document = notification.TextDocument;
        if (!initialized || shutdown || documents.ContainsKey(document.Uri))
            return Task.CompletedTask;
        return PublishDiagnosticsAsync(document.Uri, document.Version, document.Text);
    }

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task DidChange(ChangeDocument notification)
    {
        var document = notification.TextDocument;
        if (!initialized || shutdown || !documents.TryGetValue(document.Uri, out var previous) ||
            document.Version <= previous.Version || notification.ContentChanges.Length == 0)
            return Task.CompletedTask;
        return PublishDiagnosticsAsync(document.Uri, document.Version, notification.ContentChanges[^1].Text);
    }

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public Task DidClose(DocumentRequest notification)
    {
        string uri = notification.TextDocument.Uri;
        if (!documents.Remove(uri))
            return Task.CompletedTask;
        return rpc.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics", new DiagnosticsNotification(uri, []));
    }

    [JsonRpcMethod("textDocument/formatting", UseSingleObjectParameterDeserialization = true)]
    public TextEdit[] FormatDocument(FormattingRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!initialized || shutdown || !documents.TryGetValue(request.TextDocument.Uri, out var document))
            return [];

        int tabSize = Math.Clamp(request.Options.TabSize, 1, 16);
        string indent = request.Options.InsertSpaces ? new string(' ', tabSize) : "\t";
        int newlineIndex = document.Text.IndexOfAny(['\r', '\n']);
        string newline = newlineIndex >= 0 && document.Text[newlineIndex] == '\r'
            ? newlineIndex + 1 < document.Text.Length && document.Text[newlineIndex + 1] == '\n' ? "\r\n" : "\r"
            : "\n";
        var lines = DocumentLines(document.Text);
        var edits = new List<TextEdit>();
        foreach (var (line, target) in document.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = target.Parts[0];
            if (line != first.Line || target.Method != "GET" ||
                target.Source.Validation.HasValue || target.Source.Syntax.Errors.Count > 0 ||
                !lines[line].AsSpan(first.Column + first.Length).Trim().IsEmpty)
                continue;

            var last = target.Parts[^1];
            string baseIndent = lines[line][..(lines[line].Length - lines[line].AsSpan().TrimStart().Length)];
            string? formatted = ODataQueryFormatter.Format(target.Text, target.Source.Syntax, baseIndent,
                indent, tabSize, newline, first.Column);
            if (formatted is null) continue;
            var existing = first.Line == last.Line
                ? lines[line].Substring(first.Column, first.Length)
                : lines[line][first.Column..] + newline +
                    string.Concat(lines[(line + 1)..last.Line].Select(part => part + newline)) +
                    lines[last.Line][..(last.Column + last.Length)];
            if (formatted == existing) continue;
            edits.Add(new(new(new(first.Line, first.Column), new(last.Line, last.Column + last.Length)), formatted));
        }
        return edits.ToArray();
    }

    [JsonRpcMethod("textDocument/onTypeFormatting", UseSingleObjectParameterDeserialization = true)]
    public TextEdit[] FormatOnType(OnTypeFormattingRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Ch != "\n" || !TryGetOpenDocument(request.TextDocument, out var document)) return [];
        var lines = DocumentLines(document.Text);
        int line = request.Position.Line;
        if (line <= 0 || line >= lines.Length) return [];

        string source = lines[line];
        int leading = source.Length - source.AsSpan().TrimStart().Length;
        if ((uint)request.Position.Character > (uint)leading) return [];
        string unit = request.Options.InsertSpaces ? new string(' ', Math.Clamp(request.Options.TabSize, 1, 16)) : "\t";
        string? indent = ODataContinuationIndent.GetIndentation(number => lines[number], line, unit);
        return indent is null || source.AsSpan(0, leading).SequenceEqual(indent) ? [] :
            [new(new(new(line, 0), new(line, leading)), indent)];
    }

    [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
    public async Task<object> Complete(CompletionRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = await CompleteCore(request, cancellationToken);
        return environment == selected ? result : Array.Empty<CompletionItem>();
    }

    private async Task<object> CompleteCore(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!initialized || shutdown || !documents.TryGetValue(request.TextDocument.Uri, out var document))
            return Array.Empty<CompletionItem>();
        if (!document.Targets.TryGetValue(request.Position.Line, out var target))
            return await CompleteActionBodyAsync(document, request.Position);

        int line = request.Position.Line;
        var part = target.Part;
        int character = request.Position.Character - part.Column;
        if ((uint)character > (uint)(part.Length + part.TrailingWhitespace))
            return new CompletionList(true, []);
        int offset = part.Offset + character;
        var text = target.Text;
        var syntax = target.Source.Syntax;
        if (character > part.Length)
        {
            text = text.Insert(part.Offset + part.Length, new string(' ', character - part.Length));
            syntax = ODataUrlSyntax.Parse(text);
            part = new(part.Line, part.Column, part.Offset, character);
        }
        var keywords = ODataQueryCompletion.GetItems(text, offset, syntax);
        if (keywords.Length != 0)
        {
            // Typing '=' moves the caret from the option name into its value.
            return new CompletionList(true,
                ToWireItems(keywords, 14, line, part.Column - part.Offset, part, allowCommitCharacters: false));
        }
        if (environment is not { } selected)
            return new CompletionList(true, []);
        if (ODataSemanticCompletion.FindContext(syntax, text, offset, selected.OrganizationUrl, target.Method) is not { } context)
            return Array.Empty<CompletionItem>();

        var catalog = context is { EntitySet: null, Filter: null, OrderBy: null, Operation: null }
            ? tableCatalog?.GetOrLoad(selected) : null;
        var state = await GetCompletionMetadataAsync(selected);
        if (catalog is { Value: null, Pending: { } pending })
        {
            await pending.WaitAsync(cancellationToken);
            catalog = tableCatalog?.GetOrLoad(selected);
        }
        if (environment != selected || !documents.TryGetValue(request.TextDocument.Uri, out var latest) ||
            !ReferenceEquals(document, latest))
            return Array.Empty<CompletionItem>();
        var tableTypes = catalog?.Value;
        var keys = context.Key.HasValue && context.EntitySet is { } set && state.Value?.GetKeyShape(set) is not null
            ? GetAlternateKeys(selected) : default;
        bool emptyFilter = context.Filter is { } filter && filter.Value.Slice(text).Trim().IsEmpty;
        bool choicesLoading = false;
        var suggestions = state.Value is { } schema
            ? choices is not null && context.Filter is { } filterContext
                ? filterContext.GetItems(schema, text, offset, column =>
                {
                    var options = choices.GetOrLoad((selected, column));
                    choicesLoading |= options.Loading;
                    return options.Value;
                })
                : context.GetItems(schema, text, offset, keys.Value, target.Method, tableTypes)
            : emptyFilter ? ODataFilterCompletion.GetStarterFunctions(offset) : [];
        var items = ToWireItems(suggestions, context.Expand ? 18 : context is { EntitySet: null, Filter: null, OrderBy: null } ? 7 : 10,
            line, part.Column - part.Offset, part);
        // Ask again on keystrokes so clients can match short and qualified operation names.
        bool isIncomplete = state.Loading || keys.Loading || choicesLoading || context.EntitySet is null ||
            suggestions.Length == 0 || suggestions.Length == ODataCompletionContext.Limit;
        bool emptyProjection = (context is { EntitySet: not null, Key: null, Operation: null, Filter: null } || context.OrderBy.HasValue) &&
            context.Replacement == new UrlSpan(offset, offset);
        if ((emptyFilter || emptyProjection) && completionEditRangeDefaults)
        {
            // Both the list's filtering range and each insertion start after '='.
            var position = request.Position;
            return new CompletionList(isIncomplete, items, new(new(position, position)));
        }
        return new CompletionList(isIncomplete, items);
    }

    private async Task<object> CompleteActionBodyAsync(OpenSnapshot document, Position position)
    {
        foreach (var body in document.Bodies)
        {
            if (!body.TryLocate(position, out int start, out int offset)) continue;
            if (environment is not { } selected ||
                ODataActionBodyCompletion.Find(body.Text, offset) is not { } context ||
                context.Replacement.Start < start || context.Replacement.Slice(body.Text).Contains('\n') ||
                !ODataServiceRoot.TryLocate(body.Source.Syntax, body.Source.Text, selected.OrganizationUrl, out int index, out _))
                break;

            var state = await GetCompletionMetadataAsync(selected);
            if (environment != selected)
                return Array.Empty<CompletionItem>();
            var items = state.Value is { } schema ? context.GetItems(schema, body.Source.Syntax, body.Source.Text, index) : [];
            return new CompletionList(true, ToWireItems(items, 10, position.Line, -start));
        }
        return Array.Empty<CompletionItem>();
    }

    private async ValueTask<ODataMetadataCache<ODataEnvironment, DataverseODataSchema>.Snapshot> GetCompletionMetadataAsync(ODataEnvironment selected)
    {
        var state = metadata.GetOrLoad(selected);
        ObserveLoad(state.Pending);
        if (state.SignInRequired && !signInNoticeShown)
        {
            signInNoticeShown = true;
            await rpc.NotifyWithParameterObjectAsync("window/showMessage", new MessageNotification(
                2, "Sign in to the selected Xrm Tools environment to enable Dataverse completions."));
        }
        else if (state.Value is not null)
        {
            signInNoticeShown = false;
        }
        return state;
    }

    private CompletionItem[] ToWireItems(QueryCompletion[] items, int kind, int line, int column,
        ODataTargetPart? part = null, bool allowCommitCharacters = true) =>
        items.Where(item => part is not { } slice || item.Replacement.Start >= slice.Offset &&
            item.Replacement.End <= slice.Offset + slice.Length).Select(item =>
        {
            string? snippet = snippets ? item.SnippetText : null;
            if (snippets && snippet is null && item.Kind == 3 && item.NewText.EndsWith('('))
                snippet = item.NewText + "$0)";
            return new CompletionItem(item.Name, item.Detail, item.Kind ?? kind, snippet is not null ? 2 : 1,
                item.FilterText ?? item.Name, allowCommitCharacters && item.AllowCommitCharacters ? null : [],
                item.Symbol is { } symbol ? new(symbol) : null,
                new(new(new(line, column + item.Replacement.Start), new(line, column + item.Replacement.End)),
                    snippet ?? item.NewText));
        }).ToArray();

    private Task PublishDiagnosticsAsync(string uri, int version, string text)
    {
        var diagnostics = new List<Diagnostic>();
        var targets = new Dictionary<int, RequestTarget>();
        documents.TryGetValue(uri, out var previous);
        var parsed = ODataDocument.Parse(text,
            syntaxError: (line, column, length, message) => diagnostics.Add(
                new(new(new(line, column), new(line, column + length)), message)),
            requestTarget: (line, method, target, parts) =>
            {
                RequestSource source;
                if (previous is not null && previous.Targets.TryGetValue(line, out var old) && old.Text == target)
                    source = old.Source;
                else
                {
                    var syntax = ODataUrlSyntax.Parse(target);
                    var validation = syntax.Errors.Count == 0 ? ODataUrlValidation.FindError(target, syntax) : null;
                    source = new(target, syntax, validation);
                }
                var snapshot = new RequestTarget(parts[0], parts, method, source);
                foreach (var part in parts) targets.Add(part.Line, snapshot with { Part = part });
                foreach (var error in source.Syntax.Errors)
                    diagnostics.Add(new(snapshot.Map(error.Span), error.Message));
                if (source.Validation is { } validationError)
                    diagnostics.Add(new(snapshot.Map(validationError.Span), validationError.Message));
            });
        var bodies = new List<ActionBody>();
        foreach (var request in parsed.Requests)
            if (request.BodyStartLine is int firstLine && request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                targets.TryGetValue(request.Line, out var target))
                bodies.Add(new(firstLine, request.EndLine, request.Body, target.Source, request.Line, target.Part.Column));
        var sections = parsed.Requests.Select(request => new RequestSection(
            request.RequestName, request.Method, request.StartLine, request.Line, request.EndLine)).ToArray();
        var snapshot = new OpenSnapshot(version, text, targets, diagnostics.ToArray(), bodies.ToArray(), sections);
        snapshot.SemanticDiagnostics = BindDiagnostics(snapshot);
        documents[uri] = snapshot;
        return SendDiagnosticsAsync(uri, snapshot);
    }

    private ODataMetadataCache<ODataEnvironment, DataverseAlternateKeys>.Snapshot GetAlternateKeys(ODataEnvironment selected)
    {
        var state = alternateKeys?.GetOrLoad(selected) ?? default;
        ObserveLoad(state.Pending, keys: true);
        return state;
    }

    private void ObserveLoad(Task? pending, bool keys = false)
    {
        ref var observed = ref (keys ? ref observedKeyLoad : ref observedLoad);
        if (pending is null || pending == observed) return;
        observed = pending;
        _ = ObserveAsync(pending, keys);
    }

    private async Task ObserveAsync(Task pending, bool keys)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) when (pending.IsFaulted || pending.IsCanceled) { return; }
        dispatcher.Post(async _ =>
        {
            if (shutdown || pending != (keys ? observedKeyLoad : observedLoad) ||
                environment is not { } selected || rpc.Completion.IsCompleted) return;
            try
            {
                if (keys)
                {
                    observedKeyLoad = null;
                    await RefreshDiagnosticsAsync();
                }
                else
                {
                    observedLoad = null;
                    await UpdateSchemaAsync(metadata.GetOrLoad(selected).Value);
                }
            }
            catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException) { }
        }, null);
    }

    private Task UpdateSchemaAsync(DataverseODataSchema? available, bool environmentChanged = false)
    {
        if (!environmentChanged && ReferenceEquals(schema, available)) return Task.CompletedTask;
        schema = available;
        return RefreshDiagnosticsAsync();
    }

    private Task RefreshDiagnosticsAsync()
    {
        List<Task>? updates = null;
        foreach (var (uri, document) in documents)
        {
            var diagnostics = BindDiagnostics(document);
            if (diagnostics.AsSpan().SequenceEqual(document.SemanticDiagnostics)) continue;
            document.SemanticDiagnostics = diagnostics;
            (updates ??= []).Add(SendDiagnosticsAsync(uri, document));
        }
        return updates is null ? Task.CompletedTask : Task.WhenAll(updates);
    }

    private Diagnostic[] BindDiagnostics(OpenSnapshot document)
    {
        var selected = environment;
        var result = BindDiagnosticsCore(document);
        return environment == selected ? result : [];
    }

    private Diagnostic[] BindDiagnosticsCore(OpenSnapshot document)
    {
        if (schema is not { } available || environment is not { } selected) return [];
        List<Diagnostic>? diagnostics = null;
        foreach (var (line, target) in document.Targets)
        {
            if (line != target.Parts[0].Line) continue;
            var source = target.Source;
            if (source.Syntax.Errors.Count != 0 || source.Validation.HasValue ||
                !ODataServiceRoot.TryLocate(source.Syntax, source.Text, selected.OrganizationUrl, out int index, out _) ||
                (source.Syntax.PathStart > 0 && index == 0))
                continue;
            var error = source.Bind(available, index);
            if (error is null && ODataOperationCompletion.IsGet(target.Method))
                error = ODataOperationDiagnostics.CheckFunctions(available, source.Syntax, source.Text, index);
            if (error is null && alternateKeys is not null &&
                ODataAlternateKeyValidation.Find(source.Syntax, source.Text, index, available) is { } key &&
                GetAlternateKeys(selected).Value is { } keyMetadata)
                error = key.Check(available.GetKeyShape(key.EntitySet)!, keyMetadata, source.Text);
            if (error is { } warning)
                (diagnostics ??= []).Add(new(target.Map(warning.Span), warning.Message, Severity: 2));
        }
        foreach (var body in document.Bodies)
        {
            var source = body.Source;
            if (source.Syntax.Errors.Count != 0 || source.Validation.HasValue ||
                !ODataServiceRoot.TryLocate(source.Syntax, source.Text, selected.OrganizationUrl, out int index, out _) ||
                (source.Syntax.PathStart > 0 && index == 0)) continue;
            if (ODataOperationDiagnostics.CheckAction(available, source.Syntax, source.Text, index, body.Text) is { } warning)
                (diagnostics ??= []).Add(new(new(new(body.RequestLine, body.RequestColumn + warning.Span.Start),
                    new(body.RequestLine, body.RequestColumn + warning.Span.End)), warning.Message, Severity: 2));
        }
        return diagnostics?.ToArray() ?? [];
    }

    private Task SendDiagnosticsAsync(string uri, OpenSnapshot document) =>
        rpc.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics", new DiagnosticsNotification(uri,
            document.SemanticDiagnostics.Length == 0 ? document.SyntaxDiagnostics :
                [.. document.SyntaxDiagnostics, .. document.SemanticDiagnostics], document.Version));

    public sealed record OpenDocument(TextDocumentItem TextDocument);
    public sealed record ChangeDocument(VersionedDocument TextDocument, TextChange[] ContentChanges);
    public sealed record DocumentRequest(DocumentIdentifier TextDocument);
    public sealed record TextDocumentItem(string Uri, int Version, string Text);
    public sealed record VersionedDocument(string Uri, int Version);
    public sealed record DocumentIdentifier(string Uri);
    public sealed record TextChange(string Text);
    public sealed record EnvironmentSelection(string? Name, string? OrganizationUrl);
    public sealed record CompletionRequest(DocumentIdentifier TextDocument, Position Position);
    public sealed record FormattingRequest(DocumentIdentifier TextDocument, FormattingOptions Options);
    public sealed record OnTypeFormattingRequest(DocumentIdentifier TextDocument, Position Position, string Ch, FormattingOptions Options);
    public sealed record FormattingOptions(int TabSize, bool InsertSpaces);
    public readonly record struct Position(int Line, int Character);

    private sealed record OpenSnapshot(int Version, string Text, Dictionary<int, RequestTarget> Targets,
        Diagnostic[] SyntaxDiagnostics, ActionBody[] Bodies, RequestSection[] Sections)
    {
        public Diagnostic[] SemanticDiagnostics { get; set; } = [];
    }

    private readonly record struct ActionBody(int StartLine, int EndLine, string Text, RequestSource Source,
        int RequestLine, int RequestColumn)
    {
        public bool TryLocate(Position position, out int start, out int offset)
        {
            start = offset = 0;
            if (position.Line < StartLine || position.Line >= EndLine || position.Character < 0) return false;
            for (int line = StartLine; line < position.Line; line++)
            {
                int newline = Text.IndexOf('\n', start);
                start = newline < 0 ? Text.Length : newline + 1;
            }
            int end = Text.IndexOf('\n', start);
            if (end < 0) end = Text.Length;
            if (position.Character > end - start) return false;
            offset = start + position.Character;
            return true;
        }
    }
    private readonly record struct RequestTarget(ODataTargetPart Part, ODataTargetPart[] Parts, string Method, RequestSource Source)
    {
        public string Text => Source.Text;

        public Range Map(UrlSpan span)
        {
            var start = PositionAt(Parts, span.Start, preferNext: true);
            return new(start, span.Start == span.End ? start : PositionAt(Parts, span.End, preferNext: false));
        }

        private static Position PositionAt(ODataTargetPart[] parts, int offset, bool preferNext)
        {
            foreach (var part in parts)
            {
                int end = part.Offset + part.Length;
                if (offset < end || (offset == end && !preferNext))
                    return new(part.Line, part.Column + Math.Max(0, offset - part.Offset));
            }
            var last = parts[^1];
            return new(last.Line, last.Column + last.Length);
        }
    }

    private sealed record RequestSource(string Text, ODataUrlSyntax Syntax, ODataUrlError? Validation)
    {
        private DataverseODataSchema? boundSchema;
        private ODataUrlError? diagnostic;

        public ODataUrlError? Bind(DataverseODataSchema schema, int index)
        {
            if (!ReferenceEquals(boundSchema, schema))
            {
                diagnostic = new ODataSchemaBinding(schema, Text).FindError(Syntax, index);
                boundSchema = schema;
            }
            return diagnostic;
        }
    }
    public readonly record struct Range(Position Start, Position End);
    internal sealed record Diagnostic(Range Range, string Message, int Severity = 1)
    {
        public string Source => "Xrm Tools OData";
    }
}
