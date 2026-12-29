#nullable enable
namespace XrmTools.Tests.Environments;

using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using XrmTools.Environments;
using XrmTools.Resources;
using XrmTools.WebApi;

public sealed class AuthenticationCoordinatorTests
{
    private static readonly Guid ProfileId = Guid.Parse("b0000000-0000-0000-0000-0000000000bb");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DataverseEnvironment Dev() =>
        new() { Name = "Dev West", ConnectionString = "https://dev.crm.dynamics.com", ProfileId = ProfileId };

    [Fact]
    public async Task SilentAuthenticationIsOneBackendCallAndNeverPrompts()
    {
        var backend = new FakeBackend { Prepare = _ => Task.FromResult("b1") };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        Assert.Equal("b1", await coordinator.PrepareAsync(Dev(), allowInteraction: true, Token));
        Assert.Equal(new[] { "auth.prepare" }, backend.Operations);
        Assert.Equal(0, host.Prompts);
    }

    [Fact]
    public async Task BackgroundOperationsReportTheRequirementOnceAndNeverPrompt()
    {
        var signedIn = false;
        var backend = new FakeBackend { Prepare = _ => signedIn ? Task.FromResult("b1") : throw FakeBackend.SignInRequired() };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);
        var states = new List<AuthenticationState>();
        coordinator.StateChanged += (_, e) => states.Add(e.State);

