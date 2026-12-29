#nullable enable
namespace XrmTools.Environments;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.ComponentModel.Composition;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Resources;
using XrmTools.UI;
using XrmTools.WebApi.Messages;

/// <summary>
/// The environment actions offered by the environment picker, InfoBars and commands. Selection is local; only the explicit
/// sign-in, switch account and test actions authenticate interactively, and they reuse <see cref="AuthenticationCoordinator"/>.
/// </summary>
internal interface IEnvironmentActions
{
    Task<EnvironmentSelectionSnapshot> ReadAsync();
    Task SelectAsync(DataverseEnvironment environment);
    Task SignInAsync(DataverseEnvironment environment, bool switching);
    Task SignOutAsync(DataverseEnvironment environment);
    Task TestConnectionAsync(DataverseEnvironment environment);

    /// <summary>
    /// Opens the environment editor, the only place where profiles are configured: with <paramref name="environment"/>
    /// selected, or with a new profile ready to complete when it is null. <paramref name="newUrl"/> prefills the new profile.
    /// </summary>
    Task EditAsync(DataverseEnvironment? environment, string? newUrl = null);
}

[Export(typeof(IEnvironmentActions))]
[method: ImportingConstructor]
internal sealed class EnvironmentActions(
    IEnvironmentSelection selection, IEnvironmentProvider provider, IEnvironmentEditor editor,
    AuthenticationCoordinator coordinator, CliDataverseConnection connection) : IEnvironmentActions
{
    public Task<EnvironmentSelectionSnapshot> ReadAsync() => selection.ReadSelectionAsync();

    public async Task SelectAsync(DataverseEnvironment environment)
    {
        try { await provider.SetActiveEnvironmentAsync(environment); }
        catch (CliBackendException error) { await VS.MessageBox.ShowErrorAsync(Vsix.Name, error.Message); }
    }

    /// <summary>The command is the consent, so the account picker opens without a confirmation.</summary>
    public async Task SignInAsync(DataverseEnvironment environment, bool switching)
    {
        using var gesture = AuthenticationGesture.Begin(switching ? Strings.Auth_Operation_SwitchAccount : Strings.Auth_Operation_SignIn);
        try
        {
            // The coordinator cancels its sign-in when Visual Studio shuts down.
            await coordinator.SignInAsync(environment, CancellationToken.None);
            await VS.StatusBar.ShowMessageAsync(string.Format(Strings.Auth_SignedIn, environment.Name));
        }
        catch (OperationCanceledException)
        {
            await VS.StatusBar.ShowMessageAsync(switching
                ? string.Format(Strings.Auth_SwitchCancelled, environment.Name)
                : Strings.Auth_SignInCancelled);
        }
        catch (CliBackendException error) when (error.Code == "applicationCredentials")
        {
            await OfferEditAsync(environment, error.Message);
        }
        catch (CliBackendException error)
        {
            await VS.MessageBox.ShowErrorAsync(Vsix.Name, error.Message);
        }
    }

    public async Task SignOutAsync(DataverseEnvironment environment)
    {
        try
        {
            await coordinator.SignOutAsync(environment, CancellationToken.None);
            await VS.StatusBar.ShowMessageAsync(string.Format(Strings.Auth_SignedOut, environment.Name));
        }
        catch (CliBackendException error) { await VS.MessageBox.ShowErrorAsync(Vsix.Name, error.Message); }
    }

    /// <summary>Reads the caller's identity with WhoAmI. Recovers sign-in for delegated profiles, as any explicit action does.</summary>
    public async Task TestConnectionAsync(DataverseEnvironment environment)
    {
        using var gesture = AuthenticationGesture.Begin(Strings.Auth_Operation_TestConnection);
        try
        {
            using var request = new WhoAmIRequest();
            using var response = await connection.SendAsync(environment, request, true, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
            {
                await VS.MessageBox.ShowErrorAsync(Vsix.Name,
                    string.Format(Strings.Picker_TestFailed, environment.Name, (int)response.StatusCode));
                return;
            }
            await VS.MessageBox.ShowAsync(Vsix.Name, string.Format(Strings.Picker_TestSucceeded, environment.Name),
                OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK);
        }
        catch (OperationCanceledException)
        {
            await VS.StatusBar.ShowMessageAsync(Strings.Picker_TestCancelled);
        }
        catch (CliBackendException error) when (AuthenticationCoordinator.IsApplication(environment) &&
            AuthenticationCoordinator.IsAuthenticationFailure(error))
        {
            await OfferEditAsync(environment, error.Message);
        }
        catch (CliBackendException error)
        {
            await VS.MessageBox.ShowErrorAsync(Vsix.Name, error.Message);
        }
    }

    public async Task EditAsync(DataverseEnvironment? environment, string? newUrl = null)
    {
        DataverseEnvironment? draft = null;
        if (environment is null)
        {
            draft = new DataverseEnvironment { Name = SuggestName(newUrl) };
            if (!string.IsNullOrWhiteSpace(newUrl))
                draft.ConnectionString = newUrl;
        }
        try { await editor.EditEnvironmentsAsync(draft, environment?.ProfileId); }
        catch (CliBackendException error) { await VS.MessageBox.ShowErrorAsync(Vsix.Name, error.Message); }
    }

    internal static string SuggestName(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Host.Split('.')[0] is { Length: > 0 } label &&
        CliEnvironmentProfiles.TryNormalizeUrl(link.GetLeftPart(UriPartial.Authority), out _)
            ? label
            : Strings.Picker_NewEnvironmentName;

    private async Task OfferEditAsync(DataverseEnvironment environment, string message)
    {
        var answer = await VS.MessageBox.ShowAsync(Vsix.Name, message + Environment.NewLine + Environment.NewLine +
            Strings.Auth_OpenManageEnvironments, OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_YESNO);
        if (answer == VSConstants.MessageBoxResult.IDYES)
            await EditAsync(environment);
    }
}
#nullable restore
