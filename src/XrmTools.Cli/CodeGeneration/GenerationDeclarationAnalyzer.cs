namespace XrmTools.CodeGeneration;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using XrmTools.Runtime.Metadata;

public static class GenerationDeclarationAnalyzer
{
    private const int MaxDependencyDepth = 128;
    private const int MaxDependencyNodes = 4096;
    private static readonly JsonSerializerOptions FingerprintJsonOptions = new()
    {
        MaxDepth = 512
    };

    private const string EntityAttributeName = "XrmTools.Meta.Attributes.EntityAttribute";
    private const string PluginAttributeName = "XrmTools.Meta.Attributes.PluginAttribute";
    private const string StepAttributeName = "XrmTools.Meta.Attributes.StepAttribute";
    private const string ImageAttributeName = "XrmTools.Meta.Attributes.ImageAttribute";
    private const string CustomApiAttributeName = "XrmTools.Meta.Attributes.CustomApiAttribute";
    private const string CustomApiRequestAttributeName = "XrmTools.Meta.Attributes.CustomApiRequestAttribute";
    private const string CustomApiRequestParameterAttributeName = "XrmTools.Meta.Attributes.CustomApiRequestParameterAttribute";
    private const string CustomApiResponseAttributeName = "XrmTools.Meta.Attributes.CustomApiResponseAttribute";
    private const string CustomApiResponsePropertyAttributeName = "XrmTools.Meta.Attributes.CustomApiResponsePropertyAttribute";
    private const string DependencyAttributeName = "XrmTools.Meta.Attributes.DependencyAttribute";
    private const string DependencyProviderAttributeName = "XrmTools.Meta.Attributes.DependencyProviderAttribute";
    private const string DependencyConstructorAttributeName = "XrmTools.Meta.Attributes.DependencyConstructorAttribute";

    private static readonly SymbolDisplayFormat TypeDisplayFormat = SymbolDisplayFormat.CSharpErrorMessageFormat;

