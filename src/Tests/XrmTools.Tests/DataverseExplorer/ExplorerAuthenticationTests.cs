#nullable enable
namespace XrmTools.Tests.DataverseExplorer;

using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Xunit;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.Services;
using XrmTools.DataverseExplorer.ViewModels;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Resources;
using XrmTools.Tests.Environments;

/// <summary>
/// Explorer's authentication behaviour: one check per load, prompts only for the user's own Refresh or expansion, silent
/// recovery after sign-in, and nothing shown for an environment or identity that is no longer current.
/// </summary>
public sealed class ExplorerAuthenticationTests
{
    private static readonly Uri DevUrl = new("https://dev.crm.dynamics.com");
    private static readonly Uri TestUrl = new("https://test.crm.dynamics.com");

    private sealed class Harness : IDisposable
    {
        public FakeBackend Backend { get; } = new();
        public FakeHost Host { get; } = new();
        public AuthenticationCoordinator Coordinator { get; }
        public Mock<ILogger> Logger { get; } = new();
        public DataverseEnvironment? Environment { get; set; } = ExplorerTests.EnvironmentAt(DevUrl);
        public DataverseExplorerViewModel ViewModel { get; }
        public Dictionary<string, int> Loads { get; } = [];
        public bool SignedIn { get; set; }

        public Harness(params string[] categories)
        {
            Coordinator = Backend.Coordinator(Host);
            Backend.Prepare = _ => SignedIn ? Task.FromResult("b1") : throw FakeBackend.SignInRequired();
            Backend.SignIn = _ => { SignedIn = true; return Task.FromResult("b2"); };
            var providers = (categories.Length == 0 ? ["Tables", "Assemblies"] : categories)
                .Select((name, order) => (IExplorerCategoryProvider)new Category(name, order, this)).ToArray();
            ViewModel = new DataverseExplorerViewModel(providers, Logger.Object, getEnvironment: () => Task.FromResult(Environment),
                authentication: Coordinator);
            // As the tool window does: status changes reach Explorer on the UI thread.
            var ui = SynchronizationContext.Current!;
            Coordinator.StateChanged += (_, e) => ui.Post(_ => _ = ViewModel.OnAuthenticationChangedAsync(e), null);
        }

        public int LoadCount => Loads.Values.Sum();

        /// <summary>True if anything was logged with an exception, which the Output window shows as a stack trace.</summary>
        public bool LoggedException => Logger.Invocations.Any(call => call.Arguments.OfType<Exception>().Any());

        public void Dispose() => ViewModel.Dispose();

        private sealed class Category(string name, int order, Harness harness) : IExplorerCategoryProvider
        {
            public int Order => order;

            public CategoryNode CreateRoot(Guid? solutionId)
            {
                var root = new CategoryNode { Id = name, DisplayName = name };
                root.SetArtifactCategory(name);
                root.LoadChildrenAsync = _ =>
                {
                    // Reads fail like the backend transport does when the session needs interaction.
                    if (!harness.SignedIn) throw FakeBackend.SignInRequired();
                    harness.Loads[name] = harness.Loads.TryGetValue(name, out var count) ? count + 1 : 1;
                    root.Children.Add(new CustomApiNode { Id = name + "-child", DisplayName = name + " child", Parent = root });
                    return Task.CompletedTask;
                };
                return root;
            }
        }
    }

    [Fact]
    public void AutomaticLoadsCheckOnceNeverPromptAndSkipEveryCategory() => OnUI(async () =>
    {
        using var harness = new Harness();

        await harness.ViewModel.InitializeAsync();

        Assert.Equal(new[] { "auth.prepare" }, harness.Backend.Operations);
        Assert.Equal(0, harness.Host.Prompts);
        Assert.Equal(0, harness.LoadCount);
        Assert.All(harness.ViewModel.RootNodes, root => Assert.Equal(Strings.Explorer_SignedOut, root.LoadError));
        Assert.False(harness.LoggedException);
        Assert.True(harness.Coordinator.GetStatus(harness.Environment!)!.IsSignedOut);
    });

    [Fact]
    public void TheUsersRefreshOffersOneSignInForEveryCategory() => OnUI(async () =>
    {
        using var harness = new Harness("Tables", "Assemblies", "Packages");

        await harness.ViewModel.RefreshDeliberatelyAsync();

        var prompt = Assert.Single(harness.Host.Shown);
        Assert.Equal(Strings.Auth_Operation_RefreshExplorer, prompt.Operation);
        Assert.Equal(1, harness.Backend.Count("auth.signIn"));
        Assert.Equal(new[] { 1, 1, 1 }, new[] { "Tables", "Assemblies", "Packages" }.Select(name => harness.Loads[name]));
        Assert.All(harness.ViewModel.RootNodes, root => Assert.Null(root.LoadError));
    });

