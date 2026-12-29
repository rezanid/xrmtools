using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

namespace XrmTools.Connections;

public enum AppCredentialKind
{
    Federated = 1,
    Certificate,
    ClientSecret
}

public sealed class MsalAppTokenProvider(HttpClient http, Guid clientId, Guid? tenantId,
    AppCredentialKind kind, string credential, string? certificatePassword = null) : IEnvironmentAccessTokenProvider
{
    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var certificate = kind == AppCredentialKind.Certificate ? LoadCertificate() : null;
        var tenant = tenantId ?? await TenantDiscoveringAuthentication.DiscoverAsync(http, profile.OrganizationUrl, cancellationToken)
            .ConfigureAwait(false);

        // A CLI invocation makes one acquisition. App-only tokens are never written to the user cache.
        var builder = ConfidentialClientApplicationBuilder.Create(clientId.ToString("D"))
            .WithAuthority(AzureCloudInstance.AzurePublic, tenant.ToString("D"))
            .WithHttpClientFactory(new MsalHttpClientFactory(http));
        var assertion = kind == AppCredentialKind.Federated
            ? await ReadFederatedAssertionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var app = kind switch
        {
            AppCredentialKind.Federated => builder.WithClientAssertion((AssertionRequestOptions _) => Task.FromResult(assertion!)).Build(),
            AppCredentialKind.Certificate => builder.WithCertificate(certificate!).Build(),
            AppCredentialKind.ClientSecret => builder.WithClientSecret(credential).Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        try
        {
            var scope = profile.OrganizationUrl.GetLeftPart(UriPartial.Authority) + "/.default";
            var result = await app.AcquireTokenForClient([scope]).ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return new AccessTokenLease(result.AccessToken, result.ExpiresOn)
            {
                Principal = $"app:{tenant:D}:{clientId:D}"
            };
        }
        catch (Exception exception) when (exception is MsalException or HttpRequestException or CryptographicException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw exception switch
            {
                MsalException msal => MsalFailures.Classify(msal,
                    "Entra app-only token acquisition failed. Check the tenant, app registration, credential, and connectivity.", application: true),
                HttpRequestException => new AuthenticationFailureException(AuthenticationFailureKind.Network,
                    "Could not reach Microsoft Entra. Check connectivity and proxy settings."),
                CryptographicException => new InvalidAppCredentialException(
                    "The client certificate could not sign the token request. Check its private key and permissions."),
                _ => new AuthenticationFailureException(AuthenticationFailureKind.Timeout, "The Microsoft Entra request timed out.")
            };
        }
    }

    private async Task<string> ReadFederatedAssertionAsync(CancellationToken cancellationToken)
    {
        string assertion;
        try
        {
            assertion = (await File.ReadAllTextAsync(credential, cancellationToken).ConfigureAwait(false)).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidAppCredentialException("Could not read the federated token file. Check the configured path and its permissions.");
        }

        if (assertion.Length == 0)
            throw new InvalidAppCredentialException("The configured federated token file is empty. Supply a fresh OIDC token.");
        return assertion;
    }

    private X509Certificate2 LoadCertificate()
    {
        var fromStore = credential.StartsWith("Cert:", StringComparison.OrdinalIgnoreCase);
        try
        {
            var certificate = fromStore ? LoadFromWindowsStore() : LoadPkcs12();
            try
            {
                using var rsa = certificate.GetRSAPrivateKey();
                if (rsa is null)
                    throw new InvalidAppCredentialException("The client certificate must include an RSA private key.");
                return certificate;
            }
            catch
            {
                certificate.Dispose();
                throw;
            }
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw new InvalidAppCredentialException(fromStore
                ? "Could not access the Windows certificate or its private key. Check the store and the account's private-key permissions."
                : "Could not load the client certificate. Check the PKCS#12 file and password.");
        }
    }

    private X509Certificate2 LoadPkcs12()
    {
        // macOS requires a keychain object even for a temporary PKCS#12 import.
        var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        return X509CertificateLoader.LoadPkcs12FromFile(credential, certificatePassword, flags);
    }

    private X509Certificate2 LoadFromWindowsStore()
    {
        var parts = credential.Split('\\');
        if (parts.Length != 4 || !parts[0].Equals("Cert:", StringComparison.OrdinalIgnoreCase) ||
            !parts[2].Equals("My", StringComparison.OrdinalIgnoreCase) || parts[3].Length != 40 ||
            !parts[3].All(char.IsAsciiHexDigit))
        {
            throw InvalidStorePath();
        }

        StoreLocation[] locations = parts[1].ToUpperInvariant() switch
        {
            "CURRENTUSER" => [StoreLocation.CurrentUser],
            "LOCALMACHINE" => [StoreLocation.LocalMachine],
            "CURRENTUSERORLOCALMACHINE" => [StoreLocation.CurrentUser, StoreLocation.LocalMachine],
            _ => throw InvalidStorePath()
        };

        if (!OperatingSystem.IsWindows())
            throw new ConnectionConfigurationException("Cert: paths require Windows. Use a PKCS#12 certificate file on this platform.");

        foreach (var location in locations)
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var certificates = store.Certificates;
            try
            {
                foreach (var certificate in certificates)
                {
                    if (string.Equals(certificate.Thumbprint, parts[3], StringComparison.OrdinalIgnoreCase))
                        return new X509Certificate2(certificate);
                }
            }
            finally
            {
                foreach (var certificate in certificates)
                    certificate.Dispose();
            }
        }
        throw new InvalidAppCredentialException("The client certificate was not found in the specified Windows certificate store.");
    }

    private static ConnectionConfigurationException InvalidStorePath() =>
        new(@"Use Cert:\CurrentUser\My\<thumbprint> or Cert:\LocalMachine\My\<thumbprint> with a 40-digit hexadecimal thumbprint.");

    private sealed class MsalHttpClientFactory(HttpClient client) : IMsalHttpClientFactory
    {
        public HttpClient GetHttpClient() => client;
    }
}
