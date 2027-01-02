namespace XrmTools.CodeGeneration;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp;
using Scriban;
using Scriban.Runtime;
using Scriban.Syntax;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed record PluginRenderOptions(string DefaultNamespace, string InputFileName, string CodegenAttribute = "");

public sealed record PluginGenerationModel(ImmutableArray<PluginGenerationType> PluginTypes);
public sealed record PluginGenerationSource(
    string InputPath, string OutputPath, EntityTemplate Template, PluginRenderOptions Options);
public sealed record PluginGenerationArtifact(string Path, string Content);
public sealed record PluginGenerationProjectResult(
    EntityGenerationProjectResult Entities,
    ImmutableArray<PluginGenerationArtifact> Plugins,
    GenerationDeclarationSnapshot Declarations);

public sealed record PluginGenerationType(
    string? Namespace,
    string TypeName,
    bool IsNullableEnabled,
    ImmutableArray<GenerationBaseTypeMethod> BaseTypeMethods,
    ImmutableArray<PluginGenerationStep> Steps,
    PluginGenerationDependencyGraph DependencyGraph,
    PluginGenerationCustomApi? CustomApi = null);

public sealed record PluginGenerationStep(
    string MessageName,
    string StageName,
    string ModeName,
    string? PrimaryEntityName,
    PluginGenerationEntity? PrimaryEntityDefinition,
    PluginGenerationMessage Message,
    ImmutableArray<PluginGenerationImage> Images);

public sealed record PluginGenerationMessage(ImmutableArray<PluginGenerationMessagePair> Pairs);
public sealed record PluginGenerationMessagePair(ImmutableArray<PluginGenerationRequest> Request);
public sealed record PluginGenerationRequest(ImmutableArray<PluginGenerationField> Fields);
public sealed record PluginGenerationField(string Name, string? Parser, string? ClrParser, bool Optional);

public sealed record PluginGenerationImage(
    string ImageType,
    string Name,
    string EntityAlias,
    string? Attributes,
    PluginGenerationEntity MessagePropertyDefinition);

public sealed record PluginGenerationEntity(
    string? LogicalName,
    string SchemaName,
    string? LogicalCollectionName,
    string? EntitySetName,
    string? PrimaryNameAtribute,
    string? PrimaryIdAttribute,
    DataverseLabelMetadata? DisplayName,
    ImmutableArray<EntityGenerationAttribute> Attributes);

public sealed record PluginGenerationDependencyGraph(
    ImmutableArray<PluginGenerationDependency> Dependencies,
    ImmutableArray<PluginGenerationDependencyService> FrameworkServices = default,
    ImmutableArray<PluginGenerationDependencyConstruction> Constructions = default,
    ImmutableArray<PluginGenerationDependencyRegistration> Registrations = default,
    ImmutableArray<PluginGenerationDependencyProviderCapture> ProviderCaptures = default);

public sealed record PluginGenerationDependencyService(string TypeName);
public sealed record PluginGenerationDependencyProviderCapture(string VariableName, string PropertyName);

public sealed record PluginGenerationDependencyConstruction(
    string VariableName,
    string TypeName,
    ImmutableArray<string> ConstructorArguments,
    ImmutableArray<string> PropertyAssignments,
    bool IsDisposable);

public sealed record PluginGenerationDependencyRegistration(
    string TypeName,
    string? Name,
    string ValueExpression);

public sealed record PluginGenerationDependency(
    string FullTypeName,
    string ResolvedFullTypeName,
    string ResolvedShortTypeName,
    string? MemberName,
    string? ProvidedByName,
    string? ProvidedByProperty,
    bool IsProperty,
    bool IsServiceProvider,
    bool IsConfigurationValue,
    bool IsLocalVariableNeeded,
    bool IsLocalVariableDeclaration,
    bool IsDisposable,
    ImmutableArray<PluginGenerationDependency> Dependencies)
{
    public string? PropertyName => MemberName;
}

public sealed record PluginGenerationCustomApi(
    string UniqueName,
    string? Name,
    string? DisplayName,
    string? Description,
    string? BoundEntityLogicalName,
    bool IsFunction,
    bool IsPrivate,
    string? BindingType,
    string? StepType,
    string? ExecutePrivilegeName,
    string? RequestTypeName,
    string? ResponseTypeName,
    ImmutableArray<PluginGenerationCustomApiProperty> RequestParameters,
    ImmutableArray<PluginGenerationCustomApiProperty> ResponseProperties);

public sealed record PluginGenerationCustomApiProperty(
    string Name,
    string UniqueName,
    string TypeName,
    string FullTypeName,
    string Type,
    string? LogicalEntityName,
    bool IsOptional,
    bool IsNullable,
    bool IsValueType);

public static class PluginGeneration
{
    private const string PluginAttributeName = "XrmTools.Meta.Attributes.PluginAttribute";
    private const string PluginExecutionContextTypeName = "Microsoft.Xrm.Sdk.IPluginExecutionContext";

