#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;

internal enum FetchXmlCompletionKind
{
    ElementName,
    ClosingElementName,
    AttributeName,
    AttributeValue,
    ConditionValue
}

internal readonly struct FetchXmlCompletionContext(
    IXmlElementSyntax element, TextSpan span, FetchXmlCompletionKind kind, string? attributeName = null)
{
    internal IXmlElementSyntax Element { get; } = element;
    internal TextSpan Span { get; } = span;
    internal FetchXmlCompletionKind Kind { get; } = kind;
    internal string? AttributeName { get; } = attributeName;

    internal static FetchXmlCompletionContext? Find(XmlDocumentSyntax document, string text, int offset)
    {
        var root = document.RootSyntax?.AsNode;
        if (root is null)
            return null;

        int closingNameStart = offset;
        while (closingNameStart > 0 && IsNameCharacter(text[closingNameStart - 1]))
            closingNameStart--;
        if (closingNameStart >= 2 && text[closingNameStart - 2] == '<' && text[closingNameStart - 1] == '/')
            return FindClosingTag(root, text, closingNameStart, offset);

        foreach (var node in root.DescendantNodesAndSelf(node => Touches(node.FullSpan, offset)))
        {
            if (node is XmlElementSyntax element)
            {
                if (TouchesStartTag(element.StartTag.LessThanToken, element.StartTag.GreaterThanToken))
                    return FindInStartTag(element);
                if (element.Name == "value" && element.ParentElement?.Name == "condition" &&
                    FindConditionValue(element, text, offset) is { } value)
                    return value;
            }
            if (node is XmlEmptyElementSyntax empty && TouchesStartTag(empty.LessThanToken, empty.SlashGreaterThanToken))
                return FindInStartTag(empty);
        }
        return null;

        bool TouchesStartTag(SyntaxNode opening, SyntaxNode closing) =>
            opening.Width != 0 && opening.Span.End <= offset && offset <= closing.SpanStart;

        FetchXmlCompletionContext? FindInStartTag(IXmlElementSyntax element)
        {
            var name = element.NameNode.Span;
            if (Touches(name, offset))
                return new(element, name, FetchXmlCompletionKind.ElementName);
            if (offset <= name.End)
                return null;

            var nameSpan = new TextSpan(offset, 0);
            foreach (var attribute in element.Attributes)
            {
                var value = attribute.ValueNode;
                if (value.StartQuoteToken.Width > 0)
                {
                    var valueStart = value.StartQuoteToken.Span.End;
                    var valueEnd = value.EndQuoteToken.SpanStart;
                    if (valueStart <= offset && offset <= valueEnd)
                        return new(element, new TextSpan(valueStart, valueEnd - valueStart),
                            FetchXmlCompletionKind.AttributeValue, attribute.NameNode.FullName);
                }

                if (Touches(attribute.NameNode.Span, offset))
                    nameSpan = attribute.NameNode.Span;
                else if (attribute.Equals.Width > 0 && offset >= attribute.Equals.SpanStart &&
                    (offset < attribute.Span.End || value.EndQuoteToken.Width == 0 && offset == attribute.Span.End))
                    return null;
            }

            return nameSpan.Length == 0 && !char.IsWhiteSpace(text[offset - 1])
                ? null
                : new(element, nameSpan, FetchXmlCompletionKind.AttributeName);
        }
    }

    private static FetchXmlCompletionContext? FindConditionValue(XmlElementSyntax element, string text, int caret)
    {
        var opening = element.StartTag.GreaterThanToken;
        int start = opening.Span.End;
        int end = element.EndTag.LessThanSlashToken.SpanStart;
        if (opening.Width == 0 || caret < start || caret > end) return null;
        for (int position = start; position < end; position++)
            if (text[position] is '<' or '>' or '\r' or '\n') return null;
        while (start < caret && text[start] is ' ' or '\t') start++;
        while (end > caret && text[end - 1] is ' ' or '\t') end--;
        return new(element, new TextSpan(start, end - start), FetchXmlCompletionKind.ConditionValue);
    }

    private static FetchXmlCompletionContext? FindClosingTag(SyntaxNode root, string text, int nameStart, int caret)
    {
        int start = nameStart - 2;
        XmlElementSyntax? openElement = null;
        foreach (var node in root.DescendantNodesAndSelf(node => Touches(node.FullSpan, start)))
        {
            if (node.SpanStart <= start && start < node.Span.End &&
                node.Kind is SyntaxKind.XmlComment or SyntaxKind.XmlCDataSection or SyntaxKind.XmlProcessingInstruction)
                return null;

            if (node is not XmlElementSyntax element)
                continue;

            var opening = element.StartTag;
            // XML recovery can end an unfinished opening tag immediately before the typed "</".
            if (opening.LessThanToken.SpanStart < start && start <= opening.GreaterThanToken.SpanStart)
                return null;

            if (opening.GreaterThanToken.Width > 0 && opening.GreaterThanToken.Span.End <= start &&
                (element.EndTag.LessThanSlashToken.Width == 0 || start <= element.EndTag.LessThanSlashToken.SpanStart))
                openElement = element;
        }
        if (openElement is null || openElement.NameNode.Width == 0)
            return null;

        int end = caret;
        while (end < text.Length && IsNameCharacter(text[end]))
            end++;
        int bracket = end;
        while (bracket < text.Length && text[bracket] is ' ' or '\t')
            bracket++;
        if (bracket < text.Length && text[bracket] == '>')
            end = bracket + 1;
        return new(openElement, new TextSpan(nameStart, end - nameStart), FetchXmlCompletionKind.ClosingElementName);
    }

    private static bool IsNameCharacter(char character) =>
        char.IsLetterOrDigit(character) || character is '_' or '-' or '.' or ':';

    internal bool ContainsSessionStart(string text, int sessionStart, int caret)
    {
        if (sessionStart >= Span.Start && sessionStart <= caret)
            return true;
        if (Kind == FetchXmlCompletionKind.ClosingElementName)
            return sessionStart >= Span.Start - 2 && sessionStart < Span.Start;
        if (sessionStart < 0 || sessionStart != Span.Start - 1)
            return false;

        // The editor can include the trigger character in its applicable span.
        return Kind switch
        {
            FetchXmlCompletionKind.ElementName => text[sessionStart] == '<',
            FetchXmlCompletionKind.AttributeName => char.IsWhiteSpace(text[sessionStart]),
            FetchXmlCompletionKind.AttributeValue => text[sessionStart] is '\'' or '"',
            FetchXmlCompletionKind.ConditionValue => text[sessionStart] == '>',
            _ => false
        };
    }

    private static bool Touches(TextSpan span, int offset) => span.Start <= offset && offset <= span.End;
}
