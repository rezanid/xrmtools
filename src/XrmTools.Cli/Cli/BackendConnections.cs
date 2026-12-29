using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using XrmTools.Connections;
using XrmTools.Runtime.Metadata;

namespace XrmTools.Cli;

/// <summary>
/// An expectation that an operation still runs as the profile, authentication revision and principal it was prepared for.
/// Its text form is opaque to hosts: profile ID, revision and a pseudonymous stamp, never a principal or credential.
/// </summary>
internal readonly record struct OperationBinding(Guid ProfileId, long Revision, string Stamp)
{
    public override string ToString() => $"{ProfileId:N}.{Revision:x}.{Stamp}";

    public static bool TryParse(string? value, out OperationBinding binding)
    {
        binding = default;
        var parts = value?.Split('.');
        if (parts is not { Length: 3 } || !Guid.TryParseExact(parts[0], "N", out var id) ||
            !long.TryParse(parts[1], System.Globalization.NumberStyles.AllowHexSpecifier, null, out var revision) ||
            parts[2].Length != 22)
            return false;
        binding = new(id, revision, parts[2]);
        return true;
    }

    // Deterministic, so another process can compare it later; one-way, so the principal stays inside Connections.
    internal static string CreateStamp(EnvironmentProfile profile, string principal) =>
        Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"xrmtools-binding-v1\n{profile.Id:N}\n{profile.AuthenticationGeneration}\n{principal}")).AsSpan(0, 16));

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