    internal static async Task<GenerationDeclarationSnapshot> AnalyzeAsync(
        Project project,
        Compilation compilation,
        long projectVersion,
        string? targetFramework,
        CancellationToken cancellationToken,
        Action<string, double, long>? measure = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(compilation);
        cancellationToken.ThrowIfCancellationRequested();
        long startTime = measure is null ? 0 : Stopwatch.GetTimestamp();
        long startBytes = measure is null ? 0 : GC.GetTotalAllocatedBytes(true);

        void Record(string phase)
        {
            if (measure is null)
                return;
            long now = Stopwatch.GetTimestamp();
            long bytes = GC.GetTotalAllocatedBytes(true);
            measure(phase, Stopwatch.GetElapsedTime(startTime, now).TotalMilliseconds, bytes - startBytes);
            startTime = Stopwatch.GetTimestamp();
            startBytes = GC.GetTotalAllocatedBytes(true);
        }

        string projectDirectory = Path.GetDirectoryName(project.FilePath!)!;
        var diagnostics = new List<GenerationAnalysisDiagnostic>();
        var sitesBySymbol = new Dictionary<INamedTypeSymbol, List<TypeSite>>(SymbolEqualityComparer.Default);
        int documentsAnalyzed = 0;

        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.SourceCodeKind != SourceCodeKind.Regular || document.FilePath is null ||
                IsGeneratedDocument(document.FilePath))
                continue;

            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null)
                continue;
            var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            var semanticModel = compilation.GetSemanticModel(tree);
            documentsAnalyzed++;

            foreach (var declaration in EnumerateTypeDeclarations(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (semanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not INamedTypeSymbol type)
                    continue;
                if (!sitesBySymbol.TryGetValue(type, out var sites))
                {
                    sites = [];
                    sitesBySymbol.Add(type, sites);
                }
                sites.Add(new(declaration, semanticModel,
                    NormalizePath(projectDirectory, document.FilePath),
                    IsNullableAnnotationsEnabled(semanticModel, declaration.SpanStart)));
            }
        }
        Record("discovery");

        var assemblyAttributes = SortAttributes(compilation.Assembly.GetAttributes(), projectDirectory);
        var assemblyModel = new GenerationAssemblyModel(
            compilation.Assembly.Identity.Name,
            compilation.Assembly.Identity.Version.ToString(),
            Convert.ToHexString(compilation.Assembly.Identity.PublicKeyToken.ToArray()).ToLowerInvariant(),
            assemblyAttributes.Select(a => ToAttributeModel(a, projectDirectory)).ToImmutableArray());
        var entityDeclarations = ParseEntities(compilation, projectDirectory, diagnostics);
        var expectedGeneratedNames = entityDeclarations.Select(entity => ToExpectedEntityTypeName(entity.LogicalName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pluginSymbols = sitesBySymbol.Keys
            .Where(type => type.TypeKind == TypeKind.Class &&
                           HasAttribute(type.GetAttributes(), PluginAttributeName))
            .OrderBy(type => type.ToDisplayString(TypeDisplayFormat), StringComparer.Ordinal)
            .ToArray();
        Record("assembly-and-entities");
        var implementationMap = BuildImplementationMap(compilation, cancellationToken, Record, measure);
        var plugins = ImmutableArray.CreateBuilder<GenerationPluginDeclaration>(pluginSymbols.Length);
        foreach (var type in pluginSymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            plugins.Add(ParsePlugin(type, sitesBySymbol[type], implementationMap, compilation,
                projectDirectory, expectedGeneratedNames, diagnostics, cancellationToken));
        }
        Record("plugins-and-dependencies");

        var entityArray = entityDeclarations.ToImmutableArray();
        var pluginArray = plugins.ToImmutable();
        var implementationMappings = CreateImplementationMappings(implementationMap);
        Record("implementation-models");
        var requirements = DeriveMetadataRequirements(entityArray, pluginArray);
        var parseOptions = project.ParseOptions as CSharpParseOptions;
        string languageVersion = parseOptions?.LanguageVersion.ToString() ?? "default";
        string nullableContext = compilation.Options is CSharpCompilationOptions csharpOptions
            ? csharpOptions.NullableContextOptions.ToString() : "unknown";
        var preprocessorSymbols = parseOptions?.PreprocessorSymbolNames
            .Order(StringComparer.Ordinal).ToImmutableArray() ?? ImmutableArray<string>.Empty;
        var references = compilation.References.Select(reference =>
        {
            var identity = compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly
                ? assembly.Identity.ToString()
                : reference.Properties.Kind.ToString();
            return new GenerationReferenceModel(
                identity,
                reference.Properties.Kind.ToString(),
                reference.Properties.Aliases.Order(StringComparer.Ordinal).ToImmutableArray(),
                reference.Properties.EmbedInteropTypes);
        }).OrderBy(reference => reference.Identity, StringComparer.Ordinal)
            .ThenBy(reference => string.Join(",", reference.Aliases), StringComparer.Ordinal)
            .ToImmutableArray();
        var fingerprint = ComputeFingerprint(
            targetFramework ?? "",
            languageVersion,
            nullableContext,
            preprocessorSymbols,
            references,
            assemblyModel,
            entityArray,
            pluginArray,
            implementationMappings);
        Record("requirements-and-fingerprint");

        return new GenerationDeclarationSnapshot(
            projectVersion,
            fingerprint,
            targetFramework ?? "",
            languageVersion,
            nullableContext,
            preprocessorSymbols,
            references,
            assemblyModel,
            entityArray,
            pluginArray,
            implementationMappings,
            diagnostics.OrderBy(d => d.SourcePath, StringComparer.Ordinal)
                .ThenBy(d => d.Line)
                .ThenBy(d => d.Code, StringComparer.Ordinal)
                .ThenBy(d => d.Message, StringComparer.Ordinal)
                .ToImmutableArray(),
            requirements,
            documentsAnalyzed);
    }

    private static ImmutableArray<GenerationEntityDeclaration> ParseEntities(
        Compilation compilation,
        string projectDirectory,
        List<GenerationAnalysisDiagnostic> diagnostics)
    {
        var declarations = ImmutableArray.CreateBuilder<GenerationEntityDeclaration>();
        var expectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entityAttributes = compilation.Assembly.GetAttributes()
            .Where(attribute => HasAttribute(attribute, EntityAttributeName)).ToArray();
        foreach (var attribute in entityAttributes)
        {
            var logicalName = GetStringArgument(attribute, 0) ?? GetNamedString(attribute, "LogicalName");
            if (!string.IsNullOrWhiteSpace(logicalName))
                expectedNames.Add(ToExpectedEntityTypeName(logicalName));
        }
        foreach (var attribute in entityAttributes)
        {
            var logicalName = GetStringArgument(attribute, 0) ??
                GetNamedString(attribute, "LogicalName");
            if (string.IsNullOrWhiteSpace(logicalName))
            {
                AddDiagnostic(diagnostics, "declaration.entity_missing_name",
                    "Entity declaration must specify a logical name.", GenerationAnalysisDiagnosticKind.InvalidDeclaration,
                    attribute, projectDirectory);
                continue;
            }

            var names = (GetNamedString(attribute, "AttributeNames") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToImmutableArray();
            string? baseTypeName = GetNamedTypeArgument(attribute, "BaseType") ?? "Microsoft.Xrm.Sdk.Entity";
            var model = new GenerationEntityDeclaration(logicalName, names, baseTypeName,
                [ToAttributeModel(attribute, projectDirectory)],
                GetSourcePath(attribute, projectDirectory), GetSpanStart(attribute));
            declarations.Add(model);

            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key == "BaseType")
                    FindErrorTypes(argument.Value, errorType => AddTypeDiagnostic(
                        diagnostics, errorType, projectDirectory, expectedNames,
                        "declaration.entity_base_type_unresolved",
                        $"Entity '{logicalName}' has an unresolved BaseType prerequisite."));
            }
        }

        return declarations.ToImmutable();
    }

    private static GenerationPluginDeclaration ParsePlugin(
        INamedTypeSymbol type,
        List<TypeSite> sites,
        Dictionary<ITypeSymbol, List<INamedTypeSymbol>> implementationMap,
        Compilation compilation,
        string projectDirectory,
        HashSet<string> expectedGeneratedNames,
        List<GenerationAnalysisDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var typeAttributes = SortAttributes(type.GetAttributes(), projectDirectory);
        var allAttributes = typeAttributes.Select(a => ToAttributeModel(a, projectDirectory)).ToImmutableArray();
        var steps = ImmutableArray.CreateBuilder<GenerationStepDeclaration>();
        int currentStep = -1;
        foreach (var attribute in typeAttributes)
        {
            if (HasAttribute(attribute, StepAttributeName))
            {
                var location = GetLocation(attribute);
                steps.Add(new(
                    GetStringArgument(attribute, 0),
                    GetNamedString(attribute, "PrimaryEntityName") ??
                        (attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Value is string primary
                            ? primary : null),
                    GetNamedString(attribute, "FilteringAttributes") ??
                        (attribute.ConstructorArguments.Length > 2 && attribute.ConstructorArguments[2].Value is string filtering
                            ? filtering : null),
                    [ToAttributeModel(attribute, projectDirectory)],
                    ImmutableArray<GenerationImageDeclaration>.Empty,
                    NormalizePath(projectDirectory, location?.SourceTree?.FilePath),
                    location?.SourceSpan.Start ?? 0));
                currentStep = steps.Count - 1;
            }
            else if (HasAttribute(attribute, ImageAttributeName))
            {
                if (currentStep < 0)
                {
                    AddDiagnostic(diagnostics, "declaration.image_without_step",
                        $"Plugin '{type.ToDisplayString(TypeDisplayFormat)}' declares an image before any step.",
                        GenerationAnalysisDiagnosticKind.InvalidDeclaration, attribute, projectDirectory);
                    continue;
                }

                var step = steps[currentStep];
                var image = ParseImage(attribute, projectDirectory);
                steps[currentStep] = step with { Images = step.Images.Add(image) };
            }
        }

        var customApiAttribute = typeAttributes.FirstOrDefault(a => HasAttribute(a, CustomApiAttributeName));
        var customApi = customApiAttribute is null
            ? null
            : ParseCustomApi(type, customApiAttribute, projectDirectory, expectedGeneratedNames, diagnostics);

        int dependencyDiagnosticStart = diagnostics.Count;
        var dependencyProviders = DiscoverProviders(type, projectDirectory, diagnostics);
        var graphBuilder = new DependencyGraphBuilder(
            type, implementationMap, dependencyProviders, compilation, projectDirectory, expectedGeneratedNames,
            diagnostics, cancellationToken);
        var dependencyGraph = graphBuilder.Build(type);
        var baseType = type.BaseType;
        var baseMethods = baseType?.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(method => method.MethodKind == MethodKind.Ordinary &&
                method.DeclaredAccessibility is Accessibility.Public or Accessibility.ProtectedAndInternal or
                    Accessibility.Internal or Accessibility.Protected)
            .Select(method => new GenerationBaseTypeMethod(method.Name, method.IsAbstract, method.IsVirtual))
            .Distinct()
            .OrderBy(method => method.Name, StringComparer.Ordinal)
            .ThenBy(method => method.IsAbstract)
            .ThenBy(method => method.IsVirtual)
            .ToImmutableArray() ?? ImmutableArray<GenerationBaseTypeMethod>.Empty;

        var nullableContexts = sites
            .OrderBy(site => site.Path, StringComparer.Ordinal)
            .ThenBy(site => site.Declaration.SpanStart)
            .Select(site => new GenerationNullableContext(site.Path, site.Declaration.SpanStart, site.NullableAnnotationsEnabled))
            .ToImmutableArray();

        return new(
            type.ToDisplayString(TypeDisplayFormat),
            type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString(),
            type.BaseType?.ToDisplayString(TypeDisplayFormat),
            baseMethods,
            nullableContexts,
            allAttributes,
            steps.ToImmutable(),
            customApi,
            dependencyProviders,
            dependencyGraph,
            sites.Select(site => site.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray(),
            diagnostics.Skip(dependencyDiagnosticStart)
                .Where(diagnostic => diagnostic.Code.StartsWith("dependency.", StringComparison.Ordinal))
                .ToImmutableArray());
    }

    private static GenerationImageDeclaration ParseImage(AttributeData attribute, string projectDirectory)
    {
        var location = GetLocation(attribute);
        var imageTypeConstant = attribute.ConstructorArguments.Length > 0
            ? attribute.ConstructorArguments[0] : default;
        string? imageType = imageTypeConstant.Kind == TypedConstantKind.Enum
            ? GetEnumConstantName(imageTypeConstant) : null;
        imageType ??= imageTypeConstant.Value is null
            ? null : Convert.ToString(imageTypeConstant.Value, CultureInfo.InvariantCulture);
        string? defaultName = string.IsNullOrWhiteSpace(imageType) ? null : imageType;
        return new(
            imageType,
            GetNamedString(attribute, "MessagePropertyName"),
            GetNamedString(attribute, "Name") is { Length: > 0 } name ? name : defaultName,
            GetNamedString(attribute, "EntityAlias") is { Length: > 0 } alias ? alias : defaultName,
            GetNamedString(attribute, "Attributes") ??
                (attribute.ConstructorArguments.Length > 1 && attribute.ConstructorArguments[1].Value is string attributes
                    ? attributes : null),
            [ToAttributeModel(attribute, projectDirectory)],
            NormalizePath(projectDirectory, location?.SourceTree?.FilePath),
            location?.SourceSpan.Start ?? 0);
    }

    private static GenerationCustomApiDeclaration ParseCustomApi(
        INamedTypeSymbol pluginType,
        AttributeData attribute,
        string projectDirectory,
        HashSet<string> expectedGeneratedNames,
        List<GenerationAnalysisDiagnostic> diagnostics)
    {
        string uniqueName = GetStringArgument(attribute, 0) ??
            GetNamedString(attribute, "UniqueName") ?? "";
        string? name = GetNamedString(attribute, "Name");
        string? displayName = GetNamedString(attribute, "DisplayName");
        if (string.IsNullOrWhiteSpace(uniqueName) && string.IsNullOrWhiteSpace(name) &&
            string.IsNullOrWhiteSpace(displayName))
            uniqueName = name = displayName = pluginType.ToDisplayString(TypeDisplayFormat);
        else
        {
            if (string.IsNullOrWhiteSpace(name))
                name = string.IsNullOrWhiteSpace(displayName) ? uniqueName : displayName.Replace(" ", "", StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = name ?? uniqueName;
        }

        var requests = ImmutableArray.CreateBuilder<GenerationCustomApiProperty>();
        var responses = ImmutableArray.CreateBuilder<GenerationCustomApiProperty>();
        string? requestTypeName = null;
        string? responseTypeName = null;
        foreach (var nestedType in EnumerateNestedTypes(pluginType))
        {
            bool isRequest = HasAttribute(nestedType.GetAttributes(), CustomApiRequestAttributeName);
            bool isResponse = HasAttribute(nestedType.GetAttributes(), CustomApiResponseAttributeName);
            if (!isRequest && !isResponse)
                continue;
            if (isRequest && requestTypeName is null)
                requestTypeName = nestedType.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
            if (isResponse && responseTypeName is null)
                responseTypeName = nestedType.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);

            foreach (var property in EnumeratePropertiesIncludingBase(nestedType)
                         .Where(property => property.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or
                             Accessibility.ProtectedAndInternal))
            {
                var propertyAttributes = SortAttributes(property.GetAttributes(), projectDirectory);
                string? customType = ResolveCustomApiType(property.Type);
                if (property.Type.TypeKind == TypeKind.Error || customType is null)
                {
                    bool hasErrorType = ContainsErrorType(property.Type);
                    string code = hasErrorType
                        ? "custom_api.unresolved_property_type" : "custom_api.unsupported_property_type";
                    if (hasErrorType)
                    {
                        foreach (var errorType in GetErrorTypes(property.Type))
                            AddTypeDiagnostic(diagnostics, errorType, projectDirectory, expectedGeneratedNames, code,
                                $"Custom API property '{property.ToDisplayString(TypeDisplayFormat)}' has an unresolved type.");
                    }
                    else
                        AddSymbolDiagnostic(diagnostics, code,
                            $"Custom API property '{property.ToDisplayString(TypeDisplayFormat)}' has an unsupported type " +
                            $"'{property.Type.ToDisplayString(TypeDisplayFormat)}'.",
                            GenerationAnalysisDiagnosticKind.InvalidDeclaration, property, projectDirectory);
                }

                string? unique = GetNamedString(propertyAttributes, isRequest
                    ? CustomApiRequestParameterAttributeName : CustomApiResponsePropertyAttributeName, "UniqueName");
                string? logicalEntity = GetNamedString(propertyAttributes, isRequest
                    ? CustomApiRequestParameterAttributeName : CustomApiResponsePropertyAttributeName, "LogicalEntityName");
                bool nullable = property.NullableAnnotation == NullableAnnotation.Annotated ||
                    property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } ||
                    property.Type is IArrayTypeSymbol { NullableAnnotation: NullableAnnotation.Annotated };
                var requestAttribute = propertyAttributes.FirstOrDefault(a =>
                    HasAttribute(a, CustomApiRequestParameterAttributeName));
                bool optional = nullable || (isRequest && requestAttribute is not null &&
                    (GetNamedBoolean(requestAttribute, "IsOptional") ?? true));
                var propertyLocation = property.Locations.FirstOrDefault();
                var model = new GenerationCustomApiProperty(
                    property.Name,
                    string.IsNullOrWhiteSpace(unique) ? property.Name : unique,
                    property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    customType,
                    logicalEntity,
                    optional,
                    propertyAttributes.Select(a => ToAttributeModel(a, projectDirectory)).ToImmutableArray(),
                    NormalizePath(projectDirectory, propertyLocation?.SourceTree?.FilePath),
                    propertyLocation?.SourceSpan.Start ?? 0,
                    property.Type.IsValueType);
                if (isRequest) requests.Add(model);
                if (isResponse) responses.Add(model);
            }
        }

        var location = GetLocation(attribute);
        return new(
            uniqueName,
            name,
            displayName,
            GetNamedString(attribute, "Description"),
            requestTypeName,
            responseTypeName,
            GetNamedString(attribute, "BoundEntityLogicalName"),
            GetNamedBoolean(attribute, "IsFunction") ?? false,
            GetNamedBoolean(attribute, "IsPrivate") ?? false,
            GetNamedEnumValue(attribute, "BindingType"),
            GetNamedEnumValue(attribute, "StepType"),
            GetNamedString(attribute, "ExecutePrivilegeName"),
            requests.ToImmutable(),
            responses.ToImmutable(),
            [ToAttributeModel(attribute, projectDirectory)],
            NormalizePath(projectDirectory, location?.SourceTree?.FilePath),
            location?.SourceSpan.Start ?? 0);
    }

    private static string? ResolveCustomApiType(ITypeSymbol type)
    {
        ITypeSymbol effectiveType = type;
        if (effectiveType is INamedTypeSymbol nullable &&
            nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            effectiveType = nullable.TypeArguments[0];

        if (effectiveType is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String })
            return "StringArray";
        if (effectiveType.TypeKind == TypeKind.Enum)
            return "Picklist";
        if (effectiveType.SpecialType == SpecialType.System_Boolean) return "Boolean";
        if (effectiveType.SpecialType == SpecialType.System_DateTime) return "DateTime";
        if (effectiveType.SpecialType == SpecialType.System_Decimal) return "Decimal";
        if (effectiveType.SpecialType == SpecialType.System_Double) return "Float";
        if (effectiveType.SpecialType == SpecialType.System_Int32) return "Integer";
        if (effectiveType.SpecialType == SpecialType.System_String) return "String";
        if (effectiveType.ToDisplayString() == "System.Guid") return "Guid";

        string name = effectiveType.OriginalDefinition.ToDisplayString();
        if (name == "Microsoft.Xrm.Sdk.Entity") return "Entity";
        if (name == "Microsoft.Xrm.Sdk.EntityCollection") return "EntityCollection";
        if (name == "Microsoft.Xrm.Sdk.EntityReference") return "EntityReference";
        if (name == "Microsoft.Xrm.Sdk.Money") return "Money";
        if (name == "Microsoft.Xrm.Sdk.OptionSetValue") return "Picklist";
        if (effectiveType is IArrayTypeSymbol array && IsXrmEntityLike(array.ElementType))
            return "EntityCollection";
        if (effectiveType is INamedTypeSymbol named &&
            (named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IEnumerable<T>" ||
             named.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IEnumerable<T>")) &&
            named.TypeArguments.Length == 1 && IsXrmEntityLike(named.TypeArguments[0]))
            return "EntityCollection";
        if (IsXrmEntityLike(effectiveType))
            return "Entity";
        return null;
    }

    private static bool IsXrmEntityLike(ITypeSymbol type)
    {
        if (type.ToDisplayString() == "Microsoft.Xrm.Sdk.Entity")
            return true;
        for (var current = type as INamedTypeSymbol; current is not null; current = current.BaseType)
            if (current.ToDisplayString() == "Microsoft.Xrm.Sdk.Entity")
                return true;
        return false;
    }

    private static ImmutableArray<GenerationDependencyProvider> DiscoverProviders(
        INamedTypeSymbol pluginType,
        string projectDirectory,
        List<GenerationAnalysisDiagnostic> diagnostics)
    {
        var providers = ImmutableArray.CreateBuilder<GenerationDependencyProvider>();
        var hierarchy = new Stack<INamedTypeSymbol>();
        for (var type = pluginType; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
            hierarchy.Push(type);
        while (hierarchy.TryPop(out var type))
        {
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>().OrderBy(GetSourcePathKey, StringComparer.Ordinal)
                         .ThenBy(GetSourceSpanStart))
            {
                if (!HasAttribute(property.GetAttributes(), DependencyProviderAttributeName))
                    continue;
                bool inheritedPrivate = !SymbolEqualityComparer.Default.Equals(type, pluginType) &&
                    (property.DeclaredAccessibility == Accessibility.Private ||
                     property.GetMethod?.DeclaredAccessibility == Accessibility.Private);
                if (property.IsStatic || property.IsWriteOnly || inheritedPrivate ||
                    property.Type.TypeKind is not (TypeKind.Class or TypeKind.Interface) ||
                    (property.Type.SpecialType != SpecialType.None &&
                     property.Type.SpecialType != SpecialType.System_String))
                {
                    AddSymbolDiagnostic(diagnostics, "dependency.provider_unsupported",
                        $"Dependency provider property '{property.ToDisplayString(TypeDisplayFormat)}' must be an accessible instance property with a class, interface, or string type.",
                        GenerationAnalysisDiagnosticKind.UnsupportedDependency, property, projectDirectory);
                    continue;
                }
                var attr = property.GetAttributes().First(a => HasAttribute(a, DependencyProviderAttributeName));
                string? providerName = GetStringArgument(attr, 0) ?? GetNamedString(attr, "Name");
                providers.Add(new(property.Name, property.Type.ToDisplayString(TypeDisplayFormat), providerName));
            }
        }
        return providers.ToImmutable();
    }

    private sealed class DependencyGraphBuilder(
        INamedTypeSymbol pluginType,
        Dictionary<ITypeSymbol, List<INamedTypeSymbol>> implementationMap,
        ImmutableArray<GenerationDependencyProvider> providers,
        Compilation compilation,
        string projectDirectory,
        HashSet<string> expectedGeneratedNames,
        List<GenerationAnalysisDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        private readonly Dictionary<INamedTypeSymbol, GenerationDependencyNode> completed =
            new(SymbolEqualityComparer.Default);
        private readonly HashSet<INamedTypeSymbol> active = new(SymbolEqualityComparer.Default);
        private readonly List<INamedTypeSymbol> path = [];
        private int nodeCount;

        public GenerationDependencyNode Build(INamedTypeSymbol root) => BuildType(root, null, true, 0);

        private GenerationDependencyNode BuildType(
            INamedTypeSymbol type,
            string? memberName,
            bool isRoot,
            int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > MaxDependencyDepth || ++nodeCount > MaxDependencyNodes)
            {
                AddSymbolDiagnostic(diagnostics, "dependency.graph_limit",
                    $"Dependency graph for '{path.FirstOrDefault()?.ToDisplayString(TypeDisplayFormat) ?? type.ToDisplayString(TypeDisplayFormat)}' " +
                    $"exceeded the supported {MaxDependencyDepth}-level or {MaxDependencyNodes}-node traversal limit.",
                    GenerationAnalysisDiagnosticKind.IncompleteAnalysis, type, projectDirectory);
                return EmptyNode(type, memberName, isProperty: false, isCycleEdge: false);
            }

            if (!isRoot && active.Contains(type))
            {
                int start = path.FindIndex(candidate => SymbolEqualityComparer.Default.Equals(candidate, type));
                var cycle = path.Skip(Math.Max(0, start)).Append(type)
                    .Select(candidate => candidate.ToDisplayString(TypeDisplayFormat));
                AddSymbolDiagnostic(diagnostics, "dependency.cycle",
                    "Dependency cycle detected: " + string.Join(" -> ", cycle) + ".",
                    GenerationAnalysisDiagnosticKind.DependencyCycle, type, projectDirectory);
                return EmptyNode(type, memberName, isProperty: false, isCycleEdge: true);
            }
            if (!isRoot && completed.TryGetValue(type, out var cached))
                return cached with { MemberName = memberName };

            active.Add(type);
            path.Add(type);
            var children = ImmutableArray.CreateBuilder<GenerationDependencyNode>();
            foreach (var property in EnumerateDependencyProperties(type))
            {
                var dependencyAttribute = property.GetAttributes().FirstOrDefault(a => HasAttribute(a, DependencyAttributeName));
                if (dependencyAttribute is null)
                    continue;
                bool setterAccessible = property.SetMethod?.DeclaredAccessibility == Accessibility.Public ||
                    (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly) &&
                     property.SetMethod?.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal);
                if (!isRoot && !setterAccessible)
                    AddSymbolDiagnostic(diagnostics, "dependency.property_not_assignable",
                        $"Dependency property '{property.ToDisplayString(TypeDisplayFormat)}' must have a public setter for generated property injection.",
                        GenerationAnalysisDiagnosticKind.UnsupportedDependency, property, projectDirectory);
                string? dependencyName = GetStringArgument(dependencyAttribute, 0) ?? GetNamedString(dependencyAttribute, "Name");
                children.Add(BuildDependency(property.Type, property.Name, true, dependencyName, isRoot: false, depth + 1));
            }

            if (!isRoot)
            {
                var constructor = SelectConstructor(type, diagnostics, projectDirectory);
                if (constructor is null && type.InstanceConstructors.Any(candidate => !candidate.IsImplicitlyDeclared))
                    AddSymbolDiagnostic(diagnostics, "dependency.constructor_unavailable",
                        $"Type '{type.ToDisplayString(TypeDisplayFormat)}' has no public or project-accessible constructor for generated dependency injection.",
                        GenerationAnalysisDiagnosticKind.UnsupportedDependency, type, projectDirectory);
                if (constructor is not null)
                {
                    foreach (var parameter in constructor.Parameters)
                    {
                        var dependencyAttribute = parameter.GetAttributes()
                            .FirstOrDefault(a => HasAttribute(a, DependencyAttributeName));
                        string? dependencyName = dependencyAttribute is null ? null :
                            GetStringArgument(dependencyAttribute, 0) ?? GetNamedString(dependencyAttribute, "Name");
                        children.Add(BuildDependency(parameter.Type, parameter.Name, false, dependencyName,
                            isRoot: false, depth + 1));
                    }
                }
            }

            path.RemoveAt(path.Count - 1);
            active.Remove(type);
            var node = new GenerationDependencyNode(
                type.ToDisplayString(TypeDisplayFormat),
                type.ToDisplayString(TypeDisplayFormat),
                memberName,
                false,
                false,
                false,
                false,
                null,
                null,
                children.ToImmutable(),
                IsDisposable: type.AllInterfaces.Any(i =>
                    i.ToDisplayString() == "System.IDisposable"));
            completed[type] = node;
            return node;
        }

        private GenerationDependencyNode BuildDependency(
            ITypeSymbol requestedType,
            string memberName,
            bool isProperty,
            string? dependencyName,
            bool isRoot,
            int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string requestedName = requestedType.ToDisplayString(TypeDisplayFormat);
            if (ContainsErrorType(requestedType))
            {
                foreach (var errorType in GetErrorTypes(requestedType))
                    AddTypeDiagnostic(diagnostics, errorType, projectDirectory, expectedGeneratedNames,
                        "dependency.unresolved_type",
                        $"Injected dependency '{memberName}' has an unresolved type '{requestedName}'.");
                return new(requestedName, null, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            }

            var serviceProvider = compilation.GetTypeByMetadataName("System.IServiceProvider");
            if (serviceProvider is not null && SymbolEqualityComparer.Default.Equals(requestedType, serviceProvider))
                return new(requestedName, requestedName, memberName, isProperty, true, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);

            if (requestedType is not INamedTypeSymbol requestedNamed)
            {
                AddSymbolDiagnostic(diagnostics, "dependency.unsupported_type",
                    $"Injected dependency '{memberName}' uses unsupported type '{requestedName}'.",
                    GenerationAnalysisDiagnosticKind.UnsupportedDependency, requestedType, projectDirectory);
                return new(requestedName, null, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            }

            var providerResult = ResolveProvider(requestedType, dependencyName);
            if (providerResult.Ambiguous)
                return new(requestedName, null, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            if (requestedNamed.ContainingType is not null)
            {
                var nestedResolved = providerResult.Provider is null
                    ? ResolveImplementation(requestedNamed, memberName) : requestedNamed;
                AddSymbolDiagnostic(diagnostics, "dependency.nested_type_unsupported",
                    $"Injected dependency '{memberName}' uses nested type '{requestedName}', which is not supported by plugin generation.",
                    GenerationAnalysisDiagnosticKind.UnsupportedDependency, requestedNamed, projectDirectory);
                return new(requestedName, nestedResolved?.ToDisplayString(TypeDisplayFormat), memberName, isProperty,
                    false, false, false, providerResult.Provider?.PropertyName, dependencyName,
                    ImmutableArray<GenerationDependencyNode>.Empty);
            }

            if (providerResult.Provider is not null)
                return new(requestedName, requestedName,
                    memberName, isProperty, false, false, false, providerResult.Provider.PropertyName, dependencyName,
                    ImmutableArray<GenerationDependencyNode>.Empty);

            if (requestedType.SpecialType == SpecialType.System_String)
            {
                AddSymbolDiagnostic(diagnostics, "dependency.string_provider_required",
                    $"String dependency '{memberName}' must be exposed by an explicit [DependencyProvider] property. " +
                    "Plugin constructor configuration is supplied by Dataverse and is not automatically injected into downstream services.",
                    GenerationAnalysisDiagnosticKind.UnsupportedDependency, requestedType, projectDirectory);
                return new(requestedName, null, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            }

            if (requestedName.StartsWith("Microsoft.Xrm.Sdk.", StringComparison.Ordinal))
                return new(requestedName, requestedName, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);

            if (requestedNamed.SpecialType != SpecialType.None || requestedNamed.IsValueType)
            {
                AddSymbolDiagnostic(diagnostics, "dependency.unsupported_type",
                    $"Injected dependency '{memberName}' uses unsupported value type '{requestedName}'. " +
                    "Expose it through a matching [DependencyProvider] property.",
                    GenerationAnalysisDiagnosticKind.UnsupportedDependency, requestedNamed, projectDirectory);
                return new(requestedName, null, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            }

            var resolved = ResolveImplementation(requestedNamed, memberName);
            if (resolved is null)
                return new(requestedName, null, memberName, isProperty, false, false, false,
                    null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            if (active.Contains(resolved))
            {
                int start = path.FindIndex(candidate => SymbolEqualityComparer.Default.Equals(candidate, resolved));
                var cycle = path.Skip(Math.Max(0, start)).Append(resolved)
                    .Select(candidate => candidate.ToDisplayString(TypeDisplayFormat));
                AddSymbolDiagnostic(diagnostics, "dependency.cycle",
                    "Dependency cycle detected: " + string.Join(" -> ", cycle) + ".",
                    GenerationAnalysisDiagnosticKind.DependencyCycle, resolved, projectDirectory);
                return new(requestedName, resolved.ToDisplayString(TypeDisplayFormat), memberName, isProperty,
                    false, false, true, null, dependencyName, ImmutableArray<GenerationDependencyNode>.Empty);
            }

            var child = BuildType(resolved, memberName, isRoot, depth);
            return child with
            {
                RequestedTypeName = requestedName,
                ResolvedTypeName = resolved.ToDisplayString(TypeDisplayFormat),
                MemberName = memberName,
                IsProperty = isProperty,
                ProvidedByProperty = null,
                ProvidedByName = dependencyName,
                IsConstructible = true
            };
        }

        private INamedTypeSymbol? ResolveImplementation(INamedTypeSymbol requestedType, string memberName)
        {
            bool needsMapping = requestedType.TypeKind == TypeKind.Interface || requestedType.IsAbstract;
            if (!implementationMap.TryGetValue(requestedType, out var candidates) || candidates.Count == 0)
            {
                if (needsMapping)
                {
                    AddSymbolDiagnostic(diagnostics, "dependency.implementation_missing",
                        $"Dependency '{memberName}' of type '{requestedType.ToDisplayString(TypeDisplayFormat)}' " +
                        "has no concrete implementation. Add an implementation or a matching [DependencyProvider] property.",
                        GenerationAnalysisDiagnosticKind.InvalidDeclaration, requestedType, projectDirectory);
                    return null;
                }
                return requestedType;
            }
            if (candidates.Count == 1)
                return candidates[0];
            AddSymbolDiagnostic(diagnostics, "dependency.ambiguous_implementation",
                $"Dependency '{memberName}' of type '{requestedType.ToDisplayString(TypeDisplayFormat)}' has multiple " +
                "project implementations: " + string.Join(", ", candidates.Select(c => c.ToDisplayString(TypeDisplayFormat))
                    .Order(StringComparer.Ordinal)) + ". Add a provider property or reduce the implementations.",
                GenerationAnalysisDiagnosticKind.InvalidDeclaration, requestedType, projectDirectory);
            return null;
        }

        private ProviderResolution ResolveProvider(ITypeSymbol type, string? name)
        {
            var matches = providers.Where(provider =>
            {
                var property = FindProperty(provider.PropertyName);
                return property is not null && SymbolEqualityComparer.Default.Equals(property.Type, type);
            }).ToArray();
            if (!string.IsNullOrEmpty(name))
            {
                var exact = matches.Where(provider =>
                    string.Equals(provider.Name, name, StringComparison.Ordinal)).ToArray();
                if (exact.Length == 1)
                    return new(exact[0], false);
                if (exact.Length > 1)
                    return Ambiguous();
            }
            var unnamed = matches.Where(provider => provider.Name is null).ToArray();
            if (unnamed.Length == 1)
                return new(unnamed[0], false);
            if (unnamed.Length > 1 || (unnamed.Length == 0 && matches.Length > 1))
                return Ambiguous();
            return new(matches.Length == 1 ? matches[0] : null, false);

            ProviderResolution Ambiguous()
            {
                AddSymbolDiagnostic(diagnostics, "dependency.provider_ambiguous",
                    $"Dependency of type '{type.ToDisplayString(TypeDisplayFormat)}' has multiple matching " +
                    $"[DependencyProvider] properties{(string.IsNullOrEmpty(name) ? "" : $" for name '{name}'")}: " +
                    string.Join(", ", matches.Select(provider =>
                        $"{provider.PropertyName}{(provider.Name is null ? "" : $" (\"{provider.Name}\")")}")
                        .Order(StringComparer.Ordinal)) + ". Specify one unique provider name.",
                    GenerationAnalysisDiagnosticKind.InvalidDeclaration,
                    pluginType, projectDirectory);
                return new(null, true);
            }

            IPropertySymbol? FindProperty(string propertyName)
            {
                for (var current = pluginType; current is not null; current = current.BaseType)
                {
                    var property = current.GetMembers(propertyName).OfType<IPropertySymbol>().FirstOrDefault();
                    if (property is not null)
                        return property;
                }
                return null;
            }
        }

        private static IEnumerable<IPropertySymbol> EnumerateDependencyProperties(INamedTypeSymbol type)
        {
            var hierarchy = new Stack<INamedTypeSymbol>();
            for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object;
                 current = current.BaseType)
                hierarchy.Push(current);
            var result = new List<IPropertySymbol>();
            var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
            while (hierarchy.TryPop(out var current))
            {
                foreach (var property in current.GetMembers().OfType<IPropertySymbol>()
                             .OrderBy(GetSourcePathKey, StringComparer.Ordinal).ThenBy(GetSourceSpanStart))
                {
                    if (!HasAttribute(property.GetAttributes(), DependencyAttributeName))
                        continue;
                    if (indexes.TryGetValue(property.Name, out int index))
                        result[index] = property;
                    else
                    {
                        indexes.Add(property.Name, result.Count);
                        result.Add(property);
                    }
                }
            }
            return result;
        }

        private IMethodSymbol? SelectConstructor(
            INamedTypeSymbol type, List<GenerationAnalysisDiagnostic> diagnostics, string projectDirectory)
        {
            var constructors = type.InstanceConstructors
                .Where(constructor => constructor.DeclaredAccessibility == Accessibility.Public ||
                    (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly) &&
                     constructor.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal))
                .OrderBy(GetSourcePathKey, StringComparer.Ordinal)
                .ThenBy(GetSourceSpanStart)
                .ToArray();
            if (constructors.Length == 0)
                return null;
            var marked = constructors.Where(constructor =>
                HasAttribute(constructor.GetAttributes(), DependencyConstructorAttributeName)).ToArray();
            if (marked.Length > 1)
            {
                AddSymbolDiagnostic(diagnostics, "dependency.constructor_ambiguous",
                    $"Type '{type.ToDisplayString(TypeDisplayFormat)}' has multiple constructors marked [DependencyConstructor].",
                    GenerationAnalysisDiagnosticKind.InvalidDeclaration, type, projectDirectory);
                return null;
            }
            return marked.Length == 1 ? marked[0] : constructors[0];
        }

        private sealed record ProviderResolution(
            GenerationDependencyProvider? Provider, bool Ambiguous);

        private static GenerationDependencyNode EmptyNode(
            INamedTypeSymbol type, string? memberName, bool isProperty, bool isCycleEdge) =>
            new(type.ToDisplayString(TypeDisplayFormat), type.ToDisplayString(TypeDisplayFormat),
                memberName, isProperty, false, false, isCycleEdge, null, null,
                ImmutableArray<GenerationDependencyNode>.Empty);
    }

    private static Dictionary<ITypeSymbol, List<INamedTypeSymbol>> BuildImplementationMap(
        Compilation compilation,
        CancellationToken cancellationToken,
        Action<string>? record = null,
        Action<string, double, long>? measure = null)
    {
        var result = new Dictionary<ITypeSymbol, List<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
        var assemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default) { compilation.Assembly };
        foreach (var reference in compilation.References)
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
                assemblies.Add(assembly);

        double referencedMilliseconds = 0;
        long referencedBytes = 0;
        foreach (var assembly in assemblies.OrderBy(a => a.Identity.ToString(), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool isReference = !SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly);
            if (isReference &&
                (assembly.Name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                 assembly.Name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)))
                continue;
            long start = measure is not null && isReference ? Stopwatch.GetTimestamp() : 0;
            long bytes = measure is not null && isReference ? GC.GetTotalAllocatedBytes(true) : 0;
            foreach (var type in EnumerateNamedTypes(assembly.GlobalNamespace))
            {
                if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic)
                    continue;
                foreach (var abstraction in type.AllInterfaces)
                    Add(abstraction, type);
                for (var baseType = type.BaseType;
                     baseType is { SpecialType: not SpecialType.System_Object };
                     baseType = baseType.BaseType)
                    if (baseType.TypeKind == TypeKind.Class && baseType.IsAbstract)
                        Add(baseType, type);
            }
            if (measure is not null && isReference)
            {
                referencedMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                referencedBytes += GC.GetTotalAllocatedBytes(true) - bytes;
            }
        }
        measure?.Invoke("implementation-map-referenced-assemblies", referencedMilliseconds, referencedBytes);
        record?.Invoke("implementation-map-source-and-references");

        return result;

        void Add(ITypeSymbol abstraction, INamedTypeSymbol implementation)
        {
            if (!result.TryGetValue(abstraction, out var candidates))
            {
                candidates = [];
                result.Add(abstraction, candidates);
            }
            if (!candidates.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, implementation)))
                candidates.Add(implementation);
        }
    }

    private static ImmutableArray<GenerationImplementationMapping> CreateImplementationMappings(
        Dictionary<ITypeSymbol, List<INamedTypeSymbol>> implementationMap) =>
        implementationMap
            .Where(entry => entry.Key is INamedTypeSymbol)
            .OrderBy(entry => entry.Key.ToDisplayString(TypeDisplayFormat), StringComparer.Ordinal)
            .Select(entry => new GenerationImplementationMapping(
                entry.Key.ToDisplayString(TypeDisplayFormat),
                entry.Value.Select(candidate => candidate.ToDisplayString(TypeDisplayFormat))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray()))
            .ToImmutableArray();

    private static IEnumerable<IPropertySymbol> EnumeratePropertiesIncludingBase(INamedTypeSymbol type)
    {
        var hierarchy = new Stack<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            hierarchy.Push(current);
        var properties = new List<IPropertySymbol>();
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        while (hierarchy.TryPop(out var current))
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>()
                         .OrderBy(GetSourcePathKey, StringComparer.Ordinal).ThenBy(GetSourceSpanStart))
            {
                if (indexes.TryGetValue(property.Name, out int index))
                    properties[index] = property;
                else
                {
                    indexes.Add(property.Name, properties.Count);
                    properties.Add(property);
                }
            }
        }
        return properties;
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateNamedTypes(INamespaceSymbol root)
    {
        var stack = new Stack<INamespaceOrTypeSymbol>();
        stack.Push(root);
        while (stack.TryPop(out var current))
        {
            if (current is INamespaceSymbol ns)
            {
                foreach (var childType in ns.GetTypeMembers().OrderByDescending(t => t.MetadataName, StringComparer.Ordinal))
                    stack.Push(childType);
                foreach (var childNamespace in ns.GetNamespaceMembers().OrderByDescending(n => n.Name, StringComparer.Ordinal))
                    stack.Push(childNamespace);
            }
            else if (current is INamedTypeSymbol type)
            {
                yield return type;
                foreach (var nested in type.GetTypeMembers().OrderByDescending(t => t.MetadataName, StringComparer.Ordinal))
                    stack.Push(nested);
            }
        }
    }

    private static GenerationMetadataRequirements DeriveMetadataRequirements(
        ImmutableArray<GenerationEntityDeclaration> entities,
        ImmutableArray<GenerationPluginDeclaration> plugins)
    {
        var requirements = new List<GenerationMetadataRequirements>();
        const DataverseTableFields tableFields =
            DataverseTableFields.SchemaName | DataverseTableFields.DisplayName | DataverseTableFields.Description |
            DataverseTableFields.PrimaryIdAttribute |
            DataverseTableFields.PrimaryNameAttribute | DataverseTableFields.EntitySetName |
            DataverseTableFields.LogicalCollectionName;
        const DataverseAttributeFields attributeFields =
            DataverseAttributeFields.LogicalName | DataverseAttributeFields.SchemaName |
            DataverseAttributeFields.AttributeType | DataverseAttributeFields.AttributeTypeName |
            DataverseAttributeFields.AttributeOf | DataverseAttributeFields.DisplayName |
            DataverseAttributeFields.Description | DataverseAttributeFields.IsPrimaryId |
            DataverseAttributeFields.IsPrimaryName | DataverseAttributeFields.IsValidForRead |
            DataverseAttributeFields.IsValidForCreate | DataverseAttributeFields.IsValidForUpdate |
            DataverseAttributeFields.IsLogical | DataverseAttributeFields.RequiredLevel |
            DataverseAttributeFields.MaxLength | DataverseAttributeFields.Targets |
            DataverseAttributeFields.AutoNumberFormat | DataverseAttributeFields.OptionSet;

        var tableRequirements = new List<GenerationEntityMetadataRequirement>();
        foreach (var entity in entities)
            tableRequirements.Add(new(entity.LogicalName, tableFields, attributeFields,
                entity.AttributeNames.IsEmpty ? null : entity.AttributeNames));
        var messages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in plugins)
        {
            foreach (var step in plugin.Steps)
            {
                if (!string.IsNullOrWhiteSpace(step.MessageName))
                    messages.Add(step.MessageName);
                if (string.IsNullOrWhiteSpace(step.PrimaryEntityName))
                    continue;
                var names = new List<string>();
                AddNames(step.FilteringAttributes, names);
                foreach (var image in step.Images)
                    AddNames(image.Attributes, names);
                tableRequirements.Add(new(step.PrimaryEntityName, tableFields, attributeFields,
                    names.Count == 0 ? null : names.Distinct(StringComparer.OrdinalIgnoreCase)
                        .Order(StringComparer.OrdinalIgnoreCase).ToArray()));
            }
            if (plugin.CustomApi is { } api)
            {
                AddTable(api.BoundEntityLogicalName);
                foreach (var property in api.RequestParameters)
                    AddTable(property.LogicalEntityName);
                foreach (var property in api.ResponseProperties)
                    AddTable(property.LogicalEntityName);
            }
        }
        requirements.Add(new(tableRequirements, messages));
        return GenerationMetadataRequirements.Merge(requirements);

        void AddTable(string? logicalName)
        {
            if (string.IsNullOrWhiteSpace(logicalName))
                return;
            tableRequirements.Add(new(logicalName,
                DataverseTableFields.EntitySetName | DataverseTableFields.PrimaryIdAttribute,
                DataverseAttributeFields.None));
        }

        static void AddNames(string? raw, List<string> names)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            names.AddRange(raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
    }

    private static string ComputeFingerprint(
        string targetFramework,
        string languageVersion,
        string nullableContext,
        ImmutableArray<string> preprocessorSymbols,
        object references,
        GenerationAssemblyModel assembly,
        ImmutableArray<GenerationEntityDeclaration> entities,
        ImmutableArray<GenerationPluginDeclaration> plugins,
        ImmutableArray<GenerationImplementationMapping> implementationMappings)
    {
        var normalized = new
        {
            Version = 1,
            TargetFramework = targetFramework,
            LanguageVersion = languageVersion,
            NullableContext = nullableContext,
            PreprocessorSymbols = preprocessorSymbols,
            References = references,
            AssemblyName = assembly.Name,
            AssemblyVersion = assembly.Version,
            AssemblyPublicKeyToken = assembly.PublicKeyToken,
            Assembly = assembly.Attributes.Select(CanonicalAttribute).ToArray(),
            Entities = entities.Select(entity => new
            {
                entity.LogicalName,
                entity.AttributeNames,
                entity.BaseTypeName,
                Attributes = entity.Attributes.Select(CanonicalAttribute).ToArray(),
                entity.SourcePath
            }).ToArray(),
            Plugins = plugins.Select(plugin => new
            {
                plugin.TypeName,
                plugin.Namespace,
                plugin.BaseTypeName,
                plugin.BaseTypeMethodNames,
                NullableContexts = plugin.NullableContexts
                    .Select(context => new { context.SourcePath, context.AnnotationsEnabled }).ToArray(),
                Attributes = plugin.Attributes.Select(CanonicalAttribute).ToArray(),
                Steps = plugin.Steps.Select(step => new
                {
                    step.MessageName,
                    step.PrimaryEntityName,
                    step.FilteringAttributes,
                    Attributes = step.Attributes.Select(CanonicalAttribute).ToArray(),
                    Images = step.Images.Select(image => new
                    {
                        image.ImageType,
                        image.MessagePropertyName,
                        image.Name,
                        image.EntityAlias,
                        image.Attributes,
                        AttributeData = image.AttributesData.Select(CanonicalAttribute).ToArray(),
                        image.SourcePath
                    }).ToArray(),
                    step.SourcePath
                }).ToArray(),
                CustomApi = plugin.CustomApi is { } api ? new
                {
                    api.UniqueName,
                    api.Name,
                    api.DisplayName,
                    api.Description,
                    api.RequestTypeName,
                    api.ResponseTypeName,
                    api.BoundEntityLogicalName,
                    api.IsFunction,
                    api.IsPrivate,
                    api.ExecutePrivilegeName,
                    RequestParameters = api.RequestParameters.Select(CanonicalProperty).ToArray(),
                    ResponseProperties = api.ResponseProperties.Select(CanonicalProperty).ToArray(),
                    Attributes = api.Attributes.Select(CanonicalAttribute).ToArray(),
                    api.SourcePath
                } : null,
                plugin.DependencyProviders,
                plugin.DependencyGraph,
                plugin.SourcePaths
            }).ToArray(),
            ImplementationMappings = implementationMappings
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, FingerprintJsonOptions);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        static object CanonicalAttribute(GenerationAttributeModel attribute) => new
        {
            attribute.MetadataName,
            attribute.ConstructorArguments,
            attribute.NamedArguments,
            attribute.SourcePath
        };

        static object CanonicalProperty(GenerationCustomApiProperty property) => new
        {
            property.Name,
            property.TypeName,
            property.CustomApiType,
            property.LogicalEntityName,
            property.IsOptional,
            Attributes = property.Attributes.Select(CanonicalAttribute).ToArray(),
            property.SourcePath
        };
    }

    private static GenerationAttributeModel ToAttributeModel(AttributeData attribute, string projectDirectory)
    {
        var location = GetLocation(attribute);
        return new(
            attribute.AttributeClass?.ToDisplayString() ?? "",
            attribute.ConstructorArguments.Select(ToTypedConstantModel).ToImmutableArray(),
            attribute.NamedArguments.OrderBy(argument => argument.Key, StringComparer.Ordinal)
                .Select(argument => new GenerationNamedArgument(argument.Key, ToTypedConstantModel(argument.Value)))
                .ToImmutableArray(),
            NormalizePath(projectDirectory, location?.SourceTree?.FilePath),
            location?.SourceSpan.Start ?? 0);
    }

    private static GenerationTypedConstant ToTypedConstantModel(TypedConstant constant)
    {
        var typeName = constant.Type?.ToDisplayString(TypeDisplayFormat);
        if (constant.Kind == TypedConstantKind.Array)
            return new("Array", typeName, null,
                constant.Values.Select(ToTypedConstantModel).ToImmutableArray());
        if (constant.Kind == TypedConstantKind.Type)
            return new("Type", typeName,
                (constant.Value as ITypeSymbol)?.ToDisplayString(TypeDisplayFormat) ??
                    Convert.ToString(constant.Value, CultureInfo.InvariantCulture),
                ImmutableArray<GenerationTypedConstant>.Empty);
        return new(constant.Kind.ToString(), typeName,
            constant.Value is null ? null : Convert.ToString(constant.Value, CultureInfo.InvariantCulture),
            ImmutableArray<GenerationTypedConstant>.Empty);
    }

    private static IEnumerable<TypeDeclarationSyntax> EnumerateTypeDeclarations(SyntaxNode root) =>
        root.DescendantNodes(descendIntoChildren: node =>
            node is not BaseMethodDeclarationSyntax and not AccessorDeclarationSyntax and
                not LocalFunctionStatementSyntax and not AnonymousFunctionExpressionSyntax)
            .OfType<TypeDeclarationSyntax>();

    private static IEnumerable<INamedTypeSymbol> EnumerateNestedTypes(INamedTypeSymbol type)
    {
        var stack = new Stack<INamedTypeSymbol>(type.GetTypeMembers().Reverse());
        while (stack.TryPop(out var nested))
        {
            yield return nested;
            foreach (var child in nested.GetTypeMembers().Reverse())
                stack.Push(child);
        }
    }

    private static ImmutableArray<AttributeData> SortAttributes(
        IEnumerable<AttributeData> attributes,
        string projectDirectory) =>
        attributes.Where(IsInputAttribute)
            .OrderBy(attribute => GetSourcePath(attribute, projectDirectory), StringComparer.Ordinal)
            .ThenBy(GetSpanStart)
            .ToImmutableArray();

    private static bool HasAttribute(IEnumerable<AttributeData> attributes, string metadataName) =>
        attributes.Any(attribute => HasAttribute(attribute, metadataName));

    private static bool HasAttribute(AttributeData attribute, string metadataName) =>
        IsInputAttribute(attribute) &&
        string.Equals(attribute.AttributeClass?.ToDisplayString(), metadataName, StringComparison.Ordinal);

    private static bool IsInputAttribute(AttributeData attribute) =>
        attribute.ApplicationSyntaxReference?.SyntaxTree.FilePath is not { } path || !IsGeneratedDocument(path);

    private static string? GetEnumConstantName(TypedConstant constant)
    {
        if (constant.Type is not INamedTypeSymbol enumType)
            return null;
        return enumType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, constant.Value))?.Name;
    }

    private static string? GetStringArgument(AttributeData attribute, int index) =>
        index < attribute.ConstructorArguments.Length
            ? attribute.ConstructorArguments[index].Value as string : null;

    private static string? GetNamedString(AttributeData attribute, string key) =>
        attribute.NamedArguments.FirstOrDefault(argument => argument.Key == key).Value.Value as string;

    private static string? GetNamedString(
        ImmutableArray<AttributeData> attributes,
        string attributeName,
        string key)
    {
        var attribute = attributes.FirstOrDefault(candidate => HasAttribute(candidate, attributeName));
        return attribute is null ? null : GetNamedString(attribute, key);
    }

    private static bool? GetNamedBoolean(AttributeData attribute, string key) =>
        attribute.NamedArguments.FirstOrDefault(argument => argument.Key == key).Value.Value as bool?;

    private static string? GetNamedEnumValue(AttributeData attribute, string key)
    {
        var constant = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == key).Value;
        return constant.Kind == TypedConstantKind.Enum
            ? GetEnumConstantName(constant)
            : constant.Value is null ? null : Convert.ToString(constant.Value, CultureInfo.InvariantCulture);
    }

    private static bool? GetNamedBoolean(
        ImmutableArray<AttributeData> attributes,
        string attributeName,
        string key)
    {
        var attribute = attributes.FirstOrDefault(candidate => HasAttribute(candidate, attributeName));
        return attribute is null ? null : GetNamedBoolean(attribute, key);
    }

    private static string? GetNamedTypeArgument(AttributeData attribute, string key)
    {
        var argument = attribute.NamedArguments.FirstOrDefault(candidate => candidate.Key == key).Value;
        return argument.Value is ITypeSymbol type ? type.ToDisplayString(TypeDisplayFormat) : null;
    }

    private static void FindErrorTypes(TypedConstant constant, Action<IErrorTypeSymbol> report)
    {
        if (constant.Value is IErrorTypeSymbol error)
            report(error);
        else if (constant.Value is ITypeSymbol type)
            FindErrorTypes(type, report);
        if (constant.Kind == TypedConstantKind.Array)
            foreach (var element in constant.Values)
                FindErrorTypes(element, report);
    }

    private static void FindErrorTypes(ITypeSymbol type, Action<IErrorTypeSymbol> report)
    {
        if (type is IErrorTypeSymbol error)
            report(error);
        if (type is IArrayTypeSymbol array)
            FindErrorTypes(array.ElementType, report);
        if (type is INamedTypeSymbol named)
        {
            if (named.ContainingType is not null)
                FindErrorTypes(named.ContainingType, report);
            foreach (var argument in named.TypeArguments)
                FindErrorTypes(argument, report);
        }
    }

    private static bool ContainsErrorType(ITypeSymbol type) => GetErrorTypes(type).Any();

    private static IEnumerable<IErrorTypeSymbol> GetErrorTypes(ITypeSymbol type)
    {
        var errors = new List<IErrorTypeSymbol>();
        FindErrorTypes(type, errors.Add);
        return errors;
    }

    private static void AddTypeDiagnostic(
        List<GenerationAnalysisDiagnostic> diagnostics,
        IErrorTypeSymbol error,
        string projectDirectory,
        HashSet<string> expectedGeneratedNames,
        string code,
        string message)
    {
        var kind = expectedGeneratedNames.Contains(error.Name)
            ? GenerationAnalysisDiagnosticKind.MissingGeneratedPrerequisite
            : GenerationAnalysisDiagnosticKind.InvalidDeclaration;
        AddSymbolDiagnostic(diagnostics, code, message, kind, error, projectDirectory);
    }

    private static void AddDiagnostic(
        List<GenerationAnalysisDiagnostic> diagnostics,
        string code,
        string message,
        GenerationAnalysisDiagnosticKind kind,
        AttributeData attribute,
        string projectDirectory)
    {
        var location = GetLocation(attribute);
        AddDiagnostic(diagnostics, code, message, kind, location, projectDirectory);
    }

    private static void AddSymbolDiagnostic(
        List<GenerationAnalysisDiagnostic> diagnostics,
        string code,
        string message,
        GenerationAnalysisDiagnosticKind kind,
        ISymbol symbol,
        string projectDirectory) =>
        AddDiagnostic(diagnostics, code, message, kind, symbol.Locations.FirstOrDefault(), projectDirectory);

    private static void AddDiagnostic(
        List<GenerationAnalysisDiagnostic> diagnostics,
        string code,
        string message,
        GenerationAnalysisDiagnosticKind kind,
        Location? location,
        string projectDirectory)
    {
        var line = location?.GetLineSpan();
        diagnostics.Add(new(code, message, kind,
            NormalizePath(projectDirectory, line?.Path),
            line?.StartLinePosition.Line + 1));
    }

    private static Location? GetLocation(AttributeData attribute) =>
        attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ??
        attribute.AttributeClass?.Locations.FirstOrDefault();

    private static string? GetSourcePath(AttributeData attribute, string projectDirectory) =>
        NormalizePath(projectDirectory, GetLocation(attribute)?.SourceTree?.FilePath);

    private static int GetSpanStart(AttributeData attribute) =>
        GetLocation(attribute)?.SourceSpan.Start ?? 0;

    private static string NormalizePath(string projectDirectory, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        string fullPath = Path.GetFullPath(path);
        string relativePath = Path.GetRelativePath(projectDirectory, fullPath);
        return relativePath.Replace('\\', '/');
    }

    private static bool IsNullableAnnotationsEnabled(SemanticModel semanticModel, int position) =>
        (semanticModel.GetNullableContext(position) & NullableContext.AnnotationsEnabled) != 0;

    private static bool IsGeneratedDocument(string path)
    {
        string fileName = Path.GetFileName(path);
        return fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToExpectedEntityTypeName(string logicalName)
    {
        var builder = new StringBuilder(logicalName.Length);
        bool capitalize = true;
        foreach (char c in logicalName)
        {
            if (!char.IsLetterOrDigit(c))
            {
                capitalize = true;
                continue;
            }
            builder.Append(capitalize ? char.ToUpperInvariant(c) : c);
            capitalize = false;
        }
        return builder.ToString();
    }

    private static string GetSourcePathKey(ISymbol symbol) =>
        symbol.Locations.FirstOrDefault(location => location.IsInSource)?.SourceTree?.FilePath ?? "";

    private static int GetSourceSpanStart(ISymbol symbol) =>
        symbol.Locations.FirstOrDefault(location => location.IsInSource)?.SourceSpan.Start ?? 0;

    private sealed record TypeSite(
        TypeDeclarationSyntax Declaration,
        SemanticModel SemanticModel,
        string Path,
        bool NullableAnnotationsEnabled);
}