    [Fact]
    public void ACancelledSignInIsQuietAndTheNextRefreshMayOfferItAgain() => OnUI(async () =>
    {
        using var harness = new Harness();
        harness.Host.Confirm = (_, _) => Task.FromResult(false);

        await harness.ViewModel.RefreshDeliberatelyAsync();

        Assert.Equal(1, harness.Host.Prompts);
        Assert.Equal(0, harness.LoadCount);
        Assert.All(harness.ViewModel.RootNodes, root => Assert.Equal(Strings.Explorer_SignInCancelled, root.LoadError));
        Assert.False(harness.LoggedException);

        harness.Host.Confirm = (_, _) => Task.FromResult(true);
        await harness.ViewModel.RefreshDeliberatelyAsync();

        Assert.Equal(2, harness.Host.Prompts);
        Assert.Equal(2, harness.LoadCount);
    });

    [Fact]
    public void SigningInElsewhereLoadsTheBlockedCategoriesInPlace() => OnUI(async () =>
    {
        using var harness = new Harness();
        await harness.ViewModel.InitializeAsync();
        var roots = harness.ViewModel.RootNodes.ToArray();

        // The picker's or a command's Sign in. Explorer follows without prompting again.
        using (AuthenticationGesture.Begin(Strings.Auth_Operation_SignIn))
            await harness.Coordinator.SignInAsync(harness.Environment!, CancellationToken.None);
        await Idle();

        Assert.Equal(roots, harness.ViewModel.RootNodes);
        Assert.Equal(2, harness.LoadCount);
        Assert.All(roots, root => Assert.True(root.AreChildrenLoaded));
        Assert.All(roots, root => Assert.Null(root.LoadError));
        Assert.Equal(0, harness.Host.Prompts);
    });

    [Fact]
    public void OnlyADeliberateExpansionOffersSignIn() => OnUI(async () =>
    {
        using var harness = new Harness("Tables");
        harness.SignedIn = true;
        await harness.ViewModel.InitializeAsync();
        var staleStatus = harness.Coordinator.GetStatus(harness.Environment!)!;
        var child = harness.ViewModel.RootNodes[0].Children[0];
        var attempts = 0;
        child.LoadChildrenAsync = _ =>
        {
            attempts++;
            if (!harness.SignedIn) throw FakeBackend.SignInRequired("ada@contoso.com", "expired");
            return Task.CompletedTask;
        };
        // The cached session expires while Explorer is open.
        harness.SignedIn = false;

        // Expansion restored by the tree, for example after a search or virtualization.
        await harness.ViewModel.ExpandNodeAsync(child, deliberate: false);
        Assert.Equal(1, attempts);
        Assert.Equal(0, harness.Host.Prompts);
        Assert.Equal(Strings.Explorer_SignInRequired, child.LoadError);
        Assert.False(harness.LoggedException);

        // A delayed success notification from the initial load must not retry against the expired session.
        await harness.ViewModel.OnAuthenticationChangedAsync(new(harness.Environment!.ProfileId!.Value, staleStatus));
        Assert.Equal(1, attempts);

        await harness.ViewModel.ExpandNodeAsync(child, deliberate: true);
        Assert.Equal(1, harness.Host.Prompts);
        Assert.Equal(string.Format(Strings.Auth_Operation_ExpandExplorer, child.DisplayName), harness.Host.Shown[0].Operation);
        Assert.Equal(3, attempts);
        Assert.Null(child.LoadError);
    });

    [Fact]
    public void AnObsoleteEnvironmentNeverMarksOrLoadsTheCurrentView() => OnUI(async () =>
    {
        using var harness = new Harness();
        var dev = harness.Environment!;
        var pending = new TaskCompletionSource<string>();
        harness.Backend.Prepare = request => request.GetProperty("profileId").GetGuid() == dev.ProfileId
            ? pending.Task
            : Task.FromResult("b-test");
        harness.SignedIn = true;
        var obsolete = harness.ViewModel.RefreshAsync();

        harness.Environment = ExplorerTests.EnvironmentAt(TestUrl);
        await harness.ViewModel.RefreshAsync();
        pending.SetException(FakeBackend.SignInRequired());
        await obsolete;

        Assert.Equal(2, harness.LoadCount);
        Assert.All(harness.ViewModel.RootNodes, root => Assert.Null(root.LoadError));
        Assert.All(harness.ViewModel.RootNodes, root => Assert.True(root.AreChildrenLoaded));
    });

