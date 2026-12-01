namespace XrmTools.Tests.OData;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using XrmTools;
using XrmTools.Environments;
using XrmTools.OData;
using Xunit;
using static XrmTools.Tests.OData.DataverseResponseFixture;

public class ODataChainingExecutionTests
{
    private readonly DataverseEnvironment environment = new() { ConnectionString = "Url=https://contoso.crm.dynamics.com;TenantId=tenant" };
    private readonly Mock<IEnvironmentSelection> selection = new();
    private readonly Mock<IDataverseConnection> connection = new();

    public ODataChainingExecutionTests()
    {
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment);
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(() => HttpResponse(200));
    }

    [Fact]
    public async Task ValidatesSubstitutedDestinationBeforeAuthentication()
    {
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI\n### Next\nGET {{a.response.body.$.url}}");
        var session = Captured(document, "{\"url\":\"https://other.example/api/data/v9.2/accounts\"}", "principal");
        var run = session.Begin(document, document.Requests[1], environment);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, session, run));
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RejectsSubstitutedHeaderNewlinesBeforeAuthentication()
    {
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI\n### Next\nGET /accounts\nX-Test: {{a.response.body.$.value}}");
        var session = Captured(document, "{\"value\":\"one\\ntwo\"}", "principal");
        var run = session.Begin(document, document.Requests[1], environment);
        await Assert.ThrowsAsync<FormatException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, session, run));
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("different")]
    [InlineData(null)]
    public async Task RejectsChangedOrUnverifiablePrincipalBeforeDispatch(string principal)
    {
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI\n### Next\nGET /accounts({{a.response.body.$.id}})");
        var session = Captured(document, "{\"id\":\"123\"}", principal);
        var run = session.Begin(document, document.Requests[1], environment);
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(UserPrincipal("alice"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, session, run));
        Assert.Contains("identity", error.Message);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SendsWithMatchingUserAndDoesNotSendReferencedRequest()
    {
        var principal = UserPrincipal("alice");
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI\n### Next\nGET /accounts({{a.response.body.$.id}})");
        var session = Captured(document, "{\"id\":\"123\"}", principal);
        var run = session.Begin(document, document.Requests[1], environment);
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(principal);
        await Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, session, run);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.Is<HttpRequestMessage>(r => r.RequestUri.AbsolutePath.EndsWith("/accounts(123)")), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task CaptureChangedDuringAuthenticationPreventsDispatch()
    {
        var principal = UserPrincipal("alice");
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI\n### Next\nGET /accounts({{a.response.body.$.id}})");
        var session = Captured(document, "{\"id\":\"123\"}", principal);
        var run = session.Begin(document, document.Requests[1], environment);
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
            .Returns(() => { session.Begin(document, document.Requests[0], environment); return Task.FromResult(principal); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, session, run));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(204, true)]
    [InlineData(400, false)]
    public async Task OnlySuccessfulNamedResponsesAreEligibleForCapture(int statusCode, bool expected)
    {
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI");
        var session = Captured(document, "old", "principal");
        var run = session.Begin(document, document.Requests[0], environment);
        Assert.Null(session.Get("a"));
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(UserPrincipal("alice"));
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>())).ReturnsAsync(() => HttpResponse(statusCode));
        var response = await Service().SendAsync(document, document.Requests[0], environment, CancellationToken.None, session, run);
        Assert.Equal(expected, response.CanCapture);
    }

    [Fact]
    public async Task EnvironmentChangedAfterDispatchPreventsCaptureButKeepsResponse()
    {
        var document = ODataDocument.Parse("# @name a\nGET /WhoAmI");
        var session = new ODataCaptureSession();
        var run = session.Begin(document, document.Requests[0], environment);
        var other = new DataverseEnvironment { ConnectionString = "Url=https://other.crm.dynamics.com;TenantId=tenant" };
        selection.SetupSequence(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment).ReturnsAsync(environment).ReturnsAsync(other);
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(UserPrincipal("alice"));
        var response = await Service().SendAsync(document, document.Requests[0], environment, CancellationToken.None, session, run);
        Assert.Equal(200, response.StatusCode);
        Assert.False(response.CanCapture);
        session.Complete(run, new ODataCapturedResponse(), CancellationToken.None);
        Assert.Null(session.Get("a"));
    }

    private ODataCaptureSession Captured(ODataDocument document, string body, string principal)
    {
        var session = new ODataCaptureSession();
        var run = session.Begin(document, document.Requests[0], environment);
        session.Complete(run, new ODataCapturedResponse { Body = body, Principal = principal, Headers = new Dictionary<string, string>() }, CancellationToken.None);
        return session;
    }

    private ODataExecutionService Service() => new(selection.Object, connection.Object);
    private static string UserPrincipal(string name) => "user:tenant:" + name;
}
