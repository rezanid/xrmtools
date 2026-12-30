#nullable enable
namespace XrmTools.Tests.Services;

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using XrmTools.Environments;
using XrmTools.Tests.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.WebApi;

public sealed class WebApiServiceBindingTests
{
    [Fact]
    public async Task EveryRequestInAnOperationUsesItsCapturedEnvironmentAndBinding()
    {
        var environment = CreateEnvironment(Guid.NewGuid(), "https://dev.crm.dynamics.com");
        var connection = new Mock<IDataverseConnection>(MockBehavior.Strict);
        connection.Setup(service => service.SendAsync(
                environment, It.IsAny<HttpRequestMessage>(), false, It.IsAny<CancellationToken>(), "binding"))
            .Returns(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        var selection = new Mock<IEnvironmentProvider>(MockBehavior.Strict);
        var webApi = new WebApiService(connection.Object, selection.Object, Mock.Of<ILogger<WebApiService>>());

        using (webApi.Bind(environment, "binding"))
        {
            Assert.Equal(environment.BaseServiceUrl, await webApi.GetBaseUrlAsync());
            using var first = await webApi.GetAsync("pluginassemblies", TestContext.Current.CancellationToken);
            using var second = await webApi.SendAsync(
                new HttpRequestMessage(HttpMethod.Post, new Uri("pluginassemblies", UriKind.Relative)),
                TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, connection.Invocations.Count);
        selection.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnvironmentChangeInsideAnOperationFailsBeforeDispatch()
    {
        var original = CreateEnvironment(Guid.NewGuid(), "https://dev.crm.dynamics.com");
        var changed = CreateEnvironment(original.ProfileId!.Value, "https://other.crm.dynamics.com");
        var connection = new Mock<IDataverseConnection>(MockBehavior.Strict);
        var webApi = new WebApiService(connection.Object, Mock.Of<IEnvironmentProvider>(), Mock.Of<ILogger<WebApiService>>());

        using (webApi.Bind(original, "binding"))
        using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri("pluginassemblies", UriKind.Relative)))
        {
            var error = await Assert.ThrowsAsync<CliBackendException>(
                () => webApi.SendAsync(changed, request, allowInteraction: false, TestContext.Current.CancellationToken));
            Assert.Equal("bindingChanged", error.Code);
            Assert.Equal("notDispatched", error.Outcome);
        }

        connection.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AStaleIdentityBindingIsNotRetried()
    {
        var environment = CreateEnvironment(Guid.NewGuid(), "https://dev.crm.dynamics.com");
        var connection = new Mock<IDataverseConnection>(MockBehavior.Strict);
        connection.Setup(service => service.SendAsync(
                environment, It.IsAny<HttpRequestMessage>(), false, It.IsAny<CancellationToken>(), "old-binding"))
            .ThrowsAsync(new CliBackendException("bindingChanged", "The authenticated identity changed.")
            {
                Outcome = "notDispatched"
            });
        var webApi = new WebApiService(connection.Object, Mock.Of<IEnvironmentProvider>(), Mock.Of<ILogger<WebApiService>>());

        using (webApi.Bind(environment, "old-binding"))
        {
            var error = await Assert.ThrowsAsync<CliBackendException>(
                () => webApi.GetAsync("pluginassemblies", TestContext.Current.CancellationToken));
            Assert.Equal("bindingChanged", error.Code);
        }

        Assert.Single(connection.Invocations);
    }

    [Fact]
    public async Task SignInRequiredAfterAWriteStopsWithPartialOutcomeAndNoReplay()
    {
        var environment = CreateEnvironment(Guid.NewGuid(), "https://dev.crm.dynamics.com");
        var backend = new FakeBackend
        {
            Http = async (request, onEvent) =>
            {
                if (request.GetProperty("method").GetString() == "GET")
                {
                    await onEvent(AuthenticationCoordinatorTests.Headers((int)HttpStatusCode.NoContent));
                    return;
                }
                throw new CliBackendException("signInRequired", "Sign in to this environment and retry.")
                {
                    Outcome = "unknown"
                };
            }
        };
        var host = new FakeHost();
        using var coordinator = backend.Coordinator(host);
        var connection = new CliDataverseConnection(coordinator, new CliWebApiTransport(backend.CallAsync));
        using var gesture = AuthenticationGesture.Begin("Registering plugins");
        using var read = await connection.SendAsync(
            environment,
            new HttpRequestMessage(HttpMethod.Get, new Uri("pluginassemblies", UriKind.Relative)),
            allowInteraction: false,
            TestContext.Current.CancellationToken,
            binding: "binding");

        var error = await Assert.ThrowsAsync<CliBackendException>(() => connection.SendAsync(
            environment,
            new HttpRequestMessage(HttpMethod.Post, new Uri("pluginassemblies", UriKind.Relative)),
            allowInteraction: true,
            TestContext.Current.CancellationToken,
            binding: "binding"));

        Assert.Equal("signInRequired", error.Code);
        Assert.Contains("stopped without retrying", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(gesture.WritesStarted);
        Assert.Equal(new[] { "http.send", "http.send" }, backend.Operations);
        Assert.Empty(host.Shown);
    }

    [Fact]
    public async Task ChangedBindingBeforeWritesStopsWithoutStartingAnotherSignIn()
    {
        var environment = CreateEnvironment(Guid.NewGuid(), "https://dev.crm.dynamics.com");
        var backend = new FakeBackend
        {
            Http = (_, _) => throw new CliBackendException("bindingChanged", "The authenticated identity changed.")
            {
                Outcome = "notDispatched"
            }
        };
        var host = new FakeHost();
        using var coordinator = backend.Coordinator(host);
        var connection = new CliDataverseConnection(coordinator, new CliWebApiTransport(backend.CallAsync));
        using var gesture = AuthenticationGesture.Begin("Registering plugins");

        var error = await Assert.ThrowsAsync<CliBackendException>(() => connection.SendAsync(
            environment,
            new HttpRequestMessage(HttpMethod.Get, new Uri("pluginassemblies", UriKind.Relative)),
            allowInteraction: true,
            TestContext.Current.CancellationToken,
            binding: "stale-binding"));

        Assert.Equal("bindingChanged", error.Code);
        Assert.False(gesture.WritesStarted);
        Assert.Equal(new[] { "http.send" }, backend.Operations);
        Assert.Empty(host.Shown);
    }

    private static DataverseEnvironment CreateEnvironment(Guid profileId, string url) => new()
    {
        ConnectionString = url,
        ProfileId = profileId
    };
}
