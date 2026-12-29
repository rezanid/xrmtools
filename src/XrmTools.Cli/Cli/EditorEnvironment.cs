using XrmTools.Connections;

namespace XrmTools.Cli;

internal delegate Task<AuthenticationRevision?> ResolveRevisionAsync(ODataEnvironment environment);

// Resolve the v1 name once on selection, then observe only the mapped ID revision on the hot path.
internal sealed class EditorEnvironment(ResolveRevisionAsync? revisions)
{
    private ODataEnvironment? selection;
    private ODataEnvironment? current;
    private AuthenticationRevision? revision;
    private long observed = long.MinValue;
    private int selectionVersion;

    public async Task<bool> SelectAsync(ODataEnvironment? value)
    {
        var version = ++selectionVersion;
        if (selection != value)
        {
            selection = null;
            revision = null;
            observed = long.MinValue;
        }
        var resolved = value is null || revisions is null ? null : await revisions(value);
        if (version != selectionVersion)
            return false;
        if (revisions is not null && resolved is null)
            value = null;
        if (selection == value && revision == resolved)
            return true;
        selection = value;
        revision = resolved;
        observed = long.MinValue;
        return true;
    }

    public ODataEnvironment? Get(out bool changed)
    {
        var value = revision?.Value ?? 0;
        changed = observed != value;
        if (changed)
        {
            observed = value;
            current = selection is not null && AuthenticationRevision.IsStable(value)
                ? selection with { AuthenticationRevision = value, ProfileId = revision?.ProfileId ?? Guid.Empty } : null;
        }
        return current;
    }

    public void RecoverIfInterrupted()
    {
        var captured = revision;
        if (captured is not null && !AuthenticationRevision.IsStable(captured.Value))
            captured.TryRecover();
    }
}

internal static class EnvironmentRevisionMonitor
{
    public static async Task RunAsync(SynchronizationContext dispatcher, Func<Task> refresh, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dispatcher.Post(async _ =>
                {
                    if (token.IsCancellationRequested)
                    {
                        completion.TrySetCanceled(token);
                        return;
                    }
                    try
                    {
                        await refresh();
                        completion.TrySetResult();
                    }
                    catch (Exception error) { completion.TrySetException(error); }
                }, null);
                await completion.Task.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
