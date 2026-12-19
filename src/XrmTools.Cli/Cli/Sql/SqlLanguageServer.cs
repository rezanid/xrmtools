namespace XrmTools.Cli.Sql;

using Microsoft.VisualStudio.Threading;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using XrmTools.Environments;
using XrmTools.Sql;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;
using Position = XrmTools.Cli.FetchXml.FetchXmlLanguageServer.Position;
using Range = XrmTools.Cli.FetchXml.FetchXmlLanguageServer.Range;

internal sealed class SqlLanguageServer(JsonRpc rpc,
    ODataMetadataCache<ODataEnvironment, DataverseTableSuggestion[]> tables,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), ExplorerTableMetadata> details,
    ODataMetadataCache<(ODataEnvironment Environment, DataverseChoiceColumn Column, string Type), DataverseChoiceOptions>? choices,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), IReadOnlyDictionary<string, string?>>? dateBehaviors,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), IReadOnlyDictionary<string, int?>>? stringLengths)
{
    private readonly Dictionary<string, Document> documents = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConditionalWeakTable<DataverseTableSuggestion[], SqlCompletionLabel[]> sortedTables = new();
    private readonly ConditionalWeakTable<ExplorerTableMetadata, SqlCompletionLabel[]> sortedColumns = new();
    private ODataEnvironment? environment;
    private long environmentRevision;
    private bool initialized;
    private bool shutdown;
    private bool compactCompletion;

    internal static async Task RunAsync(Stream input, Stream output,
        Func<ODataEnvironment, CancellationToken, Task<DataverseTableSuggestion[]>> loadTables,
        Func<ODataEnvironment, string, CancellationToken, Task<ExplorerTableMetadata>> loadDetails, CancellationToken token,
        Func<ODataEnvironment, DataverseChoiceColumn, string, CancellationToken, Task<DataverseChoiceOptions>>? loadChoices = null,
        Func<ODataEnvironment, string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<ODataEnvironment, string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var formatter = new LspFormatter
        {
            JsonSerializerOptions =
            {
                TypeInfoResolver = JsonTypeInfoResolver.Combine(FetchXmlProtocolJson.Default, SqlCompletionJson.Default),
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            }
        };
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(output, input, formatter) { SubType = "vscode-jsonrpc" })
        {
            SynchronizationContext = new NonConcurrentSynchronizationContext(sticky: true)
        };
        var server = new SqlLanguageServer(rpc, new(loadTables, lifetime.Token),
            new((key, ct) => loadDetails(key.Environment, key.Table, ct), lifetime.Token, capacity: 128),
            loadChoices is null ? null : new((key, ct) => loadChoices(key.Environment, key.Column, key.Type, ct), lifetime.Token, capacity: 128),
            loadDateBehaviors is null ? null : new((key, ct) => loadDateBehaviors(key.Environment, key.Table, ct), lifetime.Token, capacity: 128),
            loadStringLengths is null ? null : new((key, ct) => loadStringLengths(key.Environment, key.Table, ct), lifetime.Token, capacity: 128));
        rpc.AddLocalRpcTarget(server);
        rpc.StartListening();
        try
        {
            await Task.WhenAny(rpc.Completion, server.exit.Task).WaitAsync(token);
            if (!server.exit.Task.IsCompletedSuccessfully) await rpc.Completion;
            else if (!await server.exit.Task)
                throw new XrmTools.Connections.ConnectionException("The SQL language server received exit before shutdown.");
        }
        finally { lifetime.Cancel(); }
    }

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(JsonElement parameters = default)
    {
        if (initialized) throw new LocalRpcException("The language server is already initialized.") { ErrorCode = -32600 };
        initialized = true;
        compactCompletion = TryProperty(parameters, "capabilities", out var capabilities)
            && TryProperty(capabilities, "textDocument", out var textDocument)
            && TryProperty(textDocument, "completion", out var completion)
            && TryProperty(completion, "completionList", out var completionList)
            && TryProperty(completionList, "itemDefaults", out var defaults)
            && defaults.ValueKind == JsonValueKind.Array
            && defaults.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == "editRange");
        return new(new("utf-16", new(true, 1), new([" ", ".", "=", ">", "(", ","]), true, true, false, true), new("Xrm Tools SQL"));
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        if (!initialized || shutdown) throw new LocalRpcException("The language server is not active.") { ErrorCode = -32600 };
        shutdown = true;
        documents.Clear();
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => exit.TrySetResult(shutdown);

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task Open(OpenDocument request)
    {
        var item = request.TextDocument;
        return initialized && !shutdown && !documents.ContainsKey(item.Uri)
            ? Update(item.Uri, item.Version, item.Text) : Task.CompletedTask;
    }

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task Change(ChangeDocument request)
    {
        var item = request.TextDocument;
        return request.ContentChanges is [var change] && documents.TryGetValue(item.Uri, out var previous) && item.Version > previous.Version
            ? Update(item.Uri, item.Version, change.Text) : Task.CompletedTask;
    }

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public Task Close(CloseDocument request) => documents.Remove(request.TextDocument.Uri)
        ? Publish(request.TextDocument.Uri, null, []) : Task.CompletedTask;

    [JsonRpcMethod("textDocument/formatting", UseSingleObjectParameterDeserialization = true)]
    public TextEdit[] Format(FormattingRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!documents.TryGetValue(request.TextDocument.Uri, out var document) || document.Analysis.Query is null) return [];
        var formatted = SqlFormatting.Format(document.Text, request.Options);
        return formatted == document.Text ? [] : [new(new(new(0, 0), SqlTextPosition.PositionAt(document.Text, document.Text.Length)), formatted)];
    }

    [JsonRpcMethod("textDocument/foldingRange", UseSingleObjectParameterDeserialization = true)]
    public FoldingRange[] Fold(DocumentRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return documents.TryGetValue(request.TextDocument.Uri, out var document) ? SqlFormatting.Fold(document.Text) : [];
    }

    [JsonRpcMethod("xrmtools/sql/explorerDrop", UseSingleObjectParameterDeserialization = true)]
    public async Task<SqlDropResponse> ExplorerDrop(SqlDropRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (environment is { } selected && SqlExplorerDrop.FindRelationshipTarget(request) is { } query)
        {
            long revision = environmentRevision;
            var key = (selected, query.Table.Text);
            var metadata = details.GetOrLoad(key);
            if (metadata.Pending is { } pending && metadata.Value is null)
            {
                if (!await WaitForMetadataAsync(pending, token, timeoutMilliseconds: 4_000) || revision != environmentRevision)
                    return new(Message: "Could not load relationships for this drop. Try again.");
                metadata = details.GetOrLoad(key);
            }
            if (metadata.Value is not { } table)
                return new(Message: "Relationship metadata is unavailable for the selected environment.");
            var matches = SqlExplorerDrop.PlanRelationships(request, query, table);
            if (matches.Length == 1) return new(Edit: matches[0].Edit);
            if (matches.Length > 1) return new(Choices: matches);
        }
        if (SqlExplorerDrop.Plan(request) is { } edit) return new(Edit: edit);
        return new(Message: request switch
        {
            { LinkedTable: { } linked } => $"Drop this relationship into a non-aggregate SELECT with a unique FROM or INNER JOIN source for {request.Table} or {linked} and room for another INNER JOIN.",
            { Column: not null } => $"Drop a new column into an empty file or a SELECT that uses {request.Table}. Aggregate queries require editing the projection directly.",
            _ => "Drop the table into an empty file, a FROM or JOIN slot, or over a related table name."
        });
    }

    [JsonRpcMethod("xrmtools/sql/setEnvironment", UseSingleObjectParameterDeserialization = true)]
    public Task SetEnvironment(EnvironmentSelection selection)
    {
        if (shutdown) return Task.CompletedTask;
        environment = !string.IsNullOrWhiteSpace(selection.Name) &&
            Uri.TryCreate(selection.OrganizationUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? new(selection.Name, url) : null;
        environmentRevision++;
        return Task.WhenAll(documents.ToArray().Select(pair => ValidateAsync(pair.Key, pair.Value)));
    }

    [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
    public async Task<object> Complete(CompletionRequest request, CancellationToken token)
    {
        var uri = request.TextDocument.Uri;
        if (!documents.TryGetValue(uri, out var document) || SqlTextPosition.Offset(document.Text, request.Position) is not int caret)
            return Array.Empty<CompletionItem>();
        var selected = environment;
        var revision = environmentRevision;
        var relativeStart = DataverseSqlCompiler.FindRelativePredicateCompletionStart(document.Text, caret);
        SqlCompletionLabel[] relativeNames =
        [
            new("TODAY", 3, "TODAY(date column)", new("function")),
            new("YESTERDAY", 3, "YESTERDAY(date column)", new("function")),
            new("LAST_X_DAYS", 3, "LAST_X_DAYS(date column, count)", new("function")),
            new("NEXT_X_DAYS", 3, "NEXT_X_DAYS(date column, count)", new("function"))
        ];
        if (DataverseSqlCompiler.FindHavingAliasCompletion(document.Text, caret) is { } having)
            return Items(having.Aliases.Select(alias => new SqlCompletionLabel(alias, 5, "Aggregate alias", new("column"))).ToArray(), having.Start);
        if (DataverseSqlCompiler.FindTableCompletion(document.Text[..caret]) is { Start: var tableStart, JoinOffset: var joinOffset })
        {
            if (selected is null)
                return relativeStart is { } offlineStart ? Items(relativeNames, offlineStart) : Array.Empty<CompletionItem>();
            var names = tables.GetOrLoad(selected);
            if (names.Pending is { } pending && names.Value is null)
            {
                if (!await WaitForMetadataAsync(pending, token) || !IsCurrent(uri, document, revision)) return Array.Empty<CompletionItem>();
                names = tables.GetOrLoad(selected);
            }
            if (names.Value is not { } values) return Array.Empty<CompletionItem>();
            var items = sortedTables.GetValue(values, static names => names.OrderBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
                .Select(table => new SqlCompletionLabel(table.Name, 7,
                    DataverseEditorMetadata.Detail(table.Name, table.DisplayName, table.Type), new(table.Symbol))).ToArray());
            if (joinOffset is { } join && SqlJoinCompletion.Find(document.Text, caret, join) is { } joinSlot)
            {
                var parents = Enumerable.Range(0, joinSlot.Query.Joins.Length + 1)
                    .Where(index => index == 0 || !joinSlot.Query.Joins[index - 1].IsLeft).Select(joinSlot.Query.SourceAt).ToArray();
                var metadata = await Task.WhenAll(parents.Select(parent => GetDetailsAsync(parent.Table.Text)));
                if (!IsCurrent(uri, document, revision)) return Array.Empty<CompletionItem>();
                return joinSlot.Complete(document.Text, caret, tableStart, items, parents, metadata, token);
            }
            return Items(items, tableStart);
        }
        if (selected is null) return Array.Empty<CompletionItem>();
        if (choices is not null && DataverseSqlCompiler.FindChoiceCompletion(document.Text, caret) is { } operand)
        {
            var table = await GetDetailsAsync(operand.Table);
            var type = DataverseChoiceOptions.MetadataTypeForColumn(table?.Columns.FirstOrDefault(c => c.LogicalName == operand.Column)?.ColumnType);
            if (type is null || type == "MultiSelectPicklistAttributeMetadata") return Array.Empty<CompletionItem>();
            var key = (selected, new DataverseChoiceColumn(operand.Table, operand.Column), type);
            var options = choices.GetOrLoad(key);
            if (options.Value is null && options.Pending is { } load)
            {
                if (!await WaitForMetadataAsync(load, token) || !IsCurrent(uri, document, revision)) return Array.Empty<CompletionItem>();
                options = choices.GetOrLoad(key);
            }
            if (options.Value is not { } values) return Array.Empty<CompletionItem>();
            var range = new Range(SqlTextPosition.PositionAt(document.Text, operand.Start), SqlTextPosition.PositionAt(document.Text, operand.End));
            return values.Complete(document.Text.AsSpan(operand.Start, caret - operand.Start), default)
                .Select(value => new CompletionItem(value.Name, 12, new(range, value.NewText), value.Detail,
                    Data: new("number"), FilterText: value.FilterText)).ToArray();
        }
        if (DataverseSqlCompiler.FindColumnCompletion(document.Text, caret) is not { } slot)
            return relativeStart is { } nameStart ? Items(relativeNames, nameStart) : Array.Empty<CompletionItem>();
        HashSet<string>? projected = null;
        if (slot.Aggregate == SqlAggregateKind.None && document.Analysis.Query is { } query && caret < query.Table.Offset)
        {
            foreach (var projection in query.Columns)
            {
                var name = projection.Column.Name;
                var tableName = query.SourceAt(query.SourceIndex(projection.Column.Qualifier)).Table.Text;
                if (projection.Aggregate == SqlAggregateKind.None && tableName == slot.Table && (name.Offset < slot.Start || name.Offset > caret))
                    (projected ??= new(StringComparer.OrdinalIgnoreCase)).Add(name.Text);
            }
        }
        bool dateOnly = DataverseSqlCompiler.IsRelativeDateColumnCompletion(document.Text, caret);
        return await GetDetailsAsync(slot.Table) is { } tableDetails
            ? Items(WithRelativeNames(sortedColumns.GetValue(tableDetails, static metadata => metadata.Columns
                .Where(column => column.AttributeOf is null && column.LogicalName is not null)
                .OrderBy(column => column.LogicalName, StringComparer.OrdinalIgnoreCase)
                .Select(column =>
                {
                    var type = DataverseEditorMetadata.NormalizeType(column.ColumnType);
                    return new SqlCompletionLabel(column.LogicalName!, 5,
                        DataverseEditorMetadata.Detail(column.LogicalName!, column.DisplayName, type),
                        new(DataverseEditorMetadata.ColumnSymbol(type)), type);
                }).ToArray())), slot.Start, projected, slot.Aggregate, dateOnly)
            : relativeStart is { } fallbackStart ? Items(relativeNames, fallbackStart) : Array.Empty<CompletionItem>();

        SqlCompletionLabel[] WithRelativeNames(SqlCompletionLabel[] columns) =>
            relativeStart == slot.Start ? [.. columns, .. relativeNames] : columns;

        async Task<ExplorerTableMetadata?> GetDetailsAsync(string table)
        {
            var key = (selected, table);
            var metadata = details.GetOrLoad(key);
            if (metadata.Pending is { } pending && metadata.Value is null)
            {
                if (!await WaitForMetadataAsync(pending, token) || !IsCurrent(uri, document, revision)) return null;
                metadata = details.GetOrLoad(key);
            }
            return metadata.Value;
        }

        object Items(SqlCompletionLabel[] names, int start, HashSet<string>? excluded = null,
            SqlAggregateKind aggregate = SqlAggregateKind.None, bool dateOnly = false)
        {
            var end = caret;
            while (end < document.Text.Length && SqlTextPosition.IsNameCharacter(document.Text[end])) end++;
            var range = new Range(SqlTextPosition.PositionAt(document.Text, start), SqlTextPosition.PositionAt(document.Text, end));
            var prefix = document.Text[start..caret];
            var matches = prefix.Length == 0 && excluded is null && aggregate == SqlAggregateKind.None && !dateOnly ? names : names.Where(name =>
                DataverseEditorMetadata.MatchesName(name.Label, prefix) && excluded?.Contains(name.Label) != true &&
                (!dateOnly || name.ColumnType is "DateTime" or "DateTimeType") &&
                SqlQueryService.SupportsAggregateOperand(aggregate, name.ColumnType)).ToArray();
            if (compactCompletion)
                return new SqlCompletionList(false, new(range), matches);
            return Array.ConvertAll(matches, name => new CompletionItem(name.Label, name.Kind, new(range, name.Label), name.Detail, Data: name.Data));
        }
    }

    [JsonRpcMethod("textDocument/hover", UseSingleObjectParameterDeserialization = true)]
    public async Task<HoverResult?> Hover(CompletionRequest request, CancellationToken token)
    {
        var uri = request.TextDocument.Uri;
        if (environment is not { } selected || !documents.TryGetValue(uri, out var document) ||
            document.Analysis.From is not { } from || SqlTextPosition.Offset(document.Text, request.Position) is not int offset)
            return null;
        var tableName = from.Table;
        SqlName? columnName = null;
        if (Array.Find(from.Joined, source => Matches(source.Table)) is { Table.Text: not null } linked) tableName = linked.Table;
        else if (!Matches(tableName))
        {
            if (document.Analysis.Query is not { } query) return null;
            foreach (var column in query.Columns.Where(p => p.Aggregate != SqlAggregateKind.CountRows).Select(p => p.Column)
                         .Concat(query.Predicates.Select(p => p.Column)).Concat(query.GroupBy ?? [])
                         .Concat(query.Sort.Select(s => s.Column)))
            {
                if (!Matches(column.Name)) continue;
                columnName = column.Name;
                tableName = query.SourceAt(query.SourceIndex(column.Qualifier)).Table;
                break;
            }
            if (!columnName.HasValue) return null;
        }
        var revision = environmentRevision;
        var metadata = details.GetOrLoad((selected, tableName.Text));
        if (metadata.Value is null && metadata.Pending is { } load)
        {
            if (!await WaitForMetadataAsync(load, token) || !IsCurrent(uri, document, revision)) return null;
            metadata = details.GetOrLoad((selected, tableName.Text));
        }
        if (metadata.Value is not { } table) return null;
        if (columnName is not { } name)
            return Describe(tableName, DataverseEditorMetadata.DescribeTable(tableName.Text, table));
        if (table.Columns.FirstOrDefault(c => c.LogicalName == name.Text) is not { } detail) return null;
        string? behavior = null;
        if (dateBehaviors is not null && DataverseEditorMetadata.NormalizeType(detail.ColumnType) == "DateTime")
        {
            var key = (selected, tableName.Text);
            var snapshot = dateBehaviors.GetOrLoad(key);
            if (snapshot.Value is null && snapshot.Pending is { } pending && await WaitForMetadataAsync(pending, token))
                snapshot = dateBehaviors.GetOrLoad(key);
            if (!IsCurrent(uri, document, revision)) return null;
            snapshot.Value?.TryGetValue(name.Text, out behavior);
        }
        var description = DataverseEditorMetadata.DescribeColumn(tableName.Text, name.Text, detail, behavior);
        if (SqlDateFilters.ExpectedFormat(behavior) is { } format) description += $"\nFilter value: {format}.";
        return Describe(name, description);

        bool Matches(SqlName name) => offset >= name.Offset && offset < SqlTextPosition.NameEnd(document.Text, name);
        HoverResult Describe(SqlName name, string text) => new(new(SqlTextPosition.PositionAt(document.Text, name.Offset),
            SqlTextPosition.PositionAt(document.Text, SqlTextPosition.NameEnd(document.Text, name))), new("plaintext", text));
    }

    private Task Update(string uri, int version, string text)
    {
        var document = new Document(version, text, string.IsNullOrWhiteSpace(text) ? default : DataverseSqlCompiler.Analyze(text));
        documents[uri] = document;
        return ValidateAsync(uri, document);
    }

    private async Task ValidateAsync(string uri, Document document)
    {
        if (document.Analysis.Error is { } syntaxError)
        {
            await Publish(uri, document.Version, [ToDiagnostic(document.Text, syntaxError)]);
            return;
        }
        await Publish(uri, document.Version, []);
        if (document.Analysis.Query is not { } query || environment is not { } selected) return;
        var revision = environmentRevision;
        var metadata = new ExplorerTableMetadata[query.Joins.Length + 1 + query.Existences.Count];
        List<Task>? pending = null;
        for (int i = 0; i <= query.Joins.Length; i++)
        {
            var snapshot = details.GetOrLoad((selected, query.SourceAt(i).Table.Text));
            if (snapshot.Value is { } value) metadata[i] = value;
            else if (snapshot.Pending is { } load) (pending ??= []).Add(load);
        }
        for (int i = 0; i < query.Existences.Count; i++)
        {
            var table = query.Existences[i].Source.Table.Text;
            var snapshot = details.GetOrLoad((selected, table));
            if (snapshot.Value is { } value) metadata[query.Joins.Length + 1 + i] = value;
            else if (snapshot.Pending is { } load) (pending ??= []).Add(load);
        }
        if (pending is not null) await Task.WhenAll(pending);
        if (!IsCurrent(uri, document, revision)) return;
        for (int i = 0; i < metadata.Length; i++)
        {
            if (metadata[i] is not null) continue;
            var table = i <= query.Joins.Length ? query.SourceAt(i).Table : query.Existences[i - query.Joins.Length - 1].Source.Table;
            if (pending is not null && details.GetOrLoad((selected, table.Text)).Value is { } value)
                metadata[i] = value;
            else
            {
                await Publish(uri, document.Version, [ToDiagnostic(document.Text,
                    new("Dataverse table metadata is unavailable for the selected environment.", table.Offset), severity: 3, code: "XSQL_METADATA")]);
                return;
            }
        }
        try
        {
            await SqlQueryService.ValidateAsync(query, metadata, dateBehaviors is null ? null : LoadDatesAsync, CancellationToken.None,
                stringLengths is null ? null : LoadLengthsAsync);
        }
        catch (DataverseSqlException error)
        {
            if (IsCurrent(uri, document, revision)) await Publish(uri, document.Version, [ToDiagnostic(document.Text, error)]);
        }
        catch (XrmTools.Connections.ConnectionException) { }

        async Task<IReadOnlyDictionary<string, string?>> LoadDatesAsync(string table, CancellationToken _)
        {
            var key = (selected, table);
            var snapshot = dateBehaviors!.GetOrLoad(key);
            if (snapshot.Value is null && snapshot.Pending is { } load)
            {
                await load;
                snapshot = dateBehaviors.GetOrLoad(key);
            }
            return snapshot.Value ?? new Dictionary<string, string?>();
        }

        async Task<IReadOnlyDictionary<string, int?>> LoadLengthsAsync(string table, CancellationToken _)
        {
            var key = (selected, table);
            var snapshot = stringLengths!.GetOrLoad(key);
            if (snapshot.Value is null && snapshot.Pending is { } load)
            {
                await load;
                snapshot = stringLengths.GetOrLoad(key);
            }
            return snapshot.Value ?? new Dictionary<string, int?>();
        }
    }

    private bool IsCurrent(string uri, Document document, long revision) =>
        revision == environmentRevision && documents.TryGetValue(uri, out var current) && ReferenceEquals(current, document);

    private Task Publish(string uri, int? version, Diagnostic[] diagnostics) =>
        rpc.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics", new DiagnosticNotification(uri, diagnostics, version));

    private static Diagnostic ToDiagnostic(string source, DataverseSqlException error, int severity = 1, string code = "XSQL")
    {
        var offset = error.Offset;
        var end = Math.Min(source.Length, offset + 1);
        while (end < source.Length && SqlTextPosition.IsNameCharacter(source[end])) end++;
        return new(new(SqlTextPosition.PositionAt(source, offset), SqlTextPosition.PositionAt(source, end)),
            code, error.Message, severity, "Dataverse SQL");
    }

    private static async Task<bool> WaitForMetadataAsync(Task pending, CancellationToken token, int timeoutMilliseconds = 400)
    {
        try { await pending.WaitAsync(TimeSpan.FromMilliseconds(timeoutMilliseconds), token); return true; }
        catch (TimeoutException) { return false; }
    }

    private sealed record Document(int Version, string Text, SqlAnalysis Analysis);
}

internal sealed record SqlCompletionList(bool IsIncomplete, SqlCompletionDefaults ItemDefaults, SqlCompletionLabel[] Items);
internal sealed record SqlCompletionDefaults(Range EditRange);
internal readonly record struct SqlCompletionLabel(string Label, int Kind, string? Detail, DataverseCompletionData Data,
    [property: JsonIgnore] string ColumnType = "");

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SqlCompletionList))]
[JsonSerializable(typeof(SqlDropRequest))]
[JsonSerializable(typeof(SqlDropResponse))]
internal sealed partial class SqlCompletionJson : JsonSerializerContext;

