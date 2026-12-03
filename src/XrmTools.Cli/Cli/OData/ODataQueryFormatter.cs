using System.Text;
using XrmTools.OData;

namespace XrmTools.Cli;

internal static class ODataQueryFormatter
{
    private const int LineWidth = 100;

    public static string? Format(string target, ODataUrlSyntax syntax, string baseIndent,
        string indent, int tabSize, string newline, int firstColumn)
    {
        int baseWidth = IndentWidth(baseIndent, tabSize);
        if (syntax.Query.Count == 0 || !HasValues(syntax.Query, target)) return null;
        if (target.Length + firstColumn + baseWidth - baseIndent.Length <= LineWidth) return target;

        var lexer = new ODataUrlLexer(target.AsSpan(), syntax.PathStart);
        var question = lexer.Next();
        while (question.Kind is not (ODataTokenKind.End or ODataTokenKind.Question))
            question = lexer.Next();
        if (question.Kind != ODataTokenKind.Question || question.IsEncoded) return null;

        var breaks = new SortedDictionary<int, int> { [question.Span.Start] = 1 };
        int indentWidth = IndentWidth(indent, tabSize);
        for (int i = 0; i < syntax.Query.Count; i++)
        {
            if (i > 0) breaks[syntax.Query[i - 1].Value!.Value.End] = 1;
            FormatOption(syntax.Query[i], 1);
        }

        var result = new StringBuilder(target.Length);
        int start = 0;
        foreach (var (position, level) in breaks)
        {
            result.Append(target.AsSpan(start, position - start).TrimEnd()).Append(newline).Append(baseIndent);
            for (int i = 0; i < level; i++) result.Append(indent);
            start = position;
        }
        result.Append(target.AsSpan(start));
        string formatted = result.ToString();

        // The document parser must fold these breaks back to the exact original request target.
        var requests = ODataDocument.Parse(baseIndent + "GET " + formatted).Requests;
        return requests.Count == 1 && requests[0].Error is null && requests[0].Target == target ? formatted : null;

        void FormatOption(ODataQueryOption option, int level)
        {
            if (option.Kind == ODataOptionKind.Expand && option.Projection is { } projection)
            {
                foreach (var item in projection)
                {
                    if (item.Group is not { IsClosed: true } group) continue;
                    foreach (var child in group.Options)
                    {
                        breaks[child.Name.Start] = level + 1;
                        FormatOption(child, level + 1);
                    }
                    breaks[group.Span.End] = level;
                }
            }
            else if (option.Kind == ODataOptionKind.Filter && option.Expressions is [{ } filter] &&
                filter.Span.End - option.Name.Start + baseWidth + (level * indentWidth) > LineWidth)
            {
                BreakLogicalExpression(filter, level + 1, breaks, target);
            }
        }
    }

    private static void BreakLogicalExpression(ODataExpression filter, int level,
        SortedDictionary<int, int> breaks, string target)
    {
        var pending = new Stack<ODataExpression>();
        pending.Push(filter);
        while (pending.TryPop(out var expression))
        {
            if (expression is not { Kind: ODataExpressionKind.Binary, Left: { } left, Right: { } right } ||
                expression.Head.Slice(target) is not ("and" or "or")) continue;
            if (expression.Head.Start > 0 && target[expression.Head.Start - 1] == ' ')
                breaks[expression.Head.Start] = level;
            pending.Push(right);
            pending.Push(left);
        }
    }

    private static bool HasValues(IReadOnlyList<ODataQueryOption> options, string target)
    {
        foreach (var option in options)
        {
            if (option.Value is not { } value || value.Slice(target).Trim().IsEmpty) return false;
            if (option.Projection is not { } projection) continue;
            foreach (var item in projection)
                if (item.Group is { } group && (!group.IsClosed || !HasValues(group.Options, target)))
                    return false;
        }
        return true;
    }

    private static int IndentWidth(string indent, int tabSize)
    {
        int width = 0;
        foreach (char character in indent)
            width += character == '\t' ? tabSize - width % tabSize : 1;
        return width;
    }
}
