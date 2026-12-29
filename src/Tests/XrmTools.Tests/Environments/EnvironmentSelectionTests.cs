#nullable enable
namespace XrmTools.Tests.Environments;

using Moq;
using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using XrmTools.Environments;
using XrmTools.Options;
using XrmTools.Resources;
using XrmTools.Tokens;
using XrmTools.WebApi;

/// <summary>Selecting an environment is local: it persists the choice and notifies consumers, and never authenticates.</summary>
public sealed class EnvironmentSelectionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("signedOut")]
    [InlineData("invalidCredential")]
    [InlineData("unavailable")]
    public async Task SelectionNeverAuthenticatesOrContactsDataverse(string failure)
    {
        var (environment, error) = Target(failure);
        var backend = new FakeBackend
        {
            Prepare = _ => throw error(),
            SignIn = _ => throw error(),
            Http = (_, _) => throw error()
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);
        var provider = Provider(backend, coordinator, SettingsStorageTypes.Options);
        var notified = new List<AuthenticationGesture?>();
        void OnChanged(DataverseEnvironment selected)
        {
            if (selected.ProfileId == environment.ProfileId)
                notified.Add(AuthenticationGesture.Current);
        }

        DataverseEnvironmentProvider.EnvironmentChanged += OnChanged;
        try
        {
            // Even inside an explicit action, selection itself must not authenticate or hand its gesture to consumers.
            using (AuthenticationGesture.Begin("Choosing an environment"))
                await provider.SetActiveEnvironmentAsync(environment);
        }
        finally { DataverseEnvironmentProvider.EnvironmentChanged -= OnChanged; }

        Assert.Equal(new[] { "profiles.use" }, backend.Operations);
        Assert.Equal(new AuthenticationGesture?[] { null }, notified);
        Assert.Equal(0, host.Prompts);

        // A consumer that later needs the environment authenticates silently and gets an actionable, prompt-free failure.
        var later = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(environment, false, Token));
        Assert.Equal(failure switch { "signedOut" => "signInRequired", "invalidCredential" => "missingCredential", _ => "backendUnavailable" },
            later.Code);
        if (failure == "signedOut")
            Assert.Equal(string.Format(Strings.Auth_SignInRequiredBackground, environment.Name), later.Message);
        Assert.Equal(0, host.Prompts);
        Assert.Equal(0, backend.Count("auth.signIn"));
    }

    [Theory]
    [InlineData(SettingsStorageTypes.Solution, new[] { "Solution=url", "SolutionUser=", "Project=" })]
    [InlineData(SettingsStorageTypes.ProjectUser, new[] { "ProjectUser=url", "Solution=", "SolutionUser=" })]
    public async Task ScopedSelectionOnlyWritesSettings(SettingsStorageTypes storage, string[] expected)
    {
        var backend = new FakeBackend();
        var writes = new List<string>();
        var provider = Provider(backend, backend.Coordinator(new FakeHost()), storage);
        provider.WriteScopeUrlAsync = (scope, url) =>
        {
            writes.Add($"{scope}={(url is null ? "" : "url")}");
            return Task.CompletedTask;
        };

        // After writing, the provider re-reads the local catalog to resolve the scoped selection. The fake backend has no
        // catalog, so the call stops there; what matters is that nothing before it authenticated.
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SetActiveEnvironmentAsync(Target("signedOut").Environment));
        Assert.Equal(expected, writes);
        Assert.Equal(new[] { "profiles.list" }, backend.Operations);
    }

    [Fact]
    public async Task SelectionDuringSignInIsPromptAndStopsTheInterruptedOperation()
    {
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired(), SignIn = _ => Task.FromResult("b2") };
        var host = new FakeHost { Confirm = (_, _) => confirm.Task };
        var coordinator = backend.Coordinator(host);
        var provider = Provider(backend, coordinator, SettingsStorageTypes.Options);
        var test = new DataverseEnvironment
        {
            Name = "Test", ConnectionString = "https://test.crm.dynamics.com", ProfileId = Guid.Parse("c0000000-0000-0000-0000-0000000000cc")
        };

        DataverseEnvironmentProvider.EnvironmentChanged += coordinator.OnSelectionChanged;
        try
        {
            using var gesture = AuthenticationGesture.Begin("Registering plugins");
            var registration = coordinator.PrepareAsync(Dev(), true, Token);
            await host.WaitForPromptAsync();

            // The sign-in dialog for Dev West is open. Selecting Test does not wait for it.
            await provider.SetActiveEnvironmentAsync(test).WithCancellation(Token);
            Assert.False(registration.IsCompleted);

            confirm.SetResult(true);
            Assert.Equal("environmentChanged", (await Assert.ThrowsAsync<CliBackendException>(() => registration)).Code);
        }
        finally { DataverseEnvironmentProvider.EnvironmentChanged -= coordinator.OnSelectionChanged; }

        // The sign-in itself stands; only the operation for the previous target stopped.
        Assert.Equal(1, backend.Count("auth.signIn"));
    }

    private static DataverseEnvironment Dev() =>
        new() { Name = "Dev West", ConnectionString = "https://dev.crm.dynamics.com", ProfileId = Guid.Parse("b0000000-0000-0000-0000-0000000000bb") };

    private static (DataverseEnvironment Environment, Func<CliBackendException> Error) Target(string failure) => failure switch
    {
        "signedOut" => (Dev(), () => FakeBackend.SignInRequired()),
        "invalidCredential" => (new DataverseEnvironment
        {
            Name = "Build", ProfileId = Guid.Parse("d0000000-0000-0000-0000-0000000000dd"),
            ConnectionString = "Url=https://build.crm.dynamics.com;ClientId=11111111-1111-1111-1111-111111111111;ClientSecret={env:XRMTOOLS_MISSING}"
        }, () => new CliBackendException("missingCredential", "Set XRMTOOLS_MISSING.") { Outcome = "notDispatched" }),
        _ => (new DataverseEnvironment
        {
            Name = "Offline", ConnectionString = "https://offline.crm.dynamics.com", ProfileId = Guid.Parse("e0000000-0000-0000-0000-0000000000ee")
        }, () => new CliBackendException("backendUnavailable", "The environment is unreachable.") { Outcome = "notDispatched" })
    };

    private static DataverseEnvironmentProvider Provider(FakeBackend backend, AuthenticationCoordinator coordinator, SettingsStorageTypes storage)
    {
        var tokens = new Mock<ITokenExpanderService>();
        tokens.Setup(t => t.ExpandTokens(It.IsAny<string>())).Returns((string value) => value);
        return new DataverseEnvironmentProvider
        {
            Profiles = new CliEnvironmentProfiles(backend, new Mock<ICredentialManager>(MockBehavior.Strict).Object, tokens.Object),
            Connection = new CliDataverseConnection(coordinator, new CliWebApiTransport(backend.CallAsync)),
            ReadStorageAsync = () => Task.FromResult(storage),
            WriteScopeUrlAsync = (_, _) => Task.CompletedTask
        };
    }
}
