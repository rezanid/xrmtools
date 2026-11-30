#nullable enable
namespace XrmTools.UI;

using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using System.Windows.Interop;
using XrmTools.Environments;

internal interface IEnvironmentEditor
{
    /// <summary>
    /// Shows the Environment Editor dialog and returns true if the user saved changes.
    /// </summary>
    /// <returns>True if saved, false if cancelled.</returns>
    Task<bool> EditEnvironmentsAsync(DataverseEnvironment? newEnvironment = null);
}

[Export(typeof(IEnvironmentEditor))]
internal class EnvironmentEditor : IEnvironmentEditor
{
    public event EventHandler? EnvironmentsChanged;

    [Import]
    public IEnvironmentProvider EnvironmentProvider { get; set; } = null!;

    [Import]
    public IEnvironmentProfileEditor Profiles { get; set; } = null!;

    public async Task<bool> EditEnvironmentsAsync(DataverseEnvironment? newEnvironment = null)
    {
        var viewModel = new EnvironmentEditorViewModel(EnvironmentProvider, Profiles);
        await viewModel.InitializeAsync(newEnvironment);

        await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

        var dialog = new EnvironmentEditorDialog
        {
            DataContext = viewModel
        };
        viewModel.GetConnectionTestOwner = () => new WindowInteropHelper(dialog).Handle;
        var result = dialog.ShowModal();
        if (result == true)
        {
            EnvironmentsChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        return false;
    }
}
#nullable restore
