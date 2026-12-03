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
using XrmTools.Logging.Compatibility;

[Export(typeof(IExplorerCommandProvider))]
internal sealed class TableODataCommandProvider : IExplorerCommandProvider
{
    private readonly ILogger _logger;
    private readonly AsyncRelayCommand<RequestTarget> _command;

    [ImportingConstructor]
    public TableODataCommandProvider(ILogger<TableODataCommandProvider> logger)
    {
        _logger = logger;
        _command = new AsyncRelayCommand<RequestTarget>(ExecuteAsync, target => target is { Token.IsCancellationRequested: false });
    }

    public IEnumerable<ExplorerMenuItem> GetCommands(ExplorerNodeBase node)
    {
        if (node is not TableNode { EntitySetName: { } entitySet } || string.IsNullOrWhiteSpace(entitySet)) yield break;

        yield return new ExplorerMenuItem
        {
            Header = "Generate OData request",
            Children = [Item("GET"), Item("PATCH"), Item("POST"), Item("DELETE")],
        };

        ExplorerMenuItem Item(string method) => new()
        {
            Header = method,
            Command = _command,
            CommandParameter = new RequestTarget(entitySet, method, node.SessionToken),
        };
    }

    private async Task ExecuteAsync(RequestTarget? target)
    {
        if (target is not { Token.IsCancellationRequested: false }) return;
        try
        {
            var request = CreateTemplate(target.EntitySet, target.Method);
            await GeneratedExplorerDocument.OpenAsync(request, "OData request", target.Token);
        }
        catch (OperationCanceledException) when (target.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Table OData request generation failed.");
            await VS.MessageBox.ShowErrorAsync(Vsix.Name, "OData request generation failed. " + ex.Message);
        }
    }

    internal static GeneratedClient CreateTemplate(string entitySet, string method)
    {
        const string rowId = "# Set @rowId = <row GUID> before executing.\n";
        const string jsonBody = "Content-Type: application/json\n\n{}\n";
        string content = method switch
        {
            "GET" => $"# @assert status == 200\nGET /{entitySet}?$top=10\n",
            "PATCH" => rowId + $"# Add the columns to update to the JSON body.\n# @assert status == 204\nPATCH /{entitySet}({{{{rowId}}}})\nIf-Match: *\n" + jsonBody,
            "POST" => $"# Add the columns for the new row to the JSON body.\n# @assert status == 204\nPOST /{entitySet}\n" + jsonBody,
            "DELETE" => rowId + $"# @assert status == 204\nDELETE /{entitySet}({{{{rowId}}}})\n",
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };
        return new GeneratedClient($"{entitySet}-{method.ToLowerInvariant()}.odata", content.Replace("\n", Environment.NewLine));
    }

    private sealed record RequestTarget(string EntitySet, string Method, CancellationToken Token);
}
