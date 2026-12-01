#nullable enable
namespace XrmTools;

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.Options;
using XrmTools.Settings;

[Export(typeof(IEnvironmentProvider))]
[Export(typeof(IEnvironmentSelection))]
public class DataverseEnvironmentProvider : IEnvironmentProvider, IEnvironmentSelection
{
    public static event Action<DataverseEnvironment>? EnvironmentChanged;

    [Import]
    internal ISettingsProvider SettingsProvider { get; set; } = null!;

    [Import]
    internal CliEnvironmentProfiles Profiles { get; set; } = null!;

    [Import]
    internal CliDataverseConnection Connection { get; set; } = null!;

    public async Task<DataverseEnvironment?> GetActiveEnvironmentAsync(bool allowInteraction)
    {
        var environment = await GetSelectedEnvironmentAsync().ConfigureAwait(false);
        if (allowInteraction && environment is not null)
            await Connection.GetPrincipalAsync(environment, true, default).ConfigureAwait(false);
        return environment;
    }

    public async Task<DataverseEnvironment?> GetSelectedEnvironmentAsync()
    {
        var options = await GeneralOptions.GetLiveInstanceAsync();
        var catalog = await Profiles.ReadAsync().ConfigureAwait(false);
        var profile = options.CurrentEnvironmentStorage == SettingsStorageTypes.Options
            ? catalog.Profiles.FirstOrDefault(item => string.Equals(item.Name, catalog.Current, StringComparison.OrdinalIgnoreCase))
            : MatchByUrl(catalog.Profiles, await ReadScopeUrlAsync(options.CurrentEnvironmentStorage).ConfigureAwait(false));
        return profile?.ToEnvironment();
    }

    internal static CliEnvironmentProfile? MatchByUrl(IEnumerable<CliEnvironmentProfile> profiles, string? url) =>
        CliEnvironmentProfiles.TryNormalizeUrl(url, out var normalized)
            ? profiles.FirstOrDefault(item => string.Equals(item.OrganizationUrl, normalized, StringComparison.OrdinalIgnoreCase))
            : null;

    private async Task<string?> ReadScopeUrlAsync(SettingsStorageTypes scope) => scope switch
    {
        SettingsStorageTypes.Solution => SettingsProvider.SolutionSettings.EnvironmentUrl(),
        SettingsStorageTypes.SolutionUser => SettingsProvider.SolutionUserSettings.EnvironmentUrl(),
        SettingsStorageTypes.Project => await SettingsProvider.ProjectSettings.EnvironmentUrlAsync().ConfigureAwait(false),
        SettingsStorageTypes.ProjectUser => await SettingsProvider.ProjectUserSettings.EnvironmentUrlAsync().ConfigureAwait(false),
        _ => null
    };

    public async Task SetActiveEnvironmentAsync(DataverseEnvironment environment, bool allowInteraction)
    {
        if (!environment.IsValid) return;
        var options = await GeneralOptions.GetLiveInstanceAsync();
        switch (options.CurrentEnvironmentStorage)
        {
            case SettingsStorageTypes.Options:
                await Profiles.UseAsync(environment.Name!);
                SettingsProvider.SolutionSettings.EnvironmentUrl(null);
                SettingsProvider.SolutionUserSettings.EnvironmentUrl(null);
                await SettingsProvider.ProjectSettings.EnvironmentUrlAsync(null);
                break;
            case SettingsStorageTypes.Solution:
                SettingsProvider.SolutionSettings.EnvironmentUrl(environment.Url);
                SettingsProvider.SolutionUserSettings.EnvironmentUrl(null);
                await SettingsProvider.ProjectSettings.EnvironmentUrlAsync(null);
                break;
            case SettingsStorageTypes.SolutionUser:
                SettingsProvider.SolutionUserSettings.EnvironmentUrl(environment.Url);
                SettingsProvider.SolutionSettings.EnvironmentUrl(null);
                await SettingsProvider.ProjectSettings.EnvironmentUrlAsync(null);
                break;
            case SettingsStorageTypes.Project:
                await SettingsProvider.ProjectSettings.EnvironmentUrlAsync(environment.Url);
                SettingsProvider.SolutionSettings.EnvironmentUrl(null);
                SettingsProvider.SolutionUserSettings.EnvironmentUrl(null);
                break;
            case SettingsStorageTypes.ProjectUser:
                await SettingsProvider.ProjectUserSettings.EnvironmentUrlAsync(environment.Url);
                SettingsProvider.SolutionSettings.EnvironmentUrl(null);
                SettingsProvider.SolutionUserSettings.EnvironmentUrl(null);
                break;
        }
        var selected = options.CurrentEnvironmentStorage == SettingsStorageTypes.Options
            ? environment : await GetSelectedEnvironmentAsync();
        try
        {
            if (allowInteraction && selected is not null)
                await Connection.GetPrincipalAsync(selected, true, default);
        }
        finally { NotifyChanged(selected); }
    }

    internal static void NotifyChanged(DataverseEnvironment? environment) =>
        EnvironmentChanged?.Invoke(environment ?? DataverseEnvironment.Empty);

    public async Task<IList<DataverseEnvironment>> GetAvailableEnvironmentsAsync() =>
        (await Profiles.ReadAsync().ConfigureAwait(false)).Profiles.Select(profile => profile.ToEnvironment()).ToArray();
}
#nullable restore
