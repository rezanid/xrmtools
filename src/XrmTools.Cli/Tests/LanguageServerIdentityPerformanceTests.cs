using System.Diagnostics;
using System.Text.Json;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Cli.FetchXml;
using XrmTools.Cli.Sql;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed class LanguageServerIdentityPerformanceTests
{
    [Fact]
    public async Task MeasureWarmCompletion()
    {
        if (Environment.GetEnvironmentVariable("XRMTOOLS_MEASURE_LSP") != "1") return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        foreach (var language in new[] { "sql", "fetchxml" })
        {
            await MeasureAsync(language, false, timeout.Token);
            foreach (bool revisionChecks in new[] { false, true, true, false })
                await MeasureAsync(language, revisionChecks, timeout.Token);
        }
    }

    private static async Task MeasureAsync(string language, bool revisionChecks, CancellationToken token)
    {
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var clientTransport = clientStream;
        using var serverTransport = serverStream;
        int loads = 0;
        Task<DataverseTableSuggestion[]> Load(ODataEnvironment _, CancellationToken __)
        {
            Interlocked.Increment(ref loads);
            return Task.FromResult(Enumerable.Range(0, 100)
                .Select(index => new DataverseTableSuggestion($"table{index:D3}")).ToArray());
        }
        Func<string, AuthenticationRevision>? revisionProvider = revisionChecks ? revisions.ForProfile : null;
        var server = language == "sql"
            ? SqlLanguageServer.RunAsync(serverStream, serverStream, Load,
                (_, _, _) => throw new InvalidOperationException("No table details expected."), token,
                revisions: revisionProvider)
            : FetchXmlLanguageServer.RunAsync(serverStream, serverStream, token, Load, revisions: revisionProvider);
        using var formatter = new SystemTextJsonFormatter();
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new { }, token);
        string uri = $"file:///performance.{language}";
        string prefix = language == "sql" ? "SELECT * FROM " : "<fetch><entity name='";
        string text = language == "sql" ? prefix : prefix + "' /></fetch>";
        await client.NotifyWithParameterObjectAsync($"xrmtools/{language}/setEnvironment",
            new { name = "Dev", organizationUrl = "https://contoso.crm.dynamics.com/" });
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri, version = 1, text } });
        for (int i = 0; i < 1500; i++) await CompleteAsync();
        var samples = new double[1000];
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < samples.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await CompleteAsync();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        Array.Sort(samples);
        Assert.Equal(1, Volatile.Read(ref loads));
        Console.WriteLine($"{language}, revisions={revisionChecks}: p50={samples[500]:F3} ms, " +
            $"p95={samples[949]:F3} ms, allocations={bytes / samples.Length:N0} B/op, loads={loads}");
        await client.InvokeWithCancellationAsync("shutdown", [], token);
        await client.NotifyAsync("exit");
        await server.WaitAsync(token);

        async Task CompleteAsync()
        {
            var result = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
                new { textDocument = new { uri }, position = new { line = 0, character = prefix.Length } }, token);
            Assert.Equal(100, result.GetArrayLength());
        }
    }
}
