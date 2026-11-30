namespace XrmTools.Tests.OData;
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using XrmTools.Environments;
using XrmTools.OData;
using Xunit;
using static XrmTools.Tests.OData.DataverseResponseFixture;

public class ODataExecutionServiceTests
{
    private readonly Mock<IEnvironmentSelection> selection = new();
    private readonly Mock<IDataverseConnection> connection = new();
    private readonly DataverseEnvironment environment = new() { Name = "Dev", ConnectionString = "Url=https://contoso.crm.dynamics.com;TenantId=test" };

    public ODataExecutionServiceTests()
    {
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment);
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync("user:tenant:alice");
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(() => HttpResponse(200));
    }

    [Fact]
    public async Task ChecksBackendIdentityAndSendsWithoutABearerToken()
    {
        var service = new ODataExecutionService(selection.Object, connection.Object);
        var document = ODataDocument.Parse("GET /WhoAmI");
        await service.SendAsync(document, document.Requests[0], environment, TestContext.Current.CancellationToken);
        await service.SendAsync(document, document.Requests[0], environment, TestContext.Current.CancellationToken);
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        connection.Verify(t => t.SendAsync(environment, It.Is<HttpRequestMessage>(m => m.Headers.Authorization == null), false, It.IsAny<CancellationToken>(), "user:tenant:alice"), Times.Exactly(2));
    }

    [Fact]
    public async Task AbortsWhenEnvironmentChangesDuringAuthentication()
    {
        selection.SetupSequence(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment)
            .ReturnsAsync(new DataverseEnvironment { Name = "Prod", ConnectionString = "Url=https://prod.crm.dynamics.com;TenantId=test" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("POST /new_Api", TestContext.Current.CancellationToken));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ValidatesDestinationBeforeAuthentication()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("GET https://other.example/api/data/v9.2/WhoAmI", TestContext.Current.CancellationToken));
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UndefinedEnvironmentVariableFailsBeforeAuthenticationOrDispatch()
    {
        var document = ODataDocument.Parse("GET /accounts({{account1}})");
        await Assert.ThrowsAsync<FormatException>(() => new ODataExecutionService(selection.Object, connection.Object)
            .SendAsync(document, document.Requests[0], environment, TestContext.Current.CancellationToken));

        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DoesNotRetryFailedMutations()
    {
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>())).ThrowsAsync(new HttpRequestException("Failure"));
        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync("POST /new_Api", TestContext.Current.CancellationToken));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task StopsWhenBackendRequiresSignIn()
    {
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ThrowsAsync(new CliBackendException("signInRequired", "Sign in first."));
        await Assert.ThrowsAsync<CliBackendException>(() => SendAsync("GET /WhoAmI", TestContext.Current.CancellationToken));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CancellationBeforeSendDoesNotAuthenticate()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("GET /WhoAmI", cts.Token));
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CancellationDuringAuthenticationPreventsDispatch()
    {
        using var cts = new CancellationTokenSource();
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
            .Returns(() => { cts.Cancel(); return Task.FromResult("user:tenant:alice"); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("POST /new_Api", cts.Token));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ChangedCredentialsOnSameHostPreventDispatch()
    {
        var changed = environment with { ConnectionString = environment.ConnectionString + ";ClientId=another-user" };
        selection.SetupSequence(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment).ReturnsAsync(changed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("GET /WhoAmI", TestContext.Current.CancellationToken));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task StaleDisplayedEnvironmentDoesNotStartAuthentication()
    {
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync((DataverseEnvironment)null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync("GET /WhoAmI", TestContext.Current.CancellationToken));
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }



    private Task<ODataResponse> SendAsync(string text, CancellationToken cancellationToken)
    {
        var document = ODataDocument.Parse(text);
        return new ODataExecutionService(selection.Object, connection.Object)
            .SendAsync(document, document.Requests[0], environment, cancellationToken);
    }

}
