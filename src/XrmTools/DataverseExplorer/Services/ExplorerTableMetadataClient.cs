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
    Task<ExplorerTableMetadata> ReadAsync(string logicalName, CancellationToken cancellationToken);
}

[Export(typeof(IExplorerTableMetadataClient))]
[method: ImportingConstructor]
internal sealed class ExplorerTableMetadataClient(IEnvironmentProvider environments, CliWebApiTransport transport) : IExplorerTableMetadataClient
{
    public async Task<ExplorerTableMetadata> ReadAsync(string logicalName, CancellationToken cancellationToken)
    {
        var environment = await environments.GetActiveEnvironmentAsync(false).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No environment selected.");
        return await transport.ReadTableMetadataAsync(environment, logicalName, cancellationToken).ConfigureAwait(false);
    }
}
