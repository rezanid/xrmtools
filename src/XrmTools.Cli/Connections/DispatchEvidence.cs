namespace XrmTools.Connections;

public enum DispatchOutcome
{
    /// <summary>No Dataverse request reached the HTTP handoff. Nothing can have changed remotely.</summary>
    NotDispatched,
    /// <summary>Every Dataverse request that was handed off returned response headers.</summary>
    Responded,
    /// <summary>At least one request was handed off without a response. Assume it may have taken effect.</summary>
    Unknown
}

/// <summary>
/// Counts Dataverse HTTP handoffs for one operation, such as one backend request or one CLI command.
/// <see cref="DataverseWebApi"/> records into the ambient instance, so callers do not thread it through Runtime APIs.
/// </summary>
public sealed class DispatchEvidence
{
    private static readonly AsyncLocal<DispatchEvidence?> ambient = new();
    private int dispatched;
    private int responded;

    internal static DispatchEvidence? Current => ambient.Value;

    /// <summary>Makes this instance ambient for the calling async flow and the work it starts.</summary>
    public void Track() => ambient.Value = this;

    public DispatchOutcome Outcome
    {
        get
        {
            var sent = Volatile.Read(ref dispatched);
            return sent == 0 ? DispatchOutcome.NotDispatched
                : Volatile.Read(ref responded) >= sent ? DispatchOutcome.Responded : DispatchOutcome.Unknown;
        }
    }

    internal void Dispatching() => Interlocked.Increment(ref dispatched);
    internal void Responded() => Interlocked.Increment(ref responded);

    public static string Name(DispatchOutcome outcome) => outcome switch
    {
        DispatchOutcome.NotDispatched => "notDispatched",
        DispatchOutcome.Responded => "responded",
        _ => "unknown"
    };
}
