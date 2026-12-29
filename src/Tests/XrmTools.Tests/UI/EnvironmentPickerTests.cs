#nullable enable
namespace XrmTools.Tests.UI;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.Imaging;
using Moq;
using Xunit;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.Services;
using XrmTools.DataverseExplorer.ViewModels;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Shell.Styles;
using XrmTools.Tests.Environments;
using XrmTools.UI;

public sealed class EnvironmentPickerTests
{
    private static readonly Guid DevId = Guid.Parse("d0000000-0000-0000-0000-0000000000d1");
    private static readonly Guid TestId = Guid.Parse("d0000000-0000-0000-0000-0000000000d2");
    private static readonly Guid AppId = Guid.Parse("d0000000-0000-0000-0000-0000000000d3");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DataverseEnvironment Dev => new() { Name = "Contoso Dev", ConnectionString = "https://contoso-dev.crm4.dynamics.com", ProfileId = DevId };
    private static DataverseEnvironment Test => new() { Name = "Fabrikam Test", ConnectionString = "https://fabrikam-test.crm.dynamics.com", ProfileId = TestId };
    private static DataverseEnvironment App => new()
    {
        Name = "Build", ProfileId = AppId,
        ConnectionString = "Url=https://build.crm.dynamics.com;ClientId=11111111-1111-1111-1111-111111111111;ClientSecret={env:XRMTOOLS_CLIENT_SECRET}"
    };

    private static (EnvironmentPickerViewModel Picker, FakeActions Actions, FakeBackend Backend, AuthenticationCoordinator Coordinator) Create(
        DataverseEnvironment? selected, string? unresolved = null, params DataverseEnvironment[] environments)
    {
        var backend = new FakeBackend();
        var coordinator = backend.Coordinator(new FakeHost());
        var actions = new FakeActions { Snapshot = new(environments.Length == 0 ? [Dev, Test, App] : environments, selected, unresolved) };
        return (new EnvironmentPickerViewModel(actions, coordinator), actions, backend, coordinator);
    }

    [Fact]
    public async Task LoadingAndRenderingNeverAuthenticates()
    {
        var (picker, actions, backend, _) = Create(Dev);

        await picker.LoadAsync();
        picker.Query = "contoso";
        _ = picker.Environments.Select(choice => (choice.StatusText, choice.AutomationName, choice.IsSignedIn, choice.StatusMoniker)).ToList();

        Assert.Empty(backend.Operations);
        Assert.Equal(1, actions.Reads);
        Assert.Empty(actions.Calls);
    }

    [Fact]
    public async Task FiltersByNameOrUrlAndReportsNoMatches()
    {
        var (picker, _, _, _) = Create(Dev);
        await picker.LoadAsync();

        picker.Query = "fabrikam";
        Assert.Equal(new[] { "Fabrikam Test" }, picker.FilteredEnvironments.Cast<EnvironmentChoice>().Select(choice => choice.Name));
        picker.Query = "crm4";
        Assert.Equal(new[] { "Contoso Dev" }, picker.FilteredEnvironments.Cast<EnvironmentChoice>().Select(choice => choice.Name));
        picker.Query = "  BUILD ";
        Assert.Equal(new[] { "Build" }, picker.FilteredEnvironments.Cast<EnvironmentChoice>().Select(choice => choice.Name));
        picker.Query = "nothing";
        Assert.False(picker.HasMatches);
        picker.Query = "";
        Assert.Equal(3, picker.FilteredEnvironments.Cast<object>().Count());
        Assert.Equal("contoso-dev.crm4.dynamics.com", picker.Environments[0].Host);
    }

    [Fact]
    public async Task MarksExactlyTheCurrentEnvironment()
    {
        var (picker, actions, _, _) = Create(Test);
        await picker.LoadAsync();

        Assert.Equal("Fabrikam Test", picker.Caption);
        Assert.Equal(new[] { false, true, false }, picker.Environments.Select(choice => choice.IsCurrent));
        Assert.Contains("current", picker.Current!.AutomationName);

        actions.Snapshot = actions.Snapshot with { Selected = Dev };
        await picker.OnEnvironmentChanged();
        Assert.Equal(new[] { true, false, false }, picker.Environments.Select(choice => choice.IsCurrent));
    }

