#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using System;
using System.Threading.Tasks;
using XrmTools.Helpers;
using XrmTools.OData;

internal abstract class ODataEditorCommand<T> : BaseCommand<T> where T : class, new()
{
    protected static ODataResponseMargin? GetActiveMargin() =>
        EditorCommandRouting.GetActiveView() is { } view &&
        view.TextBuffer.ContentType.IsOfType(ODataContentType.Name) &&
        view.Properties.TryGetProperty(typeof(ODataResponseMargin), out ODataResponseMargin margin) ? margin : null;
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
