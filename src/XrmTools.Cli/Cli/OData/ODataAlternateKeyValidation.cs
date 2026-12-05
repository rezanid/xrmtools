namespace XrmTools.Cli;

internal sealed record ODataAlternateKeyValidation(string EntitySet, UrlSpan Span, ODataExpression[] Arguments)
{
    public static ODataAlternateKeyValidation? Find(ODataUrlSyntax syntax, string text, int index, DataverseODataSchema schema)
    {
        if (index >= syntax.Path.Count) return null;
        var segment = syntax.Path[index];
        if (segment.Arguments is not { } span ||
            segment.ArgumentExpressions is not { Length: > 0 } arguments ||
            !(span.Slice(text).EndsWith(")") || span.Slice(text).EndsWith("%29", StringComparison.Ordinal)))
            return null;
        foreach (var argument in arguments)
            if (argument is not { Kind: ODataExpressionKind.NamedArgument, Left.Kind: ODataExpressionKind.Name,
                    Right.Kind: ODataExpressionKind.Literal or ODataExpressionKind.Placeholder or ODataExpressionKind.Name })
                return null;

        string entitySet = Decode(segment.Name, text);
        return schema.GetKeyShape(entitySet) is null ? null : new(entitySet, span, arguments);
    }

    public ODataUrlError? Check(DataverseODataSchema.EntityShape shape, DataverseAlternateKeys metadata, string text)
    {
        if (!metadata.TryGetCompleteGroups(EntitySet, out var groups)) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in Arguments)
        {
            var nameSpan = argument.Left!.Head;
            string name = Decode(nameSpan, text);
            if (!names.Add(name))
                return new(nameSpan, $"Key column '{name}' is specified more than once.");
        }

        if (shape.Keys.Length == names.Count && shape.Keys.All(key =>
                names.Contains(key.Name) || key.Alias is { } alias && names.Contains(alias)))
            return null;

        string[]? missing = null;
        foreach (var group in groups)
        {
            if (group.Length < names.Count) continue;
            var columns = group.Select(name => DataverseAlternateKeys.WireName(shape, name)).ToArray();
            if (!names.IsSubsetOf(columns)) continue;
            if (columns.Length == names.Count) return null;
            if (missing is null || columns.Length - names.Count < missing.Length)
                missing = columns.Where(name => !names.Contains(name)).ToArray();
        }

        return missing is { Length: > 0 }
            ? new(Span, $"Incomplete alternate key. Add {string.Join(", ", missing)}.")
            : new(Span, $"The key columns do not match a declared key on '{EntitySet}'.");
    }

    private static string Decode(UrlSpan span, string text) => Uri.UnescapeDataString(span.Slice(text).ToString());
}
