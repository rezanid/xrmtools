#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using System;
using System.Threading.Tasks;
using XrmTools.FetchXml;
using XrmTools.FetchXml.Margin;
using XrmTools.Helpers;

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.ExecuteFetchXmlQueryCmdId)]
internal sealed class ExecuteFetchXmlQueryCommand : BaseCommand<ExecuteFetchXmlQueryCommand>
{
    protected override void BeforeQueryStatus(EventArgs e) => Command.Enabled = GetExecutionMargin() is not null;

    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        GetExecutionMargin()?.ExecuteOrCancel();
    }

    private static BrowserMargin? GetExecutionMargin()
    {
        var view = EditorCommandRouting.GetActiveView();
        if (view is null || !view.TextBuffer.ContentType.IsOfType(FetchXmlLspContentType.Name))
            return null;

        return view.Properties.TryGetProperty(typeof(BrowserMargin), out BrowserMargin margin) &&
            margin is { Enabled: true, IsExecuting: false } ? margin : null;
    }
}
