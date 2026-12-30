#nullable enable
namespace XrmTools.Services;

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Analyzers;
using XrmTools.Environments;
using XrmTools.Helpers;
using XrmTools.Logging.Compatibility;
using XrmTools.Meta.Attributes;
using XrmTools.Meta.Model.Configuration;
using XrmTools.Resources;
using XrmTools.UI;
using XrmTools.WebApi;
using XrmTools.WebApi.Batch;
using XrmTools.WebApi.Entities;
using XrmTools.WebApi.Messages;
using XrmTools.WebApi.Methods;
using XrmTools.Xrm;
using XrmTools.Xrm.Repositories;

public interface IPluginRegistrationService
{
    event EventHandler<PluginRegistrationChangedEventArgs>? RegistrationChanged;
    public Task<PluginRegistrationResult> RegisterAsync(RegistrationInput input, IPluginRegistrationUI ui, CancellationToken cancellationToken = default);
    public Task<PluginRegistrationResult> UnregisterAsync(RegistrationInput input, IPluginRegistrationUI ui, CancellationToken cancellationToken = default);
    public Task<PluginRegistrationResult> UnregisterAsync(EntityReference target, CancellationToken cancellationToken = default);
}

public sealed class PluginRegistrationChangedEventArgs(Uri environmentUrl, Guid? packageId, Guid? assemblyId) : EventArgs
{
    public Uri EnvironmentUrl { get; } = environmentUrl;
    public Guid? PackageId { get; } = packageId;
    public Guid? AssemblyId { get; } = assemblyId;
}

