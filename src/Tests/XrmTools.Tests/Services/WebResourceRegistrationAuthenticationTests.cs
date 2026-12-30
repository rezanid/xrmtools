#nullable enable
namespace XrmTools.Tests.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using XrmTools;
using XrmTools.Environments;
using XrmTools.Tests.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Services;
using XrmTools.UI;
using XrmTools.WebApi;
using XrmTools.WebApi.Batch;
using XrmTools.WebApi.Entities;
using XrmTools.WebApi.Types;

public sealed class WebResourceRegistrationAuthenticationTests
{
    [Fact]
    public async Task ExpiredSessionStopsBeforeSolutionOrResourceLookup()
    {
        var environment = CreateEnvironment();
        var manifestReader = CreateManifestReader();
        var webApi = new Mock<IWebApiService>(MockBehavior.Strict);
        var provider = new Mock<IEnvironmentProvider>();
        provider.Setup(service => service.GetActiveEnvironmentAsync(false)).ReturnsAsync(environment);
        var connection = new Mock<IDataverseConnection>();
        connection.Setup(service => service.PrepareAsync(environment, true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(FakeBackend.SignInRequired());
        var operationContext = new Mock<IWebApiOperationContext>(MockBehavior.Strict);
        var service = new WebResourceRegistrationService(
            webApi.Object,
            provider.Object,
            connection.Object,
            operationContext.Object,
            manifestReader.Object,
            Mock.Of<ILogger<WebResourceRegistrationService>>());

        var result = await service.RegisterAsync("project.csproj", "Debug", Mock.Of<IWebResourceRegistrationUI>());

        Assert.False(result.Succeeded);
        Assert.Contains("sign in", result.Message, StringComparison.OrdinalIgnoreCase);
        webApi.VerifyNoOtherCalls();
        operationContext.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OneBindingCoversSolutionAndResourceReads()
    {
        var environment = CreateEnvironment();
        var manifestReader = CreateManifestReader();
        var events = new List<string>();
        var webApi = new Mock<IWebApiService>(MockBehavior.Strict);
        webApi.Setup(service => service.QueryAsync<Solution>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("solution"))
            .ReturnsAsync(new ODataQueryResponse<Solution> { Value = [new Solution()] });
        webApi.Setup(service => service.QueryAsync<WebResource>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("resources"))
            .ReturnsAsync(new ODataQueryResponse<WebResource> { Value = [] });
        var provider = new Mock<IEnvironmentProvider>();
        provider.Setup(service => service.GetActiveEnvironmentAsync(false)).ReturnsAsync(environment);
        var connection = new Mock<IDataverseConnection>();
        connection.Setup(service => service.PrepareAsync(environment, true, It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("prepare"))
            .ReturnsAsync("binding");
        var operationContext = new Mock<IWebApiOperationContext>();
        operationContext.Setup(context => context.Bind(environment, "binding"))
            .Callback(() => events.Add("bind"))
            .Returns(new EmptyScope());
        var service = new WebResourceRegistrationService(
            webApi.Object,
            provider.Object,
            connection.Object,
            operationContext.Object,
            manifestReader.Object,
            Mock.Of<ILogger<WebResourceRegistrationService>>());

        var result = await service.RegisterAsync("project.csproj", "Debug", Mock.Of<IWebResourceRegistrationUI>());

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(new[] { "prepare", "bind", "solution", "resources" }, events);
        connection.Verify(item => item.PrepareAsync(environment, true, It.IsAny<CancellationToken>()), Times.Once);
        operationContext.Verify(item => item.Bind(environment, "binding"), Times.Once);
    }

    [Fact]
    public async Task MissingBatchResponsesAreReportedAsUncertainWithoutPublishing()
    {
        var environment = CreateEnvironment();
        var folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var resourcePath = Path.Combine(folder, "resource.html");
        File.WriteAllText(resourcePath, "<html></html>");
        try
        {
            var manifestReader = CreateManifestReader([
                new WebResourceDefinition(resourcePath, "contoso_resource", "Resource", null, WebResourceType.Webpage)
            ]);
            var webApi = new Mock<IWebApiService>(MockBehavior.Strict);
            webApi.Setup(service => service.QueryAsync<Solution>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ODataQueryResponse<Solution> { Value = [new Solution()] });
            webApi.Setup(service => service.QueryAsync<WebResource>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ODataQueryResponse<WebResource> { Value = [] });
            webApi.Setup(service => service.SendAsync(
                    It.IsAny<BatchRequest>(),
                    true,
                    It.IsAny<CancellationToken>()))
                .Returns<BatchRequest, bool, CancellationToken>(CreateEmptyBatchResponseAsync);
            var provider = new Mock<IEnvironmentProvider>();
            provider.Setup(service => service.GetActiveEnvironmentAsync(false)).ReturnsAsync(environment);
            var connection = new Mock<IDataverseConnection>();
            connection.Setup(service => service.PrepareAsync(environment, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync("binding");
            var operationContext = new Mock<IWebApiOperationContext>();
            operationContext.Setup(context => context.Bind(environment, "binding")).Returns(new EmptyScope());
            var service = new WebResourceRegistrationService(
                webApi.Object,
                provider.Object,
                connection.Object,
                operationContext.Object,
                manifestReader.Object,
                Mock.Of<ILogger<WebResourceRegistrationService>>());

            var result = await service.RegisterAsync("project.csproj", "Debug", Mock.Of<IWebResourceRegistrationUI>());

            Assert.False(result.Succeeded);
            Assert.Contains("may have applied", result.Message, StringComparison.OrdinalIgnoreCase);
            webApi.Verify(item => item.SendAsync(
                It.IsAny<BatchRequest>(),
                true,
                It.IsAny<CancellationToken>()), Times.Once);
            webApi.Verify(item => item.SendAsync(
                It.IsAny<HttpRequestMessage>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static DataverseEnvironment CreateEnvironment() => new()
    {
        ConnectionString = "https://example.crm.dynamics.com",
        ProfileId = Guid.NewGuid(),
        Name = "Test"
    };

    private static Mock<IWebResourceProjectManifestReader> CreateManifestReader(
        IReadOnlyList<WebResourceDefinition>? resources = null)
    {
        var reader = new Mock<IWebResourceProjectManifestReader>();
        reader.Setup(service => service.ReadAsync("project.csproj", "Debug", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebResourceProjectManifest(
                "project.csproj",
                "obj",
                "ExampleSolution",
                "contoso_",
                resources ?? Array.Empty<WebResourceDefinition>()));
        return reader;
    }

    private static async Task<BatchResponse> CreateEmptyBatchResponseAsync(
        BatchRequest request,
        bool noThrow,
        CancellationToken cancellationToken)
    {
        const string boundary = "batchresponse_empty";
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"--{boundary}--\r\n", Encoding.UTF8)
        };
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/mixed; boundary={boundary}");
        return await request.CreateResponseAsync(response, cancellationToken);
    }

    private sealed class EmptyScope : IDisposable
    {
        public void Dispose() { }
    }
}
