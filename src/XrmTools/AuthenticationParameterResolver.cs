namespace XrmTools.Authentication;

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

internal static class AuthenticationParameterResolver
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    public static Task<AuthenticationParameters> EnsureTenantAsync(AuthenticationParameters authParams,
        CancellationToken cancellationToken = default) => EnsureTenantAsync(authParams, Client, cancellationToken);

    internal static async Task<AuthenticationParameters> EnsureTenantAsync(AuthenticationParameters authParams,
        HttpClient httpClient, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(authParams.Tenant))
        {
            var url = authParams.Resource;
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var authUrl = response.Headers.Location;
            if (authUrl?.IsAbsoluteUri == true)
            {
                var tenantSeparator = authUrl.AbsolutePath.IndexOf('/', 1);
                if (tenantSeparator > 1)
                {
                    var tenantId = authUrl.AbsolutePath[1..tenantSeparator];
                    authParams.Tenant = tenantId;
                    if (string.IsNullOrEmpty(authParams.Authority))
                    {
                        authParams.Authority = $"https://login.microsoftonline.com/{tenantId}";
                    }
                }
            }
        }

        return authParams;
    }
}
