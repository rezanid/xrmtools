using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Nerdbank.Streams;
using XrmTools.Connections;

namespace XrmTools.Cli.Tests;

public sealed partial class ODataLanguageServerTests
{
    [Fact]
    public async Task MeasureLspSerialization()
    {
        if (Environment.GetEnvironmentVariable("XRMTOOLS_MEASURE_LSP") != "1") return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        const string uri = "file:///benchmark.odata";
        const string query = "GET /accounts?$select=";
        var document = new { uri, version = 1, text = query + MetadataReadyProbe };
        var completion = new { textDocument = new { uri }, position = new { line = 0, character = query.Length } };
        var initialize = new { capabilities = new { } };
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "xrmtools.exe" : "xrmtools");

        var startup = new double[15];
        var firstCompletion = new double[startup.Length];
        for (int i = -1; i < startup.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            using var process = Process.Start(new ProcessStartInfo(executable)
            {
                ArgumentList = { "odata", "lsp", "--stdio" },
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            }) ?? throw new InvalidOperationException("Failed to start the OData language server.");
            try
            {
                var input = process.StandardInput.BaseStream;
                var output = process.StandardOutput.BaseStream;
                await RequestAsync(input, output, "initialize", initialize);
                if (i >= 0) startup[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                await NotifyAsync(input, "textDocument/didOpen", new { textDocument = new { uri, version = 1, text = "GET /accounts?$se" } });
                await ReadDiagnosticsAsync(output, uri, token);
                start = Stopwatch.GetTimestamp();
                var result = await RequestAsync(input, output, "textDocument/completion",
                    new { textDocument = new { uri }, position = new { line = 0, character = "GET /accounts?$se".Length } });
                if (i >= 0) firstCompletion[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.Single(result.GetProperty("items").EnumerateArray());
                await RequestAsync(input, output, "shutdown");
                await NotifyAsync(input, "exit");
                await process.WaitForExitAsync(token);
                Assert.Equal(0, process.ExitCode);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }

        string columns = string.Concat(Enumerable.Range(0, 100).Select(i => $"<Property Name=\"column{i:D3}\" Type=\"Edm.String\" />"));
        using var metadata = new MemoryStream(Encoding.UTF8.GetBytes($"""
            <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">
              <edmx:DataServices><Schema Namespace="Microsoft.Dynamics.CRM" xmlns="http://docs.oasis-open.org/odata/ns/edm">
                <EntityType Name="account">{columns}</EntityType>
                <EntityContainer Name="Default"><EntitySet Name="accounts" EntityType="Microsoft.Dynamics.CRM.account" /></EntityContainer>
              </Schema></edmx:DataServices>
            </edmx:Edmx>
            """));
        var schema = await DataverseODataSchema.ReadAsync(metadata, token);
        var (client, server) = FullDuplexStream.CreatePair();
        using var clientStream = client;
        using var serverStream = server;
        using var directory = new TemporaryDirectory();
        using var revisions = new AuthenticationRevisionStore(directory.Path);
        bool measureRevisions = Environment.GetEnvironmentVariable("XRMTOOLS_MEASURE_LSP_REVISIONS") == "1";
        int metadataLoads = 0;
        var running = ODataLanguageServer.RunAsync(server, server, token, (_, _) =>
        {
            Interlocked.Increment(ref metadataLoads);
            return Task.FromResult(schema);
        }, revisions: measureRevisions ? Fakes.EditorRevisions(revisions) : null);
        await RequestAsync(client, client, "initialize", initialize);
        await NotifyAsync(client, "xrmtools/odata/setEnvironment", new { name = "bench", organizationUrl = "https://bench.example.invalid" });
        await NotifyAsync(client, "textDocument/didOpen", new { textDocument = document });
        await WaitForMetadataAsync(client, uri, token);
        for (int i = 0; i < 250; i++)
            await CompleteAsync();

        var warm = new double[1000];
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < warm.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            await CompleteAsync();
            warm[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        await RequestAsync(client, client, "shutdown");
        await NotifyAsync(client, "exit");
        await running.WaitAsync(token);
        Assert.Equal(1, Volatile.Read(ref metadataLoads));

        Report("Process start through initialize", startup);
        Report("First completion (query option)", firstCompletion);
        Report("Warm completion (in-memory, 100 columns)", warm);
        Console.WriteLine($"Warm allocation, client + server: {bytes / warm.Length:N0} B/op");
        Console.WriteLine($"Revision checks: {(measureRevisions ? "enabled" : "disabled")}; metadata loads: {metadataLoads}");

        async Task CompleteAsync()
        {
            var result = await RequestAsync(client, client, "textDocument/completion", completion);
            Assert.Equal(100, result.GetProperty("items").GetArrayLength());
        }

        async Task<JsonElement> RequestAsync(Stream input, Stream output, string method, object? parameters = null)
        {
            await SendAsync(input, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
            return (await ReceiveAsync(output, token)).GetProperty("result");
        }

        Task NotifyAsync(Stream input, string method, object? parameters = null) =>
            SendAsync(input, new { jsonrpc = "2.0", method, @params = parameters }, token);

        static void Report(string name, double[] samples)
        {
            Array.Sort(samples);
            Console.WriteLine($"{name}: p50 {samples[samples.Length / 2]:F3} ms, p95 {samples[(int)Math.Ceiling(samples.Length * .95) - 1]:F3} ms (n={samples.Length})");
        }
    }
}
