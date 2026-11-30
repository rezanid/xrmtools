namespace XrmTools.Tests.OData;

using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using XrmTools;
using XrmTools.Environments;
using XrmTools.OData;
using Xunit;
using static XrmTools.Tests.OData.DataverseResponseFixture;

public class ODataGuardExecutionTests
{
    private readonly DataverseEnvironment environment = new() { Name = "Dev", ConnectionString = "Url=https://contoso.crm.dynamics.com;TenantId=tenant" };
    private readonly Mock<IEnvironmentSelection> selection = new();
    private readonly Mock<IDataverseConnection> connection = new();
    private const string Principal = "user:tenant:alice";

    public ODataGuardExecutionTests()
    {
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment);
        connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(Principal);
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(() => HttpResponse(200, "{\"enabled\":true}"));
    }

    private ODataExecutionService Service() => new(selection.Object, connection.Object);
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
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
        connection.Verify(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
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
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ManualFalseGuardDoesNotResolveRequest()
    {
        var document = ODataDocument.Parse("# @if false == true\nGET /{{missing}}");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal("Skipped", coordinator.Result.Rows[0].State);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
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
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Exactly(2));
        manual.Close();
    }

    [Fact]
    public async Task DocumentGuardUsesSnapshotAfterDocumentIsEdited()
    {
        var document = ODataDocument.Parse("@flag = false\nGET /first\n###\n# @if {{flag}} == \"true\"\nGET /last");
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns(async () => { entered.SetResult(true); await release.Task; return HttpResponse(200); });
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await entered.Task;
        document.Variables["flag"] = "true";
        release.SetResult(true);
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task MalformedLaterGuardStopsAfterEarlierRequest()
    {
        var document = ODataDocument.Parse("GET /first\n###\n# @if false == true\n# @if 1 < 2\nGET /second\n###\nGET /last");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task EvaluationErrorStopsDocumentAndCannotUseManualCapture()
    {
        var document = ODataDocument.Parse("# @name first\n# @if false == true\nGET /first\n###\n# @if {{first.response.body.$.enabled}} == true\nGET /second\n###\nGET /last");
        var manual = new ODataCaptureSession();
        var old = manual.Begin(document, document.Requests[0], environment);
        manual.Complete(old, new ODataCapturedResponse { Body = "{\"enabled\":true}", Principal = Principal }, CancellationToken.None);
        using var coordinator = new ODataExecutionCoordinator(Service(), manual);
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Skipped", "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.NotNull(manual.Get("first"));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
        manual.Close();
    }

    [Fact]
    public async Task ManualGuardUsesMatchingCaptureWithoutReferencingItInRequest()
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @if {{first.response.body.$.enabled}} == true\nGET /last");
        var captures = new ODataCaptureSession();
        var first = captures.Begin(document, document.Requests[0], environment);
        captures.Complete(first, new ODataCapturedResponse { Body = "{\"enabled\":true}", Principal = Principal }, CancellationToken.None);
        using var coordinator = new ODataExecutionCoordinator(Service(), captures);
        Assert.True(coordinator.TryStartManual(document, document.Requests[1], environment));
        await Finished(coordinator);
        Assert.Equal("Succeeded", coordinator.Result.Rows[0].State);
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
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
        captures.Complete(first, new ODataCapturedResponse { Body = "{\"enabled\":true}", Principal = invalidate ? Principal : "other" }, CancellationToken.None);
        var run = captures.Begin(document, document.Requests[1], environment);
        if (invalidate)
            connection.Setup(a => a.GetPrincipalAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
                .Returns(() => { captures.Begin(document, document.Requests[0], environment); return Task.FromResult(Principal); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, captures, run));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
        captures.Close();
    }
}
