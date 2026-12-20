#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.Language.Xml;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;

internal static class FetchXmlPreviewContentType
{
    internal const string Name = "XrmTools.FetchXmlPreview";

    [Export, Name(Name), BaseDefinition("code")]
    internal static readonly ContentTypeDefinition Definition = null!;
}

[Export(typeof(IClassifierProvider))]
[ContentType(FetchXmlLspContentType.Name)]
[ContentType(FetchXmlPreviewContentType.Name)]
internal sealed class FetchXmlClassifierProvider : IClassifierProvider
{
    [Import] internal IClassificationTypeRegistryService ClassificationRegistry { get; set; } = null!;

    public IClassifier GetClassifier(ITextBuffer buffer) =>
        buffer.Properties.GetOrCreateSingletonProperty(() => new FetchXmlClassifier(buffer, ClassificationRegistry));
}

internal sealed class FetchXmlClassifier : IClassifier
{
    private readonly object gate = new();
    private readonly IClassificationTypeRegistryService registry;
    private ITextSnapshot? snapshot;
    private XmlDocumentSyntax? document;

    internal FetchXmlClassifier(ITextBuffer buffer, IClassificationTypeRegistryService registry)
    {
        this.registry = registry;
        buffer.Changed += (_, change) => ClassificationChanged?.Invoke(this,
            new ClassificationChangedEventArgs(new SnapshotSpan(change.After, 0, change.After.Length)));
    }

    public event EventHandler<ClassificationChangedEventArgs>? ClassificationChanged;

    public IList<ClassificationSpan> GetClassificationSpans(SnapshotSpan span)
    {
        var result = new List<ClassificationSpan>();
        if (span.IsEmpty)
            return result;

        var start = span.Start.Position;
        var end = span.End.Position;
        var syntax = GetDocument(span.Snapshot);
        foreach (var node in syntax.DescendantNodesAndTokens(new TextSpan(start, span.Length),
            descendIntoChildren: node => node is not (XmlCommentSyntax or XmlStringSyntax or XmlNameSyntax or XmlDeclarationSyntax)))
        {
            var classification = node switch
            {
                XmlCommentSyntax => PredefinedClassificationTypeNames.Comment,
                XmlStringSyntax => PredefinedClassificationTypeNames.String,
                XmlDeclarationSyntax => PredefinedClassificationTypeNames.PreprocessorKeyword,
                XmlNameSyntax { Parent: XmlAttributeSyntax } => PredefinedClassificationTypeNames.MarkupAttribute,
                XmlNameSyntax => PredefinedClassificationTypeNames.MarkupNode,
                _ => node.Kind switch
                {
                    SyntaxKind.XmlEntityLiteralToken => PredefinedClassificationTypeNames.Literal,
                    SyntaxKind.LessThanToken or SyntaxKind.LessThanSlashToken or SyntaxKind.GreaterThanToken or
                        SyntaxKind.SlashGreaterThanToken or SyntaxKind.EqualsToken => PredefinedClassificationTypeNames.Operator,
                    _ => null
                }
            };
            if (classification is null)
                continue;

            var nodeSpan = node.Span;
            var overlapStart = Math.Max(start, nodeSpan.Start);
            var overlapEnd = Math.Min(end, nodeSpan.End);
            if (overlapStart < overlapEnd)
                result.Add(new ClassificationSpan(new SnapshotSpan(span.Snapshot, overlapStart, overlapEnd - overlapStart),
                    registry.GetClassificationType(classification)));
        }
        return result;
    }

    private XmlDocumentSyntax GetDocument(ITextSnapshot current)
    {
        lock (gate)
        {
            if (snapshot != current)
            {
                document = Parser.ParseText(current.GetText());
                snapshot = current;
            }
            return document!;
        }
    }
}
