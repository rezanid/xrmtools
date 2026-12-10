#nullable enable
namespace XrmTools.OData;

using System;
using System.Text;

internal static class ODataContinuationIndent
{
    public static string? GetIndentation(Func<int, string> getLine, int line, string indent)
    {
        if (line <= 0) return null;
        string previousLine = getLine(line - 1);
        if (string.IsNullOrWhiteSpace(previousLine)) return null;

        int first = line - 1;
        while (first > 0 && !ODataSyntax.IsHeading(getLine(first).TrimStart())) first--;
        var source = new StringBuilder();
        for (int i = first; i < line; i++) source.AppendLine(getLine(i));

        string? target = null;
        ODataTargetPart[] parts = [];
        ODataDocument.Parse(source.ToString(), requestTarget: (_, method, url, targetParts) =>
        {
            if (method == "GET" && targetParts[targetParts.Length - 1].Line == line - first - 1)
            {
                target = url;
                parts = targetParts;
            }
        });
        if (target is null) return null;

        var requestLine = getLine(first + parts[0].Line);
        var firstPart = parts[0];
        if (requestLine.Substring(firstPart.Column + firstPart.Length).Trim().Length != 0) return null;

        string baseIndent = LeadingWhitespace(requestLine);
        string? optionIndent = null;
        for (int i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (target[part.Offset] is '?' or '&')
                optionIndent = getLine(first + part.Line).Substring(0, part.Column);
        }

        string next = getLine(line).TrimStart();
        bool hasQuery = ODataSyntax.HasTargetQuery(target);
        if (next.Length == 0) next = hasQuery ? "column" : "?";
        string queryIndent = optionIndent ?? baseIndent;
        string previousIndent = LeadingWhitespace(previousLine);
        string desired = next[0] switch
        {
            '?' or '&' => optionIndent ?? baseIndent + indent,
            ')' when queryIndent.Length > 0 => queryIndent,
            _ => previousIndent.Length > queryIndent.Length ? previousIndent : queryIndent + indent
        };
        var lastPart = parts[parts.Length - 1];
        string previous = target.Substring(lastPart.Offset, lastPart.Length);
        return ODataSyntax.TryContinueTarget(previous, next, desired.Length, queryIndent.Length,
            hasQuery, out _, out _) ? desired : null;
    }

    public static int Columns(string indent, int tabSize)
    {
        int column = 0;
        foreach (char character in indent)
            column += character == '\t' ? tabSize - column % tabSize : 1;
        return column;
    }

    private static string LeadingWhitespace(string line) => line.Substring(0, line.Length - line.TrimStart().Length);
}
