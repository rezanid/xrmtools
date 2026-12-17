#nullable enable
namespace XrmTools.Tests.Services;

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using XrmTools.Analyzers;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Meta.Attributes;
using XrmTools.Meta.Model.Configuration;
using XrmTools.Model.Configuration;
using XrmTools.Services;
using XrmTools.UI;
using XrmTools.Validation;
using XrmTools.WebApi;
using XrmTools.WebApi.Batch;
using XrmTools.WebApi.Entities;
using XrmTools.WebApi.Messages;
using XrmTools.Xrm;
using XrmTools.Xrm.Repositories;

public sealed class PluginRegistrationDependencyTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RegistersApiBeforeResolvingAndBindingSteps(bool package, bool bound)
    {
        using var fixture = new Fixture(package, bound);
        var result = await fixture.RegisterAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(new[] { "assembly/package", "api", "lookup", "steps" }, fixture.Events);
        Assert.Contains("customapis(", fixture.Batches[1]);
        Assert.Contains("customapirequestparameters(", fixture.Batches[1]);
        Assert.Contains("customapiresponseproperties(", fixture.Batches[1]);
        Assert.Contains($"sdkmessages({fixture.MessageId})", fixture.Batches[2]);
        Assert.Contains($"sdkmessageprocessingsteps({fixture.Step.Id})", fixture.Batches[2]);
        Assert.Contains("sdkmessageprocessingstepimages(", fixture.Batches[2]);
        Assert.True(fixture.Batches[2].IndexOf("sdkmessageprocessingsteps(", StringComparison.Ordinal) <
                    fixture.Batches[2].IndexOf("sdkmessageprocessingstepimages(", StringComparison.Ordinal));
        Assert.Contains($"plugintypes({fixture.ApiPluginId})", fixture.Batches[1]);
        if (bound)
            Assert.Contains($"sdkmessagefilters({fixture.FilterId})", fixture.Batches[2]);
        else
            Assert.DoesNotContain("sdkmessagefilterid@odata.bind", fixture.Batches[2]);
        Assert.Equal(1, fixture.Changes);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task FailedApiOrMissingMessageStopsBeforeStepsAndRefreshes(bool package, bool failApi)
    {
        using var fixture = new Fixture(package, bound: false) { FailApi = failApi, MissingMessage = !failApi };
        var result = await fixture.RegisterAsync();

        Assert.False(result.Succeeded);
        Assert.Contains(failApi ? "custom API registration" : "SDK message lookup", result.Message);
        Assert.DoesNotContain("steps", fixture.Events);
        Assert.Equal(failApi ? new[] { "assembly/package", "api" } : new[] { "assembly/package", "api", "lookup" }, fixture.Events);
        Assert.Equal(1, fixture.Changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReregistrationPreservesExistingApiStepAndChildIds(bool package)
    {
        using var fixture = new Fixture(package, bound: true, existing: true);
        var result = await fixture.RegisterAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(fixture.ExistingApiId, fixture.Api.Id);
        Assert.Equal(fixture.ExistingStepId, fixture.Step.Id);
        Assert.Equal(fixture.ExistingImageId, fixture.Step.Images.Single().Id);
        Assert.Equal(fixture.ExistingParameterId, fixture.Api.RequestParameters.Single().Id);
        Assert.Equal(fixture.ExistingPropertyId, fixture.Api.ResponseProperties.Single().Id);
        Assert.All(fixture.Batches, batch => Assert.DoesNotContain("DELETE ", batch));
        Assert.Contains($"customapis({fixture.ExistingApiId})", fixture.Batches[1]);
        Assert.Contains($"sdkmessageprocessingsteps({fixture.ExistingStepId})", fixture.Batches[2]);
        Assert.Contains($"sdkmessages({fixture.MessageId})", fixture.Batches[2]);
        Assert.DoesNotContain($"sdkmessages({fixture.StaleMessageId})", fixture.Batches[2]);
        Assert.DoesNotContain("\"uniquename\"", fixture.Batches[1]);
        Assert.DoesNotContain("\"bindingtype\"", fixture.Batches[1]);
        Assert.DoesNotContain("\"isoptional\"", fixture.Batches[1]);
        Assert.Contains("If-Match: *", fixture.Batches[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfterApiCommitReusesApiAndCreatesMissingStep(bool package)
    {
        using var fixture = new Fixture(package, bound: true, existing: true);
        fixture.RemoveExistingStep();
        var result = await fixture.RegisterAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(fixture.ExistingApiId, fixture.Api.Id);
        Assert.NotEqual(fixture.ExistingStepId, fixture.Step.Id);
        Assert.Contains($"customapis({fixture.ExistingApiId})", fixture.Batches[1]);
        Assert.Contains($"sdkmessages({fixture.MessageId})", fixture.Batches[2]);
        Assert.All(fixture.Batches, batch => Assert.DoesNotContain("DELETE ", batch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStepBatchReportsPhaseAndRefreshes(bool package)
    {
        using var fixture = new Fixture(package, bound: false) { FailStep = true };
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("step and image registration", result.Message);
        Assert.Equal(new[] { "assembly/package", "api", "lookup", "steps" }, fixture.Events);
        Assert.Equal(1, fixture.Changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingBoundFilterStopsBeforeStepRegistration(bool package)
    {
        using var fixture = new Fixture(package, bound: true) { MissingFilter = true };
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("SDK message filter", result.Message);
        Assert.Contains("account", result.Message);
        Assert.DoesNotContain("steps", fixture.Events);
        Assert.Equal(1, fixture.Changes);
    }

    [Fact]
    public async Task PackageStopsIfDataverseDoesNotReturnTheUploadedPluginType()
    {
        using var fixture = new Fixture(package: true, bound: false);
        fixture.RemoveUploadedPluginType();
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("plugin types", result.Message);
        Assert.Equal(new[] { "assembly/package" }, fixture.Events);
        Assert.Equal(1, fixture.Changes);
    }

    [Fact]
    public async Task CustomApiMessageRelationshipDeserializesWithFilters()
    {
        var messageId = Guid.NewGuid();
        var filterId = Guid.NewGuid();
        using var request = new RetrieveMultipleRequest<PluginRegistrationService.CustomApiMessageLookup>("customapis");
        using var raw = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"value\":[{{\"SdkMessageId\":{{\"sdkmessageid\":\"{messageId}\",\"name\":\"new_Action\"," +
                $"\"sdkmessageid_sdkmessagefilter\":[{{\"sdkmessagefilterid\":\"{filterId}\",\"primaryobjecttypecode\":\"account\"}}]}}}}]}}",
                Encoding.UTF8, "application/json")
        };
        var response = await request.CreateResponseAsync(raw, TestContext.Current.CancellationToken);
        var message = Assert.Single(response.Value).Message!;
        Assert.Equal(messageId, message.Id);
        Assert.Equal(filterId, Assert.Single(message.Filters).Id);
    }

    [Fact]
    public async Task ExistingRegistrationDeserializesNestedRecordIds()
    {
        var apiId = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var imageId = Guid.NewGuid();
        var parameterId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var json = $$"""
            {"value":[{"pluginassembly_plugintype":[{
              "name":"Example.Api","typename":"Example.Api",
              "plugintype_sdkmessageprocessingstep":[{"sdkmessageprocessingstepid":"{{stepId}}","name":"Step",
                "sdkmessageprocessingstepid_sdkmessageprocessingstepimage":[{"sdkmessageprocessingstepimageid":"{{imageId}}","name":"Image"}]}],
              "CustomAPIId":[{"customapiid":"{{apiId}}","uniquename":"new_Action",
                "allowedcustomprocessingsteptype":2,"bindingtype":1,"boundentitylogicalname":"account",
                "CustomAPIRequestParameters":[{"customapirequestparameterid":"{{parameterId}}","uniquename":"Input","type":10,"isoptional":true}],
                "CustomAPIResponseProperties":[{"customapiresponsepropertyid":"{{propertyId}}","uniquename":"Output","type":10}]}]
            }]}]}
            """;
        using var request = new RetrieveMultipleRequest<PluginAssembly>("pluginassemblies");
        using var raw = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        var response = await request.CreateResponseAsync(raw, TestContext.Current.CancellationToken);
        var plugin = Assert.Single(Assert.Single(response.Value).PluginTypes);
        var step = Assert.Single(plugin.Steps);
        var api = Assert.Single(plugin.CustomApi);
        Assert.Equal(stepId, step.Id);
        Assert.Equal(imageId, Assert.Single(step.Images).Id);
        Assert.Equal(apiId, api.Id);
        Assert.Equal(CustomApi.ProcessingStepTypes.SyncAndAsync, api.StepType);
        Assert.Equal(CustomApi.BindingTypes.Entity, api.BindingType);
        Assert.Equal(parameterId, Assert.Single(api.RequestParameters).Id);
        Assert.True(Assert.Single(api.RequestParameters).IsOptional);
        Assert.Equal(propertyId, Assert.Single(api.ResponseProperties).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsChangesToExistingApiImmutableSettingsBeforeSaving(bool package)
    {
        using var fixture = new Fixture(package, bound: true, existing: true);
        fixture.Api.StepType = CustomApi.ProcessingStepTypes.AsyncOnly;
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("immutable", result.Message);
        Assert.Empty(fixture.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsWhenExistingApiDisallowsTheStep(bool package)
    {
        using var fixture = new Fixture(package, bound: true, existing: true);
        fixture.SetExistingStepType(CustomApi.ProcessingStepTypes.None);
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("new_Action", result.Message);
        Assert.Contains("Listener step", result.Message);
        Assert.Contains("None", result.Message);
        Assert.Empty(fixture.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoesNotDeleteAnApiThatIsMovingFromARemovedPluginType(bool package)
    {
        using var fixture = new Fixture(package, bound: true, existing: true);
        fixture.MoveApiFromRemovedType();
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("new_Action", result.Message);
        Assert.Contains("removed plugin type", result.Message);
        Assert.Empty(fixture.Events);
    }

    [Theory]
    [InlineData(CustomApi.ProcessingStepTypes.None, ExecutionMode.Asynchronous)]
    [InlineData(CustomApi.ProcessingStepTypes.AsyncOnly, ExecutionMode.Synchronous)]
    public async Task RejectsStepsDisallowedByApi(CustomApi.ProcessingStepTypes allowed, ExecutionMode mode)
    {
        using var fixture = new Fixture(package: false, bound: false);
        fixture.Api.StepType = allowed;
        fixture.Step.Mode = mode;
        var result = await fixture.RegisterAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("new_Action", result.Message);
        Assert.Contains("Listener step", result.Message);
        Assert.Empty(fixture.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowsAsyncStepAndDoesNotRegisterMainOperationStep(bool package)
    {
        using var fixture = new Fixture(package, bound: false);
        fixture.Api.StepType = CustomApi.ProcessingStepTypes.AsyncOnly;
        fixture.Step.Mode = ExecutionMode.Asynchronous;
        var mainStep = fixture.AddMainOperationStep();
        var result = await fixture.RegisterAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.DoesNotContain($"sdkmessageprocessingsteps({mainStep.Id})", fixture.Batches[2]);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string file = Path.GetTempFileName();
        private readonly string? packagePath;
        private readonly PluginAssemblyConfig model;
        private readonly Mock<IWebApiService> webApi = new(MockBehavior.Strict);
        private readonly PluginRegistrationService service;
        private readonly PluginAssembly serverAssembly;
        private readonly bool existing;
        private int assemblyQueries;
        private bool apiCommitted;

        public readonly Guid MessageId = Guid.NewGuid();
        public readonly Guid StaleMessageId = Guid.NewGuid();
        public readonly Guid FilterId = Guid.NewGuid();
        public readonly Guid ExistingApiId = Guid.NewGuid();
        public readonly Guid ExistingStepId = Guid.NewGuid();
        public readonly Guid ExistingImageId = Guid.NewGuid();
        public readonly Guid ExistingParameterId = Guid.NewGuid();
        public readonly Guid ExistingPropertyId = Guid.NewGuid();
        public readonly Guid ApiPluginId;
        public readonly List<string> Events = [];
        public readonly List<string> Batches = [];
        public readonly CustomApi Api;
        public readonly PluginStepConfig Step;
        public bool FailApi;
        public bool FailStep;
        public bool MissingMessage;
        public bool MissingFilter;
        public int Changes;
        private static readonly DataverseEnvironment Environment = new() { ConnectionString = "https://example.crm.dynamics.com" };

        public Fixture(bool package, bool bound, bool existing = false)
        {
            this.existing = existing;
            Api = new CustomApi
            {
                UniqueName = "new_Action", Name = "Action", DisplayName = "Action",
                StepType = CustomApi.ProcessingStepTypes.SyncAndAsync,
                BindingType = bound ? CustomApi.BindingTypes.Entity : CustomApi.BindingTypes.Global,
                BoundEntityLogicalName = bound ? "account" : null,
                RequestParameters = [new CustomApiRequestParameter { Name = "Input", UniqueName = "Input" }],
                ResponseProperties = [new CustomApiResponseProperty { Name = "Output", UniqueName = "Output" }]
            };
            Step = new PluginStepConfig
            {
                Name = "Listener step", MessageName = Api.UniqueName, Mode = ExecutionMode.Synchronous,
                Stage = Stages.PostOperation, PrimaryEntityName = bound ? "account" : null,
                Images = [new PluginStepImageConfig { Name = "Image", EntityAlias = "Image", MessagePropertyName = "Target" }]
            };
            model = new PluginAssemblyConfig
            {
                Name = "Example.Plugins", FilePath = file,
                PluginTypes =
                [
                    new PluginTypeConfig { Name = "Api", TypeName = "Example.Api", CustomApi = Api },
                    new PluginTypeConfig { Name = "Listener", TypeName = "Example.Listener", Steps = [Step] }
                ]
            };
            var apiType = new PluginType { Id = Guid.NewGuid(), Name = "Api", TypeName = "Example.Api" };
            var listenerType = new PluginType { Id = Guid.NewGuid(), Name = "Listener", TypeName = "Example.Listener" };
            if (existing)
            {
                apiType.CustomApi.Add(new CustomApi
                {
                    Id = ExistingApiId, UniqueName = Api.UniqueName,
                    StepType = Api.StepType, BindingType = Api.BindingType,
                    BoundEntityLogicalName = Api.BoundEntityLogicalName, IsFunction = Api.IsFunction,
                    RequestParameters = [new CustomApiRequestParameter { Id = ExistingParameterId, UniqueName = "Input" }],
                    ResponseProperties = [new CustomApiResponseProperty { Id = ExistingPropertyId, UniqueName = "Output" }]
                });
                if (bound)
                    apiType.CustomApi.Single().RequestParameters.Add(new CustomApiRequestParameter { Id = Guid.NewGuid(), UniqueName = "Target" });
                listenerType.Steps.Add(new SdkMessageProcessingStep
                {
                    Id = ExistingStepId, Name = Step.Name, Stage = Stages.PostOperation,
                    Images = [new SdkMessageProcessingStepImage { Id = ExistingImageId, Name = "Image" }]
                });
            }
            serverAssembly = new PluginAssembly
            {
                Id = Guid.NewGuid(), Name = model.Name, PluginTypes = [apiType, listenerType],
                Package = package ? new PluginPackage { Id = Guid.NewGuid(), Name = "Example.Package" } : null
            };
            ApiPluginId = package || existing ? apiType.Id!.Value :
                XrmTools.Helpers.GuidFactory.DeterministicGuid(XrmTools.Helpers.GuidFactory.Namespace.PluginType, "Example.Api");

            if (package)
            {
                packagePath = Path.GetTempFileName();
                using var archive = new ZipArchive(File.Open(packagePath, FileMode.Create), ZipArchiveMode.Create);
                using var writer = new StreamWriter(archive.CreateEntry("Example.nuspec").Open());
                writer.Write("<package><metadata><id>Example.Package</id><version>1.0.0</version></metadata></package>");
            }

            var metadata = new Mock<IXrmMetaDataService>();
            metadata.Setup(m => m.ParseProjectPluginsAsync(file, It.IsAny<CancellationToken>())).ReturnsAsync(model);
            var validator = new Mock<IValidationService>();
            validator.Setup(v => v.ValidateIfValidatorAvailableAsync(model, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ValidationResult.Success!);
            var repository = new Mock<ISdkMessageRepository>();
            repository.Setup(r => r.GetForEntitiesAsync(It.IsAny<string[]>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(existing
                    ? [new SdkMessage { Id = StaleMessageId, Name = "new_Action" }]
                    : Array.Empty<SdkMessage>());
            var factory = new Mock<IRepositoryFactory>();
            factory.Setup(f => f.CreateRepository<ISdkMessageRepository>()).Returns(repository.Object);
            var environment = new Mock<IEnvironmentProvider>();
            environment.Setup(e => e.GetActiveEnvironmentAsync(true)).ReturnsAsync(Environment);

            webApi.Setup(api => api.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginAssembly>>>(), false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    assemblyQueries++;
                    return new ODataQueryResponse<PluginAssembly>
                    {
                        Value = existing || package && assemblyQueries > 1 ? [serverAssembly] : []
                    };
                });
            webApi.Setup(api => api.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginRegistrationService.CustomApiMessageLookup>>>(), false, It.IsAny<CancellationToken>()))
                .Returns<WebApiRequest<ODataQueryResponse<PluginRegistrationService.CustomApiMessageLookup>>, bool, CancellationToken>((request, _, _) =>
                {
                    Events.Add("lookup");
                    Assert.True(apiCommitted);
                    Assert.Contains("iscustomprocessingstepallowed", request.RequestUri!.OriginalString);
                    Assert.Contains($"customapiid eq {Api.Id}", Uri.UnescapeDataString(request.RequestUri.OriginalString));
                    Assert.Contains("SdkMessageId", request.RequestUri.OriginalString);
                    Assert.Contains("null", request.Headers.GetValues("If-None-Match"));
                    return Task.FromResult(new ODataQueryResponse<PluginRegistrationService.CustomApiMessageLookup>
                    {
                        Value = MissingMessage ? [] : [new PluginRegistrationService.CustomApiMessageLookup { Message = new SdkMessage
                        {
                            Id = MessageId, Name = "new_Action",
                            Filters = bound && !MissingFilter ? [new SdkMessageFilter { Id = FilterId, PrimaryObjectTypeCode = "account" }] : []
                        } }]
                    });
                });
            webApi.Setup(api => api.SendAsync(It.IsAny<WebApiRequest<BatchResponse>>(), true, It.IsAny<CancellationToken>()))
                .Returns<WebApiRequest<BatchResponse>, bool, CancellationToken>(async (request, _, token) =>
                {
                    var batch = (BatchRequest)request;
                    var changeset = ((MultipartContent)batch.Content!).OfType<MultipartContent>().Single();
                    var body = await changeset.ReadAsStringAsync();
                    Batches.Add(body);
                    var phase = Batches.Count switch { 1 => "assembly/package", 2 => "api", _ => "steps" };
                    Events.Add(phase);
                    var result = await BatchAsync(changeset.Count(), FailApi && phase == "api" || FailStep && phase == "steps", token);
                    if (phase == "api" && !FailApi) apiCommitted = true;
                    return result;
                });
            service = new PluginRegistrationService(webApi.Object, environment.Object, metadata.Object, factory.Object,
                Mock.Of<ILogger<PluginRegistrationService>>(), validator.Object);
            service.RegistrationChanged += (_, _) => Changes++;
        }

        public Task<PluginRegistrationResult> RegisterAsync() =>
            service.RegisterAsync(new RegistrationInput(file, true, packagePath), Mock.Of<IPluginRegistrationUI>(), TestContext.Current.CancellationToken);

        public PluginStepConfig AddMainOperationStep()
        {
            var step = new PluginStepConfig { Name = "Main operation", MessageName = Api.UniqueName, Stage = Stages.MainOperation };
            model.PluginTypes.First(type => type.CustomApi == Api).Steps.Add(step);
            return step;
        }

        public void SetExistingStepType(CustomApi.ProcessingStepTypes stepType) =>
            serverAssembly.PluginTypes.SelectMany(type => type.CustomApi).Single().StepType = stepType;

        public void RemoveExistingStep() => serverAssembly.PluginTypes.Single(type => type.TypeName == "Example.Listener").Steps.Clear();

        public void RemoveUploadedPluginType() =>
            serverAssembly.PluginTypes.Remove(serverAssembly.PluginTypes.Single(type => type.TypeName == "Example.Api"));

        public void MoveApiFromRemovedType()
        {
            model.PluginTypes.Single(type => type.CustomApi == Api).TypeName = "Example.NewApi";
            model.AssemblyPluginTypeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Example.NewApi", "Example.Listener" };
        }

        public void Dispose()
        {
            File.Delete(file);
            if (packagePath is not null) File.Delete(packagePath);
        }
    }

    private static async Task<BatchResponse> BatchAsync(int count, bool failed, CancellationToken token)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new MultipartContent("mixed", "batch_test") };
        for (int i = 0; i < (failed ? 1 : count); i++)
        {
            var part = new HttpResponseMessage(failed ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent);
            if (failed) part.Content = new StringContent("{\"error\":{\"code\":\"0x1\",\"message\":\"API save failed\"}}", Encoding.UTF8, "application/json");
            ((MultipartContent)response.Content).Add(new HttpMessageContent(part));
        }
        using var request = new BatchRequest(new Uri("https://example.crm.dynamics.com/api/data/v9.2/"));
        return await request.CreateResponseAsync(response, token);
    }
}
