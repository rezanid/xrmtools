namespace XrmTools.Cli.Tests;

using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using System.Xml.Linq;
using Nerdbank.Streams;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;
using XrmTools.Cli.Sql;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.Sql;

public sealed class DataverseSqlIntegrationTests
{
    [Fact]
    public Task OrderByProjectionAliasUsesSourceForEveryWindowPath() =>
        WithCliAsync("SELECT c.contactid, c.fullname AS contact_name FROM contact AS c ORDER BY CONTACT_NAME, c.contactid OFFSET 1 ROWS FETCH NEXT 1 ROW ONLY",
            request =>
            {
                if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                    return Json(WildcardMetadata);
                var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
                Assert.Equal(["fullname", "contactid"], Attributes(fetch, "order", "attribute"));
                return Json("""{"value":[{"contactid":"00000000-0000-0000-0000-000000000001","contact_name":"Alice"},{"contactid":"00000000-0000-0000-0000-000000000002","contact_name":"Bob"}]}""");
            }, async run =>
            {
                var validation = await run("validate", []);
                Assert.True(validation.Code == 0, validation.Error);
                var translation = await run("translate", ["--to", "fetchxml"]);
                Assert.True(translation.Code == 0, translation.Error);
                Assert.Equal(["fullname", "contactid"], Attributes(XElement.Parse(translation.Output), "order", "attribute"));
                var explanation = await run("explain", []);
                Assert.True(explanation.Code == 0, explanation.Error);
                using var plan = JsonDocument.Parse(explanation.Output);
                Assert.Equal(["fullname ASC", "contactid ASC"],
                    plan.RootElement.GetProperty("effectiveOrder").EnumerateArray().Select(value => value.GetString()));
                var execution = await run("run", []);
                Assert.True(execution.Code == 0, execution.Error);
                using var rows = JsonDocument.Parse(execution.Output);
                Assert.Equal("Bob", Assert.Single(rows.RootElement.EnumerateArray()).GetProperty("contact_name").GetString());
            });

    [Theory]
    [InlineData("statecode DESC, c.statecode", "fullname", "statecode")]
    [InlineData("c.statecode DESC, statecode", "statecode", "fullname")]
    public Task OrderAliasPrecedesSourceNameExceptWhenQualified(string order, string first, string second) =>
        WithCliAsync($"SELECT TOP (10) c.fullname AS StateCode FROM contact AS c ORDER BY {order}",
            _ => Json(WildcardMetadata), async run =>
            {
                var result = await run("translate", ["--to", "fetchxml"]);
                Assert.True(result.Code == 0, result.Error);
                var fetch = XElement.Parse(result.Output);
                Assert.Equal([first, second], Attributes(fetch, "order", "attribute"));
                Assert.Equal("true", (string?)fetch.Descendants("order").First().Attribute("descending"));
                Assert.Equal("StateCode", (string?)Assert.Single(fetch.Descendants("attribute")).Attribute("alias"));
            });

    [Theory]
    [InlineData("SELECT fullname AS label FROM contact ORDER BY missing", "missing")]
    [InlineData("SELECT createdby AS label FROM contact ORDER BY label", "Ordering by Lookup")]
    [InlineData("SELECT fullname AS label, statecode AS LABEL FROM contact ORDER BY label", "more than once")]
    public Task OrderAliasRetainsExistingDiagnostics(string sql, string diagnostic) =>
        WithCliAsync(sql, _ => Json(WildcardMetadata), async run =>
        {
            var result = await run("validate", []);
            Assert.NotEqual(0, result.Code);
            Assert.Contains(diagnostic, result.Error, StringComparison.OrdinalIgnoreCase);
        });

