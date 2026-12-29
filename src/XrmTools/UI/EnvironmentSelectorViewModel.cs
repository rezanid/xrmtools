#nullable enable
namespace XrmTools.UI;

using Community.VisualStudio.Toolkit;
using CommunityToolkit.Mvvm.Input;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using XrmTools.Options;
using XrmTools.Resources;
using XrmTools.Settings;
using XrmTools.Xrm;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Logging.Compatibility;
using XrmTools.WebApi.Messages;
using XrmTools.Environments;

internal class EnvironmentSelectorViewModel : ViewModelBase
{
    private readonly ILogger? logger;
    private readonly IEnvironmentProvider environmentProvider;
    private readonly CliDataverseConnection connection;
    private DataverseEnvironment? _environment;
    private SolutionItem _solutionItem = null!;
    public DataverseEnvironment? Environment 
    { 
        get => _environment;
        set => SetProperty(ref _environment, value);
    }
    public ObservableCollection<DataverseEnvironment> Environments { get; }
    public SolutionItem SolutionItem
    {
        get => _solutionItem;
        set => SetProperty(ref _solutionItem, value);
    }
    public SettingsStorageTypes StorageType { get; }

    public ICommand SelectCommand { get; }
    public ICommand CancelCommand { get; }
    public IRelayCommand<DataverseEnvironment> TestCommand { get; }

    private readonly ISettingsProvider settingsProvider;

    public EnvironmentSelectorViewModel(
        SettingsStorageTypes storageType,
        SolutionItem solutionItem, 
        ISettingsProvider settingsProvider, 
        Action onSelect, 
        Action onCancel, 
        ILogger? logger,
        IEnvironmentProvider environmentProvider,
        CliDataverseConnection connection)
    {
        this.settingsProvider = settingsProvider;
        this.logger = logger;
        this.environmentProvider = environmentProvider;
        this.connection = connection;
        StorageType = storageType;
        SolutionItem = solutionItem;
        Environments = [];
        SelectCommand = new RelayCommand(onSelect);
        CancelCommand = new RelayCommand(onCancel);
        TestCommand = new AsyncRelayCommand<DataverseEnvironment>(TestEnvironmentAsync); 
    }

    public async Task InitializeAsync()
    {
        var environments = await environmentProvider.GetAvailableEnvironmentsAsync();
        Environments.Clear();
        foreach (var env in environments)
        {
            Environments.Add(env);
        }
        Environment = StorageType switch
        {
            SettingsStorageTypes.Solution => GetSolutionEnvironment(),
            SettingsStorageTypes.SolutionUser => GetSolutionUserEnvironment(),
            SettingsStorageTypes.Project => await GetProjectEnvironmentAsync(),
            SettingsStorageTypes.ProjectUser => await GetProjectUserEnvironmentAsync(),
            _ => await environmentProvider.GetActiveEnvironmentAsync(false)
        };
    }

    private DataverseEnvironment GetSolutionEnvironment()
    {
        var url = settingsProvider.SolutionSettings.EnvironmentUrl();
        return MatchUrl(url);
    }
    private DataverseEnvironment GetSolutionUserEnvironment()
    {
        var url = settingsProvider.SolutionUserSettings.EnvironmentUrl();
        return MatchUrl(url);
    }
    private async Task<DataverseEnvironment> GetProjectEnvironmentAsync()
    {
        var url = await settingsProvider.ProjectSettings.EnvironmentUrlAsync()
            .ConfigureAwait(false);
        return MatchUrl(url);
    }
    private async Task<DataverseEnvironment> GetProjectUserEnvironmentAsync()
    {
        var url = await settingsProvider.ProjectUserSettings.EnvironmentUrlAsync()
            .ConfigureAwait(false);
        return MatchUrl(url);
    }

    private DataverseEnvironment? MatchUrl(string? url) =>
        CliEnvironmentProfiles.TryNormalizeUrl(url, out var normalized)
            ? Environments.FirstOrDefault(e => CliEnvironmentProfiles.TryNormalizeUrl(e.Url, out var candidate) &&
                string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
            : null;

    private async Task TestEnvironmentAsync(DataverseEnvironment? environment)
    {
        if (environment is null)
        {
            _ = await VS.MessageBox.ShowAsync("No environment selected", "Please select an environment first.", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
            return;
        }
        var (success, message) = await TestConnectionAsync(environment);

        if (success)
        {
            _ = VS.MessageBox.ShowAsync("Test Successful", message, OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }
        else
        {
            logger.LogWarning(message);
            _ = VS.MessageBox.ShowAsync(Strings.EnvironmentConnectionErrorUITitle, message, OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }
    }

    private async Task<(bool, string)> TestConnectionAsync(DataverseEnvironment environment)
    {
        if (environment is null) return (false, "Environment is not selected. Please select an environment first.");
        if (!environment.IsValid) return (false, string.Format(Strings.EnvironmentConnectionStringError, environment.Name));
        WhoAmIResponse? response = null;
        try
        {
            using var gesture = AuthenticationGesture.Begin(Strings.Auth_Operation_TestConnection);
            using var request = new WhoAmIRequest();
            using var httpResponse = await connection.SendAsync(environment, request, true, CancellationToken.None);
            httpResponse.EnsureSuccessStatusCode();
            response = await XrmTools.WebApi.Extensions.CastAsync<WhoAmIResponse>(httpResponse);
        }
        catch (Exception ex)
        {
            return (false, string.Format(Strings.EnvironmentConnectionError, environment, ex));
        }
        return response is not null ?
            (true, string.Format(Strings.EnvironmentConnectionSuccess, environment)) :
            (false, string.Format("WhoAmI request failed.", environment));
    }

    //TODO: Add more tests here:

}
#nullable restore
