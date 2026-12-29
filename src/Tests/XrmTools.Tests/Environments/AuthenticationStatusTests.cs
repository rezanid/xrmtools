#nullable enable
namespace XrmTools.Tests.Environments;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using XrmTools.Environments;

/// <summary>The status the picker and InfoBars render. It is observed from ordinary work and never fetched.</summary>
public sealed class AuthenticationStatusTests
{
    private static readonly Guid ProfileId = Guid.Parse("c0000000-0000-0000-0000-0000000000cc");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DataverseEnvironment Dev(string name = "Dev West", string url = "https://dev.crm.dynamics.com") =>
        new() { Name = name, ConnectionString = url, ProfileId = ProfileId };

    private static DataverseEnvironment App() => new()
    {
        Name = "Build", ProfileId = ProfileId,
        ConnectionString = "Url=https://dev.crm.dynamics.com;ClientId=11111111-1111-1111-1111-111111111111;ClientSecret={env:XRMTOOLS_CLIENT_SECRET}"
    };

    [Fact]
    public async Task StatusIsUnknownUntilObservedAndReadingItSendsNothing()
    {
        var backend = new FakeBackend { Prepare = _ => Task.FromResult("b1"), Account = "ada@contoso.com" };
        var coordinator = backend.Coordinator(new FakeHost());

        Assert.Null(coordinator.GetStatus(Dev()));
        Assert.Empty(backend.Operations);

        await coordinator.PrepareAsync(Dev(), false, Token);
        for (var i = 0; i < 3; i++)
            Assert.Equal(new AuthenticationStatus(AuthenticationState.SignedIn, "ada@contoso.com"), coordinator.GetStatus(Dev()));
        Assert.Equal(new[] { "auth.prepare" }, backend.Operations);
    }

    [Fact]
    public async Task RenameKeepsTheStatusAndAnIdentityEditForgetsIt()
    {
        var backend = new FakeBackend { Prepare = _ => Task.FromResult("b1"), Account = "ada@contoso.com" };
        var coordinator = backend.Coordinator(new FakeHost());
        await coordinator.PrepareAsync(Dev(), false, Token);

        Assert.True(coordinator.GetStatus(Dev(name: "Renamed"))?.State == AuthenticationState.SignedIn);
        // Another organization under the same profile is unknown, never shown as signed in.
        Assert.Null(coordinator.GetStatus(Dev(url: "https://other.crm.dynamics.com")));
    }

    [Fact]
    public async Task SilentSuccessWithoutAnAccountKeepsTheKnownAccountAndRaisesNothing()
    {
        var backend = new FakeBackend { Prepare = _ => Task.FromResult("b1"), Account = "ada@contoso.com" };
        var coordinator = backend.Coordinator(new FakeHost());
        var changes = new List<AuthenticationStateChangedEventArgs>();
        coordinator.StateChanged += (_, e) => changes.Add(e);

        await coordinator.PrepareAsync(Dev(), false, Token);
        backend.Account = null;
        await coordinator.PrepareAsync(Dev(), false, Token);

        Assert.Equal("ada@contoso.com", coordinator.GetStatus(Dev())!.Account);
        var change = Assert.Single(changes);
        Assert.False(change.Interactive);
    }

    [Fact]
    public async Task SignOutIsAConfirmedSignedOutState()
    {
        var backend = new FakeBackend { Prepare = _ => Task.FromResult("b1") };
        var coordinator = backend.Coordinator(new FakeHost());
        await coordinator.PrepareAsync(Dev(), false, Token);
        var changes = new List<AuthenticationStateChangedEventArgs>();
        coordinator.StateChanged += (_, e) => changes.Add(e);

        await coordinator.SignOutAsync(Dev(), Token);

        Assert.True(coordinator.GetStatus(Dev())!.IsSignedOut);
        Assert.True(Assert.Single(changes).Status.IsSignedOut);
        Assert.Equal(new[] { "auth.prepare", "auth.signOut" }, backend.Operations);
    }

    [Fact]
    public async Task ASignInRequirementThatIsNotASignOutStaysDistinct()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired("ada@contoso.com", "expired") };
        var coordinator = backend.Coordinator(new FakeHost());

        await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), false, Token));

        var status = coordinator.GetStatus(Dev())!;
        Assert.Equal(AuthenticationState.SignInRequired, status.State);
        Assert.False(status.IsSignedOut);
        Assert.Equal("ada@contoso.com", status.Account);
    }

    [Fact]
    public async Task ApplicationCredentialFailuresAreRecordedWithoutAPrompt()
    {
        var backend = new FakeBackend
        {
            Prepare = _ => throw new CliBackendException("authenticationFailed", "The client secret was rejected (AADSTS7000215).")
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
        {
            var error = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(App(), true, Token));
            Assert.True(AuthenticationCoordinator.IsAuthenticationFailure(error));
        }

        var status = coordinator.GetStatus(App())!;
        Assert.Equal(AuthenticationState.CredentialsUnavailable, status.State);
        Assert.Contains("AADSTS7000215", status.Message);
        Assert.Equal(0, host.Prompts);
        Assert.Equal(0, backend.Count("auth.signIn"));
    }

    [Fact]
    public void ConnectivityFailuresAreNotAuthenticationFailures()
    {
        Assert.False(AuthenticationCoordinator.IsAuthenticationFailure(new CliBackendException("transient", "Dataverse is unavailable.")));
        Assert.False(AuthenticationCoordinator.IsAuthenticationFailure(new InvalidOperationException()));
        Assert.True(AuthenticationCoordinator.IsAuthenticationFailure(
            new AggregateException(FakeBackend.SignInRequired())));
    }

    [Fact]
    public async Task AnInteractiveSignInAlwaysAnnouncesItselfWithTheChosenAccount()
    {
        var backend = new FakeBackend { Prepare = _ => Task.FromResult("b1"), SignIn = _ => Task.FromResult("b2"), Account = "ada@contoso.com" };
        var coordinator = backend.Coordinator(new FakeHost());
        await coordinator.PrepareAsync(Dev(), false, Token);
        var changes = new List<AuthenticationStateChangedEventArgs>();
        coordinator.StateChanged += (_, e) => changes.Add(e);

        backend.Account = "grace@contoso.com";
        using (AuthenticationGesture.Begin("Switching the account"))
            await coordinator.SignInAsync(Dev(), Token);

        var change = Assert.Single(changes);
        Assert.True(change.Interactive);
        Assert.Equal("grace@contoso.com", change.Status.Account);
        Assert.Equal("grace@contoso.com", coordinator.GetStatus(Dev())!.Account);
    }
}
#nullable restore
