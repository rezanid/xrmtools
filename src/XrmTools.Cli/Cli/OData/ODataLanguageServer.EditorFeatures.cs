using StreamJsonRpc;
using XrmTools.OData;
using XrmTools.Runtime;
using static XrmTools.Runtime.Metadata.DataverseODataSchema;

namespace XrmTools.Cli;

internal sealed partial class ODataLanguageServer
{
    [JsonRpcMethod("xrmtools/odata/explorerDrop", UseSingleObjectParameterDeserialization = true)]
    public ODataExplorerDropEdit[]? ExplorerDrop(ODataExplorerDrop request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!initialized || shutdown) return [];
        var selected = environment;
        var available = selected is not null &&
            Uri.TryCreate(request.OrganizationUrl, UriKind.Absolute, out var organization) &&
            organization == selected.OrganizationUrl ? schema : null;
        var result = ODataExplorerDropPlanner.Plan(request, available, selected?.OrganizationUrl);
        return environment == selected ? result : [];
    }

    [JsonRpcMethod("textDocument/hover", UseSingleObjectParameterDeserialization = true)]
    public async Task<HoverResult?> Hover(CompletionRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = await HoverCore(request, cancellationToken);
        return environment == selected ? result : null;
    }

    private async Task<HoverResult?> HoverCore(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (schema is not { } available || environment is not { } selected ||
            !TryGetRequestPosition(request, selected, out var target, out int root, out int offset))
            return null;

        var source = target.Source;
        var first = source.Syntax.Path[root].Name;
        if (ContainsToken(first, offset) && available.TryGetResource(first.Slice(source.Text), out var entity))
            return Result(first, first.Slice(source.Text).ToString() + "\n" + entity.DisplayType);

        if (FindMember(available, source, root, offset) is { } member)
        {
            string name = Uri.UnescapeDataString(member.Span.Slice(source.Text).ToString());
            if (ODataSchemaBinding.TryFindNavigation(member.Shape.NavigationProperties, name, out var navigation))
                return Result(member.Span, name + "\nRelated table: " +
                    new Resource(navigation.TargetType, navigation.IsCollection).DisplayType);

            if (ODataSchemaBinding.FindColumn(member.Shape.Columns, name) is { } column)
            {
                var key = DataverseChoiceColumn.FromWireName(member.Shape.Name, name);
                var dateKey = (selected, key?.Table ?? "");
                var date = dateBehaviors is not null && key is not null && member.Shape.IsEntity &&
                    DataverseDateTime.DateLiteralExample(column.Type) is not null ? dateBehaviors.GetOrLoad(dateKey) : default;
                DataverseColumnDetails? details = null;
                if (columnDetails is not null && key is { } attribute && member.Shape.IsEntity)
                {
                    var state = columnDetails.GetOrLoad((selected, attribute));
                    details = state.Value;
                    if (details is null && state.Pending is { } pending)
                    {
                        try
                        {
                            await pending.WaitAsync(TimeSpan.FromMilliseconds(400), cancellationToken);
                            details = columnDetails.GetOrLoad((selected, attribute)).Value;
                        }
                        catch (TimeoutException) { }
                    }
                }
                if (date.Value is null && date.Pending is { } dateLoad)
                {
                    try
                    {
                        await dateLoad.WaitAsync(TimeSpan.FromMilliseconds(400), cancellationToken);
                        date = dateBehaviors!.GetOrLoad(dateKey);
                    }
                    catch (TimeoutException) { }
                }
                if (environment != selected || !documents.TryGetValue(request.TextDocument.Uri, out var latest) ||
                    !latest.Targets.TryGetValue(request.Position.Line, out var current) || current != target) return null;

                string logicalName = key?.Column ?? name;
                var content = new List<string>
                {
                    string.IsNullOrWhiteSpace(details?.DisplayName) ? logicalName : $"{details.DisplayName} ({logicalName})",
                    $"Type: {column.Type}"
                };
                if (!string.IsNullOrWhiteSpace(details?.AttributeType)) content[1] = $"Type: {details.AttributeType} ({column.Type})";
                if (DataverseEditorMetadata.DateBehaviorLine(date.Value?.GetValueOrDefault(logicalName)) is { } behaviorLine)
                    content.Add(behaviorLine);
                if (DataverseDateTime.DateLiteralExample(column.Type) is { } example)
                    content.Add("Filter value: " + example);
                if (key is { } attributeKey) content.Add("Table: " + attributeKey.Table);
                if (!string.IsNullOrWhiteSpace(details?.SchemaName) && details.SchemaName != logicalName)
                    content.Add("Schema name: " + details.SchemaName);
                if (logicalName != name) content.Add("Web API property: " + name);
                if (!string.IsNullOrWhiteSpace(details?.RequiredLevel))
                {
                    string level = details.RequiredLevel switch
                    {
                        "None" => "Optional",
                        "ApplicationRequired" => "Business required",
                        "SystemRequired" => "System required",
                        _ => details.RequiredLevel
                    };
                    content.Add("Required level: " + level);
                }
                if (details is { ValidForCreate: { } create, ValidForUpdate: { } update })
                    content.Add((create, update) switch
                    {
                        (true, true) => "Writable on create and update",
                        (true, false) => "Writable on create",
                        (false, true) => "Writable on update",
                        _ => "Read-only"
                    });
                if (!string.IsNullOrWhiteSpace(details?.Description)) content.Add("\n" + details.Description);
                return Result(member.Span, string.Join("\n", content));
            }
        }

        if (choices is not null && FindWord(source.Text, offset) is { } literal &&
            int.TryParse(literal.Slice(source.Text), out _) &&
            ODataFilterCompletion.Find(source.Syntax, source.Text, root, literal.End) is { } filter)
        {
            var option = filter.GetItems(available, source.Text, literal.End,
                column => choices.GetOrLoad((selected, column)).Value)
                .FirstOrDefault(item => item.Kind == 12 && literal.Slice(source.Text).SequenceEqual(item.NewText));
            if (option.Name is not null) return Result(literal, option.Name + " (" + option.NewText + ")");
        }
        return null;

        HoverResult Result(UrlSpan span, string content) => new(target.Map(span), new("plaintext", content));
    }

    [JsonRpcMethod("textDocument/signatureHelp", UseSingleObjectParameterDeserialization = true)]
    public SignatureHelpResult? SignatureHelp(CompletionRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = SignatureHelpCore(request, cancellationToken);
        return environment == selected ? result : null;
    }

    private SignatureHelpResult? SignatureHelpCore(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (schema is not { } available || environment is not { } selected ||
            !TryGetRequestPosition(request, selected, out var target, out int root, out int offset) ||
            !ODataOperationCompletion.IsGet(target.Method)) return null;

        var syntax = target.Source.Syntax;
        string text = target.Text;
        for (int i = root; i < syntax.Path.Count; i++)
        {
            var segment = syntax.Path[i];
            if (segment.Arguments is not { } arguments || offset <= arguments.Start ||
                offset > arguments.End || (offset == arguments.End && arguments.End > 0 && text[arguments.End - 1] == ')'))
                continue;
            if (!ODataParameterValues.TryReceiver(available, syntax, text, root, i, out var receiver)) return null;
            string name = segment.Name.Slice(text).ToString();
            var named = (segment.ArgumentExpressions ?? []).Where(argument => argument.Kind == ODataExpressionKind.NamedArgument)
                .Select(argument => (Name: Uri.UnescapeDataString(argument.Left!.Head.Slice(text).ToString()), argument.Span)).ToArray();
            string? activeName = named.FirstOrDefault(argument => argument.Span.ContainsCaret(offset)).Name;
            var signatures = ODataParameterValues.Signatures(available, name, receiver, function: true)
                .Take(ODataCompletionContext.Limit).OrderByDescending(operation =>
                    named.Count(argument => Array.Exists(operation.Parameters, parameter => parameter.Name == argument.Name)))
                .Select(operation =>
                {
                    int active = Array.FindIndex(operation.Parameters, parameter => parameter.Name == activeName);
                    if (active < 0)
                        active = Array.FindIndex(operation.Parameters, parameter => !named.Any(argument => argument.Name == parameter.Name));
                    var parameters = operation.Parameters.Select(parameter =>
                        new SignatureParameter($"{parameter.Name}: {parameter.Type}" + (parameter.Optional ? " (optional)" : ""))).ToArray();
                    string label = $"{name}({string.Join(", ", parameters.Select(parameter => parameter.Label))})";
                    return new Signature(label, parameters, Math.Max(0, active));
                }).ToArray();
            return signatures.Length == 0 ? null : new(signatures, 0, signatures[0].ActiveParameter);
        }
        return null;
    }

    [JsonRpcMethod("textDocument/documentSymbol", UseSingleObjectParameterDeserialization = true)]
    public object[] DocumentSymbols(DocumentRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetOpenDocument(request.TextDocument, out var document)) return [];
        var lines = DocumentLines(document.Text);
        var symbols = new List<object>(document.Sections.Length);
        foreach (var section in document.Sections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int last = Math.Clamp(section.EndLine - 1, section.Line, lines.Length - 1);
            while (last > section.Line && string.IsNullOrWhiteSpace(lines[last])) last--;
            int column = lines[section.Line].Length - lines[section.Line].AsSpan().TrimStart().Length;
            if (lines[section.Line].Length <= column) continue;
            string requestLine = lines[section.Line][column..];
            string name = section.Name.Length == 0 ? requestLine : section.Name;
            const int kind = 12; // Function
            var selection = new Range(new(section.Line, column), new(section.Line, Math.Min(column + section.Method.Length, lines[section.Line].Length)));
            if (!hierarchicalSymbols)
            {
                symbols.Add(new SymbolInformation(name, kind, new(request.TextDocument.Uri, selection)));
                continue;
            }
            symbols.Add(new DocumentSymbol(name, section.Name.Length == 0 ? "" : requestLine, kind,
                new(new(section.StartLine, 0), new(last, lines[last].Length)), selection));
        }
        return symbols.ToArray();
    }

    [JsonRpcMethod("textDocument/foldingRange", UseSingleObjectParameterDeserialization = true)]
    public FoldingRange[] FoldingRanges(DocumentRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetOpenDocument(request.TextDocument, out var document)) return [];
        var folds = new List<FoldingRange>();
        foreach (var (line, target) in document.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line == target.Parts[0].Line) AddGroups(target.Source.Syntax.Query, target);
        }
        return folds.ToArray();

        void AddGroups(IReadOnlyList<ODataQueryOption> query, RequestTarget target)
        {
            foreach (var option in query)
            {
                if (option.Kind != ODataOptionKind.Expand || option.Projection is not { } items) continue;
                foreach (var item in items)
                {
                    if (item.Group is not { IsClosed: true } group) continue;
                    var range = target.Map(new(group.Span.Start - 1, group.Span.End));
                    if (range.End.Line > range.Start.Line)
                        folds.Add(new(range.Start.Line, range.End.Line, "region"));
                    AddGroups(group.Options, target);
                }
            }
        }
    }

    [JsonRpcMethod("textDocument/codeAction", UseSingleObjectParameterDeserialization = true)]
    public CodeAction[] CodeActions(CodeActionRequest request, CancellationToken cancellationToken)
    {
        var selected = environment;
        var result = CodeActionsCore(request, cancellationToken);
        return environment == selected ? result : [];
    }

    private CodeAction[] CodeActionsCore(CodeActionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetOpenDocument(request.TextDocument, out var document) ||
            !document.Targets.TryGetValue(request.Range.Start.Line, out var target)) return [];

        var source = target.Source;
        var result = new List<CodeAction>();
        if (source.Syntax.Errors is [{ Message: "Missing closing parenthesis in the OData URL." } missing] &&
            Overlaps(request.Range, target.Map(missing.Span)))
        {
            string closed = target.Text + ")";
            var parsed = ODataUrlSyntax.Parse(closed);
            if (parsed.Errors.Count == 0 && ODataUrlValidation.FindError(closed, parsed) is null)
                Add("Close the OData group", target.Map(new(target.Text.Length, target.Text.Length)), ")");
        }

        if (schema is { } available && environment is { } selected &&
            ODataServiceRoot.TryLocate(source.Syntax, source.Text, selected.OrganizationUrl, out int root, out _) &&
            source.Bind(available, root) is { Message: "Unknown property, navigation property, or bound operation." } unknown &&
            Overlaps(request.Range, target.Map(unknown.Span)) &&
            FindMember(available, source, root, unknown.Span.Start) is { } member &&
            GuessName(unknown.Span.Slice(source.Text), member.Shape) is { } replacement)
        {
            string corrected = source.Text[..unknown.Span.Start] + replacement + source.Text[unknown.Span.End..];
            var parsed = ODataUrlSyntax.Parse(corrected);
            if (parsed.Errors.Count == 0 && ODataUrlValidation.FindError(corrected, parsed) is null &&
                new ODataSchemaBinding(available, corrected).FindError(parsed, root) is null)
                Add($"Change to '{replacement}'", target.Map(unknown.Span), replacement);
        }
        return result.ToArray();

        void Add(string title, Range range, string newText) => result.Add(new(title, "quickfix",
            new(Changes: new() { [request.TextDocument.Uri] = [new(range, newText)] })));
    }

    private bool TryGetOpenDocument(DocumentIdentifier identifier, out OpenSnapshot document)
    {
        document = null!;
        return initialized && !shutdown && documents.TryGetValue(identifier.Uri, out document!);
    }

    private bool TryGetRequestPosition(CompletionRequest request, ODataEnvironment selected,
        out RequestTarget target, out int root, out int offset)
    {
        target = default;
        root = offset = 0;
        if (!TryGetOpenDocument(request.TextDocument, out var document) ||
            !document.Targets.TryGetValue(request.Position.Line, out target)) return false;
        int column = request.Position.Character - target.Part.Column;
        if ((uint)column > (uint)target.Part.Length ||
            !ODataServiceRoot.TryLocate(target.Source.Syntax, target.Text, selected.OrganizationUrl, out root, out _) ||
            root >= target.Source.Syntax.Path.Count) return false;
        offset = target.Part.Offset + column;
        return true;
    }

    private static (EntityShape Shape, UrlSpan Span)? FindMember(DataverseODataSchema schema, RequestSource source, int root, int offset)
    {
        (EntityShape, UrlSpan)? found = null;
        if (ODataFilterCompletion.Find(source.Syntax, source.Text, root, offset) is { } filter)
        {
            filter.GetItems(schema, source.Text, offset, observeMember: (shape, span) =>
            {
                if (ContainsToken(span, offset)) found = (shape, span);
            });
            return found;
        }
        _ = new ODataSchemaBinding(schema, source.Text, (resource, span) =>
        {
            if (ContainsToken(span, offset) && schema.GetShape(resource.Type) is { } shape)
                found = (shape, span);
        }).FindError(source.Syntax, root);
        return found;
    }

    private static UrlSpan? FindWord(string text, int offset)
    {
        var lexer = new ODataUrlLexer(text.AsSpan(), 0);
        for (var token = lexer.Next(); token.Kind != ODataTokenKind.End && token.Span.Start <= offset; token = lexer.Next())
            if (token.Kind == ODataTokenKind.Word && ContainsToken(token.Span, offset)) return token.Span;
        return null;
    }

    private static bool ContainsToken(UrlSpan span, int offset) => span.Start <= offset && offset < span.End;

    private static bool Overlaps(Range first, Range second) =>
        Compare(first.Start, second.End) <= 0 && Compare(second.Start, first.End) <= 0;

    private static int Compare(Position first, Position second) => first.Line == second.Line
        ? first.Character.CompareTo(second.Character) : first.Line.CompareTo(second.Line);

    private static string[] DocumentLines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static string? GuessName(ReadOnlySpan<char> misspelled, EntityShape shape)
    {
        if (misspelled.IsEmpty || misspelled.Length > 128) return null;
        int best = misspelled.Length >= 5 ? 2 : 1;
        string? match = null;
        foreach (string candidate in shape.Columns.Select(column => column.Name).Concat(shape.NavigationProperties.Select(property => property.Name)))
        {
            if (candidate.Length > 128 || Math.Abs(candidate.Length - misspelled.Length) > best) continue;
            int distance = EditDistance(misspelled, candidate);
            if (distance > best) continue;
            match = distance == best && match is not null ? "" : candidate;
            best = distance;
        }
        return string.IsNullOrEmpty(match) ? null : match;
    }

    private static int EditDistance(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        Span<int> row = stackalloc int[right.Length + 1];
        for (int i = 0; i < row.Length; i++) row[i] = i;
        for (int l = 0; l < left.Length; l++)
        {
            int diagonal = row[0];
            row[0] = l + 1;
            for (int r = 0; r < right.Length; r++)
            {
                int above = row[r + 1];
                int cost = char.ToUpperInvariant(left[l]) == char.ToUpperInvariant(right[r]) ? 0 : 1;
                row[r + 1] = Math.Min(diagonal + cost, Math.Min(row[r] + 1, above + 1));
                diagonal = above;
            }
        }
        return row[^1];
    }

    [JsonRpcMethod("textDocument/prepareRename", UseSingleObjectParameterDeserialization = true)]
    public PrepareRenameResult? PrepareRename(CompletionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!initialized || shutdown || !documents.TryGetValue(request.TextDocument.Uri, out var document) ||
            ODataRename.Find(document.Text, request.Position.Line, request.Position.Character) is not { } rename)
            return null;

        return new(RenameRange(rename.Active), rename.Active.Name);
    }

    [JsonRpcMethod("textDocument/rename", UseSingleObjectParameterDeserialization = true)]
    public WorkspaceEdit? Rename(RenameRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string uri = request.TextDocument.Uri;
        if (!initialized || shutdown || !documents.TryGetValue(uri, out var document)) return null;
        if (ODataRename.Find(document.Text, request.Position.Line, request.Position.Character) is not { } rename)
            throw new LocalRpcException("Place the caret on a declared OData variable or named request.") { ErrorCode = -32602 };
        if (rename.Validate(request.NewName ?? "") is { } error)
            throw new LocalRpcException(error) { ErrorCode = -32602 };
        if (request.NewName == rename.Active.Name) return null;

        cancellationToken.ThrowIfCancellationRequested();
        var edits = rename.Occurrences.Select(occurrence => new TextEdit(RenameRange(occurrence), request.NewName ?? "")).ToArray();
        if (versionedWorkspaceEdits)
            return new(DocumentChanges: [new(new(uri, document.Version), edits)]);
        return new(Changes: new(StringComparer.Ordinal) { [uri] = edits });
    }

    private static Range RenameRange(ODataRenameOccurrence occurrence) =>
        new(new(occurrence.Line, occurrence.Column), new(occurrence.Line, occurrence.Column + occurrence.Name.Length));

    public sealed record RenameRequest(DocumentIdentifier TextDocument, Position Position, string? NewName);
    public sealed record CodeActionRequest(DocumentIdentifier TextDocument, Range Range);
    private sealed record RequestSection(string Name, string Method, int StartLine, int Line, int EndLine);
}
