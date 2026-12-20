#nullable enable
namespace XrmTools.Sql;

using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;

[Export(typeof(IClassifierProvider))]
[ContentType(SqlContentType.Name)]
[method: ImportingConstructor]
internal sealed class SqlClassifierProvider(IStandardClassificationService types) : IClassifierProvider
{
    public IClassifier GetClassifier(ITextBuffer buffer) =>
        buffer.Properties.GetOrCreateSingletonProperty(() => new SqlClassifier(types));
}

internal sealed class SqlClassifier(IStandardClassificationService types) : IClassifier
{
    private ITextSnapshot? snapshot;
    private IReadOnlyList<SqlColorSpan> colors = [];

    public event EventHandler<ClassificationChangedEventArgs>? ClassificationChanged { add { } remove { } }

    public IList<ClassificationSpan> GetClassificationSpans(SnapshotSpan span)
    {
        if (snapshot != span.Snapshot)
        {
            colors = DataverseSqlCompiler.Classify(span.Snapshot.GetText());
            snapshot = span.Snapshot;
        }
        var result = new List<ClassificationSpan>();
        int first = 0, last = colors.Count;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            var candidate = colors[middle];
            if (candidate.Offset + candidate.Length <= span.Start.Position) first = middle + 1;
            else last = middle;
        }
        for (int i = first; i < colors.Count && colors[i].Offset < span.End.Position; i++)
        {
            var color = colors[i];
            var type = color.Color switch
            {
                SqlColor.Keyword => types.Keyword,
                SqlColor.Comment => types.Comment,
                SqlColor.String => types.StringLiteral,
                SqlColor.Number => types.NumberLiteral,
                SqlColor.Operator => types.Operator,
                _ => types.Identifier
            };
            result.Add(new(new(span.Snapshot, color.Offset, color.Length), type));
        }
        return result;
    }
}
