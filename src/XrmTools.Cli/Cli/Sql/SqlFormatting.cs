namespace XrmTools.Cli.Sql;

using System.Text;
using XrmTools.Sql;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;

internal static class SqlFormatting
{
    internal static string Format(string source, FormattingOptions options)
    {
        var tokens = DataverseSqlCompiler.Classify(source);
        var output = new StringBuilder(source.Length + 16);
        var firstNewline = source.AsSpan().IndexOfAny('\r', '\n');
        var newline = firstNewline >= 0 && source[firstNewline] == '\r'
            ? firstNewline + 1 < source.Length && source[firstNewline + 1] == '\n' ? "\r\n" : "\r"
            : "\n";
        var indent = options.InsertSpaces ? new string(' ', Math.Clamp(options.TabSize, 1, 16)) : "\t";
        int end = 0;
        int depth = 0;
        bool awaitingRangeSeparator = false;
        ReadOnlySpan<char> previous = default;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var text = source.AsSpan(token.Offset, token.Length);
            bool rangeSeparator = token.Color == SqlColor.Keyword && awaitingRangeSeparator && Is(text, "AND");
            if (rangeSeparator) awaitingRangeSeparator = false;
            else if (token.Color == SqlColor.Keyword && Is(text, "BETWEEN")) awaitingRangeSeparator = true;
            if (i != 0 && token.Color == SqlColor.Keyword && !rangeSeparator && IsClause(text, previous))
            {
                output.Append(newline);
                if (IsConnector(text))
                    for (int level = 0; level <= depth; level++) output.Append(indent);
            }
            else output.Append(source.AsSpan(end, token.Offset - end));

            if (token.Color == SqlColor.Keyword)
                foreach (char character in text) output.Append(char.ToUpperInvariant(character));
            else output.Append(text);
            if (token.Color == SqlColor.Operator && text.Length == 1)
            {
                if (text[0] == '(') depth++;
                else if (text[0] == ')') depth--;
            }
            previous = text;
            end = token.Offset + token.Length;
        }
        return output.Append(source.AsSpan(end)).ToString();
    }

    internal static FoldingRange[] Fold(string source)
    {
        var tokens = DataverseSqlCompiler.Classify(source);
        var ranges = new List<FoldingRange>();
        int? clauseLine = null;
        int offset = 0;
        int line = 0;
        int previousEndLine = 0;
        ReadOnlySpan<char> previous = default;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var text = source.AsSpan(token.Offset, token.Length);
            AdvanceTo(token.Offset);
            int startLine = line;
            if (token.Color == SqlColor.Keyword && (i == 0 || IsClause(text, previous) && !IsConnector(text)))
            {
                if (clauseLine is { } start) Add(start, previousEndLine, null);
                clauseLine = startLine;
            }
            AdvanceTo(token.Offset + token.Length);
            if (token.Color == SqlColor.Comment) Add(startLine, line, "comment");
            previousEndLine = line;
            previous = text;
        }
        if (clauseLine is { } last) Add(last, previousEndLine, null);
        return ranges.OrderBy(range => range.StartLine).ToArray();

        void AdvanceTo(int end)
        {
            for (; offset < end; offset++)
            {
                if (source[offset] == '\r' || source[offset] == '\n' && (offset == 0 || source[offset - 1] != '\r'))
                    line++;
            }
        }

        void Add(int start, int end, string? kind)
        {
            if (end > start) ranges.Add(new(start, end, kind));
        }
    }

    private static bool IsClause(ReadOnlySpan<char> token, ReadOnlySpan<char> previous) =>
        Is(token, "FROM") || Is(token, "WHERE") || Is(token, "HAVING") || IsConnector(token) || Is(token, "GROUP") || Is(token, "ORDER") ||
        Is(token, "INNER") || Is(token, "LEFT") ||
        Is(token, "JOIN") && !Is(previous, "INNER") && !Is(previous, "LEFT") && !Is(previous, "OUTER");

    private static bool IsConnector(ReadOnlySpan<char> value) => Is(value, "AND") || Is(value, "OR");

    private static bool Is(ReadOnlySpan<char> value, string keyword) => value.Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase);
}