    [Fact]
    public void AnotherAccountReloadsEverythingSoNothingFromThePreviousIdentityRemains() => OnUI(async () =>
    {
        using var harness = new Harness();
        harness.SignedIn = true;
        harness.Backend.Account = "ada@contoso.com";
        await harness.ViewModel.InitializeAsync();
        var before = harness.ViewModel.RootNodes.ToArray();

        harness.Backend.Account = "grace@contoso.com";
        using (AuthenticationGesture.Begin(Strings.Auth_Operation_SwitchAccount))
            await harness.Coordinator.SignInAsync(harness.Environment!, CancellationToken.None);
        await Idle();

        Assert.Empty(harness.ViewModel.RootNodes.Intersect(before));
        Assert.All(before, root => Assert.True(root.SessionToken.IsCancellationRequested));
        Assert.Equal(4, harness.LoadCount);
    });

    [Fact]
    public void TheSameAccountSigningInAgainKeepsTheView() => OnUI(async () =>
    {
        using var harness = new Harness();
        harness.SignedIn = true;
        harness.Backend.Account = "ada@contoso.com";
        await harness.ViewModel.InitializeAsync();
        var before = harness.ViewModel.RootNodes.ToArray();

        using (AuthenticationGesture.Begin(Strings.Auth_Operation_SignIn))
            await harness.Coordinator.SignInAsync(harness.Environment!, CancellationToken.None);
        await Idle();

        Assert.Equal(before, harness.ViewModel.RootNodes);
        Assert.Equal(2, harness.LoadCount);
    });

    [Fact]
    public void SigningOutClearsTheLoadedContent() => OnUI(async () =>
    {
        using var harness = new Harness();
        harness.SignedIn = true;
        await harness.ViewModel.InitializeAsync();
        var before = harness.ViewModel.RootNodes.ToArray();

        harness.SignedIn = false;
        await harness.Coordinator.SignOutAsync(harness.Environment!, CancellationToken.None);
        await Idle();

        Assert.Empty(harness.ViewModel.RootNodes.Intersect(before));
        Assert.All(harness.ViewModel.RootNodes, root => Assert.False(root.AreChildrenLoaded));
        Assert.All(harness.ViewModel.RootNodes, root => Assert.Equal(Strings.Explorer_SignedOut, root.LoadError));
        Assert.Equal(0, harness.Host.Prompts);
    });

    [Fact]
    public void NoSelectedEnvironmentLoadsNothingAndAuthenticatesNothing() => OnUI(async () =>
    {
        using var harness = new Harness();
        harness.Environment = null;

        await harness.ViewModel.RefreshDeliberatelyAsync();

        Assert.Empty(harness.ViewModel.RootNodes);
        Assert.Empty(harness.Backend.Operations);
        Assert.False(harness.LoggedException);
    });

    [Fact]
    public void ConnectivityFailuresAreReportedOnceWithoutPromptingOrLoading() => OnUI(async () =>
    {
        using var harness = new Harness();
        harness.Backend.Prepare = _ => throw new CliBackendException("transient", "Dataverse is unavailable. Try again later.");

        await harness.ViewModel.RefreshDeliberatelyAsync();

        Assert.Equal(0, harness.Host.Prompts);
        Assert.Equal(0, harness.LoadCount);
        Assert.All(harness.ViewModel.RootNodes, root => Assert.Equal("Dataverse is unavailable. Try again later.", root.LoadError));
        Assert.Null(harness.Coordinator.GetStatus(harness.Environment!));
    });

    private static async Task Idle()
    {
        // Lets reloads started by status notifications finish on the UI thread.
        for (var i = 0; i < 5; i++)
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Runs a test on an STA thread with a dispatcher, as Explorer runs in Visual Studio.</summary>
    private static void OnUI(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            var task = test();
            _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            using var timeout = new Timer(_ => frame.Continue = false, null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
            Dispatcher.PushFrame(frame);
            failure = task.IsCompleted ? task.Exception?.GetBaseException() : new TimeoutException("The test did not finish.");
            dispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
#nullable restore
