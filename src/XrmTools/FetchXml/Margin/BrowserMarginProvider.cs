namespace XrmTools.FetchXml.Margin;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using System.ComponentModel.Composition;
using XrmTools.Logging.Compatibility;
using XrmTools.Shell.Controls;

[Export(typeof(IWpfTextViewMarginProvider))]
[Name(nameof(PreviewMarginVerticalProvider))]
[Order(After = PredefinedMarginNames.RightControl)]
[MarginContainer(PredefinedMarginNames.Right)]
[ContentType(FetchXmlLspContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
[method:ImportingConstructor]
internal class PreviewMarginVerticalProvider(
    FetchXmlQueryService queries,
    ILogger<PreviewMarginVerticalProvider> logger) : IWpfTextViewMarginProvider
{
    public IWpfTextViewMargin CreateMargin(IWpfTextViewHost wpfTextViewHost, IWpfTextViewMargin marginContainer)
    {
        if (!wpfTextViewHost.TextView.Roles.Contains(PredefinedTextViewRoles.Editable)) return null;
        var margin = wpfTextViewHost.TextView.Properties.GetOrCreateSingletonProperty(
            () => new BrowserMargin(wpfTextViewHost.TextView, queries, logger));
        return new EditorMarginHost(margin.Placement, nameof(PreviewMarginVerticalProvider), isRight: true);
    }
}

[Export(typeof(IWpfTextViewMarginProvider))]
[Name(nameof(PreviewMarginHorizontalProvider))]
[Order(After = PredefinedMarginNames.BottomControl)]
[MarginContainer(PredefinedMarginNames.Bottom)]
[ContentType(FetchXmlLspContentType.Name)]
[TextViewRole(PredefinedTextViewRoles.Document)]
[method:ImportingConstructor]
internal class PreviewMarginHorizontalProvider(
    FetchXmlQueryService queries,
    ILogger<PreviewMarginHorizontalProvider> logger) : IWpfTextViewMarginProvider
{
    public IWpfTextViewMargin CreateMargin(IWpfTextViewHost wpfTextViewHost, IWpfTextViewMargin marginContainer)
    {
        if (!wpfTextViewHost.TextView.Roles.Contains(PredefinedTextViewRoles.Editable)) return null;
        var margin = wpfTextViewHost.TextView.Properties.GetOrCreateSingletonProperty(
            () => new BrowserMargin(wpfTextViewHost.TextView, queries, logger));
        return new EditorMarginHost(margin.Placement, nameof(PreviewMarginHorizontalProvider), isRight: false);
    }
}