        for (var i = 0; i < 3; i++)
            Assert.Equal("signInRequired",
                (await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), false, Token))).Code);
        signedIn = true;
        await coordinator.PrepareAsync(Dev(), false, Token);

        Assert.Equal(0, host.Prompts);
        Assert.DoesNotContain("auth.signIn", backend.Operations);
        Assert.Equal(new[] { AuthenticationState.SignInRequired, AuthenticationState.SignedIn }, states);
    }

    [Fact]
    public async Task ExplicitRecoveryConfirmsWithTheEnvironmentAccountAndOperationThenSignsIn()
    {
        var backend = new FakeBackend
        {
            Prepare = _ => throw FakeBackend.SignInRequired("alice@contoso.com", "additionalAction"),
            SignIn = _ => Task.FromResult("b2")
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
            Assert.Equal("b2", await coordinator.PrepareAsync(Dev(), true, Token));

        var prompt = Assert.Single(host.Shown);
        Assert.Equal(new SignInPrompt("Dev West", "https://dev.crm.dynamics.com", "alice@contoso.com",
            "Refreshing Dataverse Explorer", "additionalAction"), prompt);
        // The caller's attempt, the leader's recheck, then exactly one interactive sign-in.
        Assert.Equal(new[] { "auth.prepare", "auth.prepare", "auth.signIn" }, backend.Operations);
        Assert.Equal(ProfileId, backend.LastSignIn!.Value.GetProperty("profileId").GetGuid());
    }

    [Fact]
    public async Task ConcurrentRequestsForOneEnvironmentShareOnePromptAndOneSignIn()
    {
        var signedIn = false;
        var backend = new FakeBackend
        {
            Prepare = _ => Volatile.Read(ref signedIn) ? Task.FromResult("b2") : throw FakeBackend.SignInRequired(),
            SignIn = _ =>
            {
                Volatile.Write(ref signedIn, true);
                return Task.FromResult("b2");
            }
        };
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost { Confirm = (_, _) => answer.Task };
        var coordinator = backend.Coordinator(host);

        // One user action, such as an Explorer refresh, issuing six loads at once and awaiting them.
        string[] bindings;
        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
        {
            var calls = Enumerable.Range(0, 6).Select(_ => Task.Run(() => coordinator.PrepareAsync(Dev(), true, Token))).ToArray();
            await host.WaitForPromptAsync();
            answer.SetResult(true);
            bindings = await Task.WhenAll(calls);
        }

        Assert.All(bindings, binding => Assert.Equal("b2", binding));
        Assert.Equal(1, host.Prompts);
        Assert.Equal(1, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task CancelledSignInIsNotRepeatedForWorkAlreadyStartedButADeliberateRetryPromptsImmediately()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired(), SignIn = _ => Task.FromResult("b2") };
        var host = new FakeHost { Confirm = (_, _) => Task.FromResult(false) };
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
        {
            await Assert.ThrowsAsync<SignInCancelledException>(() => coordinator.PrepareAsync(Dev(), true, Token));
            // A sibling load of the same refresh that reports afterwards must not prompt again.
            await Assert.ThrowsAsync<SignInCancelledException>(() => coordinator.PrepareAsync(Dev(), true, Token));
        }
        Assert.Equal(1, host.Prompts);

        // Work counts from when its gesture began, so a slow call begun before a cancellation is also quiet.
        var slow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Prepare = async _ =>
        {
            await slow.Task;
            throw FakeBackend.SignInRequired();
        };
        var expanding = AuthenticationGesture.Begin("Expanding a node");
        var late = coordinator.PrepareAsync(Dev(), true, Token);
        backend.Prepare = _ => throw FakeBackend.SignInRequired();
        using (AuthenticationGesture.Begin("Selecting the environment"))
            await Assert.ThrowsAsync<SignInCancelledException>(() => coordinator.PrepareAsync(Dev(), true, Token));
        Assert.Equal(2, host.Prompts);
        slow.SetResult(true);
        await Assert.ThrowsAsync<SignInCancelledException>(() => late);
        expanding.Dispose();
        Assert.Equal(2, host.Prompts);

        // A later deliberate action is not throttled.
        host.Confirm = (_, _) => Task.FromResult(true);
        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
            Assert.Equal("b2", await coordinator.PrepareAsync(Dev(), true, Token));
        Assert.Equal(3, host.Prompts);
        Assert.Equal(1, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task AGesturePromptsOncePerEnvironment()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired(), SignIn = _ => Task.FromResult("b2") };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Generating code"))
        {
            Assert.Equal("b2", await coordinator.PrepareAsync(Dev(), true, Token));
            // Still not signed in: report it instead of opening another picker for the same action.
            Assert.Equal("signInRequired",
                (await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token))).Code);
        }
        Assert.Equal(1, host.Prompts);
    }

    [Fact]
    public async Task ASiblingThatFailedBeforeTheSharedSignInFinishedUsesItInsteadOfFailing()
    {
        var signedIn = false;
        var stale = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend
        {
            // The sibling's silent attempt is answered before sign-in, but its reply arrives after the flight has ended.
            Prepare = async _ =>
            {
                await stale.Task;
                throw FakeBackend.SignInRequired();
            },
            SignIn = _ =>
            {
                signedIn = true;
                return Task.FromResult("b2");
            }
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
        {
            var sibling = coordinator.PrepareAsync(Dev(), true, Token);
            backend.Prepare = _ => signedIn ? Task.FromResult("b2") : throw FakeBackend.SignInRequired();
            Assert.Equal("b2", await coordinator.PrepareAsync(Dev(), true, Token));
            stale.SetResult(true);
            Assert.Equal("b2", await sibling);
        }
        Assert.Equal((1, 1), (host.Prompts, backend.Count("auth.signIn")));
    }

    [Fact]
    public async Task InteractionAfterWritesStartedStopsAndReportsWithoutPrompting()
    {
        var backend = new FakeBackend
        {
            Prepare = _ => throw FakeBackend.SignInRequired(),
            Http = (_, emit) => emit(Headers(204))
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);
        var connection = new CliDataverseConnection(coordinator, new CliWebApiTransport(backend.CallAsync));

        using (AuthenticationGesture.Begin("Registering plugins"))
        {
            using var write = new HttpRequestMessage(HttpMethod.Post, new Uri("pluginassemblies", UriKind.Relative));
            (await connection.SendAsync(Dev(), write, allowInteraction: true, Token)).Dispose();
            var error = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token));
            Assert.Equal(("signInRequired", Strings.Auth_RequiredAfterWrites), (error.Code, error.Message));
        }
        Assert.Equal(0, host.Prompts);
        Assert.Equal(0, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task InteractiveCallsWithoutAUserGestureNeverPromptOrReplay()
    {
        // For example plugin code generation, which runs on save but still asks for interaction.
        var signedIn = false;
        var backend = new FakeBackend
        {
            Prepare = _ => signedIn ? Task.FromResult("b2") : throw FakeBackend.SignInRequired(),
            SignIn = _ =>
            {
                signedIn = true;
                return Task.FromResult("b2");
            },
            Http = (_, emit) => signedIn ? emit(Headers(204)) : throw FakeBackend.SignInRequired()
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);
        var states = new List<AuthenticationState>();
        coordinator.StateChanged += (_, e) => states.Add(e.State);
        var connection = new CliDataverseConnection(coordinator, new CliWebApiTransport(backend.CallAsync));

        var prepared = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token));
        Assert.Equal(("signInRequired", string.Format(Strings.Auth_SignInRequiredBackground, "Dev West"), "notDispatched"),
            (prepared.Code, prepared.Message, prepared.Outcome));
        using (var read = new HttpRequestMessage(HttpMethod.Get, new Uri("EntityDefinitions", UriKind.Relative)))
            Assert.Equal("signInRequired",
                (await Assert.ThrowsAsync<CliBackendException>(() => connection.SendAsync(Dev(), read, true, Token))).Code);

        Assert.Equal(0, host.Prompts);
        Assert.Equal(new[] { "auth.prepare", "http.send" }, backend.Operations);
        Assert.Equal(new[] { AuthenticationState.SignInRequired }, states);

        // The same call inside a deliberate action recovers, and the requirement clears.
        using (AuthenticationGesture.Begin("Loading tables"))
            Assert.Equal("b2", await coordinator.PrepareAsync(Dev(), true, Token));
        Assert.Equal(1, host.Prompts);
        Assert.Equal(new[] { AuthenticationState.SignInRequired, AuthenticationState.SignedIn }, states);
    }

    [Fact]
    public async Task ApplicationCredentialsNeverFallBackToDelegatedSignIn()
    {
        var app = new DataverseEnvironment
        {
            Name = "Build", ProfileId = ProfileId,
            ConnectionString = "Url=https://dev.crm.dynamics.com;ClientId=11111111-1111-1111-1111-111111111111;ClientSecret={env:XRMTOOLS_CLIENT_SECRET}"
        };
        Assert.True(AuthenticationCoordinator.IsApplication(app));
        Assert.False(AuthenticationCoordinator.IsApplication(Dev()));
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired() };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Registering plugins"))
        {
            var recovery = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(app, true, Token));
            // Interactive sign-in cannot fix application credentials, so the original error is kept.
            Assert.Equal("Sign in to this environment and retry.", recovery.Message);
        }
        var explicitSignIn = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.SignInAsync(app, Token));
        Assert.Equal("applicationCredentials", explicitSignIn.Code);
        Assert.Equal(0, host.Prompts);
        Assert.Equal(0, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task ExplicitSignInOpensThePickerWithoutConfirmation()
    {
        var backend = new FakeBackend { SignIn = _ => Task.FromResult("b2") };
        var host = new FakeHost { Window = new(42, true) };
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Switching the account"))
            Assert.Equal("b2", await coordinator.SignInAsync(Dev(), Token));
        Assert.Equal(0, host.Prompts);
        Assert.Equal(new[] { "auth.signIn" }, backend.Operations);
        Assert.Equal(("wam", 42L), (backend.LastSignIn!.Value.GetProperty("signInMethod").GetString(),
            backend.LastSignIn.Value.GetProperty("ownerWindow").GetInt64()));
    }

    [Fact]
    public async Task BrokerUnavailabilityFallsBackToBrowserOnce()
    {
        var methods = new ConcurrentQueue<string>();
        var backend = new FakeBackend
        {
            SignIn = request =>
            {
                var method = request.GetProperty("signInMethod").GetString()!;
                methods.Enqueue(method);
                return method == "wam" ? throw new CliBackendException("wamUnavailable", "No broker.") : Task.FromResult("b2");
            }
        };
        var coordinator = backend.Coordinator(new FakeHost { Window = new(42, true) });

        Assert.Equal("b2", await coordinator.SignInAsync(Dev(), Token));
        Assert.Equal(new[] { "wam", "browser" }, methods.ToArray());
    }

    [Fact]
    public async Task SwitchingEnvironmentDuringSignInKeepsTheSignInButStopsTheOperation()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired(), SignIn = _ => Task.FromResult("b2") };
        AuthenticationCoordinator? coordinator = null;
        var host = new FakeHost
        {
            Confirm = (_, _) =>
            {
                coordinator!.OnSelectionChanged(new DataverseEnvironment { Name = "Test" });
                return Task.FromResult(true);
            }
        };
        coordinator = backend.Coordinator(host);

        using var gesture = AuthenticationGesture.Begin("Refreshing Dataverse Explorer");
        var error = await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token));
        Assert.Equal("environmentChanged", error.Code);
        Assert.Equal(1, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task CancellingEveryWaiterCancelsThePromptAndAllowsALaterRetry()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired(), SignIn = _ => Task.FromResult("b2") };
        var promptCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeHost
        {
            Confirm = async (_, token) =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { promptCancelled.SetResult(true); }
                return false;
            }
        };
        var coordinator = backend.Coordinator(host);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        using (AuthenticationGesture.Begin("Refreshing Dataverse Explorer"))
        {
            var call = coordinator.PrepareAsync(Dev(), true, caller.Token);
            await host.WaitForPromptAsync();
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }
        await promptCancelled.Task.WithCancellation(Token);
        await WaitUntilIdleAsync(coordinator);

        host.Confirm = (_, _) => Task.FromResult(true);
        using (AuthenticationGesture.Begin("Retry"))
            Assert.Equal("b2", await coordinator.PrepareAsync(Dev(), true, Token));
        Assert.Equal(2, host.Prompts);
    }

    [Fact]
    public async Task ShutdownClosesAPendingPrompt()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired() };
        var host = new FakeHost
        {
            Confirm = async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
                return false;
            }
        };
        var coordinator = backend.Coordinator(host);

        using var gesture = AuthenticationGesture.Begin("Registering plugins");
        var call = coordinator.PrepareAsync(Dev(), true, Token);
        await host.WaitForPromptAsync();
        coordinator.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, backend.Count("auth.signIn"));
    }

    [Theory]
    [InlineData("bindingChanged")]
    [InlineData("profileChanged")]
    [InlineData("profileNotFound")]
    [InlineData("missingCredential")]
    public async Task OtherFailuresAreNotTreatedAsSignInRequirements(string code)
    {
        var backend = new FakeBackend { Prepare = _ => throw new CliBackendException(code, "Failed.") { Outcome = "notDispatched" } };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        Assert.Equal(code, (await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token))).Code);
        Assert.Equal(0, host.Prompts);
    }

    [Fact]
    public async Task AFailedSignInIsSharedWithWorkAlreadyStartedInsteadOfRetried()
    {
        var backend = new FakeBackend
        {
            Prepare = _ => throw FakeBackend.SignInRequired(),
            SignIn = _ => throw new CliBackendException("profileChanged", "The selected Dataverse profile changed.")
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        using (AuthenticationGesture.Begin("Refreshing"))
        {
            Assert.Equal("profileChanged", (await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token))).Code);
            Assert.Equal("profileChanged", (await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), true, Token))).Code);
        }
        Assert.Equal((1, 1), (host.Prompts, backend.Count("auth.signIn")));
    }

    [Fact]
    public async Task ForegroundRequestIsSentAgainAfterSignInWhenNothingWasDispatched()
    {
        var signedIn = false;
        var backend = new FakeBackend
        {
            Prepare = _ => signedIn ? Task.FromResult("b2") : throw FakeBackend.SignInRequired(),
            SignIn = _ =>
            {
                signedIn = true;
                return Task.FromResult("b2");
            },
            Http = (_, emit) => signedIn ? emit(Headers(204)) : throw FakeBackend.SignInRequired()
        };
        var host = new FakeHost();
        var connection = new CliDataverseConnection(backend.Coordinator(host), new CliWebApiTransport(backend.CallAsync));

        using (AuthenticationGesture.Begin("Loading tables"))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("EntityDefinitions", UriKind.Relative));
            using var response = await connection.SendAsync(Dev(), request, allowInteraction: true, Token);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        Assert.Equal(new[] { "http.send", "auth.prepare", "auth.prepare", "auth.signIn", "http.send" }, backend.Operations);
        Assert.Equal(1, host.Prompts);
    }

    [Theory]
    [InlineData("unknown", null)]
    [InlineData("notDispatched", "b1")]
    public async Task BoundOrPossiblyDispatchedRequestsAreNeverRecoveredOrReplayed(string outcome, string? binding)
    {
        var backend = new FakeBackend
        {
            Http = (_, _) => throw new CliBackendException("signInRequired", "Sign in.") { Outcome = outcome }
        };
        var host = new FakeHost();
        var connection = new CliDataverseConnection(backend.Coordinator(host), new CliWebApiTransport(backend.CallAsync));

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("accounts", UriKind.Relative));
        await Assert.ThrowsAsync<CliBackendException>(() => connection.SendAsync(Dev(), request, true, Token, binding));
        Assert.Equal(new[] { "http.send" }, backend.Operations);
        Assert.Equal(0, host.Prompts);
    }

    [Fact]
    public async Task SignInForOneProfileDoesNotBlockAnUnrelatedProfile()
    {
        var other = new DataverseEnvironment
        {
            Name = "Test", ConnectionString = "https://test.crm.dynamics.com", ProfileId = Guid.Parse("c0000000-0000-0000-0000-0000000000cc")
        };
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signingIn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend
        {
            Prepare = request => request.GetProperty("profileId").GetGuid() == ProfileId
                ? throw FakeBackend.SignInRequired() : Task.FromResult("other"),
            SignIn = _ =>
            {
                signingIn.TrySetResult(true);
                return release.Task;
            },
            Http = (_, emit) => emit(Headers(204))
        };
        var coordinator = backend.Coordinator(new FakeHost());
        var connection = new CliDataverseConnection(coordinator, new CliWebApiTransport(backend.CallAsync));

        using (AuthenticationGesture.Begin("Registering plugins"))
        {
            var pending = coordinator.PrepareAsync(Dev(), true, Token);
            await signingIn.Task.WithCancellation(Token);

            // The account picker for Dev West is open. Test keeps working, silently and with its own requests.
            Assert.Equal("other", await coordinator.PrepareAsync(other, true, Token).WithCancellation(Token));
            using (var read = new HttpRequestMessage(HttpMethod.Get, new Uri("WhoAmI", UriKind.Relative)))
            using (var response = await connection.SendAsync(other, read, true, Token).WithCancellation(Token))
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.False(pending.IsCompleted);

            release.SetResult("b2");
            Assert.Equal("b2", await pending);
        }
        Assert.Equal(1, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task WorkThatOutlivesItsGestureCannotPrompt()
    {
        var slow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend
        {
            Prepare = async _ =>
            {
                await slow.Task;
                throw FakeBackend.SignInRequired();
            }
        };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);

        // For example a reload that an action started without awaiting, or a timer it scheduled.
        Task<string> detached;
        using (AuthenticationGesture.Begin("Selecting a solution"))
            detached = coordinator.PrepareAsync(Dev(), true, Token);
        slow.SetResult(true);

        var error = await Assert.ThrowsAsync<CliBackendException>(() => detached);
        Assert.Equal(string.Format(Strings.Auth_SignInRequiredBackground, "Dev West"), error.Message);
        Assert.Equal(0, host.Prompts);
        Assert.Equal(0, backend.Count("auth.signIn"));
    }

    [Fact]
    public async Task NotificationHandlersDoNotInheritTheGestureThatTriggeredThem()
    {
        var backend = new FakeBackend { Prepare = _ => throw FakeBackend.SignInRequired() };
        var host = new FakeHost();
        var coordinator = backend.Coordinator(host);
        AuthenticationGesture? seen = null;
        Task? reload = null;
        coordinator.StateChanged += (_, _) =>
        {
            seen = AuthenticationGesture.Current;
            // A handler that starts recovery work, as Explorer will in M4B.
            reload = coordinator.PrepareAsync(Dev(), true, Token);
        };

        using (var gesture = AuthenticationGesture.Begin("Loading tables"))
        {
            // A non-interactive call inside the gesture reports the requirement and raises StateChanged.
            await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev(), false, Token));
            Assert.Same(gesture, AuthenticationGesture.Current);
        }
        Assert.Null(seen);
        await Assert.ThrowsAsync<CliBackendException>(() => reload!);
        Assert.Equal(0, host.Prompts);
    }

    internal static JsonElement Headers(int status) =>
        JsonSerializer.SerializeToElement(new { kind = "headers", status, headers = new Dictionary<string, string[]>() });

    private static async Task WaitUntilIdleAsync(AuthenticationCoordinator coordinator)
    {
        while (coordinator.ActiveSignIns != 0)
            await Task.Delay(5, Token);
    }
}