    public static async Task<GenerationResult<PluginGenerationProjectResult>> GenerateProjectAsync(
        ProjectContext project,
        IReadOnlyList<EntityGenerationSource> entitySources,
        IReadOnlyList<PluginGenerationSource> pluginSources,
        IDataverseMetadataSession metadataSession,
        EntityTemplate? globalChoiceTemplate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(entitySources);
        ArgumentNullException.ThrowIfNull(pluginSources);
        ArgumentNullException.ThrowIfNull(metadataSession);
        cancellationToken.ThrowIfCancellationRequested();

        var comparison = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var inputPaths = pluginSources.Select(source => NormalizePath(source.InputPath))
            .Concat(entitySources.Select(source => NormalizePath(source.Path)))
            .ToHashSet(comparison);
        if (inputPaths.Count != pluginSources.Count + entitySources.Count)
            return GenerationResult<PluginGenerationProjectResult>.Failure(
                "plugin.project_input_duplicate", "A project generation input path was supplied more than once.");

        var outputPaths = pluginSources.Select(source => NormalizePath(source.OutputPath)).ToArray();
        if (outputPaths.Any(inputPaths.Contains))
            return GenerationResult<PluginGenerationProjectResult>.Failure(
                "plugin.project_output_overwrites_input",
                "A generated plugin output path matches an entity or plugin input path.");

        var entities = new EntityGenerationProjectResult([], null);
        if (entitySources.Count != 0)
        {
            var generatedEntities = await EntityGeneration.GenerateProjectAsync(project, entitySources,
                metadataSession, globalChoiceTemplate, cancellationToken).ConfigureAwait(false);
            if (generatedEntities.Value is null)
                return new(null, generatedEntities.Diagnostics);
            entities = generatedEntities.Value;
        }

        var outputClaims = entities.Entities.Select(entity =>
                (Path: NormalizePath(entity.Path), Source: entity.Path))
            .Concat(entities.GlobalOptionSets is { } choices
                ? new[] { (Path: NormalizePath(choices.Path), Source: choices.Path) }
                : Array.Empty<(string Path, string Source)>())
            .Concat(pluginSources.Select(source =>
                (Path: NormalizePath(source.OutputPath), Source: source.InputPath)));
        var outputOwners = outputClaims
            .GroupBy(output => output.Path, comparison)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key, comparison)
            .FirstOrDefault();
        if (outputOwners is not null)
            return GenerationResult<PluginGenerationProjectResult>.Failure(
                "plugin.project_output_conflict",
                $"Generation output path '{outputOwners.Key}' is claimed by: " +
                string.Join(", ", outputOwners.Select(owner => $"'{owner.Source}'")) + ".");

        var entityDocuments = entities.Entities.Select(entity => (entity.Path, entity.Content)).ToList();
        if (entities.GlobalOptionSets is { } globalChoices)
            entityDocuments.Add((globalChoices.Path, globalChoices.Content));
        if (entityDocuments.Count != 0)
            await project.StageDocumentsAsync(entityDocuments, cancellationToken).ConfigureAwait(false);

        var declarations = await project.AnalyzeDeclarationsAsync(cancellationToken).ConfigureAwait(false);
        var duplicateApi = declarations.Plugins.Where(plugin => plugin.CustomApi is not null)
            .GroupBy(plugin => plugin.CustomApi!.UniqueName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (duplicateApi is not null)
        {
            string declarationsText = string.Join(", ", duplicateApi
                .OrderBy(plugin => plugin.SourcePaths.FirstOrDefault(), StringComparer.Ordinal)
                .Select(plugin => $"'{plugin.TypeName}' ({plugin.SourcePaths.FirstOrDefault()})"));
            return GenerationResult<PluginGenerationProjectResult>.Failure(
                "plugin.custom_api_unique_name_conflict",
                $"Custom API unique name '{duplicateApi.Key}' is declared by multiple plugin types: {declarationsText}.");
        }

        var plugins = ImmutableArray.CreateBuilder<PluginGenerationArtifact>(pluginSources.Count);
        var stagedPlugins = new List<(string Path, string Text)>(pluginSources.Count);
        foreach (var source in pluginSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var generated = await GenerateAsync(project, source.InputPath, metadataSession, source.Template,
                source.Options, cancellationToken).ConfigureAwait(false);
            if (generated.Value is null)
                return new(null, generated.Diagnostics);
            string outputPath = NormalizePath(source.OutputPath);
            plugins.Add(new(outputPath, generated.Value));
            stagedPlugins.Add((outputPath, generated.Value));
        }
        if (stagedPlugins.Count != 0)
            await project.StageDocumentsAsync(stagedPlugins, cancellationToken).ConfigureAwait(false);

        declarations = await project.AnalyzeDeclarationsAsync(cancellationToken).ConfigureAwait(false);
        return GenerationResult<PluginGenerationProjectResult>.Success(
            new(entities, plugins.ToImmutable(), declarations));

        string NormalizePath(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            return Path.GetFullPath(path, Path.GetDirectoryName(project.ProjectPath)!);
        }
    }