// One instance per backend process. A request keeps the immutable profile it resolved at dispatch.
internal sealed class BackendConnections(HttpClient http, Func<EnvironmentProfile, IEnvironmentAuthentication> userAuthentication,
    AuthenticationRevisionStore? revisions = null,
    Func<EnvironmentProfile, CancellationToken, Task<bool>>? isCurrentProfile = null)
    : IDataverseRequestSender
{
    // Keyed by identity, not by name: a rename keeps the warm session and its remembered principal.
    private readonly ConcurrentDictionary<(Guid, long), Session> sessions = new();

    internal IDataverseMetadataSession OpenMetadataSession(EnvironmentProfile profile, CancellationToken lifetime) =>
        revisions is null
            ? new DataverseMetadataSession(profile, this, lifetime)
            : DataverseMetadata.OpenSession(new DataverseEnvironmentConnection(profile, this, revisions), lifetime);

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await AcquireAsync(profile, cancellationToken)).Lease;

    /// <summary>Returns a silent lease and the stable revision it belongs to.</summary>
    private async Task<(AccessTokenLease Lease, long Revision)> AcquireAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var session = GetSession(profile);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var revision = revisions?.ForProfile(profile);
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
                return (cached, expected);
            var provider = profile.AppAuthentication is { } app
                ? AppCredentialConfiguration.CreateTokenProvider(http, app)
                : userAuthentication(profile);
            var token = await provider.GetTokenLeaseAsync(profile, cancellationToken);
            if (revision is not null && revision.Value != expected)
                throw AuthenticationChanged();
            if (revision is not null && string.IsNullOrEmpty(token.Principal))
                throw new AuthenticationFailureException(AuthenticationFailureKind.IdentityUnavailable,
                    "The authenticated identity could not be determined.");
            // Remember the principal separately from the disposable token. Evicting a rejected token must not
            // let a silently different account continue under the same revision and bindings.
            if (revision is not null && session.PrincipalRevision == expected && session.Principal is { } known &&
                !string.Equals(known, token.Principal, StringComparison.Ordinal))
            {
                using (await revision.BeginChangeAsync(cancellationToken, expected)) { }
                expected = unchecked(expected + 2);
                if (revision.Value != expected)
                    throw AuthenticationChanged();
            }
            session.Principal = token.Principal;
            session.PrincipalRevision = expected;
            session.Token = token;
            session.TokenRevision = expected;
            if (revision is not null && revision.Value != expected)
            {
                session.Token = null;
                throw AuthenticationChanged();
            }
            return (token, expected);
        }
        finally { session.Gate.Release(); }
    }

    /// <summary>
    /// Silently authenticates and returns the binding for the current identity, with the delegated account's display name
    /// when the token cache knows it. No Dataverse request.
    /// </summary>
    internal async Task<(OperationBinding Binding, string? Account)> PrepareAsync(EnvironmentProfile profile,
        CancellationToken cancellationToken)
    {
        var (lease, revision) = await AcquireAsync(profile, cancellationToken);
        return (new(profile.Id, revision, GetSession(profile).StampFor(profile, lease.Principal ?? throw IdentityUnavailable())),
            lease.Account);
    }

    /// <summary>
    /// Runs WhoAmI under <paramref name="binding"/> once and reuses the result for that binding. A changed revision or
    /// principal produces a different binding, so stale evidence is never returned.
    /// </summary>
    internal async Task<WhoAmIResult> VerifyAsync(EnvironmentProfile profile, OperationBinding binding, CancellationToken cancellationToken)
    {
        var session = GetSession(profile);
        if (Volatile.Read(ref session.Evidence) is { } known && known.Binding == binding)
            return known.Identity;
        var identity = await DataverseClient.WhoAmIAsync((request, token) => SendAsync(profile, request, binding, null, token),
            cancellationToken);
        Volatile.Write(ref session.Evidence, new(binding, identity));
        return identity;
    }

    public Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request, CancellationToken cancellationToken,
        string? expectedPrincipal, Func<Task>? readyToSend) =>
        SendCoreAsync(profile, request, cancellationToken, expectedPrincipal, null, readyToSend);

    /// <summary>
    /// Sends only if the profile, revision and principal still match <paramref name="binding"/>. Silent renewal for the same
    /// principal keeps the binding valid. Any mismatch fails before the HTTP handoff.
    /// </summary>
    internal async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request, OperationBinding binding,
        Func<Task>? readyToSend, CancellationToken cancellationToken)
    {
        if (binding.ProfileId != profile.Id)
            throw BindingChanged();
        var (lease, revision) = await AcquireAsync(profile, cancellationToken);
        if (revision != binding.Revision || lease.Principal is not { } principal ||
            GetSession(profile).StampFor(profile, principal) != binding.Stamp)
            throw BindingChanged();
        // Send with the lease that was just checked, so one bound request costs one token lookup.
        return await SendCoreAsync(profile, request, cancellationToken, principal, binding.Revision, readyToSend, new VerifiedLease(lease));
    }

    private async Task<HttpResponseMessage> SendCoreAsync(EnvironmentProfile profile, HttpRequestMessage request,
        CancellationToken cancellationToken, string? expectedPrincipal, long? boundRevision, Func<Task>? readyToSend,
        IEnvironmentAccessTokenProvider? verified = null)
    {
        var revision = revisions?.ForProfile(profile);
        var expected = revision?.Value ?? 0;
        if (revision is not null && !AuthenticationRevision.IsStable(expected) && revision.TryRecover())
            expected = revision.Value;
        if (!AuthenticationRevision.IsStable(expected))
            throw AuthenticationChanged();
        if (boundRevision is { } bound && bound != expected)
            throw BindingChanged();
        async Task BeforeSendAsync()
        {
            if (revision is not null && revision.Value != expected)
                throw AuthenticationChanged();
            if (readyToSend is not null)
                await readyToSend();
            if (revision is not null && revision.Value != expected)
                throw AuthenticationChanged();
        }
        var response = await new DataverseWebApi(http, verified ?? this).SendAsync(profile, request, cancellationToken, expectedPrincipal,
            revision is null ? readyToSend : BeforeSendAsync);
        if (revision is not null && revision.Value != expected)
        {
            // The request was answered. Dispatch evidence reports that, so a caller never replays it.
            response.Dispose();
            throw AuthenticationChanged();
        }
        if (response.StatusCode == HttpStatusCode.Unauthorized && sessions.TryGetValue(Key(profile), out var session))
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
        var session = GetSession(profile);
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
        var session = GetSession(profile);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            session.Token = null;
            if (profile.AppAuthentication is null)
                await userAuthentication(profile).SignOutAsync(profile, cancellationToken);
            else if (revisions is not null)
            {
                using var mutation = await revisions.ForProfile(profile).BeginChangeAsync(cancellationToken);
            }
        }
        finally { session.Gate.Release(); }
    }

    private Session GetSession(EnvironmentProfile profile) => sessions.GetOrAdd(Key(profile), static _ => new Session());
    private static (Guid, long) Key(EnvironmentProfile profile) => (profile.Id, profile.AuthenticationGeneration);

    private static void EnsureUserProfile(EnvironmentProfile profile)
    {
        if (profile.AppAuthentication is not null)
            throw new ConnectionConfigurationException("This profile uses app-only authentication.");
    }

    private static AuthenticationChangedException AuthenticationChanged() =>
        new("The environment authentication changed. Retry after sign-in or profile changes complete.");

    private static AuthenticationChangedException BindingChanged() =>
        new("The environment's authentication or identity changed after this operation was prepared. The request was not sent.");

    private static AuthenticationFailureException IdentityUnavailable() =>
        new(AuthenticationFailureKind.IdentityUnavailable, "The authenticated identity could not be determined.");

    private sealed record IdentityEvidence(OperationBinding Binding, WhoAmIResult Identity);

    private sealed class VerifiedLease(AccessTokenLease lease) : IEnvironmentAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) => Task.FromResult(lease.Value);
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) => Task.FromResult(lease);
    }

    private sealed class Session
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public AccessTokenLease? Token;
        public long TokenRevision;
        public long VerifiedRevision = long.MinValue;
        public string? Principal;
        public long PrincipalRevision = long.MinValue;
        public IdentityEvidence? Evidence;
        private StampCache? stamp;

        // Replaced as one reference, so a concurrent reader never pairs one principal with another's stamp.
        public string StampFor(EnvironmentProfile profile, string principal)
        {
            if (Volatile.Read(ref stamp) is { } cached && string.Equals(cached.Principal, principal, StringComparison.Ordinal))
                return cached.Stamp;
            var value = OperationBinding.CreateStamp(profile, principal);
            Volatile.Write(ref stamp, new(principal, value));
            return value;
        }

        private sealed record StampCache(string Principal, string Stamp);
    }
}
