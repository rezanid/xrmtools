#nullable enable
namespace XrmTools.UI;

using Microsoft.VisualStudio.PlatformUI;
using System.Windows;
using XrmTools.Environments;
using XrmTools.Resources;

/// <summary>Asks before Xrm Tools opens the Microsoft sign-in window for an operation that needs it.</summary>
public partial class SignInDialog : DialogWindow
{
    internal SignInDialog(SignInPrompt prompt)
    {
        InitializeComponent();
        DataContext = new SignInDialogModel(prompt);
    }

    private void OnSignInClick(object sender, RoutedEventArgs e) => DialogResult = true;
}

internal sealed class SignInDialogModel(SignInPrompt prompt)
{
    public string Title => Strings.Auth_DialogTitle;
    public string Headline => string.Format(Strings.Auth_DialogHeadline, prompt.Operation);
    public string? Reason => prompt.Reason switch
    {
        "noSession" => Strings.Auth_Reason_NoSession,
        "accountUnavailable" => Strings.Auth_Reason_AccountUnavailable,
        "accountAmbiguous" => Strings.Auth_Reason_AccountAmbiguous,
        "additionalAction" => Strings.Auth_Reason_AdditionalAction,
        "consentRequired" => Strings.Auth_Reason_ConsentRequired,
        "passwordExpired" => Strings.Auth_Reason_PasswordExpired,
        "interactionRequired" => Strings.Auth_Reason_InteractionRequired,
        _ => null
    };
    public bool HasReason => Reason is not null;
    public string EnvironmentLabel => Strings.Auth_EnvironmentLabel;
    public string EnvironmentName => prompt.EnvironmentName;
    public string UrlLabel => Strings.Auth_UrlLabel;
    public string OrganizationUrl => prompt.OrganizationUrl;
    public string AccountLabel => Strings.Auth_AccountLabel;
    public string? Account => prompt.Account;
    public bool HasAccount => !string.IsNullOrEmpty(prompt.Account);
    public string Footer => Strings.Auth_DialogFooter;
    public string SignInText => Strings.Auth_SignInButton;
    public string CancelText => Strings.Auth_CancelButton;
}
