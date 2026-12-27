namespace XrmTools.Cli.Benchmarks;

using System.Net;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class MetadataSessionOverheadBenchmarks
{
    private static readonly EnvironmentProfile Profile = new("Bench", new Uri("https://bench.crm.dynamics.com/"));
    private static readonly DataverseTableProjection NameProjection =
        DataverseTableProjection.SelectedColumns(["name"]);
    private static readonly byte[] TableMetadata = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
          {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"name","AttributeType":"String","IsValidForRead":true}]}
        """u8.ToArray();
    private static readonly byte[] StringMetadata =
        """{"value":[{"LogicalName":"name","MaxLength":100}]}"""u8.ToArray();

    private HttpClient http = null!;
    private BackendConnections connections = null!;
    private MetadataHandler handler = null!;
    private string revisionDirectory = null!;
    private AuthenticationRevisionStore revisions = null!;
    private DataverseEnvironmentConnection connection = null!;
    private IDataverseMetadataSession warmedSession = null!;

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        handler = new(RespondImmediatelyAsync);
        http = new HttpClient(handler);
        connections = new BackendConnections(http, _ => new BackendAuthentication());
        revisionDirectory = Path.Combine(Path.GetTempPath(), "xrmtools-bench-" + Guid.NewGuid().ToString("N"));
        revisions = new AuthenticationRevisionStore(revisionDirectory);
        connection = new(Profile, connections, revisions);
        warmedSession = DataverseMetadata.OpenSession(connection, CancellationToken.None);
        _ = await warmedSession.GetTableAsync("account", NameProjection);
        handler.ResetCount();
    }

    [Benchmark]
    public object SessionConstruction() =>
        DataverseMetadata.OpenSession(connection, CancellationToken.None);

    [Benchmark]
    public int CompletedCacheHit()
    {
        var result = warmedSession.GetTableAsync("account", NameProjection);
        if (!result.IsCompletedSuccessfully)
            throw new InvalidOperationException("The prepared metadata cache hit was not completed.");
        return result.Result.Columns.Length;
    }

    [Benchmark]
    public async Task<int> OneColdTableLookupAsync()
    {
        var session = DataverseMetadata.OpenSession(connection, CancellationToken.None);
        return (await session.GetTableAsync("account", NameProjection)).Columns.Length;
    }

    [Benchmark]
    public async Task<int> TwoProjectionMissesAsync()
    {
        var before = handler.RequestCount;
        var session = DataverseMetadata.OpenSession(connection, CancellationToken.None);
        var name = session.GetTableAsync("account", NameProjection);
        var id = session.GetTableAsync("account",
            DataverseTableProjection.SelectedColumns(["accountid"]));
        var tables = await Task.WhenAll(name, id);
        if (handler.RequestCount - before != 2)
            throw new InvalidOperationException("Different projections must issue independent metadata requests.");
        return tables[0].Columns.Length + tables[1].Columns.Length;
    }

    [Benchmark]
    public async Task<int> ConcurrentEquivalentMissesAsync()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.SetResponder((_, _) => response.Task);
        var before = handler.RequestCount;
        var session = DataverseMetadata.OpenSession(connection, CancellationToken.None);
        var requests = new Task<DataverseTableMetadata>[8];
        for (int i = 0; i < requests.Length; i++)
            requests[i] = session.GetTableAsync("account",
                DataverseTableProjection.SelectedColumns(["NAME"]));

        DataverseTableMetadata[] tables;
        try
        {
            response.SetResult(CreateResponse(TableMetadata));
            tables = await Task.WhenAll(requests);
        }
        finally
        {
            handler.SetResponder(RespondImmediatelyAsync);
        }
        if (handler.RequestCount - before != 1)
            throw new InvalidOperationException("Concurrent equivalent metadata requests were not deduplicated.");
        return tables.Length;
    }

    [GlobalCleanup]
    public void CleanUp()
    {
        http.Dispose();
        revisions.Dispose();
        Directory.Delete(revisionDirectory, recursive: true);
    }

    private Task<HttpResponseMessage> RespondImmediatelyAsync(HttpRequestMessage request, CancellationToken _)
    {
        var path = request.RequestUri!.OriginalString;
        var payload = path.Contains("StringAttributeMetadata", StringComparison.Ordinal)
            ? StringMetadata
            : TableMetadata;
        return Task.FromResult(CreateResponse(payload));
    }

    private static HttpResponseMessage CreateResponse(byte[] payload) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(payload)
    };

    private sealed class MetadataHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder = responder;
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public void ResetCount() => Interlocked.Exchange(ref requestCount, 0);

        public void SetResponder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> next) =>
            Volatile.Write(ref responder, next);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.requestCount);
            return Volatile.Read(ref responder)(request, cancellationToken);
        }
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
