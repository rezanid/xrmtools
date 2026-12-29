using System.Net.Http.Headers;

namespace XrmTools.Connections;

/// <summary>Authenticated, streaming HTTP requests to an explicitly selected Dataverse organization.</summary>
public sealed class DataverseWebApi(HttpClient http, IEnvironmentAccessTokenProvider authentication) : IDataverseRequestSender
{
    public const string ApiRoot = "/api/data/v9.2/";

    public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        authentication.GetAccessTokenAsync(profile, cancellationToken);

    public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        authentication.GetTokenLeaseAsync(profile, cancellationToken);

    public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
        CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
    {
        if (request.RequestUri is not { IsAbsoluteUri: false } target)
            throw new ConnectionConfigurationException("Use a relative Dataverse Web API request path.");
        request.RequestUri = ResolveTarget(profile, target.OriginalString);
        request.Headers.Host = null;
        var token = await authentication.GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false);
        if (expectedPrincipal is not null && !string.Equals(token.Principal, expectedPrincipal, StringComparison.Ordinal))
            throw new AuthenticationChangedException("The authenticated identity changed. Run the referenced request again.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        if (request.Headers.Accept.Count == 0)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!request.Headers.Contains("OData-Version"))
            request.Headers.Add("OData-Version", "4.0");
        if (!request.Headers.Contains("OData-MaxVersion"))
            request.Headers.Add("OData-MaxVersion", "4.0");

        if (readyToSend is not null)
            await readyToSend().ConfigureAwait(false);
        // From here the request may reach Dataverse. Without response headers, its effect is unknown.
        var evidence = DispatchEvidence.Current;
        evidence?.Dispatching();
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        evidence?.Responded();
        return response;
    }

    internal static Uri ResolveTarget(EnvironmentProfile profile, string path)
    {
        if (!path.StartsWith(ApiRoot, StringComparison.Ordinal) || path.Contains('#') || path.Contains('\\') ||
            path.Any(char.IsControl) || !Uri.TryCreate(profile.OrganizationUrl, path, out var target) ||
            target.GetLeftPart(UriPartial.Authority) != profile.OrganizationUrl.GetLeftPart(UriPartial.Authority) ||
            !target.AbsolutePath.StartsWith(ApiRoot, StringComparison.Ordinal))
            throw new ConnectionConfigurationException($"Use an organization-relative path under {ApiRoot}.");
        return target;
    }
}
