namespace XrmTools.CodeGeneration;

using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp;
using Scriban;
using Scriban.Runtime;
using Scriban.Syntax;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;
using XrmTools.Xrm.Generators;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public sealed record EntityRenderOptions(string DefaultNamespace, string InputFileName, string CodegenAttribute = "");

public sealed record EntityGenerationValue(string? Value);
public sealed record EntityGenerationInput(string? BaseType);
public sealed record EntityGenerationChoiceMode(string Mode);
public sealed record EntityGenerationOrganizationContext(string Name);

public sealed record EntityGenerationAttribute(
    string LogicalName, string SchemaName, string AttributeType, EntityGenerationValue? AttributeTypeName,
    string? AttributeOf, DataverseLabelMetadata? DisplayName, DataverseLabelMetadata? Description,
    bool? IsPrimaryId, bool? IsValidForRead, bool? IsValidForCreate, bool? IsValidForUpdate,
    bool? IsLogical, EntityGenerationValue? RequiredLevel, int? MaxLength, string[]? Targets,
    string? AutoNumberFormat, bool? IsEntityReferenceStored, DataverseOptionSetMetadata? OptionSet);

public sealed record EntityGenerationTable(
    string? LogicalName, string SchemaName, string? LogicalCollectionName, string? EntitySetName,
    string? PrimaryNameAttribute, string? PrimaryIdAttribute, DataverseLabelMetadata? DisplayName,
    ImmutableArray<EntityGenerationAttribute> Attributes);

public sealed record EntityGenerationModel(
    ImmutableArray<EntityGenerationInput> Entities,
    ImmutableArray<EntityGenerationTable> EntityDefinitions,
    EntityGenerationChoiceMode GlobalOptionSetCodeGen,
    EntityGenerationOrganizationContext? OrganizationContextConfig,
    ImmutableArray<DataverseOptionSetMetadata> GlobalOptionSetDefinitions = default)
{
    public ImmutableArray<object> PluginTypes => [];
}

public sealed record EntityGenerationSource(
    string Path, string? Content, EntityTemplate Template, EntityRenderOptions Options);

public sealed record EntityGenerationArtifact(string Path, string Content);

public sealed record EntityGenerationProjectResult(
    ImmutableArray<EntityGenerationArtifact> Entities, EntityGenerationArtifact? GlobalOptionSets);

public sealed record EntityGenerationBootstrapResult(
    EntityGenerationProjectResult Generated, GenerationDeclarationSnapshot Declarations);

public static class EntityGeneration
{
    private const DataverseTableFields EntityTableFields = DataverseTableFields.SchemaName |
        DataverseTableFields.DisplayName | DataverseTableFields.Description |
        DataverseTableFields.PrimaryIdAttribute | DataverseTableFields.PrimaryNameAttribute |
        DataverseTableFields.EntitySetName | DataverseTableFields.LogicalCollectionName;
    private const DataverseAttributeFields EntityAttributeFields = DataverseAttributeFields.LogicalName |
        DataverseAttributeFields.SchemaName | DataverseAttributeFields.AttributeType |
        DataverseAttributeFields.AttributeTypeName | DataverseAttributeFields.AttributeOf |
        DataverseAttributeFields.DisplayName | DataverseAttributeFields.Description |
        DataverseAttributeFields.IsPrimaryId | DataverseAttributeFields.IsPrimaryName |
        DataverseAttributeFields.IsValidForRead | DataverseAttributeFields.IsValidForCreate |
        DataverseAttributeFields.IsValidForUpdate | DataverseAttributeFields.IsLogical |
        DataverseAttributeFields.RequiredLevel | DataverseAttributeFields.MaxLength |
        DataverseAttributeFields.Targets | DataverseAttributeFields.AutoNumberFormat |
        DataverseAttributeFields.OptionSet;