    [Fact]
    public async Task UnknownStatusIsDistinctFromConfirmedSignOut()
    {
        var (picker, _, backend, coordinator) = Create(Dev);
        await picker.LoadAsync();
        var unknown = picker.Current!;
        Assert.False(unknown.HasStatus);
        Assert.Equal("Status unknown", unknown.StatusText);
        Assert.False(unknown.IsSignedIn);
        // Unknown offers both directions; nothing is claimed about the session.
        Assert.True(unknown.CanSignIn && unknown.CanSignOut && !unknown.CanSwitchAccount);

        await coordinator.SignOutAsync(Dev, Token);
        picker.OnAuthenticationChanged(DevId);

        Assert.Equal("Signed out", picker.Current!.StatusText);
        Assert.True(picker.Current.CanSignIn && !picker.Current.CanSignOut && !picker.Current.CanSwitchAccount);
        Assert.False(picker.Current.IsSignedIn);
        Assert.Equal(new[] { "auth.signOut" }, backend.Operations);
    }

    [Fact]
    public async Task SignedInDelegatedEnvironmentsOfferSwitchAndSignOut()
    {
        var (picker, _, backend, coordinator) = Create(Dev);
        backend.Prepare = _ => Task.FromResult("b1");
        backend.Account = "ada@contoso.com";
        await coordinator.PrepareAsync(Dev, false, Token);
        await picker.LoadAsync();

        var current = picker.Current!;
        Assert.Equal("Signed in as ada@contoso.com", current.StatusText);
        Assert.True(current.IsSignedIn);
        Assert.Equal(Microsoft.VisualStudio.Imaging.KnownMonikers.Account, current.StatusMoniker);
        Assert.Contains("ada@contoso.com", current.AutomationName);
        Assert.Contains("ada@contoso.com", picker.CaptionToolTip);
        Assert.True(picker.SwitchAccountCommand.CanExecute(null));
        Assert.True(picker.SignOutCommand.CanExecute(null));
        Assert.False(picker.SignInCommand.CanExecute(null));
        Assert.True(picker.TestConnectionCommand.CanExecute(null));
    }

    [Fact]
    public async Task AuthenticationChangeRefreshesClosedSelectorTooltip()
    {
        var (picker, _, backend, coordinator) = Create(Dev);
        await picker.LoadAsync();
        var changed = new List<string?>();
        picker.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        backend.Prepare = _ => Task.FromResult("b1");
        backend.Account = "ada@contoso.com";
        await coordinator.PrepareAsync(Dev, false, Token);
        picker.OnAuthenticationChanged(DevId);

        Assert.Contains(nameof(picker.CaptionToolTip), changed);
        Assert.Contains("ada@contoso.com", picker.CaptionToolTip);
    }

