#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using System;
using System.Threading.Tasks;
using XrmTools.OData;

internal abstract class ODataExecutionCommand<T> : BaseCommand<T> where T : class, new()
{
    protected override void BeforeQueryStatus(EventArgs e)
    {
        var margin = GetActiveMargin();
        Command.Enabled = margin is { IsExecuting: false };
    }

    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (GetActiveMargin() is { IsExecuting: false } margin) Execute(margin);
    }

    protected abstract void Execute(ODataResponseMargin margin);

    private static ODataResponseMargin? GetActiveMargin()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ServiceProvider.GlobalProvider.GetService(typeof(SVsTextManager)) is not IVsTextManager textManager ||
            ErrorHandler.Failed(textManager.GetActiveView(1, null, out var activeView)) || activeView is null ||
            ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) is not IComponentModel components)
            return null;

        var view = components.GetService<IVsEditorAdaptersFactoryService>()?.GetWpfTextView(activeView);
        return view is { IsClosed: false } && view.TextBuffer.ContentType.IsOfType(ODataContentType.Name) &&
            view.Properties.TryGetProperty(typeof(ODataResponseMargin), out ODataResponseMargin margin) ? margin : null;
    }
}

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.ExecuteODataRequestCmdId)]
internal sealed class ExecuteODataRequestCommand : ODataExecutionCommand<ExecuteODataRequestCommand>
{
    protected override void Execute(ODataResponseMargin margin) => margin.ExecuteRequestAtCaret();
}

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.ExecuteODataDocumentCmdId)]
internal sealed class ExecuteODataDocumentCommand : ODataExecutionCommand<ExecuteODataDocumentCommand>
{
    protected override void Execute(ODataResponseMargin margin) => margin.RunDocument();
}
