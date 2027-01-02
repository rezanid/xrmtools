namespace XrmTools.CodeGeneration;

using System.Collections.Immutable;
using XrmTools.Runtime.Metadata;

public enum GenerationAnalysisDiagnosticKind
{
    InvalidDeclaration,
    MissingGeneratedPrerequisite,
    UnsupportedDependency,
    DependencyCycle,
    IncompleteAnalysis
}

public sealed record GenerationAnalysisDiagnostic(
    string Code,
    string Message,
    GenerationAnalysisDiagnosticKind Kind,
    string? SourcePath = null,
    int? Line = null);

public sealed record GenerationTypedConstant(
    string Kind,
    string? TypeName,
    string? Value,
    ImmutableArray<GenerationTypedConstant> Elements);

public sealed record GenerationNamedArgument(string Name, GenerationTypedConstant Value);

public sealed record GenerationAttributeModel(
    string MetadataName,
    ImmutableArray<GenerationTypedConstant> ConstructorArguments,
    ImmutableArray<GenerationNamedArgument> NamedArguments,
    string? SourcePath,
    int SpanStart);

public sealed record GenerationAssemblyModel(
    string Name,
    string Version,
    string PublicKeyToken,
    ImmutableArray<GenerationAttributeModel> Attributes);

public sealed record GenerationReferenceModel(
    string Identity,
    string Kind,
    ImmutableArray<string> Aliases,
    bool EmbedInteropTypes);

public sealed record GenerationEntityDeclaration(
    string LogicalName,
    ImmutableArray<string> AttributeNames,
    string? BaseTypeName,
    ImmutableArray<GenerationAttributeModel> Attributes,
    string? SourcePath,
    int SpanStart);

public sealed record GenerationNullableContext(string? SourcePath, int SpanStart, bool AnnotationsEnabled);
public sealed record GenerationBaseTypeMethod(string Name, bool IsAbstract, bool IsVirtual);

public sealed record GenerationStepDeclaration(
    string? MessageName,
    string? PrimaryEntityName,
    string? FilteringAttributes,
    ImmutableArray<GenerationAttributeModel> Attributes,
    ImmutableArray<GenerationImageDeclaration> Images,
    string? SourcePath,
    int SpanStart);

public sealed record GenerationImageDeclaration(
    string? ImageType,
    string? MessagePropertyName,
    string? Name,
    string? EntityAlias,
    string? Attributes,
    ImmutableArray<GenerationAttributeModel> AttributesData,
    string? SourcePath,
    int SpanStart);

public sealed record GenerationCustomApiProperty(
    string Name,
    string UniqueName,
    string TypeName,
    string FullTypeName,
    string? CustomApiType,
    string? LogicalEntityName,
    bool IsOptional,
    ImmutableArray<GenerationAttributeModel> Attributes,
    string? SourcePath,
    int SpanStart,
    bool IsValueType = false);

public sealed record GenerationCustomApiDeclaration(
    string UniqueName,
    string? Name,
    string? DisplayName,
    string? Description,
    string? RequestTypeName,
    string? ResponseTypeName,
    string? BoundEntityLogicalName,
    bool IsFunction,
    bool IsPrivate,
    string? BindingType,
    string? StepType,
    string? ExecutePrivilegeName,
    ImmutableArray<GenerationCustomApiProperty> RequestParameters,
    ImmutableArray<GenerationCustomApiProperty> ResponseProperties,
    ImmutableArray<GenerationAttributeModel> Attributes,
    string? SourcePath,
    int SpanStart);

public sealed record GenerationDependencyProvider(
    string PropertyName,
    string TypeName,
    string? Name);

public sealed record GenerationImplementationMapping(
    string AbstractionTypeName,
    ImmutableArray<string> ImplementationTypeNames);

public sealed record GenerationDependencyNode(
    string RequestedTypeName,
    string? ResolvedTypeName,
    string? MemberName,
    bool IsProperty,
    bool IsServiceProvider,
    bool IsConfigurationValue,
    bool IsCycleEdge,
    string? ProvidedByProperty,
    string? ProvidedByName,
    ImmutableArray<GenerationDependencyNode> Dependencies,
    bool IsConstructible = false,
    bool IsDisposable = false);

