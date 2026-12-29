#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.Resources;

/// <summary>Opens the account picker for the active environment. The command itself is the consent, so there is no dialog.</summary>
[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.SignInEnvironmentCmdId)]
internal sealed class SignInEnvironmentCommand : BaseCommand<SignInEnvironmentCommand>
{
    private readonly SignInCommandRunner runner = new();

    protected override async Task InitializeCompletedAsync() => await runner.InitializeAsync(Package);

    protected override Task ExecuteAsync(OleMenuCmdEventArgs e) => runner.RunAsync(Package, switching: false);
}

/// <summary>
/// Chooses another account for the active environment. Cancelling keeps the current account: the provider only replaces the
/// cached account after a successful sign-in.
/// </summary>
[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.SwitchAccountCmdId)]
internal sealed class SwitchAccountCommand : BaseCommand<SwitchAccountCommand>
{
    private readonly SignInCommandRunner runner = new();

    protected override async Task InitializeCompletedAsync() => await runner.InitializeAsync(Package);

    protected override Task ExecuteAsync(OleMenuCmdEventArgs e) => runner.RunAsync(Package, switching: true);
}

internal sealed class SignInCommandRunner
{
    [Import]
    public IEnvironmentProvider EnvironmentProvider { get; set; } = null!;

    [Import]
    internal IEnvironmentActions Actions { get; set; } = null!;

    public async Task InitializeAsync(AsyncPackage package)
    {
        var componentModel = await package.GetServiceAsync<SComponentModel, IComponentModel>();
        componentModel?.DefaultCompositionService.SatisfyImportsOnce(this);
    }

    public async Task RunAsync(AsyncPackage package, bool switching)
    {
        DataverseEnvironment? environment;
        try { environment = await EnvironmentProvider.GetActiveEnvironmentAsync(false); }
        catch (CliBackendException error)
        {
            await VS.MessageBox.ShowErrorAsync(Vsix.Name, error.Message);
            return;
        }
        if (environment?.ProfileId is null)
        {
            await VS.MessageBox.ShowWarningAsync(Vsix.Name, Strings.Auth_NoEnvironment);
            return;
        }
        await Actions.SignInAsync(environment, switching);
    }
}