/// <summary>Records backend operations and answers them from per-operation delegates.</summary>
internal sealed class FakeBackend : ICliBackend
{
    private readonly ConcurrentQueue<string> operations = new();

    public Func<JsonElement, Task<string>> Prepare { get; set; } = _ => throw new InvalidOperationException("Unexpected auth.prepare.");
    public Func<JsonElement, Task<string>> SignIn { get; set; } = _ => throw new InvalidOperationException("Unexpected auth.signIn.");
    public Func<JsonElement, Func<JsonElement, Task>, Task> Http { get; set; } = (_, _) => throw new InvalidOperationException("Unexpected http.send.");
    /// <summary>The account the backend reports with a binding, as the CLI does for a cached delegated session.</summary>
    public string? Account { get; set; }
    public JsonElement? LastSignIn { get; private set; }
    public string[] Operations => [.. operations];
    public int Count(string operation) => operations.Count(item => item == operation);

#pragma warning disable VSSDK005 // Unit tests run outside Visual Studio, where no ThreadHelper context exists.
    public AuthenticationCoordinator Coordinator(IAuthenticationHost host) => new(this, host, new JoinableTaskContext().Factory);
#pragma warning restore VSSDK005

    public static CliBackendException SignInRequired(string? account = null, string? reason = "noSession") =>
        new("signInRequired", "Sign in to this environment and retry.") { Outcome = "notDispatched", Account = account, Reason = reason };

