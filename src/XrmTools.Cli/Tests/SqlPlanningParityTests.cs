namespace XrmTools.Cli.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using XrmTools.Cli.Sql;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed class SqlPlanningParityTests
{
    private const string SimpleQuery = "SELECT name FROM account WHERE name = @name";
    private const string JoinQuery =
        "SELECT a.name, c.fullname FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid WHERE c.fullname = @name";
    private static readonly JsonSerializerOptions PlanJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task CliAndBackendProduceTheSamePlan(bool joined, int expectedMetadataReads)
    {
        var requests = new ConcurrentQueue<string>();
        await using var backend = await CreateBackendAsync(requests);
        using var directory = new TemporaryDirectory();
        var profiles = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "profiles"));
        await profiles.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        using var http = new HttpClient(new StubHttpHandler((request, _) => RespondAsync(request, requests)));
        var application = CreateApplication(profiles, new BackendConnections(http, _ => backend.Authentication));
        var path = Path.Combine(directory.Path, "query.sql");
        var sql = joined ? JoinQuery : SimpleQuery;
        await File.WriteAllTextAsync(path, sql, TestContext.Current.CancellationToken);
        var arguments = new[] { "sql", "explain", path, "--env", Fakes.Profile.Name, "--param", "name=Example" };

        var cliExplain = await RunCliAsync(application, arguments);
        Assert.Equal(0, cliExplain.Code);
        Assert.Equal(expectedMetadataReads, requests.Count);

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["name"] = "Example" };
        var reply = await backend.CallAsync(new()
        {
            Operation = "sql.plan", Environment = Fakes.Profile.Name, Sql = sql, SqlParameters = parameters
        });
        Assert.Equal("complete", reply.Kind);
        var plan = Assert.IsType<SqlPreparedQuery>(reply.SqlPlan);
        Assert.Equal(expectedMetadataReads * 2, requests.Count);

        using var cliJson = JsonDocument.Parse(cliExplain.Output);
        using var backendJson = JsonDocument.Parse(JsonSerializer.Serialize(reply.SqlExplanation, PlanJson));
        Assert.Equal(cliJson.RootElement.GetRawText(), backendJson.RootElement.GetRawText());
        Assert.Equal(cliJson.RootElement.GetProperty("columns").EnumerateArray()
                .Select(column => (column.GetProperty("name").GetString()!, column.GetProperty("type").GetString()!)),
            plan.Columns.Select(column => (column.Name, column.Type)));

        var cliTranslate = await RunCliAsync(application,
            ["sql", "translate", path, "--env", Fakes.Profile.Name, "--to", "fetchxml", "--param", "name=Example"]);
        Assert.True(cliTranslate.Code == 0, cliTranslate.Error);
        Assert.Equal(expectedMetadataReads * 3, requests.Count);
        using var translated = JsonDocument.Parse(cliTranslate.Output);
        Assert.Equal(plan.Translation.FetchXml, translated.RootElement.GetProperty("fetchXml").GetString());
    }

    [Theory]
    [InlineData("SELECT FROM account", "")]
    [InlineData("SELECT a.name FROM account", "Unknown table qualifier 'a'")]
    public async Task InvalidSqlFailsInBothAdaptersBeforeRemoteWork(string sql, string expectedMessage)
    {
        var requests = new ConcurrentQueue<string>();
        await using var backend = await CreateBackendAsync(requests);
        using var directory = new TemporaryDirectory();
        var profiles = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "profiles"));
        await profiles.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        using var http = new HttpClient(new StubHttpHandler((request, _) => RespondAsync(request, requests)));
        var application = CreateApplication(profiles, new BackendConnections(http, _ => backend.Authentication));
        var path = Path.Combine(directory.Path, "invalid.sql");
        await File.WriteAllTextAsync(path, sql, TestContext.Current.CancellationToken);

        var cli = await RunCliAsync(application, ["sql", "explain", path, "--env", Fakes.Profile.Name]);
        Assert.Equal(2, cli.Code);
        Assert.NotEmpty(cli.Error);
        using var error = JsonDocument.Parse(cli.Error);
        var cliDiagnostic = error.RootElement.GetProperty("error").GetProperty("message").GetString();
        if (expectedMessage.Length != 0) Assert.Contains(expectedMessage, cliDiagnostic);
        var reply = await backend.CallAsync(new() { Operation = "sql.plan", Environment = Fakes.Profile.Name, Sql = sql });
        Assert.Equal("error", reply.Kind);
        Assert.Equal("configuration", reply.Code);
        var backendMessage = reply.Message ?? throw new InvalidOperationException("The backend omitted the diagnostic.");
        var backendDiagnostic = backendMessage[(backendMessage.LastIndexOf(": ", StringComparison.Ordinal) + 2)..].Trim();
        Assert.Equal(cliDiagnostic, backendDiagnostic);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task MissingParametersAndOfflineValidationDoNotLoadMetadata()
    {
        var requests = new ConcurrentQueue<string>();
        await using var backend = await CreateBackendAsync(requests);
        using var directory = new TemporaryDirectory();
        var profiles = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "profiles"));
        await profiles.AddAsync(Fakes.Profile, TestContext.Current.CancellationToken);
        using var http = new HttpClient(new StubHttpHandler((request, _) => RespondAsync(request, requests)));
        var application = CreateApplication(profiles, new BackendConnections(http, _ => backend.Authentication));
        var path = Path.Combine(directory.Path, "query.sql");
        await File.WriteAllTextAsync(path, SimpleQuery, TestContext.Current.CancellationToken);

        var cliMissing = await RunCliAsync(application, ["sql", "explain", path, "--env", Fakes.Profile.Name]);
        Assert.Equal(2, cliMissing.Code);
        Assert.Contains("Supply a value for SQL parameter @name", cliMissing.Error);
        var backendMissing = await backend.CallAsync(new()
        {
            Operation = "sql.plan", Environment = Fakes.Profile.Name, Sql = SimpleQuery
        });
        Assert.Equal("error", backendMissing.Kind);
        Assert.Contains("Supply a value for SQL parameter @name", backendMissing.Message);
        Assert.Empty(requests);

        var offlineProfiles = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "offline"));
        var offline = CreateApplication(offlineProfiles, new BackendConnections(http, _ => backend.Authentication));
        var offlineValidation = await RunCliAsync(offline, ["sql", "validate", path]);
        Assert.Equal(0, offlineValidation.Code);
        Assert.Contains("Dataverse metadata is unavailable without an environment", offlineValidation.Output);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task CanceledPlanningDoesNotLoadMetadata()
    {
        int loads = 0;
        var query = SqlQueryService.ParseAndValidate(SimpleQuery);
        var canceled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SqlQueryService.PrepareValidatedAsync(
            SimpleQuery, query, LoadAsync, canceled));
        Assert.Equal(0, loads);

        Task<DataverseTableMetadata> LoadAsync(string _, CancellationToken token)
        {
            loads++;
            return Task.FromResult(new DataverseTableMetadata([], [], []));
        }
    }

    [Fact]
    public async Task RuntimeMetadataSessionDeduplicatesRepeatedTableReferencesAndPlansCodeGeneration()
    {
        var requests = new ConcurrentQueue<string>();
        using var http = new HttpClient(new StubHttpHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue(path);
            var content = path.Contains("LogicalName='contact'", StringComparison.OrdinalIgnoreCase) ? """
                {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                 {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
                 {"LogicalName":"fullname","AttributeType":"String","IsValidForRead":true},
                 {"LogicalName":"parentcustomerid","AttributeType":"Customer","IsValidForRead":true}],
                 "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                  "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                """ : """
                {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                 {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
                 {"LogicalName":"name","AttributeType":"String","IsValidForRead":true}]}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
        }));
        var connections = new BackendConnections(http, _ => new BackendAuthentication());
        const string repeatedJoin =
            "SELECT a.name, c.fullname AS contact_name, p.fullname AS parent_name FROM account AS a " +
            "JOIN contact AS c ON c.parentcustomerid = a.accountid JOIN CONTACT AS p ON p.parentcustomerid = a.accountid";
        var query = SqlQueryService.ParseAndValidate(repeatedJoin);
        var session = new DataverseMetadataSession(Fakes.Profile, connections, TestContext.Current.CancellationToken);

        var plan = await SqlQueryService.PrepareValidatedAsync(repeatedJoin, query, session, TestContext.Current.CancellationToken);

        Assert.Equal(3, plan.Columns.Length);
        Assert.Equal(2, requests.Count);
        Assert.Single(requests, path => path.Contains("LogicalName='account'", StringComparison.OrdinalIgnoreCase));
        Assert.Single(requests, path => path.Contains("LogicalName='contact'", StringComparison.OrdinalIgnoreCase));

        const string codeSql = "SELECT name FROM account WHERE name = @name";
        var codeQuery = SqlQueryService.ParseAndValidate(codeSql);
        var codeSession = new DataverseMetadataSession(Fakes.Profile, connections, TestContext.Current.CancellationToken);
        var codePlan = await SqlQueryService.PrepareCodeValidatedAsync(codeSql, codeQuery, codeSession,
            TestContext.Current.CancellationToken);
        Assert.Equal("String", Assert.Single(codePlan.Parameters).Type);
        Assert.Equal(3, requests.Count);
    }

    private static CliApplication CreateApplication(FileEnvironmentProfileStore profiles, BackendConnections connections)
    {
        var command = new SqlCommands(new(() => profiles), new(() => connections)).Group(_ => Task.CompletedTask);
        return new("1.0", [command]);
    }

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(CliApplication application, string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await application.RunAsync(arguments, output, error, TestContext.Current.CancellationToken);
        return (code, output.ToString(), error.ToString());
    }

    private static Task<BackendHarness> CreateBackendAsync(ConcurrentQueue<string> requests) =>
        BackendHarness.CreateAsync(Fakes.Profile, (request, _) => RespondAsync(request, requests),
            TestContext.Current.CancellationToken, () => Fakes.Identity);

    private static Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, ConcurrentQueue<string> requests)
    {
        var path = request.RequestUri!.AbsolutePath;
        requests.Enqueue(path);
        var content = path.Contains("LogicalName='contact'", StringComparison.Ordinal) ? """
            {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
             {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
             {"LogicalName":"fullname","AttributeType":"String","IsValidForRead":true},
             {"LogicalName":"parentcustomerid","AttributeType":"Customer","IsValidForRead":true}],
             "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
              "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
            """ : """
            {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
             {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
             {"LogicalName":"name","AttributeType":"String","IsValidForRead":true}]}
            """;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        });
    }
}
