using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace XrmTools.Connections;

public sealed partial record EnvironmentProfile
{
    [JsonConstructor]
    public EnvironmentProfile(string name, Uri organizationUrl, AppAuthenticationProfile? appAuthentication = null, UserAuthenticationProfile? userAuthentication = null)
    {
        Name = ValidateName(name);
        OrganizationUrl = ParseOrganizationUrl(organizationUrl?.OriginalString);
        if (appAuthentication is not null && userAuthentication is not null)
            throw new ConnectionConfigurationException("A profile must use either app-only or user authentication.");
        AppAuthentication = appAuthentication;
        if (userAuthentication?.ClientId == Guid.Empty || userAuthentication?.TenantId == Guid.Empty)
            throw new ConnectionConfigurationException("Use valid client and tenant IDs in the user profile.");
        UserAuthentication = userAuthentication;
    }

    public string Name { get; }
    public Uri OrganizationUrl { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppAuthenticationProfile? AppAuthentication { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UserAuthenticationProfile? UserAuthentication { get; }

    public static string ValidateName(string? name)
    {
        if (name is null || !ProfileNamePattern().IsMatch(name))
            throw new ConnectionConfigurationException(
                "Use 1 to 64 letters, digits, spaces, hyphens or underscores for the environment name. Start with a letter or digit.");
        return name;
    }

    public static Uri ParseOrganizationUrl(string? url)
    {
        if (url is null || !OrganizationOriginPattern().IsMatch(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback || uri.Host.EndsWith('.'))
        {
            throw new ConnectionConfigurationException(
                "Use an HTTPS Dataverse organization root URL such as https://contoso.crm.dynamics.com.");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    [GeneratedRegex(@"\A[\p{L}\p{Nd}][\p{L}\p{Nd} _-]{0,63}(?<! )\z")]
    private static partial Regex ProfileNamePattern();

    [GeneratedRegex(@"\Ahttps://[A-Za-z0-9.-]+\.[A-Za-z0-9.-]+(?::443)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationOriginPattern();
}

public sealed record UserAuthenticationProfile(Guid? ClientId = null, Guid? TenantId = null);

public sealed partial record AppAuthenticationProfile
{
    [JsonConstructor]
    public AppAuthenticationProfile(AppCredentialKind kind, Guid clientId, Guid? tenantId, string credentials,
        AppSecretReference? secretReference = null, string? certificateStorePath = null)
    {
        if (!Enum.IsDefined(kind) || clientId == Guid.Empty || tenantId == Guid.Empty ||
            (tenantId is null && kind == AppCredentialKind.Federated))
            throw new ConnectionConfigurationException("An app-only profile requires an authentication method and valid client and tenant IDs.");

        Kind = kind;
        ClientId = clientId;
        TenantId = tenantId;
        Credentials = ValidateCredentials(credentials);
        if (kind == AppCredentialKind.Federated && secretReference is not null)
            throw new ConnectionConfigurationException("Federated authentication uses a token file and does not accept a secret reference.");
        SecretReference = secretReference;
        if (certificateStorePath is not null && (kind != AppCredentialKind.Certificate ||
            !certificateStorePath.StartsWith(@"Cert:\", StringComparison.OrdinalIgnoreCase)))
            throw new ConnectionConfigurationException("Use a Windows certificate store path for a certificate profile.");
        CertificateStorePath = certificateStorePath;
    }

    public AppCredentialKind Kind { get; }
    public Guid ClientId { get; }
    public Guid? TenantId { get; }
    public string Credentials { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppSecretReference? SecretReference { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CertificateStorePath { get; }

    public static string ValidateCredentials(string? credentials) =>
        credentials is not null && CredentialsPattern().IsMatch(credentials)
            ? credentials
            : throw new ConnectionConfigurationException("Use an environment variable prefix for --credentials, such as DEV or QA.");

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z")]
    private static partial Regex CredentialsPattern();
}

public enum AppSecretSource
{
    EnvironmentVariable = 1,
    WindowsCredentialManager = 2
}

public sealed record AppSecretReference
{
    [JsonConstructor]
    public AppSecretReference(AppSecretSource source, string name)
    {
        if (!Enum.IsDefined(source) || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
            throw new ConnectionConfigurationException("A secret reference requires a source and a valid name.");
        if (source == AppSecretSource.EnvironmentVariable && name.Contains('='))
            throw new ConnectionConfigurationException("The environment variable reference has an invalid name.");
        Source = source;
        Name = name;
    }

    public AppSecretSource Source { get; }
    public string Name { get; }
}

public class ConnectionConfigurationException(string message) : Exception(message);
internal sealed class ProfileNotFoundException(string message) : ConnectionConfigurationException(message);
internal sealed class ProfileConflictException(string message) : ConnectionConfigurationException(message);
public sealed class MissingAppCredentialException(AppSecretReference reference) : ConnectionConfigurationException(
    reference.Source == AppSecretSource.EnvironmentVariable
        ? $"Set {reference.Name} for this app-only authentication method."
        : $"Set up the Windows generic credential '{reference.Name}'.")
{
    public AppSecretReference Reference { get; } = reference;
}
public class ConnectionException(string message) : Exception(message);
internal class AuthenticationFailureException(string message) : ConnectionException(message);
internal sealed class DataverseNetworkException(string message) : ConnectionException(message);
internal sealed class DataverseResponseException(HttpResponseMessage response, string message, string? errorCode = null)
    : ConnectionException(message)
{
    public System.Net.HttpStatusCode Status { get; } = response.StatusCode;
    public string? ErrorCode { get; } = errorCode;
    public Guid? CorrelationId { get; } = ReadCorrelationId(response);

    private static Guid? ReadCorrelationId(HttpResponseMessage response)
    {
        foreach (var name in new[] { "x-ms-service-request-id", "REQ_ID", "x-ms-correlation-request-id" })
        {
            if (response.Headers.TryGetValues(name, out var values))
                foreach (var value in values)
                    if (Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty)
                        return id;
        }
        return null;
    }
}
public sealed class SignInCancelledException() : OperationCanceledException("Sign-in was cancelled.");
public sealed class SignInRequiredException() : ConnectionException("Interactive sign-in is required.");
public sealed class WamSignInException() : ConnectionException(
    "WAM sign-in failed. Check the app registration's Windows broker redirect URI and tenant policy, or use --method browser.");
