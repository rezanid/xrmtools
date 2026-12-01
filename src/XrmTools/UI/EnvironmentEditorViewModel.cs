#nullable enable
namespace XrmTools.UI;
using Community.VisualStudio.Toolkit;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using XrmTools.Environments;
using XrmTools.Options;
using XrmTools.Resources;

internal class EnvironmentEditorViewModel : ViewModelBase
{
    readonly IEnvironmentProvider _environmentProvider;
    readonly IEnvironmentProfileEditor? _profiles;
    readonly Dictionary<EnvironmentModel, CliEnvironmentProfile> _originalProfiles = [];
    CliProfileCatalog? _catalog;
    private bool _useWam;

    public Action? RequestFocusOnName { get; set; }
    public Action? RequestFocusOnUrl { get; set; }
    internal Func<IntPtr>? GetConnectionTestOwner { get; set; }

    public ObservableCollection<EnvironmentModel> Environments { get; }

    private EnvironmentModel? _selectedEnvironment;
    public EnvironmentModel? SelectedEnvironment
    {
        get => _selectedEnvironment;
        set
        {
            if (_selectedEnvironment == value) return;
            if (_selectedEnvironment != null)
                _selectedEnvironment.PropertyChanged -= OnSelectedEnvironmentChanged;
            SetProperty(ref _selectedEnvironment, value);
            if (_selectedEnvironment != null)
                _selectedEnvironment.PropertyChanged += OnSelectedEnvironmentChanged;
            TestResult = null;
            NotifyCommands();
        }
    }

    private string? _testResult;
    public string? TestResult
    {
        get => _testResult;
        set => SetProperty(ref _testResult, value);
    }

    public string? ActiveEnvironmentScopeName { get; set; }

    private CancellationTokenSource? _connectionTestCancellation;
    public string CancelButtonLabel => _connectionTestCancellation is null ? "_Cancel" : "_Cancel test";

    private bool _isBusy;
    public bool IsIdle => !_isBusy;

    private void SetBusy(bool value)
    {
        if (SetProperty(ref _isBusy, value, nameof(IsIdle)))
            NotifyCommands();
    }

