namespace XrmTools.Runtime.Metadata;

using XrmTools.Connections;

/// <summary>Creates operation-scoped metadata sessions for an authenticated environment.</summary>
public static class DataverseMetadata
{
    /// <remarks>
    /// Keep the connection's revision store alive for the session. A session must not be reused
    /// after its lifetime is cancelled or its environment authentication revision changes.
    /// </remarks>
    public static IDataverseMetadataSession OpenSession(
        DataverseEnvironmentConnection connection, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return new DataverseMetadataSession(connection.Profile, connection.Sender, lifetime, connection.Revision);
    }
}
