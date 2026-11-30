#nullable enable
namespace XrmTools.UI;

using Community.VisualStudio.Toolkit;
using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using XrmTools.Helpers;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Options;
using XrmTools.Settings;

internal interface IEnvironmentSelector
{
    Task<DataverseEnvironment?> ChooseEnvironmentAsync(SettingsStorageTypes settingLevel);
}

[Export(typeof(IEnvironmentSelector))]
internal class EnvironmentSelector : IEnvironmentSelector
{
    public event EventHandler<DataverseEnvironment>? EnvironmentChanged;

    [Import]
    ISettingsProvider? SettingsProvider { get; set; }

    [Import]
    ILogger<EnvironmentSelector>? Logger { get; set; }

    [Import]
    IEnvironmentProvider EnvironmentProvider { get; set; } = null!;

    [Import]
    CliDataverseConnection Connection { get; set; } = null!;

    public async Task<DataverseEnvironment?> ChooseEnvironmentAsync(SettingsStorageTypes settingLevel)
    {
        if (SettingsProvider == null) throw new InvalidOperationException(nameof(SettingsProvider));
        var solutionItem = await FileHelper.FindActiveItemAsync();

        if (solutionItem?.Type != SolutionItemType.Project && solutionItem?.Type != SolutionItemType.Solution)
        {
            Logger.LogWarning("No project or solution is selected");
            return null;
        }

        var environment = await EnvironmentSelectorDialog.ShowDialogAsync(
            settingLevel, SettingsProvider, solutionItem, Logger, EnvironmentProvider, Connection);
        if (environment != null)
        {
            Logger.LogInformation("Environment selected");
            EnvironmentChanged?.Invoke(this, environment);
            return environment;
        }

        return null;
    }
}
#nullable restore