public sealed record GenerationPluginDeclaration(
    string TypeName,
    string Namespace,
    string? BaseTypeName,
    ImmutableArray<GenerationBaseTypeMethod> BaseTypeMethodNames,
    ImmutableArray<GenerationNullableContext> NullableContexts,
    ImmutableArray<GenerationAttributeModel> Attributes,
    ImmutableArray<GenerationStepDeclaration> Steps,
    GenerationCustomApiDeclaration? CustomApi,
    ImmutableArray<GenerationDependencyProvider> DependencyProviders,
    GenerationDependencyNode DependencyGraph,
    ImmutableArray<string> SourcePaths,
    ImmutableArray<GenerationAnalysisDiagnostic> DependencyDiagnostics = default);

public sealed record GenerationInputDeclarations(
    string SourcePath,
    ImmutableArray<GenerationEntityDeclaration> Entities,
    ImmutableArray<GenerationEntityDeclaration> OtherEntities,
    ImmutableArray<GenerationPluginDeclaration> Plugins,
    ImmutableArray<GenerationPluginDeclaration> OtherPlugins);

public sealed class GenerationDeclarationSnapshot
{
    internal GenerationDeclarationSnapshot(
        long projectVersion,
        string fingerprint,
        string targetFramework,
        string languageVersion,
        string nullableContext,
        ImmutableArray<string> preprocessorSymbols,
        ImmutableArray<GenerationReferenceModel> references,
        GenerationAssemblyModel assembly,
        ImmutableArray<GenerationEntityDeclaration> entities,
        ImmutableArray<GenerationPluginDeclaration> plugins,
        ImmutableArray<GenerationImplementationMapping> implementationMappings,
        ImmutableArray<GenerationAnalysisDiagnostic> diagnostics,
        GenerationMetadataRequirements metadataRequirements,
        int documentsAnalyzed)
    {
        ProjectVersion = projectVersion;
        Fingerprint = fingerprint;
        TargetFramework = targetFramework;
        LanguageVersion = languageVersion;
        NullableContext = nullableContext;
        PreprocessorSymbols = preprocessorSymbols;
        References = references;
        Assembly = assembly;
        Entities = entities;
        Plugins = plugins;
        ImplementationMappings = implementationMappings;
        Diagnostics = diagnostics;
        MetadataRequirements = metadataRequirements;
        DocumentsAnalyzed = documentsAnalyzed;
    }

    public long ProjectVersion { get; }
    public string Fingerprint { get; }
    public string TargetFramework { get; }
    public string LanguageVersion { get; }
    public string NullableContext { get; }
    public ImmutableArray<string> PreprocessorSymbols { get; }
    public ImmutableArray<GenerationReferenceModel> References { get; }
    public GenerationAssemblyModel Assembly { get; }
    public ImmutableArray<GenerationEntityDeclaration> Entities { get; }
    public ImmutableArray<GenerationPluginDeclaration> Plugins { get; }
    public ImmutableArray<GenerationImplementationMapping> ImplementationMappings { get; }
    public ImmutableArray<GenerationAnalysisDiagnostic> Diagnostics { get; }
    public GenerationMetadataRequirements MetadataRequirements { get; }
    public int DocumentsAnalyzed { get; }
    public bool HasMissingGeneratedPrerequisites => Diagnostics.Any(d =>
        d.Kind == GenerationAnalysisDiagnosticKind.MissingGeneratedPrerequisite);

    internal GenerationDeclarationSnapshot WithProjectVersion(long version) => new(
        version, Fingerprint, TargetFramework, LanguageVersion, NullableContext, PreprocessorSymbols,
        References, Assembly, Entities, Plugins, ImplementationMappings, Diagnostics, MetadataRequirements, DocumentsAnalyzed);

    public GenerationInputDeclarations ForInput(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        string normalized = sourcePath.Replace('\\', '/');
        var entities = Entities.Where(entity => string.Equals(entity.SourcePath, normalized, StringComparison.OrdinalIgnoreCase))
            .ToImmutableArray();
        var plugins = Plugins.Where(plugin => plugin.SourcePaths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            .ToImmutableArray();
        return new(
            normalized,
            entities,
            Entities.Except(entities).ToImmutableArray(),
            plugins,
            Plugins.Except(plugins).ToImmutableArray());
    }

    public bool IsComplete => !Diagnostics.Any(d =>
        d.Kind is GenerationAnalysisDiagnosticKind.InvalidDeclaration or
            GenerationAnalysisDiagnosticKind.MissingGeneratedPrerequisite or
            GenerationAnalysisDiagnosticKind.UnsupportedDependency or
            GenerationAnalysisDiagnosticKind.DependencyCycle or
            GenerationAnalysisDiagnosticKind.IncompleteAnalysis);
}
