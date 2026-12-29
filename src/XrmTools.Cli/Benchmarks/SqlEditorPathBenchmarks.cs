namespace XrmTools.Cli.Benchmarks;

using System.Net;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using Nerdbank.Streams;
using StreamJsonRpc;
using XrmTools.Cli.Sql;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class SqlEditorPathBenchmarks
{
    private const string Uri = "file:///accounts.xsql";
    private static readonly EnvironmentProfile Profile = new("Bench", new System.Uri("https://bench.crm.dynamics.com/"));
    private static readonly byte[] Metadata = """
        {"EntitySetName":"accounts","Attributes":[{"LogicalName":"name","AttributeType":"String"}]}
        """u8.ToArray();
    private static readonly byte[] Rows = JsonSerializer.SerializeToUtf8Bytes(new
    {
        value = Enumerable.Range(0, 500).Select(index => new { name = $"Account {index:D4}" })
    });

    private BackendHarness backend = null!;
    private JsonRpc client = null!;
    private Task languageServer = null!;
    private Stream clientStream = null!;
    private Stream serverStream = null!;
    private CancellationTokenSource lifetime = null!;
    private SystemTextJsonFormatter formatter = null!;
    private BackendRequest page = null!;

    [Params(false, true)]
    public bool CompactCompletion { get; set; }

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        backend = await BackendHarness.CreateAsync(Profile, (request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.Contains("EntityDefinitions") ? Metadata : Rows)
        }), CancellationToken.None);
        lifetime = new CancellationTokenSource();
        (clientStream, serverStream) = FullDuplexStream.CreatePair();
        var catalog = Enumerable.Range(0, 2000).Select(index => new DataverseTableSuggestion($"custom_table{index:D4}", $"Custom Table {index:D4}", "Standard")).Append(new("account", "Account", "Standard")).ToArray();
        languageServer = SqlLanguageServer.RunAsync(serverStream, serverStream,
            (_, _) => Task.FromResult(catalog),
            (_, _, _) => Task.FromResult(new DataverseTableMetadata([], [], [], EntitySetName: "accounts")), lifetime.Token);
        formatter = new SystemTextJsonFormatter();
        client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();
        await client.InvokeWithParameterObjectAsync<JsonElement>("initialize", new
        {
            capabilities = new { textDocument = new { completion = new
            {
                completionList = new { itemDefaults = CompactCompletion ? new[] { "editRange" } : [] }
            } } }
        });
        await client.NotifyWithParameterObjectAsync("xrmtools/sql/setEnvironment",
            new { name = Profile.Name, organizationUrl = Profile.OrganizationUrl });
        await client.NotifyWithParameterObjectAsync("textDocument/didOpen",
            new { textDocument = new { uri = Uri, version = 1, text = "SELECT name FROM " } });
        if (await CompleteTablesAsync() != 2001) throw new InvalidOperationException("The completion catalog was not warmed.");
        page = await PrepareAsync();
    }

    [Benchmark]
    public async Task<int> CompleteTablesAsync()
    {
        var items = await client.InvokeWithParameterObjectAsync<JsonElement>("textDocument/completion",
            new { textDocument = new { uri = Uri }, position = new { line = 0, character = "SELECT name FROM ".Length } });
        return (CompactCompletion ? items.GetProperty("items") : items).GetArrayLength();
    }

    [Benchmark]
    public async Task<long> PlanAndReadFirstPageAsync() => await ReadPageAsync(await PrepareAsync(), 1);

    [Benchmark]
    public async Task<long> ReadThreePagesAsync()
    {
        long bytes = 0;
        for (int number = 1; number <= 3; number++) bytes += await ReadPageAsync(page, number);
        return bytes;
    }

    private async Task<BackendRequest> PrepareAsync()
    {
        var reply = await backend.CallAsync(new()
        {
            Operation = "sql.plan", ProfileId = backend.ProfileId, Sql = "SELECT name FROM account ORDER BY name"
        });
        var plan = reply.SqlPlan ?? throw new InvalidOperationException(reply.Message);
        return new()
        {
            Operation = "sql.page", ProfileId = backend.ProfileId, OrganizationUrl = Profile.OrganizationUrl.AbsoluteUri,
            FetchXml = plan.Translation.FetchXml, EntitySet = plan.EntitySet, Columns = plan.Columns.Select(c => c.Name).ToArray()
        };
    }

    private async Task<long> ReadPageAsync(BackendRequest request, int number)
    {
        using var buffer = new MemoryStream();
        request = request with { FetchXml = request.FetchXml!.Insert("<fetch".Length, $" count=\"500\" page=\"{number}\"") };
        if (await backend.TransferAsync(request, null, buffer) != 200) throw new InvalidOperationException("Page download failed.");
        return buffer.Length;
    }

    [GlobalCleanup]
    public async Task CleanUpAsync()
    {
        await client.InvokeWithCancellationAsync("shutdown", [], lifetime.Token);
        await client.NotifyAsync("exit");
        await languageServer;
        client.Dispose();
        formatter.Dispose();
        serverStream.Dispose();
        clientStream.Dispose();
        lifetime.Dispose();
        await backend.DisposeAsync();
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
