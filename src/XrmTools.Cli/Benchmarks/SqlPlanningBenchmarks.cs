namespace XrmTools.Cli.Benchmarks;

using System.Net;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using XrmTools.Cli.TestSupport;
using XrmTools.Cli.Sql;
using XrmTools.Connections;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class SqlPlanningBenchmarks
{
    private static readonly EnvironmentProfile Profile = new("Bench", new System.Uri("https://bench.crm.dynamics.com/"));
    private static readonly byte[] AccountMetadata = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
          {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"name","AttributeType":"String","IsValidForRead":true}]}
        """u8.ToArray();
    private static readonly byte[] ContactMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"fullname","AttributeType":"String","IsValidForRead":true},
          {"LogicalName":"parentcustomerid","AttributeType":"Customer","IsValidForRead":true}],
         "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
          "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
        """u8.ToArray();
    private static readonly byte[] Rows = JsonSerializer.SerializeToUtf8Bytes(new
    {
        value = new[] { new { name = "Account", c_x002e_fullname = "Contact" } }
    });

    private BackendHarness backend = null!;
    private CliApplication cli = null!;
    private HttpClient cliHttp = null!;
    private DirectoryInfo cliDirectory = null!;
    private string[] cliArgs = null!;
    private int backendMetadataRequests;
    private int cliMetadataRequests;

    [Params(false, true)]
    public bool ParameterizedJoin { get; set; }

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        backendMetadataRequests = 0;
        cliMetadataRequests = 0;
        backend = await BackendHarness.CreateAsync(Profile, RespondBackendAsync, CancellationToken.None);
        cliDirectory = Directory.CreateTempSubdirectory("xrmtools-sql-plan-");
        var profileStore = new FileEnvironmentProfileStore(Path.Combine(cliDirectory.FullName, "profiles"));
        await profileStore.AddAsync(Profile, CancellationToken.None);
        cliHttp = new HttpClient(new StubDataverseHandler(RespondCliAsync));
        var cliConnections = new BackendConnections(cliHttp, _ => new BackendAuthentication());
        var commands = new SqlCommands(new(() => profileStore), new(() => cliConnections));
        cli = new CliApplication("1.0", [commands.Group(_ => Task.CompletedTask)]);
        var sqlPath = Path.Combine(cliDirectory.FullName, "query.sql");
        await File.WriteAllTextAsync(sqlPath, Query);
        cliArgs = ["sql", "explain", sqlPath, "--env", Profile.Name, "--param", "name=Example"];
        if (await cli.RunAsync(cliArgs, TextWriter.Null, TextWriter.Null, CancellationToken.None) != 0)
            throw new InvalidOperationException("The synthetic CLI planning request failed.");
        var plan = await PrepareAsync();
        Console.WriteLine($"Synthetic metadata requests per warm plan ({(ParameterizedJoin ? "parameterized join" : "simple")}): CLI={cliMetadataRequests}, backend={backendMetadataRequests}");
        if (plan.Columns.Length == 0) throw new InvalidOperationException("The SQL plan had no projected columns.");
        cliMetadataRequests = 0;
        backendMetadataRequests = 0;
    }

    [Benchmark]
    public async Task<int> CliWarmPlanningAsync()
    {
        var exitCode = await cli.RunAsync(cliArgs, TextWriter.Null, TextWriter.Null, CancellationToken.None);
        if (exitCode != 0) throw new InvalidOperationException("The synthetic CLI planning request failed.");
        return 1;
    }

    [Benchmark]
    public async Task<int> BackendWarmPlanningAsync() => (await PrepareAsync()).Columns.Length;

    [Benchmark]
    public async Task<long> PlanningThroughFirstPageAsync()
    {
        var plan = await PrepareAsync();
        var request = new BackendRequest
        {
            Operation = "sql.page",
            Environment = Profile.Name,
            OrganizationUrl = Profile.OrganizationUrl.AbsoluteUri,
            FetchXml = plan.Translation.FetchXml,
            EntitySet = plan.EntitySet,
            Columns = plan.Columns.Select(column => column.Name).ToArray()
        };
        using var buffer = new MemoryStream();
        if (await backend.TransferAsync(request, null, buffer) != 200)
            throw new InvalidOperationException("The synthetic first page failed.");
        return buffer.Length;
    }

    private Task<HttpResponseMessage> RespondBackendAsync(HttpRequestMessage request, CancellationToken token) =>
        RespondAsync(request, token, cliRequest: false);

    private Task<HttpResponseMessage> RespondCliAsync(HttpRequestMessage request, CancellationToken token) =>
        RespondAsync(request, token, cliRequest: true);

    private Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken _, bool cliRequest)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (!path.Contains("EntityDefinitions", StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Rows) });

        if (cliRequest) Interlocked.Increment(ref cliMetadataRequests);
        else Interlocked.Increment(ref backendMetadataRequests);
        var metadata = path.Contains("LogicalName='contact'", StringComparison.Ordinal) ? ContactMetadata : AccountMetadata;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(metadata) });
    }

    private string Query => ParameterizedJoin
        ? "SELECT a.name, c.fullname FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid WHERE c.fullname = @name"
        : "SELECT name FROM account WHERE name = @name";

    private async Task<SqlPreparedQuery> PrepareAsync()
    {
        var request = new BackendRequest
        {
            Operation = "sql.plan",
            Environment = Profile.Name,
            Sql = Query,
            SqlParameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["name"] = "Example" }
        };
        var reply = await backend.CallAsync(request);
        return reply.SqlPlan ?? throw new InvalidOperationException(reply.Message);
    }

    [GlobalCleanup]
    public async Task CleanUpAsync()
    {
        await backend.DisposeAsync();
        cliHttp.Dispose();
        cliDirectory.Delete(recursive: true);
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