    public static async Task<GenerationResult<string>> GenerateAsync(
        ProjectContext project, string inputPath, IDataverseMetadataSession metadataSession,
        EntityTemplate template, EntityRenderOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentNullException.ThrowIfNull(metadataSession);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var declarations = await project.AnalyzeDeclarationsAsync(cancellationToken).ConfigureAwait(false);
        string projectDirectory = Path.GetDirectoryName(project.ProjectPath)!;
        string relativePath = Path.GetRelativePath(projectDirectory, Path.GetFullPath(inputPath, projectDirectory))
            .Replace('\\', '/');
        var input = declarations.ForInput(relativePath);
        if (input.Entities.IsEmpty)
            return GenerationResult<string>.Failure("entity.no_declarations",
                $"No entity declarations were found in '{relativePath}'.");
        var inputErrors = declarations.Diagnostics.Where(d =>
            string.Equals(d.SourcePath, relativePath, StringComparison.OrdinalIgnoreCase) &&
            d.Code.StartsWith("declaration.entity_", StringComparison.Ordinal)).ToArray();
        if (inputErrors.Length != 0)
            return new(null, inputErrors.Select(d => new GenerationDiagnostic(d.Code, d.Message)).ToArray());

        var requestedNames = input.Entities.Select(entity => entity.LogicalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requirements = new GenerationMetadataRequirements(
            declarations.MetadataRequirements.Entities.Where(entity => requestedNames.Contains(entity.LogicalName)));
        GenerationMetadataSnapshot metadata;
        try
        {
            metadata = await GenerationMetadataLoader.LoadAsync(metadataSession, requirements, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is ConnectionException or HttpRequestException or InvalidOperationException)
        {
            return GenerationResult<string>.Failure("entity.metadata_failed", error.Message);
        }
        var model = Prepare(input.Entities, declarations.Assembly, metadata);
        if (model.Value is null)
            return new(null, model.Diagnostics);
        if (model.Value.GlobalOptionSetCodeGen.Mode == "GlobalOptionSetFile" &&
            model.Value.EntityDefinitions.Any(entity =>
                entity.Attributes.Any(attribute => attribute.OptionSet?.IsGlobal == true)))
            return GenerationResult<string>.Failure("entity.global_choice_project_required",
                "Global-choice file mode requires project-wide generation.");
        cancellationToken.ThrowIfCancellationRequested();
        return Render(model.Value, template, options);
    }

    public static async Task<GenerationResult<EntityGenerationProjectResult>> GenerateProjectAsync(
        ProjectContext project, IReadOnlyList<EntityGenerationSource> sources,
        IDataverseMetadataSession metadataSession, EntityTemplate? globalChoiceTemplate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(metadataSession);
        if (sources.Count == 0)
            return GenerationResult<EntityGenerationProjectResult>.Failure(
                "entity.no_inputs", "At least one entity input is required.");
        cancellationToken.ThrowIfCancellationRequested();

        var snapshot = await project.AnalyzeDeclarationsAsync(cancellationToken).ConfigureAwait(false);
        string projectDirectory = Path.GetDirectoryName(project.ProjectPath)!;
        var works = new List<SourceWork>(sources.Count);
        var requirements = new List<GenerationMetadataRequirements>();
        foreach (var source in sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(source.Path);
            ArgumentNullException.ThrowIfNull(source.Template);
            ArgumentNullException.ThrowIfNull(source.Options);
            string fullPath = Path.GetFullPath(source.Path, projectDirectory);
            string relativePath = Path.GetRelativePath(projectDirectory, fullPath).Replace('\\', '/');
            if (Path.GetExtension(fullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var input = snapshot.ForInput(relativePath);
                if (input.Entities.IsEmpty)
                    return GenerationResult<EntityGenerationProjectResult>.Failure(
                        "entity.no_declarations", $"No entity declarations were found in '{relativePath}'.");
                var errors = snapshot.Diagnostics.Where(d =>
                    string.Equals(d.SourcePath, relativePath, StringComparison.OrdinalIgnoreCase) &&
                    d.Code.StartsWith("declaration.entity_", StringComparison.Ordinal)).ToArray();
                if (errors.Length != 0)
                    return new(null, errors.Select(d => new GenerationDiagnostic(d.Code, d.Message)).ToArray());
                requirements.Add(new(snapshot.MetadataRequirements.Entities.Where(entity =>
                    input.Entities.Any(declaration =>
                        declaration.LogicalName.Equals(entity.LogicalName, StringComparison.OrdinalIgnoreCase)))));
                var config = ParseConfiguration(snapshot.Assembly);
                if (config.Value is null)
                    return new(null, config.Diagnostics);
                works.Add(new(source, input.Entities, config.Value));
            }
            else if (Path.GetExtension(fullPath) is var extension &&
                (extension.Equals(".yml", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase)))
            {
                if (source.Content is null)
                    return GenerationResult<EntityGenerationProjectResult>.Failure(
                        "entity.input_missing", $"YAML entity input '{relativePath}' has no content.");
                var parsed = ParseYaml(source.Content, relativePath);
                if (parsed.Value is null)
                    return new(null, parsed.Diagnostics);
                if (parsed.Value.Entities.IsEmpty)
                    return GenerationResult<EntityGenerationProjectResult>.Failure(
                        "entity.no_declarations", $"No entity declarations were found in '{relativePath}'.");
                works.Add(new(source, parsed.Value.Entities, parsed.Value.Configuration));
                requirements.Add(new(parsed.Value.Entities.Select(entity =>
                    new GenerationEntityMetadataRequirement(entity.LogicalName, EntityTableFields,
                        EntityAttributeFields, entity.AttributeNames.IsEmpty ? null : entity.AttributeNames))));
            }
            else
            {
                return GenerationResult<EntityGenerationProjectResult>.Failure(
                    "entity.input_unsupported", $"Unsupported entity input '{relativePath}'.");
            }
        }

        var merged = GenerationMetadataRequirements.Merge(requirements);
        try
        {
            var metadata = await GenerationMetadataLoader.LoadAsync(metadataSession, merged, cancellationToken)
                .ConfigureAwait(false);
            var models = new List<(SourceWork Work, EntityGenerationModel Model)>(works.Count);
            foreach (var work in works)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var prepared = Prepare(work.Entities, metadata, work.Configuration);
                if (prepared.Value is null)
                    return new(null, prepared.Diagnostics);
                models.Add((work, prepared.Value));
            }

            var typeCollision = ValidateProjectTypeNames(models, metadata);
            if (typeCollision is not null)
                return GenerationResult<EntityGenerationProjectResult>.Failure(
                    "entity.naming_invalid", typeCollision);

            var globalChoicesResult = CollectGlobalChoices(models.SelectMany(item => item.Model.EntityDefinitions)
                .SelectMany(entity => entity.Attributes));
            if (globalChoicesResult.Value is null)
                return new(null, globalChoicesResult.Diagnostics);
            var globalChoices = globalChoicesResult.Value.Choices;
            var parsedTemplates = new Dictionary<EntityTemplate, Template>();
            var entityOutputs = ImmutableArray.CreateBuilder<EntityGenerationArtifact>();
            foreach (var (work, model) in models)
            {
                var withChoices = model with { GlobalOptionSetDefinitions = globalChoices };
                var rendered = Render(withChoices, work.Source.Template, work.Source.Options, parsedTemplates);
                if (rendered.Value is null)
                    return new(null, rendered.Diagnostics);
                entityOutputs.Add(new(Path.ChangeExtension(Path.GetFullPath(work.Source.Path, projectDirectory), ".g.cs"),
                    rendered.Value));
            }

            EntityGenerationArtifact? globalArtifact = null;
            var duplicateOutput = entityOutputs.GroupBy(output => output.Path,
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicateOutput is not null)
                return GenerationResult<EntityGenerationProjectResult>.Failure(
                    "entity.output_collision", $"Multiple inputs resolve to entity output '{duplicateOutput.Key}'.");
            bool needsGlobalArtifact = models.Any(item => item.Work.Configuration.GlobalChoiceFile) &&
                globalChoices.Length != 0;
            if (needsGlobalArtifact)
            {
                if (globalChoiceTemplate is null)
                    return GenerationResult<EntityGenerationProjectResult>.Failure(
                        "entity.global_choice_template_missing",
                        "Global-choice file mode requires a global-choice template.");
                var first = models.First(item => item.Work.Configuration.GlobalChoiceFile).Work;
                var globalModel = models[0].Model with
                {
                    GlobalOptionSetDefinitions = globalChoices
                };
                var globalOptions = first.Source.Options with
                {
                    DefaultNamespace = first.Source.Options.DefaultNamespace + ".OptionSets",
                    InputFileName = Path.GetFileName(first.Source.Path)
                };
                var rendered = Render(globalModel, globalChoiceTemplate, globalOptions, parsedTemplates);
                if (rendered.Value is null)
                    return new(null, rendered.Diagnostics);
                string path = Path.Combine(projectDirectory, "GlobalOptionSets.cs");
                if (entityOutputs.Any(output =>
                    string.Equals(output.Path, path, StringComparison.OrdinalIgnoreCase)))
                    return GenerationResult<EntityGenerationProjectResult>.Failure(
                        "entity.output_collision", $"Global-choice output '{path}' collides with an entity output.");
                globalArtifact = new(path, rendered.Value);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return GenerationResult<EntityGenerationProjectResult>.Success(
                new(entityOutputs.ToImmutable(), globalArtifact));
        }
        catch (Exception error) when (error is ConnectionException or HttpRequestException or InvalidOperationException)
        {
            return GenerationResult<EntityGenerationProjectResult>.Failure("entity.metadata_failed", error.Message);
        }
    }

    public static async Task<GenerationResult<EntityGenerationBootstrapResult>> GenerateAndStageProjectAsync(
        ProjectContext project, IReadOnlyList<EntityGenerationSource> sources,
        IDataverseMetadataSession metadataSession, EntityTemplate? globalChoiceTemplate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();
        var generated = await GenerateProjectAsync(project, sources, metadataSession, globalChoiceTemplate,
            cancellationToken).ConfigureAwait(false);
        if (generated.Value is null)
            return new(null, generated.Diagnostics);

        var staged = generated.Value.Entities.Select(entity => (entity.Path, entity.Content)).ToList();
        if (generated.Value.GlobalOptionSets is { } choices)
            staged.Add((choices.Path, choices.Content));
        cancellationToken.ThrowIfCancellationRequested();
        await project.StageDocumentsAsync(staged, cancellationToken).ConfigureAwait(false);
        var declarations = await project.AnalyzeDeclarationsAsync(cancellationToken).ConfigureAwait(false);
        return GenerationResult<EntityGenerationBootstrapResult>.Success(
            new(generated.Value, declarations));
    }

    public static GenerationResult<EntityGenerationModel> Prepare(
        IEnumerable<GenerationEntityDeclaration> declarations, GenerationAssemblyModel assembly,
        GenerationMetadataSnapshot metadata)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(metadata);
        var config = ParseConfiguration(assembly);
        if (config.Value is null)
            return new(null, config.Diagnostics);
        return Prepare(declarations, metadata, config.Value);
    }

    private static GenerationResult<EntityGenerationModel> Prepare(
        IEnumerable<GenerationEntityDeclaration> declarations, GenerationMetadataSnapshot metadata,
        Configuration configuration)
    {
        var entities = declarations.ToArray();
        var inputs = new List<(GenerationEntityDeclaration Declaration, DataverseTableMetadata Metadata)>();
        foreach (var declaration in entities)
        {
            if (string.IsNullOrWhiteSpace(declaration.BaseTypeName))
                return Failure($"Entity '{declaration.LogicalName}' has an unresolved base type.");
            if (!metadata.Entities.TryGetValue(declaration.LogicalName, out var table))
                return Failure($"Metadata for entity '{declaration.LogicalName}' was not loaded.");
            inputs.Add((declaration, table));
        }
        var named = EntityGenerationNaming.ResolveProject(inputs, configuration.Prefixes, configuration.Suffix);
        if (named.Value is null)
            return new(null, named.Diagnostics);
        if (configuration.ContextName is { } contextName &&
            named.Value.Entities.FirstOrDefault(entity => entity.Name == contextName) is { } conflictingTable)
            return Failure($"Organization context '{contextName}' and table '{conflictingTable.Declaration.LogicalName}' " +
                $"both normalize to '{contextName}'.");
        var tables = ImmutableArray.CreateBuilder<EntityGenerationTable>();
        var models = ImmutableArray.CreateBuilder<EntityGenerationInput>();
        foreach (var table in named.Value.Entities)
        {
            var columns = ImmutableArray.CreateBuilder<EntityGenerationAttribute>();
            foreach (var namedAttribute in table.Attributes)
            {
                var column = namedAttribute.Metadata;
                string? type = ResolveType(column.AttributeType, column.AttributeTypeName);
                if (type is null)
                    return Failure($"Entity '{table.Declaration.LogicalName}' attribute '{column.LogicalName}' has unsupported or missing type '{column.AttributeType ?? column.AttributeTypeName}'.");
                if ((type is "Picklist" or "State" or "Status" ||
                    column.AttributeTypeName == "MultiSelectPicklistType") &&
                    (column.OptionSetState != DataverseMetadataCollectionState.Present || column.OptionSet is null))
                    return Failure($"Entity '{table.Declaration.LogicalName}' attribute '{column.LogicalName}' has no complete choice metadata.");
                if (column.IsPrimaryId != true && column.IsValidForRead is null &&
                    column.IsValidForCreate is null && column.IsValidForUpdate is null)
                    return Failure($"Entity '{table.Declaration.LogicalName}' attribute '{column.LogicalName}' has no validity metadata.");
                columns.Add(new(column.LogicalName!, namedAttribute.Name, type,
                    column.AttributeTypeName is null ? null : new(column.AttributeTypeName), column.AttributeOf,
                    column.DisplayNameMetadata, column.DescriptionMetadata, column.IsPrimaryId, column.IsValidForRead,
                    column.IsValidForCreate, column.IsValidForUpdate, column.IsLogical,
                    column.RequiredLevel is null ? null : new(column.RequiredLevel), column.MaxLength,
                    column.Targets, column.AutoNumberFormat, column.IsEntityReferenceStored, SortOptions(column.OptionSet)));
            }
            var attributes = columns.ToImmutable();
            var choiceError = ValidateChoices(table.Name, attributes, configuration);
            if (choiceError is not null)
                return Failure(choiceError);
            models.Add(new(table.Declaration.BaseTypeName));
            tables.Add(new(table.Metadata.LogicalName, table.Name, table.Metadata.LogicalCollectionName,
                table.Metadata.EntitySetName, table.Metadata.PrimaryNameAttribute, table.Metadata.PrimaryIdAttribute,
                table.Metadata.DisplayNameMetadata, attributes));
        }
        return GenerationResult<EntityGenerationModel>.Success(new(models.ToImmutable(), tables.ToImmutable(),
            new(configuration.GlobalChoiceFile ? "GlobalOptionSetFile" : "NestedInEntityClass"),
            configuration.ContextName is null ? null : new(configuration.ContextName)));
    }

    public static GenerationResult<string> Render(
        EntityGenerationModel model, EntityTemplate template, EntityRenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(options);
        var parsed = Template.Parse(template.Content, template.Path);
        if (parsed.HasErrors)
            return GenerationResult<string>.Failure("template.invalid", string.Join(Environment.NewLine, parsed.Messages));
        return Render(model, template, options, parsed);
    }

    private static GenerationResult<string> Render(
        EntityGenerationModel model, EntityTemplate template, EntityRenderOptions options,
        IDictionary<EntityTemplate, Template> parsedTemplates)
    {
        if (!parsedTemplates.TryGetValue(template, out var parsed))
        {
            parsed = Template.Parse(template.Content, template.Path);
            if (parsed.HasErrors)
                return GenerationResult<string>.Failure("template.invalid",
                    string.Join(Environment.NewLine, parsed.Messages));
            parsedTemplates.Add(template, parsed);
        }
        return Render(model, template, options, parsed);
    }

    private static GenerationResult<string> Render(
        EntityGenerationModel model, EntityTemplate template, EntityRenderOptions options, Template parsed)
    {
        var globals = new ScriptObject();
        globals.Import(typeof(ScribanExtensions));
        globals.Import(typeof(EntityTemplateFunctions));
        globals.Add("humanizr", FetchGeneration.HumanizerFunctions.Value);
        globals.Add("model", model);
        globals.Add("config", new TemplateConfig(options.DefaultNamespace, template.Path, options.InputFileName));
        globals.Add("codegen_attribute", options.CodegenAttribute);
        var context = new TemplateContext
        {
            LoopLimit = 5000,
            TemplateLoader = new FetchGeneration.IncludeLoader(template.Path, template.Includes)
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

    private static string? ResolveType(string? type, string? typeName)
    {
        string? value = type ?? typeName;
        if (value is null) return null;
        if (value.EndsWith("Type", StringComparison.Ordinal))
            value = value[..^4];
        if (value is "File" or "Image" or "MultiSelectPicklist")
            return "Virtual";
        string[] supported =
        [
            "BigInt", "Boolean", "Customer", "DateTime", "Decimal", "Double", "EntityName", "Integer",
            "Lookup", "Memo", "Money", "Owner", "PartyList", "Picklist", "State", "Status", "String",
            "UniqueIdentifier", "Virtual"
        ];
        return supported.FirstOrDefault(candidate => candidate.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    private static DataverseOptionSetMetadata? SortOptions(DataverseOptionSetMetadata? optionSet) =>
        optionSet?.Options is null ? optionSet : optionSet with
        {
            Options = optionSet.Options.OrderBy(option => option.Value)
                .ThenBy(option => EntityTemplateFunctions.GetLabel(option.Label, 1033), StringComparer.Ordinal)
                .ToArray()
        };

    private static GenerationResult<GlobalChoiceSet> CollectGlobalChoices(
        IEnumerable<EntityGenerationAttribute> attributes)
    {
        var choices = new Dictionary<string, DataverseOptionSetMetadata>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in EntityTemplateFunctions.FilterGlobalEnumAttributes(attributes)
            .OrderBy(item => item.LogicalName, StringComparer.Ordinal))
        {
            var optionSet = attribute.OptionSet!;
            if (string.IsNullOrWhiteSpace(optionSet.Name))
                return GenerationResult<GlobalChoiceSet>.Failure(
                    "entity.choice_invalid", $"Global choice on '{attribute.LogicalName}' has no logical name.");
            if (!choices.TryAdd(optionSet.Name, optionSet))
            {
                if (!EquivalentChoices(choices[optionSet.Name], optionSet))
                    return GenerationResult<GlobalChoiceSet>.Failure(
                        "entity.choice_conflict", $"Global choice '{optionSet.Name}' has conflicting definitions.");
                continue;
            }
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (logicalName, optionSet) in choices.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string? typeName = Token(EntityTemplateFunctions.GetLabel(optionSet.DisplayName, 1033));
            if (typeName is null)
                return GenerationResult<GlobalChoiceSet>.Failure(
                    "entity.choice_invalid", $"Global choice '{logicalName}' has an invalid display-name identifier.");
            if (names.TryGetValue(typeName, out var previous))
                return GenerationResult<GlobalChoiceSet>.Failure(
                    "entity.choice_collision",
                    $"Global choices '{previous}' and '{logicalName}' normalize to '{typeName}'.");
            names.Add(typeName, logicalName);
            foreach (var option in optionSet.Options ?? [])
            {
                string? optionName = Token(EntityTemplateFunctions.GetLabel(option.Label, 1033));
                if (option.Value is null || optionName is null || optionName == typeName)
                    return GenerationResult<GlobalChoiceSet>.Failure(
                        "entity.choice_invalid",
                        $"Global choice '{logicalName}' has an option without a valid name/value or collides with its enum type.");
            }
        }

        return GenerationResult<GlobalChoiceSet>.Success(new(choices.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => SortOptions(pair.Value)!).ToImmutableArray()));

        static bool EquivalentChoices(DataverseOptionSetMetadata left, DataverseOptionSetMetadata right) =>
            left.Name == right.Name && left.OptionSetType == right.OptionSetType &&
            left.IsGlobal == right.IsGlobal &&
            string.Equals(EntityTemplateFunctions.GetLabel(left.DisplayName, 1033),
                EntityTemplateFunctions.GetLabel(right.DisplayName, 1033), StringComparison.Ordinal) &&
            string.Equals(EntityTemplateFunctions.GetLabel(left.Description, 1033),
                EntityTemplateFunctions.GetLabel(right.Description, 1033), StringComparison.Ordinal) &&
            left.Options?.OrderBy(item => item.Value).Select(item =>
                (item.Value, EntityTemplateFunctions.GetLabel(item.Label, 1033),
            EntityTemplateFunctions.GetLabel(item.Description, 1033)))
                .SequenceEqual(right.Options?.OrderBy(item => item.Value).Select(item =>
            (item.Value, EntityTemplateFunctions.GetLabel(item.Label, 1033),
                EntityTemplateFunctions.GetLabel(item.Description, 1033))) ?? []) == true;

        static string? Token(string? label)
        {
            if (string.IsNullOrEmpty(label) || !label.Any(char.IsLetterOrDigit)) return null;
            string? token = ScribanExtensions.Tokenize(label);
            return token is not null && SyntaxFacts.IsValidIdentifier(token) ? token : null;
        }
    }

    private static string? ValidateProjectTypeNames(
        IEnumerable<(SourceWork Work, EntityGenerationModel Model)> models,
        GenerationMetadataSnapshot metadata)
    {
        var names = new Dictionary<(string Namespace, string Name), ProjectTypeSource>();
        foreach (var (work, model) in models)
        {
            string defaultNamespace = work.Source.Options.DefaultNamespace;
            string configuration = FormatConfiguration(work.Configuration);
            foreach (var entity in model.EntityDefinitions)
            {
                string logicalName = entity.LogicalName ?? "";
                string schemaName = metadata.Entities.TryGetValue(logicalName, out var table)
                    ? table.SchemaName ?? entity.SchemaName
                    : entity.SchemaName;
                var source = new ProjectTypeSource(
                    work.Source.Path, logicalName, schemaName, configuration, IsContext: false);
                string? collision = AddType((defaultNamespace, entity.SchemaName), source);
                if (collision is not null)
                    return collision;
            }

            if (work.Configuration.ContextName is { } contextName)
            {
                var source = new ProjectTypeSource(
                    work.Source.Path, "organization context", contextName, configuration, IsContext: true);
                string? collision = AddType((defaultNamespace, contextName), source);
                if (collision is not null)
                    return collision;
            }
        }
        return null;

        string? AddType((string Namespace, string Name) key, ProjectTypeSource current)
        {
            if (!names.TryGetValue(key, out var previous))
            {
                names.Add(key, current);
                return null;
            }
            if (previous.IsContext && current.IsContext)
                return null;
            return $"Generated type '{previous.OriginalName}' from '{previous.SourcePath}' (schema '{previous.SchemaName}') " +
                $"and '{current.OriginalName}' from '{current.SourcePath}' (schema '{current.SchemaName}') " +
                $"both normalize to '{key.Name}' in namespace '{key.Namespace}' " +
                $"({previous.Configuration}; {current.Configuration}).";
        }
    }

    private static string FormatConfiguration(Configuration configuration) =>
        $"prefix replacements [{string.Join("; ", configuration.Prefixes.Select(replacement =>
            $"'{string.Join(",", replacement.Prefixes)}' -> '{replacement.ReplaceWith ?? ""}'"))}], " +
        $"enclosing suffix '{(string.IsNullOrWhiteSpace(configuration.Suffix) ? "Value" : configuration.Suffix.Trim())}'";

