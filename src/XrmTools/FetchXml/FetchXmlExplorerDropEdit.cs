#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;
using System;
using System.Linq;

internal sealed record FetchXmlExplorerDropEdit(int Start, int Length, string Text, int CaretOffset)
{
    internal static string CreateQuery(string table, string? column, string newline, string indent)
    {
        var entity = column is null
            ? $"{indent}<entity name=\"{table}\" />"
            : $"{indent}<entity name=\"{table}\">{newline}{indent}{indent}<attribute name=\"{column}\" />{newline}{indent}</entity>";
        return $"<fetch top=\"10\">{newline}{entity}{newline}</fetch>{newline}";
    }

    internal static FetchXmlExplorerDropEdit? Plan(
        string source, int offset, FetchXmlExplorerDragItem item, string newline, string indent) =>
        Plan(source, offset, item, newline, indent, out _);

    internal static FetchXmlExplorerDropEdit? Plan(
        string source, int offset, FetchXmlExplorerDragItem item, string newline, string indent, out IXmlElementSyntax? relationshipTarget)
    {
        relationshipTarget = null;
        bool isTable = item.Column is null && item.Join is null;
        if (string.IsNullOrWhiteSpace(source))
            return isTable ? Replace(0, source.Length, CreateQuery(item.Table, item.PrimaryColumn, newline, indent)) : null;

        var document = Parser.ParseText(source);
        if (document.RootSyntax?.AsNode is not { } root || document.Root?.Name != "fetch") return null;
        IXmlElementSyntax? target = null;
        foreach (var node in root.DescendantNodesAndSelf(node => Touches(node.Span, offset)))
        {
            if (!Touches(node.Span, offset)) continue;
            if (node.Kind is SyntaxKind.XmlComment or SyntaxKind.XmlCDataSection or SyntaxKind.XmlProcessingInstruction)
                return null;
            if (node is IXmlElementSyntax element) target = element;
        }
        if (target is null) return null;
        if (isTable && target.Name is "entity" or "link-entity" &&
            FetchXmlExplorerDragItem.IsLogicalName(target.GetAttribute("name")?.Value))
            relationshipTarget = target;

        if (FetchXmlCompletionContext.Find(document, source, offset) is { Kind: FetchXmlCompletionKind.AttributeValue } value)
        {
            var elementName = value.Element.NameNode.FullName;
            if (isTable && value.AttributeName == "name" && elementName is "entity" or "link-entity")
                return Replace(value.Span.Start, value.Span.Length, item.Table);

            var owner = FindEntity(value.Element.Parent);
            if (item.Column is { } droppedColumn && Owns(owner, item.Table) &&
                ((elementName == "attribute" && value.AttributeName == "name") ||
                 (elementName is "condition" or "order" && value.AttributeName == "attribute" &&
                  value.Element.GetAttribute("entityname") is null)))
                return Replace(value.Span.Start, value.Span.Length, droppedColumn);

            if (value.AttributeName != "name" || elementName is not ("entity" or "link-entity"))
                return null;
        }

        var targetName = target.NameNode.FullName;
        if (isTable && targetName == "fetch" &&
            !target.Elements.Any(child => child.NameNode.FullName is "entity" or "param"))
            return InsertChild(source, target, $"<entity name=\"{item.Table}\" />", newline, indent);

        if (targetName is "entity" or "link-entity" && Owns(target, item.Table))
        {
            if (item.Join is { } join)
                return InsertChild(source, target, $"<link-entity name=\"{join.Table}\" from=\"{join.From}\" to=\"{join.To}\" />", newline, indent);

            if (item.Column is { } column && !target.Elements.Any(child =>
                child.NameNode.FullName == "attribute" && string.Equals(child.GetAttribute("name")?.Value, column, StringComparison.OrdinalIgnoreCase)))
                return InsertChild(source, target, $"<attribute name=\"{column}\" />", newline, indent);
        }
        if (targetName == "filter" && item.Column is { } attribute && Owns(FindEntity(target.Parent), item.Table))
        {
            string condition = $"<condition attribute=\"{attribute}\" operator=\"eq\" value=\"";
            return InsertChild(source, target, condition + "\" />", newline, indent, condition.Length);
        }
        return null;
    }

