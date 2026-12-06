#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Utilities;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;

[Export(typeof(IAsyncQuickInfoSourceProvider))]
[Name(nameof(ODataQuickInfoProvider))]
[ContentType(ODataContentType.Name)]
internal sealed class ODataQuickInfoProvider : IAsyncQuickInfoSourceProvider
{
    [Import] private ODataRunClient Execution { get; set; } = null!;

    public IAsyncQuickInfoSource TryCreateQuickInfoSource(ITextBuffer textBuffer)
        => new ODataQuickInfoSource(textBuffer, Execution);
}

internal sealed class ODataQuickInfoSource(ITextBuffer buffer, ODataRunClient execution) : IAsyncQuickInfoSource
{
    private volatile bool disposed;

    public async Task<QuickInfoItem?> GetQuickInfoItemAsync(IAsyncQuickInfoSession session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (disposed) return null;
        var snapshot = buffer.CurrentSnapshot;
        var trigger = session.GetTriggerPoint(snapshot);
        if (!trigger.HasValue) return null;
        var line = trigger.Value.GetContainingLine();
        string source = snapshot.GetText();
        var reference = ODataNavigation.FindReference(source, line.LineNumber, trigger.Value.Position - line.Start.Position);
        if (!reference.HasValue) return null;
        var context = ODataBufferSession.Get(buffer);
        if (context?.GetExecutionDocument(source) is not { } document) return null;
        var inspection = await context.GetRemoteExecution(execution)
            .InspectAsync(document, reference.Value.Expression, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (disposed || inspection is null || !ReferenceEquals(snapshot, buffer.CurrentSnapshot) ||
            !context.IsExecutionDocumentCurrent(document)) return null;
        var span = snapshot.CreateTrackingSpan(line.Start.Position + reference.Value.Column, reference.Value.Length, SpanTrackingMode.EdgeExclusive);
        return new QuickInfoItem(span, CreateContent(new ODataInspection(inspection.Source, inspection.Preview)
        {
            Description = inspection.Description,
            IsValue = inspection.IsValue
        }));
    }

    internal static ContainerElement CreateContent(ODataInspection inspection)
    {
        var elements = new System.Collections.Generic.List<object>
        {
            new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.Identifier, inspection.Source, ClassifiedTextRunStyle.Bold)),
            new ClassifiedTextElement(new ClassifiedTextRun(inspection.IsValue
                ? PredefinedClassificationTypeNames.String : PredefinedClassificationTypeNames.NaturalLanguage, inspection.Preview))
        };
        if (inspection.Description != null)
            elements.Add(new ClassifiedTextElement(new ClassifiedTextRun(PredefinedClassificationTypeNames.NaturalLanguage,
                System.Environment.NewLine + inspection.Description)));
        return new ContainerElement(ContainerElementStyle.Stacked, elements);
    }

    public void Dispose() => disposed = true;
}
