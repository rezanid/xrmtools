using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using XrmTools.Cli.TestSupport;
using XrmTools.Connections;
using static XrmTools.Cli.Benchmarks.ExplorerBenchmarkFixture;

namespace XrmTools.Cli.Benchmarks;

internal static class ExplorerBenchmarkWorker
{
    public static async Task RunAsync(string metricsPipe, int scale, int delay)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Attributes = Enumerable.Range(0, 100 * scale).Select(i => new
            {
                LogicalName = $"column{i:000}", AttributeType = "String",
                DisplayName = new { UserLocalizedLabel = new { Label = $"Column {i}" } }
            }),
            ManyToOneRelationships = Enumerable.Range(0, 10 * scale).Select(i => new
            {
                SchemaName = $"account_relation_{i}", ReferencedEntity = "contact", ReferencingEntity = "account"
            }),
            Keys = new[] { new { LogicalName = "account_key", KeyAttributes = new[] { "column000" } } }
        });
        var forms = JsonSerializer.SerializeToUtf8Bytes(new
        {
            value = Enumerable.Range(0, 10 * scale).Select(i => new
            {
                formid = Guid.NewGuid(), name = $"Form {i}", description = "Account form",
                type = 2, formpresentation = 1, formactivationstate = 1,
                isdefault = i == 0, publishedon = DateTimeOffset.UnixEpoch, uniquename = $"form{i}"
            })
        });
        var views = JsonSerializer.SerializeToUtf8Bytes(new
        {
            value = Enumerable.Range(0, 20 * scale).Select(i => new
            {
                savedqueryid = Guid.NewGuid(), name = $"View {i}", description = "Account view",
                querytype = 0, isquickfindquery = false, isdefault = i == 0, modifiedon = DateTime.UnixEpoch
            })
        });

        using var lifetime = new CancellationTokenSource();
        using var metrics = new NamedPipeServerStream(metricsPipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        var metricsTask = ReportMetricsAsync(metrics, lifetime.Token);
        var profile = new EnvironmentProfile(Profile, new Uri(Organization));
        var folder = Directory.CreateTempSubdirectory("xrmtools-explorer-bench-");
        try
        {
            var profiles = new FileEnvironmentProfileStore(folder.FullName);
            await profiles.AddAsync(profile, lifetime.Token);
            using var http = new HttpClient(new StubDataverseHandler(RespondAsync));
            var authentication = new BackendAuthentication();
            var server = new BackendServer(profiles, new BackendConnections(http, _ => authentication),
                (_, _, _, _, _) => throw new InvalidOperationException("Unexpected interactive sign-in."),
                BackendHarness.RestrictedPipesAvailable.Value ? null : (name, direction) =>
                    new NamedPipeServerStream(name, direction, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous));
            using var input = new StreamReader(Console.OpenStandardInput());
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            await server.RunAsync(input, output, lifetime.Token);
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await metricsTask; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally { folder.Delete(recursive: true); }
        }

        async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (delay != 0) await Task.Delay(delay, token);
            var uri = request.RequestUri!;
            var contents = Uri.UnescapeDataString(uri.PathAndQuery) switch
            {
                Forms => forms,
                Views => views,
                var path when path.StartsWith("/api/data/v9.2/EntityDefinitions(LogicalName='account')?$select=LogicalName&$expand=",
                    StringComparison.Ordinal) => metadata,
                _ => throw new InvalidOperationException($"Unexpected benchmark request: {uri}")
            };
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(contents) };
        }
    }

    private static async Task ReportMetricsAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        // The size read happens outside each timed sample, once per measurement block.
        var signal = new byte[1];
        var response = new byte[sizeof(long)];
        while (await pipe.ReadAsync(signal, token) != 0)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(response, GC.GetTotalAllocatedBytes(precise: true));
            await pipe.WriteAsync(response, token);
        }
    }
}
