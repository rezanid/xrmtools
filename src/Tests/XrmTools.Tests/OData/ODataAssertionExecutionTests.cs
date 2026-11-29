namespace XrmTools.Tests.OData;

using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Moq;
using XrmTools.Environments;
using XrmTools.Http;
using XrmTools.OData;
using Xunit;

public class ODataAssertionExecutionTests
{
    private readonly DataverseEnvironment environment = new() { Name = "Dev", ConnectionString = "Url=https://contoso.crm.dynamics.com;TenantId=tenant" };
    private readonly Mock<IEnvironmentSelection> selection = new();
    private readonly Mock<IXrmHttpClientFactory> authentication = new();
    private readonly Mock<IODataTransport> transport = new();
    private readonly AuthenticationResult token;

    public ODataAssertionExecutionTests()
    {
        var account = new Mock<IAccount>();
        account.SetupGet(a => a.HomeAccountId).Returns(new AccountId("alice", "alice", "tenant"));
        token = new AuthenticationResult("token", false, "id", DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(10), "tenant", account.Object, null, [], Guid.Empty);
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment);
        authentication.Setup(a => a.PreAuthenticateAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>())).ReturnsAsync(token);
        transport.Setup(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ODataResponse { StatusCode = 200, Status = "200 OK", Body = "{\"owner\":null}", Headers = "X-Test: value", Raw = "raw response" });
    }

    private ODataExecutionService Service() => new(selection.Object, authentication.Object, transport.Object);
    private static async Task Finished(ODataExecutionCoordinator coordinator)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (coordinator.IsExecuting && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.False(coordinator.IsExecuting);
    }

    [Theory]
    [InlineData("# @assert status = 200")]
    [InlineData("# @assert body.$[-1] == null")]
    [InlineData("# @assert body.$.owner == nope")]
    public async Task MalformedAssertionPreventsWriteDispatch(string assertion)
    {
        var document = ODataDocument.Parse(assertion + "\nPOST /accounts\n\n{}");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal("Failed", coordinator.Result.Rows[0].State);
        Assert.Contains("@assert", coordinator.Result.Rows[0].Message);
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FailedAssertionStopsRunAndPreservesResponseWithoutCapture()
    {
        var document = ODataDocument.Parse("# @name verify\n# @assert status == 200\n# @assert body.$.owner != null\nGET /first\n###\nGET /second");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        var response = coordinator.Result.Rows[0].Response;
        Assert.NotNull(response);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("{\"owner\":null}", response.Body);
        Assert.Equal("X-Test: value", response.Headers);
        Assert.Equal("raw response", response.Raw);
        Assert.False(response.CanCapture);
        Assert.Equal(2, response.Assertions.Count);
        Assert.True(response.Assertions[0].Passed);
        Assert.False(response.Assertions[1].Passed);
        Assert.Equal("Assertions: 1/2 passed", ODataResponseFormatter.AssertionSummary(response));
        string details = ODataResponseFormatter.AssertionDetails(response);
        Assert.Contains("Line 3: Failed", details);
        Assert.Contains("Expected body.$.owner != null", details);
        Assert.Contains("Actual: null", details);
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualCapturePublishedOnlyWhenAssertionsPass(bool passes)
    {
        var document = ODataDocument.Parse("# @name verify\n# @assert body.$.owner " + (passes ? "==" : "!=") + " null\nGET /first");
        var captures = new ODataCaptureSession();
        using var coordinator = new ODataExecutionCoordinator(Service(), captures);
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal(passes ? "Succeeded" : "Failed", coordinator.Result.Rows[0].State);
        if (passes) Assert.NotNull(captures.Get("verify")); else Assert.Null(captures.Get("verify"));
        captures.Close();
    }

    [Fact]
    public async Task MissingExpectedValueDoesNotDiscardResponse()
    {
        var document = ODataDocument.Parse("# @assert status == {{missing}}\nGET /first");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartManual(document, document.Requests[0], environment));
        await Finished(coordinator);
        Assert.Equal("Failed", coordinator.Result.Rows[0].State);
        Assert.Equal(200, coordinator.Result.Rows[0].Response.StatusCode);
        var result = Assert.Single(coordinator.Result.Rows[0].Response.Assertions);
        Assert.False(result.Passed);
        Assert.NotNull(result.Error);
        Assert.Contains("Could not evaluate", ODataResponseFormatter.AssertionDetails(coordinator.Result.Rows[0].Response));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PassingAssertionOnNonSuccessStillFailsStepAndPreservesResponse()
    {
        transport.Setup(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ODataResponse { StatusCode = 404, Status = "404 Not Found", Body = "{}" });
        var document = ODataDocument.Parse("# @assert status == 404\nGET /first\n###\nGET /second");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.Equal(404, coordinator.Result.Rows[0].Response.StatusCode);
        Assert.True(Assert.Single(coordinator.Result.Rows[0].Response.Assertions).Passed);
        Assert.Equal("Assertions: 1/1 passed", ODataResponseFormatter.AssertionSummary(coordinator.Result.Rows[0].Response));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SkippedRequestDoesNotEvaluateAssertions()
    {
        var document = ODataDocument.Parse("# @if false == true\n# @assert body.$.missing == {{missing}}\nGET /first\n###\nGET /second");
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Skipped", "Succeeded" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.Null(coordinator.Result.Rows[0].Response);
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunUsesSnapshotForAssertionAndVariables()
    {
        var document = ODataDocument.Parse("@expected = before\nGET /first\n###\n# @assert body.$.owner == {{expected}}\nGET /second");
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        transport.Setup(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref count) == 1) { entered.SetResult(true); await release.Task; }
                return new ODataResponse { StatusCode = 200, Status = "200 OK", Body = "{\"owner\":\"before\"}" };
            });
        using var coordinator = new ODataExecutionCoordinator(Service(), new ODataCaptureSession());
        Assert.True(coordinator.TryStartDocument(document, environment));
        await entered.Task;
        document.Variables["expected"] = "after";
        document.Requests[1].Assertions.Clear();
        release.SetResult(true);
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Succeeded" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.True(Assert.Single(coordinator.Result.Rows[1].Response.Assertions).Passed);
    }

    [Fact]
    public async Task AssertionReferenceUsesRunCaptureButNeverManualCapture()
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @assert body.$.owner == {{first.response.body.$.owner}}\nGET /second");
        var manual = new ODataCaptureSession();
        var old = manual.Begin(document, document.Requests[0], environment);
        var previous = new ODataCapturedResponse { Body = "{\"owner\":\"different\"}", Principal = ODataExecutionService.Principal(token) };
        manual.Complete(old, previous, CancellationToken.None);
        using var coordinator = new ODataExecutionCoordinator(Service(), manual);
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Succeeded", "Succeeded" }, coordinator.Result.Rows.Select(r => r.State));
        Assert.Same(previous, manual.Get("first"));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        manual.Close();
    }

    [Fact]
    public async Task RunDoesNotUseAnExistingManualCaptureForAssertion()
    {
        var producer = ODataDocument.Parse("# @name first\nGET /first");
        var captures = new ODataCaptureSession();
        var old = captures.Begin(producer, producer.Requests[0], environment);
        var previous = new ODataCapturedResponse { Body = "{\"code\":200}", Principal = ODataExecutionService.Principal(token) };
        captures.Complete(old, previous, CancellationToken.None);
        var document = ODataDocument.Parse("# @assert status == {{first.response.body.$.code}}\nGET /second\n###\nGET /last");
        using var coordinator = new ODataExecutionCoordinator(Service(), captures);
        Assert.True(coordinator.TryStartDocument(document, environment));
        await Finished(coordinator);
        Assert.Equal(new[] { "Failed", "Skipped" }, coordinator.Result.Rows.Select(r => r.State));
        var assertion = Assert.Single(coordinator.Result.Rows[0].Response.Assertions);
        Assert.Equal(ODataExpectedErrorKind.MissingCapture, assertion.ExpectedErrorKind);
        Assert.Same(previous, captures.Get("first"));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Once);
        captures.Close();
    }

    [Fact]
    public async Task MissingSelectionStillChecksCaptureIdentityBeforeDispatch()
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @assert status == {{first.response.body.$.missing}}\nGET /second");
        var captures = new ODataCaptureSession();
        var first = captures.Begin(document, document.Requests[0], environment);
        captures.Complete(first, new ODataCapturedResponse { Body = "{}", Principal = "other" }, CancellationToken.None);
        var run = captures.Begin(document, document.Requests[1], environment);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, captures, run));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        captures.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssertionOnlyCaptureRequiresMatchingPrincipalAndFreshness(bool invalidate)
    {
        var document = ODataDocument.Parse("# @name first\nGET /first\n###\n# @assert status == {{first.response.body.$.code}}\nGET /second");
        var captures = new ODataCaptureSession();
        var first = captures.Begin(document, document.Requests[0], environment);
        captures.Complete(first, new ODataCapturedResponse { Body = "{\"code\":200}", Principal = invalidate ? ODataExecutionService.Principal(token) : "other" }, CancellationToken.None);
        var run = captures.Begin(document, document.Requests[1], environment);
        if (invalidate)
            authentication.Setup(a => a.PreAuthenticateAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
                .Returns(() => { captures.Begin(document, document.Requests[0], environment); return Task.FromResult(token); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SendAsync(document, document.Requests[1], environment, CancellationToken.None, captures, run));
        transport.Verify(t => t.SendAsync(It.IsAny<HttpRequestMessage>(), It.IsAny<CancellationToken>()), Times.Never);
        captures.Close();
    }
}
