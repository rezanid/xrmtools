using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using XrmTools;
using XrmTools.Environments;
using XrmTools.WebApi;
using static XrmTools.Cli.Benchmarks.ExplorerBenchmarkFixture;

if (args.Length != 4)
    throw new ArgumentException("Expected: dotnet-host worker-assembly scale stub-delay-ms");

var scale = int.Parse(args[2]);
var delay = int.Parse(args[3]);
if (scale is not (1 or 10) || delay is not (0 or 20))
    throw new ArgumentException("Expected scale 1 or 10 and delay 0 or 20.");

AppDomain.MonitoringIsEnabled = true;
var metricsName = "xrmtools-bench-metrics-" + Guid.NewGuid().ToString("N");
var settings = new ProcessStartInfo(args[0], $"\"{args[1]}\" --explorer-worker {metricsName} {scale} {delay}")
{
    UseShellExecute = false, CreateNoWindow = true,
    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
};
using var process = Process.Start(settings) ?? throw new InvalidOperationException("Could not start the worker.");
using var backend = new CliBackendClient();
try
{
    // Install the worker in the production client once. Visual Studio's options and
    // bundled runtime discovery are outside this standalone benchmark.
    const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    var sessionType = typeof(CliBackendClient).GetNestedType("Session", BindingFlags.NonPublic)!;
    process.ErrorDataReceived += (_, error) => { if (error.Data is { } line) Console.Error.WriteLine(line); };
    var session = Activator.CreateInstance(sessionType, process);
    typeof(CliBackendClient).GetField("session", privateInstance)!.SetValue(backend, session);

    using var metrics = await MetricsPipe.ConnectAsync(metricsName, process);
    using var metricsReader = new BinaryReader(metrics);
    var transport = new CliWebApiTransport(backend);
    var environment = new DataverseEnvironment(Profile, new Uri(Organization));
    var readMetadata = (ReadExplorerMetadata)typeof(CliWebApiTransport)
        .GetMethod("ReadExplorerAsync", privateInstance)!.MakeGenericMethod(typeof(DataverseTableMetadata))
        .CreateDelegate(typeof(ReadExplorerMetadata), transport);
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var token = timeout.Token;

    var relay = await RelaysAsync();
    var combined = await CombinedAsync();
    var type = ExplorerMetadataJson.Default.ExplorerTableChildren;
    if (combined.Metadata.Columns.Length != 100 * scale || combined.Metadata.Relations.Length != 10 * scale ||
        combined.Metadata.Keys.Length != 1 || combined.Forms.Length != 10 * scale || combined.Views.Length != 20 * scale ||
        JsonSerializer.Serialize(relay, type) != JsonSerializer.Serialize(combined, type))
        throw new InvalidOperationException("The two paths returned different data.");

    for (var i = 0; i < 80; i++)
    {
        await RelaysAsync();
        await CombinedAsync();
    }

    Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, scale {scale}, stub delay {delay} ms");
    const int blocks = 6;
    const int iterations = 100;
    var relaySamples = new double[blocks * iterations];
    var combinedSamples = new double[relaySamples.Length];
    var relayAllocation = new Allocation(0, 0);
    var combinedAllocation = new Allocation(0, 0);

    for (var block = 0; block < blocks; block++)
    {
        if (block % 2 == 0)
        {
            relayAllocation += await MeasureAsync(RelaysAsync, relaySamples, block * iterations);
            combinedAllocation += await MeasureAsync(CombinedAsync, combinedSamples, block * iterations);
        }
        else
        {
            combinedAllocation += await MeasureAsync(CombinedAsync, combinedSamples, block * iterations);
            relayAllocation += await MeasureAsync(RelaysAsync, relaySamples, block * iterations);
        }
    }
    Console.WriteLine("Path,Median us,P95 us,Framework B/op,CLI B/op,Total B/op");
    Print("Parallel relays", relaySamples, relayAllocation);
    Print("Combined backend", combinedSamples, combinedAllocation);

    async Task<ExplorerTableChildren> RelaysAsync()
    {
        var metadata = readMetadata("explorer.tableMetadata", environment, Table,
            ExplorerMetadataJson.Default.DataverseTableMetadata, token, null);
        var forms = ReadSummaryAsync(Forms, SummaryJson.Default.SummaryExplorerForm);
        var views = ReadSummaryAsync(Views, SummaryJson.Default.SummaryExplorerView);
        await Task.WhenAll(metadata, forms, views);
        return new ExplorerTableChildren(await metadata, await forms, await views);
    }

    Task<ExplorerTableChildren> CombinedAsync() => transport.ReadTableChildrenAsync(environment, Table, token);

    async Task<T[]> ReadSummaryAsync<T>(string path, JsonTypeInfo<Summary<T>> summaryType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        using var response = await transport.SendAsync(environment, request, token);
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync();
        return (await JsonSerializer.DeserializeAsync(body, summaryType, token))?.Value
            ?? throw new InvalidOperationException("The worker returned no summaries.");
    }

    async Task<Allocation> MeasureAsync(Func<Task<ExplorerTableChildren>> operation, double[] samples, int start)
    {
        var before = Snapshot();
        for (var i = start; i < start + iterations; i++)
        {
            var began = Stopwatch.GetTimestamp();
            await operation();
            samples[i] = (Stopwatch.GetTimestamp() - began) * (1_000_000d / Stopwatch.Frequency);
        }
        var after = Snapshot();
        return new Allocation(after.Framework - before.Framework, after.Cli - before.Cli);
    }

    Allocation Snapshot()
    {
        metrics.WriteByte(1);
        metrics.Flush();
        var cli = metricsReader.ReadInt64();
        return new Allocation(AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize, cli);
    }

    static void Print(string path, double[] samples, Allocation allocation)
    {
        Array.Sort(samples);
        var median = (samples[samples.Length / 2 - 1] + samples[samples.Length / 2]) / 2;
        var p95 = samples[(int)Math.Ceiling(samples.Length * .95) - 1];
        Console.WriteLine(FormattableString.Invariant(
            $"{path},{median:F1},{p95:F1},{allocation.Framework / samples.Length},{allocation.Cli / samples.Length},{(allocation.Framework + allocation.Cli) / samples.Length}"));
    }
}
finally
{
    if (!process.HasExited)
    {
        process.StandardInput.Close();
        if (!process.WaitForExit(5000)) process.Kill();
    }
}

