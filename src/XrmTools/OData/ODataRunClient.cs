#nullable enable
namespace XrmTools.OData;

using StreamJsonRpc;
using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;

[Export]
internal sealed class ODataRunClient
{
    private JsonRpc? connection;
    private readonly object gate = new();
    private TaskCompletionSource<JsonRpc> ready = NewConnectionSignal();

    public JsonRpc? Connection => Volatile.Read(ref connection);

    public void Attach(JsonRpc rpc)
    {
        lock (gate)
        {
            Volatile.Write(ref connection, rpc);
            ready.TrySetResult(rpc);
        }
    }

    public void Detach(JsonRpc rpc)
    {
        lock (gate)
        {
            if (!ReferenceEquals(connection, rpc)) return;
            Volatile.Write(ref connection, null);
            ready = NewConnectionSignal();
        }
    }

    public async Task<JsonRpc?> WaitForConnectionAsync(CancellationToken token)
    {
        Task<JsonRpc> waiting;
        lock (gate)
        {
            if (connection is not null) return connection;
            waiting = ready.Task;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delay = Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
        bool connected = await Task.WhenAny(waiting, delay).ConfigureAwait(false) == waiting;
        timeout.Cancel();
        token.ThrowIfCancellationRequested();
        return connected ? Connection : null;
    }

    private static TaskCompletionSource<JsonRpc> NewConnectionSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Task<T> CallAsync<T>(JsonRpc rpc, string method, object parameters, CancellationToken token) =>
        rpc.InvokeWithParameterObjectAsync<T>("xrmtools/odata/" + method, parameters, token);

    public static Task NotifyAsync(JsonRpc rpc, string method, object parameters) =>
        rpc.NotifyWithParameterObjectAsync("xrmtools/odata/" + method, parameters);
}
