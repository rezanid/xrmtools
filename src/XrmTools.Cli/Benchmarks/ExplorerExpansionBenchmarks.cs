using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;

namespace XrmTools.Cli.Benchmarks;

[MemoryDiagnoser]
public class ExplorerExpansionBenchmarks
{
    private const string FormsBefore = DataverseWebApi.ApiRoot +
        "systemforms?$select=formid,formxmlmanaged,formpresentation,uniquename,ismanaged,isdefault,name,publishedon,description,type,canbedeleted,iscustomizable,formactivationstate&$filter=objecttypecode eq 'account'";
    private const string ViewsBefore = DataverseWebApi.ApiRoot +
        "savedqueries?$select=savedqueryid,name,description,querytype,isquickfindquery,isdefault,advancedgroupby,conditionalformatting,enablecrosspartition,iscustom,isdefault,isuserdefined,offlinesqlquery,statecode,statuscode,modifiedon,createdon&$filter=returnedtypecode eq 'account'";
    private static readonly EnvironmentProfile Profile = new("Bench", new Uri("https://contoso.crm.dynamics.com"));
    private static readonly JsonSerializerOptions FixtureOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly byte[] Metadata = JsonSerializer.SerializeToUtf8Bytes(new
    {
        Attributes = Enumerable.Range(0, 100).Select(i => new { LogicalName = $"column{i:000}", AttributeType = "String" })
    });
    private static readonly byte[] FormSummaries = FormResponse(includeUnusedFields: false);
    private static readonly byte[] FormDetails = FormResponse(includeUnusedFields: true);
    private static readonly byte[] ViewSummaries = ViewResponse(includeUnusedFields: false);
    private static readonly byte[] ViewDetails = ViewResponse(includeUnusedFields: true);
    private BackendHarness backend = null!;

    [Params(0, 20)]
    public int StubDelayMs { get; set; }

    [GlobalSetup]
    public async Task SetupAsync() => backend = await BackendHarness.CreateAsync(Profile, RespondAsync, CancellationToken.None);

    [GlobalCleanup]
    public ValueTask CleanupAsync() => backend.DisposeAsync();

    [Benchmark(Baseline = true)]
    public async Task<int> SequentialRelaysAsync()
    {
        using var buffer = new MemoryStream();
        await backend.TransferAsync(ExplorerRequest("explorer.tableMetadata"), null, buffer);
        buffer.Position = 0;
        var metadata = JsonSerializer.Deserialize(buffer, ExplorerMetadataJson.Default.DataverseTableMetadata)!;

        buffer.SetLength(0);
        await backend.TransferAsync(HttpMethod.Get, FormsBefore, null, buffer);
        buffer.Position = 0;
        var forms = JsonSerializer.Deserialize(buffer, DataverseMetadataJson.Default.SummaryListExplorerForm)!.Value!;

        buffer.SetLength(0);
        await backend.TransferAsync(HttpMethod.Get, ViewsBefore, null, buffer);
        buffer.Position = 0;
        var views = JsonSerializer.Deserialize(buffer, DataverseMetadataJson.Default.SummaryListExplorerView)!.Value!;
        return metadata.Columns.Length + forms.Length + views.Length;
    }

    [Benchmark]
    public async Task<int> CombinedBackendAsync()
    {
        using var buffer = new MemoryStream();
        await backend.TransferAsync(ExplorerRequest("explorer.tableChildren"), null, buffer);
        buffer.Position = 0;
        var children = JsonSerializer.Deserialize(buffer, ExplorerMetadataJson.Default.ExplorerTableChildren)!;
        return children.Metadata.Columns.Length + children.Forms.Length + children.Views.Length;
    }

    private static BackendRequest ExplorerRequest(string operation) =>
        new() { Operation = operation, Environment = Profile.Name, Table = "account" };

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (StubDelayMs > 0) await Task.Delay(StubDelayMs, token);
        var uri = request.RequestUri!;
        var payload = uri.AbsolutePath switch
        {
            DataverseWebApi.ApiRoot + "systemforms" => uri.Query.Contains("formxmlmanaged", StringComparison.Ordinal) ? FormDetails : FormSummaries,
            DataverseWebApi.ApiRoot + "savedqueries" => uri.Query.Contains("offlinesqlquery", StringComparison.Ordinal) ? ViewDetails : ViewSummaries,
            _ => Metadata
        };
        var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static byte[] FormResponse(bool includeUnusedFields) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        value = Enumerable.Range(0, 10).Select(i => new
        {
            formid = Guid.NewGuid(), name = $"Form {i}", type = 2, formpresentation = 1,
            formxmlmanaged = includeUnusedFields ? new string('x', 2048) : null
        })
    }, FixtureOptions);

    private static byte[] ViewResponse(bool includeUnusedFields) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        value = Enumerable.Range(0, 20).Select(i => new
        {
            savedqueryid = Guid.NewGuid(), name = $"View {i}", querytype = 0,
            offlinesqlquery = includeUnusedFields ? new string('x', 512) : null
        })
    }, FixtureOptions);
}
