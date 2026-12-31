using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XrmTools.Runtime.Metadata;

namespace XrmTools.Cli.LiveTests;

public enum LiveRequestKind { Authentication, Dataverse }

/// <summary>One recorded request. Paths omit query strings, and GUID segments are masked.</summary>
public sealed class LiveRequest(LiveRequestKind kind, string method, string path, int requestTargetBytes)
{
    public LiveRequestKind Kind { get; } = kind;
    public string Method { get; } = method;
    public string Path { get; } = path;
    public int RequestTargetBytes { get; } = requestTargetBytes;
    public int Status { get; internal set; }
    public TimeSpan HeadersTime { get; internal set; }
    public TimeSpan BodyTime { get; internal set; }
    public long BodyBytes { get; internal set; }
    public int? DopHint { get; internal set; }
    internal long StartedAtTimestamp { get; } = Stopwatch.GetTimestamp();
    private long completedAtTimestamp;
    internal long CompletedAtTimestamp => Volatile.Read(ref completedAtTimestamp);

    internal void Complete() =>
        Interlocked.CompareExchange(ref completedAtTimestamp, Stopwatch.GetTimestamp(), 0);
}

/// <summary>
/// Records Dataverse and Entra traffic and enforces the read-only safeguard: only GET requests to the expected
/// organization's Web API and Microsoft Entra token endpoints may leave the process.
/// </summary>
public sealed partial class LiveHttpRecorder(HttpMessageHandler inner, Uri organization) : DelegatingHandler(inner)
{
    private readonly Lock gate = new();
    private readonly List<LiveRequest> requests = [];
    private readonly List<string> violations = [];

    public int Count { get { lock (gate) return requests.Count; } }

    public IReadOnlyList<string> Violations { get { lock (gate) return [.. violations]; } }

    public LiveRequest[] Since(int start) { lock (gate) return requests.Skip(start).ToArray(); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var target = request.RequestUri ?? throw new InvalidOperationException("The request has no target.");
        var kind = Classify(request.Method, target);
        var entry = new LiveRequest(kind, request.Method.Method, Sanitize(target),
            Encoding.UTF8.GetByteCount(target.PathAndQuery));
        lock (gate) requests.Add(entry);

        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            entry.HeadersTime = Stopwatch.GetElapsedTime(started);
            entry.Status = (int)response.StatusCode;
            entry.DopHint = DataverseRequestConcurrencyScope.ReadDopHint(response.Headers);
            if (response.Content is { } content)
                response.Content = new TimedContent(content, entry);
            else
                entry.Complete();
            return response;
        }
        catch
        {
            entry.Complete();
            throw;
        }
    }

    private LiveRequestKind Classify(HttpMethod method, Uri target)
    {
        if (target.Scheme == Uri.UriSchemeHttps && string.Equals(target.Host, organization.Host, StringComparison.OrdinalIgnoreCase))
        {
            if (method == HttpMethod.Get && target.AbsolutePath.StartsWith(Connections.DataverseWebApi.ApiRoot, StringComparison.Ordinal))
                return LiveRequestKind.Dataverse;
            throw Violation($"{method.Method} {Sanitize(target)} is not a read-only Web API request.");
        }
        if (target.Scheme == Uri.UriSchemeHttps &&
            string.Equals(target.Host, "login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) &&
            (method == HttpMethod.Get || method == HttpMethod.Post))
            return LiveRequestKind.Authentication;
        throw Violation($"{method.Method} to {target.Host} is outside the live test allow list.");
    }

    private LiveSafetyException Violation(string message)
    {
        lock (gate) violations.Add(message);
        return new LiveSafetyException("Live safeguard: " + message);
    }

    private static string Sanitize(Uri target) => GuidPattern().Replace(target.AbsolutePath, "{id}");

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();

    private sealed class TimedContent : HttpContent
    {
        private readonly HttpContent inner;
        private readonly LiveRequest entry;

        public TimedContent(HttpContent inner, LiveRequest entry)
        {
            this.inner = inner;
            this.entry = entry;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            new TimedStream(await inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), entry);

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var source = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
            await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Attributes time spent waiting for response bytes to the network, leaving parsing to local processing.</summary>
    private sealed class TimedStream(Stream inner, LiveRequest entry) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var started = Stopwatch.GetTimestamp();
            var read = inner.Read(buffer);
            Record(started, read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Record(started, read);
            return read;
        }

        private void Record(long started, int read)
        {
            entry.BodyTime += Stopwatch.GetElapsedTime(started);
            entry.BodyBytes += read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { inner.Dispose(); }
                finally { entry.Complete(); }
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            try { await inner.DisposeAsync().ConfigureAwait(false); }
            finally { entry.Complete(); }
        }
    }
}

