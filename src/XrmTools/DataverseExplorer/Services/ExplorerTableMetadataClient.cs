#nullable enable
namespace XrmTools.DataverseExplorer.Services;

using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.WebApi;

internal interface IExplorerTableMetadataClient
{
    Task<ExplorerTableChildren> ReadChildrenAsync(string logicalName, CancellationToken cancellationToken);
    Task<ExplorerTable[]> ListAsync(string? logicalName, CancellationToken cancellationToken);
}

[Export(typeof(IExplorerTableMetadataClient))]
[method: ImportingConstructor]
internal sealed class ExplorerTableMetadataClient(IEnvironmentProvider environments, CliWebApiTransport transport) : IExplorerTableMetadataClient
{
    public async Task<ExplorerTableChildren> ReadChildrenAsync(string logicalName, CancellationToken cancellationToken)
    {
        var environment = await GetEnvironmentAsync().ConfigureAwait(false);
        return await transport.ReadTableChildrenAsync(environment, logicalName, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExplorerTable[]> ListAsync(string? logicalName, CancellationToken cancellationToken)
    {
        var environment = await GetEnvironmentAsync().ConfigureAwait(false);
        return await transport.ListTablesAsync(environment, logicalName, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DataverseEnvironment> GetEnvironmentAsync() =>
        await environments.GetActiveEnvironmentAsync(false).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No environment selected.");
}
