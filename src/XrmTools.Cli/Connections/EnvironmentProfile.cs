using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace XrmTools.Connections;

public sealed partial record EnvironmentProfile
{
    // Drafts have their own ephemeral identity. Only the local catalog persists these fields.
    internal Guid Id { get; init; } = Guid.NewGuid();
    internal long AuthenticationGeneration { get; init; }
    internal string AuthenticationPartition => $"{Id:N}-{AuthenticationGeneration:x}-";

    internal EnvironmentProfile AsNew() => this with { Id = Guid.NewGuid(), AuthenticationGeneration = 0 };

    internal bool SameConfiguration(EnvironmentProfile other) =>
        OrganizationUrl == other.OrganizationUrl && AppAuthentication == other.AppAuthentication &&
        UserAuthentication == other.UserAuthentication;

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

    public string Name { get; internal init; }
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
internal sealed class ProfileNotFoundException(string name) : ConnectionConfigurationException($"Environment '{name}' does not exist.");
internal sealed class ProfileConflictException(string message) : ConnectionConfigurationException(message);
public sealed class MissingAppCredentialException(AppSecretReference reference) : ConnectionConfigurationException(
    reference.Source == AppSecretSource.EnvironmentVariable
        ? $"Set {reference.Name} for this app-only authentication method."
        : $"Set up the Windows generic credential '{reference.Name}'.")
{
    public AppSecretReference Reference { get; } = reference;
}
/// <summary>Configured app credential material exists but cannot be used. Messages are local templates without paths.</summary>
internal sealed class InvalidAppCredentialException(string message) : ConnectionConfigurationException(message);
/// <summary>The requested sign-in method cannot run in this host, for example WAM without an owner window.</summary>
internal sealed class AuthenticationMethodUnavailableException(string message) : ConnectionConfigurationException(message);
public class ConnectionException(string message) : Exception(message);
internal sealed class AuthenticationFailureException(AuthenticationFailureKind kind, string message, ProviderDiagnostics? provider = null)
    : ConnectionException(message)
{
    public AuthenticationFailureKind Kind { get; } = kind;
    public ProviderDiagnostics? Provider { get; } = provider;
}
/// <summary>The environment authentication or identity changed while an operation was bound to it.</summary>
internal sealed class AuthenticationChangedException(string message) : ConnectionException(message);
internal sealed class DataverseNetworkException(string message, bool timedOut = false) : ConnectionException(message)
{
    internal bool TimedOut { get; } = timedOut;
}
internal sealed class DataverseResponseException(HttpResponseMessage response, string message, string? errorCode = null)
    : ConnectionException(message)
{
    private const int MaxEnvelopeBytes = 4096;

    public System.Net.HttpStatusCode Status { get; } = response.StatusCode;
    public string? ErrorCode { get; } = NormalizeErrorCode(errorCode);
    public Guid? CorrelationId { get; } = ReadCorrelationId(response);
    public int? RetryAfterSeconds { get; } = ProviderDiagnostics.RetryAfter(response.Headers, DateTimeOffset.UtcNow);

    /// <summary>Creates the failure for a non-success response, reading at most a small error envelope.</summary>
    internal static async Task<DataverseResponseException> CreateAsync(HttpResponseMessage response, string message,
        CancellationToken cancellationToken) =>
        new(response, message, await ReadErrorCodeAsync(response.Content, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Returns a Dataverse hexadecimal error code such as <c>0x80041103</c> from <c>{"error":{"code":...}}</c>.
    /// Reads only the first bytes of a failed response and ignores every other field, including the remote message.
    /// </summary>
    internal static async Task<string?> ReadErrorCodeAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null || content.Headers.ContentLength == 0)
            return null;
        // The status is already authoritative. An incomplete diagnostic body must not hold up the command indefinitely.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var buffer = new byte[MaxEnvelopeBytes];
        int read;
        try
        {
            await using var stream = await content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is IOException or HttpRequestException) { return null; }
        return FindErrorCode(buffer.AsSpan(0, read), isFinalBlock: read < buffer.Length);
    }

    private static string? FindErrorCode(ReadOnlySpan<byte> json, bool isFinalBlock)
    {
        var reader = new System.Text.Json.Utf8JsonReader(json, isFinalBlock, default);
        try
        {
            if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
                return null;
            while (reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
            {
                var isError = reader.ValueTextEquals("error"u8);
                if (!reader.Read())
                    return null;
                if (!isError)
                {
                    if (!reader.TrySkip())
                        return null;
                    continue;
                }
                if (reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
                    return null;
                while (reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
                {
                    var isCode = reader.ValueTextEquals("code"u8);
                    if (!reader.Read())
                        return null;
                    if (isCode)
                        return reader.TokenType == System.Text.Json.JsonTokenType.String && !reader.ValueIsEscaped &&
                            reader.ValueSpan.Length is 8 or 10
                            ? NormalizeErrorCode(System.Text.Encoding.ASCII.GetString(reader.ValueSpan)) : null;
                    if (!reader.TrySkip())
                        return null;
                }
                return null;
            }
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    /// <summary>Accepts <c>0x8004E023</c> or <c>8004E023</c> and returns lowercase <c>0x8004e023</c>.</summary>
    internal static string? NormalizeErrorCode(string? code)
    {
        var digits = code is not null && code.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? code.AsSpan(2) : code.AsSpan();
        if (digits.Length != 8)
            return null;
        foreach (var c in digits)
            if (!char.IsAsciiHexDigit(c))
                return null;
        return "0x" + digits.ToString().ToLowerInvariant();
    }

    internal static Guid? ReadCorrelationId(HttpResponseMessage response)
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
public sealed class SignInRequiredException : ConnectionException
{
    public SignInRequiredException() : this(SignInRequirement.NoSession) { }

    internal SignInRequiredException(SignInRequirement reason, ProviderDiagnostics? provider = null)
        : base("Interactive sign-in is required.")
    {
        Reason = reason;
        Provider = provider;
    }

    internal SignInRequirement Reason { get; }
    internal ProviderDiagnostics? Provider { get; }

    /// <summary>
    /// The display name of the cached account that needs interaction, when one is known. A host may show it so the user
    /// knows which account to choose. It is never a credential, an object ID or a token claim.
    /// </summary>
    internal string? Account { get; init; }

    internal static string? DisplayAccount(string? username) =>
        string.IsNullOrWhiteSpace(username) || username!.Length > 256 || username.Any(char.IsControl) ? null : username.Trim();
}
public sealed class WamSignInException : ConnectionException
{
    internal const string FailureMessage =
        "WAM sign-in failed. Check the app registration's Windows broker redirect URI and tenant policy, or use --method browser.";

    public WamSignInException() : this(null) { }

    internal WamSignInException(AuthenticationFailureException? failure) : base(FailureMessage) => Failure = failure;

    internal AuthenticationFailureException? Failure { get; }
}
