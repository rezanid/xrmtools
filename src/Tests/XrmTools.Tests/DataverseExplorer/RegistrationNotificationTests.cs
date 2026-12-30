#nullable enable
namespace XrmTools.Tests.DataverseExplorer;

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using XrmTools.Analyzers;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Meta.Model.Configuration;
using XrmTools.Services;
using XrmTools.UI;
using XrmTools.Validation;
using XrmTools.WebApi;
using XrmTools.WebApi.Batch;
using XrmTools.WebApi.Entities;
using XrmTools.Xrm;
using XrmTools.Xrm.Repositories;

public sealed class RegistrationNotificationTests
{
    private static readonly DataverseEnvironment Environment = new() { ConnectionString = "https://example.crm.dynamics.com" };

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task RegistrationNotifiesAfterCommittedChangesIncludingFailedFollowup(bool package, bool failInitial, bool failFollowup)
    {
        var file = Path.GetTempFileName();
        try
        {
            var model = new PluginAssemblyConfig
            {
                Name = "Example.Plugins", FilePath = file,
                Package = package ? new PluginPackage { Name = "Example.Package", Version = "1.0.0", Content = "AA==" } : null,
                PluginTypes = package
                    ? [new PluginTypeConfig { Name = "Example.Api", TypeName = "Example.Api", CustomApi = new CustomApi { UniqueName = "new_Api" } }]
                    : [],
            };
            var metadata = new Mock<IXrmMetaDataService>();
            metadata.Setup(service => service.ParseProjectPluginsAsync(file, It.IsAny<CancellationToken>())).ReturnsAsync(model);
            var validator = new Mock<IValidationService>();
            validator.Setup(service => service.ValidateIfValidatorAvailableAsync(model, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ValidationResult.Success!);
            var messages = new Mock<ISdkMessageRepository>();
            messages.Setup(repository => repository.GetForEntitiesAsync(It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<SdkMessage>());
            var repositories = new Mock<IRepositoryFactory>();
            repositories.Setup(factory => factory.CreateRepository<ISdkMessageRepository>()).Returns(messages.Object);
            var api = new Mock<IWebApiService>(MockBehavior.Strict);
            api.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginAssembly>>>(), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ODataQueryResponse<PluginAssembly>());
            var batchCount = 0;
            api.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<BatchResponse>>(), true, It.IsAny<CancellationToken>()))
                .Returns<WebApiRequest<BatchResponse>, bool, CancellationToken>((request, _, token) =>
                {
                    Assert.Equal(new Uri(Environment.BaseServiceUrl!, "$batch"), request.RequestUri);
                    batchCount++;
                    if (batchCount == 2 && failFollowup) throw new InvalidOperationException("Follow-up failed");
                    return BatchAsync(batchCount == 1 && failInitial, token);
                });
            var service = new PluginRegistrationService(api.Object, EnvironmentProvider(), Connection(), OperationContext(),
                metadata.Object, repositories.Object, Mock.Of<ILogger<PluginRegistrationService>>(), validator.Object);
            var changes = new List<PluginRegistrationChangedEventArgs>();
            // Listener failures must not turn a committed registration into a failed command.
            service.RegistrationChanged += (_, _) => throw new InvalidOperationException("Broken listener");
            service.RegistrationChanged += (_, change) => changes.Add(change);
            var result = await service.RegisterAsync(new RegistrationInput(file, true, null), Mock.Of<IPluginRegistrationUI>(), TestContext.Current.CancellationToken);
            Assert.Equal(!failInitial && !failFollowup, result.Succeeded);
            if (failInitial) Assert.Empty(changes);
            else
            {
                var change = Assert.Single(changes);
                Assert.Equal(Environment.BaseServiceUrl, change.EnvironmentUrl);
                Assert.Equal(model.Id, change.AssemblyId);
                Assert.Equal(model.Package?.Id, change.PackageId);
            }
            Assert.Equal(package && !failInitial ? 2 : 1, batchCount);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnregisterNotifiesOnlyAfterConfirmedDeletion(bool failed)
    {
        var api = new Mock<IWebApiService>(MockBehavior.Strict);
        api.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginAssembly>>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ODataQueryResponse<PluginAssembly>());
        api.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<BatchResponse>>(), true, It.IsAny<CancellationToken>()))
            .Returns<WebApiRequest<BatchResponse>, bool, CancellationToken>((_, _, token) => BatchAsync(failed, token));
        var service = new PluginRegistrationService(api.Object, EnvironmentProvider(), Connection(), OperationContext(),
            null!, null!, Mock.Of<ILogger<PluginRegistrationService>>(), null!);
        var changes = new List<PluginRegistrationChangedEventArgs>();
        service.RegistrationChanged += (_, change) => changes.Add(change);
        var id = Guid.NewGuid();
        var result = await service.UnregisterAsync(new EntityReference("pluginpackages", id), TestContext.Current.CancellationToken);
        Assert.Equal(!failed, result.Succeeded);
        if (failed) Assert.Empty(changes);
        else
        {
            var change = Assert.Single(changes);
            Assert.Equal(id, change.PackageId);
            Assert.Null(change.AssemblyId);
            Assert.Equal(Environment.BaseServiceUrl, change.EnvironmentUrl);
        }
    }

    [Fact]
    public async Task UnregisterWithMissingBatchResponsesReportsAnUncertainOutcome()
    {
        var api = new Mock<IWebApiService>(MockBehavior.Strict);
        api.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginAssembly>>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ODataQueryResponse<PluginAssembly> { Value = [] });
        api.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<BatchResponse>>(), true, It.IsAny<CancellationToken>()))
            .Returns<WebApiRequest<BatchResponse>, bool, CancellationToken>(EmptyBatchAsync);
        var service = new PluginRegistrationService(api.Object, EnvironmentProvider(), Connection(), OperationContext(),
            null!, null!, Mock.Of<ILogger<PluginRegistrationService>>(), null!);
        var changes = new List<PluginRegistrationChangedEventArgs>();
        service.RegistrationChanged += (_, change) => changes.Add(change);

        var result = await service.UnregisterAsync(
            new EntityReference("pluginpackages", Guid.NewGuid()),
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("may have applied", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(changes);
        api.Verify(item => item.SendAsync(
            It.IsAny<WebApiRequest<BatchResponse>>(),
            true,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProjectUnregistrationBindsBeforeLookupAndReusesBindingForTargetRemoval()
    {
        var file = Path.GetTempFileName();
        try
        {
            var model = new PluginAssemblyConfig { Name = "Example.Plugins" };
            var metadata = new Mock<IXrmMetaDataService>();
            metadata.Setup(service => service.ParseProjectPluginsAsync(file, It.IsAny<CancellationToken>()))
                .ReturnsAsync(model);
            var connection = new Mock<IDataverseConnection>();
            var events = new List<string>();
            connection.Setup(service => service.PrepareAsync(Environment, true, It.IsAny<CancellationToken>()))
                .Callback(() => events.Add("prepare"))
                .ReturnsAsync("binding");
            var operationContext = new Mock<IWebApiOperationContext>();
            operationContext.Setup(context => context.Bind(Environment, "binding"))
                .Callback(() => events.Add("bind"))
                .Returns(new EmptyScope());
            var api = new Mock<IWebApiService>(MockBehavior.Strict);
            var assembly = new PluginAssembly { Id = Guid.NewGuid(), Name = model.Name };
            api.Setup(service => service.SendAsync(
                    It.IsAny<WebApiRequest<ODataQueryResponse<PluginAssembly>>>(), false, It.IsAny<CancellationToken>()))
                .Returns<WebApiRequest<ODataQueryResponse<PluginAssembly>>, bool, CancellationToken>((_, _, _) =>
                {
                    events.Add("lookup");
                    return Task.FromResult(new ODataQueryResponse<PluginAssembly> { Value = [assembly] });
                });
            api.Setup(service => service.SendAsync(
                    It.IsAny<WebApiRequest<BatchResponse>>(), true, It.IsAny<CancellationToken>()))
                .Returns<WebApiRequest<BatchResponse>, bool, CancellationToken>((_, _, token) => BatchAsync(false, token));
            var service = new PluginRegistrationService(
                api.Object,
                EnvironmentProvider(),
                connection.Object,
                operationContext.Object,
                metadata.Object,
                Mock.Of<IRepositoryFactory>(),
                Mock.Of<ILogger<PluginRegistrationService>>(),
                Mock.Of<IValidationService>());

            var result = await service.UnregisterAsync(
                new RegistrationInput(file, isProject: true, nugetPackagePath: null),
                Mock.Of<IPluginRegistrationUI>(),
                TestContext.Current.CancellationToken);

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(new[] { "prepare", "bind", "lookup", "lookup" }, events);
            connection.Verify(item => item.PrepareAsync(Environment, true, It.IsAny<CancellationToken>()), Times.Once);
            operationContext.Verify(item => item.Bind(Environment, "binding"), Times.Once);
        }
        finally { File.Delete(file); }
    }

    private static IEnvironmentProvider EnvironmentProvider()
    {
        var provider = new Mock<IEnvironmentProvider>();
        provider.Setup(service => service.GetActiveEnvironmentAsync(false)).ReturnsAsync(Environment);
        return provider.Object;
    }

    private static IDataverseConnection Connection()
    {
        var connection = new Mock<IDataverseConnection>();
        connection.Setup(service => service.PrepareAsync(It.IsAny<DataverseEnvironment>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync("binding");
        return connection.Object;
    }

    private static IWebApiOperationContext OperationContext()
    {
        var context = new Mock<IWebApiOperationContext>();
        context.Setup(service => service.Bind(It.IsAny<DataverseEnvironment>(), "binding"))
            .Returns(new EmptyScope());
        return context.Object;
    }

    private sealed class EmptyScope : IDisposable
    {
        public void Dispose() { }
    }

    private static async Task<BatchResponse> BatchAsync(bool failed, CancellationToken token)
    {
        using var part = new HttpResponseMessage(failed ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent);
        if (failed) part.Content = new StringContent("{\"error\":{\"code\":\"0x1\",\"message\":\"Test failure\"}}", System.Text.Encoding.UTF8, "application/json");
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new MultipartContent("mixed", "batch_test") };
        ((MultipartContent)response.Content).Add(new HttpMessageContent(part));
        using var request = new BatchRequest(Environment.BaseServiceUrl!);
        return await request.CreateResponseAsync(response, token);
    }

    private static async Task<BatchResponse> EmptyBatchAsync(
        WebApiRequest<BatchResponse> request,
        bool noThrow,
        CancellationToken token)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new MultipartContent("mixed", "batchresponse_empty")
        };
        return await ((BatchRequest)request).CreateResponseAsync(response, token);
    }
}
