#nullable enable
namespace XrmTools.UI;

using CommunityToolkit.Mvvm.Input;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using XrmTools.Environments;
using XrmTools.Resources;

/// <summary>One saved environment in the picker, with the authentication status Visual Studio last observed for it.</summary>
internal sealed class EnvironmentChoice(DataverseEnvironment environment) : ViewModelBase
{
    private AuthenticationStatus? status;
    private bool isCurrent;

    public DataverseEnvironment Environment { get; } = environment;
    public string Name => Environment.Name ?? "";
    public string Url => Environment.Url ?? "";
    public string Host => Uri.TryCreate(Url, UriKind.Absolute, out var link) ? link.Host : Url;
    public bool IsApplication { get; } = AuthenticationCoordinator.IsApplication(environment);

    public bool IsCurrent
    {
        get => isCurrent;
        set { if (SetProperty(ref isCurrent, value)) OnPropertyChanged(nameof(AutomationName)); }
    }

    /// <summary>Null when unknown: nothing has authenticated this environment in this Visual Studio session yet.</summary>
    public AuthenticationStatus? Status
    {
        get => status;
        set
        {
            if (!SetProperty(ref status, value)) return;
            foreach (var name in new[] { nameof(StatusText), nameof(Account), nameof(IsSignedIn), nameof(HasStatus), nameof(AutomationName),
                nameof(StatusMoniker), nameof(Heading), nameof(CanSignIn), nameof(CanSwitchAccount), nameof(CanSignOut) })
                OnPropertyChanged(name);
        }
    }

    public bool IsSignedIn => Status?.State == AuthenticationState.SignedIn;
    public bool HasStatus => Status is not null;
    /// <summary>A status glyph. Unknown has its own glyph, distinct from a confirmed sign-out.</summary>
    public ImageMoniker StatusMoniker => Status switch
    {
        null => KnownMonikers.OnlineStatusUnknown,
        { State: AuthenticationState.SignedIn } => KnownMonikers.OnlineStatusAvailable,
        { IsSignedOut: true } => KnownMonikers.OnlineStatusOffline,
        _ => KnownMonikers.StatusWarning,
    };
    public string? Account => IsSignedIn ? Status!.Account : null;
    public string StatusText => Status switch
    {
        null => Strings.Picker_StatusUnknown,
        { State: AuthenticationState.SignedIn } when IsApplication => Strings.Picker_StatusConnected,
        { State: AuthenticationState.SignedIn, Account: { } account } => string.Format(Strings.Picker_StatusSignedInAs, account),
        { State: AuthenticationState.SignedIn } => Strings.Picker_StatusSignedIn,
        { IsSignedOut: true } => Strings.Picker_StatusSignedOut,
        { State: AuthenticationState.SignInRequired } => Strings.Picker_StatusSignInRequired,
        _ => Strings.Picker_StatusCredentialsUnavailable,
    };

    public string AutomationName => string.Join(", ", new[] { Name, Host, StatusText, IsCurrent ? Strings.Picker_Current : null }
        .Where(part => !string.IsNullOrEmpty(part)));

    /// <summary>The heading of the current environment's actions, for example "Contoso Dev · Signed in as ada@contoso.com".</summary>
    public string Heading => $"{Name} · {StatusText}";

    // Delegated profiles only; application credentials never offer delegated sign-in. Unknown offers both directions.
    public bool CanSignIn => !IsApplication && !IsSignedIn;
    public bool CanSwitchAccount => !IsApplication && IsSignedIn;
    public bool CanSignOut => !IsApplication && Status?.IsSignedOut != true;
}

internal enum EnvironmentNoticeKind { NoEnvironment, Unresolved, SignInRequired, CredentialsUnavailable }

internal enum EnvironmentNoticeAction { SignIn, Create, SelectExisting, Edit, TestConnection, Dismiss }

/// <summary>
/// An actionable condition for the selected environment, shown as a native InfoBar. <see cref="Key"/> identifies the
/// condition, so an unchanged condition is never shown twice and a dismissed one stays dismissed until it changes.
/// </summary>
internal sealed record EnvironmentNotice(EnvironmentNoticeKind Kind, string Key, string Message,
    IReadOnlyList<(EnvironmentNoticeAction Action, string Text)> Actions);

/// <summary>
/// The reusable environment picker. Displaying it, opening its list and rendering statuses never authenticates or contacts
/// Dataverse: statuses come from <see cref="AuthenticationCoordinator.GetStatus"/>. Selection is local; sign-in, switch account
/// and test are explicit actions. Call <see cref="LoadAsync"/>, <see cref="OnEnvironmentChanged"/> and
/// <see cref="OnAuthenticationChanged"/> on the UI thread.
/// </summary>
internal sealed class EnvironmentPickerViewModel : ViewModelBase
{
    private readonly IEnvironmentActions actions;
    private readonly AuthenticationCoordinator? authentication;
    private readonly ListCollectionView view;
    private EnvironmentChoice? current;
    private string? unresolvedUrl;
    private string query = "";
    private bool isLoaded;
    private int loadVersion;
    private string? dismissed;
    private EnvironmentNotice? notice;

