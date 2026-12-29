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
          {"LogicalName":"name","AttributeType":"String","IsValidForRead":true},
          {"LogicalName":"createdon","AttributeType":"DateTime","IsValidForRead":true}]}
        """u8.ToArray();
    private static readonly byte[] ContactMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"fullname","AttributeType":"String","IsValidForRead":true},
          {"LogicalName":"parentcustomerid","AttributeType":"Customer","IsValidForRead":true},
          {"LogicalName":"parentcontactid","AttributeType":"Lookup","IsValidForRead":true},
          {"LogicalName":"new_interests","AttributeType":"MultiSelectPicklist","IsValidForRead":true}],
         "ManyToOneRelationships":[
          {"ReferencedEntity":"account","ReferencedAttribute":"accountid",
           "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"},
          {"ReferencedEntity":"contact","ReferencedAttribute":"contactid",
           "ReferencingEntity":"contact","ReferencingAttribute":"parentcontactid"}]}
        """u8.ToArray();
    private static readonly byte[] DateBehaviors = """
        {"value":[{"LogicalName":"createdon","DateTimeBehavior":{"Value":"UserLocal"}}]}
        """u8.ToArray();
    private static readonly byte[] StringLengths = """
        {"value":[{"LogicalName":"name","MaxLength":100}]}
        """u8.ToArray();
    private static readonly byte[] ChoiceOptions = """
        {"OptionSet":{"Options":[{"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Art"}}}]},
         "GlobalOptionSet":{"Options":[]}}
        """u8.ToArray();
    private static readonly byte[] Rows = JsonSerializer.SerializeToUtf8Bytes(new
    {
        value = new[] { new { name = "Account", c_x002e_fullname = "Contact" } }
    });
    private readonly Dictionary<string, byte[]> projectedMetadata = new(StringComparer.OrdinalIgnoreCase);

    private BackendHarness backend = null!;
    private CliApplication cli = null!;
    private HttpClient cliHttp = null!;
    private DirectoryInfo cliDirectory = null!;
    private string[] cliArgs = null!;
    private int backendMetadataRequests;
    private int cliMetadataRequests;
    private long backendMetadataBytes;
    private long cliMetadataBytes;

    [Params("Simple", "SimpleParameterized", "ParameterizedJoin", "RepeatedJoin", "SelfJoin",
        "CaseVariantJoin", "DateBehavior", "StringLength", "RepeatedChoice")]
    public string Scenario { get; set; } = null!;

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        AddProjectedResponses("account", AccountMetadata, "accountid", "name", "createdon");
        AddProjectedResponses("contact", ContactMetadata, "contactid", "fullname", "parentcustomerid", "parentcontactid", "new_interests");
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
        cliArgs = Query.Contains("@name", StringComparison.Ordinal)
            ? ["sql", "explain", sqlPath, "--env", Profile.Name, "--param", "name=Example"]
            : ["sql", "explain", sqlPath, "--env", Profile.Name];
        if (await cli.RunAsync(cliArgs, TextWriter.Null, TextWriter.Null, CancellationToken.None) != 0)
            throw new InvalidOperationException("The synthetic CLI planning request failed.");
        var plan = await PrepareAsync();
        Console.WriteLine($"Synthetic metadata requests and payload per warm plan ({Scenario}): " +
            $"CLI={cliMetadataRequests}/{cliMetadataBytes} bytes, backend={backendMetadataRequests}/{backendMetadataBytes} bytes");
        if (plan.Columns.Length == 0) throw new InvalidOperationException("The SQL plan had no projected columns.");
        cliMetadataRequests = 0;
        backendMetadataRequests = 0;
        cliMetadataBytes = 0;
        backendMetadataBytes = 0;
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
            ProfileId = backend.ProfileId,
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

        var metadata = path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal) ? ChoiceOptions
            : path.Contains("DateTimeAttributeMetadata", StringComparison.Ordinal) ? DateBehaviors
            : path.Contains("StringAttributeMetadata", StringComparison.Ordinal) ? StringLengths
            : ReadProjectedMetadata(request);
        if (cliRequest)
        {
            Interlocked.Increment(ref cliMetadataRequests);
            Interlocked.Add(ref cliMetadataBytes, metadata.Length);
        }
        else
        {
            Interlocked.Increment(ref backendMetadataRequests);
            Interlocked.Add(ref backendMetadataBytes, metadata.Length);
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(metadata) });
    }

    private byte[] ReadProjectedMetadata(HttpRequestMessage request)
    {
        string table = request.RequestUri!.AbsolutePath.Contains("LogicalName='contact'", StringComparison.OrdinalIgnoreCase)
            ? "contact" : "account";
        string[] names = table == "contact"
            ? ["contactid", "fullname", "parentcustomerid", "parentcontactid", "new_interests"]
            : ["accountid", "name", "createdon"];
        string query = Uri.UnescapeDataString(request.RequestUri.OriginalString);
        bool attributesExpanded = query.Contains("Attributes(", StringComparison.OrdinalIgnoreCase);
        bool includeAll = attributesExpanded && !query.Contains("$filter=LogicalName eq", StringComparison.OrdinalIgnoreCase);
        int mask = 0;
        for (int i = 0; i < names.Length; i++)
            if (includeAll || query.Contains($"'{names[i]}'", StringComparison.OrdinalIgnoreCase))
                mask |= 1 << i;
        bool includeRelationships = query.Contains("ManyToOneRelationships", StringComparison.OrdinalIgnoreCase);
        return projectedMetadata[$"{table}:{mask}:{includeRelationships}"];
    }

    private void AddProjectedResponses(string table, byte[] source, params string[] names)
    {
        using var document = JsonDocument.Parse(source);
        var root = document.RootElement;
        var attributes = root.GetProperty("Attributes").EnumerateArray().ToArray();
        int all = 1 << names.Length;
        for (int mask = 0; mask < all; mask++)
        {
            var selected = attributes.Where(attribute =>
            {
                var name = attribute.GetProperty("LogicalName").GetString();
                int index = Array.FindIndex(names, candidate =>
                    string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
                return index >= 0 && (mask & (1 << index)) != 0;
            }).ToArray();
            for (int relation = 0; relation < 2; relation++)
            {
                var response = new Dictionary<string, object?>
                {
                    ["EntitySetName"] = root.GetProperty("EntitySetName"),
                    ["PrimaryIdAttribute"] = root.GetProperty("PrimaryIdAttribute"),
                    ["Attributes"] = selected
                };
                if (relation != 0)
                {
                    foreach (string field in new[]
                        { "ManyToOneRelationships", "OneToManyRelationships", "ManyToManyRelationships", "Keys" })
                        response[field] = root.TryGetProperty(field, out var value) ? value : Array.Empty<object>();
                }
                projectedMetadata[$"{table}:{mask}:{relation != 0}"] = JsonSerializer.SerializeToUtf8Bytes(response);
            }
        }
    }

    private string Query => Scenario switch
    {
        "Simple" => "SELECT name FROM account",
        "SimpleParameterized" => "SELECT name FROM account WHERE name = @name",
        "ParameterizedJoin" =>
            "SELECT a.name, c.fullname FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid WHERE c.fullname = @name",
        "RepeatedJoin" =>
            "SELECT a.name, c.fullname AS contact_name, p.fullname AS parent_name FROM account AS a " +
            "JOIN contact AS c ON c.parentcustomerid = a.accountid JOIN contact AS p ON p.parentcustomerid = a.accountid",
        "SelfJoin" =>
            "SELECT c1.fullname AS child_name, c2.fullname AS parent_name FROM contact AS c1 " +
            "JOIN contact AS c2 ON c2.parentcontactid = c1.contactid",
        "CaseVariantJoin" =>
            "SELECT a.name, c.fullname AS contact_name, p.fullname AS parent_name FROM account AS a " +
            "JOIN contact AS c ON c.parentcustomerid = a.accountid JOIN CONTACT AS p ON p.parentcustomerid = a.accountid",
        "DateBehavior" => "SELECT name FROM account WHERE createdon >= '2024-01-01T00:00:00Z'",
        "StringLength" => "SELECT DISTINCT name FROM account",
        "RepeatedChoice" =>
            "SELECT new_interests AS interests_a, new_interests AS interests_b FROM contact",
        _ => throw new InvalidOperationException($"Unknown benchmark scenario '{Scenario}'.")
    };

    private async Task<SqlPreparedQuery> PrepareAsync()
    {
        var request = new BackendRequest
        {
            Operation = "sql.plan",
            ProfileId = backend.ProfileId,
            Sql = Query,
            SqlParameters = Query.Contains("@name", StringComparison.Ordinal)
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["name"] = "Example" }
                : null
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
