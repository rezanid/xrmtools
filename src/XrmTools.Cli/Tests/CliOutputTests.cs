using System.Net;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using XrmTools.FetchXml;

namespace XrmTools.Cli.Tests;

public sealed class CliOutputTests
{
    private const string Rows = """
        [{"name":"Jos\u00e9,\"test\" | <x>\nnext","age":null,"name@OData.Community.Display.V1.FormattedValue":"Jos\u00e9,\"test\" | <x>\nnext"},{"name":"second","count":3}]
        """;

    [Fact]
    public async Task SelectionUsesTerminalRedirectionExtensionAndExplicitOverride()
    {
        using var folder = new TemporaryDirectory();
        var destination = Path.Combine(folder.Path, "rows.NDJSON");
        var app = MakeApp(context => CliResults.WriteRowsAsync(context, Fixture(), "dev"));
        Assert.StartsWith("name\tage\tcount", (await RunAsync(app, false)).Output);
        using var json = JsonDocument.Parse((await RunAsync(app, true)).Output);
        Assert.Equal(2, json.RootElement.GetArrayLength());
        Assert.Empty((await RunAsync(app, true, "-o", destination)).Output);
        var lines = await File.ReadAllLinesAsync(destination, TestContext.Current.CancellationToken);
        Assert.Equal(2, lines.Length);
        using var last = JsonDocument.Parse(lines[1]);
        Assert.Equal("second", last.RootElement.GetProperty("name").GetString());

        var overridden = await RunAsync(app, false, "-f", "json", "-o", destination, "--include-meta");
        Assert.Equal(0, overridden.Code);
        Assert.Empty(overridden.Output);
        using var envelope = JsonDocument.Parse(await File.ReadAllTextAsync(destination, TestContext.Current.CancellationToken));
        Assert.True(JsonElement.DeepEquals(json.RootElement, envelope.RootElement.GetProperty("data")));
        var meta = envelope.RootElement.GetProperty("meta");
        Assert.Equal("dev", meta.GetProperty("environment").GetString());
        Assert.Equal(2, meta.GetProperty("count").GetInt32());
        Assert.True(meta.GetProperty("durationMs").GetInt64() >= 0);
        Assert.Equal(2, (await RunAsync(app, true, "-o", Path.Combine(folder.Path, "rows.unknown"))).Code);
        Assert.Equal(2, (await RunAsync(app, true, "-f", "csv", "--include-meta")).Code);
        Assert.Equal(0, (await RunAsync(app, false, "--include-meta")).Code);
    }

    [Fact]
    public async Task FormattersPreserveUnicodeNullsEscapingAndSparseHeaders()
    {
        var app = MakeApp(context => CliResults.WriteRowsAsync(context, Fixture(), "dev"));
        using var json = JsonDocument.Parse((await RunAsync(app, true)).Output);
        Assert.Equal("Jos\u00e9,\"test\" | <x>\nnext", json.RootElement[0].GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement[0].GetProperty("age").ValueKind);
        Assert.Equal(2, json.RootElement[0].EnumerateObject().Count());
        Assert.Equal("name,age,count\r\n\"Jos\u00e9,\"\"test\"\" | <x>\nnext\",,\r\nsecond,,3\r\n",
            (await RunAsync(app, false, "-f", "csv")).Output);
        Assert.Contains("Jos\u00e9,\"test\" \\| &lt;x&gt;<br>next",
            (await RunAsync(app, false, "-f", "markdown")).Output);
        Assert.Contains("<x>\\nnext", (await RunAsync(app, false)).Output);
    }

