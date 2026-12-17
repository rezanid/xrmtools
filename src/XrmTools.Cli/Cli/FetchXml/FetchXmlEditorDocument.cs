using Microsoft.Language.Xml;
using XrmTools.FetchXml;
using static XrmTools.Cli.FetchXml.FetchXmlLanguageServer;

namespace XrmTools.Cli.FetchXml;

internal sealed class FetchXmlEditorDocument(int version, string text)
{
    private readonly int[] lineStarts = GetLineStarts(text);
    private IReadOnlyList<Diagnostic>? publishedDiagnostics;
    internal int Version { get; } = version;
    internal FetchXmlDocument Document { get; } = FetchXmlDocument.Parse(text);

    internal bool ReferencesTable(string name) =>
        Document.Root.DescendantNodes().OfType<IXmlElementSyntax>().Any(
            element => element.Name is "entity" or "link-entity" && element.GetAttribute("name")?.Value == name);

    internal bool UpdateDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
    {
        if (publishedDiagnostics is not null && publishedDiagnostics.SequenceEqual(diagnostics))
            return false;
        publishedDiagnostics = diagnostics;
        return true;
    }

    internal Position PositionAt(int offset)
    {
        var line = Array.BinarySearch(lineStarts, offset);
        if (line < 0)
            line = ~line - 1;
        return new(line, Math.Min(offset, GetLineEnd(line)) - lineStarts[line]);
    }

    internal CompletionItem[] Complete(Position position, FetchXmlMetadataBinding? metadata = null)
    {
        if (!TryGetOffset(position, out var offset))
            return [];

        if (FetchXmlCompletionContext.Find(Document.Root, text, offset) is not { } context)
            return [];

        var prefix = text.AsSpan(context.Span.Start, offset - context.Span.Start);
        var range = new FetchXmlLanguageServer.Range(PositionAt(context.Span.Start), PositionAt(context.Span.End));
        if (context.Kind == FetchXmlCompletionKind.ClosingElementName)
        {
            var name = context.Element.NameNode.FullName;
            return name.AsSpan().StartsWith(prefix, StringComparison.Ordinal)
                ? [new(name, 7, new(range, name + ">"))]
                : [];
        }

        if (context.Kind == FetchXmlCompletionKind.ConditionValue ||
            context is { Kind: FetchXmlCompletionKind.AttributeValue, AttributeName: "value", Element.Name: "condition" })
        {
            return metadata?.GetConditionChoices(Document.Root, context) is { } choices
                ? choices.Complete(prefix, default).Select(item => new CompletionItem(item.Name, 12, new(range, item.NewText),
                    item.Detail, FilterText: item.FilterText, Data: new("number"))).ToArray()
                : [];
        }

        int? linkAttributes = null;
        if (context is { Kind: FetchXmlCompletionKind.AttributeValue, Element.Name: "link-entity", AttributeName: "name" } &&
            context.Element.GetAttribute("from") is null && context.Element.GetAttribute("to") is null &&
            context.Element.GetAttribute("name")?.ValueNode.EndQuoteToken is { Width: > 0 } quote)
            linkAttributes = quote.Span.End;

        if (context.Kind == FetchXmlCompletionKind.AttributeValue &&
            metadata?.CompleteValue(Document.Root, context, prefix.ToString(), linkAttributes.HasValue) is { } suggestions)
        {
            var matches = new List<CompletionItem>();
            foreach (var suggestion in suggestions.OrderByDescending(suggestion => suggestion.Preferred)
                .ThenBy(suggestion => suggestion.Label ?? suggestion.Name, StringComparer.Ordinal))
            {
                if (suggestion.Symbol is not null and not "navigation"
                    ? DataverseEditorMetadata.MatchesName(suggestion.Name, prefix)
                    : suggestion.Name.AsSpan().StartsWith(prefix, StringComparison.Ordinal))
                {
                    var label = suggestion.Label ?? suggestion.Name;
                    TextEdit[]? edits = suggestion.LinkAttributes is { } attributes && linkAttributes is int end
                        ? [new(ToRange(new(end, 0)), attributes)] : null;
                    matches.Add(new(label, 12, new(range, suggestion.Name), suggestion.Detail,
                        (suggestion.Preferred ? "0" : "1") + label,
                        suggestion.Symbol is { } symbol ? new(symbol) : null,
                        FilterText: suggestion.Label is null ? null : suggestion.Name, AdditionalTextEdits: edits));
                }
            }
            return matches.ToArray();
        }

        var (candidates, kind) = context.Kind switch
        {
            FetchXmlCompletionKind.ElementName => (FetchXmlGrammar.GetChildNames(context.Element.Parent, context.Element), 7),
            FetchXmlCompletionKind.AttributeName => (FetchXmlGrammar.GetAttributeNames(context.Element.NameNode.FullName)
                .Where(candidate => !context.Element.Attributes.Any(attribute =>
                    attribute.NameNode.SpanStart != context.Span.Start && attribute.NameNode.FullName == candidate)), 10),
            FetchXmlCompletionKind.AttributeValue => (FetchXmlGrammar.GetAttributeValues(context.Element, context.AttributeName!), 12),
            _ => throw new InvalidOperationException()
        };
        var items = new List<CompletionItem>();
        foreach (var candidate in candidates)
        {
            if (candidate.AsSpan().StartsWith(prefix, StringComparison.Ordinal))
                items.Add(new(candidate, kind, new(range, candidate)));
        }
        return items.ToArray();
    }

