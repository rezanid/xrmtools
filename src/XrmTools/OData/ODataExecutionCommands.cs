#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using System;
using System.Threading.Tasks;
using XrmTools.OData;

internal abstract class ODataEditorCommand<T> : BaseCommand<T> where T : class, new()
{
    protected static ODataResponseMargin? GetActiveMargin() =>
        GetActiveView() is { } view &&
        view.Properties.TryGetProperty(typeof(ODataResponseMargin), out ODataResponseMargin margin) ? margin : null;

    private static IWpfTextView? GetActiveView()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ServiceProvider.GlobalProvider.GetService(typeof(SVsTextManager)) is not IVsTextManager textManager ||
            ErrorHandler.Failed(textManager.GetActiveView(1, null, out var activeView)) || activeView is null ||
            ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) is not IComponentModel components)
            return null;

        var view = components.GetService<IVsEditorAdaptersFactoryService>()?.GetWpfTextView(activeView);
        return view is { IsClosed: false } && view.TextBuffer.ContentType.IsOfType(ODataContentType.Name) ? view : null;
    }
}

internal abstract class ODataExecutionCommand<T> : ODataEditorCommand<T> where T : class, new()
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

internal abstract class CopyODataUrlCommand<T> : ODataEditorCommand<T> where T : class, new()
{
    protected abstract bool Absolute { get; }

    protected override void BeforeQueryStatus(EventArgs e)
    {
        var margin = GetActiveMargin();
        Command.Visible = margin != null;
        Command.Enabled = margin?.CanCopyRequestUrl == true;
    }

    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (GetActiveMargin() is { } margin)
            await margin.CopyRequestUrlAsync(Absolute);
    }
}

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.CopyODataRelativeUrlCmdId)]
internal sealed class CopyODataRelativeUrlCommand : CopyODataUrlCommand<CopyODataRelativeUrlCommand>
{
    protected override bool Absolute => false;
}

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.CopyODataAbsoluteUrlCmdId)]
internal sealed class CopyODataAbsoluteUrlCommand : CopyODataUrlCommand<CopyODataAbsoluteUrlCommand>
{
    protected override bool Absolute => true;
}