    [Fact]
    public async Task EmptyCollectionsRenderEmptyJsonAndNdjson()
    {
        var app = MakeApp(context => CliResults.WriteRowsAsync(context, Fixture("[]"), "dev"));
        Assert.Equal("[]", (await RunAsync(app, true)).Output.Trim());
        Assert.Empty((await RunAsync(app, true, "-f", "ndjson")).Output);
        using var envelope = JsonDocument.Parse((await RunAsync(app, true, "--include-meta")).Output);
        Assert.Equal(0, envelope.RootElement.GetProperty("data").GetArrayLength());
        Assert.Equal(0, envelope.RootElement.GetProperty("meta").GetProperty("count").GetInt32());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("ndjson")]
    public async Task StreamFailureDoesNotCompleteEnvelopeOrReplaceFile(string format)
    {
        using var folder = new TemporaryDirectory();
        using var stdout = new StringWriter();
        var target = Path.Combine(folder.Path, "existing.json");
        await File.WriteAllTextAsync(target, "original", TestContext.Current.CancellationToken);
        var app = MakeApp(context => CliResults.WriteRowsAsync(context, new FetchXmlRun("<fetch/>", 1, (query, _) =>
        {
            if (query.Contains("page=\"1\"", StringComparison.Ordinal))
                return Task.FromResult(new FetchXmlQueryPage(JArray.Parse("""[{"name":"first"}]"""), true, null));
            if (ReferenceEquals(context.Output, stdout))
                Assert.Contains("first", stdout.ToString());
            throw new HttpRequestException("token-bearing server message");
        }), "dev"));
        using var stderr = new StringWriter();
        string[] args = format == "json" ? ["--include-meta"] : ["--format", "ndjson"];
        var code = await app.RunAsync(["fixture", "run", .. args], stdout, stderr, TestContext.Current.CancellationToken, true);
        Assert.Equal(8, code);
        Assert.Contains(format == "json" ? """{"data":[{"name":"first"}""" : """{"name":"first"}""", stdout.ToString());
        Assert.DoesNotContain("\"meta\"", stdout.ToString());
        using var error = JsonDocument.Parse(stderr.ToString());
        Assert.Equal("network.failed", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.False(error.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean());
        Assert.DoesNotContain("token-bearing", stderr.ToString());
        var fileResult = await RunAsync(app, true, "-o", target, "--format", format);
        Assert.Equal(8, fileResult.Code);
        using var fileError = JsonDocument.Parse(fileResult.Error);
        Assert.True(fileError.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean());
        Assert.Equal("original", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        Assert.Single(Directory.EnumerateFiles(folder.Path));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 3, "auth.token_rejected")]
    [InlineData(HttpStatusCode.Forbidden, 4, "dataverse.forbidden")]
    [InlineData(HttpStatusCode.NotFound, 5, "dataverse.not_found")]
    [InlineData(HttpStatusCode.BadRequest, 7, "dataverse.failed")]
    [InlineData(HttpStatusCode.GatewayTimeout, 8, "network.timeout")]
    [InlineData(HttpStatusCode.Conflict, 10, "dataverse.conflict")]
    [InlineData(HttpStatusCode.TooManyRequests, 7, "dataverse.throttled")]
    public async Task MapsHttpStatusWithoutEmittingRemoteExceptionText(HttpStatusCode status, int expected, string errorCode)
    {
        var response = await RunAsync(MakeApp(_ => throw new HttpRequestException("sensitive", null, status)), true);
        Assert.Equal(expected, response.Code);
        Assert.Empty(response.Output);
        Assert.DoesNotContain("sensitive", response.Error);
        using var json = JsonDocument.Parse(response.Error);
        var error = json.RootElement.GetProperty("error");
        Assert.Equal(errorCode, error.GetProperty("code").GetString());
        Assert.Equal((int)status, error.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task HandlesCancellationFileErrorsAndBrokenOutputWithoutLeakingDetails()
    {
        var app = MakeApp(context => CliResults.WriteRowsAsync(context, Fixture(), "dev"));
        using var output = new BrokenWriter();
        using var error = new StringWriter();
        Assert.Equal(1, await app.RunAsync(["fixture", "run"], output, error, TestContext.Current.CancellationToken, true));
        Assert.Contains("output.broken_pipe", error.ToString());
        Assert.DoesNotContain("sensitive", error.ToString());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(130, await app.RunAsync(["fixture", "run"], TextWriter.Null, TextWriter.Null, cancelled.Token, true));
        using var directory = new TemporaryDirectory();
        var absent = await RunAsync(app, true, "-o", Path.Combine(directory.Path, "absent", "rows.json"));
        Assert.Equal(5, absent.Code);
        Assert.Empty(absent.Output);
        Assert.Contains("file.not_found", absent.Error);
    }

    private static FetchXmlRun Fixture(string rows = Rows) =>
        new("<fetch/>", 5, (_, _) => Task.FromResult(new FetchXmlQueryPage(JArray.Parse(rows), false, null)));

    private static CliApplication MakeApp(Func<CommandContext, Task> execute) =>
        new("1.0.0", [new("fixture", "Fixture.", [new("run", "Run.", [], [], execute, CliOutput.Tabular)], "Tests")]);

    private static async Task<(int Code, string Output, string Error)> RunAsync(CliApplication app, bool redirected,
        params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await app.RunAsync(["fixture", "run", .. args], output, error, TestContext.Current.CancellationToken, redirected);
        return (code, output.ToString(), error.ToString());
    }

    private sealed class BrokenWriter : StringWriter
    {
        public override void Write(char value) => throw new IOException("sensitive",
            OperatingSystem.IsWindows() ? unchecked((int)0x8007006d) : 32);
    }
}
