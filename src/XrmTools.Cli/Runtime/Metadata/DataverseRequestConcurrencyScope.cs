namespace XrmTools.Runtime.Metadata;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

internal sealed class DataverseRequestConcurrencyScope(int maximumConcurrency, CancellationToken cancellationToken) : IDisposable
{
    private readonly object gate = new();
    private TaskCompletionSource changed = NewSignal();
    private int limit = maximumConcurrency;
    private int active;
    private bool disposed;

    public CancellationToken CancellationToken { get; } = cancellationToken;

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (active < limit)
                {
                    active++;
                    return new Permit(this);
                }
                wait = changed.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void ObserveDopHint(HttpResponseHeaders headers)
    {
        int? hint = ReadDopHint(headers);
        if (hint is null)
            return;
        lock (gate)
        {
            if (disposed || hint >= limit)
                return;
            limit = hint.Value;
            Pulse();
        }
    }

    internal static int? ReadDopHint(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("x-ms-dop-hint", out var values))
            return null;
        foreach (var value in values)
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hint) && hint > 0)
                return hint;
        return null;
    }

    private void Release()
    {
        lock (gate)
        {
            if (active <= 0)
                throw new InvalidOperationException("A Dataverse request permit was released more than once.");
            active--;
            Pulse();
        }
    }

    private void Pulse()
    {
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            Pulse();
        }
    }

    private sealed class Permit(DataverseRequestConcurrencyScope owner) : IDisposable
    {
        private DataverseRequestConcurrencyScope? owner = owner;

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
    }
}

internal sealed class DataverseRequestLeaseContent : HttpContent
{
    private readonly HttpContent inner;
    private readonly CancellationToken requestToken;
    private IDisposable? permit;
    private IDisposable? cancellationSource;

    public DataverseRequestLeaseContent(HttpContent inner, IDisposable permit, CancellationToken requestToken,
        IDisposable? cancellationSource)
    {
        this.inner = inner;
        this.permit = permit;
        this.requestToken = requestToken;
        this.cancellationSource = cancellationSource;
        foreach (var header in inner.Headers)
            Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        inner.ReadAsStreamAsync(requestToken);

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        inner.ReadAsStreamAsync(requestToken);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
        CancellationToken cancellationToken)
    {
        await using var source = await inner.ReadAsStreamAsync(requestToken).ConfigureAwait(false);
        await source.CopyToAsync(stream, requestToken).ConfigureAwait(false);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, requestToken);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { inner.Dispose(); }
            finally
            {
                Interlocked.Exchange(ref permit, null)?.Dispose();
                Interlocked.Exchange(ref cancellationSource, null)?.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
