namespace XrmTools.Cli;

internal readonly record struct ODataArgumentCompletion(UrlSpan Replacement, bool AppendEquals, string[] UsedNames)
{
    public static ODataArgumentCompletion? Find(string text, int offset, ODataPathSegment segment)
    {
        if (segment.Arguments is not { } arguments || !arguments.ContainsCaret(offset)) return null;
        var source = arguments.Slice(text);
        var lexer = new ODataUrlLexer(source, 0);
        int caret = offset - arguments.Start;
        int slotStart = lexer.Next().Span.End;
        if (caret < slotStart) return null;

        var first = lexer.Next();
        while (true)
        {
            if (caret <= first.Span.Start && first.Kind is ODataTokenKind.End or ODataTokenKind.Close or ODataTokenKind.Comma)
                return Create(new(offset, offset), appendEquals: true);

            var next = first.Kind == ODataTokenKind.End ? first : lexer.Next();
            if (first.Kind == ODataTokenKind.Word && first.Span.ContainsCaret(caret) &&
                next.Kind is ODataTokenKind.Equals or ODataTokenKind.End or ODataTokenKind.Close or ODataTokenKind.Comma &&
                IsKeyName(source[first.Span.Start..first.Span.End]))
                return Create(new(arguments.Start + first.Span.Start, arguments.Start + first.Span.End),
                    appendEquals: next.Kind != ODataTokenKind.Equals);

            if (first.Kind is ODataTokenKind.End or ODataTokenKind.Close || caret < first.Span.End) return null;
            if (first.Kind == ODataTokenKind.Comma)
            {
                first = next;
                continue;
            }

            // String literals and placeholders are single tokens. Only a comma at
            // argument depth zero can start a new argument name.
            int depth = first.Kind == ODataTokenKind.Open ? 1 : 0;
            while (next.Span.End <= caret && next.Kind != ODataTokenKind.End)
            {
                if (depth == 0 && next.Kind is ODataTokenKind.Comma or ODataTokenKind.Close) break;
                if (next.Kind == ODataTokenKind.Open) depth++;
                if (next.Kind == ODataTokenKind.Close) depth--;
                next = lexer.Next();
            }
            if (next.Kind != ODataTokenKind.Comma || depth != 0 || next.Span.End > caret) return null;
            first = lexer.Next();
        }

        ODataArgumentCompletion Create(UrlSpan replacement, bool appendEquals)
        {
            List<string>? used = null;
            foreach (var argument in segment.ArgumentExpressions ?? [])
                if (argument is { Kind: ODataExpressionKind.NamedArgument, Left: { } key } && key.Head != replacement)
                    (used ??= []).Add(Uri.UnescapeDataString(key.Head.Slice(text).ToString()));
            return new(replacement, appendEquals, used?.ToArray() ?? []);
        }
    }

    public QueryCompletion[] GetKeyItems(DataverseODataSchema.EntityShape shape, string[][] groups, ReadOnlySpan<char> prefix)
    {
        var items = new List<QueryCompletion>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var (replacement, appendEquals, usedNames) = this;
        if (shape.Keys.Length > 0) AddGroup(shape.Keys.Select(static key => key.Alias ?? key.Name).ToArray(), "Primary key", prefix);
        foreach (var group in groups)
        {
            AddGroup(group.Select(name => DataverseAlternateKeys.WireName(shape, name)).ToArray(), "Alternate key", prefix);
            if (items.Count == ODataCompletionContext.Limit) break;
        }
        return items.ToArray();

        void AddGroup(string[] group, string detail, ReadOnlySpan<char> filter)
        {
            foreach (var used in usedNames)
                if (!group.Contains(used, StringComparer.Ordinal)) return;
            foreach (var key in group)
            {
                if (items.Count == ODataCompletionContext.Limit) break;
                if (!key.AsSpan().StartsWith(filter, StringComparison.OrdinalIgnoreCase) ||
                    usedNames.Contains(key, StringComparer.Ordinal) || !seen.Add(key))
                    continue;
                items.Add(new(key, detail, replacement, appendEquals ? key + "=" : key, "column"));
            }
        }
    }

    private static bool IsKeyName(ReadOnlySpan<char> name)
    {
        for (int i = 0; i < name.Length;)
        {
            char character = ODataUrlLexer.ReadCharacter(name, i, out int width);
            if (character != '_' && !(i == 0 ? char.IsAsciiLetter(character) : char.IsAsciiLetterOrDigit(character))) return false;
            i += width;
        }
        return !name.IsEmpty && !ODataUrlSyntax.TextEquals(name, "true") &&
            !ODataUrlSyntax.TextEquals(name, "false") && !ODataUrlSyntax.TextEquals(name, "null") &&
            !ODataUrlSyntax.TextEquals(name, "INF") && !ODataUrlSyntax.TextEquals(name, "NaN");
    }
}
