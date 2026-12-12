#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;
using System.Linq;

internal static class FetchXmlClosingTag
{
    internal static string? GetInsertion(string text, int caret)
    {
        if (caret <= 0 || caret > text.Length || text[caret - 1] != '>' ||
            caret > 1 && text[caret - 2] == '/')
            return null;

        var root = Parser.ParseText(text).RootSyntax?.AsNode;
        if (root is null)
            return null;

        var typedCharacter = caret - 1;
        foreach (var node in root.DescendantNodesAndSelf(node =>
            node.FullSpan.Start <= typedCharacter && typedCharacter < node.FullSpan.End))
        {
            if (node is not XmlElementSyntax element)
                continue;

            var start = element.StartTag;
            if (start.GreaterThanToken.Span.End != caret || !HasCompleteStartTag(start))
                continue;

            if (HasMatchingEndTag(element) && !HasUnclosedAncestorWithSameName(element))
                return null;

            return "</" + start.Name + ">";
        }

        return null;
    }

    internal static (string Text, int CaretOffset)? GetLineBreak(
        string text, int caret, string newline, int indentSize, int tabSize, bool useSpaces)
    {
        if (caret <= 0 || caret >= text.Length || text[caret - 1] != '>' || text[caret] != '<')
            return null;

        var root = Parser.ParseText(text).RootSyntax?.AsNode;
        if (root is null)
            return null;

        foreach (var node in root.DescendantNodesAndSelf(node =>
            node.FullSpan.Start < caret && caret < node.FullSpan.End))
        {
            if (node is not XmlElementSyntax element ||
                element.StartTag.GreaterThanToken.Span.End != caret ||
                element.EndTag.LessThanSlashToken.SpanStart != caret ||
                element.EndTag.GreaterThanToken.Width != 1 ||
                !HasMatchingEndTag(element) || !HasCompleteStartTag(element.StartTag))
                continue;

            var lineStart = element.StartTag.LessThanToken.SpanStart;
            while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n'))
                lineStart--;

            var indentEnd = lineStart;
            var column = 0;
            while (indentEnd < text.Length && text[indentEnd] is ' ' or '\t')
            {
                column += text[indentEnd] == '\t' ? tabSize - column % tabSize : 1;
                indentEnd++;
            }

            var indent = text.Substring(lineStart, indentEnd - lineStart);
            var childColumn = column + indentSize;
            var tabs = useSpaces ? 0 : childColumn / tabSize - column / tabSize;
            var spaces = tabs == 0 ? indentSize : childColumn % tabSize;
            var childLine = newline + indent + new string('\t', tabs) + new string(' ', spaces);
            return (childLine + newline + indent, childLine.Length);
        }

        return null;
    }

    private static bool HasCompleteStartTag(XmlElementStartTagSyntax start) =>
        start.GreaterThanToken.Width == 1 && !start.ContainsDiagnostics && start.NameNode.Width > 0 &&
        !start.AttributesNode.Any(attribute => attribute.Equals.Width == 0 ||
            attribute.ValueNode.StartQuoteToken.Width == 0 || attribute.ValueNode.EndQuoteToken.Width == 0);

    private static bool HasMatchingEndTag(XmlElementSyntax element) =>
        element.EndTag.LessThanSlashToken.Width > 0 && element.EndTag.Name == element.Name;

    private static bool HasUnclosedAncestorWithSameName(XmlElementSyntax element)
    {
        // Recovery can associate an existing closing tag with the newly typed element
        // when an enclosing element has the same name.
        for (var parent = element.ParentElement; parent is not null; parent = parent.Parent)
        {
            if (parent.AsNode is XmlElementSyntax ancestor && ancestor.Name == element.Name && !HasMatchingEndTag(ancestor))
                return true;
        }
        return false;
    }
}
