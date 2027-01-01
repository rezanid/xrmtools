using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using XrmTools.CodeGeneration;
using XrmTools.Meta.Attributes.SourceGenerator;

namespace XrmTools.Cli.Tests;

public sealed class ProjectContextTests
{
    [Fact]
    public void IncompatibleSdkHostArchitectureIsReportedBeforeRegistration()
    {
        var lines = new[] { ".NET SDK:", "Host:", "Architecture: arm64" };
        var error = Assert.Throws<InvalidOperationException>(() =>
            ProjectContextLoader.ValidateSdkHostArchitecture(lines, Architecture.X64));
        Assert.Contains("x64", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SdkHostIsResolvedFromPathRatherThanTheBundledRuntime()
    {
        using var fixture = new ProjectFixture(false);
        var directory = Path.GetDirectoryName(fixture.ProjectPath)!;
        var sdkDirectory = Directory.CreateDirectory(Path.Combine(directory, "sdk-host")).FullName;
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var sdkHost = Path.Combine(sdkDirectory, executable);
        File.WriteAllText(sdkHost, "");
        var path = string.Join(Path.PathSeparator, Path.Combine(directory, "missing"), sdkDirectory);
        Assert.Equal(sdkHost, ProjectContextLoader.FindDotnetHost(directory, path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadsEvaluatedContextAndActualAttributeGenerator(bool classic)
    {
        if (classic && !OperatingSystem.IsWindows())
            return;

        using var fixture = new ProjectFixture(classic);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        var options = Assert.IsType<CSharpParseOptions>(context.Project.ParseOptions);
        Assert.Equal(classic ? LanguageVersion.CSharp13 : LanguageVersion.CSharp10, options.LanguageVersion);
        Assert.Equal(classic ? NullableContextOptions.Enable : NullableContextOptions.Disable,
            compilation.Options.NullableContextOptions);
        Assert.Contains("FIXTURE_INHERITED", options.PreprocessorSymbolNames);
        Assert.Equal(classic, context.GenerationEnabled);
        var pluginAttribute = compilation.GetTypeByMetadataName("XrmTools.Meta.Attributes.PluginAttribute");
        Assert.NotNull(pluginAttribute);
        Assert.Equal(classic ? Accessibility.Public : Accessibility.Internal, pluginAttribute.DeclaredAccessibility);
        Assert.NotNull(compilation.GetTypeByMetadataName("XrmTools.DependencyScope`1"));
        var plugin = compilation.GetTypeByMetadataName("Fixture.Plugin");
        Assert.NotNull(plugin);
        Assert.Contains(plugin.GetAttributes(), a => a.AttributeClass?.Name == "PluginAttribute");
        Assert.Contains(plugin.GetAttributes(), a => a.AttributeClass?.Name == "StepAttribute");
        Assert.NotNull(compilation.GetTypeByMetadataName("Fixture.ConditionalType"));
        Assert.NotEmpty(await context.Project.GetSourceGeneratedDocumentsAsync());

        var fetch = await FetchGeneration.AnalyzeAsync(
            "<fetch><entity name='account'><filter><condition attribute='name' operator='eq' value='{{company:Contoso}}'/></filter></entity></fetch>");
        Assert.NotNull(fetch.Value);
        var template = FetchTemplateResolver.Resolve(new FileTemplateContentSource(),
            Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "Accounts.fetch"), null, null, null, null);
        Assert.NotNull(template.Value);
        var fetchOutput = FetchGeneration.Render(fetch.Value, template.Value, new("Fixture", "Accounts", ""));
        Assert.NotNull(fetchOutput.Value);
        var sqlInput = SqlGeneration.Analyze("SELECT TOP (1) name FROM account", SqlGenerationMode.Local);
        Assert.NotNull(sqlInput.Value);
        var sqlModel = await SqlGeneration.PrepareAsync(sqlInput.Value);
        Assert.NotNull(sqlModel.Value);
        var sqlOutput = SqlGeneration.Render(sqlModel.Value, "Accounts", "Fixture");
        Assert.NotNull(sqlOutput.Value);
        var withGenerated = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(fetchOutput.Value, options),
            CSharpSyntaxTree.ParseText(sqlOutput.Value, options));
        var generationErrors = withGenerated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(generationErrors.Length == 0, string.Join(Environment.NewLine, generationErrors.Select(d => d.ToString())));

        var document = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        var diskText = await File.ReadAllTextAsync(document.FilePath!);
        context.UpdateDocument(document.FilePath!, diskText.Replace("\"Create\"", "\"Update\""));
        var updated = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
        var step = updated.GetTypeByMetadataName("Fixture.Plugin")!.GetAttributes()
            .Single(a => a.AttributeClass?.Name == "StepAttribute");
        Assert.Equal("Update", step.ConstructorArguments[0].Value);
        Assert.Equal(diskText, await File.ReadAllTextAsync(document.FilePath!));
    }

    [Fact]
    public async Task AnalyzesProjectDeclarationsOnceAndKeepsMissingGeneratedPrerequisitesDistinct()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        var pluginDocument = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        const string source = """
            #nullable enable
            using Meta = XrmTools.Meta.Attributes;
            [assembly: Meta.Entity("account", AttributeNames = "accountnumber, name",
                BaseType = typeof(Microsoft.Xrm.Sdk.Entity))]
            namespace Fixture;

            [Meta.Plugin]
            [Meta.Step("Create", "account", "name", Meta.Stages.PostOperation, Meta.ExecutionMode.Synchronous)]
            [Meta.Image(Meta.ImageTypes.PreImage, "name")]
            [Meta.CustomApi("test_api", Name = "TestApi", DisplayName = "Test API")]
            public partial class Plugin : Service
            {
                public void Execute()
                {
                    _ = 1;
                }

                [Meta.CustomApiRequest]
                public class Request : RequestBase
                {
                    public string? OptionalText { get; set; }
                }

                public class RequestBase
                {
                    [Meta.CustomApiRequestParameter(LogicalEntityName = "contact")]
                    public Account Target { get; set; } = null!;
                }

                [Meta.CustomApiResponse]
                public class Response
                {
                    public int Result { get; set; }
                }
            }
            """;
        context.UpdateDocument(pluginDocument.FilePath!, source);
        var serviceDocument = Assert.Single(context.Project.Documents.Where(d => d.Name == "Service.cs"));
        context.UpdateDocument(serviceDocument.FilePath!, """
            #nullable disable
            namespace Fixture;
            public class Service { }
            public partial class Plugin
            {
                public void FromOtherPart() { }
            }
            """);
        var rawPlugin = (await context.GetCompilationAsync())!.GetTypeByMetadataName("Fixture.Plugin")!;
        var rawStep = Assert.Single(rawPlugin.GetAttributes(), a => a.AttributeClass?.Name == "StepAttribute");
        Assert.Equal("Create", rawStep.ConstructorArguments[0].Value);

        var first = await context.AnalyzeDeclarationsAsync();
        var cached = await context.AnalyzeDeclarationsAsync();
        Assert.Same(first, cached);
        Assert.Equal(context.Project.Documents.Count(), first.DocumentsAnalyzed);
        Assert.Single(first.Entities);
        Assert.Equal("Microsoft.Xrm.Sdk.Entity", first.Entities[0].BaseTypeName);
        var plugin = Assert.Single(first.Plugins);
        Assert.Equal("Fixture.Plugin", plugin.TypeName);
        Assert.Equal(["Plugin.cs", "Service.cs"], plugin.SourcePaths);
        Assert.Contains(plugin.NullableContexts, nullable => nullable.AnnotationsEnabled);
        Assert.Contains(plugin.NullableContexts, nullable => !nullable.AnnotationsEnabled);
        Assert.Equal("Create", plugin.Steps[0].MessageName);
        Assert.Equal("PreImage", plugin.Steps[0].Images[0].ImageType);
        Assert.Equal("PreImage", plugin.Steps[0].Images[0].Name);
        Assert.Equal("String", plugin.CustomApi!.RequestParameters[1].CustomApiType);
        Assert.True(plugin.CustomApi.RequestParameters[1].IsOptional);
        Assert.Contains(first.Diagnostics, d =>
            d.Code == "custom_api.unresolved_property_type" &&
            d.Kind == GenerationAnalysisDiagnosticKind.MissingGeneratedPrerequisite);
        Assert.True(first.HasMissingGeneratedPrerequisites);
        Assert.False(first.IsComplete);

        var accountRequirement = Assert.Single(first.MetadataRequirements.Entities,
            requirement => requirement.LogicalName == "account");
        Assert.Equal(["accountnumber", "name"], accountRequirement.AttributeNames);
        Assert.Contains(first.MetadataRequirements.Entities, requirement => requirement.LogicalName == "contact");
        Assert.Equal(["Create"], first.MetadataRequirements.SdkMessages);
        Assert.Single(first.ForInput("Plugin.cs").Plugins);
        Assert.Single(first.ForInput("Service.cs").Plugins);

        string fingerprint = first.Fingerprint;
        context.UpdateDocument(pluginDocument.FilePath!, source.Replace("_ = 1;", "_ = 2;", StringComparison.Ordinal));
        var bodyEdit = await context.AnalyzeDeclarationsAsync();
        Assert.NotSame(first, bodyEdit);
        Assert.Equal(first.ProjectVersion + 1, bodyEdit.ProjectVersion);
        Assert.Equal(fingerprint, bodyEdit.Fingerprint);
        Assert.Same(plugin, bodyEdit.Plugins[0]);

        context.UpdateDocument(pluginDocument.FilePath!, source.Replace("\"Create\"", "\"Update\"", StringComparison.Ordinal));
        var declarationEdit = await context.AnalyzeDeclarationsAsync();
        Assert.NotEqual(fingerprint, declarationEdit.Fingerprint);
        Assert.Equal(["Update"], declarationEdit.MetadataRequirements.SdkMessages);
        Assert.NotSame(bodyEdit.Plugins[0], declarationEdit.Plugins[0]);
    }

    [Fact]
    public async Task BodyDependentSourceGeneratorPreventsReuse()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        using var loaded = Assert.IsType<ProjectContext>(result.Context);
        var project = loaded.Project.AddAnalyzerReference(new BodySensitiveAnalyzerReference());
        using var workspace = MSBuildWorkspace.Create();
        using var context = new ProjectContext(workspace, project, loaded.TargetFramework, loaded.GenerationEnabled);
        var document = Assert.Single(project.Documents.Where(d => d.Name == "Plugin.cs"));
        const string original = """
            using XrmTools.Meta.Attributes;
            namespace Fixture {
                [Plugin]
                public class Plugin {
                    public void Execute() { int value = 1; }
                }
            }
            """;
        context.UpdateDocument(document.FilePath!, original);
        var first = await context.AnalyzeDeclarationsAsync();
        Assert.Equal("account", Assert.Single(first.Entities).LogicalName);
        context.UpdateDocument(document.FilePath!, original.Replace("value = 1", "value = 2", StringComparison.Ordinal));
        var changed = await context.AnalyzeDeclarationsAsync();
        Assert.Equal("contact", Assert.Single(changed.Entities).LogicalName);
        Assert.NotEqual(first.Fingerprint, changed.Fingerprint);
        Assert.NotSame(first.Plugins[0], changed.Plugins[0]);
    }

    [Fact]
    public async Task RelevantChangesInvalidateModelsAndUnsafeBodyChangesFallBack()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        using var context = Assert.IsType<ProjectContext>(result.Context);
        var plugin = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        var service = Assert.Single(context.Project.Documents.Where(d => d.Name == "Service.cs"));
        const string source = """
            using XrmTools.Meta.Attributes;
            namespace Fixture {
                [Plugin]
                [Step("Create", Stages.PostOperation, ExecutionMode.Synchronous)]
                public partial class Plugin : Service {
                    [Dependency] public IWorker Worker { get; set; }
                    public void Run() { int value = 1; }
                }
            }
            """;
        const string declarations = """
            using XrmTools.Meta.Attributes;
            namespace Fixture {
                public partial class Plugin { public void Other() { } }
                public class Service { }
                public interface IWorker { }
                public interface IOther { }
                public class Worker : IWorker {
                    public Worker(string config) { }
                }
            #if EXTRA
                public class Extra : IWorker { }
            #endif
            }
            """;
        context.UpdateDocument(plugin.FilePath!, source);
        context.UpdateDocument(service.FilePath!, declarations);
        _ = await context.AnalyzeDeclarationsAsync();
        var changes = new[]
        {
            (plugin.FilePath!, source.Replace("\"Create\"", "\"Update\"", StringComparison.Ordinal)),
            (service.FilePath!, declarations.Replace("public class Service", "public abstract class Service", StringComparison.Ordinal)),
            (service.FilePath!, declarations.Replace("Worker(string config)", "Worker(string secureConfig)", StringComparison.Ordinal)),
            (service.FilePath!, declarations.Replace("Worker : IWorker", "Worker : IWorker, IOther", StringComparison.Ordinal)),
            (plugin.FilePath!, source.Replace("[Dependency] public IWorker", "public IWorker", StringComparison.Ordinal)),
            (service.FilePath!, "#define EXTRA\n" + declarations)
        };
        foreach (var (path, changed) in changes)
        {
            context.UpdateDocument(plugin.FilePath!, source);
            context.UpdateDocument(service.FilePath!, declarations);
            var baseline = await context.AnalyzeDeclarationsAsync();
            context.UpdateDocument(path, changed);
            var updated = await context.AnalyzeDeclarationsAsync();
            Assert.NotSame(baseline.Plugins[0], updated.Plugins[0]);
            Assert.NotEqual(baseline.Fingerprint, updated.Fingerprint);
        }

        context.UpdateDocument(plugin.FilePath!, source);
        context.UpdateDocument(service.FilePath!, declarations);
        var before = await context.AnalyzeDeclarationsAsync();
        context.UpdateDocument(plugin.FilePath!, source.Replace("value = 1", "value = 123", StringComparison.Ordinal));
        var differentLength = await context.AnalyzeDeclarationsAsync();
        Assert.NotSame(before.Plugins[0], differentLength.Plugins[0]);
        Assert.Equal(before.Fingerprint, differentLength.Fingerprint);

        var withDirective = source.Replace("public void Run() { int value = 1; }", """
            public void Run() {
            #if FIXTURE_INHERITED
                int value = 1;
            #endif
            }
            """, StringComparison.Ordinal);
        context.UpdateDocument(plugin.FilePath!, withDirective);
        var directiveBaseline = await context.AnalyzeDeclarationsAsync();
        context.UpdateDocument(plugin.FilePath!,
            withDirective.Replace("value = 1", "value = 2", StringComparison.Ordinal));
        var directiveEdit = await context.AnalyzeDeclarationsAsync();
        Assert.NotSame(directiveBaseline.Plugins[0], directiveEdit.Plugins[0]);
        Assert.Equal(directiveBaseline.Fingerprint, directiveEdit.Fingerprint);
    }

