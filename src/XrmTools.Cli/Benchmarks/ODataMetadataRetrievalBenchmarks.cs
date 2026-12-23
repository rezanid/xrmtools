namespace XrmTools.Cli.Benchmarks;

using System.Net;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

[MemoryDiagnoser]
[Config(typeof(TailLatency))]
public class ODataMetadataRetrievalBenchmarks
{
    private static readonly EnvironmentProfile Profile = new("Bench", new Uri("https://bench.crm.dynamics.com/"));
    private byte[] csdl = null!;
    private DataverseODataSchema warmSchema = null!;
    private ODataUrlSyntax warmSyntax = null!;
    private const string WarmTarget = "/entity0?$expand=nav0($select=property0)";

    [Params(100, 500)]
    public int EntityCount { get; set; }

    private HttpClient directHttp = null!;
    private HttpClient runtimeHttp = null!;
    private BackendConnections directConnections = null!;
    private BackendConnections runtimeConnections = null!;
    private PayloadHandler directHandler = null!;
    private PayloadHandler runtimeHandler = null!;

    [GlobalSetup]
    public async Task SetUpAsync()
    {
        var xml = new StringBuilder(
            """<edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx"><edmx:DataServices><Schema Namespace="Benchmark" xmlns="http://docs.oasis-open.org/odata/ns/edm">""");
        for (int entity = 0; entity < EntityCount; entity++)
        {
            xml.Append($"""<EntityType Name="entity{entity}">""");
            xml.Append($"""<Key><PropertyRef Name="property0"/></Key>""");
            for (int property = 0; property < 25; property++)
                xml.Append($"""<Property Name="property{property}" Type="{(property % 5 == 0 ? "Edm.Guid" : "Edm.String")}" />""");
            if (entity + 1 < EntityCount)
                xml.Append($"""<NavigationProperty Name="nav{entity}" Type="Collection(Benchmark.entity{entity + 1})" />""");
            xml.Append("</EntityType>");
        }
        for (int operation = 0; operation < 20; operation++)
        {
            xml.Append($"""<Function Name="Function{operation}"><Parameter Name="Size" Type="Edm.Int32"/><ReturnType Type="Edm.Guid"/></Function>""");
            xml.Append($"""<Action Name="Action{operation}"><Parameter Name="Reason" Type="Edm.String"/></Action>""");
        }
        xml.Append("""<EntityContainer Name="Default">""");
        for (int entity = 0; entity < EntityCount; entity++)
            xml.Append($"""<EntitySet Name="entity{entity}" EntityType="Benchmark.entity{entity}" />""");
        for (int operation = 0; operation < 20; operation++)
        {
            xml.Append($"""<FunctionImport Name="Function{operation}" Function="Benchmark.Function{operation}"/>""");
            xml.Append($"""<ActionImport Name="Action{operation}" Action="Benchmark.Action{operation}"/>""");
        }
        xml.Append("</EntityContainer></Schema></edmx:DataServices></edmx:Edmx>");
        csdl = Encoding.UTF8.GetBytes(xml.ToString());

        directHandler = new(csdl);
        runtimeHandler = new(csdl);
        directHttp = new HttpClient(directHandler);
        runtimeHttp = new HttpClient(runtimeHandler);
        directConnections = new(directHttp, _ => new BackendAuthentication());
        runtimeConnections = new(runtimeHttp, _ => new BackendAuthentication());

        var direct = await ReadDirectAsync();
        var runtime = await new DataverseMetadataSession(Profile, runtimeConnections, CancellationToken.None).GetODataSchemaAsync();
        if (!direct.EntitySets.AsSpan().SequenceEqual(runtime.EntitySets))
            throw new InvalidOperationException("The legacy and Runtime metadata loaders returned different schemas.");
        warmSchema = runtime;
        warmSyntax = ODataUrlSyntax.Parse(WarmTarget);
        directHandler.Reset();
        runtimeHandler.Reset();
        Console.WriteLine($"Synthetic OData CSDL: entities={EntityCount}, payload={csdl.Length:N0} bytes; both loaders issue one request per cold operation.");
    }

    [Benchmark(Baseline = true)]
    public async Task<int> DirectMetadataLoaderAsync() => (await ReadDirectAsync()).EntitySets.Length;

    [Benchmark]
    public async Task<int> RuntimeMetadataSessionAsync() =>
        (await new DataverseMetadataSession(Profile, runtimeConnections, CancellationToken.None).GetODataSchemaAsync()).EntitySets.Length;

    [Benchmark]
    public int WarmNestedExpansionCompletion()
    {
        var context = ODataSemanticCompletion.FindContext(warmSyntax, WarmTarget, WarmTarget.Length,
            new Uri("https://bench.example.invalid"));
        return context?.GetItems(warmSchema, WarmTarget, WarmTarget.Length).Length ?? 0;
    }

    [Benchmark]
    public int RepeatedEditingCompletion()
    {
        int count = 0;
        for (int edit = 0; edit < 5; edit++)
        {
            string target = $"/entity0?$expand=nav0($select=property{edit})";
            var syntax = ODataUrlSyntax.Parse(target);
            var context = ODataSemanticCompletion.FindContext(syntax, target, target.Length,
                new Uri("https://bench.example.invalid"));
            count += context?.GetItems(warmSchema, target, target.Length).Length ?? 0;
        }
        return count;
    }

    [Benchmark]
    public async Task<int> ColdNestedExpansionWithRuntimeLoadAsync()
    {
        var schema = await new DataverseMetadataSession(Profile, runtimeConnections, CancellationToken.None).GetODataSchemaAsync();
        var context = ODataSemanticCompletion.FindContext(warmSyntax, WarmTarget, WarmTarget.Length,
            new Uri("https://bench.example.invalid"));
        return context?.GetItems(schema, WarmTarget, WarmTarget.Length).Length ?? 0;
    }

    [GlobalCleanup]
    public void CleanUp()
    {
        Console.WriteLine($"Synthetic CSDL requests: direct={directHandler.RequestCount}, Runtime={runtimeHandler.RequestCount}; " +
            $"payload per request={csdl.Length:N0} bytes.");
        directHttp.Dispose();
        runtimeHttp.Dispose();
    }

    private async Task<DataverseODataSchema> ReadDirectAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(DataverseWebApi.ApiRoot + "$metadata", UriKind.Relative));
        request.Headers.Accept.ParseAdd("application/xml");
        using var response = await directConnections.SendAsync(Profile, request, CancellationToken.None, null, null);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(CancellationToken.None);
        return await DataverseODataSchema.ReadAsync(body, CancellationToken.None);
    }

    private sealed class PayloadHandler(byte[] payload) : HttpMessageHandler
    {
        private int requestCount;
        public int RequestCount => Volatile.Read(ref requestCount);
        public void Reset() => Interlocked.Exchange(ref requestCount, 0);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref requestCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }

    private sealed class TailLatency : ManualConfig
    {
        public TailLatency() => AddColumn(StatisticColumn.P95);
    }
}