internal static class SqlTextPosition
{
    internal static (int Line, int Character) Get(string source, int offset)
    {
        int line = 0, start = 0;
        for (int i = 0; i < offset; i++)
        {
            if (source[i] is not ('\r' or '\n')) continue;
            if (source[i] == '\r' || i == 0 || source[i - 1] != '\r') line++;
            start = i + 1;
        }
        return (line, offset - start);
    }

    internal static Position PositionAt(string source, int offset)
    {
        var (line, character) = Get(source, offset);
        return new(line, character);
    }

    internal static int? Offset(string source, Position position)
    {
        if (position.Line < 0 || position.Character < 0) return null;
        int start = 0;
        for (int line = 0; line < position.Line; line++)
        {
            int end = source.AsSpan(start).IndexOfAny('\r', '\n');
            if (end < 0) return null;
            start += end + 1;
            if (source[start - 1] == '\r' && start < source.Length && source[start] == '\n') start++;
        }
        int lineLength = source.AsSpan(start).IndexOfAny('\r', '\n');
        return position.Character <= (lineLength < 0 ? source.Length - start : lineLength) ? start + position.Character : null;
    }

    internal static bool IsNameCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    internal static int NameEnd(string source, SqlName name) =>
        Math.Min(source.Length, name.Offset + name.Text.Length + (source[name.Offset] is '[' or '"' ? 2 : 0));
}
