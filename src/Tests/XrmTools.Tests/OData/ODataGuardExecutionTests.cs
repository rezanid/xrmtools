namespace XrmTools.Tests.OData;

using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Moq;
using XrmTools;
using XrmTools.Environments;
using XrmTools.Http;
using XrmTools.OData;
using Xunit;

public class ODataGuardExecutionTests
{
    private readonly DataverseEnvironment environment = new() { Name = "Dev", ConnectionString = "Url=https://contoso.crm.dynamics.com;TenantId=tenant" };
    private readonly Mock<IEnvironmentSelection> selection = new();
    private readonly Mock<IXrmHttpClientFactory> authentication = new();
    private readonly Mock<IODataTransport> transport = new();
    private readonly AuthenticationResult token;

    public ODataGuardExecutionTests()
    {
        var account = new Mock<IAccount>();
        account.SetupGet(a => a.HomeAccountId).Returns(new AccountId("alice", "alice", "tenant"));
        token = new AuthenticationResult("token", false, "id", DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(10), "tenant", account.Object, null, [], Guid.Empty);
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment);
        authentication.Setup(a => a.PreAuthenticateAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(token);
        transport.Setup(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ODataResponse { StatusCode = 200, Status = "200 OK", Body = "{\"enabled\":true}" });
    }

    private ODataExecutionService Service() => new(selection.Object, authentication.Object, transport.Object);
    private static async Task Finished(ODataExecutionCoordinator coordinator)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (coordinator.IsExecuting && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.False(coordinator.IsExecuting);
    }

    [Fact]
    public async Task ManualFalseGuardSkipsAndClearsNamedCapture()
    {
        var document = ODataDocument.Parse("# @name optional\n# @if \"{{flag}}\" == \"true\"\nGET /WhoAmI");
        document.SetEnvironmentVariables(new System.Collections.Generic.Dictionary<string, string> { ["flag"] = "false" });
        var captures = new ODataCaptureSession();
        var old = captures.Begin(document, document.Requests[0], environment);
        captures.Complete(old, new ODataCapturedResponse { Body = "{}" }, CancellationToken.None);
        Assert.NotNull(captures.Get("optional"));
        using var coordinator = new ODataExecutionCoordinator(Service(), captures);
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal("Skipped", coordinator.Result.Rows[0].State);
        Assert.Contains("@if", coordinator.Result.Rows[0].Message);
        Assert.Null(coordinator.Result.Rows[0].Response);
        Assert.Null(captures.Get("optional"));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        authentication.Verify(a => a.PreAuthenticateAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        captures.Close();
    }

    [Theory]
    [InlineData("# @if false == true\n# @if missing operator\nGET /WhoAmI")]
    [InlineData("# @if {{missing}} == null\nGET /WhoAmI")]
    public async Task ManualGuardErrorsAreShownWithoutDispatch(string source)
    {
        var document = ODataDocument.Parse(source);
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal("Failed", coordinator.Result.Rows[0].State);
        Assert.NotNull(coordinator.Result.Rows[0].Message);
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ManualFalseGuardDoesNotResolveRequest()
    {
        var document = ODataDocument.Parse("# @if false == true\nGET /{{missing}}");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal("Skipped", coordinator.Result.Rows[0].State);
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DocumentSkipsFalseGuardAndContinuesWithRunCapture()
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @name optional\n# @if {{first.response.body.$.enabled}} == false\nGET /{{missing}}\n###\n# @if {{first.response.body.$.enabled}} == true\nGET /last");
        var manual = new ODataCaptureSession();
        using var coordinator = new ODataExecutionCoordinator(Service(), manual);
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Skipped", "Succeeded" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.Contains("@if", coordinator.Result.Rows[1].Message);
        Assert.Null(manual.Get("first"));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        manual.Close();
    }

    [Fact]
    public async Task DocumentGuardUsesSnapshotAfterDocumentIsEdited()
    {
        var document = ODataDocument.Parse("@flag = false\nGET /first\n###\n# @if {{flag}} == \"true\"\nGET /last");
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.Setup(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.SetResult(true); await release.Task; return new ODataResponse { StatusCode = 200, Status = "200 OK" }; });
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await entered.Task;
        document.Variables["flag"] = "true";
        release.SetResult(true);
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MalformedLaterGuardStopsAfterEarlierRequest()
    {
        var document = ODataDocument.Parse("GET /first\n###\n# @if false == true\n# @if 1 < 2\nGET /second\n###\nGET /last");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EvaluationErrorStopsDocumentAndCannotUseManualCapture()
    {
        var document = ODataDocument.Parse("# @name first\n# @if false == true\nGET /first\n###\n# @if {{first.response.body.$.enabled}} == true\nGET /second\n###\nGET /last");
        var manual = new ODataCaptureSession();
        var old = manual.Begin(document, document.Requests[0], environment);
        manual.Complete(old, new ODataCapturedResponse { Body = "{\"enabled\":true}", Principal = ODataExecutionService.Principal(token) }, CancellationToken.None);
        using var coordinator = new ODataExecutionCoordinator(Service(), manual);
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Skipped", "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.NotNull(manual.Get("first"));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        manual.Close();
    }

    [Fact]
    public async Task ManualGuardUsesMatchingCaptureWithoutReferencingItInRequest()
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @if {{first.response.body.$.enabled}} == true\nGET /last");
        var captures = new ODataCaptureSession();
        var first = captures.Begin(document, document.Requests[0], environment);
        captures.Complete(first, new ODataCapturedResponse { Body = "{\"enabled\":true}", Principal = ODataExecutionService.Principal(token) }, CancellationToken.None);
        using var coordinator = new ODataExecutionCoordinator(Service(), captures);
        Assert.True(coordinator.TryStartManual(document, document.Requests[1], environment));
        await Finished(coordinator);
        Assert.Equal("Succeeded", coordinator.Result.Rows[0].State);
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
        captures.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuardOnlyCaptureRequiresMatchingPrincipalAndFreshness(bool invalidate)
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @if {{first.response.body.$.enabled}} == true\nGET /last");
        var captures = new ODataCaptureSession();
        var first = captures.Begin(document, document.Requests[0], environment);
        captures.Complete(first, new ODataCapturedResponse { Body = "{\"enabled\":true}", Principal = invalidate ? ODataExecutionService.Principal(token) : "other" }, CancellationToken.None);
        var run = captures.Begin(document, document.Requests[1], environment);
        if (invalidate)
            authentication.Setup(a => a.PreAuthenticateAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
                .Returns(() => { captures.Begin(document, document.Requests[0], environment); return Task.FromResult(token); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, captures, run));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        captures.Close();
    }
}
