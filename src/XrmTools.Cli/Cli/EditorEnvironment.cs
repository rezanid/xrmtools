using XrmTools.Connections;

namespace XrmTools.Cli;

// Accessed by each language server's serialized dispatcher.
internal sealed class EditorEnvironment(Func<string, AuthenticationRevision>? revisions)
{
    private ODataEnvironment? selection;
    private ODataEnvironment? current;
    private AuthenticationRevision? revision;
    private long observed = long.MinValue;

    public void Select(ODataEnvironment? value)
    {
        if (selection == value)
            return;
        selection = value;
        revision = value is null ? null : revisions?.Invoke(value.Name);
        observed = long.MinValue;
    }

    public ODataEnvironment? Get(out bool changed)
    {
        var value = revision?.Value ?? 0;
        changed = observed != value;
        if (changed)
        {
            observed = value;
            current = selection is not null && AuthenticationRevision.IsStable(value)
                ? selection with { AuthenticationRevision = value } : null;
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
