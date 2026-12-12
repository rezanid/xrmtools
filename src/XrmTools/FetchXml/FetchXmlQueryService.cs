#nullable enable
namespace XrmTools.FetchXml;

using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.WebApi;
using XrmTools.WebApi.Batch;
using XrmTools.WebApi.Messages;

[Export]
[method: ImportingConstructor]
internal sealed class FetchXmlQueryService(IEnvironmentProvider environments, IDataverseConnection connection)
{
    internal async Task<FetchXmlRun> StartAsync(FetchXmlExecutionInput input, int pageSize, CancellationToken token)
    {
        var selected = await environments.GetActiveEnvironmentAsync(false).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No Dataverse environment is selected.");
        var environment = selected with { };
        var serviceUrl = environment.BaseServiceUrl ?? throw new InvalidOperationException("The selected Dataverse environment has no service URL.");
        var logicalName = Uri.EscapeDataString(input.EntityName.Replace("'", "''"));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"EntityDefinitions(LogicalName='{logicalName}')?$select=EntitySetName");
        using var response = await connection.SendAsync(environment, request, false, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await response.AsServiceExceptionAsync().ConfigureAwait(false);
        var metadata = await response.Content.ReadRootAsync().ConfigureAwait(false);
        var entitySet = (string?)metadata["EntitySetName"] ?? throw new InvalidOperationException("The selected table has no entity set.");
        return new FetchXmlRun(input.Xml, pageSize, async (xml, ct) =>
        {
            using var fetch = new FetchXmlRequest(entitySet, xml, includeAnnotations: true);
            using var batch = new BatchRequest(serviceUrl) { Requests = [fetch] };
            using var raw = await connection.SendAsync(environment, batch, false, ct).ConfigureAwait(false);
            if (!raw.IsSuccessStatusCode && !raw.Content.IsMimeMultipartContent())
                throw await raw.AsServiceExceptionAsync().ConfigureAwait(false);
            var responseBatch = await batch.CreateResponseAsync(raw, ct).ConfigureAwait(false);
            using var result = (await responseBatch.ParseResponseAsync(ct).ConfigureAwait(false)).FirstOrDefault()
                ?? throw new InvalidOperationException("The Web API returned no FetchXML response.");
            var page = await fetch.CreateResponseAsync(result, ct).ConfigureAwait(false);
            return new FetchXmlQueryPage(page.Records, page.MoreRecords, page.FetchxmlPagingCookie);
        });
    }
}
