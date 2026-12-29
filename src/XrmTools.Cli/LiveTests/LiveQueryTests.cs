using System.Text.Json;
using System.Xml.Linq;
using XrmTools.Cli.FetchXml;

namespace XrmTools.Cli.LiveTests;

/// <summary>
/// Read-only SQL and FetchXML execution. Queries target solution, publisher and business unit metadata rows rather
/// than business data, and never assume row counts beyond the dedicated integration solution.
/// </summary>
public sealed class LiveQueryTests(LiveSandbox sandbox)
{
    private const string Env = LiveSettings.ProfileName;
    private const string SolutionFilter = "uniquename = '" + LiveSettings.SolutionUniqueName + "'";
    private const string FetchSolutions = """
        <fetch top="50"><entity name="solution"><attribute name="solutionid" /><attribute name="uniquename" /><attribute name="ismanaged" /><order attribute="solutionid" /></entity></fetch>
        """;
    private const string SqlSolutions = "SELECT TOP 50 solutionid, uniquename, ismanaged FROM solution ORDER BY solutionid";

    [LiveFact]
    public async Task SqlValidateExplainAndTranslateUseLiveMetadata()
    {
        var valid = await sandbox.RunCliAsync(["sql", "validate", "--env", Env, "--query", SqlSolutions, "-f", "json"]);
        Assert.Equal(0, valid.ExitCode);
        using (var status = valid.Json())
            Assert.Equal("Dataverse SQL is valid.", status.RootElement.GetProperty("message").GetString());

        var explain = await sandbox.RunCliAsync(["sql", "explain", "--env", Env, "--query", SqlSolutions, "-f", "json"]);
        Assert.Equal(0, explain.ExitCode);
        using (var plan = explain.Json())
        {
            Assert.Equal(Env, plan.RootElement.GetProperty("environment").GetString());
            Assert.Equal(["solutionid", "uniquename", "ismanaged"],
                plan.RootElement.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("name").GetString()));
            Assert.Contains(plan.RootElement.GetProperty("operators").EnumerateArray(),
                op => op.GetProperty("kind").GetString() == "FetchXmlQuery" && op.GetProperty("location").GetString() == "dataverse");
        }