    [Fact]
    public async Task OrderAliasAndSourceProduceEquivalentGeneratedPlans()
    {
        const string prefix = "SELECT c.contactid, c.fullname AS contact_name FROM contact AS c ORDER BY ";
        const string suffix = " DESC OFFSET 1 ROWS FETCH NEXT 1 ROW ONLY";
        Task<DataverseTableMetadata> Load(string _, CancellationToken __) => Task.FromResult(new DataverseTableMetadata(
            [new("contactid", null, "Contact", "", "Uniqueidentifier", null, null, null, null),
             new("fullname", null, "Full name", "", "String", null, null, null, null)],
            [], [], PrimaryIdAttribute: "contactid", EntitySetName: "contacts"));
        async Task<SqlCodeGenerationPlan> Prepare(string order)
        {
            var sql = prefix + order + suffix;
            return await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql), Load, TestContext.Current.CancellationToken);
        }
        var alias = await Prepare("CONTACT_NAME");
        var source = await Prepare("c.fullname");
        Assert.Equal(source.Translation.FetchXml, alias.Translation.FetchXml);
        Assert.Equal(["fullname", "contactid"], Attributes(XElement.Parse(alias.Translation.FetchXml), "order", "attribute"));
        Assert.Equal(source.Translation.Window, alias.Translation.Window);
    }

    [Theory]
    [InlineData("JOIN")]
    [InlineData("LEFT JOIN")]
    public Task OrderByJoinedProjectionAliasUsesLinkedSource(string join) =>
        WithCliAsync($"SELECT TOP (10) a.name, c.fullname AS Contact_Name FROM account AS a {join} contact AS c ON c.parentcustomerid = a.accountid ORDER BY contact_name DESC",
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions(LogicalName='account')")
                ? Json(MetadataJson)
                : Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                     "Attributes":[{"LogicalName":"fullname","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                       "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """), async run =>
            {
                var result = await run("translate", ["--to", "fetchxml"]);
                Assert.True(result.Code == 0, result.Error);
                var order = Assert.Single(XElement.Parse(result.Output).Descendants("order"));
                Assert.Equal("fullname", (string?)order.Attribute("attribute"));
                Assert.Equal("c", (string?)order.Attribute("entityname"));
                Assert.Equal("true", (string?)order.Attribute("descending"));
            });

    [Theory]
    [InlineData("SELECT TOP (10) c.fullname AS Contact_Name FROM contact AS c ORDER BY ", "Contact_Name")]
    [InlineData("SELECT c.fullname AS Contact_Name FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid ORDER BY c.contactid, Con", "Contact_Name")]
    public void OrderAliasCompletionHandlesIncompleteQueries(string sql, string alias)
    {
        var completion = DataverseSqlCompiler.FindOrderAliasCompletion(sql, sql.Length);
        Assert.NotNull(completion);
        Assert.Contains(alias, completion.Value.Aliases);
        Assert.Null(DataverseSqlCompiler.FindOrderAliasCompletion(sql + ".", sql.Length + 1));
    }

    [Fact]
    public async Task OrderAliasCompletionCombinesAliasesWithCachedColumns()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, _, _) =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(new DataverseTableMetadata(
                    [new("fullname", null, "Full name", "", "String", null, null, null, null)], [], []));
            }, token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///order-alias.xsql";
        const string prefix = "SELECT c.fullname AS Contact_Name FROM contact AS c ORDER BY ";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text = prefix } });
        var names = (await CompleteAsync(prefix.Length)).EnumerateArray().Select(item => item.GetProperty("label").GetString()).ToArray();
        Assert.Contains("Contact_Name", names);
        Assert.Contains("fullname", names);
        var joined = "SELECT c.fullname AS Contact_Name FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid ORDER BY Con";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = joined } } });
        var item = Assert.Single((await CompleteAsync(joined.Length)).EnumerateArray());
        Assert.Equal("Contact_Name", item.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Equal(1, loads);
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Theory]
    [InlineData(0, 1, new[] { 0 }, 1)]
    [InlineData(2, 2, new[] { 2, 3 }, 2)]
    [InlineData(1, 3, new[] { 1, 2, 3 }, 2)]
    [InlineData(4, 1, new int[0], 2)]
    public async Task WindowPagingStopsAtTheRequestedRows(int offset, int fetch, int[] expected, int expectedRequests)
    {
        var requests = new List<XElement>();
        var run = new FetchXmlRun("<fetch><entity name='contact'/></fetch>", 2, (xml, _) =>
        {
            var request = XElement.Parse(xml);
            requests.Add(request);
            int page = (int)request.Attribute("page")!;
            var rows = new JArray();
            for (int i = (page - 1) * 2; i < Math.Min(page * 2, 4); i++)
                rows.Add(new JObject { ["index"] = i });
            return Task.FromResult(new FetchXmlQueryPage(rows, page < 2, $"<cookie page='{page}' />"));
        }, window: new(offset, fetch));
        using var output = new StringWriter();
        await FetchXmlResultExport.WriteAllAsync(output, FetchXmlExportFormat.Json, run, null, CancellationToken.None);
        Assert.Equal(expected, JArray.Parse(output.ToString()).Select(row => (int)row["index"]!));
        Assert.Equal(expectedRequests, requests.Count);
        if (requests.Count > 1)
            Assert.Equal("<cookie page='1' />", (string?)requests[1].Attribute("paging-cookie"));
    }

    [Fact]
    public async Task WindowGridNavigationAndExportUseIndependentCursors()
    {
        var run = new FetchXmlRun("<fetch><entity name='contact'/></fetch>", 2, (xml, _) =>
        {
            int page = (int)XElement.Parse(xml).Attribute("page")!;
            var rows = new JArray(new JObject { ["n"] = 2 * page - 2 }, new JObject { ["n"] = 2 * page - 1 });
            return Task.FromResult(new FetchXmlQueryPage(rows, page < 3, $"<cookie page='{page}' />"));
        }, window: new(1, 3));
        run.Show(1, await run.ReadAsync(1, CancellationToken.None));
        Assert.True(run.HasNext);
        run.Show(2, await run.ReadAsync(2, CancellationToken.None));
        Assert.False(run.HasNext);
        Assert.True(run.HasPrevious);
        using var output = new StringWriter();
        await FetchXmlResultExport.WriteAllAsync(output, FetchXmlExportFormat.Json, run, null, CancellationToken.None);
        Assert.Equal(new[] { 1, 2, 3 }, JArray.Parse(output.ToString()).Select(row => (int)row["n"]!));
    }

    [Fact]
    public Task OffsetPlanAppendsPrimaryKeyAndReportsClientWindow() =>
        WithCliAsync("SELECT fullname FROM contact ORDER BY fullname OFFSET 1 ROWS FETCH NEXT 1 ROW ONLY",
            request => Json(WildcardMetadata), async run =>
            {
                var result = await run("explain", []);
                Assert.True(result.Code == 0, result.Error);
                using var plan = JsonDocument.Parse(result.Output);
                Assert.Equal(1, plan.RootElement.GetProperty("window").GetProperty("offset").GetInt32());
                Assert.Equal(1, plan.RootElement.GetProperty("window").GetProperty("fetch").GetInt32());
                Assert.Equal(new[] { "fullname ASC", "contactid ASC" },
                    plan.RootElement.GetProperty("effectiveOrder").EnumerateArray().Select(value => value.GetString()));
                var translated = await run("translate", ["--to", "fetchxml"]);
                Assert.True(translated.Code == 0, translated.Error);
                Assert.Equal(new[] { "fullname", "contactid" }, XElement.Parse(translated.Output).Descendants("order")
                    .Select(order => (string?)order.Attribute("attribute")));
            });

    [Fact]
    public Task CliExecutesWindowAfterOrderedFiltering() =>
        WithCliAsync("SELECT fullname FROM contact WHERE statecode = 0 ORDER BY fullname OFFSET 1 ROW FETCH NEXT 1 ROW ONLY",
            request =>
            {
                if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                    return Json(WildcardMetadata);
                var xml = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
                Assert.Equal(new[] { "fullname", "contactid" }, xml.Descendants("order").Select(item => (string?)item.Attribute("attribute")));
                Assert.Equal("eq", (string?)Assert.Single(xml.Descendants("condition")).Attribute("operator"));
                return Json("""{"value":[{"fullname":"Same"},{"fullname":"Same"},{"fullname":"Third"}],"@Microsoft.Dynamics.CRM.morerecords":true}""");
            }, async run =>
            {
                var result = await run("run", []);
                Assert.True(result.Code == 0, result.Error);
                using var rows = JsonDocument.Parse(result.Output);
                Assert.Equal("Same", Assert.Single(rows.RootElement.EnumerateArray()).GetProperty("fullname").GetString());
            });

    [Fact]
    public async Task WindowCancellationStopsBeforeTheNextBackendPage()
    {
        using var cancel = new CancellationTokenSource();
        int requests = 0;
        var run = new FetchXmlRun("<fetch><entity name='contact'/></fetch>", 1, (_, _) =>
        {
            requests++;
            cancel.Cancel();
            return Task.FromResult(new FetchXmlQueryPage(new JArray(new JObject { ["n"] = 1 }), true, null));
        }, window: new(2, 1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.ReadAsync(1, cancel.Token));
        Assert.Equal(1, requests);
    }

    private const string WildcardMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"statecode","AttributeType":"State","IsValidForRead":true},
          {"LogicalName":"new_interests","AttributeType":"Virtual","AttributeTypeName":{"Value":"MultiSelectPicklistType"},"IsValidForRead":true},
          {"LogicalName":"fullname","AttributeType":"String","IsValidForRead":true},
          {"LogicalName":"createdby","AttributeType":"Lookup","IsValidForRead":true},
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"hidden","AttributeType":"String","IsValidForRead":false},
          {"LogicalName":"unknownread","AttributeType":"String"},
          {"LogicalName":"fullname_formatted","AttributeType":"String","AttributeOf":"fullname","IsValidForRead":true},
          {"LogicalName":"document","AttributeTypeName":{"Value":"FileType"},"IsValidForRead":true},
          {"LogicalName":"unknown_type","IsValidForRead":true}]}
        """;

    [Theory]
    [InlineData("*")]
    [InlineData("c.*")]
    [InlineData("contact.*")]
    public Task WildcardExpandsStableReadableProjection(string wildcard) =>
        WithCliAsync($"SELECT TOP (10) {wildcard} FROM contact AS c ORDER BY c.contactid", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(WildcardMetadata);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal(["contactid", "createdby", "fullname", "new_interests", "statecode"],
                fetch.Descendants("attribute").Select(attribute => (string?)attribute.Attribute("name")));
            return Json("""
                {"value":[{"contactid":"00000000-0000-0000-0000-000000000001","fullname":"Ada",
                 "_createdby_value":"00000000-0000-0000-0000-000000000002",
                 "_createdby_value@Microsoft.Dynamics.CRM.lookuplogicalname":"systemuser",
                 "new_interests":"1,2","statecode":0}]}
                """);
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            var explain = await run("explain", []);
            Assert.True(explain.Code == 0, explain.Error);
            using var plan = JsonDocument.Parse(explain.Output);
            var expansion = plan.RootElement.GetProperty("wildcard");
            Assert.Equal(["contactid", "createdby", "fullname", "new_interests", "statecode"],
                expansion.GetProperty("selected").EnumerateArray().Select(value => value.GetString()));
            var excluded = expansion.GetProperty("excluded").EnumerateArray().ToDictionary(
                item => item.GetProperty("column").GetString()!, item => item.GetProperty("reason").GetString());
            Assert.Equal("not readable", excluded["hidden"]);
            Assert.Equal("readability unavailable", excluded["unknownread"]);
            Assert.Equal("derived attribute", excluded["fullname_formatted"]);
            Assert.Equal("unsupported type FileType", excluded["document"]);
            Assert.Equal("unsupported type Unknown", excluded["unknown_type"]);
            var translated = await run("translate", ["--to", "fetchxml"]);
            Assert.True(translated.Code == 0, translated.Error);
            Assert.Equal(expansion.GetProperty("selected").EnumerateArray().Select(value => value.GetString()),
                XElement.Parse(translated.Output).Descendants("attribute").Select(attribute => (string?)attribute.Attribute("name")));
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal("systemuser", rows.RootElement[0].GetProperty("createdby").GetProperty("logicalName").GetString());
            Assert.Equal([1, 2], rows.RootElement[0].GetProperty("new_interests").EnumerateArray().Select(value => value.GetInt32()));
        });

    [Fact]
    public Task WildcardPreservesMixedProjectionOrder() =>
        WithCliAsync("SELECT c.fullname AS before, c.*, c.fullname AS display_name FROM contact AS c",
            request => Json(WildcardMetadata), async run =>
            {
                var result = await run("explain", []);
                Assert.True(result.Code == 0, result.Error);
                using var plan = JsonDocument.Parse(result.Output);
                Assert.Equal(["before", "contactid", "createdby", "fullname", "new_interests", "statecode", "display_name"],
                    plan.RootElement.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("name").GetString()));
            });

    [Fact]
    public Task AggregateAliasesKeepWrittenCaseAndResolveCaseInsensitively() =>
        WithCliAsync("""
            SELECT statecode AS State, COUNT(*) AS Total
            FROM contact GROUP BY statecode HAVING total > 0 ORDER BY total
            """, _ => Json(WildcardMetadata), async run =>
        {
            var result = await run("explain", []);
            Assert.True(result.Code == 0, result.Error);
            using var plan = JsonDocument.Parse(result.Output);
            Assert.Equal(["State", "Total"], plan.RootElement.GetProperty("columns")
                .EnumerateArray().Select(column => column.GetProperty("name").GetString()));
            Assert.Equal("Total", plan.RootElement.GetProperty("operators").EnumerateArray()
                .Single(op => op.GetProperty("kind").GetString() == "Having").GetProperty("having").GetProperty("alias").GetString());
        });

    [Fact]
    public Task WildcardPreservesPagedJsonResults() =>
        WithCliAsync("SELECT * FROM contact ORDER BY contactid", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(WildcardMetadata);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return (int?)fetch.Attribute("page") == 1
                ? Json("""{"value":[{"fullname":"A","new_interests":"1"}],"@Microsoft.Dynamics.CRM.morerecords":true}""")
                : Json("""{"value":[{"fullname":"B","new_interests":"2"}]}""");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(2, rows.RootElement.GetArrayLength());
            Assert.Equal([1], rows.RootElement[0].GetProperty("new_interests").EnumerateArray().Select(value => value.GetInt32()));
            Assert.Equal([2], rows.RootElement[1].GetProperty("new_interests").EnumerateArray().Select(value => value.GetInt32()));
        });

    // Exit 2: rejected while parsing, before any environment access. Exit 6: rejected while binding against metadata.
    [Theory]
    [InlineData("SELECT c.*, c.fullname FROM contact AS c", "appears more than once", 6)]
    [InlineData("SELECT x.* FROM contact AS c", "Unknown table qualifier", 2)]
    [InlineData("SELECT DISTINCT * FROM contact", "single-table query", 2)]
    [InlineData("SELECT *, COUNT(*) AS n FROM contact", "single-table query", 2)]
    [InlineData("SELECT * FROM contact GROUP BY fullname", "single-table query", 2)]
    [InlineData("SELECT * FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid", "Qualify wildcards", 2)]
    [InlineData("SELECT x.* FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid", "Unknown table qualifier", 2)]
    [InlineData("SELECT DISTINCT c.* FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid", "without DISTINCT", 2)]
    [InlineData("SELECT c.*, COUNT(*) AS n FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid", "without DISTINCT", 2)]
    public Task WildcardRejectsUnsupportedForms(string sql, string diagnostic, int expectedCode) =>
        WithCliAsync(sql, _ => Json(WildcardMetadata), async run =>
        {
            var result = await run("validate", []);
            Assert.Equal(expectedCode, result.Code);
            Assert.Contains(diagnostic, result.Error);
        });

    [Fact]
    public Task WildcardReportsMissingMetadata() =>
        WithCliAsync("SELECT * FROM contact", _ => Json("""{"EntitySetName":"contacts","Attributes":[]}"""), async run =>
        {
            var result = await run("validate", []);
            Assert.Equal(6, result.Code);
            Assert.Contains("requires column metadata", result.Error);
        });

    private const string JoinedWildcardContact = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"name","AttributeType":"String","IsValidForRead":true},
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"parentcustomerid","AttributeType":"Customer","IsValidForRead":true},
          {"LogicalName":"hidden","AttributeType":"String","IsValidForRead":false}],
         "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
          "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
        """;
    private const string JoinedWildcardAccount = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
          {"LogicalName":"name","AttributeType":"String","IsValidForRead":true},
          {"LogicalName":"primarycontactid","AttributeType":"Lookup","IsValidForRead":true},
          {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
          {"LogicalName":"document","AttributeTypeName":{"Value":"FileType"},"IsValidForRead":true}]}
        """;

    [Fact]
    public Task JoinedWildcardsPreserveOrderNamesAndUnmatchedRows() =>
        WithCliAsync("""
            SELECT TOP (10) c.name AS Before_Name, c.*, a.*, a.name AS Account_Name
            FROM contact AS c LEFT JOIN account AS a ON c.parentcustomerid = a.accountid
            ORDER BY c.contactid
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal)) return Json(JoinedWildcardContact);
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal)) return Json(JoinedWildcardAccount);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            var root = fetch.Element("entity")!;
            Assert.Equal(["Before_Name", "c.contactid", "c.name", "c.parentcustomerid"],
                root.Elements("attribute").Select(attribute => (string?)attribute.Attribute("alias")));
            var link = Assert.Single(root.Elements("link-entity"));
            Assert.Equal("outer", (string?)link.Attribute("link-type"));
            Assert.Equal(["a.accountid", "a.name", "a.primarycontactid", "Account_Name"],
                link.Elements("attribute").Select(attribute => (string?)attribute.Attribute("alias")));
            return Json("""
                {"value":[{"Before_Name":"A","c.contactid":"00000000-0000-0000-0000-000000000001",
                  "c.name":"A","c.parentcustomerid":"00000000-0000-0000-0000-000000000002",
                  "c.parentcustomerid@Microsoft.Dynamics.CRM.lookuplogicalname":"account",
                  "a.accountid":"00000000-0000-0000-0000-000000000002","a.name":"Company",
                  "a.primarycontactid":"00000000-0000-0000-0000-000000000001",
                  "a.primarycontactid@Microsoft.Dynamics.CRM.lookuplogicalname":"contact","Account_Name":"Company"},
                  {"Before_Name":"B","c.name":"B"}]}
                """);
        }, async run =>
        {
            var explain = await run("explain", []);
            Assert.True(explain.Code == 0, explain.Error);
            using var plan = JsonDocument.Parse(explain.Output);
            Assert.Equal(["Before_Name", "c.contactid", "c.name", "c.parentcustomerid", "a.accountid", "a.name", "a.primarycontactid", "Account_Name"],
                plan.RootElement.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("name").GetString()));
            var expansions = plan.RootElement.GetProperty("wildcards").EnumerateArray().ToArray();
            Assert.Equal(["c", "a"], expansions.Select(item => item.GetProperty("source").GetString()));
            Assert.Equal("hidden", expansions[0].GetProperty("excluded")[0].GetProperty("column").GetString());
            Assert.Equal("document", expansions[1].GetProperty("excluded")[0].GetProperty("column").GetString());
            var translated = await run("translate", ["--to", "fetchxml"]);
            Assert.True(translated.Code == 0, translated.Error);
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal("account", rows.RootElement[0].GetProperty("c.parentcustomerid").GetProperty("logicalName").GetString());
            Assert.Equal("contact", rows.RootElement[0].GetProperty("a.primarycontactid").GetProperty("logicalName").GetString());
            Assert.Equal("Company", rows.RootElement[0].GetProperty("Account_Name").GetString());
            foreach (var column in new[] { "a.accountid", "a.name", "a.primarycontactid", "Account_Name" })
                Assert.Equal(JsonValueKind.Null, rows.RootElement[1].GetProperty(column).ValueKind);
        });

    [Theory]
    [InlineData("SELECT a.* FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid", 0)]
    [InlineData("SELECT c.*, c.* FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid", 6)]
    public Task JoinedWildcardsAllowJoinedOnlyAndRejectDuplicateOutputs(string sql, int expectedCode) =>
        WithCliAsync(sql, request =>
            Json(request.RequestUri!.AbsolutePath.Contains("LogicalName='account'", StringComparison.Ordinal)
                ? JoinedWildcardAccount : JoinedWildcardContact), async run =>
        {
            var result = await run("validate", []);
            Assert.True(result.Code == expectedCode, result.Error);
            if (expectedCode != 0) Assert.Contains("appears more than once", result.Error);
        });

    [Fact]
    public Task JoinedWildcardReportsMissingSourceMetadata() =>
        WithCliAsync("SELECT c.name, a.* FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid",
            request => Json(request.RequestUri!.AbsolutePath.Contains("LogicalName='account'", StringComparison.Ordinal)
                ? """{"EntitySetName":"accounts","Attributes":[]}""" : JoinedWildcardContact), async run =>
        {
            var result = await run("validate", []);
            Assert.Equal(6, result.Code);
            using var error = JsonDocument.Parse(result.Error);
            Assert.Contains("column metadata for 'account'", error.RootElement.GetProperty("error").GetProperty("message").GetString());
        });

    [Theory]
    [InlineData("u.*", "u.msdyn_agentType")]
    [InlineData("u.msdyn_agenttype AS Agent_Type", "Agent_Type")]
    public Task WildcardAndExplicitProjectionsUseExactMetadataLogicalName(string select, string resultName) =>
        WithCliAsync($"SELECT TOP (1) c.contactid, {select} FROM contact AS c JOIN account AS u ON c.parentcustomerid = u.accountid",
            request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("LogicalName='contact'", StringComparison.Ordinal)) return Json(JoinedWildcardContact);
            if (path.Contains("LogicalName='account'", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                     {"LogicalName":"accountid","AttributeType":"Uniqueidentifier","IsValidForRead":true},
                     {"LogicalName":"msdyn_agentType","AttributeType":"Picklist","IsValidForRead":true}]}
                    """);
            var attribute = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]))
                .Descendants("link-entity").Single().Elements("attribute")
                .Single(item => (string?)item.Attribute("name") == "msdyn_agentType");
            Assert.Equal(resultName, (string?)attribute.Attribute("alias"));
            return Json($"{{\"value\":[{{\"{resultName}\":1}}]}}");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(1, rows.RootElement[0].GetProperty(resultName).GetInt32());
        });

    [Fact]
    public Task JoinedWildcardsPreserveNamesAcrossReversedPaging() =>
        WithCliAsync("""
            SELECT a.*, c.* FROM account AS a JOIN contact AS c ON a.accountid = c.parentcustomerid
            ORDER BY c.contactid
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal)) return Json(JoinedWildcardContact);
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal)) return Json(JoinedWildcardAccount);
            Assert.EndsWith("/contacts", path);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal("contact", (string?)fetch.Element("entity")!.Attribute("name"));
            Assert.Equal("a.accountid", (string?)fetch.Descendants("link-entity").Single().Elements("attribute").First().Attribute("alias"));
            return (int?)fetch.Attribute("page") == 1
                ? Json("""{"value":[{"a.name":"First","c.name":"One"}],"@Microsoft.Dynamics.CRM.morerecords":true}""")
                : Json("""{"value":[{"a.name":"Second","c.name":"Two"}]}""");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(2, rows.RootElement.GetArrayLength());
            Assert.Equal("First", rows.RootElement[0].GetProperty("a.name").GetString());
            Assert.Equal("Two", rows.RootElement[1].GetProperty("c.name").GetString());
        });

    [Fact]
    public async Task JoinedWildcardGridAndJsonExportsRetainQualifiedNames()
    {
        const string fetch = """
            <fetch><entity name="contact"><attribute name="name" alias="c.name" />
              <link-entity name="account" alias="a" link-type="outer"><attribute name="name" alias="a.name" /></link-entity>
            </entity></fetch>
            """;
        var project = SqlPreparedQuery.CreateProjection(fetch, [new("c.name", "String"), new("a.name", "String")]);
        var run = new FetchXmlRun(fetch, 500, (_, _) =>
            Task.FromResult(new FetchXmlQueryPage(project(Newtonsoft.Json.Linq.JArray.Parse("""[{"c.name":"One","a.name":"Company"},{"c.name":"Two"}]""")), false, null)));
        var page = await run.ReadAsync(1, TestContext.Current.CancellationToken);
        Assert.Equal(["c.name", "a.name"], page.Rows.Columns.Select(column => column.Name));
        Assert.Null(page.Rows.Rows[1].DisplayValues[1]);
        var export = new FetchXmlResultExport(page.Rows.Columns, page.Rows.Rows);
        using var json = JsonDocument.Parse(export.GetText(FetchXmlExportFormat.Json));
        Assert.Equal("Company", json.RootElement[0].GetProperty("a.name").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement[1].GetProperty("a.name").ValueKind);
    }

    private const string LookupMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
          {"LogicalName":"fullname","AttributeType":"String"},
          {"LogicalName":"parentcustomerid","AttributeType":"Customer"},
          {"LogicalName":"ownerid","AttributeType":"Owner"},
          {"LogicalName":"createdby","AttributeType":"Lookup"}],
         "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
          "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
        """;

    [Theory]
    [InlineData("createdby")]
    [InlineData("parentcustomerid")]
    [InlineData("ownerid")]
    public Task LookupEqualityBindsQuotedAndParameterGuids(string column) =>
        WithCliAsync($"SELECT TOP (10) c.contactid, c.{column} AS lookup FROM contact AS c " +
            $"WHERE c.{column} = @customerId OR c.{column} = '00000000-0000-0000-0000-000000000001' ORDER BY c.contactid",
            _ => Json(LookupMetadata), async run =>
            {
                var result = await run("translate", ["--to", "fetchxml", "--param", "customerId=00000000-0000-0000-0000-000000000002"]);
                Assert.Equal(0, result.Code);
                var xml = XElement.Parse(result.Output);
                Assert.Equal(["eq", "eq"], Attributes(xml, "condition", "operator"));
                Assert.Equal(["00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000001"],
                    Attributes(xml, "condition", "value"));
            });

    [Theory]
    [InlineData("createdby")]
    [InlineData("parentcustomerid")]
    [InlineData("ownerid")]
    public Task LookupFiltersUseGuidsAndNullChecks(string column)
    {
        const string first = "00000000-0000-0000-0000-000000000001";
        const string second = "00000000-0000-0000-0000-000000000002";
        var sql = $"SELECT TOP (10) c.contactid, c.{column} AS lookup FROM contact AS c " +
            $"WHERE (c.{column} IN ('{first}', @id) OR c.{column} IS NULL) AND c.{column} IS NOT NULL";
        XElement? sent = null;
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(LookupMetadata);
            sent = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Json($$"""{"value":[{"contactid":"{{first}}","lookup":"{{second}}","lookup@Microsoft.Dynamics.CRM.lookuplogicalname":"team"}]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            string[] args = ["--param", "id=" + second];
            Assert.Equal(0, (await run("explain", args)).Code);
            var translated = await run("translate", ["--to", "fetchxml", .. args]);
            Assert.Equal(0, translated.Code);
            var xml = XElement.Parse(translated.Output);
            Assert.Equal(["in", "null", "not-null"], Attributes(xml, "condition", "operator"));
            Assert.Equal([first, second], xml.Descendants("value").Select(value => value.Value));
            var result = await run("run", args);
            Assert.Equal(0, result.Code);
            Assert.True(XNode.DeepEquals(xml, sent));
            using var json = JsonDocument.Parse(result.Output);
            Assert.Equal("team", json.RootElement[0].GetProperty("lookup").GetProperty("logicalName").GetString());
        });
    }

    [Theory]
    [InlineData("parentcustomerid = 'bad-guid'", "quoted GUID", 6)]
    [InlineData("ownerid IN ('00000000-0000-0000-0000-000000000001', 'bad-guid')", "quoted GUID", 6)]
    [InlineData("createdby = @id", "valid GUID", 6)]
    [InlineData("createdby > @id", "supports GUID equality", 6)]
    [InlineData("createdby IN ()", "Expected", 2)]
    [InlineData("ownerid BETWEEN '00000000-0000-0000-0000-000000000001' AND '00000000-0000-0000-0000-000000000002'", "supports GUID equality", 6)]
    public Task LookupFilterRejectsInvalidOperands(string predicate, string diagnostic, int expectedCode) =>
        WithCliAsync("SELECT contactid FROM contact WHERE " + predicate, _ => Json(LookupMetadata), async run =>
        {
            var result = await run("translate", ["--to", "fetchxml", .. (predicate.Contains("@id") ? new[] { "--param", "id=invalid" } : Array.Empty<string>())]);
            Assert.Equal(expectedCode, result.Code);
            Assert.Contains(diagnostic, result.Error);
        });

    [Fact]
    public Task LookupFilterOnLeftJoinPreservesNullBranchAndNegation() =>
        WithCliAsync("""
            SELECT c.contactid, a.primarycontactid AS manager
            FROM contact AS c LEFT JOIN account AS a ON c.parentcustomerid = a.accountid
            WHERE NOT (a.primarycontactid = @id) OR a.primarycontactid IS NULL
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions(LogicalName='contact')")) return Json(LookupMetadata);
            if (request.RequestUri.AbsolutePath.Contains("EntityDefinitions(LogicalName='account')"))
                return Json("""{"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[{"LogicalName":"accountid","AttributeType":"Uniqueidentifier"},{"LogicalName":"primarycontactid","AttributeType":"Lookup"}]}""");
            return Json("""{"value":[{"contactid":"00000000-0000-0000-0000-000000000001"}]}""");
        }, async run =>
        {
            string[] args = ["--param", "id=00000000-0000-0000-0000-000000000002"];
            var result = await run("translate", ["--to", "fetchxml", .. args]);
            Assert.Equal(0, result.Code);
            var xml = XElement.Parse(result.Output);
            var filter = xml.Descendants("filter").First();
            Assert.Equal("or", (string?)filter.Attribute("type"));
            Assert.Equal(["ne", "not-null"], Attributes(filter.Element("filter")!, "condition", "operator"));
            Assert.Equal("null", (string?)filter.Elements("condition").Single().Attribute("operator"));
            Assert.All(filter.Descendants("condition"), condition => Assert.Equal("a", (string?)condition.Attribute("entityname")));
            var execution = await run("run", args);
            using var rows = JsonDocument.Parse(execution.Output);
            Assert.Equal(JsonValueKind.Null, rows.RootElement[0].GetProperty("manager").ValueKind);
        });

    [Fact]
    public async Task LookupParameterCodePlanUsesGuidAcrossListsAndPrimaryKeys()
    {
        const string sql = "SELECT parentcustomerid FROM contact WHERE parentcustomerid IN (@id, '00000000-0000-0000-0000-000000000002') OR contactid = @id";
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql),
            (_, _) => Task.FromResult(new DataverseTableMetadata(
                [new("contactid", null, "Contact", "", "Uniqueidentifier", null, null, null, null),
                 new("parentcustomerid", null, "Customer", "", "Customer", null, null, null, null)],
                [], [], PrimaryIdAttribute: "contactid", EntitySetName: "contacts")),
            TestContext.Current.CancellationToken);
        var parameter = Assert.Single(plan.Parameters);
        Assert.Equal("Uniqueidentifier", parameter.Type);
        Assert.Equal([1], parameter.Conditions);
        Assert.Equal(new SqlCodeListValue(0, 0), Assert.Single(parameter.ListValues!));
    }

    [Fact]
    public async Task LookupCompletionOffersOperatorsAndGuidParameterUsingCachedMetadata()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, _, _) =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(new DataverseTableMetadata(
                    [new("parentcustomerid", null, "Customer", "", "Customer", null, null, null, null)], [], []));
            }, token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///lookup-filter.xsql";
        const string prefix = "SELECT c.parentcustomerid FROM contact AS c WHERE c.parentcustomerid ";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text = prefix } });
        var operators = await CompleteAsync(prefix.Length);
        Assert.Equal(["=", "IN", "IS NULL", "IS NOT NULL"], operators.EnumerateArray().Select(item => item.GetProperty("label").GetString()));
        var valuePrefix = prefix + "IN (";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = valuePrefix + ")" } } });
        var item = Assert.Single((await CompleteAsync(valuePrefix.Length)).EnumerateArray());
        Assert.Equal("@recordId", item.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Equal(1, loads);
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public Task LookupProjectionExecutesAndPreservesPolymorphicTargets() =>
        WithCliAsync("""
            SELECT TOP (20) c.fullname, c.parentcustomerid AS customer, c.ownerid AS owner, c.createdby
            FROM contact AS c ORDER BY c.fullname, c.contactid
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(LookupMetadata);
            Assert.Contains("Microsoft.Dynamics.CRM.lookuplogicalname", request.Headers.GetValues("Prefer").Single());
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal("customer", (string?)fetch.Descendants("attribute").Single(a => (string?)a.Attribute("name") == "parentcustomerid").Attribute("alias"));
            return Json("""
                {"value":[
                  {"fullname":"One","customer":"00000000-0000-0000-0000-000000000001",
                   "customer@Microsoft.Dynamics.CRM.lookuplogicalname":"account","customer@OData.Community.Display.V1.FormattedValue":"Account",
                   "owner":"00000000-0000-0000-0000-000000000002","owner@Microsoft.Dynamics.CRM.lookuplogicalname":"systemuser",
                   "_createdby_value":"00000000-0000-0000-0000-000000000003"},
                  {"fullname":"Two","customer":"00000000-0000-0000-0000-000000000004",
                   "customer@Microsoft.Dynamics.CRM.lookuplogicalname":"contact",
                   "owner":"00000000-0000-0000-0000-000000000005","owner@Microsoft.Dynamics.CRM.lookuplogicalname":"team"},
                  {"fullname":"Empty"}]}
                """);
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            Assert.Equal(0, (await run("explain", [])).Code);
            Assert.Equal(0, (await run("translate", ["--to", "fetchxml"])).Code);
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal("account", rows.RootElement[0].GetProperty("customer").GetProperty("logicalName").GetString());
            Assert.Equal("systemuser", rows.RootElement[0].GetProperty("owner").GetProperty("logicalName").GetString());
            Assert.Equal("contact", rows.RootElement[1].GetProperty("customer").GetProperty("logicalName").GetString());
            Assert.Equal("team", rows.RootElement[1].GetProperty("owner").GetProperty("logicalName").GetString());
            Assert.Equal("00000000-0000-0000-0000-000000000003", rows.RootElement[0].GetProperty("createdby").GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, rows.RootElement[0].GetProperty("createdby").GetProperty("logicalName").ValueKind);
            Assert.Equal(JsonValueKind.Null, rows.RootElement[2].GetProperty("customer").ValueKind);
        });

    [Fact]
    public Task LookupProjectionSupportsMissingLeftJoinRows() =>
        WithCliAsync("""
            SELECT TOP (20) c.fullname, a.primarycontactid AS manager
            FROM contact AS c LEFT JOIN account AS a ON c.parentcustomerid = a.accountid
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json(LookupMetadata);
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                     {"LogicalName":"accountid","AttributeType":"Uniqueidentifier"},
                     {"LogicalName":"primarycontactid","AttributeType":"Lookup"}]}
                    """);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            var link = Assert.Single(fetch.Descendants("link-entity"));
            Assert.Equal("outer", (string?)link.Attribute("link-type"));
            Assert.Equal("manager", (string?)link.Element("attribute")!.Attribute("alias"));
            return Json("""
                {"value":[{"fullname":"Matched","manager":"00000000-0000-0000-0000-000000000001",
                 "manager@Microsoft.Dynamics.CRM.lookuplogicalname":"contact"},
                 {"fullname":"Unmatched"}]}
                """);
        }, async run =>
        {
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal("contact", rows.RootElement[0].GetProperty("manager").GetProperty("logicalName").GetString());
            Assert.Equal(JsonValueKind.Null, rows.RootElement[1].GetProperty("manager").ValueKind);
        });

    [Theory]
    [InlineData("SELECT DISTINCT ownerid FROM contact")]
    [InlineData("SELECT ownerid FROM contact GROUP BY ownerid")]
    [InlineData("SELECT COUNT(ownerid) AS total FROM contact")]
    [InlineData("SELECT fullname FROM contact ORDER BY ownerid")]
    public Task LookupProjectionRejectsUnsupportedOperations(string sql) =>
        WithCliAsync(sql, _ => Json(LookupMetadata), async run =>
        {
            var result = await run("validate", []);
            Assert.Equal(6, result.Code);
        });

    [Theory]
    [InlineData("manager")]
    [InlineData("a_x002e_primarycontactid")]
    [InlineData("a.primarycontactid")]
    public async Task LookupProjectionShowsNameOrGuidAndExportsObjects(string responseName)
    {
        const string id = "00000000-0000-0000-0000-000000000001";
        const string fetch = """
            <fetch><entity name="contact"><attribute name="fullname" />
              <link-entity name="account" alias="a" link-type="outer"><attribute name="primarycontactid" alias="manager" /></link-entity>
            </entity></fetch>
            """;
        var project = SqlPreparedQuery.CreateProjection(fetch, [new("fullname", "String"), new("manager", "Lookup")]);
        var named = new Newtonsoft.Json.Linq.JObject
        {
            ["fullname"] = "One", [responseName] = id,
            [responseName + "@Microsoft.Dynamics.CRM.lookuplogicalname"] = "contact",
            [responseName + "@OData.Community.Display.V1.FormattedValue"] = "Named Contact"
        };
        var unnamed = new Newtonsoft.Json.Linq.JObject { ["fullname"] = "Two", [responseName] = id };
        var missing = new Newtonsoft.Json.Linq.JObject { ["fullname"] = "Three" };
        var run = new FetchXmlRun(fetch, 500, (_, _) =>
            Task.FromResult(new FetchXmlQueryPage(project(new Newtonsoft.Json.Linq.JArray(named, unnamed, missing)), false, null)));
        var page = await run.ReadAsync(1, TestContext.Current.CancellationToken);
        Assert.Equal("Named Contact", page.Rows.Rows[0][1]);
        Assert.Equal(id, page.Rows.Rows[1][1]);
        Assert.Null(page.Rows.Rows[2].DisplayValues[1]);
        var gridExport = new FetchXmlResultExport(page.Rows.Columns, page.Rows.Rows);
        using var grid = JsonDocument.Parse(gridExport.GetText(FetchXmlExportFormat.Json));
        using var allText = new StringWriter();
        await FetchXmlResultExport.WriteAllAsync(allText, FetchXmlExportFormat.Json, run, null, TestContext.Current.CancellationToken);
        using var all = JsonDocument.Parse(allText.ToString());
        Assert.Equal(grid.RootElement.ToString(), all.RootElement.ToString());
        Assert.Equal("contact", grid.RootElement[0].GetProperty("manager").GetProperty("logicalName").GetString());
        Assert.Equal(id, grid.RootElement[1].GetProperty("manager").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, grid.RootElement[1].GetProperty("manager").GetProperty("logicalName").ValueKind);
        Assert.Equal(JsonValueKind.Null, grid.RootElement[2].GetProperty("manager").ValueKind);
    }

    [Fact]
    public void LookupProjectionRejectsInvalidGuid()
    {
        var project = SqlPreparedQuery.CreateProjection("<fetch><entity name=\"contact\" /></fetch>", [new("owner", "Owner")]);
        var rows = Newtonsoft.Json.Linq.JArray.Parse("""[{"owner":"not-a-guid"}]""");
        Assert.Throws<ConnectionException>(() => project(rows));
    }

    private const string MultiChoiceMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
          {"LogicalName":"fullname","AttributeType":"String"},
          {"LogicalName":"new_interests","AttributeType":"Virtual","AttributeTypeName":{"Value":"MultiSelectPicklistType"}},
          {"LogicalName":"statecode","AttributeType":"State"}]}
        """;

    [Fact]
    public Task MultiChoiceProjectionReturnsNumericArraysAcrossPages() =>
        WithCliAsync("""
            SELECT c.fullname, c.new_interests AS interests FROM contact AS c
            WHERE CONTAINS_CHOICES(c.new_interests, @interest)
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(MultiChoiceMetadata);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal("interests", (string?)fetch.Descendants("attribute").Single(a => (string?)a.Attribute("name") == "new_interests").Attribute("alias"));
            Assert.Equal("contain-values", (string?)fetch.Descendants("condition").Single().Attribute("operator"));
            return (int?)fetch.Attribute("page") == 1
                ? Json("""{"value":[{"fullname":"One","interests":"100000001"},{"fullname":"Both","interests":"100000001, 100000002"}],"@Microsoft.Dynamics.CRM.morerecords":true}""")
                : Json("""{"value":[{"fullname":"Empty"}]}""");
        }, async run =>
        {
            var result = await run("run", ["--param", "interest=100000001"]);
            Assert.True(result.Code == 0, result.Error);
            using var json = JsonDocument.Parse(result.Output);
            Assert.Equal([100000001], json.RootElement[0].GetProperty("interests").EnumerateArray().Select(v => v.GetInt32()));
            Assert.Equal([100000001, 100000002], json.RootElement[1].GetProperty("interests").EnumerateArray().Select(v => v.GetInt32()));
            Assert.Equal(JsonValueKind.Null, json.RootElement[2].GetProperty("interests").ValueKind);
        });

    [Theory]
    [InlineData("SELECT DISTINCT new_interests FROM contact")]
    [InlineData("SELECT new_interests FROM contact GROUP BY new_interests")]
    [InlineData("SELECT COUNT(new_interests) AS total FROM contact")]
    [InlineData("SELECT fullname FROM contact ORDER BY new_interests")]
    public Task MultiChoiceProjectionRejectsUnsupportedOperations(string sql) =>
        WithCliAsync(sql, request => Json(MultiChoiceMetadata), async run =>
        {
            var result = await run("validate", []);
            Assert.Equal(6, result.Code);
            Assert.Contains("multi", result.Error, StringComparison.OrdinalIgnoreCase);
        });

    [Fact]
    public async Task MultiChoiceProjectionKeepsGridAndExportValuesAcrossPages()
    {
        const string fetch = """<fetch><entity name="contact"><attribute name="new_interests" alias="interests" /></entity></fetch>""";
        SqlOutputColumn[] columns = [new("interests", "MultiSelectPicklist", new() { ["1"] = "Art", ["2"] = "Music" })];
        var project = SqlPreparedQuery.CreateProjection(fetch, columns);
        var run = new FetchXmlRun(fetch, 500, (xml, _) =>
        {
            var page = (int?)XElement.Parse(xml).Attribute("page");
            var raw = page == 1
                ? Newtonsoft.Json.Linq.JArray.Parse("""[{"interests":"1"},{"interests":"1,2,99"}]""")
                : Newtonsoft.Json.Linq.JArray.Parse("""[{}]""");
            return Task.FromResult(new FetchXmlQueryPage(project(raw), page == 1, null));
        });
        var first = await run.ReadAsync(1, TestContext.Current.CancellationToken);
        Assert.Equal("Art", first.Rows.Rows[0][0]);
        Assert.Equal("Art; Music; 99", first.Rows.Rows[1][0]);
        run.Show(1, first);
        var second = await run.ReadAsync(2, TestContext.Current.CancellationToken);
        Assert.Null(second.Rows.Rows[0].DisplayValues[0]);
        using var json = new StringWriter();
        await FetchXmlResultExport.WriteAllAsync(json, FetchXmlExportFormat.Json, run, null, TestContext.Current.CancellationToken);
        using var output = JsonDocument.Parse(json.ToString());
        Assert.Equal([1, 2, 99], output.RootElement[1].GetProperty("interests").EnumerateArray().Select(v => v.GetInt32()));
        Assert.Equal(JsonValueKind.Null, output.RootElement[2].GetProperty("interests").ValueKind);
        using var csv = new StringWriter();
        await FetchXmlResultExport.WriteAllAsync(csv, FetchXmlExportFormat.Csv, run, null, TestContext.Current.CancellationToken);
        Assert.Contains("Art; Music; 99", csv.ToString());
        var gridExport = new FetchXmlResultExport(first.Rows.Columns, first.Rows.Rows);
        using var gridJson = JsonDocument.Parse(gridExport.GetText(FetchXmlExportFormat.Json));
        Assert.Equal([1, 2, 99], gridJson.RootElement[1].GetProperty("interests").EnumerateArray().Select(v => v.GetInt32()));
    }

    [Theory]
    [InlineData("interests")]
    [InlineData("c_x002e_new_interests")]
    [InlineData("c.new_interests")]
    public void MultiChoiceProjectionResolvesJoinedAliases(string responseName)
    {
        const string fetch = """
            <fetch><entity name="account"><attribute name="name" />
              <link-entity name="contact" alias="c"><attribute name="new_interests" alias="interests" /></link-entity>
            </entity></fetch>
            """;
        var project = SqlPreparedQuery.CreateProjection(fetch,
            [new("name", "String"), new("interests", "MultiSelectPicklist", new() { ["1"] = "Art" })]);
        var row = new Newtonsoft.Json.Linq.JObject { ["name"] = "A", [responseName] = "1, 42" };
        var result = (Newtonsoft.Json.Linq.JObject)project(new Newtonsoft.Json.Linq.JArray(row))[0]!;
        Assert.Equal([1, 42], ((Newtonsoft.Json.Linq.JArray)result["interests"]!).Select(value => (int)value));
        Assert.Equal("Art; 42", (string?)result["interests@OData.Community.Display.V1.FormattedValue"]);
    }

    [Fact]
    public Task MultiChoicePredicatesFlowThroughCliAndExecution() =>
        WithCliAsync("""
            SELECT c.fullname FROM contact AS c
            WHERE (CONTAINS_CHOICES(c.new_interests, @interest, 100000002)
                OR NOT_CONTAINS_CHOICES(c.new_interests, @interest)) AND c.statecode = 0
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(MultiChoiceMetadata);
            Assert.EndsWith("/contacts", request.RequestUri.AbsolutePath);
            AssertChoiceConditions(XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])));
            return Json("""{"value":[{"fullname":"Test Contact"}]}""");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.True(validation.Code == 0, validation.Error);
            string[] parameters = ["--param", "interest=100000001"];
            var explain = await run("explain", parameters);
            Assert.True(explain.Code == 0, explain.Error);
            Assert.Contains("FetchXmlQuery", explain.Output);
            var translation = await run("translate", ["--to", "fetchxml", .. parameters]);
            Assert.True(translation.Code == 0, translation.Error);
            AssertChoiceConditions(XElement.Parse(translation.Output));
            var execution = await run("run", parameters);
            Assert.True(execution.Code == 0, execution.Error);
            Assert.Contains("Test Contact", execution.Output);
        });

    private static void AssertChoiceConditions(XElement fetch)
    {
        var conditions = fetch.Descendants("condition").ToArray();
        Assert.Equal(["contain-values", "not-contain-values", "eq"], conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.Equal(["100000001", "100000002"], conditions[0].Elements("value").Select(value => value.Value));
        Assert.Equal(["100000001"], conditions[1].Elements("value").Select(value => value.Value));
        Assert.Equal("or", (string?)conditions[0].Parent!.Attribute("type"));
        Assert.Same(conditions[0].Parent, conditions[1].Parent);
        Assert.Null(conditions[0].Attribute("value"));
    }

    [Theory]
    [InlineData("CONTAINS_CHOICES(fullname, 1)", null, "multi-select Choice column")]
    [InlineData("CONTAINS_CHOICES(statecode, 1)", null, "multi-select Choice column")]
    [InlineData("CONTAINS_CHOICES(new_interests, @value)", "value=1.5", "signed 32-bit integers")]
    [InlineData("NOT_CONTAINS_CHOICES(new_interests, @value)", "value=2147483648", "signed 32-bit integers")]
    public Task MultiChoiceRejectsInvalidColumnOrParameter(string predicate, string? parameter, string diagnostic) =>
        WithCliAsync("SELECT fullname FROM contact WHERE " + predicate,
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal)
                ? Json(MultiChoiceMetadata) : throw new InvalidOperationException("Unexpected request."),
            async run =>
            {
                var result = parameter is null ? await run("validate", [])
                    : await run("translate", ["--to", "fetchxml", "--param", parameter]);
                Assert.Equal(6, result.Code);
                Assert.Contains(diagnostic, result.Error);
            });

    [Fact]
    public async Task MultiChoicePluginPlanPreservesRepeatedParameters()
    {
        const string sql = "SELECT fullname FROM contact WHERE CONTAINS_CHOICES(new_interests, @interest, 2) OR NOT_CONTAINS_CHOICES(new_interests, @interest)";
        var metadata = new DataverseTableMetadata([
            new("fullname", null, "Name", "", "String", null, null, null, null),
            new("new_interests", null, "Interests", "", "MultiSelectPicklistType", null, null, null, null)
        ], [], [], PrimaryIdAttribute: "contactid", EntitySetName: "contacts");
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql),
            (_, _) => Task.FromResult(metadata), TestContext.Current.CancellationToken);
        var parameter = Assert.Single(plan.Parameters);
        Assert.Equal("Integer", parameter.Type);
        Assert.Equal([new SqlCodeListValue(0, 0), new SqlCodeListValue(1, 0)], parameter.ListValues!);
    }

    [Fact]
    public async Task MultiChoiceInExistsUsesChildScope()
    {
        const string sql = """
            SELECT c.fullname FROM contact AS c
            WHERE EXISTS (SELECT 1 FROM task AS t
              WHERE t.regardingobjectid = c.contactid
                AND NOT_CONTAINS_CHOICES(t.new_interests, @interest, 2))
            """;
        async Task<DataverseTableMetadata> Load(string table, CancellationToken token)
        {
            var metadata = await LoadExistenceMetadata(table, token);
            return table == "task" ? metadata with { Columns = [.. metadata.Columns,
                new("new_interests", null, "Interests", "", "MultiSelectPicklistType", null, null, null, null)] } : metadata;
        }
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql), Load,
            TestContext.Current.CancellationToken);
        var link = Assert.Single(XElement.Parse(plan.Translation.FetchXml).Descendants("link-entity"));
        var condition = Assert.Single(link.Descendants("condition"));
        Assert.Equal("not-contain-values", (string?)condition.Attribute("operator"));
        Assert.Equal(2, condition.Elements("value").Count());
        Assert.Equal(new SqlCodeListValue(0, 0), Assert.Single(Assert.Single(plan.Parameters).ListValues!));
        const string prefix = "SELECT c.fullname FROM contact AS c WHERE EXISTS (SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid AND CONTAINS_CHOICES(t.new_interests, Ar";
        Assert.Equal(("task", "new_interests", prefix.Length - 2, prefix.Length),
            DataverseSqlCompiler.FindMultiChoiceCompletion(prefix, prefix.Length));
    }

    [Fact]
    public async Task MultiChoiceEditorCompletesColumnsAndCachedOptionsAndShowsHover()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int detailLoads = 0, choiceLoads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, _, _) =>
            {
                Interlocked.Increment(ref detailLoads);
                return Task.FromResult(new DataverseTableMetadata([
                    new("fullname", null, "Name", "", "String", null, null, null, null),
                    new("new_interests", null, "Interests", "", "MultiSelectPicklistType", null, null, null, null),
                    new("statecode", null, "State", "", "StateType", null, null, null, null)
                ], [], []));
            }, token, async (_, column, type, ct) =>
            {
                Assert.Equal(new DataverseChoiceColumn("contact", "new_interests"), column);
                Assert.Equal("MultiSelectPicklistAttributeMetadata", type);
                Interlocked.Increment(ref choiceLoads);
                using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
                    {"OptionSet":{"Options":[{"Value":100000001,"Label":{"UserLocalizedLabel":{"Label":"Art"}}},
                                               {"Value":100000002,"Label":{"UserLocalizedLabel":{"Label":"Music"}}}]}}
                    """));
                return await DataverseChoiceOptions.ReadAsync(json, ct);
            });
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///multi-choice.xsql";
        const string columnPrefix = "SELECT c.fullname FROM contact AS c WHERE CONTAINS_CHOICES(c.";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text = columnPrefix + ")" } });
        var columns = await CompleteAsync(columnPrefix.Length);
        Assert.Equal("new_interests", Assert.Single(columns.EnumerateArray()).GetProperty("label").GetString());
        const string valuePrefix = "SELECT c.fullname FROM contact AS c WHERE CONTAINS_CHOICES(c.new_interests, 100000002, Ar";
        await ChangeAsync(2, valuePrefix + ")");
        for (int i = 0; i < 2; i++)
        {
            var item = Assert.Single((await CompleteAsync(valuePrefix.Length)).EnumerateArray());
            Assert.Equal("Art", item.GetProperty("label").GetString());
            Assert.Equal("100000001", item.GetProperty("textEdit").GetProperty("newText").GetString());
        }
        const string negative = "SELECT c.fullname FROM contact AS c WHERE NOT_CONTAINS_CHOICES(c.new_interests, Mu";
        await ChangeAsync(3, negative + ")");
        var negativeItem = Assert.Single((await CompleteAsync(negative.Length)).EnumerateArray());
        Assert.Equal("100000002", negativeItem.GetProperty("textEdit").GetProperty("newText").GetString());
        foreach (var (function, op) in new[] { ("CONTAINS_CHOICES", "contain-values"), ("NOT_CONTAINS_CHOICES", "not-contain-values") })
        {
            string text = $"SELECT fullname FROM contact WHERE {function}(new_interests, 1)";
            await ChangeAsync(function == "CONTAINS_CHOICES" ? 4 : 5, text);
            int position = text.IndexOf(function, StringComparison.Ordinal) + 1;
            var hover = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/hover",
                new { textDocument = new { uri }, position = new { line = 0, character = position } }, token);
            Assert.Contains($"FetchXML operator: {op}", hover.GetProperty("contents").GetProperty("value").GetString());
        }
        const string namePrefix = "SELECT fullname FROM contact WHERE CONTAINS_CH";
        await ChangeAsync(6, namePrefix);
        Assert.Contains((await CompleteAsync(namePrefix.Length)).EnumerateArray(),
            item => item.GetProperty("label").GetString() == "CONTAINS_CHOICES");
        const string negativePrefix = "SELECT fullname FROM contact WHERE NOT_CONTAINS_CH";
        await ChangeAsync(7, negativePrefix);
        Assert.Contains((await CompleteAsync(negativePrefix.Length)).EnumerateArray(),
            item => item.GetProperty("label").GetString() == "NOT_CONTAINS_CHOICES");
        Assert.Equal(1, detailLoads);
        Assert.Equal(1, choiceLoads);
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task ChangeAsync(int version, string text) => client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } });
        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public Task HierarchyBindsTheRootAndCombinesWithHours() =>
        WithCliAsync("""
            SELECT a.name FROM account AS a
            WHERE IS_SELF_OR_DESCENDANT_OF(a.accountid, @root) AND IN_LAST_HOURS(a.createdon, @hours)
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("DateTimeAttributeMetadata", StringComparison.Ordinal)) return Json(DateBehaviors);
            if (path.Contains("EntityDefinitions", StringComparison.Ordinal)) return Json(HierarchyMetadata);
            Assert.EndsWith("/accounts", path);
            return Json("""{"value":[{"name":"Root"}]}""");
        }, async run =>
        {
            const string root = "64bcb226-71c3-4f41-be8c-cdf65ad115e4";
            var parameters = new[] { "--param", "root=" + root, "--param", "hours=3" };
            var translated = await run("translate", ["--to", "fetchxml", .. parameters]);
            Assert.True(translated.Code == 0, translated.Error);
            var conditions = XElement.Parse(translated.Output).Descendants("condition").ToArray();
            Assert.Equal(["eq-or-under", "last-x-hours"], conditions.Select(c => (string?)c.Attribute("operator")));
            Assert.Equal([root, "3"], conditions.Select(c => (string?)c.Attribute("value")));
            var executed = await run("run", parameters);
            Assert.True(executed.Code == 0, executed.Error);
            Assert.Contains("Root", executed.Output);
        });

    [Theory]
    [InlineData("IS_DESCENDANT_OF(name, '64bcb226-71c3-4f41-be8c-cdf65ad115e4')", "primary ID column")]
    [InlineData("IN_NEXT_HOURS(birthdate, 3)", "Date Only")]
    public Task RejectsUnsupportedHierarchyAndHourColumns(string predicate, string diagnostic) =>
        WithCliAsync("SELECT name FROM account WHERE " + predicate, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("DateTimeAttributeMetadata", StringComparison.Ordinal)) return Json(DateBehaviors);
            Assert.Contains("EntityDefinitions", path);
            return Json(HierarchyMetadata);
        }, async run =>
        {
            var result = await run("validate", []);
            Assert.Equal(6, result.Code);
            Assert.Contains(diagnostic, result.Error);
        });

    private const string HierarchyMetadata = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
          {"LogicalName":"accountid","AttributeType":"Uniqueidentifier"},
          {"LogicalName":"name","AttributeType":"String"},
          {"LogicalName":"createdon","AttributeType":"DateTime"},
          {"LogicalName":"birthdate","AttributeType":"DateTime"}]}
        """;

    [Fact]
    public async Task HierarchyPluginPlanBindsGuidAndHourCountInFetchOrder()
    {
        const string sql = "SELECT name FROM account WHERE IS_DESCENDANT_OF(accountid, @root) AND IN_NEXT_HOURS(createdon, @hours)";
        var metadata = new DataverseTableMetadata([
            new("name", null, "Name", "", "String", null, null, null, null),
            new("accountid", null, "Account", "", "Uniqueidentifier", null, null, null, null),
            new("createdon", null, "Created On", "", "DateTime", null, null, null, null)
        ], [], [], PrimaryIdAttribute: "accountid", EntitySetName: "accounts");
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql),
            (_, _) => Task.FromResult(metadata), TestContext.Current.CancellationToken);
        Assert.Equal(["Uniqueidentifier", "BigInt"], plan.Parameters.Select(p => p.Type));
        Assert.Equal(["root", "hours"], plan.Parameters.Select(p => p.Name));
        Assert.Equal([0, 1], plan.Parameters.SelectMany(p => p.Conditions));
        Assert.Equal(["under", "next-x-hours"], XElement.Parse(plan.Translation.FetchXml).Descendants("condition")
            .Select(c => (string?)c.Attribute("operator")));
    }

    [Fact]
    public Task FiscalPredicatesFlowThroughCliAndExecution() =>
        WithCliAsync("""
            SELECT TOP (25) c.fullname FROM contact AS c
            WHERE (IS_THIS_FISCAL_YEAR(c.createdon) OR IS_THIS_FISCAL_PERIOD(c.modifiedon))
              AND IN_FISCAL_PERIOD_AND_YEAR(c.createdon, @period, @year) AND c.statecode = 0
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(ContactComparisonMetadata);
            Assert.EndsWith("/contacts", request.RequestUri.AbsolutePath);
            AssertFiscalConditions(XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])));
            return Json("""{"value":[{"fullname":"Test Contact"}]}""");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.True(validation.Code == 0, validation.Error);
            string[] parameters = ["--param", "period=3", "--param", "year=2026"];
            var explain = await run("explain", parameters);
            Assert.True(explain.Code == 0, explain.Error);
            Assert.Contains("FetchXmlQuery", explain.Output);
            var translation = await run("translate", ["--to", "fetchxml", .. parameters]);
            Assert.True(translation.Code == 0, translation.Error);
            AssertFiscalConditions(XElement.Parse(translation.Output));
            var execution = await run("run", parameters);
            Assert.True(execution.Code == 0, execution.Error);
            using var rows = JsonDocument.Parse(execution.Output);
            Assert.Equal("Test Contact", rows.RootElement[0].GetProperty("fullname").GetString());
        });

    private static void AssertFiscalConditions(XElement fetch)
    {
        var conditions = fetch.Descendants("condition").ToArray();
        Assert.Equal(["this-fiscal-year", "this-fiscal-period", "in-fiscal-period-and-year", "eq"],
            conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.Null(conditions[0].Attribute("value"));
        Assert.Null(conditions[1].Attribute("value"));
        Assert.Null(conditions[2].Attribute("value"));
        Assert.Equal(["3", "2026"], conditions[2].Elements("value").Select(value => value.Value));
        Assert.Equal("or", (string?)conditions[0].Parent!.Attribute("type"));
        Assert.Same(conditions[0].Parent, conditions[1].Parent);
    }

    [Theory]
    [InlineData("IS_THIS_FISCAL_YEAR(fullname)", null, "require a DateTime column")]
    [InlineData("IN_FISCAL_PERIOD_AND_YEAR(fullname, 1, 2026)", null, "require a DateTime column")]
    [InlineData("IN_FISCAL_PERIOD_AND_YEAR(createdon, @period, 2026)", "period=1.5", "signed 64-bit integers")]
    [InlineData("IN_FISCAL_PERIOD_AND_YEAR(createdon, 1, @year)", "year=abc", "signed 64-bit integers")]
    public Task FiscalPredicatesRejectInvalidTypesAndParameters(string predicate, string? parameter, string diagnostic) =>
        WithCliAsync("SELECT fullname FROM contact WHERE " + predicate,
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal)
                ? Json(ContactComparisonMetadata) : throw new InvalidOperationException("Unexpected request."),
            async run =>
            {
                var result = parameter is null ? await run("validate", [])
                    : await run("translate", ["--to", "fetchxml", "--param", parameter]);
                Assert.Equal(6, result.Code);
                Assert.Contains(diagnostic, result.Error);
            });

    [Fact]
    public async Task FiscalPluginPlanPreservesExistsFilterAndParameterPositions()
    {
        const string sql = """
            SELECT c.fullname FROM contact AS c
            WHERE EXISTS (SELECT 1 FROM task AS t
              WHERE t.regardingobjectid = c.contactid
                AND (IS_THIS_FISCAL_YEAR(t.scheduledstart)
                  OR IN_FISCAL_PERIOD_AND_YEAR(t.scheduledstart, @period, @year)
                  OR IN_FISCAL_PERIOD_AND_YEAR(t.scheduledstart, 2, @year)))
            """;
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql),
            LoadExistenceMetadata, TestContext.Current.CancellationToken);
        var link = Assert.Single(XElement.Parse(plan.Translation.FetchXml).Descendants("link-entity"));
        var conditions = link.Descendants("condition").ToArray();
        Assert.Equal(["this-fiscal-year", "in-fiscal-period-and-year", "in-fiscal-period-and-year"], conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.Null(conditions[0].Attribute("value"));
        Assert.Equal(2, conditions[1].Elements("value").Count());
        var parameters = plan.Parameters.ToDictionary(parameter => parameter.Name);
        Assert.Equal("BigInt", parameters["period"].Type);
        Assert.Equal("BigInt", parameters["year"].Type);
        Assert.Equal(new SqlCodeListValue(1, 0), Assert.Single(parameters["period"].ListValues!));
        Assert.Equal([new SqlCodeListValue(1, 1), new SqlCodeListValue(2, 1)], parameters["year"].ListValues);
    }

    private const string UserPredicateMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
          {"LogicalName":"fullname","AttributeType":"String"},
          {"LogicalName":"ownerid","AttributeType":"Owner","AttributeTypeName":{"Value":"OwnerType"}},
          {"LogicalName":"createdby","AttributeType":"Lookup"},
          {"LogicalName":"parentcustomerid","AttributeType":"Customer"},
          {"LogicalName":"statecode","AttributeType":"State"}]}
        """;

    [Fact]
    public Task CurrentUserPredicatesFlowThroughCliAndExecution() =>
        WithCliAsync("""
            SELECT TOP (25) c.contactid, c.fullname FROM contact AS c
            WHERE (IS_CURRENT_USER(c.createdby) OR IS_CURRENT_USER_OR_TEAM(c.ownerid)) AND c.statecode = 0
            ORDER BY c.fullname, c.contactid
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(UserPredicateMetadata);
            Assert.EndsWith("/contacts", request.RequestUri.AbsolutePath);
            AssertUserConditions(XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])));
            return Json("""{"value":[{"fullname":"Test Contact"}]}""");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.True(validation.Code == 0, validation.Error);
            var explain = await run("explain", []);
            Assert.True(explain.Code == 0, explain.Error);
            Assert.Contains("FetchXmlQuery", explain.Output);
            var translation = await run("translate", ["--to", "fetchxml"]);
            Assert.True(translation.Code == 0, translation.Error);
            AssertUserConditions(XElement.Parse(translation.Output));
            var execution = await run("run", []);
            Assert.True(execution.Code == 0, execution.Error);
            using var rows = JsonDocument.Parse(execution.Output);
            Assert.Equal("Test Contact", rows.RootElement[0].GetProperty("fullname").GetString());
        });

    private static void AssertUserConditions(XElement fetch)
    {
        var conditions = fetch.Descendants("condition").ToArray();
        Assert.Equal(["eq-userid", "eq-useroruserteams", "eq"], conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.Null(conditions[0].Attribute("value"));
        Assert.Null(conditions[1].Attribute("value"));
        Assert.Equal("or", (string?)conditions[0].Parent!.Attribute("type"));
        Assert.Same(conditions[0].Parent, conditions[1].Parent);
    }

    [Theory]
    [InlineData("IS_CURRENT_USER(ownerid)", true)]
    [InlineData("IS_CURRENT_USER(createdby)", true)]
    [InlineData("IS_CURRENT_USER(contactid)", true)]
    [InlineData("IS_CURRENT_USER_OR_TEAM(ownerid)", true)]
    [InlineData("IS_CURRENT_USER(fullname)", false)]
    [InlineData("IS_CURRENT_USER(parentcustomerid)", false)]
    [InlineData("IS_CURRENT_USER_OR_TEAM(createdby)", false)]
    [InlineData("IS_CURRENT_USER_OR_TEAM(contactid)", false)]
    [InlineData("IS_CURRENT_USER_OR_TEAM(fullname)", false)]
    public Task CurrentUserPredicateTypesAreValidated(string predicate, bool valid) =>
        WithCliAsync("SELECT fullname FROM contact WHERE " + predicate,
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal)
                ? Json(UserPredicateMetadata) : throw new InvalidOperationException("Unexpected request."),
            async run =>
            {
                var result = await run("validate", []);
                Assert.Equal(valid ? 0 : 6, result.Code);
                if (!valid)
                {
                    Assert.Contains("requires", result.Error);
                    Assert.Contains(predicate[..predicate.IndexOf('(')], result.Error);
                }
            });

    [Fact]
    public async Task CurrentUserPluginPlanPreservesExistsChildFilter()
    {
        const string sql = """
            SELECT c.fullname FROM contact AS c
            WHERE EXISTS (SELECT 1 FROM task AS t
              WHERE t.regardingobjectid = c.contactid
                AND (IS_CURRENT_USER(t.createdby) OR IS_CURRENT_USER_OR_TEAM(t.ownerid)))
            """;
        async Task<DataverseTableMetadata> Load(string table, CancellationToken token)
        {
            var metadata = await LoadExistenceMetadata(table, token);
            return table == "task" ? metadata with { Columns = [.. metadata.Columns,
                new("ownerid", null, "Owner", "", "Owner", null, null, null, null),
                new("createdby", null, "Created by", "", "Lookup", null, null, null, null)] } : metadata;
        }
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql), Load,
            TestContext.Current.CancellationToken);
        var link = Assert.Single(XElement.Parse(plan.Translation.FetchXml).Descendants("link-entity"));
        var conditions = link.Descendants("condition").ToArray();
        Assert.Equal(["eq-userid", "eq-useroruserteams"], conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.All(conditions, condition => Assert.Null(condition.Attribute("value")));
        Assert.Empty(plan.Parameters);
    }

    [Fact]
    public Task CurrentUserOnLeftJoinedColumnStaysInOuterFilter() =>
        WithCliAsync("""
            SELECT a.name, c.fullname FROM account AS a
            LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid
            WHERE IS_CURRENT_USER_OR_TEAM(c.ownerid) OR c.contactid IS NULL
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
                return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"parentcustomerid","AttributeType":"Lookup"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"ownerid","AttributeType":"Owner"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """);
            throw new InvalidOperationException("Translation must not fetch rows.");
        }, async run =>
        {
            var result = await run("translate", ["--to", "fetchxml"]);
            Assert.True(result.Code == 0, result.Error);
            var entity = XElement.Parse(result.Output).Element("entity")!;
            var condition = entity.Element("filter")!.Descendants("condition").First();
            Assert.Equal("eq-useroruserteams", (string?)condition.Attribute("operator"));
            Assert.Equal("c", (string?)condition.Attribute("entityname"));
            Assert.Null(condition.Attribute("value"));
            Assert.Null(entity.Element("link-entity")!.Element("filter"));
        });

    [Fact]
    public Task RelativeDatesFlowThroughCliAndExecution() =>
        WithCliAsync("""
            SELECT TOP (25) c.fullname FROM contact AS c
            WHERE (IS_TODAY(c.createdon) OR IS_YESTERDAY(c.modifiedon))
              AND IN_LAST_DAYS(c.createdon, @days) AND c.statecode = 0
            """, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(ContactComparisonMetadata);
            Assert.EndsWith("/contacts", request.RequestUri.AbsolutePath);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            AssertRelativeConditions(fetch);
            return Json("""{"value":[{"fullname":"Test Contact"}]}""");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.True(validation.Code == 0, validation.Error);
            var explain = await run("explain", ["--param", "days=7"]);
            Assert.True(explain.Code == 0, explain.Error);
            Assert.Contains("FetchXmlQuery", explain.Output);
            var translation = await run("translate", ["--to", "fetchxml", "--param", "days=7"]);
            Assert.True(translation.Code == 0, translation.Error);
            AssertRelativeConditions(XElement.Parse(translation.Output));
            var execution = await run("run", ["--param", "days=7"]);
            Assert.True(execution.Code == 0, execution.Error);
            using var rows = JsonDocument.Parse(execution.Output);
            Assert.Equal("Test Contact", rows.RootElement[0].GetProperty("fullname").GetString());
        });

    private static void AssertRelativeConditions(XElement fetch)
    {
        var conditions = fetch.Descendants("condition").ToArray();
        Assert.Equal(["today", "yesterday", "last-x-days", "eq"],
            conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.Null(conditions[0].Attribute("value"));
        Assert.Null(conditions[1].Attribute("value"));
        Assert.Equal("7", (string?)conditions[2].Attribute("value"));
        Assert.Equal("or", (string?)conditions[0].Parent!.Attribute("type"));
        Assert.Same(conditions[0].Parent, conditions[1].Parent);
    }

    [Theory]
    [InlineData("IS_TODAY(fullname)", null, "require a DateTime column", 6)]
    [InlineData("IN_LAST_DAYS(createdon, 1.5)", null, "signed 64-bit integer", 2)]
    [InlineData("IN_LAST_DAYS(createdon, 9223372036854775808)", null, "signed 64-bit integer", 2)]
    [InlineData("IN_NEXT_DAYS(createdon, @days)", "days=abc", "signed 64-bit integer", 6)]
    public Task RelativeDatesRejectInvalidTypesAndCounts(string predicate, string? parameter, string diagnostic, int expectedCode) =>
        WithCliAsync("SELECT fullname FROM contact WHERE " + predicate,
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal)
                ? Json(ContactComparisonMetadata) : throw new InvalidOperationException("Unexpected request."),
            async run =>
            {
                var result = parameter is null
                    ? await run("validate", [])
                    : await run("translate", ["--to", "fetchxml", "--param", parameter]);
                Assert.Equal(expectedCode, result.Code);
                Assert.Contains(diagnostic, result.Error);
            });

    [Fact]
    public async Task RelativeDatePluginPlanSupportsExistsChildAndRuntimeCount()
    {
        const string sql = """
            SELECT c.fullname FROM contact AS c
            WHERE EXISTS (SELECT 1 FROM task AS t
              WHERE t.regardingobjectid = c.contactid
                AND (IN_NEXT_DAYS(t.scheduledstart, @days) OR IS_TODAY(t.scheduledstart)))
            """;
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql),
            LoadExistenceMetadata, TestContext.Current.CancellationToken);
        var link = Assert.Single(XElement.Parse(plan.Translation.FetchXml).Descendants("link-entity"));
        var conditions = link.Descendants("condition").ToArray();
        Assert.Equal(["next-x-days", "today"], conditions.Select(c => (string?)c.Attribute("operator")));
        Assert.Null(conditions[1].Attribute("value"));
        var parameter = Assert.Single(plan.Parameters);
        Assert.Equal("days", parameter.Name);
        Assert.Equal("BigInt", parameter.Type);
    }

    [Fact]
    public Task RelativeDateOnLeftJoinedColumnStaysInOuterFilter() =>
        WithCliAsync("""
            SELECT a.name, c.fullname FROM account AS a
            LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid
            WHERE IS_TODAY(c.createdon) OR c.contactid IS NULL
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
                return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"parentcustomerid","AttributeType":"Lookup"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"createdon","AttributeType":"DateTime"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """);
            throw new InvalidOperationException("Translation must not fetch rows.");
        }, async run =>
        {
            var result = await run("translate", ["--to", "fetchxml"]);
            Assert.True(result.Code == 0, result.Error);
            var entity = XElement.Parse(result.Output).Element("entity")!;
            var filter = entity.Element("filter")!;
            var condition = filter.Descendants("condition").First();
            Assert.Equal("today", (string?)condition.Attribute("operator"));
            Assert.Equal("c", (string?)condition.Attribute("entityname"));
            Assert.Null(condition.Attribute("value"));
            Assert.Null(entity.Element("link-entity")!.Element("filter"));
        });

    private const string ContactComparisonSql = """
        SELECT TOP (25) c.fullname, c.createdon, c.modifiedon
        FROM contact AS c
        WHERE c.createdon <= c.modifiedon AND c.statecode = 0
        ORDER BY c.createdon
        """;
    private const string ContactComparisonMetadata = """
        {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
          {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
          {"LogicalName":"fullname","AttributeType":"String"},
          {"LogicalName":"createdon","AttributeType":"DateTime"},
          {"LogicalName":"modifiedon","AttributeType":"DateTime"},
          {"LogicalName":"statecode","AttributeType":"State"}]}
        """;

    [Fact]
    public Task ContactColumnComparisonFlowsThroughCliAndExecution() =>
        WithCliAsync(ContactComparisonSql, request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json(ContactComparisonMetadata);
            Assert.EndsWith("/contacts", request.RequestUri.AbsolutePath);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            var condition = fetch.Descendants("condition").First();
            Assert.Equal("createdon", (string?)condition.Attribute("attribute"));
            Assert.Equal("le", (string?)condition.Attribute("operator"));
            Assert.Equal("modifiedon", (string?)condition.Attribute("valueof"));
            return Json("""{"value":[{"fullname":"Test Contact"}]}""");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.True(validation.Code == 0, validation.Error);
            var explain = await run("explain", []);
            Assert.True(explain.Code == 0, explain.Error);
            var translation = await run("translate", ["--to", "fetchxml"]);
            Assert.True(translation.Code == 0, translation.Error);
            var condition = XElement.Parse(translation.Output).Descendants("condition").First();
            Assert.Equal("modifiedon", (string?)condition.Attribute("valueof"));
            var execution = await run("run", []);
            Assert.True(execution.Code == 0, execution.Error);
            using var rows = JsonDocument.Parse(execution.Output);
            Assert.Equal("Test Contact", rows.RootElement[0].GetProperty("fullname").GetString());
        });

    [Theory]
    [InlineData("createdon > fullname", "matching column types")]
    [InlineData("createdon > missingcolumn", "Unknown right-hand column")]
    public Task ColumnComparisonRejectsInvalidMetadata(string predicate, string diagnostic) =>
        WithCliAsync("SELECT fullname FROM contact WHERE " + predicate,
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal)
                ? Json(ContactComparisonMetadata) : throw new InvalidOperationException("Unexpected request."),
            async run =>
            {
                var validation = await run("validate", []);
                Assert.Equal(6, validation.Code);
                Assert.Contains(diagnostic, validation.Error);
            });

    [Fact]
    public async Task PluginPlanPreservesColumnComparison()
    {
        var query = DataverseSqlCompiler.Parse(ContactComparisonSql);
        var plan = await SqlQueryService.PrepareCodeAsync(ContactComparisonSql, query,
            (_, _) => Task.FromResult(new DataverseTableMetadata(
                [new("contactid", null, "Contact", "", "Uniqueidentifier", null, null, null, null),
                 new("fullname", null, "Name", "", "String", null, null, null, null),
                 new("createdon", null, "Created", "", "DateTime", null, null, null, null),
                 new("modifiedon", null, "Modified", "", "DateTime", null, null, null, null),
                 new("statecode", null, "State", "", "State", null, null, null, null)],
                [], [], PrimaryIdAttribute: "contactid", EntitySetName: "contacts")),
            TestContext.Current.CancellationToken);
        var condition = XElement.Parse(plan.Translation.FetchXml).Descendants("condition").First();
        Assert.Equal("modifiedon", (string?)condition.Attribute("valueof"));
    }

    [Fact]
    public Task ColumnComparisonWithParameterKeepsOriginalRootAcrossJoin() =>
        WithCliAsync("""
            SELECT a.name, c.fullname FROM account AS a
            JOIN contact AS c ON c.parentcustomerid = a.accountid
            WHERE (a.actualrevenue > a.estimatedvalue AND a.name = @name) OR a.actualrevenue IS NULL
            ORDER BY c.fullname
            """, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
                      {"LogicalName":"accountid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"name","AttributeType":"String"},
                      {"LogicalName":"actualrevenue","AttributeType":"Money"},
                      {"LogicalName":"estimatedvalue","AttributeType":"Money"}]}
                    """);
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"parentcustomerid","AttributeType":"Lookup"},
                      {"LogicalName":"fullname","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """);
            throw new InvalidOperationException("Translation must not fetch rows.");
        }, async run =>
        {
            var result = await run("translate", ["--to", "fetchxml", "--param", "name=Fabrikam"]);
            Assert.True(result.Code == 0, result.Error);
            var fetch = XElement.Parse(result.Output);
            Assert.Equal("account", (string?)fetch.Element("entity")!.Attribute("name"));
            var conditions = fetch.Descendants("condition").ToArray();
            Assert.Equal("estimatedvalue", (string?)conditions[0].Attribute("valueof"));
            Assert.Equal("Fabrikam", (string?)conditions[1].Attribute("value"));
            Assert.Equal("null", (string?)conditions[2].Attribute("operator"));
        });

    [Theory]
    [InlineData("a.statecode = c.statecode", "across table scopes")]
    [InlineData("a.statecode = statecode", "Ambiguous right-hand column")]
    [InlineData("c.statecode = c.statecode", "only for the FROM table")]
    public Task ColumnComparisonRejectsUnsupportedJoinScopes(string predicate, string diagnostic) =>
        WithCliAsync("SELECT a.name, c.fullname FROM account AS a " +
            "JOIN contact AS c ON c.parentcustomerid = a.accountid WHERE " + predicate, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
                return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[
                      {"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                      {"LogicalName":"parentcustomerid","AttributeType":"Lookup"},
                      {"LogicalName":"fullname","AttributeType":"String"},
                      {"LogicalName":"statecode","AttributeType":"State"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """);
            throw new InvalidOperationException("Validation must not fetch rows.");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.Equal(6, validation.Code);
            Assert.Contains(diagnostic, validation.Error);
        });

    private const string DateColumns = """
        {"EntitySetName":"accounts","Attributes":[
          {"LogicalName":"name","AttributeType":"String"},
          {"LogicalName":"createdon","AttributeTypeName":{"Value":"DateTimeType"}},
          {"LogicalName":"birthdate","AttributeType":"DateTime"},
          {"LogicalName":"localstart","AttributeType":"DateTime"}]}
        """;
    private const string DateBehaviors = """
        {"value":[
          {"LogicalName":"createdon","DateTimeBehavior":{"Value":"UserLocal"}},
          {"LogicalName":"birthdate","DateTimeBehavior":{"Value":"DateOnly"}},
          {"LogicalName":"localstart","DateTimeBehavior":{"Value":"TimeZoneIndependent"}}]}
        """;

    [Fact]
    public Task TranslatesAndExecutesDateRangesUsingDataverseColumnBehavior()
    {
        const string sql = """
            SELECT TOP 5 name FROM account
            WHERE createdon BETWEEN @startHere AND @endHere
              AND birthdate NOT BETWEEN '2000-02-28' AND @birthday
              AND localstart >= @wallClock
            """;
        int dateMetadataReads = 0;
        XElement? sent = null;
        return WithCliAsync(sql, request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/Attributes/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata", StringComparison.Ordinal))
            {
                var query = Uri.UnescapeDataString(uri.Query);
                Assert.Contains("$select=LogicalName,DateTimeBehavior&$filter=LogicalName eq 'birthdate' or " +
                    "LogicalName eq 'createdon' or LogicalName eq 'localstart'", query, StringComparison.Ordinal);
                dateMetadataReads++;
                return Json(DateBehaviors);
            }
            if (uri.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal)) return Json(DateColumns);
            sent = XElement.Parse(WebUtility.UrlDecode(uri.Query["?fetchXml=".Length..]));
            return Json("""{"value":[{"name":"Fabrikam"}]}""");
        }, async run =>
        {
            string[] args = ["--param", "startHere=2026-03-01T01:00:00+01:00", "--param", "endHere=2026-03-31T23:59:59.125Z",
                "--param", "birthday=2000-02-29", "--param", "wallClock=2026-03-15T08:30:00"];
            var template = await run("validate", []);
            Assert.True(template.Code == 0, template.Error);
            var translation = await run("translate", ["--to", "fetchxml", .. args]);
            Assert.True(translation.Code == 0, translation.Error);
            Assert.Equal(2, dateMetadataReads);
            Assert.Null(sent);
            var expected = XElement.Parse(translation.Output);
            var filter = expected.Element("entity")!.Element("filter")!;
            Assert.Equal(["and", "or"], filter.Elements("filter").Select(group => (string?)group.Attribute("type")));
            Assert.Equal(["ge", "le", "lt", "gt", "ge"], Attributes(filter, "condition", "operator"));
            Assert.Equal(["2026-03-01T00:00:00.0000000Z", "2026-03-31T23:59:59.1250000Z", "2000-02-28", "2000-02-29",
                "2026-03-15T08:30:00.0000000"], Attributes(filter, "condition", "value"));
            var execution = await run("run", args);
            Assert.True(execution.Code == 0, execution.Error);
            Assert.True(XNode.DeepEquals(expected, sent));
            Assert.Equal(3, dateMetadataReads);
        });
    }

    [Theory]
    [InlineData("createdon >= @value", "value=2026-03-01T01:00:00", "explicit offset")]
    [InlineData("birthdate = '2000-02-30'", null, "yyyy-MM-dd")]
    [InlineData("localstart < @value", "value=2026-03-01T01:00:00Z", "without an offset")]
    [InlineData("birthdate = @value OR createdon = @value", null, "incompatible column types")]
    [InlineData("name BETWEEN 'A' AND 'C'", null, "BETWEEN requires a numeric or date and time column")]
    public Task RejectsAmbiguousDateOperandsAndTextRanges(string predicate, string? argument, string diagnostic) =>
        WithCliAsync("SELECT name FROM account WHERE " + predicate, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Attributes/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata", StringComparison.Ordinal))
            {
                Assert.False(predicate.StartsWith("name BETWEEN", StringComparison.Ordinal));
                return Json(DateBehaviors);
            }
            if (path.Contains("EntityDefinitions", StringComparison.Ordinal)) return Json(DateColumns);
            throw new InvalidOperationException("The query must fail before reading rows.");
        }, async run =>
        {
            var validation = await run("validate", argument is null ? [] : ["--param", argument]);
            Assert.Equal(6, validation.Code);
            Assert.Contains(diagnostic, validation.Error);
        });

    [Fact]
    public Task NullChecksDoNotLoadDateBehavior() =>
        WithCliAsync("SELECT name FROM account WHERE createdon IS NOT NULL", request =>
            request.RequestUri!.AbsolutePath.EndsWith("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal)
                ? Json(DateColumns)
                : throw new InvalidOperationException("A DateTime null check only needs table metadata."), async run =>
            {
                var validation = await run("validate", []);
                Assert.True(validation.Code == 0, validation.Error);
            });

    [Fact]
    public async Task LanguageServerCachesDateBehaviorForDiagnostics()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var notifications = Channel.CreateUnbounded<JsonElement>();
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream, (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, _, _) => Task.FromResult(new DataverseTableMetadata(
                [new("createdon", null, "Created On", "", "DateTime", null, null, null, null)], [], [])), token,
            loadDateBehaviors: (_, table, _) =>
            {
                Assert.Equal("account", table);
                Interlocked.Increment(ref loads);
                return Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?> { ["createdon"] = "UserLocal" });
            });
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.AddLocalRpcTarget(new DiagnosticsReceiver(notifications.Writer));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///dates.xsql";
        const string start = "SELECT createdon FROM account WHERE createdon >= ";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, version = 1, text = start + "'2026-03-01T00:00:00'" } });
        await ExpectDateDiagnosticAsync();
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = start + "'2026-03-02T00:00:00'" } } });
        await ExpectDateDiagnosticAsync();
        var hover = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/hover",
            new { textDocument = new { uri }, position = new { line = 0, character = "SELECT cre".Length } }, token);
        var description = hover.GetProperty("contents").GetProperty("value").GetString();
        Assert.Contains("Date/time behavior: User Local", description);
        Assert.Contains("explicit offset", description);
        Assert.Equal(1, Volatile.Read(ref loads));
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        async Task ExpectDateDiagnosticAsync()
        {
            while (true)
            {
                var notification = await notifications.Reader.ReadAsync(token);
                var diagnostics = notification.GetProperty("diagnostics");
                if (diagnostics.GetArrayLength() == 0) continue;
                Assert.Contains("explicit offset", Assert.Single(diagnostics.EnumerateArray()).GetProperty("message").GetString());
                return;
            }
        }
    }

    [Fact]
    public async Task LanguageServerChecksAndCachesDistinctStringLengths()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var notifications = Channel.CreateUnbounded<JsonElement>();
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream, (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, _, _) => Task.FromResult(new DataverseTableMetadata([new("name", null, "Name", "", "String", null, null, null, null)], [], [])),
            token, loadStringLengths: (_, table, _) =>
            {
                Assert.Equal("account", table);
                Interlocked.Increment(ref loads);
                return Task.FromResult<IReadOnlyDictionary<string, int?>>(new Dictionary<string, int?> { ["name"] = 4000 });
            });
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.AddLocalRpcTarget(new DiagnosticsReceiver(notifications.Writer));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///distinct.xsql";
        const string sql = "SELECT DISTINCT name FROM account";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text = sql } });
        await ExpectDiagnosticAsync(1);
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = sql + " ORDER BY name" } } });
        await ExpectDiagnosticAsync(2);
        Assert.Equal(1, Volatile.Read(ref loads));
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        async Task ExpectDiagnosticAsync(int version)
        {
            while (true)
            {
                var notification = await notifications.Reader.ReadAsync(token);
                if (!notification.TryGetProperty("version", out var current) || current.GetInt32() != version) continue;
                var diagnostics = notification.GetProperty("diagnostics");
                if (diagnostics.GetArrayLength() == 0) continue;
                Assert.Contains("exceeds 2000", Assert.Single(diagnostics.EnumerateArray()).GetProperty("message").GetString());
                return;
            }
        }
    }

    [Theory]
    [InlineData(false, "LEFT JOIN", false)]
    [InlineData(true, "LEFT OUTER JOIN", false)]
    [InlineData(false, "LEFT JOIN", true)]
    public Task LeftJoinsPreserveMissingRelatedRowsAndFilterAfterTheJoin(bool onlyUnmatched, string join, bool twoJoins)
    {
        var extraColumn = twoJoins ? ", s.ber_name AS section_name" : "";
        var sql = $"""
            SELECT cat.ber_s_title, q.ber_s_label AS question_label{extraColumn}
            FROM ber_category AS cat
            {join} ber_question AS q ON cat.ber_categoryid = q.ber_lk_category
            """;
        if (twoJoins) sql += "\nLEFT JOIN ber_section AS s ON cat.ber_categoryid = s.ber_lk_category";
        if (onlyUnmatched) sql += "\nWHERE q.ber_questionid IS NULL";
        int requests = 0;
        return WithCliAsync(sql, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='ber_category')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"ber_categories","PrimaryIdAttribute":"ber_categoryid",
                     "Attributes":[{"LogicalName":"ber_s_title","AttributeType":"String"}]}
                    """);
            if (path.Contains("EntityDefinitions(LogicalName='ber_section')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"ber_sections","PrimaryIdAttribute":"ber_sectionid",
                     "Attributes":[{"LogicalName":"ber_name","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"ber_category","ReferencedAttribute":"ber_categoryid",
                      "ReferencingEntity":"ber_section","ReferencingAttribute":"ber_lk_category"}]}
                    """);
            if (path.Contains("EntityDefinitions(LogicalName='ber_question')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"ber_questions","PrimaryIdAttribute":"ber_questionid",
                     "Attributes":[{"LogicalName":"ber_s_label","AttributeType":"String"},
                                   {"LogicalName":"ber_questionid","AttributeType":"Uniqueidentifier"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"ber_category","ReferencedAttribute":"ber_categoryid",
                      "ReferencingEntity":"ber_question","ReferencingAttribute":"ber_lk_category"}]}
                    """);
            requests++;
            Assert.EndsWith("/ber_categories", path);
            AssertShape(XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])));
            return Json(twoJoins
                ? """{"value":[{"ber_s_title":"Category","question_label":"Question"},{"ber_s_title":"Empty category","section_name":"Section"}]}"""
                : onlyUnmatched
                    ? """{"value":[{"ber_s_title":"Empty category"}]}"""
                    : """{"value":[{"ber_s_title":"Category","question_label":"Question"},{"ber_s_title":"Empty category"}]}""");
        }, async run =>
        {
            var translated = await run("translate", ["--to", "fetchxml"]);
            Assert.Equal(0, translated.Code);
            AssertShape(XElement.Parse(translated.Output));
            Assert.Equal(0, requests);
            var executed = await run("run", []);
            Assert.Equal(0, executed.Code);
            Assert.Equal(1, requests);
            using var result = JsonDocument.Parse(executed.Output);
            var rows = result.RootElement;
            Assert.Equal(onlyUnmatched ? 1 : 2, rows.GetArrayLength());
            if (!onlyUnmatched) Assert.Equal("Question", rows[0].GetProperty("question_label").GetString());
            var unmatched = rows[rows.GetArrayLength() - 1];
            Assert.Equal("Empty category", unmatched.GetProperty("ber_s_title").GetString());
            Assert.Equal(JsonValueKind.Null, unmatched.GetProperty("question_label").ValueKind);
            if (twoJoins)
            {
                Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("section_name").ValueKind);
                Assert.Equal("Section", unmatched.GetProperty("section_name").GetString());
            }
        });

        void AssertShape(XElement fetch)
        {
            var entity = fetch.Element("entity")!;
            Assert.Equal("ber_category", (string?)entity.Attribute("name"));
            var links = entity.Elements("link-entity").ToArray();
            Assert.Equal(twoJoins ? 2 : 1, links.Length);
            var link = links[0];
            Assert.Equal("outer", (string?)link.Attribute("link-type"));
            Assert.Equal("ber_lk_category", (string?)link.Attribute("from"));
            Assert.Equal("ber_categoryid", (string?)link.Attribute("to"));
            Assert.Equal("q", (string?)link.Attribute("alias"));
            Assert.Null(link.Element("filter"));
            if (twoJoins)
            {
                Assert.Equal("outer", (string?)links[1].Attribute("link-type"));
                Assert.Equal("s", (string?)links[1].Attribute("alias"));
                Assert.Equal(["ber_categoryid", "ber_questionid", "ber_sectionid"], Attributes(entity, "order", "attribute"));
            }
            if (onlyUnmatched)
            {
                var condition = Assert.Single(entity.Element("filter")!.Elements("condition"));
                Assert.Equal("q", (string?)condition.Attribute("entityname"));
                Assert.Equal("ber_questionid", (string?)condition.Attribute("attribute"));
                Assert.Equal("null", (string?)condition.Attribute("operator"));
            }
            else Assert.Null(entity.Element("filter"));
        }
    }

    [Fact]
    public Task LikePreservesDataversePatternsInTranslationAndExecution()
    {
        const string sql = """
            SELECT TOP 10 a.name FROM account AS a
            WHERE a.name LIKE @pattern OR a.name LIKE N'O''Brien[_]%'
            """;
        const string pattern = "A & <B>[%]_%";
        XElement? sent = null;
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            sent = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Json("""{"value":[{"name":"first"}]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            string[] arguments = ["--param", "pattern=" + pattern];
            var translation = await run("translate", ["--to", "fetchxml", .. arguments]);
            Assert.Equal(0, translation.Code);
            Assert.Null(sent);
            var expected = XElement.Parse(translation.Output);
            Assert.Equal(["like", "like"], Attributes(expected, "condition", "operator"));
            Assert.Equal([pattern, "O'Brien[_]%"], Attributes(expected, "condition", "value"));
            var executed = await run("run", arguments);
            Assert.Equal(0, executed.Code);
            Assert.True(XNode.DeepEquals(expected, sent));
        });
    }

    [Theory]
    [InlineData("statecode LIKE '0%'")]
    [InlineData("statecode LIKE @pattern")]
    [InlineData("statecode NOT LIKE @pattern")]
    public Task RejectsLikeForNonTextColumns(string predicate) =>
        WithCliAsync("SELECT name FROM account WHERE " + predicate,
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")
                ? Json(MetadataJson) : throw new InvalidOperationException("The query must fail before reading rows."), async run =>
            {
                var result = await run("validate", []);
                Assert.Equal(6, result.Code);
                Assert.Contains("LIKE requires a text column", result.Error);
            });

    [Fact]
    public Task NegatedPredicatesBindParametersAndDelegateTheFilter()
    {
        const string sql = """
            SELECT TOP 10 a.name FROM account AS a
            WHERE a.statecode NOT IN (0, @state) AND a.accountid <> @id AND a.name NOT LIKE @pattern
            """;
        const string id = "b7975a5a-d4cf-4bb3-b856-57c4c7528df0";
        XElement? sent = null;
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            sent = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Json("""{"value":[{"name":"Fabrikam"}]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            string[] arguments = ["--param", "state=1", "--param", "id=" + id, "--param", "pattern=A&B%"];
            var translation = await run("translate", ["--to", "fetchxml", .. arguments]);
            Assert.Equal(0, translation.Code);
            Assert.Null(sent);
            var expected = XElement.Parse(translation.Output);
            Assert.Equal(["not-in", "not-null", "ne", "not-null", "not-like", "not-null"], Attributes(expected, "condition", "operator"));
            Assert.Equal(["0", "1"], expected.Descendants("value").Select(value => value.Value));
            Assert.Equal([id, "A&B%"], Attributes(expected, "condition", "value").OfType<string>());
            var execution = await run("run", arguments);
            Assert.Equal(0, execution.Code);
            Assert.Contains("Fabrikam", execution.Output);
            Assert.True(XNode.DeepEquals(expected, sent));
        });
    }

    [Fact]
    public Task UnaryNotUsesTheSameFilterForValidationTranslationAndExecution()
    {
        const string sql = "SELECT TOP 10 a.name FROM account AS a WHERE NOT (a.statecode = @state OR a.name LIKE @pattern)";
        XElement? sent = null;
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            sent = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Json("""{"value":[{"name":"Fabrikam"}]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            string[] arguments = ["--param", "state=0", "--param", "pattern=Test%"];
            Assert.Equal(0, (await run("explain", arguments)).Code);
            var translation = await run("translate", ["--to", "fetchxml", .. arguments]);
            Assert.Equal(0, translation.Code);
            var expected = XElement.Parse(translation.Output);
            Assert.Equal(["ne", "not-null", "not-like", "not-null"], Attributes(expected, "condition", "operator"));
            Assert.Equal(0, (await run("run", arguments)).Code);
            Assert.True(XNode.DeepEquals(expected, sent));
        });
    }

    [Fact]
    public async Task UnaryNotCodePlanPreservesGuardsAndParameterOrder()
    {
        const string sql = "SELECT fullname FROM contact WHERE NOT (statecode = @state OR fullname LIKE @pattern)";
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql),
            (_, _) => Task.FromResult(new DataverseTableMetadata(
                [new("contactid", null, "Contact", "", "Uniqueidentifier", null, null, null, null),
                 new("fullname", null, "Name", "", "String", null, null, null, null),
                 new("statecode", null, "State", "", "State", null, null, null, null)],
                [], [], PrimaryIdAttribute: "contactid", EntitySetName: "contacts")),
            TestContext.Current.CancellationToken);
        Assert.Equal(["ne", "not-null", "not-like", "not-null"],
            Attributes(XElement.Parse(plan.Translation.FetchXml), "condition", "operator"));
        Assert.Equal([0], plan.Parameters.Single(parameter => parameter.Name == "state").Conditions);
        Assert.Equal([2], plan.Parameters.Single(parameter => parameter.Name == "pattern").Conditions);
    }

    [Fact]
    public Task TranslatesAndExecutesGroupedPredicatesWithTypedListParameters()
    {
        const string sql = """
            SELECT TOP 10 a.name FROM account AS a
            WHERE a.statecode IN (0, @state) AND (a.name IN (' ', @name) OR a.name IS NULL)
            """;
        const string name = "O'Brien & <Sons>\r\nLine two";
        XElement? sent = null;
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            sent = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]), LoadOptions.PreserveWhitespace);
            return Json("""{"value":[{"name":"first"},{"name":null}]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            var invalid = await run("run", ["--param", "state=invalid", "--param", "name=" + name]);
            Assert.Equal(6, invalid.Code);
            Assert.Contains("valid State value", invalid.Error);
            Assert.Null(sent);

            string[] arguments = ["--param", "state=1", "--param", "name=" + name];
            var translation = await run("translate", ["--to", "fetchxml", .. arguments]);
            Assert.Equal(0, translation.Code);
            Assert.Null(sent);
            var expected = XElement.Parse(translation.Output, LoadOptions.PreserveWhitespace);
            var root = expected.Descendants("filter").First();
            Assert.Equal("and", (string?)root.Attribute("type"));
            Assert.Equal("or", (string?)root.Element("filter")!.Attribute("type"));
            Assert.Equal(["0", "1", " ", name], root.Descendants("value").Select(value => value.Value));
            Assert.Equal("null", (string?)root.Descendants("condition").Last().Attribute("operator"));

            var executed = await run("run", arguments);
            Assert.Equal(0, executed.Code);
            Assert.True(XNode.DeepEquals(expected, sent));
            using var rows = JsonDocument.Parse(executed.Output);
            Assert.Equal(JsonValueKind.Null, rows.RootElement[1].GetProperty("name").ValueKind);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LanguageServerIncludesTablesAndColumnsBeyondTheFirstTwoHundredMatches(bool compact)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var tableNames = Enumerable.Range(0, 205).Select(index => new DataverseTableSuggestion($"ca{index:D3}")).Append(new("contact", "Contact", "Standard")).ToArray();
        var columns = Enumerable.Range(0, 205).Select(index => Column($"gfield{index:D3}"))
            .Concat([Column("firstname"), Column("lastname")]).ToArray();
        int detailLoads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(tableNames),
            (_, table, _) =>
            {
                Assert.Equal("contact", table);
                Interlocked.Increment(ref detailLoads);
                return Task.FromResult(new DataverseTableMetadata(columns, [new(DataverseRelationshipKind.OneToMany,
                    "contact_children", "contact", "contactid", "ca204", "parentid", null)], [], EntitySetName: "contacts"));
            }, token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new
        {
            capabilities = new { textDocument = new { completion = new
            {
                completionList = new { itemDefaults = compact ? new[] { "editRange" } : [] }
            } } }
        }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///contacts.xsql";
        const string text = "SELECT TOP 10 a.firstname, a.lastname\r\nFROM contact AS a\r\nWHERE a.firstname IS NOT NULL";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text } });

        var tables = await CompleteAsync(1, "FROM ".Length);
        Assert.Equal(206, tables.Length);
        Assert.Contains("contact", tables);
        Assert.Contains("contact", await CompleteAsync(1, "FROM c".Length));
        var columnNames = await CompleteAsync(0, "SELECT TOP 10 a.firstname, a.".Length);
        Assert.Equal(206, columnNames.Length);
        Assert.DoesNotContain("firstname", columnNames);
        Assert.Contains("lastname", columnNames);
        Assert.Equal(["lastname"], await CompleteAsync(0, "SELECT TOP 10 a.firstname, a.la".Length));
        var whereColumns = await CompleteAsync(2, "WHERE a.".Length);
        Assert.Equal(207, whereColumns.Length);
        Assert.Contains("firstname", whereColumns);

        await client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = "SELECT a.STNA\nFROM contact AS a" } }
        });
        Assert.Equal(["firstname", "lastname"], await CompleteAsync(0, "SELECT a.STNA".Length));
        await client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 3 },
            contentChanges = new[] { new { text = "SELECT *\nFROM TACT" } }
        });
        Assert.Equal(["contact"], await CompleteAsync(1, "FROM TACT".Length));

        const string join = "JOIN ca";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 4 },
            contentChanges = new[] { new { text = "SELECT firstname\nFROM contact AS a\n" + join } }
        });
        var joinItems = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 2, character = join.Length } }, token);
        var related = joinItems.EnumerateArray().First();
        Assert.Equal("ca204", related.GetProperty("label").GetString());
        Assert.Contains("[ca204].[parentid] = [a].[contactid]", related.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Equal("[a].", Assert.Single(related.GetProperty("additionalTextEdits").EnumerateArray()).GetProperty("newText").GetString());
        Assert.Equal(1, Volatile.Read(ref detailLoads));

        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        async Task<string[]> CompleteAsync(int line, int character)
        {
            var items = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
                new { textDocument = new { uri }, position = new { line, character } }, token);
            if (compact)
            {
                Assert.False(items.GetProperty("isIncomplete").GetBoolean());
                var range = items.GetProperty("itemDefaults").GetProperty("editRange");
                Assert.Equal(line, range.GetProperty("start").GetProperty("line").GetInt32());
                Assert.True(range.GetProperty("end").GetProperty("character").GetInt32() >= character);
                items = items.GetProperty("items");
                Assert.All(items.EnumerateArray(), item => Assert.False(item.TryGetProperty("textEdit", out _)));
            }
            if (line == 1)
            {
                var contact = Assert.Single(items.EnumerateArray(), item => item.GetProperty("label").GetString() == "contact");
                Assert.Equal("standardTable", contact.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());
                Assert.Contains("Contact", contact.GetProperty("detail").GetString());
            }
            return items.EnumerateArray().Select(item => item.GetProperty("label").GetString()!).ToArray();
        }

        static DataverseColumnMetadata Column(string name) => new(name, null, name, "", "String", null, null, null, null);
    }

    [Theory]
    [InlineData("statecode", "State")]
    [InlineData("statuscode", "Status")]
    [InlineData("customchoice", "Picklist")]
    public async Task LanguageServerSuppliesCachedChoiceValuesAndTypedColumnDetails(string logicalName, string attributeType)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(new[] { new DataverseTableSuggestion("account") }),
            (_, _, _) => Task.FromResult(new DataverseTableMetadata([
                new("name", null, "Account Name", "The primary name.", "String", null, null, null, null),
                new(logicalName, null, "Choice", "Choice values.", attributeType + "Type", null, null, null, null)
            ], [], [], EntitySetName: "accounts")), token, async (_, column, type, ct) =>
            {
                Assert.Equal(new DataverseChoiceColumn("account", logicalName), column);
                Assert.Equal(attributeType + "AttributeMetadata", type);
                Interlocked.Increment(ref loads);
                using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""
                    {"OptionSet":{"Options":[{"Value":0,"Label":{"UserLocalizedLabel":{"Label":"Active"}}},
                                               {"Value":1,"Label":{"UserLocalizedLabel":{"Label":"Inactive"}}}]}}
                    """));
                return await DataverseChoiceOptions.ReadAsync(json, ct);
            });
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///choices.xsql";
        string text = $"SELECT name FROM account WHERE {logicalName} = Ac";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text } });
        var name = Assert.Single((await CompleteAsync("SELECT na".Length)).EnumerateArray());
        Assert.Equal("text", name.GetProperty("data").GetProperty("xrmtoolsSymbol").GetString());
        Assert.Contains("Account Name", name.GetProperty("detail").GetString());
        Assert.Equal(0, Volatile.Read(ref loads));
        for (int i = 0; i < 2; i++)
        {
            var value = Assert.Single((await CompleteAsync(text.Length)).EnumerateArray());
            Assert.Equal("Active", value.GetProperty("label").GetString());
            Assert.Equal("0", value.GetProperty("textEdit").GetProperty("newText").GetString());
        }
        string listPrefix = $"SELECT name FROM account WHERE (name IS NULL OR {logicalName} IN (1, Ac";
        await client.NotifyWithParameterObjectAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = listPrefix + "))" } }
        });
        var listValue = Assert.Single((await CompleteAsync(listPrefix.Length)).EnumerateArray());
        Assert.Equal("Active", listValue.GetProperty("label").GetString());
        Assert.Equal("0", listValue.GetProperty("textEdit").GetProperty("newText").GetString());
        Assert.Equal(1, Volatile.Read(ref loads));
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public void ExplorerRelatedTableDropOffersEachDirectRelationship()
    {
        const string text = "SELECT name FROM account";
        var request = new SqlDropRequest(text, text.Length - 1, "contact", null, "fullname", null, null, null, "\n");
        var query = SqlExplorerDrop.FindRelationshipTarget(request);
        Assert.NotNull(query);
        var metadata = new DataverseTableMetadata([], [
            new(DataverseRelationshipKind.OneToMany, "account_contacts", "account", "accountid", "contact", "parentcustomerid", null),
            new(DataverseRelationshipKind.ManyToOne, "account_primary_contact", "contact", "contactid", "account", "primarycontactid", null),
            new(DataverseRelationshipKind.ManyToMany, "account_contact", "account", null, "contact", null, "account_contact")], []);
        var choices = SqlExplorerDrop.PlanRelationships(request, query, metadata);
        Assert.Collection(choices,
            choice => Assert.Contains("[contact].[parentcustomerid] = [account].[accountid]", choice.Edit.Text),
            choice => Assert.Contains("[contact].[contactid] = [account].[primarycontactid]", choice.Edit.Text));
        Assert.Null(SqlExplorerDrop.FindRelationshipTarget(request with { Offset = 1 }));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void TypedJoinRanksRelatedTablesAndOffersDistinctJoinPredicates(bool ambiguous, int expected)
    {
        const string text = "SELECT name FROM account AS a LEFT OUTER JOIN  WHERE statecode = 0";
        int caret = text.IndexOf(" WHERE", StringComparison.Ordinal);
        var target = DataverseSqlCompiler.FindTableCompletion(text[..caret]);
        Assert.NotNull(target);
        Assert.Equal(text.IndexOf("LEFT", StringComparison.Ordinal), target.Value.JoinOffset);
        var completion = SqlJoinCompletion.Find(text, caret, target.Value.JoinOffset!.Value);
        Assert.NotNull(completion);
        DataverseRelationshipMetadata[] relations = [new(DataverseRelationshipKind.OneToMany, "account_contacts", "account", "accountid",
            "contact", "parentcustomerid", null)];
        if (ambiguous)
            relations = [.. relations, new(DataverseRelationshipKind.ManyToOne, "account_primary_contact", "contact", "contactid",
                "account", "primarycontactid", null)];
        var items = completion.Complete(text, caret, target.Value.Start, [new("aardvark", 7, null, new("table")),
            new("contact", 7, null, new("table"))], [completion.Query.SourceAt(0)],
            [new DataverseTableMetadata([], relations, [])], TestContext.Current.CancellationToken);

        Assert.Equal(expected + 1, items.Length);
        Assert.Equal("aardvark", items[^1].Label);
        Assert.All(items[..expected], item =>
        {
            Assert.Equal("contact", item.FilterText);
            Assert.Contains(" ON ", item.TextEdit.NewText);
            var edits = item.AdditionalTextEdits!.Append(item.TextEdit).OrderByDescending(edit => edit.Range.Start.Character);
            var completed = text;
            foreach (var edit in edits)
            {
                var start = edit.Range.Start.Character;
                completed = completed.Remove(start, edit.Range.End.Character - start).Insert(start, edit.NewText);
            }
            var query = DataverseSqlCompiler.Parse(completed);
            DataverseSqlCompiler.ValidateQualifiers(query);
            Assert.True(Assert.Single(query.Joins).IsLeft);
            Assert.Equal("a", query.Predicates[0].Column.Qualifier?.Text);
        });
        Assert.Contains(items, item => item.TextEdit.NewText.Contains("[contact].[parentcustomerid] = [a].[accountid]", StringComparison.Ordinal));
        if (ambiguous)
            Assert.Contains(items, item => item.TextEdit.NewText.Contains("[contact].[contactid] = [a].[primarycontactid]", StringComparison.Ordinal));
        Assert.Null(SqlJoinCompletion.Find("SELECT name FROM account JOIN co ON ", "SELECT name FROM account JOIN co".Length,
            "SELECT name FROM account ".Length));
    }

    [Fact]
    public void FormattingPreservesLiteralsAndCommentsAndIsIdempotent()
    {
        const string source = "select name from account -- keep me\r\nwhere name = 'from and where' and statecode = 0 order by name";
        var options = new XrmTools.Cli.FetchXml.FetchXmlLanguageServer.FormattingOptions(2, true);
        var formatted = SqlFormatting.Format(source, options);
        Assert.Equal("SELECT name\r\nFROM account -- keep me\r\nWHERE name = 'from and where'\r\n  AND statecode = 0\r\nORDER BY name", formatted);
        Assert.Equal(formatted, SqlFormatting.Format(formatted, options));
        Assert.Equal(DataverseSqlCompiler.Compile(source).FetchXml, DataverseSqlCompiler.Compile(formatted).FetchXml);
        Assert.Contains(SqlFormatting.Fold(formatted), fold => fold.StartLine == 2 && fold.EndLine == 3);
    }

    [Fact]
    public void ExplorerDropCanStartAQueryAndQualifiesColumnsWhenAddingADirectJoin()
    {
        var empty = SqlExplorerDrop.Plan(new("", 0, "account", null, "name", null, null, null, "\r\n"));
        Assert.Equal("SELECT [name]\r\nFROM [account]\r\n", empty?.Text);
        const string query = "SELECT name FROM account WHERE statecode = 0 ORDER BY name";
        var joined = SqlExplorerDrop.Plan(new(query, 0, "account", null, null, "contact", "parentcustomerid", "accountid", "\n"));
        Assert.NotNull(joined);
        Assert.Contains("INNER JOIN [contact] AS [contact] ON [contact].[parentcustomerid] = [account].[accountid]", joined.Text);
        var analyzed = DataverseSqlCompiler.Analyze(joined.Text);
        Assert.NotNull(analyzed.Query);
        Assert.Equal("account", analyzed.Query.Columns[0].Column.Qualifier?.Text);
        Assert.Equal("account", analyzed.Query.Predicates[0].Column.Qualifier?.Text);
        Assert.Equal("account", analyzed.Query.Sort[0].Column.Qualifier?.Text);

        var dotted = joined.Text.Replace("[account].[name]", "[account].name", StringComparison.Ordinal);
        var point = dotted.IndexOf(".name", StringComparison.Ordinal) + 1;
        Assert.Equal(new SqlDropEdit(point + 4, 0, ", [account].[accountnumber]"),
            SqlExplorerDrop.Plan(new(dotted, point, "account", "accountnumber", null, null, null, null, "\n")));
        Assert.Equal(new SqlDropEdit(point + 4, 0, ", [contact].[fullname]"),
            SqlExplorerDrop.Plan(new(dotted, point, "contact", "fullname", null, null, null, null, "\n")));
        Assert.Null(SqlExplorerDrop.Plan(new(dotted, point, "lead", "fullname", null, null, null, null, "\n")));
        var nested = SqlExplorerDrop.Plan(new(joined.Text, 0, "contact", null, null, "task", "regardingobjectid", "contactid", "\n"));
        Assert.NotNull(nested);
        var extendedSql = joined.Text.Insert(nested.Start, nested.Text);
        var nestedJoin = DataverseSqlCompiler.Parse(extendedSql).Joins[1];
        Assert.Equal(1, nestedJoin.ParentIndex);
        Assert.Contains("INNER JOIN [task] AS [task] ON [task].[regardingobjectid] = [contact].[contactid] WHERE", extendedSql);

        var optional = joined.Text.Replace("INNER JOIN", "LEFT JOIN", StringComparison.Ordinal);
        Assert.Null(SqlExplorerDrop.Plan(new(optional, 0, "contact", null, null, "task", "regardingobjectid", "contactid", "\n")));
        var sibling = SqlExplorerDrop.Plan(new(optional, 0, "account", null, null, "task", "regardingobjectid", "accountid", "\n"));
        Assert.NotNull(sibling);
        var siblings = DataverseSqlCompiler.Parse(optional.Insert(sibling.Start, sibling.Text)).Joins;
        Assert.True(siblings[0].IsLeft);
        Assert.False(siblings[1].IsLeft);
        Assert.Equal(0, siblings[1].ParentIndex);

        const string wildcard = "SELECT TOP 10 * FROM account";
        Assert.Equal(new SqlDropEdit(wildcard.IndexOf('*'), 1, "[name]"),
            SqlExplorerDrop.Plan(new(wildcard, wildcard.Length, "account", "name", null, null, null, null, "\n")));
        const string incomplete = "SELECT name,  FROM account";
        Assert.Equal(new SqlDropEdit("SELECT name, ".Length, 0, "[accountnumber]"),
            SqlExplorerDrop.Plan(new(incomplete, "SELECT name, ".Length, "account", "accountnumber", null, null, null, null, "\n")));
    }

    [Fact]
    public async Task LanguageServerAppliesExplorerDropsToExistingSql()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => throw new InvalidOperationException("Explicit drops do not need a catalog."),
            (_, _, _) => throw new InvalidOperationException("Explicit drops do not need a metadata lookup."), timeout.Token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, timeout.Token);

        const string source = "SELECT a.name\r\nFROM [account] AS [a]\r\nWHERE a.statecode = 0";
        const string projection = "SELECT a.name, [a].[accountnumber]";
        var withColumn = await DropAsync(source, "account", column: "accountnumber");
        Assert.StartsWith(projection + "\r\n", withColumn);

        var joined = await DropAsync(withColumn, "contact", linked: "account", from: "accountid", to: "parentcustomerid");
        Assert.Contains("\r\nINNER JOIN [contact] AS [contact] ON [contact].[parentcustomerid] = [a].[accountid]\r\n", joined);
        var withLinkedColumn = await DropAsync(joined, "contact", column: "fullname");
        Assert.StartsWith(projection + ", [contact].[fullname]\r\n", withLinkedColumn);
        Assert.NotNull(DataverseSqlCompiler.Analyze(withLinkedColumn).Query);

        var blank = await DropAsync("  ", "account", linked: "contact", from: "parentcustomerid", to: "accountid");
        Assert.Single(DataverseSqlCompiler.Analyze(blank).Query!.Joins);
        await client.InvokeWithCancellationAsync("shutdown", [], timeout.Token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(timeout.Token);

        async Task<string> DropAsync(string text, string table, string? column = null, string? linked = null,
            string? from = null, string? to = null)
        {
            var response = await client.InvokeWithParameterObjectAsync<JsonElement>("xrmtools/sql/explorerDrop",
                new { text, offset = text.Length, table, column, primaryColumn = (string?)null, linkedTable = linked, from, to, newLine = "\r\n" }, timeout.Token);
            Assert.True(response.TryGetProperty("edit", out var edit), response.ToString());
            int start = edit.GetProperty("start").GetInt32();
            return text.Remove(start, edit.GetProperty("length").GetInt32()).Insert(start, edit.GetProperty("text").GetString()!);
        }
    }

    private const string Sample = """
        SELECT TOP 10 a.accountid, a.name
        FROM account AS a
        WHERE a.statecode = 0
        ORDER BY a.name, a.accountid
        """;
    private const string MetadataJson = """
        {"EntitySetName":"accounts","PrimaryIdAttribute":"accountid","Attributes":[
          {"LogicalName":"accountid","AttributeType":"Uniqueidentifier"},
          {"LogicalName":"name","AttributeType":"String"},
          {"LogicalName":"statecode","AttributeType":"State"},
          {"LogicalName":"revenue","AttributeType":"Money"}
        ]}
        """;

    [Fact]
    public async Task CliExplainsTranslatesAndExecutesTheSameDelegatedQuery()
    {
        var metadataRequests = 0;
        var queries = new List<string>();
        await WithCliAsync(Sample, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions"))
            {
                metadataRequests++;
                return Json(MetadataJson);
            }
            Assert.EndsWith("/accounts", request.RequestUri.AbsolutePath);
            queries.Add(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Json("""{"value":[{"accountid":"dd234ca1-a755-4e31-b57d-418aa8431534","statecode":0}]}""");
        }, async run =>
        {
            var explain = await run("explain", ["--format", "json"]);
            Assert.Equal(0, explain.Code);
            using var plan = JsonDocument.Parse(explain.Output);
            Assert.Equal(1, plan.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Uniqueidentifier", plan.RootElement.GetProperty("columns")[0].GetProperty("type").GetString());
            Assert.Empty(queries);
            var translate = await run("translate", ["--to", "fetchxml"]);
            Assert.Equal(0, translate.Code);
            Assert.Empty(queries);
            var translation = XElement.Parse(translate.Output);
            Assert.Equal("10", (string?)translation.Attribute("top"));
            Assert.Equal(["accountid", "name"], Attributes(translation, "attribute", "name"));
            Assert.Equal(["name", "accountid"], Attributes(translation, "order", "attribute"));
            var condition = Assert.Single(translation.Descendants("condition"));
            Assert.Equal("statecode", (string?)condition.Attribute("attribute"));
            Assert.Equal("0", (string?)condition.Attribute("value"));

            var execute = await run("run", []);
            Assert.Equal(0, execute.Code);
            Assert.Empty(execute.Error);
            Assert.True(XNode.DeepEquals(translation, XElement.Parse(Assert.Single(queries))));
            using var rows = JsonDocument.Parse(execute.Output);
            var row = Assert.Single(rows.RootElement.EnumerateArray());
            Assert.Equal(["accountid", "name"], row.EnumerateObject().Select(property => property.Name));
            Assert.Equal(Guid.Parse("dd234ca1-a755-4e31-b57d-418aa8431534"), row.GetProperty("accountid").GetGuid());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("name").ValueKind);
            Assert.Equal(3, metadataRequests);
        });
    }

    [Theory]
    [InlineData("SELECT x.name FROM account AS a", "Unknown table qualifier", 0)]
    [InlineData("SELECT name FROM account; UPDATE account SET name = 'x'", "supported SELECT subset", 0)]
    [InlineData("SELECT nope FROM account", "Unknown column", 1)]
    [InlineData("SELECT name FROM account WHERE statecode = 'active'", "comparison", 1)]
    public Task RejectedBeforeBusinessRowsAreRequested(string query, string diagnostic, int expectedRequests)
    {
        var metadataRequests = 0;
        return WithCliAsync(query, request =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            metadataRequests++;
            return Json(MetadataJson);
        }, async run =>
        {
            var result = await run("run", []);
            // Rejections that needed no metadata are syntax errors; the rest are validation failures.
            Assert.Equal(expectedRequests == 0 ? 2 : 6, result.Code);
            Assert.Contains(diagnostic, result.Error);
            Assert.Empty(result.Output);
            Assert.Equal(expectedRequests, metadataRequests);
        });
    }

    [Fact]
    public Task ResultsPreserveDecimalPrecision()
        => WithCliAsync("SELECT TOP 1 revenue FROM account",
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions") ? Json(MetadataJson)
                : Json("""{"value":[{"revenue":999999999999999.123456}]}"""),
            async run =>
            {
                var result = await run("run", []);
                Assert.Equal(0, result.Code);
                using var rows = JsonDocument.Parse(result.Output);
                Assert.Equal(999999999999999.123456m, rows.RootElement[0].GetProperty("revenue").GetDecimal());
            });

    [Fact]
    public Task HavingFiltersAfterAggregationAndContinuesPastAnEmptyResultPage()
    {
        const string query = """
            SELECT address1_city AS city, COUNT(*) AS contacts, COUNT(DISTINCT lastname) AS surnames
            FROM contact GROUP BY address1_city
            HAVING COUNT(DISTINCT lastname) >= @minimum AND contacts >= @floor
                OR (surnames IS NULL AND contacts >= @exception)
            ORDER BY city
            """;
        const string metadata = """
            {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
             "Attributes":[{"LogicalName":"address1_city","AttributeType":"String"},{"LogicalName":"lastname","AttributeType":"String"}]}
            """;
        const string cookie = "<cookie page='1' />";
        int pages = 0;
        return WithCliAsync(query, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(metadata);
            pages++;
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Empty(fetch.Descendants("condition"));
            Assert.Equal(pages, (int?)fetch.Attribute("page"));
            Assert.Equal(pages == 1 ? null : cookie, (string?)fetch.Attribute("paging-cookie"));
            return pages == 1
                ? Json("""{"value":[{"city":"Bruges","contacts":3,"surnames":1},{"city":"Ghent","contacts":2}],"@Microsoft.Dynamics.CRM.morerecords":true,"@Microsoft.Dynamics.CRM.fetchxmlpagingcookie":"<cookie page='1' />"}""")
                : Json("""{"value":[{"city":"Leuven","contacts":2,"surnames":2},{"city":"Namur","contacts":4},{"city":"Ypres","contacts":1,"surnames":2}]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            string[] parameters = ["--param", "minimum=2", "--param", "floor=2", "--param", "exception=4"];
            var translation = await run("translate", ["--to", "fetchxml", .. parameters]);
            Assert.Equal(2, translation.Code);
            Assert.Empty(translation.Output);
            Assert.Contains("Use sql explain", translation.Error);
            var explain = await run("explain", parameters);
            Assert.True(explain.Code == 0, explain.Error);
            using var plan = JsonDocument.Parse(explain.Output);
            var operation = plan.RootElement.GetProperty("operators")[1];
            Assert.Equal("Having", operation.GetProperty("kind").GetString());
            Assert.Equal("client", operation.GetProperty("location").GetString());
            var filter = operation.GetProperty("having");
            Assert.Equal("or", filter.GetProperty("operator").GetString());
            Assert.All(filter.GetProperty("terms").EnumerateArray(), group => Assert.Equal("and", group.GetProperty("operator").GetString()));
            Assert.Equal("surnames", filter.GetProperty("terms")[0].GetProperty("terms")[0].GetProperty("alias").GetString());
            Assert.Equal(0, pages);

            var result = await run("run", parameters);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(["Leuven", "Namur"], rows.RootElement.EnumerateArray().Select(row => row.GetProperty("city").GetString()));
            Assert.Equal(2, pages);
        });
    }

    [Fact]
    public async Task ResultsPagerKeepsNextPageWhenHavingExcludesEveryRow()
    {
        var token = TestContext.Current.CancellationToken;
        var run = new XrmTools.FetchXml.FetchXmlRun("<fetch><entity name='account' /></fetch>", 1,
            (xml, _) =>
            {
                var first = (int?)XElement.Parse(xml).Attribute("page") == 1;
                var rows = Newtonsoft.Json.Linq.JArray.Parse(first ? """[{"total":1}]""" : """[{"total":null}]""");
                return Task.FromResult(new XrmTools.FetchXml.FetchXmlQueryPage(rows, first, first ? "<cookie page='1' />" : null));
            }, having: new("total", "null", null));
        var firstPage = await run.ReadAsync(1, token);
        Assert.Empty(firstPage.Rows.Rows);
        run.Show(1, firstPage);
        Assert.True(run.HasNext);
        var secondPage = await run.ReadAsync(2, token);
        Assert.Single(secondPage.Rows.Rows);
        run.Show(2, secondPage);
        Assert.False(run.HasNext);
        Assert.True(run.HasPrevious);
    }

    [Fact]
    public Task UnboundedQueryStreamsPagesInOrder()
    {
        var pages = new List<string?>();
        return WithCliAsync("SELECT name FROM account ORDER BY name", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            pages.Add((string?)fetch.Attribute("page"));
            return pages.Count == 1
                ? Json("""{"value":[{"name":"first"}],"@Microsoft.Dynamics.CRM.morerecords":true}""")
                : Json("""{"value":[{"name":"second"}],"@Microsoft.Dynamics.CRM.morerecords":false}""");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.Equal(0, result.Code);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(["first", "second"], rows.RootElement.EnumerateArray().Select(row => row.GetProperty("name").GetString()));
            Assert.Equal(["1", "2"], pages);
        });
    }

    [Theory]
    [InlineData("JOIN", "c.fullname")]
    [InlineData("JOIN", "CONTACT_NAME")]
    [InlineData("LEFT JOIN", "c.fullname")]
    [InlineData("LEFT JOIN", "contact_name")]
    public Task DistinctJoinUsesOnlyProjectedColumnsForPaging(string join, string order)
    {
        var sql = $"""
            SELECT DISTINCT a.name, c.fullname AS contact_name
            FROM account AS a {join} contact AS c ON c.parentcustomerid = a.accountid
            ORDER BY {order} DESC
            """;
        int pages = 0;
        return WithCliAsync(sql, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Attributes/Microsoft.Dynamics.CRM.StringAttributeMetadata", StringComparison.Ordinal))
                return Json(path.Contains("'account'") ? """{"value":[{"LogicalName":"name","MaxLength":2000}]}"""
                    : """{"value":[{"LogicalName":"fullname","MaxLength":100}]}""");
            if (path.Contains("EntityDefinitions(LogicalName='account')")) return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')")) return Json("""
                {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                 "Attributes":[{"LogicalName":"fullname","AttributeType":"String"}],
                 "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                   "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                """);
            Assert.EndsWith("/accounts", path);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            AssertPlan(fetch);
            Assert.Equal((++pages).ToString(), (string?)fetch.Attribute("page"));
            return pages == 1
                ? Json("""{"value":[{"name":"Fabrikam","contact_name":"Alice"}],"@Microsoft.Dynamics.CRM.morerecords":true}""")
                : Json("""{"value":[{"name":"Contoso","contact_name":null}],"@Microsoft.Dynamics.CRM.morerecords":false}""");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.True(validation.Code == 0, validation.Error);
            var translation = await run("translate", ["--to", "fetchxml"]);
            Assert.True(translation.Code == 0, translation.Error);
            AssertPlan(XElement.Parse(translation.Output));
            var explanation = await run("explain", []);
            Assert.True(explanation.Code == 0, explanation.Error);
            Assert.Contains("distinct", explanation.Output);
            Assert.Equal(0, pages);
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(2, rows.RootElement.GetArrayLength());
            Assert.Equal("Alice", rows.RootElement[0].GetProperty("contact_name").GetString());
            Assert.Equal(JsonValueKind.Null, rows.RootElement[1].GetProperty("contact_name").ValueKind);
            Assert.Equal(2, pages);
        });

        void AssertPlan(XElement fetch)
        {
            Assert.Equal("true", (string?)fetch.Attribute("distinct"));
            Assert.Equal(new string?[] { "fullname", "name" }, (IEnumerable<string?>)Attributes(fetch, "order", "attribute"));
            Assert.Equal(new string?[] { "true", "false" }, (IEnumerable<string?>)Attributes(fetch, "order", "descending"));
            Assert.Equal(new string?[] { "name", "fullname" }, (IEnumerable<string?>)Attributes(fetch, "attribute", "name"));
            Assert.Equal("account", (string?)fetch.Element("entity")!.Attribute("name"));
        }
    }

    [Theory]
    [InlineData(2001, "exceeds 2000")]
    [InlineData(null, "length metadata is unavailable")]
    public Task DistinctRejectsLongOrUnknownStringLengthsBeforeReadingRows(int? maxLength, string diagnostic) =>
        WithCliAsync("SELECT DISTINCT name FROM account", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Attributes/Microsoft.Dynamics.CRM.StringAttributeMetadata", StringComparison.Ordinal))
                return Json(JsonSerializer.Serialize(new { value = new[] { new { LogicalName = "name", MaxLength = maxLength } } }));
            if (path.Contains("EntityDefinitions")) return Json(MetadataJson);
            throw new InvalidOperationException("The query must fail before reading rows.");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.Equal(6, result.Code);
            Assert.Contains(diagnostic, result.Error);
        });

    [Fact]
    public Task DistinctJoinCanProjectOnlyTheRootColumn() =>
        WithCliAsync("SELECT DISTINCT a.name FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Attributes/Microsoft.Dynamics.CRM.StringAttributeMetadata", StringComparison.Ordinal))
                return Json("""{"value":[{"LogicalName":"name","MaxLength":100}]}""");
            if (path.Contains("EntityDefinitions(LogicalName='account')")) return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')")) return Json("""
                {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid","Attributes":[],
                 "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                   "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                """);
            throw new InvalidOperationException("Translation must not read rows.");
        }, async run =>
        {
            var result = await run("translate", ["--to", "fetchxml"]);
            Assert.True(result.Code == 0, result.Error);
            var fetch = XElement.Parse(result.Output);
            Assert.Equal("true", (string?)fetch.Attribute("distinct"));
            Assert.Equal("name", (string?)Assert.Single(fetch.Descendants("attribute")).Attribute("name"));
            Assert.Equal("name", (string?)Assert.Single(fetch.Descendants("order")).Attribute("attribute"));
            Assert.Empty(Assert.Single(fetch.Descendants("link-entity")).Elements("attribute"));
        });

    [Fact]
    public Task DistinctRejectsMemoBeforeReadingRows() =>
        WithCliAsync("SELECT DISTINCT description FROM account", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json("""
                {"EntitySetName":"accounts","Attributes":[{"LogicalName":"description","AttributeType":"Memo"}]}
                """);
            throw new InvalidOperationException("The query must fail before reading rows.");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.Equal(6, result.Code);
            Assert.Contains("does not support Memo", result.Error);
        });

    [Theory]
    [InlineData("SELECT DISTINCT statecode FROM account ORDER BY revenue", "must reference a SELECT column")]
    [InlineData("SELECT DISTINCT COUNT(*) AS total FROM account", "does not support GROUP BY or aggregate")]
    public Task DistinctRejectsUnsupportedShapesBeforeReadingRows(string sql, string diagnostic) =>
        WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            throw new InvalidOperationException("The query must fail before reading rows.");
        }, async run =>
        {
            var result = await run("run", []);
            Assert.Equal(6, result.Code);
            Assert.Contains(diagnostic, result.Error);
        });

    [Fact]
    public Task DistinctTopPreservesExplicitPrimaryKeyWithoutAutomaticOrdering() =>
        WithCliAsync("SELECT DISTINCT TOP 10 accountid, statecode FROM account", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            throw new InvalidOperationException("Translation must not read rows.");
        }, async run =>
        {
            var result = await run("translate", ["--to", "fetchxml"]);
            Assert.True(result.Code == 0, result.Error);
            var fetch = XElement.Parse(result.Output);
            Assert.Equal("true", (string?)fetch.Attribute("distinct"));
            Assert.Equal("10", (string?)fetch.Attribute("top"));
            Assert.Equal(new string?[] { "accountid", "statecode" }, (IEnumerable<string?>)Attributes(fetch, "attribute", "name"));
            Assert.Empty(fetch.Descendants("order"));
        });

    [Fact]
    public async Task DistinctGeneratedPlanPreservesRootAndProjectedOrdering()
    {
        const string sql = """
            SELECT DISTINCT c.fullname, t.subject
            FROM contact AS c JOIN task AS t ON t.regardingobjectid = c.contactid
            """;
        var plan = await SqlQueryService.PrepareCodeAsync(sql, DataverseSqlCompiler.Parse(sql), LoadExistenceMetadata,
            TestContext.Current.CancellationToken, loadStringLengths: (table, _) =>
                Task.FromResult<IReadOnlyDictionary<string, int?>>(table == "contact"
                    ? new Dictionary<string, int?> { ["fullname"] = 100 }
                    : new Dictionary<string, int?> { ["subject"] = 200 }));
        var fetch = XElement.Parse(plan.Translation.FetchXml);
        Assert.Equal("contact", (string?)fetch.Element("entity")!.Attribute("name"));
        Assert.Equal("true", (string?)fetch.Attribute("distinct"));
        Assert.Equal(new string?[] { "fullname", "subject" }, (IEnumerable<string?>)Attributes(fetch, "order", "attribute"));
        Assert.Equal(new string?[] { "fullname", "subject" }, (IEnumerable<string?>)Attributes(fetch, "attribute", "name"));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, "<cookie pagenumber='2' pagingcookie='' istracking='False' />")]
    [InlineData(false, "<cookie pagenumber='2' istracking='False' />")]
    public Task UnboundedJoinAddsUniqueTieBreakersAndPagesWithOrWithoutACookie(bool withCookie, string? emptyWrapper)
    {
        var sort = withCookie ? "a.name" : "c.fullname, a.name";
        var page = 0;
        const string cookie = "<cookie page='1' />";
        return WithCliAsync($"SELECT a.name, c.fullname FROM account AS a JOIN contact AS c ON c.parentcustomerid = a.accountid ORDER BY {sort}",
            request =>
            {
                string path = request.RequestUri!.AbsolutePath;
                if (path.Contains("EntityDefinitions(LogicalName='account')")) return Json(MetadataJson);
                if (path.Contains("EntityDefinitions(LogicalName='contact')")) return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                      "Attributes":[{"LogicalName":"fullname","AttributeType":"String"}],
                      "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                 "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """);
                var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
                Assert.Null(fetch.Attribute("top"));
                Assert.Equal((++page).ToString(), (string?)fetch.Attribute("page"));
                Assert.Equal(withCookie ? ["name", "accountid", "contactid"] : new[] { "fullname", "name", "accountid", "contactid" },
                    Attributes(fetch, "order", "attribute"));
                Assert.Equal("c", (string?)fetch.Descendants("order").Last().Attribute("entityname"));
                Assert.Equal(page == 2 && withCookie ? cookie : null, (string?)fetch.Attribute("paging-cookie"));
                return Json(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["value"] = new[] { new { name = "Contoso", c_x002e_fullname = page == 1 ? "Jane Doe" : "John Doe" } },
                    ["@Microsoft.Dynamics.CRM.morerecords"] = page == 1,
                    ["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] = page == 1 && withCookie ? cookie : emptyWrapper
                }));
            }, async run =>
            {
                var result = await run("run", []);
                Assert.Equal(0, result.Code);
                using var rows = JsonDocument.Parse(result.Output);
                Assert.Equal(["Jane Doe", "John Doe"], rows.RootElement.EnumerateArray().Select(row => row.GetProperty("fullname").GetString()));
                Assert.Equal(2, page);
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ORDER BY c.fullname DESC")]
    public Task PagesAOneToManyReadFromTheManySideWithoutChangingTheResultShape(string order)
    {
        const string query = """
            SELECT a.name FROM account AS a
            JOIN contact AS c ON c.parentcustomerid = a.accountid
            WHERE a.name LIKE @pattern OR c.fullname IS NULL
            """;
        const string cookie = "<cookie page='1' />";
        int pages = 0;
        return WithCliAsync(query + order, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')")) return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')")) return Json("""
                {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                 "Attributes":[{"LogicalName":"fullname","AttributeType":"String"}],
                 "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                  "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                """);
            Assert.EndsWith("/contacts", path);
            var page = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal(++pages, (int?)page.Attribute("page"));
            Assert.Equal(pages == 1 ? null : cookie, (string?)page.Attribute("paging-cookie"));
            AssertPlan(page);
            return Json(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["value"] = new[] { new { contactid = pages, a_x002e_name = "Contoso" } },
                ["@Microsoft.Dynamics.CRM.morerecords"] = pages == 1,
                ["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] = pages == 1 ? cookie : null
            }));
        }, async run =>
        {
            string[] args = ["--param", "pattern=Cont%"];
            var translated = await run("translate", ["--to", "fetchxml", .. args]);
            Assert.Equal(0, translated.Code);
            AssertPlan(XElement.Parse(translated.Output));
            Assert.Equal(0, pages);
            var result = await run("run", args);
            Assert.Equal(0, result.Code);
            Assert.Equal(2, pages);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(2, rows.RootElement.GetArrayLength());
            Assert.All(rows.RootElement.EnumerateArray(), row =>
            {
                var column = Assert.Single(row.EnumerateObject());
                Assert.Equal("name", column.Name);
                Assert.Equal("Contoso", column.Value.GetString());
            });
        });

        void AssertPlan(XElement fetch)
        {
            var entity = fetch.Element("entity")!;
            Assert.Equal("contact", (string?)entity.Attribute("name"));
            Assert.Equal("contactid", (string?)Assert.Single(entity.Elements("attribute")).Attribute("name"));
            var link = Assert.Single(entity.Elements("link-entity"));
            Assert.Equal("account", (string?)link.Attribute("name"));
            Assert.Equal("accountid", (string?)link.Attribute("from"));
            Assert.Equal("parentcustomerid", (string?)link.Attribute("to"));
            Assert.Equal("name", (string?)link.Element("attribute")!.Attribute("name"));
            Assert.Null(link.Element("attribute")!.Attribute("alias"));
            Assert.Equal("or", (string?)entity.Element("filter")!.Attribute("type"));
            Assert.Collection(entity.Descendants("condition"),
                filter =>
                {
                    Assert.Equal("a", (string?)filter.Attribute("entityname"));
                    Assert.Equal("Cont%", (string?)filter.Attribute("value"));
                },
                filter => Assert.Null(filter.Attribute("entityname")));
            Assert.Equal(order.Length == 0 ? ["contactid"] : new[] { "fullname", "contactid" }, Attributes(fetch, "order", "attribute"));
            Assert.Equal(order.Length == 0 ? ["false"] : new[] { "true", "false" }, Attributes(fetch, "order", "descending"));
            Assert.All(fetch.Descendants("order"), item => Assert.Null(item.Attribute("entityname")));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MultipleJoinsSupportChainsAndSiblingsAndValidateEachLookup(bool valid)
    {
        var lookup = valid ? "regardingobjectid" : "activityid";
        var sql = $"""
            SELECT a.name, c.firstname, t.subject, p.fullname
            FROM account AS a
            INNER JOIN contact AS c ON c.parentcustomerid = a.accountid
            INNER JOIN task AS t ON c.contactid = t.{lookup}
            INNER JOIN contact AS p ON a.primarycontactid = p.contactid
            WHERE t.subject LIKE @pattern
            ORDER BY p.fullname DESC
            """;
        int contactLoads = 0;
        int pages = 0;
        return WithCliAsync(sql, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')")) return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')"))
            {
                Interlocked.Increment(ref contactLoads);
                return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                     "Attributes":[{"LogicalName":"firstname","AttributeType":"String"},{"LogicalName":"fullname","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                      "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}],
                     "OneToManyRelationships":[{"ReferencedEntity":"contact","ReferencedAttribute":"contactid",
                      "ReferencingEntity":"account","ReferencingAttribute":"primarycontactid"}]}
                    """);
            }
            if (path.Contains("EntityDefinitions(LogicalName='task')")) return Json("""
                {"EntitySetName":"tasks","PrimaryIdAttribute":"activityid",
                 "Attributes":[{"LogicalName":"subject","AttributeType":"String"}],
                 "ManyToOneRelationships":[{"ReferencedEntity":"contact","ReferencedAttribute":"contactid",
                  "ReferencingEntity":"task","ReferencingAttribute":"regardingobjectid"}]}
                """);
            Assert.EndsWith("/accounts", path);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal(++pages, (int?)fetch.Attribute("page"));
            const string cookie = "<cookie page='1' />";
            Assert.Equal(pages == 1 ? null : cookie, (string?)fetch.Attribute("paging-cookie"));
            var siblings = fetch.Element("entity")!.Elements("link-entity").ToArray();
            Assert.Equal(["c", "p"], siblings.Select(link => (string?)link.Attribute("alias")));
            var nested = Assert.Single(siblings[0].Elements("link-entity"));
            Assert.Equal("t", (string?)nested.Attribute("alias"));
            Assert.All(fetch.Descendants("link-entity").SelectMany(link => link.Elements("attribute")),
                attribute => Assert.Null(attribute.Attribute("alias")));
            Assert.Equal("regardingobjectid", (string?)nested.Attribute("from"));
            Assert.Equal("contactid", (string?)nested.Attribute("to"));
            var condition = Assert.Single(fetch.Descendants("condition"));
            Assert.Equal("t", (string?)condition.Attribute("entityname"));
            Assert.Equal("Call%", (string?)condition.Attribute("value"));
            Assert.Equal(["fullname", "accountid", "contactid", "activityid"], Attributes(fetch, "order", "attribute"));
            Assert.Equal(["p", null, "c", "t"], Attributes(fetch, "order", "entityname"));
            return Json(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["value"] = new[] { new { name = "Account", c_x002e_firstname = "Contact", t_x002e_subject = "Call", p_x002e_fullname = "Primary" } },
                ["@Microsoft.Dynamics.CRM.morerecords"] = pages == 1,
                ["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] = pages == 1 ? cookie : null
            }));
        }, async run =>
        {
            var result = await run("run", ["--param", "pattern=Call%"]);
            Assert.Equal(1, contactLoads);
            if (!valid)
            {
                Assert.Equal(6, result.Code);
                Assert.Contains("JOIN ON must match a Dataverse lookup relationship", result.Error);
                Assert.Equal(0, pages);
                return;
            }
            Assert.Equal(0, result.Code);
            Assert.Equal(2, pages);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(2, rows.RootElement.GetArrayLength());
            Assert.All(rows.RootElement.EnumerateArray(), row =>
            {
                Assert.Equal(["name", "firstname", "subject", "fullname"], row.EnumerateObject().Select(column => column.Name));
                Assert.Equal(["Account", "Contact", "Call", "Primary"], row.EnumerateObject().Select(column => column.Value.GetString()));
            });
        });
    }

    [Fact]
    public Task PagingAManyToOneJoinDoesNotIntroduceALinkedSort() =>
        WithCliAsync("SELECT c.fullname, a.name FROM contact AS c JOIN account AS a ON c.parentcustomerid = a.accountid ORDER BY c.fullname",
            request => request.RequestUri!.AbsolutePath.Contains("EntityDefinitions(LogicalName='account')") ? Json(MetadataJson)
                : Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                      "Attributes":[{"LogicalName":"fullname","AttributeType":"String"}],
                      "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                 "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """), async run =>
            {
                var result = await run("translate", ["--to", "fetchxml"]);
                Assert.Equal(0, result.Code);
                var fetch = XElement.Parse(result.Output);
                Assert.Equal(["fullname", "contactid"], Attributes(fetch, "order", "attribute"));
                Assert.All(fetch.Descendants("order"), item => Assert.Null(item.Attribute("entityname")));
            });

    [Fact]
    public Task CountsRowsAndNonNullValuesWithGroupedOutputAliases()
    {
        const string sql = """
            SELECT a.statecode AS state, COUNT(*) AS total, COUNT(a.name) AS named, COUNT(DISTINCT a.name) AS unique_names
            FROM account AS a
            WHERE a.statecode >= @minimum
            GROUP BY a.statecode
            ORDER BY unique_names DESC
            """;
        int dataRequests = 0;
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            dataRequests++;
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal("true", (string?)fetch.Attribute("aggregate"));
            Assert.Equal(["state", "total", "named", "unique_names"], Attributes(fetch, "attribute", "alias"));
            Assert.Equal(["statecode", "accountid", "name", "name"], Attributes(fetch, "attribute", "name"));
            Assert.Equal([null, "count", "countcolumn", "countcolumn"], Attributes(fetch, "attribute", "aggregate"));
            Assert.Equal([null, null, null, "true"], Attributes(fetch, "attribute", "distinct"));
            Assert.Equal(["true", null, null, null], Attributes(fetch, "attribute", "groupby"));
            Assert.Equal(["unique_names", "state"], Attributes(fetch, "order", "alias"));
            Assert.Equal(["0"], Attributes(fetch, "condition", "value"));
            return Json("""{"value":[{"state":0,"total":3,"named":2,"unique_names":1}]}""");
        }, async run =>
        {
            var explained = await run("explain", ["--param", "minimum=0"]);
            Assert.Equal(0, explained.Code);
            Assert.Equal(0, dataRequests);
            using var plan = JsonDocument.Parse(explained.Output);
            Assert.Equal("Integer", plan.RootElement.GetProperty("columns")[1].GetProperty("type").GetString());
            Assert.Equal("Integer", plan.RootElement.GetProperty("columns")[3].GetProperty("type").GetString());
            var result = await run("run", ["--param", "minimum=0"]);
            Assert.Equal(0, result.Code);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal(["state", "total", "named", "unique_names"], rows.RootElement[0].EnumerateObject().Select(item => item.Name));
            Assert.Equal(2, rows.RootElement[0].GetProperty("named").GetInt32());
            Assert.Equal(1, rows.RootElement[0].GetProperty("unique_names").GetInt32());
        });
    }

    [Fact]
    public Task NumericAndDateAggregatesKeepNativeValuesAndAliasOrdering()
    {
        const string sql = """
            SELECT a.statecode AS state, SUM(a.revenue) AS total, avg(a.numberofemployees) AS average,
                   MIN(a.createdon) AS earliest, MAX(a.createdon) AS latest
            FROM account AS a
            GROUP BY a.statecode
            ORDER BY total DESC
            """;
        const string metadata = """
            {"EntitySetName":"accounts","Attributes":[
              {"LogicalName":"statecode","AttributeType":"State"},
              {"LogicalName":"revenue","AttributeType":"Money"},
              {"LogicalName":"numberofemployees","AttributeType":"Integer"},
              {"LogicalName":"createdon","AttributeType":"DateTime"}]}
            """;
        var fetches = new List<XElement>();
        return WithCliAsync(sql, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions", StringComparison.Ordinal))
                return Json(metadata);
            fetches.Add(XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..])));
            return Json("""
                {"value":[{"state":0,"total":123456789012345.67,"average":3911,
                  "earliest":"2026-03-01T00:00:00Z","latest":"2026-03-31T00:00:00Z"},
                  {"state":1,"total":0}]}
                """);
        }, async run =>
        {
            var explain = await run("explain", []);
            Assert.True(explain.Code == 0, explain.Error);
            using var plan = JsonDocument.Parse(explain.Output);
            Assert.Equal(["State", "Money", "Integer", "DateTime", "DateTime"],
                plan.RootElement.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("type").GetString()));
            var translation = await run("translate", ["--to", "fetchxml"]);
            Assert.True(translation.Code == 0, translation.Error);
            Assert.Empty(fetches);
            var fetch = XElement.Parse(translation.Output);
            Assert.Equal("true", (string?)fetch.Attribute("aggregate"));
            Assert.Equal([null, "sum", "avg", "min", "max"], Attributes(fetch, "attribute", "aggregate"));
            Assert.Equal(["total", "state"], Attributes(fetch, "order", "alias"));
            Assert.Equal(["true", "false"], Attributes(fetch, "order", "descending"));
            var result = await run("run", []);
            Assert.True(result.Code == 0, result.Error);
            var executionFetch = Assert.Single(fetches);
            Assert.Equal(1, (int?)executionFetch.Attribute("page"));
            executionFetch.Attribute("page")?.Remove();
            executionFetch.Attribute("count")?.Remove();
            Assert.True(XNode.DeepEquals(fetch, executionFetch));
            using var rows = JsonDocument.Parse(result.Output);
            var first = rows.RootElement[0];
            Assert.Equal(123456789012345.67m, first.GetProperty("total").GetDecimal());
            Assert.Equal(3911, first.GetProperty("average").GetInt32());
            Assert.Equal("2026-03-01T00:00:00Z", first.GetProperty("earliest").GetString());
            Assert.Equal("2026-03-31T00:00:00Z", first.GetProperty("latest").GetString());
            var second = rows.RootElement[1];
            Assert.Equal(0, second.GetProperty("total").GetInt32());
            Assert.Equal(JsonValueKind.Null, second.GetProperty("average").ValueKind);
            Assert.Equal(JsonValueKind.Null, second.GetProperty("latest").ValueKind);
        });
    }

    [Theory]
    [InlineData("SELECT name, COUNT(*) AS total FROM account", "GROUP BY", 6)]
    [InlineData("SELECT COUNT(*) AS total FROM account GROUP BY name", "Include every", 6)]
    [InlineData("SELECT COUNT(*) AS total FROM account ORDER BY name", "ORDER BY", 6)]
    [InlineData("SELECT SUM(name) AS total FROM account", "SUM requires a numeric column", 6)]
    [InlineData("SELECT MAX(name) AS latest FROM account", "MAX requires a numeric or date and time column", 6)]
    [InlineData("SELECT TOP 5 AVG(revenue) AS average FROM account", "one table and no TOP", 6)]
    [InlineData("SELECT COUNT(*) AS total FROM account HAVING missing > 0", "aggregate in SELECT", 2)]
    [InlineData("SELECT COUNT(*) AS total FROM account HAVING total > '0'", "numeric literal or parameter", 2)]
    [InlineData("SELECT COUNT(*) AS total FROM account HAVING total > 0 AND missing < 10", "aggregate in SELECT", 2)]
    public Task RejectsAggregateShapesThatCannotBeDelegated(string sql, string diagnostic, int expectedCode) =>
        WithCliAsync(sql, request =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            return Json(MetadataJson);
        }, async run =>
        {
            var result = await run("run", []);
            Assert.Equal(expectedCode, result.Code);
            Assert.Contains(diagnostic, result.Error);
            Assert.Empty(result.Output);
        });

    [Fact]
    public Task ReportsDataverseAggregateLimitWithoutEchoingTheRemoteMessage() =>
        WithCliAsync("SELECT COUNT(*) AS total FROM account WHERE statecode = 0", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":"0x8004E023","message":"Internal query details"}}""")
            };
        }, async run =>
        {
            var result = await run("run", []);
            Assert.Equal(7, result.Code);
            Assert.Contains("50,000-row aggregate input limit", result.Error);
            Assert.DoesNotContain("Internal query details", result.Error);
        });

    [Fact]
    public Task DataverseAuthenticationFailureLeavesStdoutEmpty()
        => WithCliAsync(Sample, _ => new HttpResponseMessage(HttpStatusCode.Unauthorized), async run =>
        {
            var result = await run("run", []);
            Assert.Equal(3, result.Code);
            Assert.Empty(result.Output);
            Assert.NotEmpty(result.Error);
        });

    [Fact]
    public Task SqlParametersAreValidatedAndEscapedWithoutChangingTheStatement()
    {
        const string query = "SELECT TOP 10 a.name FROM account AS a WHERE a.statecode = @state AND a.name = @Name AND a.name = @name";
        const string suppliedName = "O'Brien & <Sons> = '--\"";
        var reads = 0;
        return WithCliAsync(query, request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions")) return Json(MetadataJson);
            reads++;
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            Assert.Equal(["0", suppliedName, suppliedName], Attributes(fetch, "condition", "value"));
            return Json("""{"value":[]}""");
        }, async run =>
        {
            Assert.Equal(0, (await run("validate", [])).Code);
            string[] values = ["--param", "STATE=0", "--param", "name=" + suppliedName];
            var translated = await run("translate", ["--to", "fetchxml", .. values]);
            Assert.Equal(0, translated.Code);
            Assert.Equal(["0", suppliedName, suppliedName], Attributes(XElement.Parse(translated.Output), "condition", "value"));
            Assert.Equal(0, (await run("explain", values)).Code);
            Assert.Equal(0, reads);
            Assert.Equal(0, (await run("run", values)).Code);
            Assert.Equal(1, reads);
        });
    }

    [Theory]
    [InlineData("state=0", null, "Supply a value for SQL parameter @name", 0)]
    [InlineData("state=0", "extra=0", "not referenced", 0)]
    [InlineData("state=0", "STATE=1", "more than once", 0)]
    [InlineData("state=invalid", "name=", "valid State value", 1)]
    public Task InvalidParameterInputNeverRetrievesDataverseRows(string first, string? second, string message, int metadataReads)
    {
        int reads = 0;
        return WithCliAsync("SELECT name FROM account WHERE statecode = @state AND name = @name", request =>
        {
            Assert.Contains("EntityDefinitions", request.RequestUri!.AbsolutePath);
            reads++;
            return Json(MetadataJson);
        }, async run =>
        {
            var result = await run("run", second is null ? ["--param", first] : ["--param", first, "--param", second]);
            Assert.Equal(metadataReads == 0 ? 2 : 6, result.Code);
            Assert.Contains(message, result.Error);
            Assert.Empty(result.Output);
            Assert.Equal(metadataReads, reads);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyDelegatesInnerJoinsOnVerifiedRelationships(bool related)
    {
        var sql = """
            SELECT TOP 10 a.name, c.fullname
            FROM account AS a INNER JOIN contact AS c ON c.parentcustomerid = a.accountid
            WHERE c.fullname = @name
            ORDER BY c.fullname, a.accountid
            """;
        int dataRequests = 0;
        return WithCliAsync(sql, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='account')")) return Json(MetadataJson);
            if (path.Contains("EntityDefinitions(LogicalName='contact')"))
                return Json(related ? """
                    {"EntitySetName":"contacts","Attributes":[{"LogicalName":"fullname","AttributeType":"String"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"account","ReferencedAttribute":"accountid",
                                                "ReferencingEntity":"contact","ReferencingAttribute":"parentcustomerid"}]}
                    """ : """{"EntitySetName":"contacts","Attributes":[{"LogicalName":"fullname","AttributeType":"String"}]}""");
            Interlocked.Increment(ref dataRequests);
            Assert.EndsWith("/accounts", path);
            var fetch = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            var link = Assert.Single(fetch.Descendants("link-entity"));
            Assert.Equal("contact", (string?)link.Attribute("name"));
            Assert.Equal("parentcustomerid", (string?)link.Attribute("from"));
            Assert.Equal("accountid", (string?)link.Attribute("to"));
            Assert.Equal("fullname", (string?)link.Element("attribute")!.Attribute("name"));
            Assert.Null(link.Element("attribute")!.Attribute("alias"));
            Assert.Equal(["c", null], Attributes(fetch, "order", "entityname"));
            Assert.Equal("c", (string?)Assert.Single(fetch.Descendants("condition")).Attribute("entityname"));
            return Json("""{"value":[{"name":"Contoso","c_x002e_fullname":"Jane Doe"}]}""");
        }, async run =>
        {
            var result = await run("run", ["--param", "name=Jane Doe"]);
            if (!related)
            {
                Assert.Equal(6, result.Code);
                Assert.Contains("lookup relationship", result.Error);
                Assert.Equal(0, dataRequests);
                return;
            }
            Assert.Equal(0, result.Code);
            using var rows = JsonDocument.Parse(result.Output);
            Assert.Equal("Jane Doe", rows.RootElement[0].GetProperty("fullname").GetString());
            Assert.Equal(1, dataRequests);
        });
    }

    [Fact]
    public Task ScopedExistencePlansAndExecutesAsAParentFilter()
    {
        const string sql = """
            SELECT c.contactid, c.fullname
            FROM contact AS c
            WHERE NOT EXISTS (
                SELECT 1
                FROM task AS t
                WHERE t.regardingobjectid = c.contactid
                  AND t.statecode = @state
            )
            ORDER BY c.fullname, c.contactid
            """;
        int dataRequests = 0;
        XElement? executed = null;
        return WithCliAsync(sql, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"contacts","PrimaryIdAttribute":"contactid",
                     "Attributes":[{"LogicalName":"contactid","AttributeType":"Uniqueidentifier"},
                                   {"LogicalName":"fullname","AttributeType":"String"}]}
                    """);
            if (path.Contains("EntityDefinitions(LogicalName='task')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"tasks","PrimaryIdAttribute":"activityid",
                     "Attributes":[{"LogicalName":"regardingobjectid","AttributeType":"Lookup"},
                                   {"LogicalName":"statecode","AttributeType":"State"}],
                     "ManyToOneRelationships":[{"ReferencedEntity":"contact","ReferencedAttribute":"contactid",
                                                "ReferencingEntity":"task","ReferencingAttribute":"regardingobjectid"}]}
                    """);

            Interlocked.Increment(ref dataRequests);
            Assert.EndsWith("/contacts", path);
            executed = XElement.Parse(WebUtility.UrlDecode(request.RequestUri.Query["?fetchXml=".Length..]));
            return Json("""{"value":[{"contactid":"00000000-0000-0000-0000-000000000001","fullname":"Ada"}]}""");
        }, async run =>
        {
            string[] arguments = ["--param", "state=0"];
            var validated = await run("validate", arguments);
            Assert.Equal(0, validated.Code);
            var explained = await run("explain", arguments);
            Assert.Equal(0, explained.Code);
            using (var plan = JsonDocument.Parse(explained.Output))
                Assert.Contains("filter", plan.RootElement.GetProperty("operators")[0].GetProperty("delegated")
                    .EnumerateArray().Select(value => value.GetString()));
            var translated = await run("translate", ["--to", "fetchxml", .. arguments]);
            Assert.Equal(0, translated.Code);
            var fetch = XElement.Parse(translated.Output);
            AssertExistence(fetch);
            Assert.Equal(0, dataRequests);

            var execution = await run("run", arguments);
            Assert.Equal(0, execution.Code);
            Assert.Equal(1, dataRequests);
            AssertExistence(executed!);
            using var rows = JsonDocument.Parse(execution.Output);
            Assert.Equal("Ada", rows.RootElement[0].GetProperty("fullname").GetString());
            Assert.False(XElement.Parse(translated.Output).Descendants("link-entity").Any(link => link.Elements("attribute").Any()));
        });

        static void AssertExistence(XElement fetch)
        {
            var existence = Assert.Single(fetch.Descendants("link-entity"));
            Assert.Equal("task", (string?)existence.Attribute("name"));
            Assert.Equal("regardingobjectid", (string?)existence.Attribute("from"));
            Assert.Equal("contactid", (string?)existence.Attribute("to"));
            Assert.Equal("not any", (string?)existence.Attribute("link-type"));
            var childCondition = Assert.Single(existence.Descendants("condition"));
            Assert.Equal("statecode", (string?)childCondition.Attribute("attribute"));
            Assert.Equal("0", (string?)childCondition.Attribute("value"));
            Assert.Null(childCondition.Attribute("entityname"));
        }
    }

    [Fact]
    public Task ScopedExistenceRejectsAnUnverifiedLookupBeforeReadingRows() =>
        WithCliAsync("SELECT c.fullname FROM contact AS c WHERE EXISTS " +
            "(SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid)", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("EntityDefinitions(LogicalName='contact')", StringComparison.Ordinal))
                return Json("""
                    {"EntitySetName":"contacts","Attributes":[{"LogicalName":"fullname","AttributeType":"String"}]}
                    """);
            if (path.Contains("EntityDefinitions(LogicalName='task')", StringComparison.Ordinal))
                return Json("""{"EntitySetName":"tasks","Attributes":[{"LogicalName":"regardingobjectid","AttributeType":"Lookup"}]}""");
            throw new InvalidOperationException("An unverified correlation must fail before reading Dataverse rows.");
        }, async run =>
        {
            var validation = await run("validate", []);
            Assert.Equal(6, validation.Code);
            Assert.Contains("direct Dataverse lookup", validation.Error);
        });

    [Fact]
    public async Task SqlPluginGeneratorPlansExistenceParametersInFetchXmlOrder()
    {
        const string source = """
            SELECT c.fullname FROM contact AS c
            WHERE c.fullname = @shared
              AND EXISTS (SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid
                AND t.subject = @shared AND t.statecode IN (0, @state)
                AND (t.subject = @other OR t.subject IS NULL))
              AND c.fullname = @tail
              AND NOT EXISTS (SELECT 1 FROM task AS t2 WHERE t2.regardingobjectid = c.contactid
                AND t2.subject = @tail)
            """;
        var query = DataverseSqlCompiler.Parse(source);
        var plan = await SqlQueryService.PrepareCodeAsync(source, query, LoadExistenceMetadata, TestContext.Current.CancellationToken);
        var fetch = XElement.Parse(plan.Translation.FetchXml);
        Assert.Equal(["any", "not any"], fetch.Descendants("link-entity").Select(link => (string?)link.Attribute("link-type")));
        Assert.All(fetch.Descendants("link-entity"), link => Assert.Empty(link.Elements("attribute")));
        Assert.Equal(["fullname", "subject", "statecode", "subject", "subject", "fullname", "subject"],
            fetch.Descendants("condition").Select(condition => (string?)condition.Attribute("attribute")));

        var parameters = plan.Parameters.ToDictionary(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal([0, 1], parameters["shared"].Conditions);
        Assert.Equal("String", parameters["shared"].Type);
        Assert.Equal("Integer", parameters["state"].Type);
        Assert.Equal([new SqlCodeListValue(2, 1)], Assert.IsType<SqlCodeListValue[]>(parameters["state"].ListValues));
        Assert.Equal([3], parameters["other"].Conditions);
        Assert.Equal([5, 6], parameters["tail"].Conditions);
    }

    [Theory]
    [InlineData("EXISTS", "any")]
    [InlineData("NOT EXISTS", "not any")]
    public async Task SqlPluginGeneratorPlansExistenceWithoutParameters(string keyword, string linkType)
    {
        var source = $"SELECT c.fullname FROM contact AS c WHERE {keyword} " +
            "(SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid AND t.statecode = 0)";
        var plan = await SqlQueryService.PrepareCodeAsync(source, DataverseSqlCompiler.Parse(source),
            LoadExistenceMetadata, TestContext.Current.CancellationToken);
        Assert.Empty(plan.Parameters);
        var link = Assert.Single(XElement.Parse(plan.Translation.FetchXml).Descendants("link-entity"));
        Assert.Equal(linkType, (string?)link.Attribute("link-type"));
        Assert.Equal("0", (string?)Assert.Single(link.Descendants("condition")).Attribute("value"));
    }

    [Fact]
    public async Task SqlPluginGeneratorUsesChildDateBehaviorForExistenceParameters()
    {
        const string source = "SELECT c.fullname FROM contact AS c WHERE EXISTS " +
            "(SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid AND t.scheduledstart >= @start)";
        var plan = await SqlQueryService.PrepareCodeAsync(source, DataverseSqlCompiler.Parse(source),
            LoadExistenceMetadata, TestContext.Current.CancellationToken, (table, token) =>
            {
                Assert.Equal("task", table);
                token.ThrowIfCancellationRequested();
                return Task.FromResult<IReadOnlyDictionary<string, string?>>(
                    new Dictionary<string, string?> { ["scheduledstart"] = "UserLocal" });
            });
        var parameter = Assert.Single(plan.Parameters);
        Assert.Equal("UserLocal", parameter.Type);
        Assert.Equal([0], parameter.Conditions);
    }

    [Theory]
    [InlineData("t.statecode = @value AND t.subject = @value", "incompatible column types")]
    [InlineData("t.missing = @value", "Unknown column")]
    public async Task SqlPluginGeneratorRejectsInvalidExistenceFilters(string filter, string message)
    {
        var source = "SELECT c.fullname FROM contact AS c WHERE EXISTS " +
            $"(SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid AND {filter})";
        var error = await Assert.ThrowsAsync<DataverseSqlException>(() => SqlQueryService.PrepareCodeAsync(
            source, DataverseSqlCompiler.Parse(source), LoadExistenceMetadata, TestContext.Current.CancellationToken));
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task SqlPluginGeneratorRejectsAnUnverifiedExistenceRelationship()
    {
        const string source = "SELECT c.fullname FROM contact AS c WHERE EXISTS " +
            "(SELECT 1 FROM task AS t WHERE t.regardingobjectid = c.contactid)";
        async Task<DataverseTableMetadata> LoadWithoutRelations(string table, CancellationToken token)
        {
            var metadata = await LoadExistenceMetadata(table, token);
            return metadata with { Relations = [] };
        }
        var error = await Assert.ThrowsAsync<DataverseSqlException>(() => SqlQueryService.PrepareCodeAsync(
            source, DataverseSqlCompiler.Parse(source), LoadWithoutRelations, TestContext.Current.CancellationToken));
        Assert.Contains("direct Dataverse lookup", error.Message);
    }

    private static Task<DataverseTableMetadata> LoadExistenceMetadata(string table, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(table switch
        {
            "contact" => new DataverseTableMetadata(
                [new("fullname", null, "Full name", "", "String", null, null, null, null)], [], [],
                PrimaryIdAttribute: "contactid", EntitySetName: "contacts"),
            "task" => new DataverseTableMetadata(
                [new("subject", null, "Subject", "", "String", null, null, null, null),
                 new("statecode", null, "State", "", "State", null, null, null, null),
                 new("scheduledstart", null, "Start", "", "DateTime", null, null, null, null)],
                [new(DataverseRelationshipKind.ManyToOne, null, "contact", "contactid", "task", "regardingobjectid", null)], [],
                PrimaryIdAttribute: "activityid", EntitySetName: "tasks"),
            _ => throw new InvalidOperationException($"Unexpected table '{table}'.")
        });
    }

    [Fact]
    public async Task LanguageServerHoversPredicateOperatorsWithoutEnvironment()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => throw new InvalidOperationException("Hover must not load table metadata."),
            (_, _, _) => throw new InvalidOperationException("Hover must not load column metadata."), token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        const string uri = "file:///predicate-hover.xsql";
        const string text = "SELECT name FROM account WHERE is_today(createdon) OR IS_YESTERDAY(createdon) " +
            "OR IN_LAST_DAYS(createdon, 7) OR IN_NEXT_DAYS(createdon, 7) OR IS_CURRENT_USER(ownerid) " +
            "OR IS_CURRENT_USER_OR_TEAM(ownerid) OR IS_THIS_FISCAL_YEAR(createdon) " +
            "OR IS_THIS_FISCAL_PERIOD(createdon) OR IN_FISCAL_PERIOD_AND_YEAR(createdon, 3, 2026) " +
            "OR name = 'IS_TODAY' -- IS_TODAY";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text } });
        foreach (var (function, op) in new[]
        {
            ("is_today", "today"), ("IS_YESTERDAY", "yesterday"), ("IN_LAST_DAYS", "last-x-days"),
            ("IN_NEXT_DAYS", "next-x-days"), ("IS_CURRENT_USER", "eq-userid"),
            ("IS_CURRENT_USER_OR_TEAM", "eq-useroruserteams"), ("IS_THIS_FISCAL_YEAR", "this-fiscal-year"),
            ("IS_THIS_FISCAL_PERIOD", "this-fiscal-period"), ("IN_FISCAL_PERIOD_AND_YEAR", "in-fiscal-period-and-year")
        })
        {
            int start = text.IndexOf(function, StringComparison.Ordinal);
            var hover = await HoverAsync(start + 1);
            var description = hover.GetProperty("contents").GetProperty("value").GetString();
            Assert.Contains($"FetchXML operator: {op}", description);
            Assert.Equal(start, hover.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(start + function.Length, hover.GetProperty("range").GetProperty("end").GetProperty("character").GetInt32());
        }
        Assert.Equal(JsonValueKind.Null, (await HoverAsync(text.IndexOf("'IS_TODAY'", StringComparison.Ordinal) + 2)).ValueKind);
        Assert.Equal(JsonValueKind.Null, (await HoverAsync(text.LastIndexOf("IS_TODAY", StringComparison.Ordinal) + 1)).ValueKind);
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task<JsonElement> HoverAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/hover",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public async Task LanguageServerCompletesCurrentUserPredicatesAndEligibleColumns()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream, (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, table, _) =>
            {
                Interlocked.Increment(ref loads);
                Assert.Equal("account", table);
                return Task.FromResult(new DataverseTableMetadata(
                    [new("accountid", null, "ID", "", "Uniqueidentifier", null, null, null, null),
                     new("ownerid", null, "Owner", "", "OwnerType", null, null, null, null),
                     new("createdby", null, "Created by", "", "Lookup", null, null, null, null),
                     new("name", null, "Name", "", "String", null, null, null, null)], [], []));
            }, token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        const string uri = "file:///user-predicates.xsql";
        const string partial = "SELECT name FROM account WHERE IS_";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text = partial } });
        var names = await CompleteAsync(partial.Length);
        Assert.Equal(["IS_TODAY", "IS_YESTERDAY", "IS_THIS_FISCAL_YEAR", "IS_THIS_FISCAL_PERIOD", "IS_CURRENT_USER", "IS_CURRENT_USER_OR_TEAM",
            "IS_DESCENDANT_OF", "IS_SELF_OR_DESCENDANT_OF"],
            names.EnumerateArray().Select(item => item.GetProperty("label").GetString()));
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string user = "SELECT name FROM account AS a WHERE IS_CURRENT_USER(a.";
        await ChangeAsync(2, user + ")");
        var userColumns = await CompleteAsync(user.Length);
        Assert.Equal(["accountid", "createdby", "ownerid"],
            userColumns.EnumerateArray().Select(item => item.GetProperty("label").GetString()));
        const string teams = "SELECT name FROM account AS a WHERE IS_CURRENT_USER_OR_TEAM(a.";
        await ChangeAsync(3, teams + ")");
        var ownerColumns = await CompleteAsync(teams.Length);
        Assert.Equal("ownerid", Assert.Single(ownerColumns.EnumerateArray()).GetProperty("label").GetString());
        Assert.Equal(1, loads);
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task ChangeAsync(int version, string text) => client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } });
        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public async Task LanguageServerCompletesCompatibleColumnsInsideAggregateCalls()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream, (_, _) => Task.FromResult(Array.Empty<DataverseTableSuggestion>()),
            (_, table, _) =>
            {
                Assert.Equal("account", table);
                return Task.FromResult(new DataverseTableMetadata(
                    [new("revenue", null, "Revenue", "", "MoneyType", null, null, null, null),
                     new("createdon", null, "Created On", "", "DateTimeType", null, null, null, null),
                     new("name", null, "Name", "", "String", null, null, null, null)], [], []));
            }, token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///aggregates.xsql";
        const string sum = "SELECT SUM() AS total FROM account";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text = sum } });
        var sumItems = await CompleteAsync("SELECT SUM(".Length);
        Assert.Equal("revenue", Assert.Single(sumItems.EnumerateArray()).GetProperty("label").GetString());

        await ChangeAsync(2, "SELECT MAX(a.) AS latest FROM account AS a");
        var maxItems = await CompleteAsync("SELECT MAX(a.".Length);
        Assert.Equal(["createdon", "revenue"], maxItems.EnumerateArray().Select(item => item.GetProperty("label").GetString()));

        await ChangeAsync(3, "SELECT MAX() AS latest FROM account");
        var unqualified = await CompleteAsync("SELECT MAX(".Length);
        Assert.Equal(["createdon", "revenue"], unqualified.EnumerateArray().Select(item => item.GetProperty("label").GetString()));

        await ChangeAsync(4, "SELECT revenue, AVG(revenue) AS average FROM account GROUP BY revenue");
        var average = await CompleteAsync("SELECT revenue, AVG(rev".Length);
        var edit = Assert.Single(average.EnumerateArray()).GetProperty("textEdit");
        Assert.Equal("revenue", edit.GetProperty("newText").GetString());
        var range = edit.GetProperty("range");
        Assert.Equal("SELECT revenue, AVG(".Length, range.GetProperty("start").GetProperty("character").GetInt32());
        Assert.Equal("SELECT revenue, AVG(revenue".Length, range.GetProperty("end").GetProperty("character").GetInt32());

        await ChangeAsync(5, "SELECT COUNT(DISTINCT ) AS unique_names FROM account");
        var distinct = await CompleteAsync("SELECT COUNT(DISTINCT ".Length);
        Assert.Equal(["createdon", "name", "revenue"], distinct.EnumerateArray().Select(item => item.GetProperty("label").GetString()));

        await ChangeAsync(6, "SELECT COUNT(DISTINCT a.na) AS unique_names FROM account AS a");
        var qualifiedDistinct = await CompleteAsync("SELECT COUNT(DISTINCT a.na".Length);
        Assert.Equal("name", Assert.Single(qualifiedDistinct.EnumerateArray()).GetProperty("label").GetString());

        await ChangeAsync(7, "SELECT name FROM account AS a WHERE IS_TODAY(a.)");
        var dates = await CompleteAsync("SELECT name FROM account AS a WHERE IS_TODAY(a.".Length);
        Assert.Equal("createdon", Assert.Single(dates.EnumerateArray()).GetProperty("label").GetString());
        await ChangeAsync(8, "SELECT name FROM account WHERE IN_L");
        var names = await CompleteAsync("SELECT name FROM account WHERE IN_L".Length);
        Assert.Contains(names.EnumerateArray(), item => item.GetProperty("label").GetString() == "IN_LAST_DAYS");
        await ChangeAsync(9, "SELECT name FROM account WHERE ");
        var predicates = await CompleteAsync("SELECT name FROM account WHERE ".Length);
        Assert.Contains(predicates.EnumerateArray(), item => item.GetProperty("label").GetString() == "IS_TODAY");
        Assert.Contains(predicates.EnumerateArray(), item => item.GetProperty("label").GetString() == "NOT");
        Assert.Contains(predicates.EnumerateArray(), item => item.GetProperty("label").GetString() == "name");
        await ChangeAsync(10, "SELECT name FROM account AS a WHERE IN_FISCAL_PERIOD_AND_YEAR(a.)");
        var fiscalDates = await CompleteAsync("SELECT name FROM account AS a WHERE IN_FISCAL_PERIOD_AND_YEAR(a.".Length);
        Assert.Equal("createdon", Assert.Single(fiscalDates.EnumerateArray()).GetProperty("label").GetString());
        await ChangeAsync(11, "SELECT name FROM account WHERE IN_F");
        var fiscalNames = await CompleteAsync("SELECT name FROM account WHERE IN_F".Length);
        Assert.Contains(fiscalNames.EnumerateArray(), item => item.GetProperty("label").GetString() == "IN_FISCAL_PERIOD_AND_YEAR");
        const string negated = "SELECT name FROM account WHERE NOT ";
        await ChangeAsync(12, negated);
        var afterNot = await CompleteAsync(negated.Length);
        Assert.Contains(afterNot.EnumerateArray(), item => item.GetProperty("label").GetString() == "name");
        Assert.Contains(afterNot.EnumerateArray(), item => item.GetProperty("label").GetString() == "NOT");
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        Task ChangeAsync(int version, string text) => client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } });

        Task<JsonElement> CompleteAsync(int character) => client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri }, position = new { line = 0, character } }, token);
    }

    [Fact]
    public async Task LanguageServerCompletesAnAliasWithCachedMetadataAndClearsDiagnostics()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var notifications = Channel.CreateUnbounded<JsonElement>();
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        var server = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(new[] { new DataverseTableSuggestion("account", "Account", "Standard") }),
            (_, table, _) =>
            {
                Assert.Equal("account", table);
                Interlocked.Increment(ref loads);
                DataverseColumnMetadata name = new("name", null, "Name", "", "String", null, null, null, null);
                return Task.FromResult(new DataverseTableMetadata([name], [], [], "Account", "Standard", EntitySetName: "accounts"));
            }, token);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.AddLocalRpcTarget(new DiagnosticsReceiver(notifications.Writer));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = "test", organizationUrl = "https://test.crm.dynamics.com/" });
        const string uri = "file:///test.xsql";
        const string text = "SELECT a.na\r\nFROM account AS a";
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen", new { textDocument = new { uri, version = 1, text } });
        for (var index = 0; index < 2; index++)
        {
            var items = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
                new { textDocument = new { uri }, position = new { line = 0, character = "SELECT a.na".Length } }, token);
            Assert.Equal("name", Assert.Single(items.EnumerateArray()).GetProperty("label").GetString());
        }
        Assert.Equal(1, Volatile.Read(ref loads));
        await client.NotifyWithParameterObjectAsync("textDocument/didChange",
            new { textDocument = new { uri, version = 2 }, contentChanges = new[] { new { text = "SELECT TOP 0 name FROM account" } } });
        while (true)
        {
            var notification = await notifications.Reader.ReadAsync(token);
            if (!notification.TryGetProperty("version", out var version) || version.GetInt32() != 2) continue;
            Assert.Contains("TOP requires", Assert.Single(notification.GetProperty("diagnostics").EnumerateArray()).GetProperty("message").GetString());
            break;
        }
        await client.NotifyWithParameterObjectAsync("textDocument/didClose", new { textDocument = new { uri } });
        Assert.Empty((await notifications.Reader.ReadAsync(token)).GetProperty("diagnostics").EnumerateArray());
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);
    }

    [Fact]
    public void ClassifierKeepsCommentsAndIncompleteStrings()
    {
        var spans = DataverseSqlCompiler.Classify("SELECT /* comment */ name FROM account WHERE name = N'unfinished");
        Assert.Contains(spans, span => span.Color == SqlColor.Comment);
        Assert.Equal(SqlColor.String, spans[^1].Color);
        Assert.Equal(SqlColor.Keyword, spans[0].Color);
    }

    private static async Task WithCliAsync(string text, Func<HttpRequestMessage, HttpResponseMessage> respond,
        Func<Func<string, string[], Task<(int Code, string Output, string Error)>>, Task> verify)
    {
        var token = TestContext.Current.CancellationToken;
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "test.xsql");
        await File.WriteAllTextAsync(path, text, token);
        var profiles = new FileEnvironmentProfileStore(Path.Combine(directory.Path, "profiles"));
        await profiles.AddAsync(Fakes.Profile, token);
        using var http = new HttpClient(new StubHttpHandler((request, _) => Task.FromResult(respond(request))));
        var authentication = new FakeAuthentication();
        var commands = new SqlCommands(new(() => profiles), new(() => new(http, _ => authentication)));
        var cli = new CliApplication("1.0", [commands.Group(_ => Task.CompletedTask)]);
        await verify(async (action, options) =>
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            string[] format = action == "translate" && !options.Contains("--format") ? ["--format", "xml"] : [];
            var code = await cli.RunAsync(["sql", action, path, "--env", Fakes.Profile.Name, .. format, .. options], output, error, token);
            return (code, output.ToString(), error.ToString());
        });
    }

    private static string?[] Attributes(XElement root, string element, string attribute) =>
        root.Descendants(element).Select(item => (string?)item.Attribute(attribute)).ToArray();

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class DiagnosticsReceiver(ChannelWriter<JsonElement> writer)
    {
        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void Receive(JsonElement notification) => writer.TryWrite(notification);
    }
}
