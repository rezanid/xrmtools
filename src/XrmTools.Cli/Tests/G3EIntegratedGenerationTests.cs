namespace XrmTools.Cli.Tests;

using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Scriban;
using XrmTools.CodeGeneration;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

public sealed class G3EIntegratedGenerationTests
{
    [Fact]
    public async Task StagesMixedEntityPluginApiAndFetchGenerationIntoOneCompilableProject()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string entityPath = Path.Combine(directory, "Entities.cs");
        string pluginPath = Path.Combine(directory, "Plugin1.cs");
        string contactPath = Path.Combine(directory, "ContactEntities.G3E.cs");
        string equipmentPath = Path.Combine(directory, "Equipment.entity.yaml");
        string rentalLinePath = Path.Combine(directory, "RentalLine.entity.yaml");
        string extraPluginPath = Path.Combine(directory, "AuditedContactPlugin.G3E.cs");
        string apiPath = Path.Combine(directory, "AccountApi.G3E.cs");
        string fetchPath = Path.Combine(directory, "GeneratedAccounts.G3E.fetch");
        string stalePluginOutput = Path.Combine(directory, "AuditedContactPlugin.G3E.g.cs");
        var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
            TestContext.Current.CancellationToken);
        Assert.NotNull(opened.Context);
        using var project = opened.Context!;
        project.UpdateDocument(entityPath, """
            using XrmTools.Meta.Attributes;
            [assembly: Entity("account")]
            [assembly: CodeGenGlobalOptionSet(GlobalOptionSetGenerationMode.GlobalOptionSetFile)]
            [assembly: CodeGenReplacePrefixes("xrmt_", "")]
            """);
        project.AddDocument(contactPath, """
            using XrmTools.Meta.Attributes;
            [assembly: Entity("contact", AttributeNames = "lastname,xrmt_customertier")]
            """);
        project.AddDocument(stalePluginOutput, "// stale generated plugin");
        project.AddDocument(extraPluginPath, """
            #nullable enable
            namespace SdkPluginsCS10
            {
                using System;
                using Microsoft.Xrm.Sdk;
                using XrmTools.Meta.Attributes;

                [Plugin]
                [Step("Update", "contact", "lastname", Stages.PostOperation, ExecutionMode.Synchronous)]
                [Image(ImageTypes.PreImage, "lastname", Name = "PreImage", EntityAlias = "pre")]
                [Image(ImageTypes.PostImage, "lastname", Name = "PostImage", EntityAlias = "post")]
                public partial class AuditedContactPlugin : PluginBase
                {
                    public AuditedContactPlugin(string unsecureConfiguration, string secureConfiguration)
                        : base(typeof(AuditedContactPlugin)) { }

                    [Dependency("audit")]
                    private IAuditService Audit => Require<IAuditService>("audit");

                    [DependencyProvider("AuditConfig")]
                    private string AuditConfig => "configured-at-runtime";

                    protected override void ExecuteDataversePlugin(ILocalPluginContext localPluginContext)
                    {
                        Audit.Observe(Target.LastName, PreImage?.LastName, PostImage?.LastName);
                    }
                }

                public interface IAuditService
                {
                    void Observe(string? target, string? before, string? after);
                }

                public sealed class AuditService : IAuditService
                {
                    public AuditService([Dependency("AuditConfig")] string config) { }
                    public void Observe(string? target, string? before, string? after) { }
                }
            }
            """);
        project.AddDocument(apiPath, """
            #nullable enable
            namespace SdkPluginsCS10
            {
                using System;
                using Microsoft.Xrm.Sdk;
                using XrmTools.Meta.Attributes;

                [Plugin]
                [CustomApi("test_G3EAccount", BoundEntityLogicalName = "account")]
                public partial class G3EAccountApi : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider) { }

                    [CustomApiRequest]
                    public class Request
                    {
                        [CustomApiRequestParameter(UniqueName = "record")]
                        public Account? Record { get; set; }

                        [CustomApiRequestParameter(UniqueName = "category_value")]
                        public Account.Meta.OptionSets.Category? Category { get; set; }

                        [CustomApiRequestParameter(UniqueName = "name")]
                        public string? Name { get; set; }
                    }

                    [CustomApiResponse]
                    public class Response
                    {
                        [CustomApiResponseProperty(UniqueName = "record")]
                        public Account? Record { get; set; }

                        [CustomApiResponseProperty(UniqueName = "count")]
                        public int Count { get; set; }
                    }
                }
            }
            """);

        var templates = new FileTemplateContentSource();
        var entityTemplate = Assert.IsType<EntityTemplate>(EntityTemplateResolver.Resolve(templates, entityPath,
            projectDirectory: directory).Value);
        var contactTemplate = Assert.IsType<EntityTemplate>(EntityTemplateResolver.Resolve(templates, contactPath,
            projectDirectory: directory).Value);
        var pluginTemplate = Assert.IsType<EntityTemplate>(EntityTemplateResolver.ResolvePlugin(templates, pluginPath,
            projectDirectory: directory).Value);
        var globalTemplate = Assert.IsType<EntityTemplate>(EntityTemplateResolver.ResolveGlobalChoices(templates,
            projectDirectory: directory).Value);
        var yamlTemplate = new EntityTemplate(
            Path.Combine(directory, "CodeGenTemplates", "Equipment.entity.sbncs"),
            "// custom YAML template {{ model.entity_definitions[0].logical_name }}\n" + entityTemplate.Content,
            entityTemplate.Includes);
        const string equipmentYaml = """
            entities:
              - logicalName: xrmt_equipment
                attributeNames: xrmt_name,xrmt_condition,xrmt_categoryid
            replacePrefixes:
              - prefixes: xrmt_
                replaceWith: ""
            globalOptionSetCodeGen:
              mode: GlobalOptionSetFile
            """;
        const string rentalLineYaml = """
            entities:
              - logicalName: xrmt_rentalline
                attributeNames: xrmt_returncondition,xrmt_quantity
            replacePrefixes:
              - prefixes: xrmt_
                replaceWith: ""
            globalOptionSetCodeGen:
              mode: GlobalOptionSetFile
            """;
        var entityOptions = new EntityRenderOptions("SdkPluginsCS10", "Entities.cs",
            "[GeneratedCode(\"TemplatedCodeGenerator\", \"2.10.0.0\")]");
        EntityGenerationSource[] entitySources =
        [
            new(entityPath, null, entityTemplate, entityOptions),
            new(contactPath, null, contactTemplate, entityOptions with { InputFileName = "ContactEntities.G3E.cs" }),
            new(equipmentPath, equipmentYaml, yamlTemplate,
                entityOptions with { InputFileName = "Equipment.entity.yaml" }),
            new(rentalLinePath, rentalLineYaml, entityTemplate,
                entityOptions with { InputFileName = "RentalLine.entity.yaml" })
        ];
        PluginGenerationSource[] pluginSources =
        [
            new(pluginPath, Path.Combine(directory, "Plugin1.g.cs"), pluginTemplate,
                new("SdkPluginsCS10", "Plugin1.cs")),
            new(extraPluginPath, stalePluginOutput, pluginTemplate,
                new("SdkPluginsCS10", "AuditedContactPlugin.G3E.cs")),
            new(apiPath, Path.Combine(directory, "AccountApi.G3E.g.cs"), pluginTemplate,
                new("SdkPluginsCS10", "AccountApi.G3E.cs"))
        ];
        var metadata = new IntegratedMetadata();

        var generated = await PluginGeneration.GenerateProjectAsync(project, entitySources, pluginSources, metadata,
            globalTemplate, TestContext.Current.CancellationToken);
        Assert.NotNull(generated.Value);
        Assert.Equal(4, generated.Value.Entities.Entities.Length);
        Assert.Equal(3, generated.Value.Plugins.Length);
        Assert.NotNull(generated.Value.Entities.GlobalOptionSets);
        Assert.Equal(1, Count(generated.Value.Entities.GlobalOptionSets!.Content, "public enum ConditionGrade"));
        Assert.Contains("// custom YAML template xrmt_equipment",
            generated.Value.Entities.Entities.Single(output => Path.GetFileName(output.Path) == "Equipment.entity.g.cs").Content,
            StringComparison.Ordinal);
        Assert.Contains("public partial class Equipment", generated.Value.Entities.Entities.Single(output =>
            Path.GetFileName(output.Path) == "Equipment.entity.g.cs").Content, StringComparison.Ordinal);
        Assert.Contains("public EntityReference CategoryId",
            generated.Value.Entities.Entities.Single(output => Path.GetFileName(output.Path) == "Equipment.entity.g.cs").Content,
            StringComparison.Ordinal);
        Assert.Contains("PreEntityImages", generated.Value.Plugins.Single(output =>
            Path.GetFileName(output.Path) == Path.GetFileName(stalePluginOutput)).Content, StringComparison.Ordinal);
        Assert.Contains("PostEntityImages", generated.Value.Plugins.Single(output =>
            Path.GetFileName(output.Path) == Path.GetFileName(stalePluginOutput)).Content, StringComparison.Ordinal);
        Assert.Contains("Target", generated.Value.Plugins.Single(output =>
            Path.GetFileName(output.Path) == Path.GetFileName(stalePluginOutput)).Content, StringComparison.Ordinal);
        Assert.DoesNotContain("configured-at-runtime", generated.Value.Plugins.Single(output =>
            Path.GetFileName(output.Path) == Path.GetFileName(stalePluginOutput)).Content, StringComparison.Ordinal);
        Assert.DoesNotContain("stale generated plugin", Assert.Single(generated.Value.Plugins,
            output => output.Path == Path.GetFullPath(stalePluginOutput)).Content, StringComparison.Ordinal);
        Assert.True(metadata.EntityRequests >= 4);
        Assert.True(metadata.SdkMessageRequests >= 2);

        var fetch = await FetchGeneration.AnalyzeAsync(
            "<fetch><entity name='account'><attribute name='name' /></entity></fetch>",
            TestContext.Current.CancellationToken);
        Assert.NotNull(fetch.Value);
        var fetchTemplate = FetchTemplateResolver.Resolve(templates, fetchPath, null, directory, null, null);
        Assert.NotNull(fetchTemplate.Value);
        var fetchOutput = FetchGeneration.Render(fetch.Value!, fetchTemplate.Value!,
            new("SdkPluginsCS10", "GeneratedAccountsG3E", ""));
        Assert.NotNull(fetchOutput.Value);
        string fetchOutputPath = Path.ChangeExtension(fetchPath, ".g.cs");
        foreach (var artifact in generated.Value.Entities.Entities)
            StageDocument(project, artifact.Path, artifact.Content);
        if (generated.Value.Entities.GlobalOptionSets is { } globalChoices)
            StageDocument(project, globalChoices.Path, globalChoices.Content);
        foreach (var artifact in generated.Value.Plugins)
            StageDocument(project, artifact.Path, artifact.Content);
        StageDocument(project, fetchOutputPath, fetchOutput.Value!);
        Assert.False(File.Exists(stalePluginOutput));

        var compilation = Assert.IsAssignableFrom<CSharpCompilation>(
            await project.GetCompilationAsync(TestContext.Current.CancellationToken));
        var compileDiagnostics = compilation.GetDiagnostics(TestContext.Current.CancellationToken);
        var errors = compileDiagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.Empty(errors);
        var generatedPaths = generated.Value.Entities.Entities.Select(artifact => Path.GetFullPath(artifact.Path))
            .Concat(generated.Value.Entities.GlobalOptionSets is { } choices
                ? [Path.GetFullPath(choices.Path)] : [])
            .Concat(generated.Value.Plugins.Select(artifact => Path.GetFullPath(artifact.Path)))
            .Append(Path.GetFullPath(fetchOutputPath))
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var generatedWarnings = compileDiagnostics.Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Warning &&
                diagnostic.Location.SourceTree?.FilePath is { Length: > 0 } path &&
                generatedPaths.Contains(Path.GetFullPath(path)))
            .ToArray();
        var existingWarnings = compileDiagnostics.Where(diagnostic =>
                diagnostic.Severity == DiagnosticSeverity.Warning &&
                diagnostic.Location.SourceTree?.FilePath is { Length: > 0 } path &&
                !generatedPaths.Contains(Path.GetFullPath(path)))
            .ToArray();
        Assert.Empty(generatedWarnings);
        Assert.Empty(existingWarnings);
        foreach (var nullableMode in new[] { NullableContextOptions.Enable, NullableContextOptions.Disable })
        {
            using var image = new MemoryStream();
            var emitted = compilation.WithOptions(compilation.Options.WithNullableContextOptions(nullableMode))
                .Emit(image, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }

        var secondRun = await PluginGeneration.GenerateProjectAsync(project, entitySources, pluginSources, metadata,
            globalTemplate, TestContext.Current.CancellationToken);
        Assert.NotNull(secondRun.Value);
        Assert.Equal(generated.Value.Entities.Entities, secondRun.Value.Entities.Entities);
        Assert.Equal(generated.Value.Plugins, secondRun.Value.Plugins);
        Assert.True(metadata.EntityRequests > 4);
        Assert.True(metadata.SdkMessageRequests > 2);
    }

    [Fact]
    public async Task ProfilesWorkspaceAndGenerationAtSmallAndLargeProjectSizes()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(root, "src", "Testbed", "SdkStyle", "SdkPluginsCS10");
        string projectPath = Path.Combine(directory, "SdkPluginsCS10.csproj");
        string pluginPath = Path.Combine(directory, "Plugin1.cs");
        var workspaceSamples = new List<(double Ms, long Bytes)>();
        for (int sample = 0; sample < 3; sample++)
        {
            long allocated = GC.GetTotalAllocatedBytes(true);
            var timer = Stopwatch.StartNew();
            var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
                TestContext.Current.CancellationToken);
            timer.Stop();
            allocated = GC.GetTotalAllocatedBytes(true) - allocated;
            Assert.NotNull(opened.Context);
            opened.Context!.Dispose();
            workspaceSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
        }
        WriteStats("G3E workspace open (SDK G1)", workspaceSamples);

        foreach (int pluginCount in new[] { 1, 100 })
        {
            var opened = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"),
                TestContext.Current.CancellationToken);
            Assert.NotNull(opened.Context);
            using var project = opened.Context!;
            var existingOutput = Assert.Single(project.Project.Documents,
                document => document.Name == "Plugin1.g.cs");
            project.UpdateDocument(existingOutput.FilePath!, "");
            var template = EntityTemplateResolver.ResolvePlugin(new FileTemplateContentSource(), pluginPath,
                projectDirectory: directory);
            Assert.NotNull(template.Value);
            var parseSamples = new List<(double Ms, long Bytes)>();
            for (int sample = 0; sample < 9; sample++)
            {
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var parsed = Template.Parse(template.Value!.Content, template.Value.Path);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.False(parsed.HasErrors, string.Join(Environment.NewLine, parsed.Messages));
                parseSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E plugin template parse ({pluginCount} plugins)", parseSamples);
            var renderModel = new PluginGenerationModel(
            [
                new PluginGenerationType("G3EPerf", "TemplateProbe", false, [], [],
                    new PluginGenerationDependencyGraph([], [], [], [], []))
            ]);
            var renderSamples = new List<(double Ms, long Bytes)>();
            string? renderOutput = null;
            for (int sample = 0; sample < 9; sample++)
            {
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var rendered = PluginGeneration.Render(renderModel, template.Value!,
                    new("G3EPerf", "TemplateProbe.cs"));
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.True(rendered.Value is not null, string.Join(Environment.NewLine,
                    rendered.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
                renderOutput = rendered.Value!;
                renderSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E one-plugin render (parse plus includes) ({pluginCount} plugins)", renderSamples);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"G3E template probe output bytes: {Encoding.UTF8.GetByteCount(renderOutput!):N0}.");
            var sourceList = new List<PluginGenerationSource>();
            const int pluginsPerFile = 10;
            int groupSize = Math.Min(pluginsPerFile, pluginCount);
            for (int firstPlugin = 0; firstPlugin < pluginCount; firstPlugin += groupSize)
            {
                string inputPath = Path.Combine(directory, $"Synthetic{pluginCount}_{firstPlugin / groupSize}.cs");
                var declarations = new StringBuilder("#nullable enable\nusing System;\nusing XrmTools.Meta.Attributes;\nnamespace G3EPerf;\n");
                for (int index = firstPlugin; index < Math.Min(firstPlugin + groupSize, pluginCount); index++)
                    declarations.AppendLine($$"""
                        [Plugin]
                        [Step("Create", "account", Stages.PostOperation, ExecutionMode.Synchronous)]
                        public sealed partial class SyntheticPlugin{{index:D3}} : Microsoft.Xrm.Sdk.IPlugin
                        {
                            public void Execute(IServiceProvider serviceProvider) { int marker = 0; }
                        }
                        """);
                project.AddDocument(inputPath, declarations.ToString());
                string outputPath = Path.ChangeExtension(inputPath, ".g.cs");
                sourceList.Add(new(inputPath, outputPath, template.Value!,
                    new("G3EPerf", Path.GetFileName(inputPath))));
            }
            PluginGenerationSource[] sources = [.. sourceList];
            string inputPathForBodyEdits = sources[0].InputPath;

            var inputOpenMetadata = Stopwatch.StartNew();
            var declarationsSnapshot = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);
            inputOpenMetadata.Stop();
            var analysisSamples = new List<(double Ms, long Bytes)>();
            for (int sample = 1; sample <= 9; sample++)
            {
                project.UpdateDocument(inputPathForBodyEdits, (await ReadDocumentAsync(project, inputPathForBodyEdits)).Replace(
                    $"marker = {sample - 1}", $"marker = {sample}", StringComparison.Ordinal));
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var bodySnapshot = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);
                timer.Stop();
                Assert.Equal(declarationsSnapshot.Fingerprint, bodySnapshot.Fingerprint);
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                analysisSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E body-edit analysis ({pluginCount} plugins)", analysisSamples);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"G3E initial declaration analysis ({pluginCount} plugins): {inputOpenMetadata.Elapsed.TotalMilliseconds:F2} ms.");

            var coldSamples = new List<(double Ms, long Bytes)>();
            var warmSamples = new List<(double Ms, long Bytes)>();
            var comparisonSamples = new List<(double Ms, long Bytes)>();
            string? baselineOutput = null;
            int totalRequests = 0;
            int totalWarmRequests = 0;
            ImmutableArray<PluginGenerationArtifact> latestPluginArtifacts = [];
            for (int sample = 0; sample < 9; sample++)
            {
                var sender = new SyntheticPluginSender();
                var session = new DataverseMetadataSession(
                    new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), sender,
                    TestContext.Current.CancellationToken);
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var cold = await PluginGeneration.GenerateProjectAsync(project, [], sources, session,
                    cancellationToken: TestContext.Current.CancellationToken);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.True(cold.Value is not null, string.Join(Environment.NewLine,
                    cold.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
                latestPluginArtifacts = cold.Value!.Plugins;
                coldSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
                baselineOutput = CombinePluginOutput(cold.Value!);
                totalRequests += sender.Requests;
                int requestsBeforeWarm = sender.Requests;

                allocated = GC.GetTotalAllocatedBytes(true);
                timer.Restart();
                var warm = await PluginGeneration.GenerateProjectAsync(project, [], sources, session,
                    cancellationToken: TestContext.Current.CancellationToken);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.NotNull(warm.Value);
                string warmOutput = CombinePluginOutput(warm.Value!);
                Assert.Equal(baselineOutput, warmOutput);
                int warmRequests = sender.Requests - requestsBeforeWarm;
                Assert.Equal(0, warmRequests);
                totalWarmRequests += warmRequests;
                warmSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));

                allocated = GC.GetTotalAllocatedBytes(true);
                timer.Restart();
                bool equal = string.Equals(baselineOutput, warmOutput, StringComparison.Ordinal);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.True(equal);
                comparisonSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E cold generation ({pluginCount} plugins)", coldSamples);
            WriteStats($"G3E warm unchanged regeneration ({pluginCount} plugins)", warmSamples);
            WriteStats($"G3E output equality comparison ({pluginCount} plugins)", comparisonSamples);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"G3E metadata requests across 9 cold sessions ({pluginCount} plugins): {totalRequests}; " +
                $"warm requests={totalWarmRequests}; output bytes={Encoding.UTF8.GetByteCount(baselineOutput!):N0}. " +
                "Warm path regenerates and compares output; this API has no cached no-op generation mode.");

            if (pluginCount == 100)
            {
                var pairedCold = new List<(double Ms, long Bytes)>();
                var pairedWarm = new List<(double Ms, long Bytes)>();
                var differences = new List<double>();
                for (int sample = 0; sample < 16; sample++)
                {
                    var warmSender = new SyntheticPluginSender();
                    var warmSession = new DataverseMetadataSession(
                        new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), warmSender,
                        TestContext.Current.CancellationToken);
                    var primed = await PluginGeneration.GenerateProjectAsync(project, [], sources, warmSession,
                        cancellationToken: TestContext.Current.CancellationToken);
                    Assert.NotNull(primed.Value);
                    int warmRequestsBefore = warmSender.Requests;
                    var coldSender = new SyntheticPluginSender();
                    var coldSession = new DataverseMetadataSession(
                        new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")), coldSender,
                        TestContext.Current.CancellationToken);
                    (PluginGenerationProjectResult Result, double Ms, long Bytes) coldPair = default;
                    (PluginGenerationProjectResult Result, double Ms, long Bytes) warmPair = default;
                    async Task<(PluginGenerationProjectResult Result, double Ms, long Bytes)> MeasureAsync(
                        DataverseMetadataSession session)
                    {
                        long allocated = GC.GetTotalAllocatedBytes(true);
                        var timer = Stopwatch.StartNew();
                        var generated = await PluginGeneration.GenerateProjectAsync(project, [], sources, session,
                            cancellationToken: TestContext.Current.CancellationToken);
                        timer.Stop();
                        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                        Assert.NotNull(generated.Value);
                        return (generated.Value, timer.Elapsed.TotalMilliseconds, allocated);
                    }
                    if (sample % 2 == 0)
                    {
                        coldPair = await MeasureAsync(coldSession);
                        warmPair = await MeasureAsync(warmSession);
                    }
                    else
                    {
                        warmPair = await MeasureAsync(warmSession);
                        coldPair = await MeasureAsync(coldSession);
                    }
                    Assert.Equal(CombinePluginOutput(coldPair.Result), CombinePluginOutput(warmPair.Result));
                    Assert.Equal(4, coldSender.Requests);
                    Assert.Equal(warmRequestsBefore, warmSender.Requests);
                    pairedCold.Add((coldPair.Ms, coldPair.Bytes));
                    pairedWarm.Add((warmPair.Ms, warmPair.Bytes));
                    differences.Add(warmPair.Ms - coldPair.Ms);
                }
                WriteStats("G3E.1 alternating-order cold (100 plugins)", pairedCold);
                WriteStats("G3E.1 alternating-order warm (100 plugins)", pairedWarm);
                differences.Sort();
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"G3E.1 paired warm-minus-cold ms: median={(differences[7] + differences[8]) / 2:F2}, " +
                    $"range={differences[0]:F2}..{differences[^1]:F2}; n={differences.Count}.");
            }

            var declarationSamples = new List<(double Ms, long Bytes)>();
            string previousFingerprint = declarationsSnapshot.Fingerprint;
            for (int sample = 0; sample < 9; sample++)
            {
                string from = sample % 2 == 0 ? "Create" : "Update";
                string to = sample % 2 == 0 ? "Update" : "Create";
                string declaration = (await ReadDocumentAsync(project, inputPathForBodyEdits)).Replace(
                    $"[Step(\"{from}\", \"account\", Stages.PostOperation, ExecutionMode.Synchronous)]",
                    $"[Step(\"{to}\", \"account\", Stages.PostOperation, ExecutionMode.Synchronous)]",
                    StringComparison.Ordinal);
                project.UpdateDocument(inputPathForBodyEdits, declaration);
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var changedSnapshot = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.NotEqual(previousFingerprint, changedSnapshot.Fingerprint);
                previousFingerprint = changedSnapshot.Fingerprint;
                declarationSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E Step-declaration edit analysis ({pluginCount} plugins)", declarationSamples);
            string finalStepEdit = (await ReadDocumentAsync(project, inputPathForBodyEdits)).Replace(
                "[Step(\"Update\", \"account\", Stages.PostOperation, ExecutionMode.Synchronous)]",
                "[Step(\"Create\", \"account\", Stages.PostOperation, ExecutionMode.Synchronous)]",
                StringComparison.Ordinal);
            project.UpdateDocument(inputPathForBodyEdits, finalStepEdit);
            _ = await project.AnalyzeDeclarationsAsync(TestContext.Current.CancellationToken);

            var metadataChangeSamples = new List<(double Ms, long Bytes)>();
            int metadataChangeRequests = 0;
            string? changedOutput = null;
            for (int sample = 0; sample < 9; sample++)
            {
                var changedMetadataSender = new SyntheticPluginSender
                {
                    IncludeCorrelationId = sample % 2 == 0
                };
                var changedMetadataSession = new DataverseMetadataSession(
                    new EnvironmentProfile("Synthetic", new Uri("https://example.invalid/")),
                    changedMetadataSender, TestContext.Current.CancellationToken);
                if (changedMetadataSender.IncludeCorrelationId)
                {
                    var message = await changedMetadataSession.GetSdkMessageAsync("Create",
                        new(DataverseSdkMessageFields.Name | DataverseSdkMessageFields.IsPrivate |
                                DataverseSdkMessageFields.CustomizationLevel,
                            DataverseSdkMessagePairFields.Namespace | DataverseSdkMessagePairFields.Endpoint,
                            DataverseSdkMessageRequestFields.Name |
                                DataverseSdkMessageRequestFields.PrimaryObjectTypeCode,
                            DataverseSdkMessageRequestParameterFields.Name |
                                DataverseSdkMessageRequestParameterFields.Optional |
                                DataverseSdkMessageRequestParameterFields.Position |
                                DataverseSdkMessageRequestParameterFields.PublicName |
                                DataverseSdkMessageRequestParameterFields.ClrParser |
                                DataverseSdkMessageRequestParameterFields.Parser));
                    Assert.NotNull(message);
                    Assert.Contains(message!.Pairs!.SelectMany(pair => pair.Requests!)
                        .SelectMany(request => request.Parameters!), parameter =>
                        parameter.PublicName == "MetadataProbe");
                }
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var changedMetadata = await PluginGeneration.GenerateProjectAsync(project, [], sources,
                    changedMetadataSession, cancellationToken: TestContext.Current.CancellationToken);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.NotNull(changedMetadata.Value);
                changedOutput = CombinePluginOutput(changedMetadata.Value!);
                if (changedMetadataSender.IncludeCorrelationId)
                {
                    Assert.Contains("MetadataProbe", changedOutput, StringComparison.Ordinal);
                    Assert.NotEqual(baselineOutput, changedOutput);
                }
                else
                {
                    Assert.Equal(baselineOutput, changedOutput);
                }
                metadataChangeRequests += changedMetadataSender.Requests;
                metadataChangeSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E metadata-change generation ({pluginCount} plugins)", metadataChangeSamples);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"G3E metadata-change requests across 9 cold sessions ({pluginCount} plugins): " +
                $"{metadataChangeRequests}; output bytes={Encoding.UTF8.GetByteCount(changedOutput!):N0}.");

            var compilationSamples = new List<(double Ms, long Bytes)>();
            int compilationMarker = 9;
            for (int sample = 0; sample < 9; sample++)
            {
                int nextMarker = sample;
                project.UpdateDocument(inputPathForBodyEdits,
                    (await ReadDocumentAsync(project, inputPathForBodyEdits)).Replace(
                        $"marker = {compilationMarker}", $"marker = {nextMarker}", StringComparison.Ordinal));
                compilationMarker = nextMarker;
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                var compilation = Assert.IsAssignableFrom<CSharpCompilation>(
                    await project.GetCompilationAsync(TestContext.Current.CancellationToken));
                var diagnostics = compilation.GetDiagnostics(TestContext.Current.CancellationToken);
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
                compilationSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E compilation after body edit ({pluginCount} plugins)", compilationSamples);

            var stagingSamples = new List<(double Ms, long Bytes)>();
            for (int sample = 0; sample < 9; sample++)
            {
                long allocated = GC.GetTotalAllocatedBytes(true);
                var timer = Stopwatch.StartNew();
                foreach (var artifact in latestPluginArtifacts)
                    StageDocument(project, artifact.Path,
                        artifact.Content + $"\n// in-memory staging sample {sample % 2}");
                timer.Stop();
                allocated = GC.GetTotalAllocatedBytes(true) - allocated;
                stagingSamples.Add((timer.Elapsed.TotalMilliseconds, allocated));
            }
            WriteStats($"G3E in-memory plugin artifact staging ({pluginCount} plugins)", stagingSamples);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"G3E staged plugin artifact bytes ({pluginCount} plugins): " +
                $"{latestPluginArtifacts.Sum(artifact => Encoding.UTF8.GetByteCount(artifact.Content)):N0}; " +
                $"disk outputs created={latestPluginArtifacts.Count(artifact => File.Exists(artifact.Path))}.");
        }
    }

    private static async Task<string> ReadDocumentAsync(ProjectContext project, string path)
    {
        var document = Assert.Single(project.Project.Documents, document =>
            document.FilePath is not null &&
            string.Equals(Path.GetFullPath(document.FilePath), Path.GetFullPath(path),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        return (await document.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
    }

    private static void WriteStats(string label, List<(double Ms, long Bytes)> samples)
    {
        double[] times = samples.Select(sample => sample.Ms).Order().ToArray();
        long[] allocations = samples.Select(sample => sample.Bytes).Order().ToArray();
        double Percentile(double percentile) => times[(int)Math.Ceiling(percentile * times.Length) - 1];
        long AllocationPercentile(double percentile) => allocations[(int)Math.Ceiling(percentile * allocations.Length) - 1];
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{label}: n={samples.Count}, p50={Percentile(0.50):F2} ms / {AllocationPercentile(0.50):N0} B, " +
            $"p95={Percentile(0.95):F2} ms / {AllocationPercentile(0.95):N0} B.");
    }

    private static int Count(string text, string value) =>
        (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    private static void StageDocument(ProjectContext project, string path, string content)
    {
        string fullPath = Path.GetFullPath(path);
        var existing = project.Project.Documents.FirstOrDefault(document =>
            document.FilePath is { Length: > 0 } documentPath &&
            string.Equals(Path.GetFullPath(documentPath), fullPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        if (existing is null)
            project.AddDocument(fullPath, content);
        else
            project.UpdateDocument(fullPath, content);
    }

    private static string CombinePluginOutput(PluginGenerationProjectResult result) =>
        string.Join("\n", result.Plugins.Select(artifact => artifact.Content));

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "tools", "CodeGen.G1", "BootstrapProbe.cs")))
                return current.FullName;
        throw new DirectoryNotFoundException("Cannot find the G1 fixture.");
    }

    private sealed class IntegratedMetadata : IDataverseMetadataSession
    {
        private readonly IReadOnlyDictionary<string, DataverseTableMetadata> tables = CreateTables();
        private int entityRequests;
        private int sdkMessageRequests;
        public int EntityRequests => Volatile.Read(ref entityRequests);
        public int SdkMessageRequests => Volatile.Read(ref sdkMessageRequests);

        public Task<DataverseTableMetadata> GetTableAsync(string logicalName, DataverseTableProjection projection)
        {
            Interlocked.Increment(ref entityRequests);
            return Task.FromResult(tables[logicalName]);
        }

        public Task<DataverseSdkMessageMetadata?> GetSdkMessageAsync(string name, DataverseSdkMessageProjection projection)
        {
            Interlocked.Increment(ref sdkMessageRequests);
            string primaryEntity = name.Equals("Update", StringComparison.OrdinalIgnoreCase) ? "contact" : "account";
            var request = new DataverseSdkMessageRequestMetadata(name, primaryEntity, null,
                [new("Target", false, 0, "Target", "Microsoft.Xrm.Sdk.Entity, Microsoft.Xrm.Sdk", "Entity", null, null, null)],
                [], DataverseMetadataCollectionState.Present, DataverseMetadataCollectionState.Present);
            var pair = new DataverseSdkMessagePairMetadata("Xrm", "Organization", null, null,
                [request], DataverseMetadataCollectionState.Present);
            return Task.FromResult<DataverseSdkMessageMetadata?>(new(null, name, false, null, true, true,
                null, null, [pair], DataverseMetadataCollectionState.Present));
        }

        public Task<DataverseCustomApiMetadata?> GetCustomApiAsync(Guid id) =>
            throw new NotSupportedException("Source-declared Custom APIs do not require a deployed API lookup.");
        public Task<DataverseTableCatalogItem[]> GetTableCatalogAsync(bool includeDisplayNames = true) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, int?>> GetStringMaxLengthsAsync(string table, IReadOnlyCollection<string>? names = null) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string?>> GetDateTimeBehaviorsAsync(string table, IReadOnlyCollection<string>? names = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsAsync(string table, string column, DataverseChoiceKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<DataverseChoiceOption>> GetChoiceOptionsForColumnAsync(string table, string column) => throw new NotSupportedException();
        public Task<DataverseColumnDetails> GetColumnDetailsAsync(string table, string column) => throw new NotSupportedException();

        private static IReadOnlyDictionary<string, DataverseTableMetadata> CreateTables()
        {
            static DataverseLabelMetadata Label(string value) =>
                new(value, [new DataverseLocalizedLabel(1033, value)]);
            DataverseOptionSetMetadata Choice(string name, bool global, string label,
                params (int Value, string Label)[] options) =>
                new(name, global, "Picklist", Label(label), Label(label + " description"),
                    options.Select(option => new DataverseOptionMetadata(option.Value, Label(option.Label),
                        Label(option.Label + " description"))).ToArray(), DataverseMetadataCollectionState.Present);
            DataverseColumnMetadata Column(string logical, string schema, string type,
                DataverseOptionSetMetadata? choice = null, string[]? targets = null, bool primaryName = false) =>
                new(logical, schema, schema, schema + " description", type, null, primaryName, false, null,
                    IsValidForRead: true, AttributeType: type, AttributeTypeName: type + "Type",
                    IsValidForCreate: true, IsValidForUpdate: true, IsLogical: false, RequiredLevel: "None",
                    Targets: targets, OptionSet: choice, DisplayNameMetadata: Label(schema),
                    DescriptionMetadata: Label(schema + " description"),
                    TargetsState: targets is null ? DataverseMetadataCollectionState.NotApplicable : DataverseMetadataCollectionState.Present,
                    OptionSetState: choice is null ? DataverseMetadataCollectionState.NotApplicable : DataverseMetadataCollectionState.Present);
            DataverseTableMetadata Table(string logical, string schema, string primaryId, string primaryName,
                params DataverseColumnMetadata[] columns) =>
                new(columns, [], [], LogicalName: logical, SchemaName: schema,
                    LogicalCollectionName: logical + "s", EntitySetName: logical + "s",
                    PrimaryIdAttribute: primaryId, PrimaryNameAttribute: primaryName,
                    ColumnsState: DataverseMetadataCollectionState.Present,
                    DisplayNameMetadata: Label(schema), DescriptionMetadata: Label(schema + " description"));

            var category = Choice("category", false, "Category", (1, "Preferred"), (2, "Standard"));
            var condition = Choice("xrmt_conditiongrade", true, "Condition Grade", (1, "New"), (2, "Good"));
            var customerGrade = Choice("xrmt_customergrade", true, "Customer Grade", (1, "Silver"), (2, "Gold"));
            return new Dictionary<string, DataverseTableMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = Table("account", "Account", "accountid", "name",
                    Column("accountid", "AccountId", "Uniqueidentifier"),
                    Column("name", "Name", "String", primaryName: true),
                    Column("accountnumber", "AccountNumber", "String"),
                    Column("accountcategorycode", "AccountCategoryCode", "Picklist", category)),
                ["contact"] = Table("contact", "Contact", "contactid", "fullname",
                    Column("contactid", "ContactId", "Uniqueidentifier"),
                    Column("fullname", "FullName", "String", primaryName: true),
                    Column("lastname", "LastName", "String"),
                    Column("xrmt_customertier", "xrmt_CustomerTier", "Picklist", customerGrade)),
                ["xrmt_equipment"] = Table("xrmt_equipment", "xrmt_Equipment", "xrmt_equipmentid", "xrmt_name",
                    Column("xrmt_equipmentid", "xrmt_EquipmentId", "Uniqueidentifier"),
                    Column("xrmt_name", "xrmt_Name", "String", primaryName: true),
                    Column("xrmt_condition", "xrmt_Condition", "Picklist", condition),
                    Column("xrmt_categoryid", "xrmt_CategoryId", "Lookup", targets: ["xrmt_equipmentcategory"])),
                ["xrmt_rentalline"] = Table("xrmt_rentalline", "xrmt_RentalLine", "xrmt_rentallineid", "xrmt_quantity",
                    Column("xrmt_rentallineid", "xrmt_RentalLineId", "Uniqueidentifier"),
                    Column("xrmt_returncondition", "xrmt_ReturnCondition", "Picklist", condition),
                    Column("xrmt_quantity", "xrmt_Quantity", "Decimal", primaryName: true))
            };
        }
    }

    private sealed class SyntheticPluginSender : IDataverseRequestSender
    {
        private int requests;
        public int Requests => Volatile.Read(ref requests);
        public string TargetParser { get; init; } = "Entity";
        public bool IncludeCorrelationId { get; init; }
        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("synthetic");
        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("synthetic", DateTimeOffset.UtcNow.AddHours(1)) { Principal = "synthetic" });

        public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            if (readyToSend is not null)
                await readyToSend();
            Interlocked.Increment(ref requests);
            string path = Uri.UnescapeDataString(request.RequestUri!.OriginalString);
            string json;
            if (path.Contains("sdkmessages?", StringComparison.OrdinalIgnoreCase))
            {
                string messageName = path.Contains("name eq 'Update'", StringComparison.OrdinalIgnoreCase)
                    ? "Update" : "Create";
                string extraParameter = IncludeCorrelationId
                    ? ",{\"name\":\"CorrelationId\",\"optional\":false,\"position\":1," +
                        "\"publicname\":\"MetadataProbe\",\"parser\":\"Guid\"}"
                    : "";
                json = $$"""
                    {"value":[{"name":"{{messageName}}","message_sdkmessagepair":[{"namespace":"Xrm","endpoint":"Organization",
                      "messagepair_sdkmessagerequest":[{"name":"{{messageName}}","primaryobjecttypecode":"account",
                        "messagerequest_sdkmessagerequestfield":[{"name":"Target","optional":false,"position":0,
                          "publicname":"Target","parser":"{{TargetParser}}",
                          "clrparser":"Microsoft.Xrm.Sdk.Entity, Microsoft.Xrm.Sdk"}{{extraParameter}}],"messagerequest_sdkmessageresponse":[]}]}]}]}
                    """;
            }
            else if (path.Contains("StringAttributeMetadata", StringComparison.Ordinal))
                json = """{"value":[{"LogicalName":"name","MaxLength":160},{"LogicalName":"accountnumber","MaxLength":20}]}""";
            else if (path.Contains("MemoAttributeMetadata", StringComparison.Ordinal))
                json = """{"value":[{"LogicalName":"description","MaxLength":2000}]}""";
            else if (path.Contains("EntityDefinitions(LogicalName='account')", StringComparison.Ordinal))
                json = """
                    {"LogicalName":"account","SchemaName":"Account","LogicalCollectionName":"accounts",
                     "PrimaryIdAttribute":"accountid","PrimaryNameAttribute":"name","EntitySetName":"accounts",
                     "Attributes":[
                       {"LogicalName":"name","SchemaName":"Name","AttributeType":"String",
                        "AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsPrimaryName":true,
                        "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                        "RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"description","SchemaName":"Description","AttributeType":"Memo",
                        "AttributeTypeName":{"Value":"MemoType"},"IsPrimaryId":false,"IsPrimaryName":false,
                        "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                        "RequiredLevel":{"Value":"None"}},
                       {"LogicalName":"accountnumber","SchemaName":"AccountNumber","AttributeType":"String",
                        "AttributeTypeName":{"Value":"StringType"},"IsPrimaryId":false,"IsPrimaryName":false,
                        "IsValidForRead":true,"IsValidForCreate":true,"IsValidForUpdate":true,"IsLogical":false,
                        "RequiredLevel":{"Value":"None"}}]}
                    """;
            else
                throw new InvalidOperationException("Unexpected performance metadata request: " + path);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
