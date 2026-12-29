using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml.Linq;
using XrmTools.Cli.FetchXml;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class FetchXmlRunCommandTests
{
    [Fact]
    public async Task StructurallyInvalidQueryReturnsSyntaxErrorBeforeConnecting()
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("<fetch/>");
        var result = await demo.RunAsync();
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Stdout);
        Assert.Contains("query.invalid_fetchxml", result.Stderr);
    }

    [Theory]
    [InlineData("0x80041103", 6, "query.validation_failed")]
    [InlineData("0x80041101", 7, "dataverse.failed")]
    public async Task DataverseQueryValidationIsReportedWithoutRemoteText(string code, int exit, string errorCode)
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""<fetch><entity name="account"><attribute name="nope"/></entity></fetch>""");
        var dataRequests = 0;
        demo.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions"))
                return Task.FromResult(Json("""{"EntitySetName":"accounts"}"""));
            dataRequests++;
            var response = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(
                $$$"""{"error":{"code":"{{{code}}}","message":"'account' entity doesn't contain attribute 'nope' sentinel"}}""",
                System.Text.Encoding.UTF8, "application/json") };
            response.Headers.Add("x-ms-service-request-id", "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
            return Task.FromResult(response);
        };
        var result = await demo.RunAsync();
        Assert.Equal(exit, result.Code);
        Assert.Equal(1, dataRequests);
        Assert.DoesNotContain("sentinel", result.Stderr);
        using var json = JsonDocument.Parse(result.Stderr);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(errorCode, error.GetProperty("code").GetString());
        Assert.Equal(code, error.GetProperty("providerCode").GetString());
        Assert.Equal(400, error.GetProperty("httpStatus").GetInt32());
        Assert.Equal("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", error.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task RunsWithFlatParametersAndStreamsAllPagesToStdout()
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""
            <fetch count="1"><entity name="account"><filter>
              <condition attribute="name" operator="eq" value="{{name}}"/>
              <condition attribute="address1_city" operator="eq" value="{{city:Brussels}}"/>
              <condition attribute="description" operator="eq" value="{{description:Sales &amp; Service}}"/>
            </filter><param name="extraFilter"/></entity></fetch>
            """);
        await demo.WriteParametersAsync("""
            {"name":"Contoso","city":"Ghent","extraFilter":"<filter><condition attribute=\"statecode\" operator=\"eq\" value=\"0\" /></filter>"}
            """);
        var index = 0;
        const string cookie = """<cookie page="1"><name last="one" first="one"/></cookie>""";
        demo.Respond = request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("qa.crm.dynamics.com", request.RequestUri!.Host);
            Assert.Equal("test-access-token", request.Headers.Authorization?.Parameter);
            if (index++ == 0)
            {
                Assert.Contains("EntityDefinitions(LogicalName='account')", request.RequestUri.AbsoluteUri);
                return Task.FromResult(Json("""{"EntitySetName":"accounts"}"""));
            }

            var fetch = ReadFetch(request);
            var entity = fetch.Element("entity")!;
            var values = entity.Descendants("condition").ToDictionary(c => (string)c.Attribute("attribute")!, c => (string)c.Attribute("value")!);
            Assert.Equal("A = B < C & D", values["name"]);
            Assert.Equal("Brussels, BE", values["address1_city"]);
            Assert.Equal("Sales & Service", values["description"]);
            Assert.Equal("0", values["statecode"]);
            Assert.Contains("fetchxmlpagingcookie", request.Headers.GetValues("Prefer").Single());
            if (index == 2)
            {
                Assert.Equal("1", (string?)fetch.Attribute("page"));
                Assert.Null(fetch.Attribute("paging-cookie"));
                return Task.FromResult(Json(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["value"] = new[] { new { name = "one" } },
                    ["@Microsoft.Dynamics.CRM.morerecords"] = true,
                    ["@Microsoft.Dynamics.CRM.fetchxmlpagingcookie"] = new XElement("cookie",
                        new XAttribute("pagingcookie", WebUtility.UrlEncode(WebUtility.UrlEncode(cookie)))).ToString()
                })));
            }
            Assert.Equal("2", (string?)fetch.Attribute("page"));
            Assert.Equal(cookie, (string?)fetch.Attribute("paging-cookie"));
            return Task.FromResult(Json("""{"value":[{"name":"two","@odata.etag":"ignored"}],"@Microsoft.Dynamics.CRM.morerecords":false}"""));
        };

        var (code, stdout, stderr) = await demo.RunAsync("--env", "qa", "--params-file", demo.Parameters,
            "--param", "name=A = B < C & D", "--param", "city=Brussels, BE", "--expect-rows", "2");
        Assert.Equal(0, code);
        Assert.Empty(stderr);
        Assert.Equal(3, index);
        Assert.Equal(0, demo.Authentication.InteractiveCalls);
        using var result = JsonDocument.Parse(stdout);
        Assert.Equal(["one", "two"], result.RootElement.EnumerateArray().Select(row => Assert.Single(row.EnumerateObject()).Value.GetString()));
    }

    [Theory]
    [InlineData("--param", "city=Ghent", "--param", "city=Berlin")]
    [InlineData("--param", "other=x", "--param", "city=Ghent")]
    [InlineData("--param", "city")]
    [InlineData("--param", "extraFilter=<filter />")]
    [InlineData()]
    public async Task InvalidOrMissingOverridesFailBeforeAnHttpRequest(params string[] args)
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""
            <fetch><entity name="account"><filter><condition attribute="name" operator="eq" value="{{city}}"/></filter>
            <param name="extraFilter"/></entity></fetch>
            """);
        var (code, stdout, stderr) = await demo.RunAsync(args);
        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.Equal(0, demo.Authentication.SilentCalls);
    }

    [Theory]
    [InlineData("""{"extraFilter":"</entity>"}""")]
    [InlineData("""{"extraFilter":"<filter>", "extraFilter":"<filter />"}""")]
    [InlineData("""{"extraFilter":{"xml":"<filter />"}}""")]
    [InlineData("""{"extraFilter":9}""")]
    public async Task InvalidXmlFragmentParametersFailBeforeAnHttpRequest(string json)
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""<fetch><entity name="account"><param name="extraFilter"/></entity></fetch>""");
        await demo.WriteParametersAsync(json);
        var (code, stdout, _) = await demo.RunAsync("--params-file", demo.Parameters);
        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.Equal(0, demo.Authentication.SilentCalls);
    }

    [Fact]
    public async Task CountMismatchPreservesFileAndSuccessfulCsvRunReplacesIt()
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""<fetch top="1"><entity name="account"/></fetch>""");
        await File.WriteAllTextAsync(demo.Output, "original", demo.Token);
        var queries = 0;
        demo.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions"))
                return Task.FromResult(Json("""{"EntitySetName":"accounts"}"""));
            queries++;
            var fetch = ReadFetch(request);
            Assert.Equal("1", (string?)fetch.Attribute("top"));
            Assert.Null(fetch.Attribute("page"));
            return Task.FromResult(Json("""{"value":[{"name":"Brussels, BE"}],"@Microsoft.Dynamics.CRM.morerecords":true}"""));
        };

        var options = new[] { "--format", "csv", "--output", demo.Output, "--expect-rows" };
        var failed = await demo.RunAsync([.. options, "0"]);
        Assert.Equal(9, failed.Code);
        Assert.Equal("original", await File.ReadAllTextAsync(demo.Output, demo.Token));
        Assert.Contains("Expected 0 FetchXML rows, but received 1.", failed.Stderr);
        var success = await demo.RunAsync([.. options, "1"]);
        Assert.Equal(0, success.Code);
        Assert.Empty(success.Stdout);
        Assert.Equal("name\r\n\"Brussels, BE\"\r\n", await File.ReadAllTextAsync(demo.Output, demo.Token));
        Assert.Equal(2, queries);
        Assert.DoesNotContain(Directory.EnumerateFiles(Path.GetDirectoryName(demo.Output)!), file => Path.GetFileName(file).StartsWith(".xrmtools-"));
    }

    [Fact]
    public async Task UsesBatchForLongQueriesAndChecksTheInnerStatus()
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync($"""
            <fetch><entity name="account"><filter><condition attribute="name" operator="eq" value="{new string('a', 34_000)}"/></filter></entity></fetch>
            """);
        var reject = false;
        demo.Respond = async request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions"))
                return Json("""{"EntitySetName":"accounts"}""");
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/$batch", request.RequestUri.AbsolutePath);
            var inner = await request.Content!.ReadAsStringAsync(demo.Token);
            Assert.Contains("GET /api/data/v9.2/accounts?fetchXml=", inner);
            Assert.Contains("Microsoft.Dynamics.CRM.morerecords", inner);
            var embedded = new StringContent(reject
                ? "HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\n\r\n{\"error\":{}}"
                : "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n{\"value\":[]}");
            embedded.Headers.ContentType = new MediaTypeHeaderValue("application/http");
            return new(HttpStatusCode.OK) { Content = new MultipartContent("mixed") { embedded } };
        };

        var success = await demo.RunAsync("--expect-rows", "0");
        Assert.Equal(0, success.Code);
        Assert.Equal("[]", success.Stdout.Trim());
        reject = true;
        var failed = await demo.RunAsync("--expect-rows", "0");
        Assert.Equal(7, failed.Code);
        Assert.Contains("\"httpStatus\":400", failed.Stderr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CiProfileUsesApplicationCredentialsWithoutUserSignIn(bool rejectToken)
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""<fetch><entity name="account"/></fetch>""");
        var prefix = "FETCH_TEST_" + Guid.NewGuid().ToString("N");
        var credentialVariable = prefix + "_CLIENT_SECRET";
        const string fakeSecret = "mock-ci-credential";
        Environment.SetEnvironmentVariable(credentialVariable, fakeSecret);
        try
        {
            var tenant = Guid.NewGuid();
            await demo.AddProfileAsync(new("ci", new Uri("https://ci.crm.dynamics.com"),
                new(AppCredentialKind.ClientSecret, Guid.NewGuid(), tenant, prefix)));
            var grants = 0;
            var pages = 0;
            demo.Respond = async request =>
            {
                var target = request.RequestUri!;
                if (target.Host == "login.microsoftonline.com")
                {
                    if (target.AbsolutePath == "/common/discovery/instance")
                        return Json("""
                            {"tenant_discovery_endpoint":"https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration",
                             "metadata":[{"preferred_network":"login.microsoftonline.com","preferred_cache":"login.microsoftonline.com",
                               "aliases":["login.microsoftonline.com"]}]}
                            """);
                    Assert.Equal($"/{tenant:D}/oauth2/v2.0/token", target.AbsolutePath);
                    var form = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(demo.Token));
                    Assert.Contains("grant_type=client_credentials", form);
                    Assert.Contains("scope=https://ci.crm.dynamics.com/.default", form);
                    Assert.Contains("client_secret=" + fakeSecret, form);
                    grants++;
                    return Json("""{"access_token":"sample-app-access-token","token_type":"Bearer","expires_in":3600}""");
                }

                Assert.Equal("ci.crm.dynamics.com", target.Host);
                Assert.Equal("Bearer sample-app-access-token", request.Headers.Authorization?.ToString());
                if (target.AbsolutePath.Contains("EntityDefinitions"))
                    return Json("""{"EntitySetName":"accounts"}""");
                pages++;
                return rejectToken
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(fakeSecret) }
                    : Json("""{"value":[]}""");
            };

            var result = await demo.RunAsync("--env", "ci", "--expect-rows", "0");
            if (rejectToken)
            {
                Assert.Equal(3, result.Code);
                Assert.Empty(result.Stdout);
                using var json = JsonDocument.Parse(result.Stderr);
                var error = json.RootElement.GetProperty("error");
                Assert.Equal("auth.rejected_app", error.GetProperty("code").GetString());
                Assert.Equal(401, error.GetProperty("httpStatus").GetInt32());
                Assert.DoesNotContain("env login", result.Stderr);
                Assert.DoesNotContain(fakeSecret, result.Stderr);
            }
            else
            {
                Assert.Equal(0, result.Code);
                Assert.Equal("[]", result.Stdout.Trim());
                Assert.Empty(result.Stderr);
            }
            Assert.Equal(1, pages);
            Assert.Equal(1, grants);
            Assert.Equal(0, demo.Authentication.SilentCalls);
            Assert.Equal(0, demo.Authentication.InteractiveCalls);
        }
        finally
        {
            Environment.SetEnvironmentVariable(credentialVariable, null);
        }
    }

    [Fact]
    public async Task StartsAtThePageAndCookieExplicitlySuppliedInTheQuery()
    {
        using var demo = new RunFixture();
        await demo.WriteInputAsync("""<fetch page="4" paging-cookie="&lt;cookie page='3'/&gt;"><entity name="account"/></fetch>""");
        demo.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("EntityDefinitions"))
                return Task.FromResult(Json("""{"EntitySetName":"accounts"}"""));
            var fetch = ReadFetch(request);
            Assert.Equal("4", (string?)fetch.Attribute("page"));
            Assert.Equal("<cookie page='3'/>", (string?)fetch.Attribute("paging-cookie"));
            return Task.FromResult(Json("""{"value":[]}"""));
        };
        var result = await demo.RunAsync("--expect-rows", "0");
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Stderr);
    }

    private static XElement ReadFetch(HttpRequestMessage request) =>
        XElement.Parse(WebUtility.UrlDecode(request.RequestUri!.Query["?fetchXml=".Length..]));

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class RunFixture : IDisposable
    {
        private readonly TemporaryDirectory directory = new();
        private readonly FileEnvironmentProfileStore profiles;
        private readonly HttpClient http;

        internal RunFixture()
        {
            profiles = new(Path.Combine(directory.Path, "profiles"));
            http = new(new StubHttpHandler((request, _) => Respond(request)));
        }

        internal CancellationToken Token => TestContext.Current.CancellationToken;
        internal FakeAuthentication Authentication { get; } = new();
        internal Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond { get; set; } =
            _ => throw new InvalidOperationException("Unexpected HTTP request.");
        private string Input => Path.Combine(directory.Path, "test.fetch");
        internal string Output => Path.Combine(directory.Path, "result.csv");
        internal string Parameters => Path.Combine(directory.Path, "params.json");
        internal Task WriteInputAsync(string text) => File.WriteAllTextAsync(Input, text, Token);
        internal Task WriteParametersAsync(string text) => File.WriteAllTextAsync(Parameters, text, Token);
        internal Task AddProfileAsync(EnvironmentProfile profile) => profiles.AddAsync(profile, Token);

        internal async Task<(int Code, string Stdout, string Stderr)> RunAsync(params string[] args)
        {
            if (await profiles.GetCurrentNameAsync(Token) is null)
            {
                await profiles.AddAsync(Fakes.Profile, Token);
                await profiles.AddAsync(new("qa", new Uri("https://qa.crm.dynamics.com")), Token);
                await profiles.SetCurrentAsync(Fakes.Profile, Token);
            }
            var command = new FetchXmlRunCommand(new(() => profiles), new(() => new(http, _ => Authentication)));
            var cli = new CliApplication("1.0", [new("fetchxml", "FetchXML", [command.Command])]);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await cli.RunAsync(["fetchxml", "run", Input, .. args], stdout, stderr, Token);
            return (code, stdout.ToString(), stderr.ToString());
        }

        public void Dispose()
        {
            http.Dispose();
            directory.Dispose();
        }
    }
}