    private sealed class BodySensitiveAnalyzerReference : AnalyzerReference
    {
        private readonly ISourceGenerator _generator = new BodySensitiveGenerator();
        public override string FullPath => "body-sensitive-test";
        public override object Id => FullPath;
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) =>
            language == LanguageNames.CSharp ? [_generator] : [];
        public override ImmutableArray<ISourceGenerator> GetGeneratorsForAllLanguages() => [_generator];
    }

#pragma warning disable RS1042 // In-process test generator, not a packaged analyzer.
    private sealed class BodySensitiveGenerator : ISourceGenerator
    {
        public void Initialize(GeneratorInitializationContext context) { }
        public void Execute(GeneratorExecutionContext context)
        {
            bool changed = context.Compilation.SyntaxTrees.Any(tree =>
                tree.FilePath.EndsWith("Plugin.cs", StringComparison.OrdinalIgnoreCase) &&
                tree.GetText(context.CancellationToken).ToString().Contains("value = 2", StringComparison.Ordinal));
            context.AddSource("GeneratedEntity.cs", SourceText.From(
                $"[assembly: XrmTools.Meta.Attributes.Entity(\"{(changed ? "contact" : "account")}\")]",
                Encoding.UTF8));
        }
#pragma warning restore RS1042
    }

    [Fact]
    public async Task ExistingGeneratedTypesResolveAndDependencyCyclesAreReportedWithPaths()
    {
        using var fixture = new ProjectFixture(false);
        fixture.AddGeneratedAccount();
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        var pluginDocument = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        context.UpdateDocument(pluginDocument.FilePath!, """
            using Meta = XrmTools.Meta.Attributes;
            [assembly: Meta.Entity("account")]
            namespace Fixture;
            [Meta.Plugin]
            [Meta.CustomApi("test_api")]
            public partial class Plugin : Service
            {
                [Meta.Dependency]
                public IFirst First { get; set; }

                [Meta.Dependency]
                public IConfig Config { get; set; }

                [Meta.CustomApiRequest]
                public class Request
                {
                    public Account Target { get; set; }
                }
            }
            public interface IFirst { }
            public interface ISecond { }
            public interface IConfig { }
            public sealed class Configured : IConfig
            {
                public Configured(string config, [Meta.Dependency("SecureConfig")] string secure) { }
            }
            public sealed class First : IFirst
            {
                [Meta.Dependency]
                public ISecond Second { get; set; }
            }
            public sealed class Second : ISecond
            {
                [Meta.Dependency]
                public IFirst First { get; set; }
            }
            """);

        var snapshot = await context.AnalyzeDeclarationsAsync();
        Assert.DoesNotContain(snapshot.Diagnostics,
            d => d.Kind == GenerationAnalysisDiagnosticKind.MissingGeneratedPrerequisite);
        var cycle = Assert.Single(snapshot.Diagnostics,
            d => d.Kind == GenerationAnalysisDiagnosticKind.DependencyCycle);
        Assert.Contains("Fixture.First", cycle.Message, StringComparison.Ordinal);
        Assert.Contains("Fixture.Second", cycle.Message, StringComparison.Ordinal);
        Assert.Contains("->", cycle.Message, StringComparison.Ordinal);
        var configNodes = Flatten(snapshot.Plugins[0].DependencyGraph)
            .Where(node => node.IsConfigurationValue).ToArray();
        Assert.Equal(2, configNodes.Length);
        Assert.Contains(configNodes, node => node.ProvidedByName == "Config");
        Assert.Contains(configNodes, node => node.ProvidedByName == "SecureConfig");
        Assert.False(snapshot.IsComplete);

        static IEnumerable<GenerationDependencyNode> Flatten(GenerationDependencyNode node)
        {
            yield return node;
            foreach (var child in node.Dependencies)
                foreach (var descendant in Flatten(child))
                    yield return descendant;
        }
    }

    [Fact]
    public async Task UnresolvedCustomApiTypesAndNestedInjectedTypesAreDiagnosed()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        var pluginDocument = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        context.UpdateDocument(pluginDocument.FilePath!, """
            using Meta = XrmTools.Meta.Attributes;
            namespace Fixture;
            [Meta.Plugin]
            [Meta.CustomApi("test_api")]
            public partial class Plugin : Service
            {
                [Meta.Dependency]
                public Nested NestedService { get; set; }

                public class Nested { }

                [Meta.CustomApiRequest]
                public class Request
                {
                    public MissingSdkType Value { get; set; }
                }
            }
            """);

        var snapshot = await context.AnalyzeDeclarationsAsync();
        Assert.Contains(snapshot.Diagnostics, d =>
            d.Code == "custom_api.unresolved_property_type" &&
            d.Kind == GenerationAnalysisDiagnosticKind.InvalidDeclaration);
        Assert.Contains(snapshot.Diagnostics, d =>
            d.Code == "dependency.nested_type_unsupported" &&
            d.Kind == GenerationAnalysisDiagnosticKind.UnsupportedDependency);
        Assert.Null(snapshot.Plugins[0].CustomApi!.RequestParameters[0].CustomApiType);
    }

    [Fact]
    public async Task DependencyGraphTraversalLimitIsReportedInsteadOfTruncatingSilently()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        var pluginDocument = Assert.Single(context.Project.Documents.Where(d => d.Name == "Plugin.cs"));
        var source = new StringBuilder("""
            using Meta = XrmTools.Meta.Attributes;
            namespace Fixture;
            [Meta.Plugin]
            public partial class Plugin : Service
            {
                [Meta.Dependency]
                public I0 Root { get; set; }
            }
            """);
        const int chainLength = 140;
        for (int index = 0; index <= chainLength; index++)
        {
            source.AppendLine($"public interface I{index} {{ }}");
            source.AppendLine($"public sealed class Service{index} : I{index}");
            source.AppendLine("{");
            if (index < chainLength)
                source.AppendLine($"    [Meta.Dependency] public I{index + 1} Next {{ get; set; }}");
            source.AppendLine("}");
        }
        context.UpdateDocument(pluginDocument.FilePath!, source.ToString());

        var snapshot = await context.AnalyzeDeclarationsAsync();
        Assert.Contains(snapshot.Diagnostics, diagnostic =>
            diagnostic.Code == "dependency.graph_limit" &&
            diagnostic.Kind == GenerationAnalysisDiagnosticKind.IncompleteAnalysis);
        Assert.False(snapshot.IsComplete);
    }

    [Fact]
    public async Task SourceBuiltG1FixturesPreserveDeclarationsAcrossGeneratedOutputStates()
    {
        string root = FindRepositoryRoot();
        var fixtures = new[]
        {
            (RelativeProject: Path.Combine("src", "Testbed", "Classic", "ClassicPluginsCS13", "ClassicPluginsCS13.csproj"),
                GeneratedFile: "Entities.Generated.cs", EntityCount: 3, PluginCount: 4,
                ApiCount: 1, StepCount: 5, ExpectedPlugin: "XrmGenTest.ContactGreetingPlugin", MissingPrerequisite: true),
            (RelativeProject: Path.Combine("src", "Testbed", "SdkStyle", "SdkPluginsCS10", "SdkPluginsCS10.csproj"),
                GeneratedFile: "Entities.g.cs", EntityCount: 1, PluginCount: 1,
                ApiCount: 0, StepCount: 1, ExpectedPlugin: "SdkPluginsCS10.Plugin1", MissingPrerequisite: false)
        };

        foreach (var fixture in fixtures)
        {
            string projectPath = Path.Combine(root, fixture.RelativeProject);
            var result = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"));
            Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
            using var context = result.Context!;
            var baselineCompilation = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
            Assert.Empty(baselineCompilation.GetDiagnostics().Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error));

            var baseline = await context.AnalyzeDeclarationsAsync();
            Assert.Equal(fixture.EntityCount, baseline.Entities.Length);
            Assert.Equal(fixture.PluginCount, baseline.Plugins.Length);
            Assert.Equal(fixture.ApiCount, baseline.Plugins.Count(plugin => plugin.CustomApi is not null));
            Assert.Equal(fixture.StepCount, baseline.Plugins.Sum(plugin => plugin.Steps.Length));
            Assert.Contains(baseline.Plugins, plugin => plugin.TypeName == fixture.ExpectedPlugin);
            Assert.Empty(baseline.Diagnostics);

            var output = Assert.Single(context.Project.Documents.Where(document =>
                document.Name == fixture.GeneratedFile));
            string diskText = await File.ReadAllTextAsync(output.FilePath!);
            context.UpdateDocument(output.FilePath!, "");
            var missing = await context.AnalyzeDeclarationsAsync();
            var missingCompilation = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
            bool hasCompilationErrors = missingCompilation.GetDiagnostics()
                .Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Equal(fixture.MissingPrerequisite, hasCompilationErrors);
            Assert.Equal(fixture.MissingPrerequisite, missing.HasMissingGeneratedPrerequisites);
            Assert.Equal(fixture.MissingPrerequisite, !missing.IsComplete);

            string staleText = diskText +
                "\nnamespace G3BStale { internal static class Marker { public const string Value = \"stale\"; } }\n";
            context.UpdateDocument(output.FilePath!, staleText);
            var stale = await context.AnalyzeDeclarationsAsync();
            var staleCompilation = Assert.IsAssignableFrom<CSharpCompilation>(await context.GetCompilationAsync());
            Assert.Empty(staleCompilation.GetDiagnostics().Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Error));
            Assert.Equal(baseline.Fingerprint, stale.Fingerprint);
            Assert.Empty(stale.Diagnostics);
            Assert.Equal(diskText, await File.ReadAllTextAsync(output.FilePath!));
        }
    }

    [Fact]
    public async Task MissingAssetsAndAmbiguousFrameworksAreReported()
    {
        using var fixture = new ProjectFixture(false);
        await File.WriteAllTextAsync(fixture.ProjectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net10.0;net11.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><PackageReference Include="Example.Missing" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        var ambiguous = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.Null(ambiguous.Context);
        Assert.Contains(ambiguous.Diagnostics, d => d.Message.Contains("multiple frameworks", StringComparison.Ordinal));
        var missing = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net11.0"));
        Assert.Null(missing.Context);
        Assert.Contains(missing.Diagnostics, d => d.Code == "project.restore_required");
        var invalid = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net9.0"));
        Assert.Null(invalid.Context);
        Assert.Contains(invalid.Diagnostics, d => d.Message.Contains("not declared", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidGenerationPropertyIsNotTreatedAsDisabled()
    {
        using var fixture = new ProjectFixture(false);
        await fixture.RestoreAsync();
        await File.AppendAllTextAsync(Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "Directory.Build.targets"),
            "<Project><PropertyGroup><XrmToolsGenerate>invalid</XrmToolsGenerate></PropertyGroup></Project>");
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Code == "project.invalid_configuration");
    }

    [Fact]
    public async Task MultiTargetPropertiesAreEvaluatedForSelectedFramework()
    {
        using var fixture = new ProjectFixture(false);
        await File.WriteAllTextAsync(fixture.ProjectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks></PropertyGroup>
              <PropertyGroup Condition="'$(TargetFramework)' == 'net11.0-windows'"><XrmToolsGenerate>false</XrmToolsGenerate></PropertyGroup>
            </Project>
            """);
        await fixture.RestoreAsync();
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net11.0-windows"));
        Assert.True(result.Context is not null, string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context!;
        Assert.Equal("net11.0-windows", context.TargetFramework);
        Assert.False(context.GenerationEnabled);
    }

    [Fact]
    public async Task MissingSdkIsReportedWithoutFallingBack()
    {
        using var fixture = new ProjectFixture(false);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(fixture.ProjectPath)!, "global.json"),
            """{"sdk":{"version":"99.0.100","rollForward":"disable"}}""");
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Code == "project.load_failed");
    }

    [Fact]
    public async Task MissingClassicTargetingPackIsReported()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new ProjectFixture(true);
        var project = await File.ReadAllTextAsync(fixture.ProjectPath);
        await File.WriteAllTextAsync(fixture.ProjectPath, project.Replace("v4.6.2", "v4.0.999"));
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU"));
        result.Context?.Dispose();
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("reference assemblies", StringComparison.OrdinalIgnoreCase) ||
                                                 d.Message.Contains("targeting pack", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ClassicProjectRejectsExplicitTargetFramework()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var fixture = new ProjectFixture(true);
        var result = await ProjectContextLoader.OpenAsync(new(fixture.ProjectPath, "Release", "AnyCPU", "net11.0"));
        Assert.Null(result.Context);
        Assert.Contains(result.Diagnostics, d => d.Code == "project.invalid_configuration");
    }

    private sealed class ProjectFixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("xrmtools-project-context-").FullName;
        private readonly bool _classic;

        internal ProjectFixture(bool classic)
        {
            _classic = classic;
            ProjectPath = Path.Combine(_root, "Fixture.csproj");
            File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), """
                <Project><PropertyGroup>
                  <DefineConstants>$(DefineConstants);FIXTURE_INHERITED</DefineConstants>
                  <XrmToolsGenerate>true</XrmToolsGenerate>
                  <XrmToolsMetaAttributesUsePublicAccessibility>true</XrmToolsMetaAttributesUsePublicAccessibility>
                  <Nullable>enable</Nullable>
                </PropertyGroup></Project>
                """);
            File.WriteAllText(Path.Combine(_root, "Plugin.cs"), """
                using XrmTools.Meta.Attributes;
                namespace Fixture {
                    [Plugin]
                    [Step("Create", Stages.PostOperation, ExecutionMode.Synchronous)]
                    public class Plugin : Service { }
                #if FIXTURE_INHERITED
                    public class ConditionalType { }
                #endif
                }
                """);
            File.WriteAllText(Path.Combine(_root, "Service.cs"), "namespace Fixture { public class Service { } }");
            var analyzer = SecurityElement.Escape(typeof(XrmToolsMetaAttributesGenerator).Assembly.Location);
            var sdk = SecurityElement.Escape(typeof(Microsoft.Xrm.Sdk.Entity).Assembly.Location);
            var items = $"""
                <ItemGroup>
                  <Analyzer Include="{analyzer}" />
                  <CompilerVisibleProperty Include="XrmToolsMetaAttributesUsePublicAccessibility" />
                  <Reference Include="Microsoft.Xrm.Sdk"><HintPath>{sdk}</HintPath></Reference>
                </ItemGroup>
                """;
            var project = classic
                ? $"""
                    <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                      <Import Project="$(MSBuildExtensionsPath)\$(MSBuildToolsVersion)\Microsoft.Common.props" />
                      <PropertyGroup><TargetFrameworkVersion>v4.6.2</TargetFrameworkVersion><OutputType>Library</OutputType>
                        <LangVersion>13</LangVersion><OutputPath>bin\$(Configuration)\</OutputPath></PropertyGroup>
                      <ItemGroup><Compile Include="Plugin.cs" /><Compile Include="Service.cs" />
                        <Reference Include="System.Xml" /><Reference Include="System.Xml.Linq" />
                      </ItemGroup>
                      {items}
                      <Import Project="$(MSBuildToolsPath)\Microsoft.CSharp.targets" />
                    </Project>
                    """
                : $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net11.0</TargetFramework><LangVersion>10.0</LangVersion>
                        <Nullable>disable</Nullable><XrmToolsGenerate>false</XrmToolsGenerate>
                        <XrmToolsMetaAttributesUsePublicAccessibility>false</XrmToolsMetaAttributesUsePublicAccessibility>
                      </PropertyGroup>
                      {items}
                    </Project>
                    """;
            File.WriteAllText(ProjectPath, project);
        }

        internal string ProjectPath { get; }

        internal void AddGeneratedAccount() =>
            File.WriteAllText(Path.Combine(_root, "Account.g.cs"), """
                namespace Fixture;
                public sealed class Account : Microsoft.Xrm.Sdk.Entity
                {
                    public Account() : base("account") { }
                    public string OldGeneratedProperty { get; set; }
                }
                """);

        internal async Task RestoreAsync()
        {
            if (_classic)
                return;
            var source = Path.Combine(_root, "empty-feed");
            Directory.CreateDirectory(source);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = _root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var argument in new[] { "restore", ProjectPath, "--source", source, "--nologo" })
                start.ArgumentList.Add(argument);
            start.Environment["XRMTOOLS_HOME"] = Path.Combine(_root, "home");
            start.Environment["DOTNET_CLI_HOME"] = Path.Combine(_root, "dotnet-home");
            start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet restore.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, (await output) + (await error));
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private static string FindRepositoryRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var current = new DirectoryInfo(start);
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "tools", "CodeGen.G1", "CodeGen.G1.csproj")))
                    return current.FullName;
                current = current.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate the source-built G1 testbed fixtures.");
    }
}
