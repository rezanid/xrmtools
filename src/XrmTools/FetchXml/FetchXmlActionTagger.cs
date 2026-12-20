#nullable enable
namespace XrmTools.FetchXml;

using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Documents;
using XrmTools.FetchXml.Margin;
using XrmTools.Logging.Compatibility;
using Hyperlink = XrmTools.Shell.Controls.Hyperlink;

[Export(typeof(IViewTaggerProvider))]
[ContentType(FetchXmlLspContentType.Name)]
[TagType(typeof(InterLineAdornmentTag)), TextViewRole(PredefinedTextViewRoles.Document)]
internal sealed class FetchXmlActionProvider : IViewTaggerProvider
{
    [Import] internal FetchXmlQueryService Queries { get; set; } = null!;
    [Import] internal ILogger<FetchXmlActionProvider> Logger { get; set; } = null!;
    public ITagger<T>? CreateTagger<T>(ITextView view, ITextBuffer buffer) where T : ITag
    {
        if (view.TextBuffer != buffer || view is not IWpfTextView ||
            !view.Roles.Contains(PredefinedTextViewRoles.Editable)) return null;
        var margin = view.Properties.GetOrCreateSingletonProperty(() => new BrowserMargin(view, Queries, Logger));
        return view.Properties.GetOrCreateSingletonProperty(() => new EditorQueryActionTagger(
            view, margin, FetchXmlExecutionInput.FindActionPosition,
            "Execute the FetchXML document using the selected Xrm Tools environment.")) as ITagger<T>;
    }
}

internal sealed class EditorQueryActionTagger : ITagger<InterLineAdornmentTag>, IDisposable
{
    private readonly ITextView view;
    private readonly BrowserMargin margin;
    private readonly Func<string, int?> findPosition;
    private readonly string tooltip;
    private ITextSnapshot snapshot;
    private int? position;
    private InterLineAdornmentTag? tag;
    private bool disposed;
    public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

    internal EditorQueryActionTagger(ITextView view, BrowserMargin margin, Func<string, int?> findPosition, string tooltip)
    {
        this.view = view;
        this.margin = margin;
        this.findPosition = findPosition;
        this.tooltip = tooltip;
        snapshot = view.TextSnapshot;
        UpdatePosition();
        view.TextBuffer.Changed += Changed;
        view.Closed += Closed;
        margin.ExecutionStateChanged += ExecutionChanged;
    }

    private void UpdatePosition()
    {
        position = findPosition(snapshot.GetText());
        if (position.HasValue)
            position = snapshot.GetLineFromPosition(position.Value).Start.Position;
        tag = null;
    }

    private void Changed(object sender, TextContentChangedEventArgs e)
    {
        snapshot = e.After;
        UpdatePosition();
        Invalidate();
    }

    private void ExecutionChanged(object? sender, EventArgs e) { tag = null; Invalidate(); }
    private void Invalidate() => TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));

    public IEnumerable<ITagSpan<InterLineAdornmentTag>> GetTags(NormalizedSnapshotSpanCollection spans)
    {
        if (disposed || !position.HasValue || spans.Count == 0 || spans[0].Snapshot != snapshot) yield break;
        var span = new SnapshotSpan(snapshot, position.Value, 0);
        if (!spans.Any(s => s.IntersectsWith(span))) yield break;
        if (tag == null)
        {
            tag = new InterLineAdornmentTag((_, _, _) =>
            {
                var link = new Hyperlink(new Run(margin.IsExecuting ? "Cancel query" : "Execute query"))
                { TextDecorations = null, ToolTip = tooltip };
                link.Click += (_, _) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    if (!disposed) margin.ExecuteOrCancel();
                };
                var text = new TextBlock { FontSize = 12, Padding = new System.Windows.Thickness(2, 0, 2, 0) };
                text.Inlines.Add(link);
                return text;
            }, true, 15.0, HorizontalPositioningMode.TextRelative, 0.0, null);
        }
        yield return new TagSpan<InterLineAdornmentTag>(span, tag);
    }

    private void Closed(object sender, EventArgs e) => Dispose();
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        view.TextBuffer.Changed -= Changed;
        view.Closed -= Closed;
        margin.ExecutionStateChanged -= ExecutionChanged;
    }
}