    private static GenerationResult<ParsedYamlInput> ParseYaml(string content, string sourcePath)
    {
        try
        {
            var yaml = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build().Deserialize<YamlEntityAssembly>(content);
            if (yaml is null)
                return GenerationResult<ParsedYamlInput>.Failure("entity.yaml_invalid", $"YAML input '{sourcePath}' is empty.");
            var entities = (yaml.Entities ?? []).Select((entity, index) =>
            {
                if (entity is null)
                    throw new InvalidDataException($"Entity at index {index} in '{sourcePath}' is null.");
                if (string.IsNullOrWhiteSpace(entity.LogicalName))
                    throw new InvalidDataException($"Entity at index {index} in '{sourcePath}' has no logicalName.");
                var attributeNames = (entity.AttributeNames ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
                return new GenerationEntityDeclaration(entity.LogicalName, attributeNames,
                    string.IsNullOrWhiteSpace(entity.BaseType) ? "Microsoft.Xrm.Sdk.Entity" : entity.BaseType,
                    [], sourcePath, index);
            }).ToImmutableArray();

            var prefixes = (yaml.ReplacePrefixes ?? []).Select(item =>
                new EntityPrefixReplacement((item.Prefixes ?? "").Split(',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToImmutableArray(),
                    item.ReplaceWith)).ToImmutableArray();
            string mode = yaml.GlobalOptionSetCodeGen?.Mode ?? "NestedInEntityClass";
            bool globalChoiceFile = mode.Equals("GlobalOptionSetFile", StringComparison.OrdinalIgnoreCase) || mode == "1";
            if (!globalChoiceFile && !mode.Equals("NestedInEntityClass", StringComparison.OrdinalIgnoreCase) && mode != "0")
                return GenerationResult<ParsedYamlInput>.Failure("entity.configuration_invalid",
                    $"Unsupported global choice mode '{mode}' in '{sourcePath}'.");
            string? contextName = yaml.OrganizationContextConfig?.Name;
            if (!string.IsNullOrWhiteSpace(contextName) && !SyntaxFacts.IsValidIdentifier(contextName))
                return GenerationResult<ParsedYamlInput>.Failure("entity.configuration_invalid",
                    $"Invalid organization context name '{contextName}' in '{sourcePath}'.");
            string? suffix = yaml.NameCollision?.Suffix;
            return GenerationResult<ParsedYamlInput>.Success(new(entities,
                new(prefixes, suffix, globalChoiceFile, contextName)));
        }
        catch (Exception error) when (error is YamlDotNet.Core.YamlException or InvalidDataException)
        {
            return GenerationResult<ParsedYamlInput>.Failure("entity.yaml_invalid", error.Message);
        }
    }

    private static string? ValidateChoices(
        string table, ImmutableArray<EntityGenerationAttribute> attributes, Configuration configuration)
    {
        var choices = new Dictionary<string, string>(StringComparer.Ordinal);
        string settings = $"prefix replacements [{string.Join("; ", configuration.Prefixes.Select(replacement =>
            $"'{string.Join(",", replacement.Prefixes)}' -> '{replacement.ReplaceWith ?? ""}'"))}], " +
            $"enclosing suffix '{(string.IsNullOrWhiteSpace(configuration.Suffix) ? "Value" : configuration.Suffix.Trim())}'";
        foreach (var attribute in EntityTemplateFunctions.FilterDistinctEnumAttributes(attributes))
        {
            var set = attribute.OptionSet!;
            if (set.OptionsState != DataverseMetadataCollectionState.Present || set.Options is null)
                return $"Choice on '{table}.{attribute.LogicalName}' has no complete options.";
            var name = Token(EntityTemplateFunctions.GetLabel(set.DisplayName, 1033));
            if (name is null)
                return $"Choice on '{table}.{attribute.LogicalName}' has an invalid display-name identifier.";
            if (name == "OptionSets" || choices.TryGetValue(name, out _))
                return $"Choices '{(choices.TryGetValue(name, out var previous) ? previous : "generated OptionSets type")}' and '{attribute.LogicalName}' normalize to '{name}' ({settings}).";
            choices.Add(name, attribute.LogicalName);
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var option in set.Options)
            {
                string? label = EntityTemplateFunctions.GetLabel(option.Label, 1033);
                var optionName = Token(label);
                if (optionName is null || option.Value is null)
                    return $"Choice '{attribute.LogicalName}' has an option without a valid name or value.";
                if (optionName == name || options.TryGetValue(optionName, out _))
                    return $"Choice '{attribute.LogicalName}' option '{(options.TryGetValue(optionName, out var previous) ? previous : "generated enum type")}' " +
                        $"and option '{label}' normalize to '{optionName}' ({settings}).";
                options.Add(optionName, label!);
            }
        }
        return null;

        static string? Token(string? label)
        {
            if (string.IsNullOrEmpty(label) || !label.Any(char.IsLetterOrDigit))
                return null;
            string? token = ScribanExtensions.Tokenize(label);
            return token is not null && SyntaxFacts.IsValidIdentifier(token) ? token : null;
        }
    }

    private sealed record Configuration(ImmutableArray<EntityPrefixReplacement> Prefixes, string? Suffix,
        bool GlobalChoiceFile, string? ContextName);
    private sealed record SourceWork(EntityGenerationSource Source,
        ImmutableArray<GenerationEntityDeclaration> Entities, Configuration Configuration);
    private sealed record ProjectTypeSource(string SourcePath, string OriginalName, string SchemaName,
        string Configuration, bool IsContext);
    private sealed record GlobalChoiceSet(ImmutableArray<DataverseOptionSetMetadata> Choices);
    private sealed record ParsedYamlInput(ImmutableArray<GenerationEntityDeclaration> Entities,
        Configuration Configuration);
    private sealed record TemplateConfig(string DefaultNamespace, string TemplateFilePath, string InputFileName);

    private sealed class YamlEntityAssembly
    {
        public List<YamlEntity>? Entities { get; set; }
        public List<YamlPrefixReplacement>? ReplacePrefixes { get; set; }
        public YamlGlobalOptionSet? GlobalOptionSetCodeGen { get; set; }
        public YamlOrganizationContext? OrganizationContextConfig { get; set; }
        public YamlNameCollision? NameCollision { get; set; }
    }

    private sealed class YamlEntity
    {
        public string? LogicalName { get; set; }
        public string? AttributeNames { get; set; }
        public string? BaseType { get; set; }
    }

    private sealed class YamlPrefixReplacement
    {
        public string? Prefixes { get; set; }
        public string? ReplaceWith { get; set; }
    }

    private sealed class YamlGlobalOptionSet
    {
        public string? Mode { get; set; }
    }

    private sealed class YamlOrganizationContext
    {
        public string? Name { get; set; }
    }

    private sealed class YamlNameCollision
    {
        public string? Suffix { get; set; }
    }

    private static GenerationResult<Configuration> ParseConfiguration(GenerationAssemblyModel assembly)
    {
        var prefixes = ImmutableArray.CreateBuilder<EntityPrefixReplacement>();
        string? suffix = null;
        string? context = null;
        bool global = false;
        foreach (var attribute in assembly.Attributes)
        {
            string? Argument(int index, string name) =>
                attribute.NamedArguments.FirstOrDefault(item => item.Name == name)?.Value.Value ??
                (index < attribute.ConstructorArguments.Length ? attribute.ConstructorArguments[index].Value : null);
            switch (attribute.MetadataName)
            {
                case "XrmTools.Meta.Attributes.CodeGenReplacePrefixesAttribute":
                    prefixes.Add(new((Argument(0, "Prefixes") ?? "").Split(',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToImmutableArray(),
                        Argument(1, "ReplaceWith")));
                    break;
                case "XrmTools.Meta.Attributes.CodeGenNameCollisionSuffixAttribute":
                    suffix = Argument(0, "Suffix");
                    break;
                case "XrmTools.Meta.Attributes.CodeGenGlobalOptionSetAttribute":
                    string? mode = Argument(0, "Mode");
                    if (mode is not ("0" or "1"))
                        return GenerationResult<Configuration>.Failure("entity.configuration_invalid", $"Unsupported global choice mode '{mode}'.");
                    global = mode == "1";
                    break;
                case "XrmTools.Meta.Attributes.CodeGenOrganizationContextAttribute":
                    context = Argument(0, "Name");
                    if (string.IsNullOrWhiteSpace(context) || !SyntaxFacts.IsValidIdentifier(context))
                        return GenerationResult<Configuration>.Failure("entity.configuration_invalid", $"Invalid organization context name '{context}'.");
                    break;
            }
        }
        return GenerationResult<Configuration>.Success(new(prefixes.ToImmutable(), suffix, global, context));
    }

    private static GenerationResult<EntityGenerationModel> Failure(string message) =>
        GenerationResult<EntityGenerationModel>.Failure("entity.metadata_invalid", message);
}

