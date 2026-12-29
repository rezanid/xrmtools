namespace XrmTools.Connections;

/// <summary>Coordinates explicit account mutations with other Xrm Tools processes.</summary>
public sealed class RevisionedEnvironmentAuthentication(
    IEnvironmentAuthentication inner, AuthenticationRevisionStore revisions) : IEnvironmentAuthentication
{
    public Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
        Func<string, Task> showInstructions, CancellationToken cancellationToken) =>
        SignInAsync(profile, method, showInstructions, cancellationToken, 0);

    public async Task SignInAsync(EnvironmentProfile profile, InteractiveSignInMethod method,
        Func<string, Task> showInstructions, CancellationToken cancellationToken, nint ownerWindow)
    {
        using var mutation = await revisions.ForProfile(profile.Name).BeginChangeAsync(cancellationToken).ConfigureAwait(false);
        await inner.SignInAsync(profile, method, showInstructions, cancellationToken, ownerWindow).ConfigureAwait(false);
    }

    public async Task SignOutAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        using var mutation = await revisions.ForProfile(profile.Name).BeginChangeAsync(cancellationToken).ConfigureAwait(false);
        await inner.SignOutAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
        (await GetTokenLeaseAsync(profile, cancellationToken).ConfigureAwait(false)).Value;

    public async Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken)
    {
        var revision = revisions.ForProfile(profile.Name);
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