    [Fact]
    public async Task ApplicationEnvironmentsNeverOfferDelegatedActions()
    {
        var (picker, actions, _, _) = Create(App);
        await picker.LoadAsync();

        Assert.True(picker.Current!.IsApplication);
        Assert.False(picker.SignInCommand.CanExecute(null));
        Assert.False(picker.SwitchAccountCommand.CanExecute(null));
        Assert.False(picker.SignOutCommand.CanExecute(null));
        Assert.True(picker.EditCommand.CanExecute(null));
        Assert.True(picker.TestConnectionCommand.CanExecute(null));

        await picker.EditCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "edit:Build" }, actions.Calls);
    }

    [Fact]
    public async Task AuthenticatedApplicationUsesApplicationIconAndKnownIdentity()
    {
        var (picker, _, backend, coordinator) = Create(App);
        backend.Prepare = _ => Task.FromResult("app-binding");
        backend.Account = "application identity";
        await coordinator.PrepareAsync(App, false, Token);
        await picker.LoadAsync();

        Assert.True(picker.Current!.IsSignedIn);
        Assert.Equal(Microsoft.VisualStudio.Imaging.KnownMonikers.Application, picker.Current.StatusMoniker);
        Assert.Contains("application identity", picker.Current.StatusText);
        Assert.Contains("application identity", picker.Current.AutomationName);
    }

    [Fact]
    public void PickerUsesThemedItemsAndShowsContextSeparatorOnlyForActions() => OnSta(() =>
    {
        var (model, actions, _, _) = Create(null);
        model.LoadAsync().GetAwaiter().GetResult();
        var picker = new EnvironmentPicker { DataContext = model };
        var list = Assert.IsType<XrmTools.Shell.Controls.ListBox>(picker.FindName("List"));
        var separator = Assert.IsType<XrmTools.Shell.Controls.Separator>(picker.FindName("ActionsSeparator"));
        PumpBindings();

        Assert.Equal(typeof(XrmTools.Shell.Controls.ListBoxItem), list.ItemContainerStyle.TargetType);
        Assert.Same(ShellStyles.ListBoxItem, list.ItemContainerStyle.BasedOn);
        Assert.Equal(Visibility.Collapsed, separator.Visibility);
        Assert.Null(picker.FindName("TestButton"));
        Assert.Null(picker.FindName("CurrentHeading"));

        actions.Snapshot = actions.Snapshot with { Selected = Dev };
        model.LoadAsync().GetAwaiter().GetResult();
        PumpBindings();
        Assert.Equal(Visibility.Visible, separator.Visibility);

        actions.Snapshot = actions.Snapshot with { Selected = App };
        model.LoadAsync().GetAwaiter().GetResult();
        PumpBindings();
        Assert.Equal(Visibility.Visible, separator.Visibility);
        var edit = Assert.IsType<XrmTools.Shell.Controls.Button>(picker.FindName("EditButton"));
        edit.IsEnabled = false;
        PumpBindings();
        Assert.Equal(Visibility.Collapsed, separator.Visibility);
    });

    [Fact]
    public void IdentityIconIsVisibleOnlyForKnownAuthenticatedSessions() => OnSta(() =>
    {
        var picker = new EnvironmentPicker();
        var list = Assert.IsType<XrmTools.Shell.Controls.ListBox>(picker.FindName("List"));
        var content = Assert.IsType<Grid>(list.ItemTemplate.LoadContent());
        var icon = Assert.IsType<CrispImage>(content.FindName("IdentityIcon"));
        var choice = new EnvironmentChoice(Dev);
        content.DataContext = choice;
        PumpBindings();

        Assert.Equal(Visibility.Collapsed, icon.Visibility);
        choice.Status = new(AuthenticationState.SignInRequired, Reason: "noSession");
        PumpBindings();
        Assert.Equal(Visibility.Collapsed, icon.Visibility);
        choice.Status = new(AuthenticationState.SignedIn, "ada@contoso.com");
        PumpBindings();
        Assert.Equal(Visibility.Visible, icon.Visibility);
        Assert.Equal(KnownMonikers.Account, icon.Moniker);
        Assert.Equal("Signed in as ada@contoso.com", icon.ToolTip);
        choice.Status = new(AuthenticationState.CredentialsUnavailable);
        PumpBindings();
        Assert.Equal(Visibility.Collapsed, icon.Visibility);
    });

    [Fact]
    public void NavigationTabsLoadSolutionsLazilyAndKeepIndependentFilters() => OnSta(() =>
    {
        var (model, _, backend, _) = Create(Dev);
        model.LoadAsync().GetAwaiter().GetResult();
        var data = new Mock<IExplorerDataService>(MockBehavior.Strict);
        data.Setup(service => service.ListSolutionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ExplorerSolution(Guid.NewGuid(), "Sales", "sales"), new ExplorerSolution(Guid.NewGuid(), "Core", "core")]);
        using var explorer = new DataverseExplorerViewModel([], Mock.Of<ILogger>(),
            getEnvironment: () => Task.FromResult<DataverseEnvironment?>(Dev), data: data.Object);
        explorer.RefreshAsync().GetAwaiter().GetResult();
        var picker = new EnvironmentPicker { DataContext = model };
        picker.SetExplorer(explorer);
        var tabs = Assert.IsType<XrmTools.Shell.Controls.TabControl>(picker.FindName("Tabs"));
        var search = Assert.IsType<XrmTools.Shell.Controls.TextBox>(picker.FindName("SolutionSearch"));
        var choices = Assert.IsType<XrmTools.Shell.Controls.ListBox>(picker.FindName("SolutionList"));

        model.Query = "fabrikam";
        picker.OpenTabAsync(0).GetAwaiter().GetResult();
        Assert.Equal(0, tabs.SelectedIndex);
        data.Verify(service => service.ListSolutionsAsync(It.IsAny<CancellationToken>()), Times.Never);
        picker.OpenTabAsync(1).GetAwaiter().GetResult();
        Assert.Equal(1, tabs.SelectedIndex);
        search.Text = "sales";
        Assert.Equal(2, choices.Items.Count);
        picker.OpenTabAsync(0).GetAwaiter().GetResult();
        Assert.Equal("fabrikam", model.Query);
        picker.OpenTabAsync(1).GetAwaiter().GetResult();
        Assert.Equal("sales", search.Text);
        Assert.Equal(2, choices.Items.Count);
        data.Verify(service => service.ListSolutionsAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(backend.Operations);
    });

    private static void PumpBindings()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Picker test timed out.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public async Task SelectingIsLocalAndDelegatesToTheProvider()
    {
        var (picker, actions, backend, _) = Create(Dev);
        await picker.LoadAsync();

        await picker.SelectAsync(picker.Environments[1]);
        await picker.SelectAsync(picker.Current);

        Assert.Equal(new[] { "select:Fabrikam Test" }, actions.Calls);
        Assert.Empty(backend.Operations);
    }

    [Fact]
    public async Task ActionsTargetTheCurrentEnvironment()
    {
        var (picker, actions, _, _) = Create(Dev);
        await picker.LoadAsync();

        await picker.SignInCommand.ExecuteAsync(null);
        await picker.TestConnectionCommand.ExecuteAsync(null);
        await picker.ManageCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "signIn:Contoso Dev:False", "test:Contoso Dev", "edit:Contoso Dev" }, actions.Calls);
    }

    [Fact]
    public async Task AnUnresolvedSelectionOffersCreateSelectAndDismissOnce()
    {
        var (picker, actions, _, _) = Create(null, "https://new-org.crm.dynamics.com/");
        var notices = new List<EnvironmentNotice?>();
        picker.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(picker.Notice)) notices.Add(picker.Notice); };
        var selectRequested = 0;
        picker.SelectExistingRequested += (_, _) => selectRequested++;

        await picker.LoadAsync();
        await picker.LoadAsync();

        var notice = Assert.Single(notices)!;
        Assert.Equal(EnvironmentNoticeKind.Unresolved, notice.Kind);
        Assert.Contains("https://new-org.crm.dynamics.com/", notice.Message);
        Assert.Equal(new[] { EnvironmentNoticeAction.Create, EnvironmentNoticeAction.SelectExisting, EnvironmentNoticeAction.Dismiss },
            notice.Actions.Select(action => action.Action));
        Assert.Equal("new-org.crm.dynamics.com (not saved)", picker.Caption);

        await picker.RunNoticeActionAsync(EnvironmentNoticeAction.Create);
        Assert.Equal(new[] { "edit:new:https://new-org.crm.dynamics.com/" }, actions.Calls);
        await picker.RunNoticeActionAsync(EnvironmentNoticeAction.SelectExisting);
        Assert.Equal(1, selectRequested);
    }

    [Fact]
    public async Task ADismissedNoticeStaysHiddenUntilItsConditionChanges()
    {
        var (picker, actions, _, _) = Create(null, "https://new-org.crm.dynamics.com");
        await picker.LoadAsync();
        await picker.RunNoticeActionAsync(EnvironmentNoticeAction.Dismiss);
        Assert.Null(picker.Notice);

        await picker.OnEnvironmentChanged();
        Assert.Null(picker.Notice);

        // Resolved, then the same condition again: it is shown again.
        actions.Snapshot = actions.Snapshot with { Selected = Dev, UnresolvedUrl = null };
        await picker.OnEnvironmentChanged();
        Assert.Null(picker.Notice);
        actions.Snapshot = actions.Snapshot with { Selected = null, UnresolvedUrl = "https://new-org.crm.dynamics.com" };
        await picker.OnEnvironmentChanged();
        Assert.Equal(EnvironmentNoticeKind.Unresolved, picker.Notice!.Kind);
    }

    [Fact]
    public async Task NoEnvironmentWithoutSavedProfilesOffersOnlyCreateAndDismiss()
    {
        var backend = new FakeBackend();
        var actions = new FakeActions { Snapshot = new([], null, null) };
        var picker = new EnvironmentPickerViewModel(actions, backend.Coordinator(new FakeHost()));
        await picker.LoadAsync();

        Assert.Equal(EnvironmentNoticeKind.NoEnvironment, picker.Notice!.Kind);
        Assert.Equal(new[] { EnvironmentNoticeAction.Create, EnvironmentNoticeAction.Dismiss }, picker.Notice.Actions.Select(action => action.Action));
    }

    [Fact]
    public async Task ASignInRequirementShowsOneNoticeThatClearsAfterSignIn()
    {
        var (picker, _, backend, coordinator) = Create(Dev);
        await picker.LoadAsync();
        Assert.Null(picker.Notice);
        var notices = new List<EnvironmentNotice?>();
        picker.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(picker.Notice)) notices.Add(picker.Notice); };

        backend.Prepare = _ => throw FakeBackend.SignInRequired("ada@contoso.com", "expired");
        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev, false, Token));
            picker.OnAuthenticationChanged(DevId);
        }
        Assert.Equal(EnvironmentNoticeKind.SignInRequired, Assert.Single(notices)!.Kind);
        Assert.Equal(EnvironmentNoticeAction.SignIn, Assert.Single(picker.Notice!.Actions).Action);

        backend.Prepare = _ => Task.FromResult("b1");
        await coordinator.PrepareAsync(Dev, false, Token);
        picker.OnAuthenticationChanged(DevId);
        Assert.Null(picker.Notice);
        Assert.Equal(2, notices.Count);
    }

    [Fact]
    public async Task ANoticeForAnotherEnvironmentIsNeverShown()
    {
        var (picker, _, backend, coordinator) = Create(Dev);
        await picker.LoadAsync();

        backend.Prepare = _ => throw FakeBackend.SignInRequired();
        await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Test, false, Token));
        picker.OnAuthenticationChanged(TestId);

        Assert.Null(picker.Notice);
        Assert.Equal("Signed out", picker.Environments[1].StatusText);
    }

    [Fact]
    public async Task ApplicationCredentialFailuresOfferEditAndTestNotSignIn()
    {
        var (picker, _, backend, coordinator) = Create(App);
        await picker.LoadAsync();

        backend.Prepare = _ => throw new CliBackendException("missingCredential", "XRMTOOLS_CLIENT_SECRET is not set.");
        await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(App, false, Token));
        picker.OnAuthenticationChanged(AppId);

        Assert.Equal(EnvironmentNoticeKind.CredentialsUnavailable, picker.Notice!.Kind);
        Assert.Contains("XRMTOOLS_CLIENT_SECRET is not set.", picker.Notice.Message);
        Assert.Equal(new[] { EnvironmentNoticeAction.Edit, EnvironmentNoticeAction.TestConnection },
            picker.Notice.Actions.Select(action => action.Action));
    }

    [Fact]
    public async Task AnEnvironmentChangeClearsTheObsoleteNotice()
    {
        var (picker, actions, backend, coordinator) = Create(Dev);
        backend.Prepare = _ => throw FakeBackend.SignInRequired();
        await Assert.ThrowsAsync<CliBackendException>(() => coordinator.PrepareAsync(Dev, false, Token));
        await picker.LoadAsync();
        Assert.Equal(EnvironmentNoticeKind.SignInRequired, picker.Notice!.Kind);

        actions.Snapshot = actions.Snapshot with { Selected = Test };
        await picker.OnEnvironmentChanged();

        Assert.Null(picker.Notice);
    }

    [Fact]
    public async Task AnOlderLoadNeverOverwritesANewerSelection()
    {
        var (picker, actions, _, _) = Create(Dev);
        var slow = new TaskCompletionSource<EnvironmentSelectionSnapshot>();
        actions.Read = () => slow.Task;
        var first = picker.LoadAsync();

        actions.Read = null;
        actions.Snapshot = actions.Snapshot with { Selected = Test };
        await picker.LoadAsync();
        slow.SetResult(actions.Snapshot with { Selected = Dev });
        await first;

        Assert.Equal("Fabrikam Test", picker.Current!.Name);
    }

    internal sealed class FakeActions : IEnvironmentActions
    {
        public EnvironmentSelectionSnapshot Snapshot { get; set; } = new([], null, null);
        public Func<Task<EnvironmentSelectionSnapshot>>? Read { get; set; }
        public List<string> Calls { get; } = [];
        public int Reads { get; private set; }

        public Task<EnvironmentSelectionSnapshot> ReadAsync()
        {
            Reads++;
            return Read?.Invoke() ?? Task.FromResult(Snapshot);
        }

        public Task SelectAsync(DataverseEnvironment environment) => Record("select:" + environment.Name);
        public Task SignInAsync(DataverseEnvironment environment, bool switching) => Record($"signIn:{environment.Name}:{switching}");
        public Task SignOutAsync(DataverseEnvironment environment) => Record("signOut:" + environment.Name);
        public Task TestConnectionAsync(DataverseEnvironment environment) => Record("test:" + environment.Name);
        public Task EditAsync(DataverseEnvironment? environment, string? newUrl = null) =>
            Record(environment is null ? "edit:new:" + newUrl : "edit:" + environment.Name);

        private Task Record(string call)
        {
            Calls.Add(call);
            return Task.CompletedTask;
        }
    }
}
#nullable restore
