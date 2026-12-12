using Microsoft.Language.Xml;

namespace XrmTools.Cli.FetchXml;

internal static class FetchXmlFormatter
{
    internal static List<(TextSpan Span, string Text)> Format(XmlDocumentSyntax document, string source,
        string indent, string newline, TextSpan selection, CancellationToken token)
    {
        var edits = new List<(TextSpan, string)>();
        if (document.RootSyntax is null)
            return edits;

        var pending = new Stack<(XmlElementSyntax Element, int Depth)>();
        var lineIndents = new List<string> { newline };
        int previous = 0;
        foreach (var node in document.ChildNodes)
        {
            if (node.Span.Length == 0 || IsWhitespace(node.SpanStart, node.Span.End))
                continue;
            EditGap(previous, node.SpanStart, 0, leading: previous == 0);
            previous = node.Span.End;
            if (node is XmlElementSyntax root) pending.Push((root, 0));
        }

        while (pending.TryPop(out var entry))
        {
            token.ThrowIfCancellationRequested();
            var (element, depth) = entry;
            if (element.Name is "value" or "param" ||
                ((IXmlElementSyntax)element).Attributes.Any(attribute =>
                    attribute.NameNode.FullName == "xml:space" && attribute.Value == "preserve") ||
                element.Content.Any(node => !IsStructural(node) && !IsWhitespace(node.SpanStart, node.Span.End)))
                continue;

            var start = element.StartTag.GreaterThanToken.Span.End;
            previous = start;
            foreach (var node in element.Content)
            {
                if (!IsStructural(node)) continue;
                EditGap(previous, node.SpanStart, depth + 1);
                previous = node.Span.End;
                if (node is XmlElementSyntax child) pending.Push((child, depth + 1));
            }
            if (previous != start)
                EditGap(previous, element.EndTag.LessThanSlashToken.SpanStart, depth);
        }

        edits.Sort(static (left, right) => left.Item1.Start.CompareTo(right.Item1.Start));
        return edits;

        bool IsWhitespace(int start, int end)
        {
            foreach (var character in source.AsSpan(start, end - start))
            {
                if (character is not (' ' or '\t' or '\r' or '\n'))
                    return false;
            }
            return true;
        }

        void EditGap(int start, int end, int depth, bool leading = false)
        {
            if (end >= selection.End || end < start || !IsWhitespace(start, end))
                return;

            var indentationOnly = false;
            if (start < selection.Start)
            {
                // A whole-line selection can begin after the newline in this gap.
                if (selection.Start > end || source[selection.Start - 1] is not ('\r' or '\n') ||
                    source.AsSpan(selection.Start, end - selection.Start).IndexOfAny('\r', '\n') >= 0)
                    return;
                start = selection.Start;
                indentationOnly = true;
            }

            while (lineIndents.Count <= depth)
                lineIndents.Add(lineIndents[^1] + indent);
            var desired = leading ? "" : lineIndents[depth];
            var replacement = indentationOnly && !leading ? desired.AsSpan(newline.Length) : desired.AsSpan();
            if (!source.AsSpan(start, end - start).SequenceEqual(replacement))
                edits.Add((new(start, end - start), indentationOnly ? replacement.ToString() : desired));
        }
    }

    private static bool IsStructural(SyntaxNode node) =>
        node is XmlElementSyntax or XmlEmptyElementSyntax or XmlCommentSyntax ||
        node.Kind == SyntaxKind.XmlProcessingInstruction;
}
