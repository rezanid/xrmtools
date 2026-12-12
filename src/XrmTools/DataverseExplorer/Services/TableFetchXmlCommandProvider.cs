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
using XrmTools.FetchXml;
using XrmTools.Logging.Compatibility;

[Export(typeof(IExplorerCommandProvider))]
internal sealed class TableFetchXmlCommandProvider : IExplorerCommandProvider
{
    private readonly ILogger _logger;
    private readonly AsyncRelayCommand<TableTarget> _command;

    [ImportingConstructor]
    public TableFetchXmlCommandProvider(ILogger<TableFetchXmlCommandProvider> logger)
    {
        _logger = logger;
        _command = new AsyncRelayCommand<TableTarget>(ExecuteAsync, target => target is { Token.IsCancellationRequested: false });
    }

    public IEnumerable<ExplorerMenuItem> GetCommands(ExplorerNodeBase node)
    {
        if (node is not TableNode table || !FetchXmlExplorerDragItem.IsLogicalName(table.LogicalName)) yield break;

        yield return new ExplorerMenuItem
        {
            Header = "Generate FetchXML query",
            Command = _command,
            CommandParameter = new TableTarget(table.LogicalName, FetchXmlExplorerDragItem.PrimaryColumnFor(table), table.SessionToken),
        };
    }

    private async Task ExecuteAsync(TableTarget? target)
    {
        if (target is not { Token.IsCancellationRequested: false }) return;
        try
        {
            await GeneratedExplorerDocument.OpenAsync(CreateTemplate(target.Table, target.Column), "FetchXML query", target.Token);
        }
        catch (OperationCanceledException) when (target.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Table FetchXML query generation failed.");
            await VS.MessageBox.ShowErrorAsync(Vsix.Name, "FetchXML query generation failed. " + ex.Message);
        }
    }

    internal static GeneratedClient CreateTemplate(string table, string? column) =>
        new(table + ".fetch", FetchXmlExplorerDropEdit.CreateQuery(table, column, Environment.NewLine, "  "));

    private sealed record TableTarget(string Table, string? Column, CancellationToken Token);
}
