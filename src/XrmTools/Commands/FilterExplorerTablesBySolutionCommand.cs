#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using System;
using System.Threading.Tasks;
using XrmTools.DataverseExplorer.Views;

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.FilterExplorerTablesBySolutionCmdId)]
internal sealed class FilterExplorerTablesBySolutionCommand : BaseCommand<FilterExplorerTablesBySolutionCommand>
{
    protected override void BeforeQueryStatus(EventArgs e)
    {
        var explorer = DataverseExplorerWindow.Current;
        Command.Visible = explorer?.Collection == null;
        Command.Enabled = explorer?.CanPickSolution == true;
        Command.Text = explorer == null ? "Filter by solution" : explorer.SolutionCaption.Replace("&", "&&");
    }

    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(Package.DisposalToken);
        if (DataverseExplorerWindow.Current is { CanPickSolution: true } explorer)
            await explorer.ToggleSolutionPickerAsync();
    }
}
