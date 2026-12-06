using System.Net;
using System.Text;
using System.Text.Json;
using Nerdbank.Streams;
using XrmTools.OData;

namespace XrmTools.Cli.Tests;

public sealed partial class ODataLanguageServerTests
{
    [Fact]
    public async Task ExecutionProtocolKeepsCapturedResponsesInTheServerAndExportsTheFullBody()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var (client, server) = FullDuplexStream.CreatePair();
        await using var clientStream = client;
        await using var serverStream = server;
        var sent = new List<string>();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var large = "{\"id\":42,\"padding\":\"" + new string('x', 350_000) + "\"}";
        var running = ODataLanguageServer.RunAsync(server, server, token, (_, _) =>
            throw new InvalidOperationException("Execution needs no metadata."), createExecutionSession: () => new(
            (_, _, _, _) => Task.FromResult<string?>("principal"),
            async (_, request, requestToken, principal) =>
            {
                Assert.Equal("principal", principal);
                string target = request.RequestUri!.PathAndQuery;
                sent.Add(target);
                if (target.EndsWith("/wait", StringComparison.Ordinal))
                {
                    waiting.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, requestToken);
                }
                string content = target.EndsWith("/first", StringComparison.Ordinal) ? large : "{}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(content, Encoding.UTF8, "application/json")
                };
            }));
        const string prefix = "xrmtools/odata/";
        const string source = "# @name first\nGET /first\n###\n# @if false == true\nGET /skip\n###\n" +
            "# @assert status == 200\nGET /accounts({{first.response.body.$.id}})";
        var document = new ODataRunDocument("buffer", 1, source, null, "dev", "https://dev.example.invalid");
        await CallAsync("initialize", new { });
        var manual = Guid.NewGuid();
        Assert.True((await CallAsync(prefix + "startRun", new ODataStartRun(document, manual, 1, null, 0))).GetBoolean());
        await FinishAsync(manual);

        var preview = await CallAsync(prefix + "runResponse", new ODataRunResponseQuery(document.Session, manual, 0));
        Assert.True(preview.GetProperty("truncated").GetBoolean());
        Assert.True(preview.GetProperty("body").GetString()!.Length < large.Length);
        Assert.Equal(large.Length, preview.GetProperty("contentByteLength").GetInt64());

        var reference = await CallAsync(prefix + "inspectReference", new ODataRunInspect(document, "first.response.body.$.id"));
        Assert.Equal("42", reference.GetProperty("preview").GetString());
        string line = "GET /accounts({{first.response.body.$.i";
        var completion = await CallAsync(prefix + "completeReference", new ODataRunCompleteReference(document, line, line.Length));
        Assert.Contains(completion.EnumerateArray(), item => item.GetProperty("text").GetString() == ".id");

        using var directory = new TestOutputDirectory();
        string destination = Path.Combine(directory.Path, "first.json");
        var saved = await CallAsync(prefix + "exportRun", new ODataRunExport(document.Session, manual, 0, (int)ODataExportTab.Body, destination));
        Assert.Equal(1, saved.GetInt32());
        Assert.Equal(large, await File.ReadAllTextAsync(destination, token));

        var run = Guid.NewGuid();
        Assert.True((await CallAsync(prefix + "startRun", new ODataStartRun(document, run, null, null, 0))).GetBoolean());
        var finished = await FinishAsync(run);
        Assert.Equal(new[] { "Succeeded", "Skipped", "Succeeded" }, finished.GetProperty("rows").EnumerateArray()
            .Select(row => row.GetProperty("state").GetString()));
        Assert.Equal(new[] { "/api/data/v9.2/first", "/api/data/v9.2/first", "/api/data/v9.2/accounts(42)" }, sent);
        var asserted = await CallAsync(prefix + "runResponse", new ODataRunResponseQuery(document.Session, run, 2));
        Assert.True(Assert.Single(asserted.GetProperty("assertions").EnumerateArray()).GetProperty("passed").GetBoolean());

        Assert.False((await CallAsync(prefix + "startRun", new ODataStartRun(document, manual, 1, null, 0))).GetBoolean());

        var changed = document with { Revision = 2, Source = source.Replace("/first", "/changed", StringComparison.Ordinal) };
        var stale = await CallAsync(prefix + "inspectReference", new ODataRunInspect(changed, "first.response.body.$.id"));
        Assert.False(stale.GetProperty("isValue").GetBoolean());
        Assert.False((await CallAsync(prefix + "startRun", new ODataStartRun(document, Guid.NewGuid(), 1, null, 0))).GetBoolean());

        var cancel = Guid.NewGuid();
        var cancellable = changed with { Revision = 3, Source = "GET /wait\n###\nGET /never" };
        Assert.True((await CallAsync(prefix + "startRun", new ODataStartRun(cancellable, cancel, null, null, 0))).GetBoolean());
        await waiting.Task.WaitAsync(token);
        await CallAsync(prefix + "cancelRun", new ODataRunQuery(document.Session, cancel));
        var stopped = await FinishAsync(cancel);
        Assert.Equal(new[] { "Canceled", "Skipped" }, stopped.GetProperty("rows").EnumerateArray()
            .Select(row => row.GetProperty("state").GetString()));
        Assert.DoesNotContain("/api/data/v9.2/never", sent);
        await CallAsync(prefix + "closeExecutionDocument", new ODataSessionKey(document.Session));
        Assert.Equal(JsonValueKind.Null, (await CallAsync(prefix + "runProgress",
            new ODataRunQuery(document.Session, cancel))).ValueKind);

        await CallAsync("shutdown", null);
        await SendAsync(client, new { jsonrpc = "2.0", method = "exit" }, token);
        await running.WaitAsync(token);

        async Task<JsonElement> CallAsync(string method, object? parameters)
        {
            await SendAsync(client, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
            var reply = await ReceiveAsync(client, token);
            Assert.False(reply.TryGetProperty("error", out _), reply.GetRawText());
            return reply.GetProperty("result");
        }

        async Task<JsonElement> FinishAsync(Guid id)
        {
            long after = -1;
            while (true)
            {
                var progress = await CallAsync(prefix + "runProgress", new ODataRunQuery(document.Session, id, after));
                if (!progress.GetProperty("running").GetBoolean()) return progress;
                after = progress.GetProperty("revision").GetInt64();
            }
        }
    }

    private sealed class TestOutputDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("xrm-odata-test-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
