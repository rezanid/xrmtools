namespace XrmTools.Cli;

internal readonly record struct ODataOrderByCompletion(ODataUrlSyntax Syntax, int RootIndex,
    ODataPathSegment[] Expansion, ODataExpression? Receiver, ODataExpression[] Terms, ODataExpression ActiveTerm)
{
    public static ODataCompletionContext? Find(ODataUrlSyntax syntax, string text, int rootIndex, int offset)
    {
        foreach (var option in syntax.Query)
        {
            if (option.Value is not { } value || !value.ContainsCaret(offset)) continue;
            if (option.Kind == ODataOptionKind.OrderBy) return FindColumn(option, []);
            if (option.Kind != ODataOptionKind.Expand || option.Projection is not { } projection) continue;

            foreach (var item in projection)
            {
                if (item.Path.Length == 0 || item.Group is not { } group || !group.Span.ContainsCaret(offset) ||
                    !AllowsOrderBy(text, item, group)) continue;
                foreach (var nested in group.Options)
                    if (nested.Kind == ODataOptionKind.OrderBy) return FindColumn(nested, item.Path);
            }
        }
        return null;

        ODataCompletionContext? FindColumn(ODataQueryOption option, ODataPathSegment[] expansion)
        {
            if (option.Value is not { } value || !value.ContainsCaret(offset) || option.Expressions is not { } expressions)
                return null;
            foreach (var item in expressions)
            {
                var term = SortExpression(item, text);
                if (term.Kind == ODataExpressionKind.Missing && offset <= term.Span.Start &&
                    new ODataUrlLexer(text.AsSpan(), offset).Next().Span.Start == term.Span.Start)
                    return Create(new(offset, offset), null, item);
                if (term.Kind == ODataExpressionKind.Name && term.Head.ContainsCaret(offset))
                    return Create(term.Head, null, item);
                if (term is { Kind: ODataExpressionKind.Member, Left: { } receiver, Right: { } member } &&
                    member.Kind is ODataExpressionKind.Name or ODataExpressionKind.Missing &&
                    offset >= term.Head.End && offset <= member.Head.End)
                    return Create(offset < member.Head.Start ? new(offset, offset) : member.Head, receiver, item);
            }
            return null;

            ODataCompletionContext Create(UrlSpan replacement, ODataExpression? receiver, ODataExpression activeTerm) =>
                new(replacement, null, OrderBy: new(syntax, rootIndex, expansion, receiver, expressions, activeTerm));
        }
    }

    public static bool AllowsOrderBy(string text, ODataProjectionItem item, ODataOptionGroup group)
    {
        var terminal = item.Path[^1].Name.Slice(text);
        return !ODataUrlSyntax.TextEquals(terminal, "$ref") && !ODataUrlSyntax.TextEquals(terminal, "$count") &&
            !Array.Exists(group.Options, option => option.Kind == ODataOptionKind.Expand);
    }

    public QueryCompletion[] GetItems(DataverseODataSchema schema, string text, ReadOnlySpan<char> prefix, UrlSpan replacement)
    {
        var binder = new ODataSchemaBinding(schema, text);
        if (binder.BindPath(Syntax, RootIndex, Syntax.Path.Count, out var resource) is not null ||
            binder.BindSegments(Expansion, 0, Expansion.Length, ref resource) is not null ||
            resource is not { IsCollection: true } collection)
            return [];

        if (Receiver is { } receiver &&
            (binder.BindExpression(collection with { IsCollection = false }, receiver, out resource) is not null ||
                resource is not { IsCollection: false }))
            return [];

        return resource is { } target && schema.GetShape(target.Type) is { } shape
            ? ODataCompletionContext.GetColumnItems(shape.Columns, prefix, replacement, GetUsedColumns(text)) : [];
    }

    private HashSet<string>? GetUsedColumns(string text)
    {
        HashSet<string>? used = null;
        if (Terms.Length <= 1) return used;
        string? receiverPath = Receiver is null ? null : Uri.UnescapeDataString(Receiver.Span.Slice(text).ToString());
        foreach (var item in Terms)
        {
            if (ReferenceEquals(item, ActiveTerm)) continue;
            var term = SortExpression(item, text);
            if (term is { Kind: ODataExpressionKind.Member, Left: { } receiver, Right: { } member } &&
                receiverPath is not null &&
                string.Equals(Uri.UnescapeDataString(receiver.Span.Slice(text).ToString()), receiverPath, StringComparison.OrdinalIgnoreCase))
            {
                term = member;
            }
            else if (receiverPath is not null) continue;

            if (term.Kind == ODataExpressionKind.Name)
                (used ??= new(StringComparer.OrdinalIgnoreCase)).Add(Uri.UnescapeDataString(term.Head.Slice(text).ToString()));
        }
        return used;
    }

    public static QueryCompletion[] GetDirectionItems(string text, ODataQueryOption option, int offset)
    {
        if (option.Expressions is not { } expressions) return [];
        foreach (var item in expressions)
        {
            var term = SortExpression(item, text);
            if (term.Kind == ODataExpressionKind.Missing || offset <= term.Span.End) continue;
            var next = new ODataUrlLexer(text.AsSpan(), term.Span.End).Next();
            if (next.Span.Start == term.Span.End) continue;

            UrlSpan? replacement = next.Kind switch
            {
                ODataTokenKind.Word when next.Span.ContainsCaret(offset) => next.Span,
                ODataTokenKind.End or ODataTokenKind.Comma or ODataTokenKind.Ampersand or ODataTokenKind.Semicolon
                    or ODataTokenKind.Close or ODataTokenKind.Fragment when offset <= next.Span.Start => new(offset, offset),
                _ => null
            };
            if (replacement is not { } span) continue;

            var prefix = text.AsSpan(span.Start, offset - span.Start);
            var items = new List<QueryCompletion>(2);
            if ("asc".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                items.Add(new("asc", "Sort ascending", span, "asc"));
            if ("desc".AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                items.Add(new("desc", "Sort descending", span, "desc"));
            return items.ToArray();
        }
        return [];
    }

    internal static ODataExpression SortExpression(ODataExpression item, string text) =>
        item is { Kind: ODataExpressionKind.Unary, Left: { } term } &&
        (ODataUrlSyntax.TextEquals(item.Head.Slice(text), "asc") || ODataUrlSyntax.TextEquals(item.Head.Slice(text), "desc"))
            ? term : item;
}