    public async Task<JsonElement> CallAsync(string operation, object arguments, Func<JsonElement, Task>? onEvent, CancellationToken token)
    {
        operations.Enqueue(operation);
        var request = JsonSerializer.SerializeToElement(arguments);
        switch (operation)
        {
            case "auth.prepare":
                return Binding(await Prepare(request));
            case "auth.signIn":
                LastSignIn = request;
                return Binding(await SignIn(request));
            case "http.send":
                await Http(request, onEvent!);
                return JsonSerializer.SerializeToElement(new { kind = "complete" });
            case "profiles.use":
                // Selection is persisted by the backend catalog; it is local and never authenticates.
            case "auth.signOut":
                return JsonSerializer.SerializeToElement(new { kind = "complete" });
            default:
                throw new InvalidOperationException("Unexpected " + operation);
        }
    }

    private JsonElement Binding(string binding) => JsonSerializer.SerializeToElement(new { kind = "complete", binding, account = Account });
}

internal sealed class FakeHost : IAuthenticationHost
{
    private readonly ConcurrentQueue<SignInPrompt> shown = new();
    private readonly TaskCompletionSource<bool> prompted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<SignInPrompt, CancellationToken, Task<bool>> Confirm { get; set; } = (_, _) => Task.FromResult(true);
    public SignInWindow Window { get; set; } = new(0, false);
    public SignInPrompt[] Shown => [.. shown];
    public int Prompts => shown.Count;

    public Task WaitForPromptAsync() => prompted.Task.WithCancellation(TestContext.Current.CancellationToken);

    public Task<bool> ConfirmSignInAsync(SignInPrompt prompt, CancellationToken token)
    {
        shown.Enqueue(prompt);
        prompted.TrySetResult(true);
        return Confirm(prompt, token);
    }

    public Task<SignInWindow> GetSignInWindowAsync(CancellationToken token) => Task.FromResult(Window);
}
