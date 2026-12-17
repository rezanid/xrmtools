#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using System;
using System.IO;
using System.Threading.Tasks;
using XrmTools.FetchXml.Margin;
using XrmTools.Helpers;
using XrmTools.Sql;

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.ExecuteSqlQueryCmdId)]
internal sealed class ExecuteSqlQueryCommand : BaseCommand<ExecuteSqlQueryCommand>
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
        return view is not null && view.TextBuffer.ContentType.IsOfType(SqlContentType.Name) &&
            view.Properties.TryGetProperty(typeof(BrowserMargin), out BrowserMargin margin) && margin.Enabled ? margin : null;
    }
}

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.NewSqlFileCmdId)]
internal sealed class NewSqlFileCommand : BaseCommand<NewSqlFileCommand>
{
    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        var project = await VS.Solutions.GetActiveProjectAsync();
        if (project is null) return;
        var activeItem = await FileHelper.FindActiveItemAsync();
        await FileHelper.AddItemAsync(NewName, """
            SELECT TOP 10 a.accountid, a.name
            FROM account AS a
            WHERE a.statecode = 0
            ORDER BY a.name, a.accountid
            """, activeItem ?? project, selectItem: true);
    }

    private static string NewName(string directory)
    {
        for (int i = 1; i < 1000; i++)
        {
            var name = $"Query{i}.xsql";
            var path = Path.Combine(directory, name);
            if (!File.Exists(path) && !Directory.Exists(path)) return name;
        }
        throw new InvalidOperationException("Unable to generate a unique SQL filename.");
    }
}