internal delegate Task<DataverseTableMetadata> ReadExplorerMetadata(string operation, DataverseEnvironment environment,
    string table, JsonTypeInfo<DataverseTableMetadata> type, CancellationToken token, Guid? solutionId);

internal readonly record struct Allocation(long Framework, long Cli)
{
    public static Allocation operator +(Allocation left, Allocation right) =>
        new(left.Framework + right.Framework, left.Cli + right.Cli);
}

internal static class MetricsPipe
{
    public static async Task<NamedPipeClientStream> ConnectAsync(string name, Process worker)
    {
        var timer = Stopwatch.StartNew();
        while (!worker.HasExited && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            // Match the VSIX relay's direct open because WaitNamedPipe can time out
            // in restricted Windows hosts even when the pipe is already listening.
            const uint genericReadWrite = 0xc0000000;
            const uint openExisting = 3;
            const uint overlappedWithIdentification = 0x40110000;
            var handle = CreateFile(@"\\.\pipe\" + name, genericReadWrite, 0,
                IntPtr.Zero, openExisting, overlappedWithIdentification, IntPtr.Zero);
            if (!handle.IsInvalid)
                return new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle);
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error != 2 && error != 231)
                throw new Win32Exception(error, "Could not open the benchmark metrics pipe.");
            await Task.Delay(20);
        }
        throw new InvalidOperationException(worker.HasExited
            ? $"The benchmark worker exited with code {worker.ExitCode}."
            : "Timed out waiting for the benchmark metrics pipe.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateFile(string path, uint access, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flags, IntPtr template);
}

internal sealed record Summary<T>(T[] Value);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Summary<ExplorerForm>))]
[JsonSerializable(typeof(Summary<ExplorerView>))]
internal sealed partial class SummaryJson : JsonSerializerContext;