/// <summary>Timing for one representative operation, written to test output and optionally to a JSON-lines file.</summary>
public sealed record LiveMetric(string Operation, string Path, double ElapsedMs, int? DataverseRequests = null,
    int? AuthenticationRequests = null, double? NetworkMs = null, double? HeadersMs = null, double? LocalMs = null,
    long? ResponseBytes = null, int? ExitCode = null, double? CommandMs = null,
    int? PeakConcurrentDataverseRequests = null, int[]? DopHints = null, string[]? FailedDataverseRequests = null,
    long? RequestTargetBytes = null);

public static class LiveMetrics
{
    private static readonly Lock FileGate = new();

    public static void Write(LiveMetric metric)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"[live] {metric.Path} {metric.Operation}: {metric.ElapsedMs:F1} ms" +
            (metric.DataverseRequests is { } dataverse ? $", {dataverse} Dataverse + {metric.AuthenticationRequests} auth requests" : "") +
            (metric.NetworkMs is { } network ? $", network {network:F1} ms (headers {metric.HeadersMs:F1} ms), local {metric.LocalMs:F1} ms, {metric.ResponseBytes} bytes" : "") +
            (metric.RequestTargetBytes is { } targetBytes ? $", request targets {targetBytes:N0} UTF-8 bytes" : "") +
            (metric.PeakConcurrentDataverseRequests is { } peak ? $", peak {peak} concurrent Dataverse requests" : "") +
            (metric.DopHints is { Length: > 0 } hints ? $", x-ms-dop-hint [{string.Join(',', hints)}]" : "") +
            (metric.FailedDataverseRequests is { Length: > 0 } failed ? $", failed: {string.Join("; ", failed.Take(3))}" : "") +
            (metric.CommandMs is { } command ? $", in-command {command:F0} ms" : "") +
            (metric.ExitCode is { } exit ? $", exit {exit}" : ""));
        var path = Environment.GetEnvironmentVariable(LiveSettings.MetricsVariable);
        if (string.IsNullOrWhiteSpace(path))
            return;
        var line = JsonSerializer.Serialize(metric, LiveJson.Default.LiveMetric) + Environment.NewLine;
        lock (FileGate) File.AppendAllText(path, line);
    }
}

/// <summary>Measures an in-process Runtime operation. Network time covers response headers and body reads.</summary>
public sealed class LiveOperation(LiveHttpRecorder recorder, string name) : IDisposable
{
    private readonly int start = recorder.Count;
    private readonly long started = Stopwatch.GetTimestamp();
    private LiveRequest[]? completed;

    public LiveRequest[] Requests => completed ?? recorder.Since(start);

    public int DataverseRequests => Requests.Count(request => request.Kind == LiveRequestKind.Dataverse);

    public int PeakConcurrentDataverseRequests
    {
        get
        {
            int active = 0, peak = 0;
            foreach (var (timestamp, delta) in Requests.Where(request => request.Kind == LiveRequestKind.Dataverse)
                .SelectMany(request => new[]
                {
                    (request.StartedAtTimestamp, 1),
                    (request.CompletedAtTimestamp == 0 ? Stopwatch.GetTimestamp() : request.CompletedAtTimestamp, -1)
                })
                .OrderBy(item => item.Item1).ThenBy(item => item.Item2))
            {
                active += delta;
                peak = Math.Max(peak, active);
            }
            return peak;
        }
    }

    public void Dispose()
    {
        if (completed is not null) return;
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        completed = recorder.Since(start);
        var network = completed.Sum(request => (request.HeadersTime + request.BodyTime).TotalMilliseconds);
        var hints = completed.Where(request => request.Kind == LiveRequestKind.Dataverse && request.DopHint is not null)
            .Select(request => request.DopHint!.Value).Distinct().Order().ToArray();
        var failures = completed.Where(request => request.Kind == LiveRequestKind.Dataverse && request.Status >= 400)
            .Select(request => $"{request.Method} {request.Path} (HTTP {request.Status})").ToArray();
        LiveMetrics.Write(new(name, "runtime", elapsed,
            completed.Count(request => request.Kind == LiveRequestKind.Dataverse),
            completed.Count(request => request.Kind == LiveRequestKind.Authentication),
            network, completed.Sum(request => request.HeadersTime.TotalMilliseconds), Math.Max(0, elapsed - network),
            completed.Sum(request => request.BodyBytes),
            PeakConcurrentDataverseRequests: PeakConcurrentDataverseRequests,
            DopHints: hints.Length == 0 ? null : hints,
            FailedDataverseRequests: failures.Length == 0 ? null : failures,
            RequestTargetBytes: completed.Where(request => request.Kind == LiveRequestKind.Dataverse)
                .Sum(request => (long)request.RequestTargetBytes)));
    }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[System.Text.Json.Serialization.JsonSerializable(typeof(LiveMetric))]
internal sealed partial class LiveJson : System.Text.Json.Serialization.JsonSerializerContext;
