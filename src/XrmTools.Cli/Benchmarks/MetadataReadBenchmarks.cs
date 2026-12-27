namespace XrmTools.Cli.Benchmarks;

using System.Net;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Runtime.Metadata;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class MetadataReadBenchmarks
{
    private static readonly EnvironmentProfile Profile = new("Bench", new Uri("https://bench.crm.dynamics.com/"));

    private BackendConnections connections = null!;
    private HttpClient http = null!;
    private byte[] explorerMetadata = null!;
    private byte[] sqlMetadata = null!;
    private byte[] narrowSqlMetadata = null!;
    private int metadataRequests;
    private long metadataBytes;
    private string revisionDirectory = null!;
    private AuthenticationRevisionStore revisions = null!;

    [Params(10, 100, 500)]
    public int AttributeCount { get; set; }

    [Params(false, true)]
    public bool SqlPlanningProjection { get; set; }

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        var explorerAttributes = new object[AttributeCount];
        var sqlAttributes = new object[AttributeCount];
        for (int i = 0; i < explorerAttributes.Length; i++)
        {
            string name = i == 0 ? "accountid" : $"column{i:D4}";
            explorerAttributes[i] = new
            {
                LogicalName = name,
                SchemaName = name,
                AttributeType = i == 0 ? "Uniqueidentifier" : "String",
                DisplayName = new { UserLocalizedLabel = new { Label = $"Column {i:D4}" } },
                Description = new { UserLocalizedLabel = new { Label = $"Synthetic description {i:D4}" } },
                IsPrimaryId = i == 0
            };
            sqlAttributes[i] = new
            {
                LogicalName = name,
                SchemaName = name,
                AttributeType = i == 0 ? "Uniqueidentifier" : "String",
                AttributeTypeName = new { Value = i == 0 ? "UniqueidentifierType" : "StringType" },
                DisplayName = new { UserLocalizedLabel = new { Label = $"Column {i:D4}" } },
                Description = new { UserLocalizedLabel = new { Label = $"Synthetic description {i:D4}" } },
                IsPrimaryId = i == 0,
                IsValidForRead = true
            };
        }
        explorerMetadata = Serialize(explorerAttributes);
        sqlMetadata = Serialize(sqlAttributes);
        narrowSqlMetadata = Serialize([sqlAttributes[1]], includeRelationships: false);
        Console.WriteLine($"Synthetic metadata responses ({AttributeCount} attributes): Explorer={explorerMetadata.Length} bytes, " +
            $"SQL full={sqlMetadata.Length} bytes, SQL one-column={narrowSqlMetadata.Length} bytes.");

        byte[] Serialize(object[] attributes, bool includeRelationships = true)
        {
            var table = new Dictionary<string, object?>
            {
                ["EntitySetName"] = "accounts",
                ["PrimaryIdAttribute"] = "accountid",
                ["Attributes"] = attributes
            };
            if (includeRelationships)
            {
                table["ManyToOneRelationships"] = Array.Empty<object>();
                table["OneToManyRelationships"] = Array.Empty<object>();
                table["ManyToManyRelationships"] = Array.Empty<object>();
                table["Keys"] = Array.Empty<object>();
            }
            return JsonSerializer.SerializeToUtf8Bytes(table);
        }

        var handler = new StubDataverseHandler((request, _) =>
        {
            var uri = request.RequestUri!.OriginalString;
            var payload = uri.Contains("$filter=LogicalName", StringComparison.Ordinal) ? narrowSqlMetadata
                : uri.Contains("AttributeTypeName", StringComparison.Ordinal) ? sqlMetadata : explorerMetadata;
            Interlocked.Increment(ref metadataRequests);
            Interlocked.Add(ref metadataBytes, payload.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        });
        http = new HttpClient(handler);
        revisionDirectory = Path.Combine(Path.GetTempPath(), "xrmtools-bench-" + Guid.NewGuid().ToString("N"));
        revisions = new AuthenticationRevisionStore(revisionDirectory);
        connections = new BackendConnections(http, _ => new BackendAuthentication(), revisions);
        var columns = await ReadMetadataAsync();
        if (metadataRequests != 1 || columns != (SqlPlanningProjection ? 1 : AttributeCount) ||
            metadataBytes != (SqlPlanningProjection ? narrowSqlMetadata.Length : explorerMetadata.Length))
            throw new InvalidOperationException("The projected metadata fixture must retain its payload and single-request shape.");
        Console.WriteLine($"Metadata read warm-up ({(SqlPlanningProjection ? "SQL" : "Explorer")}): " +
            $"requests={metadataRequests}, responseBytes={metadataBytes}, columns={columns}.");
        metadataRequests = 0;
        metadataBytes = 0;
    }

    [Benchmark]
    public async Task<int> ReadMetadataAsync()
    {
        var session = connections.OpenMetadataSession(Profile, CancellationToken.None);
        var table = await session.GetTableAsync("account", SqlPlanningProjection
            ? DataverseTableProjection.SelectedColumns(["column0001"])
            : DataverseTableProjection.Full());
        return table.Columns.Length;
    }

    [GlobalCleanup]
    public void CleanUp()
    {
        http.Dispose();
        revisions.Dispose();
        Directory.Delete(revisionDirectory, recursive: true);
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
