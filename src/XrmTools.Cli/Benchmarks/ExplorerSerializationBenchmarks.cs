using System.IO.Pipes;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using XrmTools.Environments;

namespace XrmTools.Cli.Benchmarks;

[MemoryDiagnoser]
public class ExplorerSerializationBenchmarks
{
    private NamedPipeServerStream sender = null!;
    private NamedPipeClientStream receiver = null!;
    private MemoryStream input = null!;
    private byte[] received = null!;

    [Params(1, 10)]
    public int Scale { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        var fixture = new ExplorerTableChildren(new([], [], []),
            Enumerable.Range(0, 10 * Scale).Select(i => new ExplorerForm(Guid.NewGuid(), $"Form {i}",
                "Example form description", 2, 1, 1, i == 0, DateTimeOffset.UnixEpoch, $"form{i}")).ToArray(),
            Enumerable.Range(0, 20 * Scale).Select(i => new ExplorerView(Guid.NewGuid(), $"View {i}",
                "Example view description", 0, false, i == 0, DateTime.UnixEpoch)).ToArray());
        var type = ExplorerMetadataJson.Default.ExplorerTableChildren;
        var payload = JsonSerializer.SerializeToUtf8Bytes(fixture, type);
        input = new MemoryStream(payload, writable: false);
        received = new byte[payload.Length];

        var name = $"xrmtools-bench-{Guid.NewGuid():N}";
        sender = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        receiver = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        await Task.WhenAll(sender.WaitForConnectionAsync(), receiver.ConnectAsync());

        // The relay and reserialization must put identical bytes on the pipe.
        await ForwardAsync();
        if (!received.AsSpan().SequenceEqual(payload)) throw new InvalidOperationException("The relay changed the payload.");
        await DeserializeAndForwardAsync();
        if (!received.AsSpan().SequenceEqual(payload)) throw new InvalidOperationException("Reserialization changed the payload.");
        Console.WriteLine($"Payload: {payload.Length:N0} bytes");
    }

    [Benchmark(Baseline = true)]
    public async Task<int> ForwardRawAsync()
    {
        await ForwardAsync();
        return DecodeAtClient();
    }

    [Benchmark]
    public async Task<int> ParseAndReserializeAsync()
    {
        await DeserializeAndForwardAsync();
        return DecodeAtClient();
    }

    private async Task ForwardAsync()
    {
        input.Position = 0;
        var read = receiver.ReadExactlyAsync(received);
        await input.CopyToAsync(sender);
        await read;
    }

    private async Task DeserializeAndForwardAsync()
    {
        input.Position = 0;
        var type = ExplorerMetadataJson.Default.ExplorerTableChildren;
        var model = await JsonSerializer.DeserializeAsync(input, type);
        var read = receiver.ReadExactlyAsync(received);
        await JsonSerializer.SerializeAsync(sender, model, type);
        await read;
    }

    private int DecodeAtClient()
    {
        var model = JsonSerializer.Deserialize(received.AsSpan(), ExplorerMetadataJson.Default.ExplorerTableChildren)!;
        return model.Forms.Length + model.Views.Length;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        receiver?.Dispose();
        sender?.Dispose();
        input?.Dispose();
    }
}