    public EnvironmentPickerViewModel(IEnvironmentActions actions, AuthenticationCoordinator? authentication)
    {
        this.actions = actions;
        this.authentication = authentication;
        view = new ListCollectionView(Environments) { Filter = item => Matches((EnvironmentChoice)item, query) };
        SelectCommand = new AsyncRelayCommand<EnvironmentChoice>(SelectAsync);
        SignInCommand = new AsyncRelayCommand(() => RunAsync(choice => actions.SignInAsync(choice.Environment, false)), () => Current?.CanSignIn == true);
        SwitchAccountCommand = new AsyncRelayCommand(() => RunAsync(choice => actions.SignInAsync(choice.Environment, true)), () => Current?.CanSwitchAccount == true);
        SignOutCommand = new AsyncRelayCommand(() => RunAsync(choice => actions.SignOutAsync(choice.Environment)), () => Current?.CanSignOut == true);
        TestConnectionCommand = new AsyncRelayCommand(() => RunAsync(choice => actions.TestConnectionAsync(choice.Environment)), () => Current is not null);
        EditCommand = new AsyncRelayCommand(() => RunAsync(choice => actions.EditAsync(choice.Environment)), () => Current is not null);
        AddCommand = new AsyncRelayCommand(() => actions.EditAsync(null, unresolvedUrl));
        ManageCommand = new AsyncRelayCommand(() => actions.EditAsync(Current?.Environment));
    }

    public ObservableCollection<EnvironmentChoice> Environments { get; } = [];
    /// <summary>The environments matching <see cref="Query"/>, by name or URL.</summary>
    public ICollectionView FilteredEnvironments => view;

    public string Query
    {
        get => query;
        set
        {
            if (!SetProperty(ref query, value ?? "")) return;
            view.Refresh();
            OnPropertyChanged(nameof(HasMatches));
        }
    }

    public bool HasMatches => !view.IsEmpty;
    public bool IsLoaded { get => isLoaded; private set => SetProperty(ref isLoaded, value); }

    public EnvironmentChoice? Current
    {
        get => current;
        private set
        {
            if (!SetProperty(ref current, value)) return;
            foreach (var choice in Environments)
                choice.IsCurrent = ReferenceEquals(choice, value);
            OnPropertyChanged(nameof(Caption));
            OnPropertyChanged(nameof(CaptionToolTip));
            NotifyCommands();
        }
    }

    /// <summary>A solution or project selection that names no saved environment.</summary>
    public string? UnresolvedUrl
    {
        get => unresolvedUrl;
        private set { if (SetProperty(ref unresolvedUrl, value)) { OnPropertyChanged(nameof(Caption)); OnPropertyChanged(nameof(CaptionToolTip)); } }
    }

    public string Caption => Current?.Name ??
        (UnresolvedUrl is { } url ? string.Format(Strings.Picker_UnresolvedCaption, Uri.TryCreate(url, UriKind.Absolute, out var link) ? link.Host : url)
            : Strings.Picker_SelectEnvironment);

    public string CaptionToolTip => Current is { } selected
        ? $"{selected.Name}{System.Environment.NewLine}{selected.Url}{System.Environment.NewLine}{selected.StatusText}"
        : UnresolvedUrl is { } url ? string.Format(Strings.Notice_Unresolved, url) : Strings.Picker_SelectEnvironment;

    /// <summary>The condition to show in an InfoBar, or null. Changes only when the condition changes.</summary>
    public EnvironmentNotice? Notice { get => notice; private set => SetProperty(ref notice, value); }

    /// <summary>Raised when a notice asks to choose an existing environment; the host opens the picker's list.</summary>
    public event EventHandler? SelectExistingRequested;

    public IAsyncRelayCommand<EnvironmentChoice> SelectCommand { get; }
    public IAsyncRelayCommand SignInCommand { get; }
    public IAsyncRelayCommand SwitchAccountCommand { get; }
    public IAsyncRelayCommand SignOutCommand { get; }
    public IAsyncRelayCommand TestConnectionCommand { get; }
    public IAsyncRelayCommand EditCommand { get; }
    public IAsyncRelayCommand AddCommand { get; }
    public IAsyncRelayCommand ManageCommand { get; }