    internal static FetchXmlExplorerDropEdit? PlanRelationship(
        string source, IXmlElementSyntax target, FetchXmlRelationshipLink? link, string newline, string indent)
    {
        if (link is null || !IsValidRelationship(link) || target.Elements.Any(child => Matches(child, link)))
            return null;

        var padding = LeadingIndent(source, target.AsNode.SpanStart) + indent;
        var xml = Opening(link);
        if (link.Child is { } child)
            xml += $@" intersect=""true"">{newline}{padding}{indent}{Opening(child)} />{newline}{padding}</link-entity>";
        else
            xml += " />";
        return InsertChild(source, target, xml, newline, indent);

        static string Opening(FetchXmlRelationshipLink part) =>
            $@"<link-entity name=""{part.Table}"" from=""{part.From}"" to=""{part.To}""";

        static bool Matches(IXmlElementSyntax element, FetchXmlRelationshipLink part) =>
            element.Name == "link-entity" && element.GetAttribute("name")?.Value == part.Table &&
            element.GetAttribute("from")?.Value == part.From && element.GetAttribute("to")?.Value == part.To &&
            (part.Child is null || element.Elements.Any(child => Matches(child, part.Child)));
    }

    internal static bool IsValidRelationship(FetchXmlRelationshipLink? link) =>
        link is not null && HasJoinColumns(link) &&
        (link.Child is null || link.Child is { Child: null } child && HasJoinColumns(child));

    private static bool HasJoinColumns(FetchXmlRelationshipLink link) =>
        FetchXmlExplorerDragItem.IsLogicalName(link.Table) && FetchXmlExplorerDragItem.IsLogicalName(link.From) &&
        FetchXmlExplorerDragItem.IsLogicalName(link.To);

    private static IXmlElementSyntax? FindEntity(IXmlElementSyntax? element)
    {
        for (; element is not null; element = element.Parent)
            if (element.NameNode.FullName is "entity" or "link-entity") return element;
        return null;
    }

    private static bool Owns(IXmlElementSyntax? element, string table) =>
        string.Equals(element?.GetAttribute("name")?.Value, table, StringComparison.OrdinalIgnoreCase);

    private static bool Touches(TextSpan span, int offset) => span.Start <= offset && offset < span.End;

    private static FetchXmlExplorerDropEdit? InsertChild(
        string source, IXmlElementSyntax target, string child, string newline, string indentUnit, int? childCaret = null)
    {
        var startTag = target.AsNode;
        int opening = startTag.SpanStart;
        string indent = LeadingIndent(source, opening);
        string childIndent = indent + indentUnit;
        int caret = childCaret ?? child.Length;
        switch (target)
        {
            case XmlEmptyElementSyntax empty when empty.SlashGreaterThanToken.Width == 2 && !empty.ContainsDiagnostics:
                int start = empty.SlashGreaterThanToken.SpanStart;
                while (start > empty.NameNode.Span.End && source[start - 1] is ' ' or '\t') start--;
                string prefix = ">" + newline + childIndent;
                string text = prefix + child + newline + indent + "</" + empty.NameNode.FullName + ">";
                return new(start, empty.SlashGreaterThanToken.Span.End - start, text, prefix.Length + caret);
            case XmlElementSyntax element when element.EndTag.GreaterThanToken.Width == 1 &&
                element.StartTag.GreaterThanToken.Width == 1 &&
                element.EndTag.Name == element.Name &&
                !element.StartTag.ContainsDiagnostics:
                int closing = element.EndTag.LessThanSlashToken.SpanStart;
                int lineStart = FindLineStart(source, closing);
                if (lineStart != FindLineStart(source, opening) && lineStart + LeadingIndent(source, closing).Length == closing)
                    return new(lineStart, 0, childIndent + child + newline, childIndent.Length + caret);

                return new(closing, 0, newline + childIndent + child + newline + indent, newline.Length + childIndent.Length + caret);
            default:
                return null;
        }
    }

    private static int FindLineStart(string source, int offset)
    {
        while (offset > 0 && source[offset - 1] is not ('\r' or '\n')) offset--;
        return offset;
    }

    private static string LeadingIndent(string source, int offset)
    {
        int start = FindLineStart(source, offset);
        int end = start;
        while (end < offset && source[end] is ' ' or '\t') end++;
        return source.Substring(start, end - start);
    }

    private static FetchXmlExplorerDropEdit Replace(int start, int length, string text) => new(start, length, text, text.Length);
}
