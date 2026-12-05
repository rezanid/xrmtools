namespace XrmTools.Cli;

internal readonly record struct ODataPathSegment(UrlSpan Name, UrlSpan? Arguments, ODataExpression[]? ArgumentExpressions = null);

internal enum ODataOptionKind
{
    Other, Select, Expand, Filter, OrderBy, Compute, Search, Apply, Alias, Scalar
}

internal readonly record struct ODataQueryOption(UrlSpan Name, UrlSpan? Value,
    ODataOptionKind Kind, ODataProjectionItem[]? Projection = null, ODataExpression[]? Expressions = null);

internal readonly record struct ODataProjectionItem(UrlSpan Span, ODataPathSegment[] Path, ODataOptionGroup? Group);
internal sealed record ODataOptionGroup(UrlSpan Span, ODataQueryOption[] Options, bool IsClosed);

internal enum ODataExpressionKind
{
    Name, Literal, Placeholder, Parenthesized, Unary, Binary, Member, Call, NamedArgument, Lambda, Missing
}

internal sealed record ODataExpression(ODataExpressionKind Kind, UrlSpan Span, UrlSpan Head,
    ODataExpression? Left = null, ODataExpression? Right = null, ODataExpression[]? Items = null);

internal readonly record struct ODataUrlError(UrlSpan Span, string Message);

internal sealed record ODataUrlSyntax(int PathStart, List<ODataPathSegment> Path, List<ODataQueryOption> Query,
    IReadOnlyList<ODataUrlError> Errors)
{
    public static ODataUrlSyntax Parse(string text) => new ODataUrlParser(text).Parse();

    public static int FindPathStart(ReadOnlySpan<char> text)
    {
        int authorityStart = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
            : text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (authorityStart == 0) return 0;
        int end = text[authorityStart..].IndexOfAny('/', '?', '#');
        return end < 0 ? text.Length : authorityStart + end;
    }

    public static bool TextEquals(ReadOnlySpan<char> text, string expected)
    {
        if (text.SequenceEqual(expected)) return true;
        if (text.IndexOf('%') < 0) return false;
        int index = 0;
        foreach (char character in expected)
        {
            if (index >= text.Length || ODataUrlLexer.ReadCharacter(text, index, out int width) != character)
                return false;
            index += width;
        }
        return index == text.Length;
    }
}