    internal static bool Matches(EnvironmentChoice choice, string query)
    {
        var text = query.Trim();
        return text.Length == 0 || choice.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
            choice.Url.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>Reads the saved environments and the selection. One local catalog read; no authentication.</summary>
    public async Task LoadAsync()
    {
        var version = ++loadVersion;
        var snapshot = await actions.ReadAsync();
        // A later load, for example after another selection change, owns the result.
        if (version != loadVersion) return;
        var previous = Environments.ToDictionary(choice => choice.Environment.ProfileId ?? Guid.Empty);
        Environments.Clear();
        EnvironmentChoice? selected = null;
        foreach (var environment in snapshot.Environments)
        {
            var choice = new EnvironmentChoice(environment) { Status = StatusOf(environment) };
            Environments.Add(choice);
            if (environment.ProfileId is { } id && id == snapshot.Selected?.ProfileId)
                selected = choice;
        }
        current = null;
        Current = selected;
        UnresolvedUrl = selected is null ? snapshot.UnresolvedUrl : null;
        IsLoaded = true;
        OnPropertyChanged(nameof(HasMatches));
        UpdateNotice();
    }

    /// <summary>Applies a selection made anywhere: this picker, the toolbar, a command or the environment editor.</summary>
    public Task OnEnvironmentChanged() => LoadAsync();

    /// <summary>Refreshes one environment's status from the coordinator. No authentication.</summary>
    public void OnAuthenticationChanged(Guid profileId)
    {
        foreach (var choice in Environments.Where(choice => choice.Environment.ProfileId == profileId))
            choice.Status = StatusOf(choice.Environment);
        NotifyCommands();
        UpdateNotice();
    }

    /// <summary>Hides the notice until its condition changes.</summary>
    public void Dismiss(string key)
    {
        dismissed = key;
        UpdateNotice();
    }

    public async Task SelectAsync(EnvironmentChoice? choice)
    {
        if (choice is null || ReferenceEquals(choice, Current)) return;
        // Local only. The provider announces the change, and every picker, the toolbar and consumers follow it.
        await actions.SelectAsync(choice.Environment);
    }

    public Task RunNoticeActionAsync(EnvironmentNoticeAction action)
    {
        switch (action)
        {
            case EnvironmentNoticeAction.SignIn: return SignInCommand.ExecuteAsync(null);
            case EnvironmentNoticeAction.Create: return AddCommand.ExecuteAsync(null);
            case EnvironmentNoticeAction.Edit: return EditCommand.ExecuteAsync(null);
            case EnvironmentNoticeAction.TestConnection: return TestConnectionCommand.ExecuteAsync(null);
            case EnvironmentNoticeAction.SelectExisting:
                SelectExistingRequested?.Invoke(this, EventArgs.Empty);
                return Task.CompletedTask;
            default:
                if (Notice is { } shown) Dismiss(shown.Key);
                return Task.CompletedTask;
        }
    }

    private Task RunAsync(Func<EnvironmentChoice, Task> action) => Current is { } choice ? action(choice) : Task.CompletedTask;

    private AuthenticationStatus? StatusOf(DataverseEnvironment environment) => authentication?.GetStatus(environment);

    private void NotifyCommands()
    {
        foreach (var command in new[] { SignInCommand, SwitchAccountCommand, SignOutCommand, TestConnectionCommand, EditCommand })
            command.NotifyCanExecuteChanged();
    }

    private void UpdateNotice()
    {
        var next = CreateNotice();
        // A resolved condition clears its dismissal, so it is shown again if it recurs later.
        if (next is null)
            dismissed = null;
        else if (next.Key == dismissed)
            next = null;
        if (next?.Key != Notice?.Key)
            Notice = next;
    }

    private EnvironmentNotice? CreateNotice()
    {
        if (!IsLoaded) return null;
        if (Current is not { } selected)
        {
            var choices = new List<(EnvironmentNoticeAction, string)> { (EnvironmentNoticeAction.Create, Strings.Notice_CreateEnvironment) };
            if (Environments.Count > 0)
                choices.Add((EnvironmentNoticeAction.SelectExisting, Strings.Notice_SelectExisting));
            choices.Add((EnvironmentNoticeAction.Dismiss, Strings.Notice_Dismiss));
            return UnresolvedUrl is { } url
                ? new(EnvironmentNoticeKind.Unresolved, "unresolved:" + url.TrimEnd('/').ToLowerInvariant(),
                    string.Format(Strings.Notice_Unresolved, url), choices)
                : new(EnvironmentNoticeKind.NoEnvironment, "none", Strings.Notice_NoEnvironment, choices);
        }
        var id = selected.Environment.ProfileId;
        return selected.Status switch
        {
            { State: AuthenticationState.SignInRequired } required when !selected.IsApplication => new(EnvironmentNoticeKind.SignInRequired,
                $"signIn:{id}:{required.IsSignedOut}", string.Format(required.IsSignedOut ? Strings.Notice_SignedOut : Strings.Notice_SignInRequired, selected.Name),
                [(EnvironmentNoticeAction.SignIn, Strings.Notice_SignIn)]),
            { State: AuthenticationState.SignInRequired or AuthenticationState.CredentialsUnavailable } failed => new(
                EnvironmentNoticeKind.CredentialsUnavailable, $"credentials:{id}",
                string.Format(Strings.Notice_CredentialsUnavailable, selected.Name, failed.Message ?? ""),
                [(EnvironmentNoticeAction.Edit, Strings.Notice_EditEnvironment), (EnvironmentNoticeAction.TestConnection, Strings.Notice_TestConnection)]),
            _ => null
        };
    }
}
#nullable restore
