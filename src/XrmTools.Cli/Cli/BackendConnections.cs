using System.Collections.Concurrent;
using System.Net;
using XrmTools.Connections;
using XrmTools.Runtime.Metadata;

namespace XrmTools.Cli;

// One instance per backend process. A request keeps the immutable profile it resolved at dispatch.
internal sealed class BackendConnections(HttpClient http, Func<EnvironmentProfile, IEnvironmentAuthentication> userAuthentication,
    AuthenticationRevisionStore? revisions = null,
    Func<EnvironmentProfile, CancellationToken, Task<bool>>? isCurrentProfile = null)
    : IDataverseRequestSender
{
    private readonly ConcurrentDictionary<EnvironmentProfile, Session> sessions = new();

    internal IDataverseMetadataSession OpenMetadataSession(EnvironmentProfile profile, CancellationToken lifetime) =>
        revisions is null
            ? new DataverseMetadataSession(profile, this, lifetime)
            : DataverseMetadata.OpenSession(new DataverseEnvironmentConnection(profile, this, revisions), lifetime);

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var session = sessions.GetOrAdd(profile, static _ => new Session());
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var revision = revisions?.ForProfile(profile.Name);
            var expected = revision?.Value ?? 0;
            if (revision is not null && !AuthenticationRevision.IsStable(expected) && revision.TryRecover())
                expected = revision.Value;
            if (!AuthenticationRevision.IsStable(expected))
                throw AuthenticationChanged();
            if (isCurrentProfile is not null && session.VerifiedRevision != expected)
            {
                if (!await isCurrentProfile(profile, cancellationToken) ||
                    (revision is not null && revision.Value != expected))
                    throw new ProfileConflictException("The selected Dataverse profile changed. Retry the request.");
                session.VerifiedRevision = expected;
            }
            if (session.TokenRevision != expected)
                session.Token = null;
            if (session.Token is { } cached && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(2))
                return cached;
            var provider = profile.AppAuthentication is { } app
                ? AppCredentialConfiguration.CreateTokenProvider(http, app)
                : userAuthentication(profile);
            var previous = session.Token;
            var token = await provider.GetTokenLeaseAsync(profile, cancellationToken);
            if (revision is not null && revision.Value != expected)
                throw AuthenticationChanged();
            if (revision is not null && string.IsNullOrEmpty(token.Principal))
                throw new AuthenticationFailureException(AuthenticationFailureKind.IdentityUnavailable,
                    "The authenticated identity could not be determined.");
            if (revision is not null && previous is not null &&
                !string.Equals(previous.Principal, token.Principal, StringComparison.Ordinal))
            {
                using (await revision.BeginChangeAsync(cancellationToken, expected)) { }
                expected = unchecked(expected + 2);
                if (revision.Value != expected)
                    throw AuthenticationChanged();
            }
            session.Token = token;
            session.TokenRevision = expected;
            if (revision is not null && revision.Value != expected)
            {
                session.Token = null;
                throw AuthenticationChanged();
            }
            return session.Token;
        }
        finally { session.Gate.Release(); }
    }

    public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request, CancellationToken cancellationToken,
        string? expectedPrincipal, Func<Task>? readyToSend)
    {
        var revision = revisions?.ForProfile(profile.Name);
        var expected = revision?.Value ?? 0;
        if (revision is not null && !AuthenticationRevision.IsStable(expected) && revision.TryRecover())
            expected = revision.Value;
        if (!AuthenticationRevision.IsStable(expected))
            throw AuthenticationChanged();
        async Task BeforeSendAsync()
        {
            if (revision is not null && revision.Value != expected)
                throw AuthenticationChanged();
            if (readyToSend is not null)
                await readyToSend();
            if (revision is not null && revision.Value != expected)
                throw AuthenticationChanged();
        }
        var response = await new DataverseWebApi(http, this).SendAsync(profile, request, cancellationToken, expectedPrincipal,
            revision is null ? readyToSend : BeforeSendAsync);
        if (revision is not null && revision.Value != expected)
        {
            response.Dispose();
            throw AuthenticationChanged();
        }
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
            else if (revisions is not null)
            {
                using var mutation = await revisions.ForProfile(profile.Name).BeginChangeAsync(cancellationToken);
            }
        }
        finally { session.Gate.Release(); }
    }

    private static void EnsureUserProfile(EnvironmentProfile profile)
    {
        if (profile.AppAuthentication is not null)
            throw new ConnectionConfigurationException("This profile uses app-only authentication.");
    }

    private static AuthenticationChangedException AuthenticationChanged() =>
        new("The environment authentication changed. Retry after sign-in or profile changes complete.");

    private sealed class Session
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public AccessTokenLease? Token;
        public long TokenRevision;
        public long VerifiedRevision = long.MinValue;
    }
}
