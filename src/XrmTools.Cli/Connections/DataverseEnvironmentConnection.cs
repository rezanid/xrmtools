namespace XrmTools.Connections;

/// <summary>Binds a selected environment and request sender to its shared authentication revision.</summary>
public sealed class DataverseEnvironmentConnection
{
    public DataverseEnvironmentConnection(
        EnvironmentProfile profile, IDataverseRequestSender sender, AuthenticationRevisionStore revisions)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(revisions);
        Profile = profile;
        Sender = sender;
        Revision = revisions.ForProfile(profile.Name);
    }

    public EnvironmentProfile Profile { get; }
    public IDataverseRequestSender Sender { get; }
    public AuthenticationRevision Revision { get; }
}