internal static class EntityTemplateFunctions
{
    public static string? GetLabel(DataverseLabelMetadata? label, int language)
    {
        var requested = label?.LocalizedLabels?.FirstOrDefault(item => item.LanguageCode == language)?.Text;
        if (!string.IsNullOrEmpty(requested)) return requested;
        if (!string.IsNullOrEmpty(label?.UserLocalizedText)) return label.UserLocalizedText;
        return label?.LocalizedLabels?.FirstOrDefault(item => !string.IsNullOrEmpty(item.Text))?.Text;
    }

    public static EntityGenerationAttribute? GetAttributeByName(IEnumerable<EntityGenerationAttribute>? attributes, string? name) =>
        attributes?.FirstOrDefault(attribute => attribute.LogicalName == name);

    public static IEnumerable<EntityGenerationAttribute> FilterEnumAttributes(IEnumerable<EntityGenerationAttribute>? attributes) =>
        attributes?.Where(attribute => attribute.IsValidForRead == true && attribute.OptionSet is not null &&
            attribute.OptionSet.OptionSetType != "Boolean") ?? [];

    public static IEnumerable<EntityGenerationAttribute> FilterLocalEnumAttributes(IEnumerable<EntityGenerationAttribute>? attributes) =>
        FilterEnumAttributes(attributes).Where(attribute => attribute.OptionSet!.IsGlobal != true);

    public static IEnumerable<EntityGenerationAttribute> FilterGlobalEnumAttributes(IEnumerable<EntityGenerationAttribute>? attributes) =>
        FilterEnumAttributes(attributes).Where(attribute => attribute.OptionSet!.IsGlobal == true);

    public static IEnumerable<EntityGenerationAttribute> FilterDistinctEnumAttributes(IEnumerable<EntityGenerationAttribute>? attributes) =>
        FilterEnumAttributes(attributes).OrderBy(attribute => attribute.LogicalName, StringComparer.Ordinal).GroupBy(attribute =>
            attribute.OptionSet!.IsGlobal == true && !string.IsNullOrEmpty(attribute.OptionSet.Name)
                ? "global:" + attribute.OptionSet.Name : "attribute:" + attribute.LogicalName)
            .Select(group => group.First());
}
