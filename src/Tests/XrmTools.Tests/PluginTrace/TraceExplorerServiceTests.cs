namespace XrmTools.Tests.PluginTrace;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using XrmTools.Environments;
using XrmTools.OData;
using XrmTools.PluginTrace;
using Xunit;
using static XrmTools.Tests.OData.DataverseResponseFixture;

public class TraceExplorerServiceTests
{
    private readonly Mock<IEnvironmentSelection> selection = new();
    private readonly Mock<IDataverseConnection> connection = new();
    private readonly DataverseEnvironment environment = new() { Name = "Dev", ConnectionString = "Url=https://contoso.crm.dynamics.com;TenantId=test" };
    private readonly TraceExplorerService service;

    public TraceExplorerServiceTests()
    {
        selection.Setup(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment);
        service = new TraceExplorerService(selection.Object, connection.Object);
    }

    [Fact]
    public async Task PollingIsNonInteractiveAndReturnsNewestTracesFirst()
    {
        connection.SetupSequence(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(Page(2, "https://contoso.crm.dynamics.com/api/data/v9.2/plugintracelogs?$skiptoken=next"))
            .ReturnsAsync(Page(1));
        var result = await service.QueryAsync(environment, new TraceFilter(), false, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Records.Count);
        Assert.True(result.Records[0].CreatedOn > result.Records[1].CreatedOn);
        Assert.False(result.Truncated);
        connection.Verify(a => a.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), false, It.IsAny<CancellationToken>(), null), Times.Exactly(2));
        connection.Verify(a => a.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), true, It.IsAny<CancellationToken>(), null), Times.Never);
    }

    [Fact]
    public async Task RejectsCrossEnvironmentPagingLinksBeforeAnotherRequest()
    {
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(Page(1, "https://other.example/api/data/v9.2/plugintracelogs"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.QueryAsync(environment, new TraceFilter(), false, TestContext.Current.CancellationToken));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task EnvironmentChangeBeforeDispatchPreventsTheRequest()
    {
        selection.SetupSequence(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment)
            .ReturnsAsync(environment with { ConnectionString = "Url=https://prod.crm.dynamics.com" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.QueryAsync(environment, new TraceFilter(), true, TestContext.Current.CancellationToken));
        connection.Verify(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task EnvironmentChangeDuringResponseDiscardsTheResponse()
    {
        selection.SetupSequence(s => s.GetSelectedEnvironmentAsync()).ReturnsAsync(environment).ReturnsAsync(environment)
            .ReturnsAsync(environment with { ConnectionString = "Url=https://prod.crm.dynamics.com" });
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>())).ReturnsAsync(Page(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.QueryAsync(environment, new TraceFilter(), false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailedFilterSurfacesServerMessageWithoutReturningPartialResults()
    {
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(() => HttpResponse(400, "{\"error\":{\"message\":\"Invalid filter expression\"}}"));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.QueryAsync(environment, new TraceFilter(), true, TestContext.Current.CancellationToken));
        Assert.Contains("Invalid filter expression", exception.Message);
    }

    [Fact]
    public async Task CancellationDoesNotAuthenticateOrDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.QueryAsync(environment, new TraceFilter(), false, cancellation.Token));
        connection.Verify(a => a.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), null), Times.Never);
    }

    [Fact]
    public async Task ReadsAndUpdatesTheOrganizationTraceLoggingSetting()
    {
        var organizationId = Guid.NewGuid();
        var changes = new List<TraceLoggingConfiguration>();
        service.TraceLoggingConfigurationChanged += (target, configuration) =>
        {
            Assert.Equal(environment, target);
            changes.Add(configuration);
        };
        var requests = new List<(HttpMethod Method, string Url, string? IfMatch, string Body)>();
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<DataverseEnvironment, HttpRequestMessage, bool, CancellationToken, string>((_, request, _, _, _) => requests.Add((request.Method, request.RequestUri.AbsoluteUri,
                request.Headers.TryGetValues("If-Match", out var ifMatch) ? ifMatch.Single() : null,
                request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "")))
            .ReturnsAsync(() => HttpResponse(200, $"{{\"value\":[{{\"organizationid\":\"{organizationId:D}\",\"plugintracelogsetting\":1}}]}}"));

        var configuration = await service.GetTraceLoggingAsync(environment, TestContext.Current.CancellationToken);
        Assert.Equal(organizationId, configuration.OrganizationId);
        Assert.Equal(TraceLoggingMode.Exceptions, configuration.Mode);
        Assert.Contains("organizations?$select=organizationid,plugintracelogsetting", requests[0].Url);

        await service.SetTraceLoggingAsync(environment, organizationId, TraceLoggingMode.All, TestContext.Current.CancellationToken);
        var update = requests[1];
        Assert.Equal("PATCH", update.Method.Method);
        Assert.Contains($"organizations({organizationId:D})", update.Url);
        Assert.Equal("*", update.IfMatch);
        Assert.Equal("{\"plugintracelogsetting\":2}", update.Body);
        Assert.Equal(new[] { TraceLoggingMode.Exceptions, TraceLoggingMode.All }, changes.Select(c => c.Mode));
        Assert.All(changes, c => Assert.Equal(organizationId, c.OrganizationId));
    }

    [Fact]
    public async Task FailedLoggingUpdateDoesNotPublishAConfigurationChange()
    {
        var changed = false;
        service.TraceLoggingConfigurationChanged += (_, _) => changed = true;
        connection.Setup(t => t.SendAsync(It.IsAny<DataverseEnvironment>(), It.IsAny<HttpRequestMessage>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(() => HttpResponse(403, "{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetTraceLoggingAsync(environment, Guid.NewGuid(), TraceLoggingMode.Off, TestContext.Current.CancellationToken));
        Assert.False(changed);
    }

    private static HttpResponseMessage Page(int second, string next = null)
    {
        var response = new Dictionary<string, object>
        {
            ["value"] = new[] { new { plugintracelogid = Guid.NewGuid(), createdon = new DateTimeOffset(2026, 9, 22, 12, 0, second, TimeSpan.Zero) } }
        };
        if (next != null) response["@odata.nextLink"] = next;
        return HttpResponse(200, JsonSerializer.Serialize(response));
    }
}
