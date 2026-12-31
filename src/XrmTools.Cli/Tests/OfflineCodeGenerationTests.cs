namespace XrmTools.Cli.Tests;

using System.Security.Cryptography;
using System.Text;
using System.Net;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XrmTools.CodeGeneration;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed class OfflineCodeGenerationTests
{
    private const string Fetch = "<!-- fx.return_mode: single --><fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='{{company:Contoso}}'/></filter></entity></fetch>";

    [Theory]
    [InlineData("XrmGenTest", "6fa6ad9e8759391c5b9581658d1e999b73af8214fb8b6c2b9de5e39c639dda3d", "6d9d48657279438ef5811069c8bd3d227c46a8a147373fb634cb62436da5978b", LanguageVersion.CSharp13)]
    [InlineData("SdkPluginsCS10", "4efecc3a6d0261778a7a4ebecdd0cd50589079d13af0ccaa31997c4469419290", "9035e3f910398ac4ad3f238fa9b5dd1601c948c067951f89b978c8d26e4664cc", LanguageVersion.CSharp10)]
    public async Task MatchesSourceBuiltG1GoldensAndCompiles(
        string ns, string fetchHash, string sqlHash, LanguageVersion language)
    {
        var fetch = await FetchGeneration.AnalyzeAsync(Fetch, TestContext.Current.CancellationToken);
        Assert.NotNull(fetch.Value);
        var template = FetchTemplateResolver.Resolve(new MemoryTemplates(), "Accounts.fetch", null, null, null, null);
        Assert.NotNull(template.Value);
        var fetchOutput = FetchGeneration.Render(fetch.Value, template.Value, new(ns, "Accounts", ""));
        Assert.NotNull(fetchOutput.Value);
        var fetchForGolden = OperatingSystem.IsWindows() ? fetchOutput.Value :
            fetchOutput.Value.Replace("\r\n", "\n").Replace("\n", "\r\n");
        Assert.Equal(fetchHash, Hash(fetchForGolden));

        var analyzed = SqlGeneration.Analyze("SELECT TOP (1) name FROM account", SqlGenerationMode.Local);
        Assert.NotNull(analyzed.Value);
        Assert.Empty(analyzed.Value.RequiredTables);
        var sql = await SqlGeneration.PrepareAsync(analyzed.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(sql.Value);
        var sqlOutput = SqlGeneration.Render(sql.Value, "Accounts", ns);
        Assert.NotNull(sqlOutput.Value);
        Assert.Equal(sqlHash, Hash(sqlOutput.Value));
        AssertCompiles([fetchOutput.Value, sqlOutput.Value], language, NullableContextOptions.Enable);
        AssertCompiles([fetchOutput.Value, sqlOutput.Value], language, NullableContextOptions.Disable);
    }

    [Fact]
    public async Task FetchTemplatesResolveInLegacyOrderAndIncludesUseSettings()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fetch-template-fixture"));
        var input = Path.Combine(root, "Query.fetch");
        var sibling = Path.ChangeExtension(input, ".sbncs");
        var include = Path.Combine(root, "child.sbncs");
        var configured = Path.Combine(root, "configured.sbncs");
        var templates = new MemoryTemplates(new Dictionary<string, string>
        {
            [sibling] = "{{ include 'child.sbncs' }}|{{ config.input_file_name }}|{{ escape_verbatim 'a\"b' }}",
            [include] = "{{ settings.return_mode }}",
            [configured] = "wrong"
        });
        var selected = FetchTemplateResolver.Resolve(templates, input, configured, root, root, null);
        Assert.Equal(sibling, selected.Value!.Path);
        var model = await FetchGeneration.AnalyzeAsync(Fetch, TestContext.Current.CancellationToken);
        var output = FetchGeneration.Render(model.Value!, selected.Value, new("Example", "Query", "attribute"));
        Assert.Equal("single|Query|a\"\"b", output.Value);
    }

    [Fact]
    public async Task FetchCustomTemplatesSupportJsonAndReportResourceLimits()
    {
        var model = await FetchGeneration.AnalyzeAsync(Fetch, TestContext.Current.CancellationToken);
        var options = new FetchRenderOptions("Example", "Query", "");
        var json = FetchGeneration.Render(model.Value!,
            new("template", "{{ (object.from_json '{\"name\":\"account\"}').name }}", new MemoryTemplates()), options);
        Assert.Equal("account", json.Value);

        var excessive = FetchGeneration.Render(model.Value!,
            new("template", "{{ [1] | array.insert_at 5001 2 }}", new MemoryTemplates()), options);
        Assert.Null(excessive.Value);
        Assert.Contains(excessive.Diagnostics, d => d.Code == "template.render_failed");
    }

    [Fact]
    public void FetchTemplatePrecedenceFallsThroughAllLocations()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fetch-precedence"));
        var project = Path.Combine(root, "project");
        var solution = Path.Combine(root, "solution");
        var input = Path.Combine(project, "Query.fetch");
        var candidates = new[]
        {
            Path.ChangeExtension(input, ".sbncs"),
            Path.Combine(root, "configured.sbncs"),
            Path.Combine(project, "CodeGenTemplates", "FetchXml.sbncs"),
            Path.Combine(solution, "CodeGenTemplates", "FetchXml.sbncs"),
            Path.Combine(root, "fallback.sbncs")
        };
        var files = candidates.ToDictionary(path => path, path => path);
        var source = new MemoryTemplates(files);
        foreach (var expected in candidates)
        {
            var result = FetchTemplateResolver.Resolve(source, input, candidates[1], project, solution, candidates[4]);
            Assert.Equal(expected, result.Value!.Path);
            files.Remove(expected);
        }
        Assert.Equal("FetchXml.sbncs",
            FetchTemplateResolver.Resolve(source, input, candidates[1], project, solution, candidates[4]).Value!.Path);
    }

    [Fact]
    public async Task InvalidInputAndTemplateReportDiagnosticsWithoutOutput()
    {
        var fetch = await FetchGeneration.AnalyzeAsync("<fetch><entity>", TestContext.Current.CancellationToken);
        Assert.Null(fetch.Value);
        Assert.Contains(fetch.Diagnostics, d => d.Code == "fetch.invalid");
        var model = await FetchGeneration.AnalyzeAsync(Fetch, TestContext.Current.CancellationToken);
        var invalid = FetchGeneration.Render(model.Value!, new("template", "{{ if }}", new MemoryTemplates()), new("Example", "Query", ""));
        Assert.Null(invalid.Value);
        Assert.Contains(invalid.Diagnostics, d => d.Code == "template.invalid");
        var traversal = FetchGeneration.Render(model.Value!,
            new("template", "{{ include '../outside' }}", new MemoryTemplates()), new("Example", "Query", ""));
        Assert.Null(traversal.Value);
        Assert.Contains(traversal.Diagnostics, d => d.Code == "template.render_failed");
        var unavailable = FetchGeneration.Render(model.Value!,
            new("template", "{{ get_label null 1033 }}", new MemoryTemplates()), new("Example", "Query", ""));
        Assert.Null(unavailable.Value);
        Assert.Contains(unavailable.Diagnostics, d => d.Code == "template.render_failed" &&
            d.Message.Contains("metadata-specific", StringComparison.Ordinal));
        var sql = SqlGeneration.Analyze("DELETE FROM account", SqlGenerationMode.Local);
        Assert.Null(sql.Value);
        Assert.Contains(sql.Diagnostics, d => d.Code == "sql.invalid");
    }

    [Fact]
    public async Task RepeatedMetadataBoundGenerationReusesRuntimeSessionCache()
    {
        var sender = new CountingSender();
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender, CancellationToken.None);
        var analyzed = SqlGeneration.Analyze("SELECT TOP (1) name FROM account", SqlGenerationMode.MetadataBound);
        var first = await SqlGeneration.PrepareAsync(analyzed.Value!, session, TestContext.Current.CancellationToken);
        Assert.True(first.Value is not null, string.Join("; ", first.Diagnostics));
        Assert.Equal(1, sender.Requests);
        var second = await SqlGeneration.PrepareAsync(analyzed.Value!, session, TestContext.Current.CancellationToken);
        Assert.True(second.Value is not null, string.Join("; ", second.Diagnostics));
        Assert.Equal(1, sender.Requests);
        Assert.Equal(SqlGeneration.Render(first.Value!, "Accounts", "Example").Value,
            SqlGeneration.Render(second.Value!, "Accounts", "Example").Value);
    }

    [Fact]
    public async Task MetadataFailureIsReportedWithoutGeneratedOutput()
    {
        var sender = new CountingSender { Fail = true };
        var session = new DataverseMetadataSession(
            new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender, CancellationToken.None);
        var analyzed = SqlGeneration.Analyze("SELECT name FROM account", SqlGenerationMode.MetadataBound);
        var result = await SqlGeneration.PrepareAsync(analyzed.Value!, session, TestContext.Current.CancellationToken);
        Assert.Null(result.Value);
        Assert.Contains(result.Diagnostics, d => d.Code == "sql.metadata_failed");
        Assert.Equal(1, sender.Requests);
    }

    [Fact]
    public async Task MetadataBoundSqlUsesExplicitSessionForJoinsAndParameters()
    {
        const string sql = "SELECT TOP (5) a.name, c.fullname AS contact_name FROM account AS a " +
            "JOIN contact AS c ON c.parentcustomerid = a.accountid WHERE a.name = @name";
        var analyzed = SqlGeneration.Analyze(sql, SqlGenerationMode.MetadataBound);
        Assert.NotNull(analyzed.Value);
        Assert.Equal(["account", "contact"], analyzed.Value.RequiredTables);
        var missing = await SqlGeneration.PrepareAsync(analyzed.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(missing.Diagnostics, d => d.Code == "sql.metadata_required");
        var session = new CountingMetadata();
        var prepared = await SqlGeneration.PrepareAsync(analyzed.Value, session, TestContext.Current.CancellationToken);
        Assert.True(prepared.Value is not null, string.Join("; ", prepared.Diagnostics));
        Assert.Equal(2, session.TableRequests);
        var output = SqlGeneration.Render(prepared.Value!, "Accounts", "Example");
        Assert.True(output.Value is not null, string.Join("; ", output.Diagnostics));
        Assert.Contains("string p_name", output.Value);
        Assert.Contains("contact_name", output.Value);
        AssertCompiles([output.Value!], LanguageVersion.CSharp10, NullableContextOptions.Enable);
    }

    [Theory]
    [InlineData("SELECT name FROM account WHERE name = @name")]
    [InlineData("SELECT * FROM account")]
    [InlineData("SELECT a.name FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid")]
    public async Task LocalSqlReportsMetadataRequirement(string source)
    {
        var analyzed = SqlGeneration.Analyze(source, SqlGenerationMode.Local);
        Assert.NotNull(analyzed.Value);
        Assert.Contains("account", analyzed.Value.RequiredTables);
        var prepared = await SqlGeneration.PrepareAsync(analyzed.Value, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(prepared.Value);
        Assert.Contains(prepared.Diagnostics, d => d.Code == "sql.metadata_required");
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void AssertCompiles(string[] sources, LanguageVersion language, NullableContextOptions nullable)
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Microsoft.Xrm.Sdk.Entity).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase);
        var compilation = CSharpCompilation.Create("Generated",
            sources.Select(source => CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(language))),
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
    }

    private sealed class MemoryTemplates(Dictionary<string, string>? files = null) : ITemplateContentSource
    {
        public bool TryRead(string path, out string content) =>
            (files ?? []).TryGetValue(path, out content!);
    }

    private sealed class CountingMetadata : IDataverseMetadataSession
    {
        public int TableRequests { get; private set; }
        public Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection)
        {
            TableRequests++;
            var relation = new DataverseRelationshipMetadata(DataverseRelationshipKind.ManyToOne, "contact_account",
                "account", "accountid", "contact", "parentcustomerid", null);
            DataverseColumnMetadata Column(string name, string type) =>
                new(name, null, name, "", type, null, null, null, null);
            var columns = logicalName == "account"
                ? new[] { Column("accountid", "Uniqueidentifier"), Column("name", "String") }
                : new[] { Column("contactid", "Uniqueidentifier"), Column("parentcustomerid", "Lookup"), Column("fullname", "String") };
            return Task.FromResult(new DataverseTableMetadata(columns, [relation], [],
                PrimaryIdAttribute: logicalName + "id", EntitySetName: logicalName + "s"));
        }
        public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(string table, IReadOnlyCollection<string>? names = null) =>
            Task.FromResult<IReadOnlyDictionary<string, int?>>(new Dictionary<string, int?> { ["name"] = 200 });
        public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(string table, IReadOnlyCollection<string>? names = null) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>());
        public Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(string table, string column, DataverseChoiceKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column) => throw new NotSupportedException();
        public Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column) => throw new NotSupportedException();
        public Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(string name, DataverseSdkMessageProjection projection) => throw new NotSupportedException();
        public Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id) => throw new NotSupportedException();
    }

    private sealed class CountingSender : IDataverseRequestSender
    {
        public int Requests { get; private set; }
        public bool Fail { get; init; }
        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) => Task.FromResult("synthetic");
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("synthetic", DateTimeOffset.UtcNow.AddHours(1)) { Principal = "synthetic" });
        public Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                    {"LogicalName":"name","AttributeType":"String","IsValidForRead":true}]}
                    """, Encoding.UTF8, "application/json")
            });
        }
    }
}