    private void NotifyCommands()
    {
        ((IRelayCommand)AddEnvironmentCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)RemoveEnvironmentCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)TestConnectionCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)ResetSignInCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)SetActiveEnvironmentCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)SaveCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)CancelCommand).NotifyCanExecuteChanged();
    }

    private void OnSelectedEnvironmentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EnvironmentModel.ConnectionString) or nameof(EnvironmentModel.Name))
            TestResult = null;
        ((IRelayCommand)SetActiveEnvironmentCommand).NotifyCanExecuteChanged();
    }

    private async Task RunOperationAsync(Func<Task> operation, string status)
    {
        SetBusy(true);
        TestResult = status;
        try { await operation(); }
        finally
        {
            if (TestResult == status) TestResult = null;
            SetBusy(false);
        }
    }

    public ICommand AddEnvironmentCommand { get; }
    public ICommand RemoveEnvironmentCommand { get; }
    public ICommand TestConnectionCommand { get; }
    public ICommand ResetSignInCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand SetActiveEnvironmentCommand { get; }

    public EnvironmentEditorViewModel() : this(null!, null!) 
    {
        Environments = [
            new EnvironmentModel { Name = "Default Environment", ConnectionString = "https://default.crm.dynamics.com" }
            ];
        SelectedEnvironment = Environments[0];
    }

    public EnvironmentEditorViewModel(
        IEnvironmentProvider environmentProvider,
        IEnvironmentProfileEditor profiles)
    {
        _environmentProvider = environmentProvider;
        _profiles = profiles;
        Environments = [];
        AddEnvironmentCommand = new RelayCommand(AddEnvironment, () => IsIdle);
        RemoveEnvironmentCommand = new RelayCommand(RemoveEnvironment, () => IsIdle && SelectedEnvironment != null);
        TestConnectionCommand = new AsyncRelayCommand(RunConnectionTestAsync, () => IsIdle && SelectedEnvironment != null);
        ResetSignInCommand = new AsyncRelayCommand(() => RunOperationAsync(ResetSignInAsync, "Resetting sign-in…"), () => IsIdle && SelectedEnvironment != null);
        SetActiveEnvironmentCommand = new RelayCommand<EnvironmentModel>(SetActiveEnvironment, environment => IsIdle && IsValidEnvironment(environment));
        SaveCommand = new AsyncRelayCommand<Window>(window => RunOperationAsync(() => SaveAsync(window), "Saving environments…"), _ => IsIdle);
        CancelCommand = new RelayCommand<Window>(Cancel, _ => IsIdle || _connectionTestCancellation is { IsCancellationRequested: false });
    }

    public async Task InitializeAsync(DataverseEnvironment? newEnvironment = null)
    {
        var options = await GeneralOptions.GetLiveInstanceAsync();
        _useWam = options.UseWindowsAccountManager;
        ActiveEnvironmentScopeName = options.CurrentEnvironmentStorage switch
        {
            SettingsStorageTypes.Solution => "Solution (.sln) file",
            SettingsStorageTypes.Project => "Project (.csproj) file",
            SettingsStorageTypes.SolutionUser => "Solution User Options (.suo) file",
            SettingsStorageTypes.ProjectUser => "Project (User)",
            _ => "Global",
        };

        _catalog = await _profiles!.ReadAsync();
        var activeEnvironment = await _environmentProvider.GetActiveEnvironmentAsync(false);
        Environments.Clear();
        _originalProfiles.Clear();
        foreach (var profile in _catalog.Profiles)
        {
            var environment = profile.ToEnvironment();
            var model = new EnvironmentModel
            {
                Name = environment.Name,
                ConnectionString = environment.ConnectionString,
                IsChecked = string.Equals(environment.Name, activeEnvironment?.Name, StringComparison.OrdinalIgnoreCase)
            };
            Environments.Add(model);
            _originalProfiles[model] = profile;
        }

        if (newEnvironment is not null)
        {
            Environments.Add(new EnvironmentModel
            {
                Name = newEnvironment.Name,
                ConnectionString = newEnvironment.ConnectionString
            });
        }

        OnPropertyChanged(nameof(Environments));
        if (Environments.Count == 0)
        {
            //AddEnvironment();
        }
        else
        {
            SelectedEnvironment = newEnvironment is null ? Environments[0] : Environments[^1];
        }
    }

    private void AddEnvironment()
    {
        var env = new EnvironmentModel { Name = "New Environment" };
        Environments.Add(env);
        SelectedEnvironment = env;
        RequestFocusOnName?.Invoke();
    }

    private void RemoveEnvironment()
    {
        if (SelectedEnvironment != null)
        {
            var toRemove = SelectedEnvironment;
            _originalProfiles.Remove(toRemove);
            Environments.Remove(toRemove);
            SelectedEnvironment = Environments.Count > 0 ? Environments[0] : null;
        }
    }

    private async Task RunConnectionTestAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _connectionTestCancellation = cancellation;
        OnPropertyChanged(nameof(CancelButtonLabel));
        try
        {
            await RunOperationAsync(() => TestConnectionAsync(cancellation.Token), "Testing connection…");
        }
        finally
        {
            _connectionTestCancellation = null;
            OnPropertyChanged(nameof(CancelButtonLabel));
        }
    }

    private async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        var selected = SelectedEnvironment;
        if (_profiles is null || selected is null)
        {
            TestResult = "Testing not available.";
            return;
        }

        try
        {
            _originalProfiles.TryGetValue(selected, out var original);
            var owner = GetConnectionTestOwner?.Invoke() ?? IntPtr.Zero;
            await _profiles.TestAsync(selected.Name, selected.ConnectionString, original, owner,
                _useWam && owner != IntPtr.Zero, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            TestResult = string.Format(Strings.EnvironmentConnectionSuccess, selected.Name);
        }
        catch (OperationCanceledException)
        {
            TestResult = "Connection test cancelled.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            TestResult = ex.Message;
        }
    }

    private async Task ResetSignInAsync()
    {
        if (_profiles is null || SelectedEnvironment is not { } selected || !IsValidEnvironment(selected))
        {
            TestResult = "Select a valid environment before resetting its sign-in.";
            return;
        }

        try
        {
            _originalProfiles.TryGetValue(selected, out var saved);
            var name = saved?.Name ?? selected.Name;
            await _profiles.SignOutAsync(name);
            TestResult = $"Sign-in reset for {name}.";
        }
        catch (InvalidOperationException ex)
        {
            TestResult = ex.Message;
        }
    }

    private bool IsValidEnvironment(EnvironmentModel? environment)
        => environment != null && !string.IsNullOrWhiteSpace(environment.Name) && !string.IsNullOrWhiteSpace(environment.EnvironmentUrl) && Uri.TryCreate(environment.EnvironmentUrl, UriKind.Absolute, out _);

    private void SetActiveEnvironment(EnvironmentModel? environment)
    {
        if (!IsValidEnvironment(environment))
        {
            VS.MessageBox.ShowError($"Set Environment in {ActiveEnvironmentScopeName} The environment needs to have a valid URL.");
            return;
        }
        foreach (var env in Environments)
        {
            env.IsChecked = env == environment;
        }
    }

    private async Task SaveAsync(Window? window)
    {
        try
        {
            var catalog = _catalog ?? throw new InvalidOperationException("Reload the environments before saving.");
            var options = await GeneralOptions.GetLiveInstanceAsync();
            var validated = new List<CliEnvironmentProfile>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? current = null;
            CliEnvironmentProfile? active = null;
            foreach (var env in Environments)
            {
                _originalProfiles.TryGetValue(env, out var original);
                if (!names.Add(env.Name))
                    throw new ArgumentException($"The environment name '{env.Name}' is already in use.");
                var profile = _profiles!.CreateDraft(env.Name, env.ConnectionString, original);
                validated.Add(profile);
                if (catalog.Current is not null && string.Equals(original?.Name, catalog.Current, StringComparison.OrdinalIgnoreCase))
                    current = profile.Name;
                if (env.IsChecked)
                    active = profile;
            }
            var global = options.CurrentEnvironmentStorage == SettingsStorageTypes.Options;
            await _profiles!.SaveAsync(catalog.Revision, validated.ToArray(), global ? active?.Name ?? current : current);
            if (!global && active is not null)
                await _environmentProvider.SetActiveEnvironmentAsync(active.ToEnvironment(), false);
            else
                DataverseEnvironmentProvider.NotifyChanged(await _environmentProvider.GetActiveEnvironmentAsync(false));
            TestResult = "Environment saved.";
            if (window is not null)
            {
                SetBusy(false);
                window.DialogResult = true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            TestResult = ex.Message;
        }
    }

    private void Cancel(Window? window)
    {
        if (_connectionTestCancellation is { } cancellation)
        {
            cancellation.Cancel();
            ((IRelayCommand)CancelCommand).NotifyCanExecuteChanged();
            return;
        }

        TestResult = "Operation cancelled.";

        if (window != null)
        {
            window.DialogResult = false;
        }
    }

    public List<string> AuthTypes { get; } =
[
        AuthenticationTypes.ClientSecret,
        AuthenticationTypes.Certificate,
        AuthenticationTypes.Interactive
    ];
}

internal class AuthenticationTypes
{
    public const string ClientSecret = "Client Secret";
    public const string Certificate = "Certificate";
    public const string Interactive = "Interactive";
}
#nullable restore
