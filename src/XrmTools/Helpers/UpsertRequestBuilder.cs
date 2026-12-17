#nullable enable
namespace XrmTools.Helpers;
using System.Collections.Generic;
using System.Net.Http;
using XrmTools.WebApi.Messages;
using XrmTools.WebApi;
using Newtonsoft.Json.Linq;
using System.Linq;
using XrmTools.WebApi.Entities;
using XrmTools.Meta.Attributes;
using XrmTools.Meta.Model.Configuration;
using XrmTools.Model.Configuration;
using System;

//TODO: Make this class IDisposable and dispose requests.
internal class UpsertRequestBuilder(
    PluginAssemblyConfig config,
    //string base64Assembly,
    Dictionary<string, SdkMessage> sdkMessages,
    PluginAssembly? existingAssembly = null)
{
    private readonly PluginAssemblyConfig _config = config;
    //private readonly string _base64Assembly = base64Assembly;
    private readonly Dictionary<string, SdkMessage> _sdkMessages = sdkMessages;
    private readonly HashSet<Guid> _existingApiIds = existingAssembly?.PluginTypes.SelectMany(type => type.CustomApi)
        .Where(api => api.Id.HasValue).Select(api => api.Id!.Value).ToHashSet() ?? [];
    private readonly HashSet<Guid> _existingParameterIds = existingAssembly?.PluginTypes.SelectMany(type => type.CustomApi)
        .SelectMany(api => api.RequestParameters).Where(parameter => parameter.Id.HasValue)
        .Select(parameter => parameter.Id!.Value).ToHashSet() ?? [];
    private readonly HashSet<Guid> _existingPropertyIds = existingAssembly?.PluginTypes.SelectMany(type => type.CustomApi)
        .SelectMany(api => api.ResponseProperties).Where(property => property.Id.HasValue)
        .Select(property => property.Id!.Value).ToHashSet() ?? [];
    private readonly List<HttpRequestMessage> _requests = [];

    public UpsertRequestBuilder WithPackage()
    {
        var package = _config.Package ?? throw new InvalidOperationException("Package configuration is null.");
        _requests.Add(new UpsertRequest(
            package.ToReference(),
            new JObject
            {
                ["name"] = package.Name,
                ["version"] = package.Version,
                ["content"] = package.Content
            },
            solutionUniqueName: _config.Solution?.UniqueName));
        return this;
    }

    public UpsertRequestBuilder WithAssembly()
    {
        _requests.Add(new UpsertRequest(
            new EntityReference(PluginAssemblyConfig.Metadata.EntitySetName, _config.Id),
            new JObject
            {
                ["name"] = _config.Name,
                ["version"] = _config.Version,
                ["isolationmode"] = (int?)_config.IsolationMode,
                ["publickeytoken"] = _config.PublicKeyToken,
                ["sourcetype"] = (int?)_config.SourceType,
                ["content"] = _config.Content,
                ["PackageId@odata.bind"] = _config.Package?.ToReference().Path,
            },
            solutionUniqueName: _config.Solution?.UniqueName));

        return this;
    }

    public UpsertRequestBuilder WithPluginTypesAndStepsAndCustomApis()
    {
        return WithPluginTypes().WithSteps().WithCustomApis();
    }

    public UpsertRequestBuilder WithStepsAndCustomApis()
        => WithSteps().WithCustomApis();

    public UpsertRequestBuilder WithPluginTypes()
    {
        foreach (var pluginType in _config.PluginTypes)
            _requests.Add(UpsertPluginTypeRequestFor(pluginType));
        return this;
    }

    public UpsertRequestBuilder WithSteps()
    {
        foreach (var pluginType in _config.PluginTypes)
        {
            foreach (var step in pluginType.Steps)
            {
                if (step.Stage == Stages.MainOperation &&
                    string.Equals(pluginType.CustomApi?.UniqueName, step.MessageName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!string.IsNullOrEmpty(step.MessageName) &&
                    _sdkMessages.TryGetValue(step.MessageName!, out var message))
                {
                    step.Message = message;
                }
                if (step.Message?.Id is not Guid messageId || messageId == Guid.Empty)
                    throw new InvalidOperationException($"No SDK message found for step '{step.Name}' with message '{step.MessageName}'.");

                _requests.Add(UpsertPluginStepRequestFor(step, pluginType));

                foreach (var image in step.Images)
                {
                    _requests.Add(UpsertPluginImageRequestFor(step, image));
                }
            }
        }
        return this;
    }

    public UpsertRequestBuilder WithCustomApis()
    {
        foreach (var pluginType in _config.PluginTypes)
        {
            if (pluginType.CustomApi != null)
            {
                _requests.Add(UpsertCustomApiFor(pluginType, pluginType.CustomApi));

                foreach (var parameter in pluginType.CustomApi.RequestParameters)
                {
                    _requests.Add(UpsertRequestParameter(pluginType.CustomApi, parameter));
                }
                foreach (var parameter in pluginType.CustomApi.ResponseProperties)
                {
                    _requests.Add(UpsertResponseParameter(pluginType.CustomApi, parameter));
                }
            }
        }

        return this;
    }

    public List<HttpRequestMessage> Build() => _requests;

    private HttpRequestMessage UpsertPluginTypeRequestFor(PluginTypeConfig pluginType)
    {
        return new UpsertRequest(new EntityReference(PluginTypeConfig.Metadata.EntitySetName, pluginType.Id),
            new JObject
            {
                ["name"] = pluginType.Name,
                ["friendlyname"] = pluginType.FriendlyName,
                ["description"] = pluginType.Description,
                ["typename"] = pluginType.TypeName,
                ["pluginassemblyid@odata.bind"] = $"{PluginAssemblyConfig.Metadata.EntitySetName}({_config.Id})"
            },
            solutionUniqueName: _config.Solution?.UniqueName);
    }

    private HttpRequestMessage UpsertPluginStepRequestFor(
        PluginStepConfig pluginStepConfig, PluginTypeConfig parentPlugin)
    {
        var pluginStep = new JObject
        {
            ["name"] = pluginStepConfig.Name,
            ["asyncautodelete"] = pluginStepConfig.AsyncAutoDelete,
            ["description"] = pluginStepConfig.Description,
            ["filteringattributes"] = pluginStepConfig.FilteringAttributes,
            ["mode"] = (int?)pluginStepConfig.Mode,
            ["rank"] = pluginStepConfig.Rank ?? 0,
            ["stage"] = (int?)pluginStepConfig.Stage,
            ["supporteddeployment"] = (int)(pluginStepConfig.SupportedDeployment ?? SupportedDeployments.Server),
            ["plugintypeid@odata.bind"] = $"plugintypes({parentPlugin.Id})"
            //["plugintypeid@odata.bind"] = $"${parentPluginContentId}"
        };
        if (pluginStepConfig.Message is SdkMessage message)
        {
            pluginStep["sdkmessageid@odata.bind"] = $"sdkmessages({message.Id})";
            if (!string.IsNullOrEmpty(pluginStepConfig.PrimaryEntityName) &&
                message.Filters.FirstOrDefault(f => string.Equals(f.PrimaryObjectTypeCode, pluginStepConfig.PrimaryEntityName, StringComparison.OrdinalIgnoreCase)) is SdkMessageFilter filter)
            {
                pluginStep["sdkmessagefilterid@odata.bind"] = $"sdkmessagefilters({filter.Id})";
            }
        }
        return new UpsertRequest(new EntityReference(
            PluginStepConfig.Metadata.EntitySetName, pluginStepConfig.Id),
        //return new CreateRequest(pluginStepConfig.GetEntitySetName(),
            pluginStep,
            solutionUniqueName: _config.Solution?.UniqueName);
    }

    private HttpRequestMessage UpsertPluginImageRequestFor(PluginStepConfig parentStep, PluginStepImageConfig pluginImage)
        => new UpsertRequest(new EntityReference(
            PluginStepImageConfig.Metadata.EntitySetName,
            pluginImage.Id),
        new JObject
        {
            ["name"] = pluginImage.Name,
            ["attributes"] = pluginImage.Attributes,
            ["entityalias"] = pluginImage.EntityAlias,
            ["messagepropertyname"] = !string.IsNullOrWhiteSpace(pluginImage.MessagePropertyName)
                ? pluginImage.MessagePropertyName : parentStep.Message?.MessagePropertyNames.FirstOrDefault()?.Name,
            ["imagetype"] = (int?)pluginImage.ImageType,
            ["sdkmessageprocessingstepid@odata.bind"] = $"sdkmessageprocessingsteps({parentStep.Id})"
            //["sdkmessageprocessingstepid@odata.bind"] = $"${parentStepContentId}"
        },
        solutionUniqueName: _config.Solution?.UniqueName);

    public HttpRequestMessage UpsertCustomApiFor(PluginTypeConfig parentPlugin, CustomApi customApi)
    {
        bool exists = customApi.Id is Guid id && _existingApiIds.Contains(id);
        var record = new JObject
        {
            ["name"] = customApi.Name,
            ["displayname"] = customApi.DisplayName,
            ["description"] = customApi.Description,
            ["executeprivilegename"] = customApi.ExecutePrivilegeName,
            ["isprivate"] = customApi.IsPrivate,
            ["PluginTypeId@odata.bind"] = PluginType.CreateReference(parentPlugin.Id!.Value).Path
        };
        if (!exists)
        {
            record["uniquename"] = customApi.UniqueName;
            record["isfunction"] = customApi.IsFunction;
            record["bindingtype"] = (int?)customApi.BindingType;
            record["boundentitylogicalname"] = customApi.BoundEntityLogicalName;
            record["allowedcustomprocessingsteptype"] = (int?)customApi.StepType;
        }
        return new UpsertRequest(customApi.ToReference(), record,
            exists ? UpsertBehavior.PreventCreate : UpsertBehavior.CreateOrUpdate, _config.Solution?.UniqueName);
    }

    public  HttpRequestMessage UpsertRequestParameter(CustomApi customApi, CustomApiRequestParameter parameter)
    {
        bool exists = parameter.Id is Guid id && _existingParameterIds.Contains(id);
        var record = new JObject
        {
            ["name"] = parameter.Name,
            ["displayname"] = parameter.DisplayName,
        };
        if (!exists)
        {
            record["uniquename"] = parameter.UniqueName;
            record["type"] = (int?)parameter.Type;
            record["isoptional"] = parameter.IsOptional;
            record["CustomAPIId@odata.bind"] = customApi.ToReference().Path;
            if (parameter.LogicalEntityName is not null) record["logicalentityname"] = parameter.LogicalEntityName;
        }
        if (parameter.Description is not null) record["description"] = parameter.Description;
        return new UpsertRequest(parameter.ToReference(), record,
            exists ? UpsertBehavior.PreventCreate : UpsertBehavior.CreateOrUpdate, _config.Solution?.UniqueName);
    }

    public HttpRequestMessage UpsertResponseParameter(CustomApi customApi, CustomApiResponseProperty parameter)
    {
        bool exists = parameter.Id is Guid id && _existingPropertyIds.Contains(id);
        var record = new JObject
        {
            ["name"] = parameter.Name,
            ["displayname"] = parameter.DisplayName,
        };
        if (!exists)
        {
            record["uniquename"] = parameter.UniqueName;
            record["type"] = (int?)parameter.Type;
            record["CustomAPIId@odata.bind"] = customApi.ToReference().Path;
            if (parameter.LogicalEntityName is not null) record["logicalentityname"] = parameter.LogicalEntityName;
        }
        if (parameter.Description is not null) record["description"] = parameter.Description;
        return new UpsertRequest(parameter.ToReference(), record,
            exists ? UpsertBehavior.PreventCreate : UpsertBehavior.CreateOrUpdate, _config.Solution?.UniqueName);
    }
}
#nullable restore