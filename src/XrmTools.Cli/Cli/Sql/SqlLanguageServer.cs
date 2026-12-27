namespace XrmTools.Cli.Sql;

using Microsoft.VisualStudio.Threading;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;
using XrmTools.Runtime.Sql;
using XrmTools.Sql;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;
using Position = XrmTools.Cli.FetchXml.FetchXmlLanguageServer.Position;
using Range = XrmTools.Cli.FetchXml.FetchXmlLanguageServer.Range;

internal sealed class SqlLanguageServer(JsonRpc rpc,
    ODataMetadataCache<ODataEnvironment, DataverseTableSuggestion[]> tables,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), DataverseTableMetadata> details,
    ODataMetadataCache<(ODataEnvironment Environment, DataverseChoiceColumn Column, string Type), DataverseChoiceOptions>? choices,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), IReadOnlyDictionary<string, string?>>? dateBehaviors,
    ODataMetadataCache<(ODataEnvironment Environment, string Table), IReadOnlyDictionary<string, int?>>? stringLengths,
    Func<string, AuthenticationRevision>? revisions = null)
{
    internal static readonly DataverseTableProjection MetadataProjection = new(
        DataverseTableFields.DisplayName | DataverseTableFields.TableType | DataverseTableFields.Description |
        DataverseTableFields.PrimaryIdAttribute,
        DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType | DataverseAttributeFields.AttributeTypeName |
        DataverseAttributeFields.AttributeOf | DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description |
        DataverseAttributeFields.IsValidForRead,
        manyToOneFields: DataverseRelationshipFields.SchemaName | DataverseRelationshipFields.Endpoints,
        oneToManyFields: DataverseRelationshipFields.SchemaName | DataverseRelationshipFields.Endpoints);

    private static readonly (string Name, string Signature, string Operator)[] PredicateFunctions =
    [
        ("IS_TODAY", "IS_TODAY(date column)", "today"),
        ("IS_YESTERDAY", "IS_YESTERDAY(date column)", "yesterday"),
        ("IN_LAST_DAYS", "IN_LAST_DAYS(date column, count)", "last-x-days"),
        ("IN_NEXT_DAYS", "IN_NEXT_DAYS(date column, count)", "next-x-days"),
        ("IN_LAST_HOURS", "IN_LAST_HOURS(date and time column, count)", "last-x-hours"),
        ("IN_NEXT_HOURS", "IN_NEXT_HOURS(date and time column, count)", "next-x-hours"),
        ("IS_THIS_FISCAL_YEAR", "IS_THIS_FISCAL_YEAR(date column)", "this-fiscal-year"),
        ("IS_THIS_FISCAL_PERIOD", "IS_THIS_FISCAL_PERIOD(date column)", "this-fiscal-period"),
        ("IN_FISCAL_PERIOD_AND_YEAR", "IN_FISCAL_PERIOD_AND_YEAR(date column, period, year)", "in-fiscal-period-and-year"),
        ("IS_CURRENT_USER", "IS_CURRENT_USER(user ID column)", "eq-userid"),
        ("IS_CURRENT_USER_OR_TEAM", "IS_CURRENT_USER_OR_TEAM(owner column)", "eq-useroruserteams"),
        ("IS_DESCENDANT_OF", "IS_DESCENDANT_OF(primary ID column, root GUID)", "under"),
        ("IS_SELF_OR_DESCENDANT_OF", "IS_SELF_OR_DESCENDANT_OF(primary ID column, root GUID)", "eq-or-under"),
        ("CONTAINS_CHOICES", "CONTAINS_CHOICES(multi-select choice column, value [, ...])", "contain-values"),
        ("NOT_CONTAINS_CHOICES", "NOT_CONTAINS_CHOICES(multi-select choice column, value [, ...])", "not-contain-values")
    ];
    private static readonly SqlCompletionLabel[] PredicateNames = PredicateFunctions
        .Select(function => new SqlCompletionLabel(function.Name, 3, function.Signature, new("function")))
        .Append(new("NOT", 14, "NOT predicate", new("keyword"))).ToArray();

    private readonly Dictionary<string, Document> documents = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConditionalWeakTable<DataverseTableSuggestion[], SqlCompletionLabel[]> sortedTables = new();
    private readonly ConditionalWeakTable<DataverseTableMetadata, SqlCompletionLabel[]> sortedColumns = new();
    private readonly EditorEnvironment selectedEnvironment = new(revisions);
    private bool identityRefresh;
    private ODataEnvironment? environment
    {
        get
        {
            var current = selectedEnvironment.Get(out bool changed);
            if (changed)
            {
                environmentRevision++;
                identityRefresh = true;
            }
            return current;
        }
    }
    private long environmentRevision;
    private bool initialized;
    private bool shutdown;
    private bool compactCompletion;

    internal static async Task RunAsync(Stream input, Stream output,
        Func<ODataEnvironment, CancellationToken, Task<DataverseTableSuggestion[]>> loadTables,
        Func<ODataEnvironment, string, CancellationToken, Task<DataverseTableMetadata>> loadDetails, CancellationToken token,
        Func<ODataEnvironment, DataverseChoiceColumn, string, CancellationToken, Task<DataverseChoiceOptions>>? loadChoices = null,
        Func<ODataEnvironment, string, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? loadDateBehaviors = null,
        Func<ODataEnvironment, string, CancellationToken, Task<IReadOnlyDictionary<string, int?>>>? loadStringLengths = null,
        Func<string, AuthenticationRevision>? revisions = null)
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
        var dispatcher = new NonConcurrentSynchronizationContext(sticky: true);
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(output, input, formatter) { SubType = "vscode-jsonrpc" })
        {
            SynchronizationContext = dispatcher
        };
        var server = new SqlLanguageServer(rpc, new(loadTables, lifetime.Token),
            new((key, ct) => loadDetails(key.Environment, key.Table, ct), lifetime.Token, capacity: 128),
            loadChoices is null ? null : new((key, ct) => loadChoices(key.Environment, key.Column, key.Type, ct), lifetime.Token, capacity: 128),
            loadDateBehaviors is null ? null : new((key, ct) => loadDateBehaviors(key.Environment, key.Table, ct), lifetime.Token, capacity: 128),
            loadStringLengths is null ? null : new((key, ct) => loadStringLengths(key.Environment, key.Table, ct), lifetime.Token, capacity: 128),
            revisions);
        rpc.AddLocalRpcTarget(server);
        rpc.StartListening();
        var monitor = revisions is null ? Task.Delay(Timeout.Infinite, lifetime.Token)
            : EnvironmentRevisionMonitor.RunAsync(dispatcher, server.RefreshIdentityAsync, lifetime.Token);
        try
        {
            var completed = await Task.WhenAny(rpc.Completion, server.exit.Task, monitor).WaitAsync(token);
            if (completed == monitor) await monitor;
            if (!server.exit.Task.IsCompletedSuccessfully) await rpc.Completion;
            else if (!await server.exit.Task)
                throw new XrmTools.Connections.ConnectionException("The SQL language server received exit before shutdown.");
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
        var selected = environment;
        var result = await ExplorerDropCore(request, token);
        return environment == selected ? result : new(Message: "The environment changed. Try again.");
    }

    private async Task<SqlDropResponse> ExplorerDropCore(SqlDropRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (environment is { } selected && SqlExplorerDrop.FindRelationshipTarget(request) is { } query)
        {
            long revision = environmentRevision;
            var key = (selected, query.Table.Text);
            var metadata = details.GetOrLoad(key);
            if (metadata.Pending is { } pending && metadata.Value is null)
            {
                if (!await WaitForMetadataAsync(pending, token, timeoutMilliseconds: 4_000) ||
                    environment != selected || revision != environmentRevision)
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
        selectedEnvironment.Select(!string.IsNullOrWhiteSpace(selection.Name) &&
            Uri.TryCreate(selection.OrganizationUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? new(selection.Name, url) : null);
        _ = environment;
        identityRefresh = false;
        environmentRevision++;
        return Task.WhenAll(documents.ToArray().Select(pair => ValidateAsync(pair.Key, pair.Value)));
    }

    private Task RefreshIdentityAsync()
    {
        if (shutdown) return Task.CompletedTask;
        selectedEnvironment.RecoverIfInterrupted();
        _ = environment;
        if (!identityRefresh) return Task.CompletedTask;
        identityRefresh = false;
        return Task.WhenAll(documents.ToArray().Select(pair => ValidateAsync(pair.Key, pair.Value)));
    }

    [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
    public async Task<object> Complete(CompletionRequest request, CancellationToken token)
    {
        var selected = environment;
        var result = await CompleteCore(request, token);
        return environment == selected ? result : Array.Empty<CompletionItem>();
    }

    private async Task<object> CompleteCore(CompletionRequest request, CancellationToken token)
    {
        var uri = request.TextDocument.Uri;
        if (!documents.TryGetValue(uri, out var document) || SqlTextPosition.Offset(document.Text, request.Position) is not int caret)
            return Array.Empty<CompletionItem>();
        var selected = environment;
        var revision = environmentRevision;
        if (DataverseSqlCompiler.FindWindowCompletion(document.Text, caret) is { } windowCompletion)
            return Items(windowCompletion.Keywords.Select(keyword =>
                new SqlCompletionLabel(keyword, 14, "OFFSET/FETCH clause", new("keyword"))).ToArray(), windowCompletion.Start);
        var predicateStart = DataverseSqlCompiler.FindPredicateCompletionStart(document.Text, caret);
        if (DataverseSqlCompiler.FindHavingAliasCompletion(document.Text, caret) is { } having)
            return Items(having.Aliases.Select(alias => new SqlCompletionLabel(alias, 5, "Aggregate alias", new("column"))).ToArray(), having.Start);
        if (DataverseSqlCompiler.FindTableCompletion(document.Text[..caret]) is { Start: var tableStart, JoinOffset: var joinOffset })
        {
            if (selected is null)
                return predicateStart is { } offlineStart ? Items(PredicateNames, offlineStart) : Array.Empty<CompletionItem>();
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
        var orderAliases = DataverseSqlCompiler.FindOrderAliasCompletion(document.Text, caret);
        var aliasLabels = orderAliases?.Aliases.Select(alias =>
            new SqlCompletionLabel(alias, 5, "Projection alias", new("column"))).ToArray();
        if (selected is null)
            return orderAliases is { } offlineOrder ? Items(aliasLabels!, offlineOrder.Start) :
                predicateStart is { } offlineStart ? Items(PredicateNames, offlineStart) : Array.Empty<CompletionItem>();
        var multiChoiceOperand = DataverseSqlCompiler.FindMultiChoiceCompletion(document.Text, caret);
        var valueSlot = multiChoiceOperand ?? DataverseSqlCompiler.FindChoiceCompletion(document.Text, caret);
        if (multiChoiceOperand is null && valueSlot is { } lookupOperand)
        {
            var table = await GetDetailsAsync(lookupOperand.Table);
            var column = table?.Columns.FirstOrDefault(c => string.Equals(c.LogicalName, lookupOperand.Column, StringComparison.OrdinalIgnoreCase));
            if (column is not null && SqlQueryService.IsLookup(DataverseEditorMetadata.NormalizeType(column.ColumnType)))
            {
                var range = new Range(SqlTextPosition.PositionAt(document.Text, lookupOperand.Start), SqlTextPosition.PositionAt(document.Text, lookupOperand.End));
                return new[] { new CompletionItem("@recordId", 6, new(range, "@recordId"), "GUID parameter", Data: new("parameter")) };
            }
        }
        if (caret > 0 && char.IsWhiteSpace(document.Text[caret - 1]))
        {
            var probe = document.Text[..caret] + "= ";
            if (DataverseSqlCompiler.FindChoiceCompletion(probe, probe.Length) is { } operatorSlot)
            {
                var table = await GetDetailsAsync(operatorSlot.Table);
                var column = table?.Columns.FirstOrDefault(c => string.Equals(c.LogicalName, operatorSlot.Column, StringComparison.OrdinalIgnoreCase));
                if (column is not null && SqlQueryService.IsLookup(DataverseEditorMetadata.NormalizeType(column.ColumnType)))
                    return Items(new[] { "=", "IN", "IS NULL", "IS NOT NULL" }.Select(value =>
                        new SqlCompletionLabel(value, 14, "Lookup filter", new("keyword"))).ToArray(), caret);
            }
        }
        if (choices is not null && valueSlot is { } operand)
        {
            var table = await GetDetailsAsync(operand.Table);
            var type = DataverseChoiceOptions.MetadataTypeForColumn(table?.Columns.FirstOrDefault(c => c.LogicalName == operand.Column)?.ColumnType);
            if (type is null || (type == "MultiSelectPicklistAttributeMetadata") != (multiChoiceOperand is not null))
                return Array.Empty<CompletionItem>();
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
            return orderAliases is { } aliasSlot ? Items(aliasLabels!, aliasSlot.Start) :
                predicateStart is { } nameStart ? Items(PredicateNames, nameStart) : Array.Empty<CompletionItem>();
        HashSet<string>? projected = null;
        if (slot.Aggregate == SqlAggregateKind.None && document.Analysis.Query is { } query && caret < query.Table.Offset)
        {
            foreach (var projection in query.Columns)
            {
                if (projection.IsWildcard) continue;
                var name = projection.Column.Name;
                var tableName = query.SourceAt(query.SourceIndex(projection.Column.Qualifier)).Table.Text;
                if (projection.Aggregate == SqlAggregateKind.None && tableName == slot.Table && (name.Offset < slot.Start || name.Offset > caret))
                    (projected ??= new(StringComparer.OrdinalIgnoreCase)).Add(name.Text);
            }
        }
        bool dateOnly = DataverseSqlCompiler.IsRelativeDateColumnCompletion(document.Text, caret);
        bool hierarchy = DataverseSqlCompiler.IsHierarchyColumnCompletion(document.Text, caret);
        bool multiChoice = DataverseSqlCompiler.IsMultiChoiceColumnCompletion(document.Text, caret);
        var currentUser = DataverseSqlCompiler.FindCurrentUserColumnCompletion(document.Text, caret);
        return await GetDetailsAsync(slot.Table) is { } tableDetails
            ? Items(WithPredicateNames(sortedColumns.GetValue(tableDetails, static metadata => metadata.Columns
                .Where(column => column.AttributeOf is null && column.LogicalName is not null)
                .OrderBy(column => column.LogicalName, StringComparer.OrdinalIgnoreCase)
                .Select(column =>
                {
                    var type = DataverseEditorMetadata.NormalizeType(column.ColumnType);
                    return new SqlCompletionLabel(column.LogicalName!, 5,
                        DataverseEditorMetadata.Detail(column.LogicalName!, column.DisplayName, type),
                        new(DataverseEditorMetadata.ColumnSymbol(type)), type);
                }).ToArray())), slot.Start, projected, slot.Aggregate, dateOnly, currentUser,
                primaryKey: hierarchy ? tableDetails.PrimaryIdAttribute ?? "" : null, multiChoice: multiChoice)
            : orderAliases is { } fallbackOrder ? Items(aliasLabels!, fallbackOrder.Start) :
                predicateStart is { } fallbackStart ? Items(PredicateNames, fallbackStart) : Array.Empty<CompletionItem>();

        SqlCompletionLabel[] WithPredicateNames(SqlCompletionLabel[] columns) =>
            orderAliases is { } order && order.Start == slot.Start
                ? [.. aliasLabels!, .. columns.Where(column => !order.Aliases.Contains(column.Label, StringComparer.OrdinalIgnoreCase))]
                : predicateStart == slot.Start ? [.. columns, .. PredicateNames] : columns;

        async Task<DataverseTableMetadata?> GetDetailsAsync(string table)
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
            SqlAggregateKind aggregate = SqlAggregateKind.None, bool dateOnly = false, SqlCurrentUser currentUser = SqlCurrentUser.None,
            string? primaryKey = null, bool multiChoice = false)
        {
            var end = caret;
            while (end < document.Text.Length && SqlTextPosition.IsNameCharacter(document.Text[end])) end++;
            var range = new Range(SqlTextPosition.PositionAt(document.Text, start), SqlTextPosition.PositionAt(document.Text, end));
            var prefix = document.Text[start..caret];
            var matches = prefix.Length == 0 && excluded is null && aggregate == SqlAggregateKind.None && !dateOnly &&
                currentUser == SqlCurrentUser.None && primaryKey is null && !multiChoice ? names : names.Where(name =>
                DataverseEditorMetadata.MatchesName(name.Label, prefix) && excluded?.Contains(name.Label) != true &&
                (primaryKey is null || string.Equals(name.Label, primaryKey, StringComparison.OrdinalIgnoreCase)) &&
                (!dateOnly || name.ColumnType is "DateTime" or "DateTimeType") &&
                (!multiChoice || name.ColumnType == "MultiSelectPicklist") &&
                (currentUser == SqlCurrentUser.None || SqlQueryService.SupportsCurrentUserColumn(currentUser, name.ColumnType)) &&
                SqlQueryService.SupportsAggregateOperand(aggregate, name.ColumnType)).ToArray();
            if (compactCompletion)
                return new SqlCompletionList(false, new(range), matches);
            return Array.ConvertAll(matches, name => new CompletionItem(name.Label, name.Kind, new(range, name.Label), name.Detail, Data: name.Data));
        }
    }

    [JsonRpcMethod("textDocument/hover", UseSingleObjectParameterDeserialization = true)]
    public async Task<HoverResult?> Hover(CompletionRequest request, CancellationToken token)
    {
        var selected = environment;
        var result = await HoverCore(request, token);
        return environment == selected ? result : null;
    }

    private async Task<HoverResult?> HoverCore(CompletionRequest request, CancellationToken token)
    {
        var uri = request.TextDocument.Uri;
        if (!documents.TryGetValue(uri, out var document) ||
            SqlTextPosition.Offset(document.Text, request.Position) is not int offset)
            return null;
        var span = DataverseSqlCompiler.Classify(document.Text).FirstOrDefault(token =>
            token.Color == SqlColor.Keyword && offset >= token.Offset && offset < token.Offset + token.Length);
        if (span.Length != 0)
            foreach (var function in PredicateFunctions)
                if (document.Text.AsSpan(span.Offset, span.Length).Equals(function.Name.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return new(new(SqlTextPosition.PositionAt(document.Text, span.Offset),
                        SqlTextPosition.PositionAt(document.Text, span.Offset + span.Length)),
                        new("plaintext", $"{function.Signature}\nFetchXML operator: {function.Operator}"));
        if (environment is not { } selected || document.Analysis.From is not { } from) return null;
        var tableName = from.Table;
        SqlName? columnName = null;
        if (Array.Find(from.Joined, source => Matches(source.Table)) is { Table.Text: not null } linked) tableName = linked.Table;
        else if (!Matches(tableName))
        {
            if (document.Analysis.Query is not { } query) return null;
            foreach (var column in query.Columns.Where(p => !p.IsWildcard && p.Aggregate != SqlAggregateKind.CountRows).Select(p => p.Column)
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
        var metadata = new DataverseTableMetadata[query.Joins.Length + 1 + query.Existences.Count];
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

    private bool IsCurrent(string uri, Document document, long revision)
    {
        _ = environment;
        return revision == environmentRevision && documents.TryGetValue(uri, out var current) && ReferenceEquals(current, document);
    }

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
