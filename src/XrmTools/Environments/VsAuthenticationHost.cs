#nullable enable
namespace XrmTools.Environments;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using XrmTools.Options;
using XrmTools.UI;

[Export(typeof(IAuthenticationHost))]
internal sealed class VsAuthenticationHost : IAuthenticationHost
{
    public async Task<bool> ConfirmSignInAsync(SignInPrompt prompt, CancellationToken token)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        var dialog = new SignInDialog(prompt);
        // Close the dialog if the operation is cancelled or Visual Studio shuts down while it is open.
        using (token.Register(() => dialog.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
               {
                   if (dialog.IsVisible)
                       dialog.Close();
               }))))
        {
            if (token.IsCancellationRequested)
                return false;
            return dialog.ShowModal() == true && !token.IsCancellationRequested;
        }
    }

    public async Task<SignInWindow> GetSignInWindowAsync(CancellationToken token)
    {
        var options = await GeneralOptions.GetLiveInstanceAsync();
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        var shell = await VS.GetServiceAsync<SVsUIShell, IVsUIShell>();
        var owner = shell is not null && shell.GetDialogOwnerHwnd(out var handle) == 0 ? handle : IntPtr.Zero;
        return new(owner.ToInt64(), options.UseWindowsAccountManager && owner != IntPtr.Zero);
    }
}
