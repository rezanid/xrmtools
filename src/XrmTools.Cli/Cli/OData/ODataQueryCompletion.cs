namespace XrmTools.Cli;

internal readonly record struct QueryCompletion(string Name, string Detail, UrlSpan Replacement, string NewText,
    string? Symbol = null, int? Kind = null, string? FilterText = null, string? SnippetText = null,
    bool AllowCommitCharacters = true);

internal static class ODataQueryCompletion
{
    private static readonly (string Name, string Detail) Select = ("$select", "Choose which columns to return");
    private static readonly (string Name, string Detail) Filter = ("$filter", "Limit which rows are returned");
    private static readonly (string Name, string Detail) Expand = ("$expand", "Include related records");
    private static readonly (string Name, string Detail) OrderBy = ("$orderby", "Sort the results");
    private static readonly (string Name, string Detail)[] Options =
    [
        Select, Filter, Expand,
        OrderBy,
        ("$top", "Limit the number of results"),
        ("$count", "Include the total row count"),
        ("$apply", "Group or aggregate the results")
    ];
    private static readonly (string Name, string Detail)[] ExpandOptions = [Select, Filter, Expand];
    private static readonly (string Name, string Detail)[] SortableExpandOptions = [Select, Filter, Expand, OrderBy];
    private static readonly (string Name, string Detail)[] TerminalExpandOptions = [Filter];

    public static QueryCompletion[] GetItems(string target, int offset, ODataUrlSyntax? syntax = null)
    {
        if ((uint)offset > (uint)target.Length) return [];
        syntax ??= ODataUrlSyntax.Parse(target);
        return GetOptions(target, offset, syntax.Query, Options);
    }

    private static QueryCompletion[] GetOptions(string target, int offset, IReadOnlyList<ODataQueryOption> options,
        (string Name, string Detail)[] candidates, bool insideExpand = false)
    {
        for (int index = 0; index < options.Count; index++)
        {
            var option = options[index];
            if (option.Value is { } value && value.ContainsCaret(offset))
                return option.Kind switch
                {
                    ODataOptionKind.Expand => GetExpandOption(target, option.Projection, offset, allowOrderBy: !insideExpand),
                    ODataOptionKind.OrderBy when Array.IndexOf(candidates, OrderBy) >= 0 =>
                        ODataOrderByCompletion.GetDirectionItems(target, option, offset),
                    _ => []
                };

            if (offset < option.Name.Start || offset > option.Name.End) continue;
            var replacement = ReplacementSpan(option.Name, target, offset);
            var name = replacement.Slice(target);
            // Leave aliases, placeholders and other parameters to their own completion sources.
            if (!IsKeywordName(name)) return [];
            var prefix = name[..(offset - replacement.Start)];
            var items = new List<QueryCompletion>();
            foreach (var (candidate, detail) in candidates)
            {
                if (!HasPrefix(candidate, prefix) || IsUsed(candidate, index))
                    continue;
                items.Add(new(candidate, detail, replacement, option.Value is null ? candidate + "=" : candidate));
            }
            return items.ToArray();
        }
        return [];

        bool IsUsed(string candidate, int active)
        {
            for (int i = 0; i < options.Count; i++)
                if (i != active && ODataUrlSyntax.TextEquals(options[i].Name.Slice(target), candidate))
                    return true;
            return false;
        }
    }

    private static QueryCompletion[] GetExpandOption(string target, ODataProjectionItem[]? projection, int offset, bool allowOrderBy)
    {
        if (projection is null) return [];
        foreach (var item in projection)
        {
            if (item.Path.Length == 0 || item.Group is not { } group || !group.Span.ContainsCaret(offset)) continue;
            var terminal = item.Path[^1].Name.Slice(target);
            return GetOptions(target, offset, group.Options,
                ODataUrlSyntax.TextEquals(terminal, "$ref") || ODataUrlSyntax.TextEquals(terminal, "$count")
                    ? TerminalExpandOptions
                    : allowOrderBy && ODataOrderByCompletion.AllowsOrderBy(target, item, group) ? SortableExpandOptions : ExpandOptions,
                insideExpand: true);
        }
        return [];
    }

    private static UrlSpan ReplacementSpan(UrlSpan span, string text, int offset) =>
        span.Slice(text).Trim().IsEmpty ? new(offset, offset) : span;

    private static bool IsKeywordName(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return true;
        if (ODataUrlLexer.ReadCharacter(text, 0, out int index) != '$') return false;
        while (index < text.Length)
        {
            if (ODataUrlLexer.ReadCharacter(text, index, out int width) is < 'a' or > 'z') return false;
            index += width;
        }
        return true;
    }

    private static bool HasPrefix(string keyword, ReadOnlySpan<char> prefix)
    {
        int index = 0, position = 0;
        while (position < prefix.Length)
        {
            if (index >= keyword.Length || ODataUrlLexer.ReadCharacter(prefix, position, out int width) != keyword[index++])
                return false;
            position += width;
        }
        return true;
    }
}
