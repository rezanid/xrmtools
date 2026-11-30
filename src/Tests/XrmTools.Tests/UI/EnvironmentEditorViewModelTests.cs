namespace XrmTools.Tests.UI;

using CommunityToolkit.Mvvm.Input;
using Moq;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using XrmTools.Environments;
using XrmTools.Tokens;
using XrmTools.UI;

public class EnvironmentEditorViewModelTests
{
    [Fact]
    public void EditingOrSwitchingEnvironments_ClearsPreviousConnectionResult()
    {
        var vm = new EnvironmentEditorViewModel();
        vm.TestResult = "Connection succeeded.";
        vm.SelectedEnvironment.EnvironmentUrl = "https://changed.crm.dynamics.com";
        Assert.Null(vm.TestResult);

        vm.TestResult = "Connection succeeded.";
        vm.AddEnvironmentCommand.Execute(null);
        Assert.Null(vm.TestResult);
    }

    [Fact]
    public void RemovingLastEnvironment_DisablesSelectionActionsButAllowsAdding()
    {
        var vm = new EnvironmentEditorViewModel();
        vm.RemoveEnvironmentCommand.Execute(null);
        Assert.Null(vm.SelectedEnvironment);
        Assert.False(vm.TestConnectionCommand.CanExecute(null));
        Assert.False(vm.ResetSignInCommand.CanExecute(null));
        Assert.False(vm.SetActiveEnvironmentCommand.CanExecute(null));
        Assert.True(vm.AddEnvironmentCommand.CanExecute(null));
    }

    [Fact]
    public async Task Disconnect_PreventsConcurrentEditsAndReenablesActionsAfterCompletion()
    {
        var completion = new TaskCompletionSource<bool>();
        var profiles = new Mock<IEnvironmentProfileEditor>();
        profiles.Setup(c => c.SignOutAsync("New Environment", It.IsAny<CancellationToken>()))
            .Returns(completion.Task);
        var vm = new EnvironmentEditorViewModel(null, profiles.Object);
        vm.AddEnvironmentCommand.Execute(null);
        vm.SelectedEnvironment.EnvironmentUrl = "https://contoso.crm.dynamics.com";

        var operation = ((IAsyncRelayCommand)vm.ResetSignInCommand).ExecuteAsync(null);
        Assert.False(vm.IsIdle);
        Assert.False(vm.AddEnvironmentCommand.CanExecute(null));
        Assert.False(vm.RemoveEnvironmentCommand.CanExecute(null));
        Assert.False(vm.TestConnectionCommand.CanExecute(null));
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.CancelCommand.CanExecute(null));

