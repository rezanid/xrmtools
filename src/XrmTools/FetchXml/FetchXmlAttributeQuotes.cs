#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;
using System.Linq;

internal static class FetchXmlAttributeQuotes
{
    internal static (string Text, int CaretOffset)? GetInsertion(string text, int caret) =>
        FindAttribute(text, caret) is { ValueNode.Width: 0 } ? ("\"\"", 1) : null;

    internal static XmlAttributeSyntax? FindAttribute(string text, int afterEquals)
    {
        if (afterEquals <= 0 || afterEquals > text.Length || text[afterEquals - 1] != '=')
            return null;

        var root = Parser.ParseText(text);
        return root.DescendantNodes(new TextSpan(afterEquals - 1, 1)).OfType<XmlAttributeSyntax>()
            .FirstOrDefault(attribute => attribute.NameNode.Width > 0 && attribute.Equals.Width == 1 &&
                attribute.Equals.Span.End == afterEquals);
    }
}
