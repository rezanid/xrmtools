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
            await Connection.PrepareAsync(environment, true, default).ConfigureAwait(false);
        return environment;
    }

    /// <summary>Where the selection is stored. Replaceable in tests, which run without Visual Studio options.</summary>
    internal Func<Task<SettingsStorageTypes>> ReadStorageAsync { get; set; } =
        async () => (await GeneralOptions.GetLiveInstanceAsync()).CurrentEnvironmentStorage;

    /// <summary>Writes the selected URL to one solution or project scope, or clears it with null.</summary>
    internal Func<SettingsStorageTypes, string?, Task> WriteScopeUrlAsync { get; set; }

    public DataverseEnvironmentProvider() => WriteScopeUrlAsync = WriteSettingsScopeUrlAsync;

    public async Task<DataverseEnvironment?> GetSelectedEnvironmentAsync() => (await ReadSelectionAsync().ConfigureAwait(false)).Selected;

    public async Task<EnvironmentSelectionSnapshot> ReadSelectionAsync()
    {
        var storage = await ReadStorageAsync().ConfigureAwait(false);
        var catalog = await Profiles.ReadAsync().ConfigureAwait(false);
        var environments = catalog.Profiles.Select(profile => profile.ToEnvironment()).ToArray();
        if (storage == SettingsStorageTypes.Options)
            return new(environments, environments.FirstOrDefault(item => item.ProfileId == catalog.CurrentId && item.ProfileId is not null), null);
        var url = await ReadScopeUrlAsync(storage).ConfigureAwait(false);
        var profile = MatchByUrl(catalog.Profiles, url);
        return new(environments, profile is null ? null : environments.First(item => item.ProfileId == profile.Id),
            profile is null && !string.IsNullOrWhiteSpace(url) ? url!.Trim() : null);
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

    /// <summary>
    /// Persists the selection and notifies consumers. Selection is local: it never authenticates, acquires a token or sends a
    /// Dataverse request. Consumers that need the environment authenticate silently when they next use it and report a
    /// sign-in requirement; explicit Test connection and Sign in remain the interactive actions.
    /// </summary>
    public async Task SetActiveEnvironmentAsync(DataverseEnvironment environment)
    {
        if (!environment.IsValid) return;
        var storage = await ReadStorageAsync().ConfigureAwait(false);
        if (storage == SettingsStorageTypes.Options)
            await Profiles.UseAsync(CliDataverseConnection.RequireProfileId(environment)).ConfigureAwait(false);
        else
            await WriteScopeUrlAsync(storage, environment.Url).ConfigureAwait(false);
        // Clear competing scopes as before. A project user selection has always left the shared project setting alone.
        foreach (var scope in new[] { SettingsStorageTypes.Solution, SettingsStorageTypes.SolutionUser, SettingsStorageTypes.Project })
        {
            if (scope != storage && !(scope == SettingsStorageTypes.Project && storage == SettingsStorageTypes.ProjectUser))
                await WriteScopeUrlAsync(scope, null).ConfigureAwait(false);
        }
        var selected = storage == SettingsStorageTypes.Options ? environment : await GetSelectedEnvironmentAsync().ConfigureAwait(false);
        NotifyChanged(selected);
    }

    private async Task WriteSettingsScopeUrlAsync(SettingsStorageTypes scope, string? url)
    {
        switch (scope)
        {
            case SettingsStorageTypes.Solution: SettingsProvider.SolutionSettings.EnvironmentUrl(url); break;
            case SettingsStorageTypes.SolutionUser: SettingsProvider.SolutionUserSettings.EnvironmentUrl(url); break;
            case SettingsStorageTypes.Project: await SettingsProvider.ProjectSettings.EnvironmentUrlAsync(url); break;
            case SettingsStorageTypes.ProjectUser: await SettingsProvider.ProjectUserSettings.EnvironmentUrlAsync(url); break;
        }
    }

    /// <summary>
    /// Raises <see cref="EnvironmentChanged"/> without the caller's authentication gesture. Handlers reload editors and
    /// Explorer; that work is not part of the user's action and must never open sign-in UI.
    /// </summary>
    internal static void NotifyChanged(DataverseEnvironment? environment)
    {
        using (AuthenticationGesture.Suppress())
            EnvironmentChanged?.Invoke(environment ?? DataverseEnvironment.Empty);
    }

    public async Task<IList<DataverseEnvironment>> GetAvailableEnvironmentsAsync() =>
        (await Profiles.ReadAsync().ConfigureAwait(false)).Profiles.Select(profile => profile.ToEnvironment()).ToArray();
}
#nullable restore