        completion.SetResult(true);
        await operation;
        Assert.True(vm.IsIdle);
        Assert.True(vm.AddEnvironmentCommand.CanExecute(null));
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.Contains("Sign-in reset", vm.TestResult);
        profiles.Verify(f => f.SignOutAsync("New Environment", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("https://contoso.crm.dynamics.com")]
    [InlineData("AuthType=OAuth;Url=https://contoso.crm.dynamics.com;Integrated Security=True")]
    [InlineData("TenantId=7a1c6c69-54eb-43d4-97cf-641dea14de61;RedirectUri=;Uri=https://contoso.crm.dynamics.com")]
    public void CliDraftAcceptsInteractiveEnvironmentSettings(string connectionString)
    {
        var draft = CreateProfiles().CreateDraft("Dev", connectionString);
        Assert.Equal("https://contoso.crm.dynamics.com/", draft.OrganizationUrl);
        Assert.Null(draft.AppAuthentication);
        Assert.Null(draft.UserAuthentication?.ClientId);
        if (connectionString.StartsWith("TenantId", StringComparison.Ordinal))
            Assert.Equal(Guid.Parse("7a1c6c69-54eb-43d4-97cf-641dea14de61"), draft.UserAuthentication?.TenantId);
    }

    [Theory]
    [InlineData("{env:MY_SECRET}", 1, "MY_SECRET")]
    [InlineData("{cred:my:target:password}", 2, "my:target")]
    public void MigrationPreservesCredentialReferencesWithoutResolvingThem(string token, int source, string reference)
    {
        var draft = CreateProfiles().CreateDraft("Dev", $"Url=https://contoso.crm.dynamics.com;ClientSecret={token}");
        Assert.Equal(new CliCredentialReference(source, reference), draft.AppAuthentication.SecretReference);
        Assert.Contains(token, draft.ToEnvironment().ConnectionString);
    }

    [Fact]
    public void SolutionUrlMatchesFirstProfileEvenWhenHostCaseAndTrailingSlashDiffer()
    {
        var first = CreateProfiles().CreateDraft("First", "https://contoso.crm.dynamics.com/");
        var second = first with { Name = "Second" };
        Assert.Same(first, DataverseEnvironmentProvider.MatchByUrl(new[] { first, second }, "https://CONTOSO.crm.dynamics.com"));
    }

    [Fact]
    public void MissingCredentialIncludesTheExactNameAndProfile()
    {
        var message = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            code = "missingCredential", environment = "Dev", message = "Set the variable.",
            credentialReference = new { source = 1, name = "DEV_SECRET" }
        });
        var error = Assert.IsType<CliCredentialException>(CliBackendClient.GetOperationError(message, CancellationToken.None));
        Assert.Equal("Dev", error.EnvironmentName);
        Assert.Equal("DEV_SECRET", error.ReferenceName);
        Assert.Contains("Set it and try again", error.Message);
    }

    [Fact]
    public void CliReplyDistinguishesCancellationFromFailure()
    {
        var cancelled = System.Text.Json.JsonSerializer.SerializeToElement(new { code = "cancelled" });
        var failed = System.Text.Json.JsonSerializer.SerializeToElement(new { code = "connection", message = "Connection failed." });
        Assert.IsType<OperationCanceledException>(XrmTools.Environments.CliBackendClient.GetOperationError(cancelled, CancellationToken.None));
        Assert.IsType<XrmTools.Environments.CliBackendException>(XrmTools.Environments.CliBackendClient.GetOperationError(failed, CancellationToken.None));
    }

    [Fact]
    public async Task CancelTestKeepsTheDraftAndRestoresEditing()
    {
        var profiles = new Mock<IEnvironmentProfileEditor>();
        profiles.Setup(p => p.TestAsync(It.IsAny<string>(), It.IsAny<string>(), null, IntPtr.Zero, false, It.IsAny<CancellationToken>()))
            .Returns(async (string _, string __, CliEnvironmentProfile ___, IntPtr ____, bool _____, CancellationToken token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Expected cancellation.");
            });
        var vm = new EnvironmentEditorViewModel(null, profiles.Object);
        vm.AddEnvironmentCommand.Execute(null);
        var draft = vm.SelectedEnvironment;
        draft.EnvironmentUrl = "https://contoso.crm.dynamics.com";

        var test = ((IAsyncRelayCommand)vm.TestConnectionCommand).ExecuteAsync(null);
        Assert.Equal("_Cancel test", vm.CancelButtonLabel);
        Assert.True(vm.CancelCommand.CanExecute(null));
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.CancelCommand.Execute(null);
        await test;

        Assert.Same(draft, vm.SelectedEnvironment);
        Assert.Equal("Connection test cancelled.", vm.TestResult);
        Assert.True(vm.IsIdle);
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.Equal("_Cancel", vm.CancelButtonLabel);
    }

    private static CliEnvironmentProfiles CreateProfiles()
    {
        var expander = new Mock<ITokenExpanderService>();
        expander.Setup(t => t.ExpandTokens(It.IsAny<string>())).Returns((string value) => value);
        return new CliEnvironmentProfiles(null, new Mock<ICredentialManager>(MockBehavior.Strict).Object, expander.Object);
    }
}