    internal TextEdit[] Format(FormattingOptions options, FetchXmlLanguageServer.Range? range, CancellationToken token)
    {
        if (Document.Diagnostics.Count > 0 && Document.Diagnostics[0].Code.StartsWith("XML:", StringComparison.Ordinal))
            return [];

        int start = 0, end = text.Length;
        if (range is { } selection &&
            (!TryGetOffset(selection.Start, out start) || !TryGetOffset(selection.End, out end) || start >= end))
            return [];

        var lineEnd = GetLineEnd(0);
        var newline = lineStarts.Length > 1 ? text[lineEnd..lineStarts[1]] : Environment.NewLine;
        var indent = options.InsertSpaces ? new string(' ', Math.Clamp(options.TabSize, 1, 16)) : "\t";
        return FetchXmlFormatter.Format(Document.Root, text, indent, newline, new(start, end - start), token)
            .Select(edit => new TextEdit(ToRange(edit.Span), edit.Text)).ToArray();
    }

    internal HoverResult? Hover(Position position, Func<FetchXmlMetadataBinding?> bindMetadata)
    {
        if (!TryGetOffset(position, out var offset) ||
            FetchXmlCompletionContext.Find(Document.Root, text, offset) is not { } context ||
            offset >= context.Span.End)
            return null;

        if (context.Element.Name is "entity" or "link-entity" &&
            context is { Kind: FetchXmlCompletionKind.ElementName or FetchXmlCompletionKind.ClosingElementName }
                or { Kind: FetchXmlCompletionKind.AttributeValue, AttributeName: "name" })
        {
            return bindMetadata()?.DescribeTable(context.Element) is { } table
                ? new(ToRange(context.Span), new("plaintext", table)) : null;
        }
        if (context.Kind != FetchXmlCompletionKind.AttributeValue)
            return null;

        var description = (context.Element.Name, context.AttributeName) switch
        {
            ("condition", "operator") when context.Element.GetAttribute("operator")?.Value is { } op =>
                FetchXmlGrammar.ExplainOperator(op),
            ("link-entity", "from" or "to") or ("attribute", "name") or ("condition" or "order", "attribute") =>
                bindMetadata()?.DescribeColumn(Document.Root, context),
            _ => null
        };
        return description is null ? null : new(ToRange(context.Span), new("plaintext", description));
    }

    private FetchXmlLanguageServer.Range ToRange(TextSpan span) => new(PositionAt(span.Start), PositionAt(span.End));

    private bool TryGetOffset(Position position, out int offset)
    {
        offset = 0;
        if ((uint)position.Line >= (uint)lineStarts.Length || position.Character < 0 ||
            position.Character > GetLineEnd(position.Line) - lineStarts[position.Line])
            return false;
        offset = lineStarts[position.Line] + position.Character;
        return true;
    }

    internal FoldingRange[] Fold()
    {
        var ranges = new List<FoldingRange>();
        foreach (var node in Document.Root.DescendantNodes())
        {
            var (closing, kind) = node switch
            {
                XmlElementSyntax element when element.EndTag.Name == element.Name => (element.EndTag.GreaterThanToken, (string?)null),
                XmlEmptyElementSyntax empty => (empty.SlashGreaterThanToken, null),
                XmlCommentSyntax comment => (comment.EndComment, "comment"),
                _ => (null, null)
            };
            if (closing is not { Width: > 0 })
                continue;

            var startLine = PositionAt(node.SpanStart).Line;
            var endLine = PositionAt(closing.Span.End).Line;
            if (startLine < endLine)
                ranges.Add(new(startLine, endLine, kind));
        }
        return ranges.ToArray();
    }

    private int GetLineEnd(int line)
    {
        if (line + 1 == lineStarts.Length)
            return text.Length;
        var end = lineStarts[line + 1] - 1;
        return text[end] == '\n' && end > lineStarts[line] && text[end - 1] == '\r' ? end - 1 : end;
    }

    private static int[] GetLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
                index++;
            if (text[index] is '\r' or '\n')
                starts.Add(index + 1);
        }
        return starts.ToArray();
    }
}
