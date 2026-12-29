namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Environments;
using XrmTools.UI;

//   A DropDownCombo combobox requires two commands:
//     One command (ManageEnvironmentsCommand) is used to ask for the current value for the display area of the combo box 
//     and to set the new value when the user makes a choice in the combo box.
//
//     The second command (ManageEnvironmentsGetListCommand) is used to retrieve the list of choices for the combo box drop
//     down area.
// 
// Normally IOleCommandTarget::QueryStatus is used to determine the state of a command, e.g.
// enable vs. disable, shown vs. hidden, etc. The QueryStatus method does not have enough
// flexibility for combos which need to be able to indicate a currently selected (displayed)
// item as well as provide a list of items for their dropdown area. In order to communicate 
// this information actually IOleCommandTarget::Exec is used with a non-NULL varOut parameter. 
// You can think of these Exec calls as extended QueryStatus calls. There are two pieces of 
// information needed for a combo, thus it takes two commands to retrieve this information. 
// The main command id for the command is used to retrieve the current value and the second 
// command is used to retrieve the full list of choices to be displayed as an array of strings.

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.ManageEnvironmentCmdId)]
internal class ManageEnvironmentsCommand : BaseCommand<ManageEnvironmentsCommand>
{
    private const string ManageItem = "Manage environments...";
    private const string DefaultItem = "Select environment...";

    private string _currentEnvironmentName = DefaultItem;

    [Import]
    public IEnvironmentEditor EnvironmentEditor { get; set; }

    [Import]
    public IEnvironmentProvider EnvironmentProvider { get; set; }

    protected override async Task InitializeCompletedAsync()
    {
        var componentModel = await Package.GetServiceAsync<SComponentModel, IComponentModel>();
        componentModel?.DefaultCompositionService.SatisfyImportsOnce(this);
        // Every supported selection path (this combo, the Explorer picker, the editor, Set Environment and solution-scoped
        // selection) raises EnvironmentChanged, so the combo follows the authoritative selection without polling.
        DataverseEnvironmentProvider.EnvironmentChanged += OnEnvironmentChanged;
        Package.DisposalToken.Register(() => DataverseEnvironmentProvider.EnvironmentChanged -= OnEnvironmentChanged);
        await RefreshCurrentEnvironmentAsync();
    }

    private void OnEnvironmentChanged(DataverseEnvironment environment) =>
        ShowEnvironment(environment.Name is { Length: > 0 } name ? name : DefaultItem);

    /// <summary>
    /// Shows a name in the combo. The shell reads the display value only when it updates command UI, which otherwise happens
    /// at its next idle pass (for example when the mouse moves); <c>UpdateCommandUI</c> asks for that pass now.
    /// </summary>
    private void ShowEnvironment(string name)
    {
        Volatile.Write(ref _currentEnvironmentName, name);
        if (Package.DisposalToken.IsCancellationRequested) return;
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(Package.DisposalToken);
            if (await Package.GetServiceAsync(typeof(SVsUIShell)) is IVsUIShell shell) shell.UpdateCommandUI(0);
        }).FileAndForget("XrmTools/Environments/UpdateToolbarSelection");
    }

    protected override void BeforeQueryStatus(EventArgs e)
    {
        Command.Enabled = true;
        Command.Text = DefaultItem;
    }

    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        if (e is not OleMenuCmdEventArgs args)
            return;

        if (args.OutValue != IntPtr.Zero)
        {
            // Must be synchronous - no await allowed before marshaling
            Marshal.GetNativeVariantForObject(Volatile.Read(ref _currentEnvironmentName), args.OutValue);
        }
        else if (args.InValue is string selected)
        {
            if (selected == ManageItem)
            {
                try { await EnvironmentEditor.EditEnvironmentsAsync(); }
                catch (CliBackendException error)
                {
                    await VS.MessageBox.ShowErrorAsync("Manage Environments", error.Message);
                }
                await RefreshCurrentEnvironmentAsync();
                return;
            }

            // The shell reads the display value right after this call returns, before the selection is saved. Show the
            // choice now; the refresh after saving restores the previous name if the selection fails.
            if (!string.IsNullOrWhiteSpace(selected)) Volatile.Write(ref _currentEnvironmentName, selected);
            await SetActiveEnvironmentAsync(selected);
        }
    }

    private async Task RefreshCurrentEnvironmentAsync()
    {
        try
        {
            var activeEnvironment = await EnvironmentProvider.GetActiveEnvironmentAsync(false);
            ShowEnvironment(activeEnvironment?.Name ?? DefaultItem);
        }
        catch (CliBackendException)
        {
            ShowEnvironment(DefaultItem);
        }
    }

    private async Task SetActiveEnvironmentAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == ManageItem)
        {
            return;
        }
        var environments = await EnvironmentProvider.GetAvailableEnvironmentsAsync();
        var environment = environments.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (environment == null)
        {
            await VS.MessageBox.ShowErrorAsync("Manage Environments", $"Environment '{name}' not found.");
            return;
        }
        // Selection is local. Consumers authenticate silently when they next need the environment.
        try { await EnvironmentProvider.SetActiveEnvironmentAsync(environment); }
        catch (CliBackendException error)
        {
            await VS.MessageBox.ShowErrorAsync("Manage Environments", error.Message);
        }
        finally { await RefreshCurrentEnvironmentAsync(); }
    }
}

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.ManageEnvironmenGetListCmdId)]
internal class ManageEnvironmentsGetListCommand : BaseCommand<ManageEnvironmentsGetListCommand>
{
    private const string ManageItem = "Manage environments...";
    private string[] environmentNames = [ManageItem];
    private int refreshPending;

    [Import]
    public IEnvironmentProvider EnvironmentProvider { get; set; }

    protected override async Task InitializeCompletedAsync()
    {
        var componentModel = await Package.GetServiceAsync<SComponentModel, IComponentModel>();
        componentModel?.DefaultCompositionService.SatisfyImportsOnce(this);
        await RefreshNamesAsync();
        DataverseEnvironmentProvider.EnvironmentChanged += OnEnvironmentChanged;
        Package.DisposalToken.Register(() => DataverseEnvironmentProvider.EnvironmentChanged -= OnEnvironmentChanged);
    }

    protected override void Execute(object sender, EventArgs e)
    {
        if (e is not OleMenuCmdEventArgs args)
            return;

        if (args.InValue is not null)
            throw new ArgumentException("In parameter may not be specified");
        if (args.OutValue == IntPtr.Zero)
            throw new ArgumentException("Out parameter must be specified");

        // Visual Studio owns this VARIANT and needs the choices before the command returns.
        Marshal.GetNativeVariantForObject(Volatile.Read(ref environmentNames), args.OutValue);
        QueueRefresh();
    }

    private void OnEnvironmentChanged(DataverseEnvironment _) => QueueRefresh();

    protected virtual void QueueRefresh()
    {
        if (Package.DisposalToken.IsCancellationRequested || Interlocked.Exchange(ref refreshPending, 1) != 0)
            return;

        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try { await RefreshNamesAsync(); }
            finally { Volatile.Write(ref refreshPending, 0); }
        }).FileAndForget("XrmTools/Environments/RefreshToolbarChoices");
    }

    protected async Task RefreshNamesAsync()
    {
        try
        {
            var environments = await EnvironmentProvider.GetAvailableEnvironmentsAsync().ConfigureAwait(false);
            string[] names = [.. environments.Select(environment => environment.Name), ManageItem];
            Volatile.Write(ref environmentNames, names);
        }
        catch (CliBackendException)
        {
            // Keep the last known list available while the backend is unavailable.
        }
    }
}