        var translate = await sandbox.RunCliAsync(["sql", "translate", "--env", Env, "--to", "fetchxml", "--query", SqlSolutions, "-f", "xml"]);
        Assert.Equal(0, translate.ExitCode);
        var fetch = XElement.Parse(translate.Output);
        Assert.Equal("50", (string?)fetch.Attribute("top"));
        Assert.Equal("solution", (string?)fetch.Element("entity")!.Attribute("name"));
    }

    [LiveFact]
    public async Task SqlTranslatedAndHandWrittenFetchXmlReturnEquivalentRows()
    {
        var sql = await RunJsonRowsAsync("sql", SqlSolutions);
        var fetch = await RunJsonRowsAsync("fetchxml", FetchSolutions);
        var translation = await sandbox.RunCliAsync(["sql", "translate", "--env", Env, "--to", "fetchxml", "--query", SqlSolutions, "-f", "xml"]);
        Assert.Equal(0, translation.ExitCode);
        var translated = await RunJsonRowsAsync("fetchxml", translation.Output);

        Assert.InRange(sql.Length, 1, 50);
        Assert.Equal(Project(sql), Project(fetch));
        Assert.Equal(Project(sql), Project(translated));
        // SQL returns exactly its projection; FetchXML rows are not reshaped.
        Assert.All(sql, row => Assert.Equal(["ismanaged", "solutionid", "uniquename"],
            row.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));

        static string[] Project(JsonElement[] rows) => rows.Select(row =>
            $"{row.GetProperty("solutionid").GetGuid():D}|{row.GetProperty("uniquename").GetString()}|{row.GetProperty("ismanaged").GetBoolean()}").ToArray();
    }

    [LiveFact]
    public async Task AggregateCountsAgreeWithRuntimePaging()
    {
        var sql = await RunJsonRowsAsync("sql", "SELECT COUNT(*) AS total FROM solution");
        var fetch = await RunJsonRowsAsync("fetchxml",
            """<fetch aggregate="true"><entity name="solution"><attribute name="solutionid" alias="total" aggregate="count" /></entity></fetch>""");
        var total = Assert.Single(sql).GetProperty("total").GetInt64();
        Assert.Equal(total, Assert.Single(fetch).GetProperty("total").GetInt64());

        const int pageSize = 200;
        var client = new FetchXmlQueryClient(sandbox.Connections, sandbox.Profile);
        var run = client.CreateRun("""<fetch><entity name="solution"><attribute name="solutionid" /><order attribute="solutionid" /></entity></fetch>""",
            "solutions", pageSize: pageSize);
        var ids = new List<Guid>();
        int pages = 0;
        using (var operation = sandbox.Measure($"FetchXML paging solution ({pageSize}/page)"))
        {
            for (var page = run.FirstPage; ; page++)
            {
                var result = await run.ReadAsync(page, TestContext.Current.CancellationToken);
                run.Show(page, result);
                pages++;
                ids.AddRange(result.Response!.Rows.Select(row => Guid.Parse((string)row["solutionid"]!)));
                if (!run.HasNext) break;
            }
            Assert.Equal(pages, operation.DataverseRequests);
        }
        Assert.Equal(total, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal((int)Math.Max(1, (total + pageSize - 1) / pageSize), pages);
    }

    [LiveFact]
    public async Task SqlJoinAndParametersResolveTheIntegrationSolutionPublisher()
    {
        var joined = await sandbox.RunCliAsync(["sql", "run", "--env", Env, "--include-meta", "--query",
            "SELECT s.uniquename, p.customizationprefix FROM solution AS s JOIN publisher AS p ON s.publisherid = p.publisherid " +
            "WHERE s." + SolutionFilter]);
        Assert.Equal(0, joined.ExitCode);
        using (var envelope = joined.Json())
        {
            var row = Assert.Single(envelope.RootElement.GetProperty("data").EnumerateArray());
            Assert.Equal(LiveSettings.SolutionUniqueName, row.GetProperty("uniquename").GetString());
            Assert.Equal(LiveSettings.PublisherPrefix, row.GetProperty("customizationprefix").GetString());
            var meta = envelope.RootElement.GetProperty("meta");
            Assert.Equal(1, meta.GetProperty("count").GetInt32());
            Assert.Equal(Env, meta.GetProperty("environment").GetString());
        }

        var parameterized = await sandbox.RunCliAsync(["sql", "run", "--env", Env, "-f", "json", "--param", "name=" + LiveSettings.SolutionUniqueName,
            "--query", "SELECT uniquename, ismanaged FROM solution WHERE uniquename = @name"]);
        Assert.Equal(0, parameterized.ExitCode);
        using var rows = parameterized.Json();
        var solution = Assert.Single(rows.RootElement.EnumerateArray());
        Assert.False(solution.GetProperty("ismanaged").GetBoolean());
    }

    [LiveFact]
    public async Task TabularFormatsStreamLiveRows()
    {
        string[] query = ["--query", "SELECT uniquename, ismanaged FROM solution WHERE " + SolutionFilter];
        var csv = await sandbox.RunCliAsync(["sql", "run", "--env", Env, "-f", "csv", .. query]);
        Assert.Equal(0, csv.ExitCode);
        Assert.Equal(["uniquename,ismanaged", LiveSettings.SolutionUniqueName + ",False"], Lines(csv.Output));

        var ndjson = await sandbox.RunCliAsync(["sql", "run", "--env", Env, "-f", "ndjson", .. query]);
        Assert.Equal(0, ndjson.ExitCode);
        using (var row = JsonDocument.Parse(Assert.Single(Lines(ndjson.Output))))
            Assert.Equal(LiveSettings.SolutionUniqueName, row.RootElement.GetProperty("uniquename").GetString());

        var markdown = await sandbox.RunCliAsync(["sql", "run", "--env", Env, "-f", "markdown", .. query]);
        Assert.Equal(0, markdown.ExitCode);
        Assert.Equal(3, Lines(markdown.Output).Length);

        var file = Path.Combine(sandbox.CreateHome(), "solution.json");
        var exported = await sandbox.RunCliAsync(["sql", "run", "--env", Env, "-o", file, .. query]);
        Assert.Equal(0, exported.ExitCode);
        Assert.Empty(exported.Output);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Single(document.RootElement.EnumerateArray());

        static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static TheoryData<string, string[], int, string, int?> Failures => new()
    {
        { "unknown SQL column", ["sql", "validate", "--env", Env, "--query", "SELECT nosuchcolumn FROM solution"], 6, "query.validation_failed", null },
        { "unknown SQL table", ["sql", "run", "--env", Env, "--query", "SELECT name FROM nosuchtable"], 5, "dataverse.not_found", 404 },
        { "unknown FetchXML table", ["fetchxml", "run", "--env", Env, "--query",
            """<fetch><entity name="nosuchtable"><attribute name="name" /></entity></fetch>"""], 5, "dataverse.not_found", 404 },
        { "unknown FetchXML column", ["fetchxml", "run", "--env", Env, "--query",
            """<fetch><entity name="solution"><attribute name="nosuchcolumn" /></entity></fetch>"""], 6, "query.validation_failed", 400 },
        { "row assertion", ["fetchxml", "run", "--env", Env, "--expect-rows", "2", "--query",
            $"""<fetch><entity name="solution"><attribute name="uniquename" /><filter><condition attribute="uniquename" operator="eq" value="{LiveSettings.SolutionUniqueName}" /></filter></entity></fetch>"""],
            9, "query.assertion_failed", null },
        { "unknown profile", ["env", "whoami", "--env", "xrmt-live-missing"], 5, "env.profile_not_found", null }
    };

    [LiveTheory]
    [MemberData(nameof(Failures))]
    public async Task FailuresWriteStructuredErrorsToStandardError(string scenario, string[] arguments, int exitCode, string code, int? httpStatus)
    {
        var run = await sandbox.RunCliAsync([.. arguments, "-f", "json"], operation: "failure: " + scenario);
        Assert.Equal(exitCode, run.ExitCode);
        var error = run.ErrorJson();
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.False(error.GetProperty("retryable").GetBoolean());
        if (httpStatus is { } status)
        {
            Assert.Equal(status, error.GetProperty("httpStatus").GetInt32());
            Assert.True(Guid.TryParse(error.GetProperty("correlationId").GetString(), out _));
            Assert.Equal("dataverse", error.GetProperty("provider").GetString());
            // Only a normalized Dataverse code may leave the process, never remote text.
            if (error.TryGetProperty("providerCode", out var providerCode))
                Assert.Matches("^0x[0-9a-f]{8}$", providerCode.GetString());
            if (code == "query.validation_failed")
                Assert.Equal("0x80041103", error.GetProperty("providerCode").GetString());
        }
        else
            Assert.False(error.TryGetProperty("httpStatus", out _));
        // Only the late row assertion has already streamed rows; every other failure leaves stdout empty.
        if (code != "query.assertion_failed")
            Assert.Empty(run.Output);
    }

    private async Task<JsonElement[]> RunJsonRowsAsync(string language, string query)
    {
        var run = await sandbox.RunCliAsync([language, "run", "--env", Env, "-f", "json", "--query", query],
            operation: $"{language} run");
        Assert.True(run.ExitCode == 0, $"{language} run exited {run.ExitCode}.");
        Assert.Empty(run.Error);
        using var document = run.Json();
        return document.RootElement.EnumerateArray().Select(row => row.Clone()).ToArray();
    }
}
