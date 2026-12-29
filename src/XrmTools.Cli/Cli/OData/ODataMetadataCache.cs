using System.Net;
using System.Xml;
using XrmTools.Connections;

namespace XrmTools.Cli;

internal sealed record ODataEnvironment(string Name, Uri OrganizationUrl, long AuthenticationRevision = 0)
{
    internal Guid ProfileId { get; init; }
}

// Accessed by the serialized LSP dispatcher. Each fetch publishes its result through its task.
internal sealed class ODataMetadataCache<TKey, T>(
    Func<TKey, CancellationToken, Task<T>> load,
    CancellationToken lifetime,
    TimeProvider? clock = null,
    int capacity = 8) where TKey : notnull where T : class
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<TKey, Entry> entries = new();

    public Snapshot GetOrLoad(TKey key, bool retryFailure = false)
    {
        var now = time.GetUtcNow();
        if (entries.TryGetValue(key, out var entry))
        {
            if (!entry.Pending.IsCompleted)
                return new(entry.Previous, Pending: entry.Pending);

            if (entry.Pending.IsFaulted)
            {
                _ = entry.Pending.Exception;
                if (now - entry.StartedAt < TimeSpan.FromSeconds(15)) return new(entry.Previous);
                return Reload(key, entry.Previous, now);
            }
            var result = entry.Pending.Result;
            var schema = result.Value ?? (result.SignInRequired ? null : entry.Previous);
            var freshness = result.Value is null ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(10);
            if (now - result.CompletedAt < freshness && !(retryFailure && result.Value is null))
                return new(schema, SignInRequired: result.SignInRequired);

            return Reload(key, schema, now, result.SignInRequired);
        }

        if (entries.Count >= capacity)
            entries.Remove(entries.MinBy(static candidate => candidate.Value.StartedAt).Key);
        return Reload(key, null, now);
    }

    private Snapshot Reload(TKey key, T? previous, DateTimeOffset now, bool signInRequired = false)
    {
        var entry = Start(key, previous, now);
        entries[key] = entry;
        return new(previous, signInRequired, entry.Pending);
    }

    private Entry Start(TKey key, T? previous, DateTimeOffset now)
        => new(Task.Run(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var schema = await load(key, timeout.Token).ConfigureAwait(false);
                return new Result(schema, false, time.GetUtcNow());
            }
            catch (Exception exception) when (exception is SignInRequiredException ||
                exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
            {
                return new Result(null, true, time.GetUtcNow());
            }
            catch (Exception exception) when (exception is ConnectionException or ConnectionConfigurationException or HttpRequestException or
                IOException or UnauthorizedAccessException or XmlException or System.Text.Json.JsonException or OperationCanceledException or ArgumentException)
            {
                // A failed refresh must not stop offline completions or discard the last usable schema.
                return new Result(null, false, time.GetUtcNow());
            }
        }), previous, now);

    internal readonly record struct Snapshot(T? Value, bool SignInRequired = false, Task? Pending = null)
    {
        public bool Loading => Pending is not null;
    }
    private sealed record Entry(Task<Result> Pending, T? Previous, DateTimeOffset StartedAt);
    private sealed record Result(T? Value, bool SignInRequired, DateTimeOffset CompletedAt);
}
