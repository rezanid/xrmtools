using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace XrmTools.Connections;

/// <summary>Discovers the Dataverse tenant on interactive login and remembers it for silent authentication.</summary>
public sealed class TenantDiscoveringAuthentication(
    HttpClient http, string directory, Guid clientId, Func<Guid, IEnvironmentAuthentication> createAuthentication)
    : IEnvironmentAuthentication
{
    public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
        Func<string, Task> showInstructions, CancellationToken cancellationToken) =>
        SignInAsync(profile, method, showInstructions, cancellationToken, 0);

    public async Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
        Func<string, Task> showInstructions, CancellationToken cancellationToken, nint ownerWindow)
    {
        var tenantId = await DiscoverAsync(http, profile.OrganizationUrl, cancellationToken).ConfigureAwait(false);
        await createAuthentication(tenantId).SignInAsync(profile, method, showInstructions, cancellationToken, ownerWindow)
            .ConfigureAwait(false);
        await RememberAsync(TenantPath(profile), tenantId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var tenantId = await ReadTenantAsync(profile, cancellationToken).ConfigureAwait(false);
        if (tenantId is Guid tenant)
            await createAuthentication(tenant).SignOutAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var tenantId = await ReadTenantAsync(profile, cancellationToken).ConfigureAwait(false)
            ?? throw new SignInRequiredException();
        return await createAuthentication(tenantId).GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid?> ReadTenantAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string saved;
        try
        {
            saved = await File.ReadAllTextAsync(TenantPath(profile), cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        return Guid.TryParseExact(saved, "D", out var tenantId) && tenantId != Guid.Empty ? tenantId : null;
    }

    internal static async Task<Guid> DiscoverAsync(HttpClient http, Uri origin, CancellationToken cancellationToken)
    {
        const int maxSameOriginRedirects = 3;
        var current = origin;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            for (var hop = 0; hop <= maxSameOriginRedirects; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    response.Headers.Location is not Uri location ||
                    !Uri.TryCreate(current, location, out var next))
                    throw DiscoveryFailed($"Dataverse returned HTTP {(int)response.StatusCode} without a usable sign-in redirect.",
                        response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout
                            ? AuthenticationFailureKind.Timeout : AuthenticationFailureKind.TenantDiscovery,
                        new(ProviderDiagnostics.Dataverse, HttpStatus: (int)response.StatusCode,
                            CorrelationId: DataverseResponseException.ReadCorrelationId(response),
                            RetryAfterSeconds: ProviderDiagnostics.RetryAfter(response.Headers, DateTimeOffset.UtcNow)));

                if (next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0)
                    throw DiscoveryFailed("Dataverse returned an unsupported sign-in redirect.");

                if (next.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase))
                {
                    var path = next.AbsolutePath.AsSpan(1);
                    var separator = path.IndexOf('/');
                    if (separator > 0 && Guid.TryParseExact(path[..separator], "D", out var tenantId) && tenantId != Guid.Empty)
                        return tenantId;
                    throw DiscoveryFailed("The Entra sign-in redirect did not contain a tenant GUID.");
                }

                if (!next.IdnHost.Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase))
                    throw DiscoveryFailed("Dataverse redirected to a different host before providing an Entra tenant.");
                current = next;
            }
        }
        catch (HttpRequestException exception)
        {
            throw DiscoveryFailed($"The Dataverse request failed ({exception.HttpRequestError}).", AuthenticationFailureKind.Network);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw DiscoveryFailed("The Dataverse request timed out.", AuthenticationFailureKind.Timeout);
        }

        throw DiscoveryFailed("Dataverse exceeded the tenant-discovery redirect limit.");
    }

    private async Task RememberAsync(string path, Guid tenantId, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, tenantId.ToString("D"), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private string TenantPath(EnvironmentProfile profile)
    {
        var identity = $"{clientId:D}\n{profile.Name.ToLowerInvariant()}\n{profile.OrganizationUrl.AbsoluteUri}";
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(directory, key + ".tenant");
    }

    private static AuthenticationFailureException DiscoveryFailed(string detail,
        AuthenticationFailureKind kind = AuthenticationFailureKind.TenantDiscovery, ProviderDiagnostics? provider = null) =>
        new(kind, $"Could not discover the Entra tenant. {detail} Check the Dataverse URL or set XRMTOOLS_TENANT_ID explicitly.", provider);
}
