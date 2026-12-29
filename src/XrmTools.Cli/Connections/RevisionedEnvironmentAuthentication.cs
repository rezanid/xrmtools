namespace XrmTools.Connections;

/// <summary>Coordinates explicit account mutations with other Xrm Tools processes.</summary>
public sealed class RevisionedEnvironmentAuthentication(
    IEnvironmentAuthentication inner, AuthenticationRevisionStore revisions, IEnvironmentProfileStore? profiles = null)
    : IEnvironmentAuthentication
{
    public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
        Func<string, Task> showInstructions, CancellationToken cancellationToken) =>
        SignInAsync(profile, method, showInstructions, cancellationToken, 0);

    public async Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
        Func<string, Task> showInstructions, CancellationToken cancellationToken, nint ownerWindow)
    {
        using var mutation = await revisions.ForProfile(profile).BeginChangeAsync(cancellationToken).ConfigureAwait(false);
        await CheckProfileAsync(profile, cancellationToken).ConfigureAwait(false);
        await inner.SignInAsync(profile, method, showInstructions, cancellationToken, ownerWindow).ConfigureAwait(false);
    }

    public async Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        using var mutation = await revisions.ForProfile(profile).BeginChangeAsync(cancellationToken).ConfigureAwait(false);
        await CheckProfileAsync(profile, cancellationToken).ConfigureAwait(false);
        await inner.SignOutAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    // A save or removal may have won the writer lock while this explicit operation waited.
    // A concurrent rename keeps the identity and generation, so it does not cancel sign-in.
    private async Task CheckProfileAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        if (profiles is not null && !IsSameIdentity(profile, await profiles.FindAsync(profile.Id, cancellationToken).ConfigureAwait(false)))
            throw new ProfileConflictException("The selected Dataverse profile changed. Retry the request.");
    }

    internal static bool IsSameIdentity(EnvironmentProfile expected, EnvironmentProfile? stored) =>
        stored is not null && stored.Id == expected.Id && stored.AuthenticationGeneration == expected.AuthenticationGeneration;

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var revision = revisions.ForProfile(profile);
        var expected = revision.Value;
        if (!AuthenticationRevision.IsStable(expected))
            throw Changed();
        var token = await inner.GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false);
        if (revision.Value != expected)
            throw Changed();
        return token;
    }

    private static AuthenticationChangedException Changed() =>
        new("The environment authentication changed. Retry after sign-in or profile changes complete.");
}
