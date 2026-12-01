using System.Collections.Concurrent;
using System.Net;
using XrmTools.Connections;

namespace XrmTools.Cli;

// One instance per backend process. A request keeps the immutable profile it resolved at dispatch.
internal sealed class BackendConnections(HttpClient http, Func<EnvironmentProfile, IEnvironmentAuthentication> userAuthentication)
    : IEnvironmentAccessTokenProvider
{
    private readonly ConcurrentDictionary<EnvironmentProfile, Session> sessions = new();

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var session = sessions.GetOrAdd(profile, static _ => new Session());
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            if (session.Token is { } cached && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(2))
                return cached;
            var provider = profile.AppAuthentication is { } app
                ? AppCredentialConfiguration.CreateTokenProvider(http, app)
                : userAuthentication(profile);
            session.Token = await provider.GetTokenLeaseAsync(profile, cancellationToken);
            return session.Token;
        }
        finally { session.Gate.Release(); }
    }

    public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request, CancellationToken cancellationToken,
        string? expectedPrincipal, Func<Task>? readyToSend)
    {
        var response = await new DataverseWebApi(http, this).SendAsync(profile, request, cancellationToken, expectedPrincipal, readyToSend);
        if (response.StatusCode == HttpStatusCode.Unauthorized && sessions.TryGetValue(profile, out var session))
        {
            // Only invalidate the token used by this request, since another request may have refreshed it.
            var used = request.Headers.Authorization?.Parameter;
            var cached = Volatile.Read(ref session.Token);
            if (cached?.Value == used)
                Interlocked.CompareExchange(ref session.Token, null, cached);
        }
        return response;
    }

    public async Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method, nint owner,
        Func<string, Task> showInstructions, CancellationToken cancellationToken)
    {
        EnsureUserProfile(profile);
        var session = sessions.GetOrAdd(profile, static _ => new Session());
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            session.Token = null;
            var authentication = userAuthentication(profile);
            await authentication.SignInAsync(profile, method, showInstructions, cancellationToken, owner);
        }
        finally { session.Gate.Release(); }
    }

    public async Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var session = sessions.GetOrAdd(profile, static _ => new Session());
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            session.Token = null;
            if (profile.AppAuthentication is null)
                await userAuthentication(profile).SignOutAsync(profile, cancellationToken);
        }
        finally { session.Gate.Release(); }
    }

    private static void EnsureUserProfile(EnvironmentProfile profile)
    {
        if (profile.AppAuthentication is not null)
            throw new ConnectionConfigurationException("This profile uses app-only authentication.");
    }

    private sealed class Session
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public AccessTokenLease? Token;
    }
}
