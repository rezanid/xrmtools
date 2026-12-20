#nullable enable
namespace XrmTools.DataverseExplorer.Services;

using Community.VisualStudio.Toolkit;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.CodeGen.CustomApi;
using XrmTools.DataverseExplorer.Models;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.Logging.Compatibility;

[Export(typeof(IExplorerCommandProvider))]
internal sealed class TableSqlCommandProvider : IExplorerCommandProvider
{
    private readonly CliBackendClient backend;
    private readonly ILogger<TableSqlCommandProvider> logger;
    private readonly AsyncRelayCommand<TableTarget> command;

    [ImportingConstructor]
    public TableSqlCommandProvider(CliBackendClient backend, ILogger<TableSqlCommandProvider> logger)
    {
        this.backend = backend;
        this.logger = logger;
        command = new AsyncRelayCommand<TableTarget>(ExecuteAsync, target => target is { Token.IsCancellationRequested: false });
    }

    public IEnumerable<ExplorerMenuItem> GetCommands(ExplorerNodeBase node)
    {
        if (node is not TableNode table || !FetchXmlExplorerDragItem.IsLogicalName(table.LogicalName) ||
            FetchXmlExplorerDragItem.PrimaryColumnFor(table) is not { } column) yield break;

        yield return new ExplorerMenuItem
        {
            Header = "Generate Dataverse SQL query",
            Command = command,
            CommandParameter = new TableTarget(table.LogicalName, column, table.SessionToken),
        };
    }

    private async Task ExecuteAsync(TableTarget? target)
    {
        if (target is not { Token.IsCancellationRequested: false }) return;
        try
        {
            var result = await backend.CallAsync("sql.template", new
            {
                table = target.Table, primaryColumn = target.Column, newLine = Environment.NewLine
            }, target.Token).ConfigureAwait(false);
            var text = result.GetProperty("sqlTemplate").GetString()!;
            await GeneratedExplorerDocument.OpenAsync(new GeneratedClient(target.Table + ".xsql", text), "Dataverse SQL query", target.Token);
        }
        catch (OperationCanceledException) when (target.Token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Dataverse SQL query generation failed.");
            await VS.MessageBox.ShowErrorAsync(Vsix.Name, "Dataverse SQL query generation failed. " + exception.Message);
        }
    }

    private sealed record TableTarget(string Table, string Column, CancellationToken Token);
}