[Export(typeof(IPluginRegistrationService))]
[method: ImportingConstructor]
internal sealed class PluginRegistrationService(
    IWebApiService webApi,
    IEnvironmentProvider environmentProvider,
    IDataverseConnection connection,
    IWebApiOperationContext operationContext,
    IXrmMetaDataService meta,
    IRepositoryFactory repositoryFactory,
    ILogger<PluginRegistrationService> log,
    Validation.IValidationService validator) : IPluginRegistrationService
{
    private readonly IWebApiService _webApi = webApi;
    private readonly IEnvironmentProvider _environmentProvider = environmentProvider;
    private readonly IDataverseConnection _connection = connection;
    private readonly IWebApiOperationContext _operationContext = operationContext;
    private readonly IXrmMetaDataService _meta = meta;
    private readonly IRepositoryFactory _repositoryFactory = repositoryFactory;
    private readonly ILogger<PluginRegistrationService> _log = log;
    private readonly Validation.IValidationService _validator = validator;

    public event EventHandler<PluginRegistrationChangedEventArgs>? RegistrationChanged;

    private void NotifyRegistrationChanged(Uri environmentUrl, Guid? packageId, Guid? assemblyId)
    {
        var handlers = RegistrationChanged;
        if (handlers == null) return;
        var change = new PluginRegistrationChangedEventArgs(environmentUrl, packageId, assemblyId);
        foreach (EventHandler<PluginRegistrationChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, change); }
            catch (Exception ex) { _log.LogError(ex, "Unable to notify a registration change listener."); }
        }
    }

    public async Task<PluginRegistrationResult> UnregisterAsync(RegistrationInput input, IPluginRegistrationUI ui, CancellationToken cancellationToken = default)
    {
        if (!input.IsProject)
        {
            return PluginRegistrationResult.Failure(
                "Unregistration is only supported for project (assembly). If you need to unregister a plugin, just remove the plugin from the project and register the plugin.");
        }
        PluginAssemblyConfig? model;
        try
        {
            model = await _meta.ParseProjectPluginsAsync(input.ItemFullPath, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "An error occurred while parsing registration code.");
            return PluginRegistrationResult.Failure("Plugin registration failed due to an error while parsing registration code. " + ex.Message);
        }

        if (model is null)
        {
            return PluginRegistrationResult.Failure("No plugin definition found.");
        }

        BoundOperation operation;
        try
        {
            operation = await BindActiveOperationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _log.LogWarning("Plugin unregistration requires authentication: {Message}", ex.Message);
            return PluginRegistrationResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Plugin unregistration could not resolve and bind the active environment.");
            return PluginRegistrationResult.Failure("Plugin unregistration could not connect to the active environment. " + ex.Message);
        }

        using var bindingScope = operation.Scope;
        try
        {
            var response = await _webApi.RetrieveMultipleAsync<PluginAssembly>(
                $"{PluginAssembly.Metadata.EntitySetName}?$select=name&$filter=name eq '{model.Name.Replace("'", "''")}'" +
                "&$expand=PackageId($select=pluginpackageid)", cancellationToken: cancellationToken);
            var assembly = response.Value.SingleOrDefault();
            if (assembly is null) return PluginRegistrationResult.Failure("No existing plugin assembly found to unregister.");
            return await UnregisterBoundAsync(
                assembly.Package?.Id is not null ? assembly.Package.ToReference() : assembly.ToReference(),
                operation.Environment,
                cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _log.LogWarning("Plugin unregistration lookup requires authentication: {Message}", ex.Message);
            return PluginRegistrationResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "An error occurred while querying existing registrations.");
            return PluginRegistrationResult.Failure("Plugin unregistration failed. " + ex.Message);
        }
    }

    /// <summary>Unregisters an exact server record, independently of the active project.</summary>
    public async Task<PluginRegistrationResult> UnregisterAsync(EntityReference target, CancellationToken cancellationToken = default)
    {
        var isPackage = target.SetName == PluginPackage.Metadata.EntitySetName;
        if ((!isPackage && target.SetName != PluginAssembly.Metadata.EntitySetName) || target.Id is null || target.Id == Guid.Empty)
            return PluginRegistrationResult.Failure("Select a plugin package or standalone assembly to unregister.");

        BoundOperation operation;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            operation = await BindActiveOperationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _log.LogWarning("Plugin unregistration requires authentication: {Message}", ex.Message);
            return PluginRegistrationResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Plugin unregistration could not resolve and bind the active environment.");
            return PluginRegistrationResult.Failure("Plugin unregistration could not connect to the active environment. " + ex.Message);
        }

        using var bindingScope = operation.Scope;
        return await UnregisterBoundAsync(target, operation.Environment, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginRegistrationResult> UnregisterBoundAsync(
        EntityReference target,
        DataverseEnvironment environment,
        CancellationToken cancellationToken)
    {
        var isPackage = target.SetName == PluginPackage.Metadata.EntitySetName;
        var writeAttempted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var baseUrl = environment?.BaseServiceUrl;
            if (baseUrl is null) return PluginRegistrationResult.Failure("No active environment with a valid URL found.");
            cancellationToken.ThrowIfCancellationRequested();

            // Pin every request to this environment, including the outer batch request.
            var query = $"pluginassemblies?$select=pluginassemblyid&$filter={(isPackage ? "_packageid_value" : "pluginassemblyid")} eq {target.Id}" +
                "&$expand=PackageId($select=pluginpackageid),pluginassembly_plugintype($select=plugintypeid" +
                ";$expand=plugintype_sdkmessageprocessingstep($select=sdkmessageprocessingstepid,stage),CustomAPIId($select=customapiid))";
            var assemblies = new List<PluginAssembly>();
            string? next = new Uri(baseUrl, query).AbsoluteUri;
            while (next != null)
            {
                var page = await _webApi.RetrieveMultipleAsync<PluginAssembly>(next, cancellationToken: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                assemblies.AddRange(page.Value);
                next = page.NextLink;
            }
            if (!isPackage && assemblies.Count == 0)
                return PluginRegistrationResult.Failure("The selected plugin assembly no longer exists. Refresh Dataverse Explorer.");
            if (!isPackage && assemblies.Any(assembly => assembly.Package?.Id != null))
                return PluginRegistrationResult.Failure("This assembly belongs to a plugin package. Unregister the package instead.");

            var requests = CreateUnregisterRequests(target, assemblies);
            using var batch = new BatchRequest(baseUrl)
            {
                RequestUri = new Uri(baseUrl, "$batch"),
                ChangeSets = [new(requests)]
            };
            cancellationToken.ThrowIfCancellationRequested();
            writeAttempted = true;
            var response = await _webApi.SendAsync(batch, noThrow: true, cancellationToken: cancellationToken);
            var responses = await response.ParseResponseAsync(cancellationToken);
            try
            {
                if ((int)response.StatusCode is < 200 or >= 300 || responses.Count != requests.Count)
                    return WriteFailure("Dataverse did not confirm unregistration.", writeAttempted: true, changed: false);
                foreach (var item in responses)
                {
                    if (!item.IsSuccessStatusCode)
                    {
                        var error = await item.AsServiceExceptionAsync();
                        _log.LogError(error, "Plugin unregistration failed.");
                        return WriteFailure(error.Message, writeAttempted: true, changed: false);
                    }
                }
            }
            finally
            {
                foreach (var item in responses) item.Dispose();
            }
            NotifyRegistrationChanged(baseUrl, isPackage ? target.Id : null, isPackage ? null : target.Id);
            return PluginRegistrationResult.Success(isPackage ? "Plugin package unregistered successfully." : "Plugin assembly unregistered successfully.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _log.LogWarning("Plugin unregistration stopped for an authentication requirement: {Message}", ex.Message);
            return WriteFailure("Plugin unregistration failed. " + ex.Message, writeAttempted, changed: false, ex);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Plugin unregistration failed.");
            return WriteFailure("Plugin unregistration failed. " + ex.Message, writeAttempted, changed: false, ex);
        }
    }

    internal static List<HttpRequestMessage> CreateUnregisterRequests(EntityReference target, IEnumerable<PluginAssembly> assemblies)
    {
        var requests = new List<HttpRequestMessage>();
        foreach (var assembly in assemblies)
            foreach (var plugin in assembly.PluginTypes)
                AddDeleteRequestsForPlugin(requests, plugin);
        requests.Add(new DeleteRequest(target));
        return requests;
    }
    public async Task<PluginRegistrationResult> RegisterAsync(RegistrationInput input, IPluginRegistrationUI ui, CancellationToken cancellationToken = default)
    {
        _log.LogInformation(
            "Starting plugin registration for {RegistrationTarget} '{TargetName}'.",
            input.IsProject ? "project" : "file",
            Path.GetFileName(input.ItemFullPath));

        PluginAssemblyConfig? model;
        try
        {
            _log.LogInformation("Reading plugin definitions from the {RegistrationTarget}.", input.IsProject ? "project" : "selected file");
            model = input.IsProject
                ? await _meta.ParseProjectPluginsAsync(input.ItemFullPath, cancellationToken)
                : await _meta.ParsePluginsAsync(input.ItemFullPath, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "An error occurred while parsing registrations.");
            return PluginRegistrationResult.Failure("Plugin registration failed due to an error while parsing registrations. " + ex.Message);
        }

        if (model is null)
        {
            _log.LogWarning("Plugin registration stopped because no plugin definition was found.");
            return PluginRegistrationResult.Failure("No plugin definition found.");
        }

        _log.LogInformation(
            "Found plugin assembly '{AssemblyName}' with {PluginTypeCount} plugin type(s), {StepCount} step(s), and {CustomApiCount} custom API definition(s).",
            model.Name,
            model.PluginTypes.Count,
            model.PluginTypes.Sum(pluginType => pluginType.Steps.Count),
            model.PluginTypes.Sum(pluginType => pluginType.CustomApi is not null ? 1 : 0));

        try
        {
            if (!string.IsNullOrWhiteSpace(input.NugetPackagePath))
            {
                _log.LogInformation("Loading the plugin package generated by the project build.");
                model.Package = NugetParser.LoadFromNugetFile(input.NugetPackagePath!);
            }
            else
            {
                _log.LogInformation("Loading the compiled plugin assembly.");
                model.Content = Convert.ToBase64String(File.ReadAllBytes(model.FilePath));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "An error occurred while parsing plugin package/assembly content.");
            return PluginRegistrationResult.Failure("Plugin registration failed due to an error while parsing plugin package. " + ex.Message);
        }

        _log.LogInformation("Validating the plugin registration definitions.");
        var validation = await _validator.ValidateIfValidatorAvailableAsync(model, Validation.Categories.WebApi, cancellationToken);
        if (validation != ValidationResult.Success)
        {
            _log.LogWarning("Plugin registration validation failed: {ValidationMessage}", validation?.ErrorMessage ?? "Validation failed.");
            return PluginRegistrationResult.Failure(validation?.ErrorMessage ?? "Validation failed.");
        }
        _log.LogInformation("Plugin registration validation succeeded.");

        BoundOperation operation;
        try
        {
            operation = await BindActiveOperationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _log.LogWarning("Plugin registration requires authentication: {Message}", ex.Message);
            return PluginRegistrationResult.Failure(ex.Message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Plugin registration could not resolve and bind the active environment.");
            return PluginRegistrationResult.Failure("Plugin registration could not connect to the active environment. " + ex.Message);
        }

        using var bindingScope = operation.Scope;
        var environment = operation.Environment;

        if (model.Package is not null)
        {
            try
            {
                await TryApplySolutionPrefixToPackageAsync(model, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
            {
                _log.LogWarning("Plugin package registration requires authentication: {Message}", ex.Message);
                return PluginRegistrationResult.Failure(ex.Message);
            }
        }

        var requests = new List<HttpRequestMessage>();
        PluginAssembly? existingAssembly = null;

        try
        {
            var assemblyQuery = await _webApi.RetrieveMultipleAsync<PluginAssembly>(
                ExistingAssemblyQuery(model.Name!), cancellationToken: cancellationToken);

            existingAssembly = assemblyQuery?.Value?.SingleOrDefault();
            if (existingAssembly is not null)
            {
                ValidateExistingApiShapes(model, existingAssembly);
                model.Id = existingAssembly.Id;
                _log.LogInformation("Found existing assembly '{AssemblyName}' ({AssemblyId}); registration will update it.", model.Name, existingAssembly.Id);

                // A plugin type is only genuinely "removed" when its class no longer exists in the
                // compiled assembly (i.e. it was renamed or deleted in code). Plugin types that are
                // still compiled into the assembly remain valid registrations even when they are not
                // (yet) annotated, so they must never be deleted. When the compiled plugin-type set is
                // unknown (null), we conservatively treat nothing as removed. Steps, images and custom
                // APIs are still reconciled against annotations by GenerateDeleteRequestsForCleanup.
                var removedPlugins = ComputeRemovedPluginTypes(existingAssembly.PluginTypes, model.AssemblyPluginTypeNames);
                var retainedApiOnRemovedType = removedPlugins.SelectMany(plugin => plugin.CustomApi)
                    .FirstOrDefault(existingApi => model.PluginTypes.Any(type =>
                        type.CustomApi is not null &&
                        string.Equals(type.CustomApi.UniqueName, existingApi.UniqueName, StringComparison.OrdinalIgnoreCase)));
                if (retainedApiOnRemovedType is not null)
                    throw new InvalidOperationException($"Custom API '{retainedApiOnRemovedType.UniqueName}' is still attached to a removed plugin type. Move it while retaining the old type before removing that type.");

                if (removedPlugins.Count > 0)
                {
                    _log.LogInformation("Found {RemovedPluginCount} plugin type(s) that are no longer present in the compiled assembly.", removedPlugins.Count);
                    var summaries = removedPlugins.Select(ToRemovedPluginSummary).ToArray();
                    var decision = await ui.ConfirmRemovedPluginsAsync(summaries);
                    if (decision == RemovedPluginsDecision.Cancel)
                    {
                        _log.LogWarning("Plugin registration was cancelled when removal of obsolete registrations was declined.");
                        return PluginRegistrationResult.Success("Plugin registration was cancelled.");
                    }

                    _log.LogInformation("The removal of obsolete plugin registrations was confirmed.");
                }
                else
                {
                    _log.LogInformation("No obsolete plugin registrations were found.");
                }

                requests.AddRange(GenerateDeleteRequestsForCleanup(
                    newAssembly: model,
                    existingAssembly: existingAssembly,
                    removedPlugins: removedPlugins));
                _log.LogInformation($"Generated {requests.Count} delete requests for cleanup.");
            }
            else
            {
                _log.LogInformation("No existing assembly was found; a new registration will be created.");
            }

            AssignIds(model, existingAssembly);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (AuthenticationCoordinator.IsAuthenticationFailure(ex))
            {
                _log.LogWarning("Plugin registration lookup requires authentication: {Message}", ex.Message);
                return PluginRegistrationResult.Failure(ex.Message);
            }
            _log.LogError(ex, "An error occurred while querying existing registrations.");
            return PluginRegistrationResult.Failure("Plugin registration failed due to an error while querying existing registrations. " + ex.Message);
        }

        var hasDependentSteps = HasCustomApiSteps(model);
        Dictionary<string, SdkMessage>? sdkMessages;
        BatchRequest? batch;

        try
        {
            _log.LogInformation("Connected to the active Dataverse environment.");
            ValidateCustomApiSteps(model);
            sdkMessages = await FetchSdkMessagesAsync(model, cancellationToken);
            var builder = new UpsertRequestBuilder(model, sdkMessages, existingAssembly);

            if (model.Package is null)
            {
                builder.WithAssembly();
                if (hasDependentSteps)
                    builder.WithPluginTypes();
                else
                    builder.WithPluginTypesAndStepsAndCustomApis();
                var upserts = builder.Build();

                requests.AddRange(upserts);

                batch = new BatchRequest(environment!.BaseServiceUrl!)
                {
                    RequestUri = new Uri(environment.BaseServiceUrl!, "$batch"),
                    ChangeSets = [new(requests)]
                };
            }
            else
            {
                var upserts = builder
                    .WithPackage()
                    .Build();

                requests.AddRange(upserts);

                batch = new BatchRequest(environment!.BaseServiceUrl!)
                {
                    RequestUri = new Uri(environment.BaseServiceUrl!, "$batch"),
                    ChangeSets = [new(requests)]
                };
            }

            _log.LogInformation(
                "Prepared {RequestCount} Dataverse request(s) for the initial registration batch.",
                requests.Count);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (AuthenticationCoordinator.IsAuthenticationFailure(ex))
            {
                _log.LogWarning("Plugin registration planning requires authentication: {Message}", ex.Message);
                return PluginRegistrationResult.Failure(ex.Message);
            }
            _log.LogError(ex, "An error occurred while generating plugin registration requests.");
            return PluginRegistrationResult.Failure("Plugin registration failed due to an error while generating registration requests. " + ex.Message);
        }

        var registrationChanged = false;
        var writeAttempted = false;
        try
        {
            try
            {
                _log.LogInformation("Sending the initial plugin registration batch.");
                writeAttempted = true;
                var batchResponse = await _webApi.SendAsync(batch!, noThrow: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                var responses = await batchResponse.ParseResponseAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    _log.LogInformation("Initial registration batch completed with {ResponseCount} response(s).", responses.Count);

                    foreach (var response in responses)
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            var error = await response.AsServiceExceptionAsync().ConfigureAwait(false);
                            _log.LogCritical(error.ToString());
                            return WriteFailure("Plugin registration failed during the assembly/package phase: " + error.Message, writeAttempted, registrationChanged);
                        }
                        else if (response.GetEntityReference() is EntityReference entityReference)
                        {
                            _log.LogTrace($"Registered ({entityReference.Path}).");
                        }
                    }
                    if ((int)batchResponse.StatusCode is < 200 or >= 300 || responses.Count != requests.Count)
                        return WriteFailure("Plugin registration failed during the assembly/package phase: Dataverse did not confirm every request.", writeAttempted, registrationChanged);
                    registrationChanged = responses.Count > 0 && (int)batchResponse.StatusCode is >= 200 and < 300;
                }
                finally
                {
                    foreach (var response in responses) response.Dispose();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
            {
                _log.LogWarning("Plugin registration stopped for an authentication requirement: {Message}", ex.Message);
                return WriteFailure("Plugin registration failed during the assembly/package phase: " + ex.Message, writeAttempted, registrationChanged, ex);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "An error occurred while sending the batch request.");
                return WriteFailure("Plugin registration failed during the assembly/package phase: " + ex.Message, writeAttempted, registrationChanged, ex);
            }

            if (model.Package is not null)
            {
                try
                {
                    _log.LogInformation("Preparing the follow-up registration of plugin steps and custom APIs.");
                    var assemblyQuery = await _webApi.RetrieveMultipleAsync<PluginAssembly>(
                        new Uri(environment!.BaseServiceUrl!, ExistingAssemblyQuery(model.Name!)).AbsoluteUri,
                        cancellationToken: cancellationToken);

                    var existing = assemblyQuery?.Value?.SingleOrDefault();
                    if (hasDependentSteps && (existing is null || model.PluginTypes.Any(type =>
                        !existing.PluginTypes.Any(found => found.Id is Guid id && id != Guid.Empty &&
                            string.Equals(found.TypeName, type.TypeName, StringComparison.OrdinalIgnoreCase)))))
                        throw new InvalidOperationException("Dataverse did not return all plugin types after the package upload.");
                    AssignIds(model, existing);
                    existingAssembly ??= existing;

                    if (!hasDependentSteps)
                    {
                        var upserts = new UpsertRequestBuilder(model, sdkMessages!, existingAssembly).WithStepsAndCustomApis().Build();
                        await SendRegistrationPhaseAsync(environment.BaseServiceUrl!, upserts, "steps/custom APIs", cancellationToken,
                            () => writeAttempted = true);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
                {
                    _log.LogWarning("Plugin registration after package upload requires authentication: {Message}", ex.Message);
                    return WriteFailure("Plugin registration failed after package upload: " + ex.Message, writeAttempted, registrationChanged, ex);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "An error occurred while registering steps/custom APIs after package upload.");
                    return WriteFailure("Plugin registration failed after package upload: " + ex.Message, writeAttempted, registrationChanged, ex);
                }
            }

            if (hasDependentSteps)
            {
                string phase = "custom API registration";
                try
                {
                    var apiRequests = new UpsertRequestBuilder(model, sdkMessages!, existingAssembly).WithCustomApis().Build();
                    await SendRegistrationPhaseAsync(environment.BaseServiceUrl!, apiRequests, phase, cancellationToken,
                        () => writeAttempted = true);
                    phase = "SDK message lookup";
                    await RefreshCustomApiMessagesAsync(model, sdkMessages!, environment.BaseServiceUrl!, cancellationToken);
                    phase = "step and image registration";
                    var stepRequests = new UpsertRequestBuilder(model, sdkMessages!, existingAssembly).WithSteps().Build();
                    await SendRegistrationPhaseAsync(environment.BaseServiceUrl!, stepRequests, phase, cancellationToken,
                        () => writeAttempted = true);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
                {
                    _log.LogWarning("Plugin registration stopped during {Phase} for an authentication requirement: {Message}", phase, ex.Message);
                    return WriteFailure($"Plugin registration failed during {phase}: {ex.Message}", writeAttempted, registrationChanged, ex);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Plugin registration failed during {Phase}.", phase);
                    return WriteFailure($"Plugin registration failed during {phase}: {ex.Message}", writeAttempted, registrationChanged, ex);
                }
            }

            _log.LogInformation("Plugin assembly '{AssemblyName}' registered successfully.", model.Name);
            return PluginRegistrationResult.Success();
        }
        finally
        {
            // A package upload can commit even when its subsequent steps/API batch fails.
            if (registrationChanged)
                NotifyRegistrationChanged(environment!.BaseServiceUrl!, model.Package?.Id ?? existingAssembly?.Package?.Id, model.Id);
        }
    }

    private static string ExistingAssemblyQuery(string name) =>
        $"{PluginAssembly.Metadata.EntitySetName}?$select=pluginassemblyid,name" +
        $"&$filter=name eq '{EscapeODataString(name)}'" +
        "&$expand=PackageId($select=pluginpackageid,name),pluginassembly_plugintype($select=plugintypeid,name,typename" +
        ";$expand=plugintype_sdkmessageprocessingstep($select=sdkmessageprocessingstepid,name,stage" +
        ";$expand=sdkmessageprocessingstepid_sdkmessageprocessingstepimage($select=sdkmessageprocessingstepimageid,name))," +
        "CustomAPIId($select=customapiid,uniquename,allowedcustomprocessingsteptype,bindingtype,boundentitylogicalname,isfunction;" +
        "$expand=CustomAPIRequestParameters($select=customapirequestparameterid,uniquename,type,isoptional,logicalentityname)," +
        "CustomAPIResponseProperties($select=customapiresponsepropertyid,uniquename,type,logicalentityname)))";

    private static void ValidateExistingApiShapes(PluginAssemblyConfig model, PluginAssembly existing)
    {
        var existingApis = existing.PluginTypes.SelectMany(type => type.CustomApi).ToArray();
        foreach (var api in model.PluginTypes.Select(type => type.CustomApi).Where(api => api is not null))
        {
            var previous = existingApis.FirstOrDefault(item =>
                string.Equals(item.UniqueName, api!.UniqueName, StringComparison.OrdinalIgnoreCase));
            if (previous is null) continue;
            foreach (var step in model.PluginTypes.SelectMany(type => type.Steps)
                .Where(step => step.Stage != Stages.MainOperation &&
                    string.Equals(step.MessageName, previous.UniqueName, StringComparison.OrdinalIgnoreCase)))
                ValidateApiStep(previous, step);
            if (previous.StepType != api!.StepType || previous.BindingType != api.BindingType ||
                previous.IsFunction != api.IsFunction || !SameLogicalName(previous.BoundEntityLogicalName, api.BoundEntityLogicalName))
                throw new InvalidOperationException($"Custom API '{api.UniqueName}' changes an immutable setting (processing step type, binding, bound entity, or function).");
            foreach (var parameter in api.RequestParameters)
            {
                var saved = previous.RequestParameters.FirstOrDefault(item => string.Equals(item.UniqueName, parameter.UniqueName, StringComparison.OrdinalIgnoreCase));
                if (saved is not null && (saved.Type != parameter.Type || saved.IsOptional != parameter.IsOptional ||
                    !SameLogicalName(saved.LogicalEntityName, parameter.LogicalEntityName)))
                    throw new InvalidOperationException($"Custom API '{api.UniqueName}' request parameter '{parameter.UniqueName}' changes an immutable setting.");
            }
            foreach (var property in api.ResponseProperties)
            {
                var saved = previous.ResponseProperties.FirstOrDefault(item => string.Equals(item.UniqueName, property.UniqueName, StringComparison.OrdinalIgnoreCase));
                if (saved is not null && (saved.Type != property.Type || !SameLogicalName(saved.LogicalEntityName, property.LogicalEntityName)))
                    throw new InvalidOperationException($"Custom API '{api.UniqueName}' response property '{property.UniqueName}' changes an immutable setting.");
            }
        }
    }

    private static bool SameLogicalName(string? left, string? right) =>
        string.Equals(string.IsNullOrWhiteSpace(left) ? null : left, string.IsNullOrWhiteSpace(right) ? null : right, StringComparison.OrdinalIgnoreCase);

    private static bool HasCustomApiSteps(PluginAssemblyConfig model)
    {
        var names = new HashSet<string>(model.PluginTypes.Select(type => type.CustomApi?.UniqueName)
            .Where(name => !string.IsNullOrWhiteSpace(name))!, StringComparer.OrdinalIgnoreCase);
        return model.PluginTypes.SelectMany(type => type.Steps).Any(step =>
            step.Stage != Stages.MainOperation && step.MessageName is not null && names.Contains(step.MessageName));
    }

    private static void ValidateCustomApiSteps(PluginAssemblyConfig model)
    {
        var apis = model.PluginTypes.Where(type => type.CustomApi?.UniqueName is not null)
            .ToDictionary(type => type.CustomApi!.UniqueName!, type => type.CustomApi!, StringComparer.OrdinalIgnoreCase);
        foreach (var type in model.PluginTypes)
        foreach (var step in type.Steps)
        {
            if (step.MessageName is null || !apis.TryGetValue(step.MessageName, out var api))
                continue;
            if (step.Stage == Stages.MainOperation)
            {
                if (!ReferenceEquals(type.CustomApi, api))
                    throw new InvalidOperationException($"Custom API '{api.UniqueName}' must use its main-operation plugin type, not a separate main-operation step '{step.Name}'.");
                continue;
            }
            ValidateApiStep(api, step);
        }
    }

    private static void ValidateApiStep(CustomApi api, PluginStepConfig step)
    {
        if (api.StepType == CustomApi.ProcessingStepTypes.None ||
            api.StepType == CustomApi.ProcessingStepTypes.AsyncOnly && step.Mode != ExecutionMode.Asynchronous)
            throw new InvalidOperationException($"Custom API '{api.UniqueName}' allows '{api.StepType}' processing steps; step '{step.Name}' requests '{step.Mode ?? ExecutionMode.Synchronous}'.");
    }

    private async Task RefreshCustomApiMessagesAsync(PluginAssemblyConfig model, Dictionary<string, SdkMessage> messages,
        Uri baseUrl, CancellationToken cancellationToken)
    {
        var apis = model.PluginTypes.Where(type => !string.IsNullOrWhiteSpace(type.CustomApi?.UniqueName))
            .ToDictionary(type => type.CustomApi!.UniqueName!, type => type.CustomApi!, StringComparer.OrdinalIgnoreCase);
        var dependentNames = model.PluginTypes.SelectMany(type => type.Steps)
            .Where(step => step.Stage != Stages.MainOperation && step.MessageName is not null && apis.ContainsKey(step.MessageName))
            .Select(step => step.MessageName!).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in dependentNames)
        {
            var api = apis[name];
            if (api.Id is not Guid apiId || apiId == Guid.Empty)
                throw new InvalidOperationException($"Custom API '{name}' has no record ID.");
            var query = "customapis?$select=customapiid,uniquename" +
                $"&$filter=customapiid eq {apiId}" +
                "&$expand=SdkMessageId($select=sdkmessageid,name;" +
                "$expand=sdkmessageid_sdkmessagefilter($select=sdkmessagefilterid,primaryobjecttypecode;$filter=iscustomprocessingstepallowed eq true))";
            using var request = new RetrieveMultipleRequest<CustomApiMessageLookup>(new Uri(baseUrl, query).AbsoluteUri);
            request.Headers.TryAddWithoutValidation("If-None-Match", "null");
            var response = await _webApi.SendAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            var records = response.Value.ToArray();
            var message = records.Length == 1 ? records[0].Message : null;
            if (message?.Id is not Guid id || id == Guid.Empty ||
                !string.Equals(message.Name, name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The SDK message for custom API '{name}' is unavailable or does not match the saved API.");
            if (api.BindingType != CustomApi.BindingTypes.Global)
            {
                foreach (var step in model.PluginTypes.SelectMany(type => type.Steps)
                    .Where(step => step.Stage != Stages.MainOperation &&
                        string.Equals(step.MessageName, name, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(step.PrimaryEntityName)))
                    if (!message.Filters.Any(filter => filter.Id is Guid filterId && filterId != Guid.Empty &&
                        string.Equals(filter.PrimaryObjectTypeCode, step.PrimaryEntityName, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"No SDK message filter for entity '{step.PrimaryEntityName}' is available for step '{step.Name}' on custom API '{name}'.");
            }
            messages[name] = message;
        }
    }

    internal sealed class CustomApiMessageLookup
    {
        [JsonPropertyName("SdkMessageId")]
        [Newtonsoft.Json.JsonProperty("SdkMessageId")]
        public SdkMessage? Message { get; set; }
    }

    private async Task SendRegistrationPhaseAsync(Uri baseUrl, List<HttpRequestMessage> requests, string phase,
        CancellationToken cancellationToken, Action onSend)
    {
        if (requests.Count == 0) return;
        using var batch = new BatchRequest(baseUrl)
        {
            RequestUri = new Uri(baseUrl, "$batch"),
            ChangeSets = [new(requests)]
        };
        onSend();
        var result = await _webApi.SendAsync(batch, noThrow: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var parts = await result.ParseResponseAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var part in parts)
                if (!part.IsSuccessStatusCode)
                    throw await part.AsServiceExceptionAsync().ConfigureAwait(false);
            if ((int)result.StatusCode is < 200 or >= 300 || parts.Count != requests.Count)
                throw new InvalidOperationException($"Dataverse did not confirm every request in the {phase} batch.");
        }
        finally
        {
            foreach (var part in parts) part.Dispose();
        }
    }

    private async Task<Dictionary<string, SdkMessage>> FetchSdkMessagesAsync(PluginAssemblyConfig config, CancellationToken cancellationToken)
    {
        var stepEntities = config.PluginTypes
            .SelectMany(p => p.Steps.Select(s => s.PrimaryEntityName)
            .Where(s => !string.IsNullOrEmpty(s)))
            .Distinct()
            .Union(["none"])
            .ToArray();

        if (stepEntities == null || stepEntities.Length == 0)
            return new Dictionary<string, SdkMessage>(StringComparer.OrdinalIgnoreCase);

        _log.LogTrace($"Fetching SDK Messages for entities: {string.Join(", ", stepEntities)}");

        using var messageRepo = _repositoryFactory.CreateRepository<ISdkMessageRepository>();
        var messages = await messageRepo.GetForEntitiesAsync(stepEntities!, cancellationToken).ConfigureAwait(false);

        return messages.ToDictionary(m => m.Name, m => m, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<BoundOperation> BindActiveOperationAsync(CancellationToken cancellationToken)
    {
        var environment = await _environmentProvider.GetActiveEnvironmentAsync(false).ConfigureAwait(false);
        if (environment is null || !environment.IsValid)
            throw new InvalidOperationException("No active Dataverse environment is selected, or it has no valid URL.");
        var binding = await _connection.PrepareAsync(environment, allowInteraction: true, cancellationToken).ConfigureAwait(false);
        return new(environment, _operationContext.Bind(environment, binding));
    }

    private async Task TryApplySolutionPrefixToPackageAsync(PluginAssemblyConfig config, CancellationToken cancellationToken)
    {
        var package = config.Package;
        var solutionUniqueName = config.Solution?.UniqueName;

        if (package is null || string.IsNullOrWhiteSpace(package.Name) || string.IsNullOrWhiteSpace(solutionUniqueName))
        {
            return;
        }

        try
        {
            var packagePrefix = await GetSolutionPackagePrefixAsync(solutionUniqueName, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(packagePrefix))
            {
                _log.LogTrace("No publisher customization prefix found for solution '{SolutionUniqueName}'.", solutionUniqueName);
                return;
            }

            var originalPackageName = package.Name;
            package.Name = NugetParser.EnsurePackagePrefix(package.Name, packagePrefix);

            if (!string.Equals(originalPackageName, package.Name, StringComparison.Ordinal))
            {
                _log.LogInformation(
                    "Auto-detected publisher prefix '{PackagePrefix}' for solution '{SolutionUniqueName}' and updated plugin package name from '{OriginalPackageName}' to '{UpdatedPackageName}'.",
                    packagePrefix,
                    solutionUniqueName,
                    originalPackageName,
                    package.Name);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not auto-detect the plugin package prefix for solution '{SolutionUniqueName}': {Message}",
                solutionUniqueName, ex.Message);
        }
    }

    private async Task<string?> GetSolutionPackagePrefixAsync(string solutionUniqueName, CancellationToken cancellationToken)
    {
        var solutionQuery = await _webApi.RetrieveMultipleAsync<Solution>(
            $"{Solution.Metadata.EntitySetName}?$select=solutionid,uniquename" +
            $"&$filter=uniquename eq '{EscapeODataString(solutionUniqueName)}'" +
            "&$expand=publisherid($select=customizationprefix)",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return solutionQuery?.Value?.SingleOrDefault()?.Publisher?.CustomizationPrefix;
    }

    private static string EscapeODataString(string value) => value.Replace("'", "''");

    private static PluginRegistrationResult WriteFailure(
        string message,
        bool writeAttempted,
        bool changed,
        Exception? error = null)
    {
        var mayHaveAppliedChanges = changed ||
            AuthenticationGesture.Current?.WritesStarted == true ||
            writeAttempted && AuthenticationCoordinator.FindBackendError(error)?.Outcome != "notDispatched";
        return PluginRegistrationResult.Failure(mayHaveAppliedChanges
            ? message + " " + Strings.Auth_PartialOutcome
            : message);
    }

    private sealed record BoundOperation(DataverseEnvironment Environment, IDisposable Scope);

    private void AssignIds(PluginAssemblyConfig pluginAssembly, PluginAssembly? existingPluginAssembly)
    {
        pluginAssembly.Id = existingPluginAssembly?.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.PluginAssembly, pluginAssembly.Name!);
        if (pluginAssembly.Package is not null)
        {
            pluginAssembly.Package.Id = existingPluginAssembly?.Package?.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.PluginPackage, pluginAssembly.Package.Name!);
        }
        foreach (var pluginType in pluginAssembly.PluginTypes)
        {
            var existingPluginType = existingPluginAssembly?.PluginTypes.FirstOrDefault(p => string.Equals(p.TypeName, pluginType.TypeName, StringComparison.OrdinalIgnoreCase));
            pluginType.Id = existingPluginType?.Id ?? pluginType.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.PluginType, pluginType.TypeName!);
            foreach (var step in pluginType.Steps)
            {
                var existingStep = existingPluginType?.Steps.FirstOrDefault(s => s.Name == step.Name);
                step.Id = existingStep?.Id ?? step.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.Step, pluginType.TypeName + step.Name!);
                foreach (var image in step.Images)
                {
                    var existingImage = existingStep?.Images.FirstOrDefault(i => i.Name == image.Name);
                    image.Id = existingImage?.Id ?? image.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.Image, pluginType.TypeName + step.Name! + image.Name);
                }
            }
            if (pluginType.CustomApi is CustomApi customApi)
            {
                var existingCustomApi = existingPluginAssembly?.PluginTypes.SelectMany(type => type.CustomApi)
                    .FirstOrDefault(c => string.Equals(c.UniqueName, customApi.UniqueName, StringComparison.OrdinalIgnoreCase));
                customApi.Id = existingCustomApi?.Id ?? customApi.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.CustomApi, customApi.UniqueName!);
                foreach (var parameter in customApi.RequestParameters)
                {
                    var existingParameter = existingCustomApi?.RequestParameters.FirstOrDefault(p => string.Equals(p.UniqueName, parameter.UniqueName, StringComparison.OrdinalIgnoreCase));
                    parameter.Id = existingParameter?.Id ?? parameter.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.CustomApiRequestParameter, customApi.UniqueName + parameter.UniqueName!);
                }
                foreach (var parameter in customApi.ResponseProperties)
                {
                    var existingParameter = existingCustomApi?.ResponseProperties.FirstOrDefault(p => string.Equals(p.UniqueName, parameter.UniqueName, StringComparison.OrdinalIgnoreCase));
                    parameter.Id = existingParameter?.Id ?? parameter.Id ?? GuidFactory.DeterministicGuid(GuidFactory.Namespace.CustomApiResponseProperty, customApi.UniqueName + parameter.UniqueName!);
                }
            }
        }
    }

    private ICollection<HttpRequestMessage> GenerateDeleteRequestsForCleanup(
        PluginAssemblyConfig newAssembly, PluginAssembly existingAssembly, IReadOnlyList<PluginType> removedPlugins)
    {
        var deleteRequests = new List<HttpRequestMessage>();

        foreach (var existingPlugin in existingAssembly.PluginTypes)
        {
            if (string.IsNullOrEmpty(existingPlugin.Name)) continue;

            if (newAssembly.PluginTypes.FirstOrDefault(p => string.Equals(p.TypeName, existingPlugin.TypeName, StringComparison.OrdinalIgnoreCase)) is PluginTypeConfig configured)
            {
                foreach (var step in existingPlugin.Steps)
                {
                    var configuredStep = configured.Steps.FirstOrDefault(s => string.Equals(s.Name, step.Name, StringComparison.Ordinal));
                    if (step.Stage != Stages.MainOperation && configuredStep is null)
                        deleteRequests.Add(new DeleteRequest(step.ToReference()));
                    else if (configuredStep is not null)
                        foreach (var image in step.Images)
                            if (!configuredStep.Images.Any(i => string.Equals(i.Name, image.Name, StringComparison.Ordinal)) && image.Id.HasValue)
                                deleteRequests.Add(new DeleteRequest(image.ToReference()));
                }

                if (existingPlugin.CustomApi != null)
                {
                    foreach (var customApi in existingPlugin.CustomApi)
                    {
                        var configuredApi = newAssembly.PluginTypes.Select(type => type.CustomApi).FirstOrDefault(api =>
                            api is not null && string.Equals(api.UniqueName, customApi.UniqueName, StringComparison.OrdinalIgnoreCase));
                        if (configuredApi is null)
                            deleteRequests.Add(new DeleteRequest(customApi.ToReference()));
                        else
                        {
                            foreach (var parameter in customApi.RequestParameters)
                                if (!(customApi.BindingType != CustomApi.BindingTypes.Global &&
                                      string.Equals(parameter.UniqueName, "Target", StringComparison.OrdinalIgnoreCase)) &&
                                    !configuredApi.RequestParameters.Any(p => string.Equals(p.UniqueName, parameter.UniqueName, StringComparison.OrdinalIgnoreCase)) && parameter.Id.HasValue)
                                    deleteRequests.Add(new DeleteRequest(parameter.ToReference()));
                            foreach (var property in customApi.ResponseProperties)
                                if (!configuredApi.ResponseProperties.Any(p => string.Equals(p.UniqueName, property.UniqueName, StringComparison.OrdinalIgnoreCase)) && property.Id.HasValue)
                                    deleteRequests.Add(new DeleteRequest(property.ToReference()));
                        }
                    }
                }
            }
            else if (removedPlugins.Contains(existingPlugin))
            {
                AddDeleteRequestsForPlugin(deleteRequests, existingPlugin);
            }
        }

        return deleteRequests;
    }

    private static RemovedPluginSummary ToRemovedPluginSummary(PluginType plugin)
        => new(
            plugin.TypeName ?? plugin.Name ?? string.Empty,
            plugin.Steps?.Count ?? 0,
            plugin.CustomApi is { Count: > 0 });

    /// <summary>
    /// Determines which existing Dataverse plugin types have genuinely been removed from the compiled
    /// assembly (renamed or deleted in code) and are therefore eligible for deletion. A plugin type is
    /// considered removed only when its <c>TypeName</c> is absent from <paramref name="assemblyPluginTypeNames"/>.
    /// When <paramref name="assemblyPluginTypeNames"/> is <see langword="null"/> (the compiled plugin-type
    /// set could not be determined), nothing is treated as removed so that valid registrations are never
    /// deleted.
    /// </summary>
    internal static IReadOnlyList<PluginType> ComputeRemovedPluginTypes(
        IEnumerable<PluginType> existingPluginTypes, ISet<string>? assemblyPluginTypeNames)
    {
        if (assemblyPluginTypeNames is null)
        {
            return [];
        }

        return existingPluginTypes
            .Where(existing =>
                !string.IsNullOrEmpty(existing.Name) &&
                !string.IsNullOrEmpty(existing.TypeName) &&
                !assemblyPluginTypeNames.Contains(existing.TypeName!))
            .ToArray();
    }

    private static void AddDeleteRequestsForPlugin(List<HttpRequestMessage> requests, PluginType existingPlugin)
    {
        foreach (var step in existingPlugin.Steps)
        {
            if (step.Stage != Stages.MainOperation && step.Id.HasValue)
            {
                requests.Add(new DeleteRequest(SdkMessageProcessingStep.CreateReference(step.Id!.Value)));
            }
        }

        if (existingPlugin.CustomApi is not null)
        {
            foreach (var customApi in existingPlugin.CustomApi)
            {
                if (customApi.Id.HasValue)
                {
                    requests.Add(new DeleteRequest(CustomApi.CreateReference(customApi.Id!.Value)));
                }
            }
        }

        if (existingPlugin.Id.HasValue)
        {
            requests.Add(new DeleteRequest(PluginType.CreateReference(existingPlugin.Id!.Value)));
        }
    }
}
#nullable restore