    public static async Task<GenerationResult<string>> GenerateAsync(
        ProjectContext project,
        string inputPath,
        IDataverseMetadataSession metadataSession,
        EntityTemplate template,
        PluginRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentNullException.ThrowIfNull(metadataSession);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var snapshot = await project.AnalyzeDeclarationsAsync(cancellationToken).ConfigureAwait(false);
        string projectDirectory = Path.GetDirectoryName(project.ProjectPath)!;
        string relativePath = Path.GetRelativePath(projectDirectory,
            Path.GetFullPath(inputPath, projectDirectory)).Replace('\\', '/');
        var input = snapshot.ForInput(relativePath);
        if (input.Plugins.IsEmpty)
            return GenerationResult<string>.Failure("plugin.no_declarations",
                $"No plugin declarations were found in '{relativePath}'.");

        var sourcePaths = input.Plugins.SelectMany(plugin => plugin.SourcePaths)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dependencyDiagnostics = input.Plugins.SelectMany(plugin => plugin.DependencyDiagnostics.IsDefault
            ? ImmutableArray<GenerationAnalysisDiagnostic>.Empty : plugin.DependencyDiagnostics);
        var apiDiagnostics = snapshot.Diagnostics.Where(diagnostic =>
            (diagnostic.SourcePath is null || sourcePaths.Contains(diagnostic.SourcePath)) &&
            diagnostic.Code.StartsWith("custom_api.", StringComparison.Ordinal));
        var declarationDiagnostics = snapshot.Diagnostics.Where(diagnostic =>
                (diagnostic.SourcePath is null || sourcePaths.Contains(diagnostic.SourcePath)) &&
                diagnostic.Code.StartsWith("declaration.plugin_", StringComparison.Ordinal))
            .Concat(dependencyDiagnostics)
            .Concat(apiDiagnostics)
            .Distinct()
            .ToArray();
        if (declarationDiagnostics.Length != 0)
            return new(null, declarationDiagnostics.Select(diagnostic =>
                new GenerationDiagnostic(diagnostic.Code, diagnostic.Message)).ToArray());

        var duplicateApis = input.Plugins.Where(plugin => plugin.CustomApi is not null)
            .GroupBy(plugin => plugin.CustomApi!.UniqueName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (duplicateApis is not null)
        {
            string declarations = string.Join(", ", duplicateApis
                .OrderBy(plugin => plugin.SourcePaths.FirstOrDefault(), StringComparer.Ordinal)
                .Select(plugin => $"'{plugin.TypeName}' ({plugin.SourcePaths.FirstOrDefault()})"));
            return GenerationResult<string>.Failure("plugin.custom_api_unique_name_conflict",
                $"Custom API unique name '{duplicateApis.Key}' is declared by multiple plugin types: {declarations}.");
        }
        foreach (var plugin in input.Plugins.Where(plugin => plugin.CustomApi is not null))
        {
            var api = plugin.CustomApi!;
            var invalidType = api.RequestParameters.Length != 0 && string.IsNullOrWhiteSpace(api.RequestTypeName)
                ? "request" : api.ResponseProperties.Length != 0 && string.IsNullOrWhiteSpace(api.ResponseTypeName)
                    ? "response" : null;
            if (invalidType is not null)
                return GenerationResult<string>.Failure("plugin.custom_api_type_missing",
                    $"Custom API '{api.UniqueName}' has {invalidType} properties but no corresponding request or response declaration.");

            var duplicateProperty = api.RequestParameters
                .GroupBy(property => property.UniqueName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault() ?? api.ResponseProperties
                .GroupBy(property => property.UniqueName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (duplicateProperty is not null)
            {
                string properties = string.Join(", ", duplicateProperty
                    .OrderBy(property => property.SourcePath, StringComparer.Ordinal)
                    .ThenBy(property => property.SpanStart)
                    .Select(property => $"'{property.Name}' ({property.SourcePath})"));
                return GenerationResult<string>.Failure("plugin.custom_api_property_name_conflict",
                    $"Custom API '{api.UniqueName}' has duplicate Dataverse property name '{duplicateProperty.Key}': {properties}.");
            }
        }

        var dependencyGraphs = ImmutableArray.CreateBuilder<PluginGenerationDependencyGraph>(input.Plugins.Length);
        foreach (var plugin in input.Plugins)
        {
            var dependencies = BuildDependencies(plugin);
            if (dependencies.Value is null)
                return new(null, dependencies.Diagnostics);
            dependencyGraphs.Add(dependencies.Value);
        }

        var stepEntities = input.Plugins.SelectMany(plugin => plugin.Steps)
            .Where(step => !string.IsNullOrWhiteSpace(step.PrimaryEntityName))
            .Select(step => step.PrimaryEntityName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var messages = input.Plugins.SelectMany(plugin => plugin.Steps)
            .Where(step => !string.IsNullOrWhiteSpace(step.MessageName))
            .Select(step => step.MessageName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var apiEntities = input.Plugins.Where(plugin => plugin.CustomApi is not null)
            .SelectMany(plugin =>
            {
                var api = plugin.CustomApi!;
                return api.RequestParameters.Concat(api.ResponseProperties)
                    .Select(property => property.LogicalEntityName)
                    .Append(api.BoundEntityLogicalName);
            })
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        stepEntities.UnionWith(apiEntities);
        var requirements = new GenerationMetadataRequirements(
            snapshot.MetadataRequirements.Entities.Where(entity => stepEntities.Contains(entity.LogicalName)),
            snapshot.MetadataRequirements.SdkMessages.Where(messages.Contains));
        GenerationMetadataSnapshot metadata;
        try
        {
            metadata = await GenerationMetadataLoader.LoadAsync(metadataSession, requirements, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is ConnectionException or HttpRequestException or InvalidOperationException)
        {
            return GenerationResult<string>.Failure("plugin.metadata_failed", error.Message);
        }

        var pluginTypes = ImmutableArray.CreateBuilder<PluginGenerationType>(input.Plugins.Length);
        for (int pluginIndex = 0; pluginIndex < input.Plugins.Length; pluginIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plugin = input.Plugins[pluginIndex];
            if (plugin.Steps.Any(step => string.IsNullOrWhiteSpace(step.MessageName)))
                return GenerationResult<string>.Failure("plugin.step_invalid",
                    $"Plugin '{plugin.TypeName}' has a step without an SDK message name.");
            var steps = ImmutableArray.CreateBuilder<PluginGenerationStep>(plugin.Steps.Length);
            foreach (var step in plugin.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!metadata.SdkMessages.TryGetValue(step.MessageName!, out var message))
                    return GenerationResult<string>.Failure("plugin.message_missing",
                        $"SDK message metadata for '{step.MessageName}' was not loaded.");
                var request = GetRequest(plugin.TypeName, step.MessageName!, step.PrimaryEntityName, message);
                if (request.Value is null)
                    return new(null, request.Diagnostics);
                bool hasTypedTarget = HasTypedTarget(request.Value);
                if (!string.IsNullOrWhiteSpace(step.PrimaryEntityName) && !hasTypedTarget)
                    return GenerationResult<string>.Failure("plugin.message_target_missing",
                        $"SDK message '{step.MessageName}' for plugin '{plugin.TypeName}' does not expose a typed Target parameter.");
                if (string.IsNullOrWhiteSpace(step.PrimaryEntityName) && hasTypedTarget)
                    return GenerationResult<string>.Failure("plugin.step_entity_missing",
                        $"Plugin '{plugin.TypeName}' registers SDK message '{step.MessageName}' with an entity Target but does not declare a primary entity.");

                PluginGenerationEntity? primaryEntity = null;
                if (!string.IsNullOrWhiteSpace(step.PrimaryEntityName))
                {
                    var prepared = PrepareEntity(step.PrimaryEntityName!, step.FilteringAttributes,
                        plugin, snapshot, metadata, cancellationToken);
                    if (prepared.Value is null)
                        return new(null, prepared.Diagnostics);
                    primaryEntity = ToPluginEntity(prepared.Value);
                }

                var images = ImmutableArray.CreateBuilder<PluginGenerationImage>(step.Images.Length);
                foreach (var image in step.Images)
                {
                    if (primaryEntity is null)
                        return GenerationResult<string>.Failure("plugin.image_entity_missing",
                            $"Image '{image.Name}' on plugin '{plugin.TypeName}' has no primary entity.");
                    if (image.ImageType is not ("PreImage" or "PostImage"))
                        return GenerationResult<string>.Failure("plugin.image_type_unsupported",
                            $"Image '{image.Name}' uses unsupported image type '{image.ImageType}'. G3D.1 supports PreImage and PostImage.");
                    var imageEntity = PrepareEntity(step.PrimaryEntityName!, image.Attributes,
                        plugin, snapshot, metadata, cancellationToken);
                    if (imageEntity.Value is null)
                        return new(null, imageEntity.Diagnostics);
                    images.Add(new(image.ImageType, image.Name ?? image.ImageType,
                        image.EntityAlias ?? image.ImageType, image.Attributes, ToPluginEntity(imageEntity.Value)));
                }

                var registration = GetRegistrationValues(plugin.TypeName, step);
                if (registration.Value is null)
                    return new(null, registration.Diagnostics);
                steps.Add(new(step.MessageName!, registration.Value.StageName, registration.Value.ModeName,
                    step.PrimaryEntityName,
                    primaryEntity, request.Value, images.ToImmutable()));
            }

            var context = plugin.NullableContexts
                .Where(nullable => string.Equals(nullable.SourcePath,
                    plugin.Attributes.FirstOrDefault(attribute => attribute.MetadataName == PluginAttributeName)?.SourcePath,
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(nullable => nullable.SpanStart)
                .FirstOrDefault();
            bool nullableEnabled = context?.AnnotationsEnabled ??
                snapshot.NullableContext.Contains("Enable", StringComparison.OrdinalIgnoreCase);
            pluginTypes.Add(new(
                string.IsNullOrEmpty(plugin.Namespace) ? null : plugin.Namespace,
                plugin.TypeName,
                nullableEnabled,
                plugin.BaseTypeMethodNames,
                steps.ToImmutable(),
                dependencyGraphs[pluginIndex],
                plugin.CustomApi is null ? null : ToPluginCustomApi(plugin.CustomApi)));
        }

        if (pluginTypes.Select(plugin => plugin.Namespace).Distinct(StringComparer.Ordinal).Count() > 1)
            return GenerationResult<string>.Failure("plugin.namespace_conflict",
                "Plugin declarations in one input use different namespaces and cannot share a generated file.");

        cancellationToken.ThrowIfCancellationRequested();
        return Render(new(pluginTypes.ToImmutable()), template, options);
    }

    public static GenerationResult<string> Render(
        PluginGenerationModel model, EntityTemplate template, PluginRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);
        var parsed = Template.Parse(template.Content, template.Path);
        if (parsed.HasErrors)
            return GenerationResult<string>.Failure("template.invalid",
                string.Join(Environment.NewLine, parsed.Messages));
        var includeSource = new OperationTemplateContentSource(template.Includes,
            preferCliDependencyInclude: template.Path == "Plugin.sbncs");
        var globals = new ScriptObject();
        globals.Import(typeof(XrmTools.Xrm.Generators.ScribanExtensions));
        globals.Import(typeof(EntityTemplateFunctions));
        globals.Import(typeof(PluginTemplateFunctions));
        globals.Add("humanizr", FetchGeneration.HumanizerFunctions.Value);
        globals.Add("model", model);
        globals.Add("config", new PluginTemplateConfig(options.DefaultNamespace, template.Path, options.InputFileName));
        globals.Add("codegen_attribute", options.CodegenAttribute);
        var context = new TemplateContext
        {
            LoopLimit = 5000,
            TemplateLoader = new FetchGeneration.IncludeLoader(template.Path, includeSource)
        };
        context.PushGlobal(globals);
        try
        {
            return GenerationResult<string>.Success(parsed.Render(context));
        }
        catch (Exception error) when (error is ScriptRuntimeException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return GenerationResult<string>.Failure("template.render_failed", error.Message);
        }
    }

    private static GenerationResult<EntityGenerationTable> PrepareEntity(
        string logicalName,
        string? attributeNames,
        GenerationPluginDeclaration plugin,
        GenerationDeclarationSnapshot declarations,
        GenerationMetadataSnapshot metadata,
        CancellationToken cancellationToken)
    {
        if (!metadata.Entities.ContainsKey(logicalName))
            return GenerationResult<EntityGenerationTable>.Failure(
                "plugin.entity_metadata_missing", $"Metadata for plugin entity '{logicalName}' was not loaded.");
        var names = (attributeNames ?? "").Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var declaration = new GenerationEntityDeclaration(logicalName, names,
            "Microsoft.Xrm.Sdk.Entity", [], plugin.SourcePaths.FirstOrDefault(), 0);
        var prepared = EntityGeneration.Prepare([declaration], declarations.Assembly, metadata);
        if (prepared.Value is null)
            return new(null, prepared.Diagnostics.Select(diagnostic =>
                new GenerationDiagnostic("plugin." + diagnostic.Code, diagnostic.Message)).ToArray());
        cancellationToken.ThrowIfCancellationRequested();
        return GenerationResult<EntityGenerationTable>.Success(prepared.Value.EntityDefinitions[0]);
    }

    private static PluginGenerationEntity ToPluginEntity(EntityGenerationTable entity) =>
        new(entity.LogicalName, entity.SchemaName, entity.LogicalCollectionName, entity.EntitySetName,
            entity.PrimaryNameAttribute, entity.PrimaryIdAttribute, entity.DisplayName, entity.Attributes);

    private static PluginGenerationCustomApi ToPluginCustomApi(GenerationCustomApiDeclaration api)
    {
        var request = api.RequestParameters.Select(ToProperty).ToImmutableArray();
        var response = api.ResponseProperties.Select(ToProperty).ToImmutableArray();
        return new(api.UniqueName, api.Name, api.DisplayName, api.Description, api.BoundEntityLogicalName,
            api.IsFunction, api.IsPrivate, api.BindingType, api.StepType, api.ExecutePrivilegeName,
            api.RequestTypeName, api.ResponseTypeName, request, response);

        static PluginGenerationCustomApiProperty ToProperty(GenerationCustomApiProperty property) =>
            new(property.Name, property.UniqueName, property.TypeName, property.FullTypeName,
                property.CustomApiType ?? "", property.LogicalEntityName, property.IsOptional,
                property.TypeName.EndsWith("?", StringComparison.Ordinal),
                property.IsValueType);
    }

    private static bool HasTypedTarget(PluginGenerationMessage message) =>
        message.Pairs.SelectMany(pair => pair.Request)
            .SelectMany(request => request.Fields)
            .Any(field =>
            {
                if (!string.Equals(field.Name, "Target", StringComparison.OrdinalIgnoreCase))
                    return false;
                string typeName = LastSegment((field.ClrParser ?? field.Parser ?? "").Split(',')[0].Trim());
                return typeName is "Entity" or "EntitySelector";
            });

    private static GenerationResult<PluginGenerationMessage> GetRequest(
        string pluginType, string messageName, string? primaryEntityName,
        DataverseSdkMessageMetadata message)
    {
        if (message.PairsState != DataverseMetadataCollectionState.Present || message.Pairs is null)
            return GenerationResult<PluginGenerationMessage>.Failure("plugin.message_incomplete",
                $"SDK message '{messageName}' for plugin '{pluginType}' has no complete request metadata.");
        var candidates = message.Pairs
            .OrderBy(pair => pair.Namespace, StringComparer.Ordinal)
            .ThenBy(pair => pair.Endpoint, StringComparer.Ordinal)
            .SelectMany(pair => (pair.Requests ?? [])
                .OrderBy(request => request.PrimaryObjectTypeCode, StringComparer.Ordinal)
                .ThenBy(request => request.Name, StringComparer.Ordinal)
                .Select(request => (Pair: pair, Request: request)))
            .Where(item => item.Request.ParametersState == DataverseMetadataCollectionState.Present &&
                item.Request.Parameters is not null)
            .ToArray();
        if (candidates.Length == 0)
            return GenerationResult<PluginGenerationMessage>.Failure("plugin.message_request_missing",
                $"SDK message '{messageName}' for plugin '{pluginType}' has no request with complete parameters.");
        var targetCandidates = candidates.Where(item =>
            item.Request.Parameters!.Any(parameter =>
                string.Equals(parameter.PublicName ?? parameter.Name, "Target", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        (DataverseSdkMessagePairMetadata Pair, DataverseSdkMessageRequestMetadata Request) selected;
        if (!string.IsNullOrWhiteSpace(primaryEntityName))
        {
            var matching = targetCandidates.Where(item => string.Equals(item.Request.PrimaryObjectTypeCode,
                primaryEntityName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length == 1)
                selected = matching[0];
            else if (matching.Length > 1)
                return GenerationResult<PluginGenerationMessage>.Failure("plugin.message_request_ambiguous",
                    $"SDK message '{messageName}' for plugin '{pluginType}' has multiple Target requests for entity '{primaryEntityName}'.");
            else if (targetCandidates.Length == 1 &&
                     string.IsNullOrWhiteSpace(targetCandidates[0].Request.PrimaryObjectTypeCode))
                selected = targetCandidates[0];
            else if (candidates.Length == 1 && targetCandidates.Length == 0)
                selected = candidates[0];
            else
                return GenerationResult<PluginGenerationMessage>.Failure("plugin.message_request_ambiguous",
                    $"SDK message '{messageName}' for plugin '{pluginType}' has no unambiguous Target request for entity '{primaryEntityName}'.");
        }
        else
        {
            selected = candidates[0];
        }
        var fields = selected.Request.Parameters!
            .OrderBy(parameter => parameter.Position ?? int.MaxValue)
            .ThenBy(parameter => parameter.PublicName ?? parameter.Name, StringComparer.Ordinal)
            .Select(parameter => new PluginGenerationField(
                parameter.PublicName ?? parameter.Name ?? "",
                parameter.Parser,
                parameter.ClrParser,
                parameter.Optional == true))
            .Where(field => !string.IsNullOrWhiteSpace(field.Name))
            .ToImmutableArray();
        return GenerationResult<PluginGenerationMessage>.Success(new(
            [new([new(fields)])]));
    }

    private static GenerationResult<PluginGenerationDependencyGraph> BuildDependencies(
        GenerationPluginDeclaration plugin)
    {
        var dependencies = ImmutableArray.CreateBuilder<PluginGenerationDependency>();
        var frameworkServices = new SortedSet<string>(StringComparer.Ordinal)
            { PluginExecutionContextTypeName };
        var constructions = ImmutableArray.CreateBuilder<PluginGenerationDependencyConstruction>();
        var registrations = ImmutableArray.CreateBuilder<PluginGenerationDependencyRegistration>();
        var providerCaptures = ImmutableArray.CreateBuilder<PluginGenerationDependencyProviderCapture>();
        var capturedProviders = new Dictionary<string, string>(StringComparer.Ordinal);
        var constructionVariables = new Dictionary<string, string>(StringComparer.Ordinal);
        var activeTypes = new List<string>();
        var registrationKeys = new HashSet<(string TypeName, string? Name)>();
        int nextVariable = 0;

        dependencies.Add(new(
            PluginExecutionContextTypeName, PluginExecutionContextTypeName, "IPluginExecutionContext",
            null, null, null, false, false, false, false, false, false, []));
        foreach (var dependency in plugin.DependencyGraph.Dependencies)
        {
            var mapped = MapDependency(dependency, plugin.TypeName);
            if (mapped.Value is null)
                return new(null, mapped.Diagnostics);
            if (!dependencies.Any(existing =>
                existing.FullTypeName == mapped.Value.FullTypeName &&
                existing.ProvidedByName == mapped.Value.ProvidedByName))
                dependencies.Add(mapped.Value);

            var valueExpression = ResolveExpression(dependency);
            if (valueExpression.Value is null)
                return new(null, valueExpression.Diagnostics);
            AddRegistration(dependency.RequestedTypeName, dependency.ProvidedByName, valueExpression.Value);
        }
        return GenerationResult<PluginGenerationDependencyGraph>.Success(new(
            dependencies.ToImmutable(),
            frameworkServices.Select(typeName => new PluginGenerationDependencyService(typeName)).ToImmutableArray(),
            constructions.ToImmutable(),
            registrations.ToImmutable(),
            providerCaptures.ToImmutable()));

        GenerationResult<string> ResolveExpression(GenerationDependencyNode source)
        {
            if (source.IsCycleEdge)
            {
                var cycle = activeTypes.Append(source.ResolvedTypeName ?? source.RequestedTypeName);
                return GenerationResult<string>.Failure("plugin.dependency_cycle",
                    $"Plugin '{plugin.TypeName}' has a dependency cycle: {string.Join(" -> ", cycle)}.");
            }
            if (source.IsConfigurationValue)
                return GenerationResult<string>.Failure("plugin.configuration_unavailable",
                    $"Plugin '{plugin.TypeName}' dependency '{source.MemberName}' uses configuration value " +
                    $"'{source.ProvidedByName}', but G3D.2 cannot obtain that value while creating the dependency scope.");
            if (source.ResolvedTypeName is null)
                return GenerationResult<string>.Failure("plugin.dependency_unresolved",
                    $"Plugin '{plugin.TypeName}' dependency '{source.MemberName}' of type " +
                    $"'{source.RequestedTypeName}' has no resolved implementation or provider.");
            if (source.ProvidedByProperty is not null)
            {
                if (!capturedProviders.TryGetValue(source.ProvidedByProperty, out var variableName))
                {
                    variableName = "__provider" + providerCaptures.Count.ToString(
                        System.Globalization.CultureInfo.InvariantCulture);
                    capturedProviders.Add(source.ProvidedByProperty, variableName);
                    providerCaptures.Add(new(variableName, EscapeIdentifier(source.ProvidedByProperty)));
                }
                AddRegistration(source.RequestedTypeName, source.ProvidedByName, variableName);
                return GenerationResult<string>.Success(variableName);
            }
            if (source.IsServiceProvider || source.RequestedTypeName == "System.IServiceProvider")
            {
                if (source.ProvidedByName is not null)
                    return GenerationResult<string>.Failure("plugin.named_service_unavailable",
                        $"Plugin '{plugin.TypeName}' dependency '{source.MemberName}' requests named IServiceProvider " +
                        $"'{source.ProvidedByName}', but the execution scope only exposes the supplied provider without a name.");
                return GenerationResult<string>.Success("serviceProvider");
            }

            string typeName = source.ResolvedTypeName;
            if (typeName.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal))
            {
                if (source.ProvidedByName is not null)
                    return GenerationResult<string>.Failure("plugin.named_service_unavailable",
                        $"Plugin '{plugin.TypeName}' dependency '{source.MemberName}' requests named Dataverse service " +
                        $"'{source.ProvidedByName}', but the host does not provide named SDK services.");
                frameworkServices.Add(typeName);
                return GenerationResult<string>.Success($"scope.Require<{typeName}>()");
            }
            if (!source.IsConstructible)
                return GenerationResult<string>.Failure("plugin.dependency_unresolved",
                    $"Plugin '{plugin.TypeName}' dependency '{source.MemberName}' of type " +
                    $"'{source.RequestedTypeName}' is neither a constructible implementation nor a supported service.");

            var construction = EnsureConstructed(source);
            if (construction.Value is not null)
                AddRegistration(source.RequestedTypeName, source.ProvidedByName, construction.Value);
            return construction;
        }

        GenerationResult<string> EnsureConstructed(GenerationDependencyNode source)
        {
            string typeName = source.ResolvedTypeName!;
            if (constructionVariables.TryGetValue(typeName, out var existingVariable))
                return GenerationResult<string>.Success(existingVariable);
            if (activeTypes.Contains(typeName, StringComparer.Ordinal))
                return GenerationResult<string>.Failure("plugin.dependency_cycle",
                    $"Plugin '{plugin.TypeName}' has a dependency cycle: " +
                    string.Join(" -> ", activeTypes.Append(typeName)) + ".");

            activeTypes.Add(typeName);
            var constructorArguments = ImmutableArray.CreateBuilder<string>();
            var propertyAssignments = ImmutableArray.CreateBuilder<string>();
            foreach (var child in source.Dependencies)
            {
                var childExpression = ResolveExpression(child);
                if (childExpression.Value is null)
                    return childExpression;
                if (child.IsProperty)
                {
                    if (string.IsNullOrWhiteSpace(child.MemberName))
                        return GenerationResult<string>.Failure("plugin.dependency_property_invalid",
                            $"Plugin '{plugin.TypeName}' has an injected property on '{typeName}' without a member name.");
                    propertyAssignments.Add($"{EscapeIdentifier(child.MemberName)} = {childExpression.Value}");
                }
                else
                {
                    constructorArguments.Add(childExpression.Value);
                }
            }
            activeTypes.RemoveAt(activeTypes.Count - 1);
            string variableName = "__dependency" + (nextVariable++).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            constructionVariables.Add(typeName, variableName);
            constructions.Add(new(variableName, typeName, constructorArguments.ToImmutable(),
                propertyAssignments.ToImmutable(), source.IsDisposable));
            AddRegistration(typeName, null, variableName);
            return GenerationResult<string>.Success(variableName);
        }

        void AddRegistration(string typeName, string? name, string expression)
        {
            if (typeName == "System.IServiceProvider" || typeName.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal))
                return;
            if (registrationKeys.Add((typeName, name)))
                registrations.Add(new(typeName, name, expression));
        }

        static GenerationResult<PluginGenerationDependency> MapDependency(
            GenerationDependencyNode source, string pluginType)
        {
            if (source.IsCycleEdge)
                return GenerationResult<PluginGenerationDependency>.Failure("plugin.dependency_cycle",
                    $"Plugin '{pluginType}' has a dependency cycle at '{source.RequestedTypeName}'.");
            if (source.ResolvedTypeName is null)
                return GenerationResult<PluginGenerationDependency>.Failure("plugin.dependency_unresolved",
                    $"Plugin '{pluginType}' dependency '{source.MemberName}' of type '{source.RequestedTypeName}' " +
                    "has no resolved implementation or provider.");
            string typeName = source.ResolvedTypeName;
            bool frameworkService = typeName.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal);
            bool serviceProvider = typeName == "System.IServiceProvider";
            bool configurationValue = source.IsConfigurationValue && typeName == "System.String";
            if (configurationValue)
                return GenerationResult<PluginGenerationDependency>.Failure("plugin.configuration_unavailable",
                    $"Plugin '{pluginType}' dependency '{source.MemberName}' uses configuration value " +
                    $"'{source.ProvidedByName}', but G3D.2 cannot obtain that value while creating the dependency scope.");
            var children = ImmutableArray.CreateBuilder<PluginGenerationDependency>(source.Dependencies.Length);
            foreach (var child in source.Dependencies)
            {
                var mappedChild = MapDependency(child, pluginType);
                if (mappedChild.Value is null)
                    return mappedChild;
                children.Add(mappedChild.Value);
            }
            return GenerationResult<PluginGenerationDependency>.Success(new(
                source.RequestedTypeName, typeName, LastSegment(typeName), source.MemberName,
                source.ProvidedByName, source.ProvidedByProperty, source.IsProperty,
                source.IsServiceProvider || serviceProvider, configurationValue,
                false, false, source.IsDisposable, children.ToImmutable()));
        }
    }

    private static GenerationResult<PluginRegistrationValues> GetRegistrationValues(
        string pluginType, GenerationStepDeclaration step)
    {
        var attribute = step.Attributes.FirstOrDefault();
        if (attribute is null)
            return GenerationResult<PluginRegistrationValues>.Failure("plugin.step_invalid",
                $"Plugin '{pluginType}' has a registration without its Step attribute.");
        var arguments = attribute.ConstructorArguments;
        int stageIndex = arguments.Length switch { >= 5 => 3, 4 => 2, _ => 1 };
        int modeIndex = stageIndex + 1;
        string? stage = EnumName(arguments, stageIndex, "PreValidation", "PreOperation", "MainOperation", "PostOperation");
        string? mode = EnumName(arguments, modeIndex, "Synchronous", "Asynchronous");
        if (stage is null || mode is null)
            return GenerationResult<PluginRegistrationValues>.Failure("plugin.step_registration_unsupported",
                $"Plugin '{pluginType}' has a registration with an unsupported or incomplete stage or execution mode.");
        return GenerationResult<PluginRegistrationValues>.Success(new(stage, mode));

        static string? EnumName(ImmutableArray<GenerationTypedConstant> args, int index, params string[] names)
        {
            if ((uint)index >= (uint)args.Length ||
                !int.TryParse(args[index].Value, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int value))
                return null;
            int[] values = names.Length == 4 ? [10, 20, 30, 40] : [0, 1];
            int matched = Array.IndexOf(values, value);
            return matched >= 0 ? names[matched] : null;
        }
    }

    private static string LastSegment(string value) =>
        value[(value.LastIndexOf('.') + 1)..];

    private static string EscapeIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        return SyntaxFacts.GetKeywordKind(value) != SyntaxKind.None ||
            SyntaxFacts.GetContextualKeywordKind(value) != SyntaxKind.None
                ? "@" + value : value;
    }

    private sealed record PluginTemplateConfig(
        string DefaultNamespace, string TemplateFilePath, string InputFileName);
    private sealed record PluginRegistrationValues(string StageName, string ModeName);

    private sealed class OperationTemplateContentSource(
        ITemplateContentSource source, bool preferCliDependencyInclude) : ITemplateContentSource
    {
        private readonly Dictionary<string, string> cache = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public bool TryRead(string path, out string content)
        {
            if (cache.TryGetValue(path, out content!))
                return true;
            if (string.Equals(Path.GetFileName(path), "InjectDependencies.sbncs", StringComparison.OrdinalIgnoreCase) &&
                preferCliDependencyInclude)
            {
                if (!TryReadBundled("InjectDependencies.Cli.sbncs", out content))
                    return false;
                cache.Add(path, content);
                return true;
            }
            if (!source.TryRead(path, out content!))
            {
                string fallback = string.Equals(Path.GetFileName(path), "InjectDependencies.sbncs",
                    StringComparison.OrdinalIgnoreCase)
                    ? "InjectDependencies.Cli.sbncs" : Path.GetFileName(path);
                if (!TryReadBundled(fallback, out content))
                    return false;
            }
            if (preferCliDependencyInclude)
                content = ApplyCliNullableTemplateOverrides(Path.GetFileName(path), content);
            cache.Add(path, content);
            return true;
        }

        private static string ApplyCliNullableTemplateOverrides(string fileName, string content)
        {
            string nullableString = "{{plugintype.is_nullable_enabled ? 'string?' : 'string'}}";
            return fileName.ToLowerInvariant() switch
            {
                "string.sbncs" => content.Replace("public string {{prop_name}}",
                    $"public {nullableString} {{{{prop_name}}}}", StringComparison.Ordinal),
                "target.sbncs" or "images.sbncs" => content
                    .Replace("out string attribute",
                        $"out {{{{plugintype.is_nullable_enabled ? 'string?' : 'string'}}}} attribute",
                        StringComparison.Ordinal)
                    .Replace("TryGet(logicalName, out var value)",
                        "TryGet(logicalName, out var value) && value is not null", StringComparison.Ordinal),
                "plugin_steps.sbncs" => content.Replace(
                    "public {{image_type_name}} {{image.name}} { get => EntityOrDefault<",
                    "public {{image_type_name}}{{if plugintype.is_nullable_enabled}}?{{end}} {{image.name}} { get => EntityOrDefault<",
                    StringComparison.Ordinal),
                _ => content
            };
        }

        private bool TryReadBundled(string name, out string content)
        {
            string resource = "XrmTools.CodeGeneration.Templates." + name;
            using var stream = typeof(PluginGeneration).Assembly.GetManifestResourceStream(resource);
            if (stream is null)
            {
                content = "";
                return false;
            }
            using var reader = new StreamReader(stream);
            content = reader.ReadToEnd();
            return true;
        }
    }
}

internal static class PluginTemplateFunctions
{
    public static string StepTypeDiscriminator(
        IEnumerable<PluginGenerationStep>? steps, PluginGenerationStep? step)
    {
        if (steps is null || step is null)
            return "";
        var sameMessage = steps.Where(candidate =>
            string.Equals(candidate.MessageName, step.MessageName, StringComparison.Ordinal)).ToArray();
        if (sameMessage.Length <= 1)
            return "";
        var sameStage = sameMessage.Where(candidate =>
            string.Equals(candidate.StageName, step.StageName, StringComparison.Ordinal)).ToArray();
        if (sameStage.Length <= 1)
            return step.StageName;
        int ordinal = Array.IndexOf(sameStage, step) + 1;
        return step.StageName + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
