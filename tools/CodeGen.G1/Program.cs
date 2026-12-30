using System.Diagnostics;
using System.Text.Json;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

if (args.Length == 5 && args[0] == "--g1c")
{
    MSBuildLocator.RegisterMSBuildPath(Path.GetFullPath(args[1]));
    return await G1CWorkspace.RunAsync(Path.GetFullPath(args[2]), args[3], int.Parse(args[4]));
}

if (args.Length == 4 && args[0] == "--snapshot")
{
    MSBuildLocator.RegisterMSBuildPath(Path.GetFullPath(args[1]));
    return await BootstrapSnapshot.SaveAsync(Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
}

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: CodeGen.G1 <sdk-msbuild-directory> <isolated-project.csproj>");
    return 2;
}

MSBuildLocator.RegisterMSBuildPath(Path.GetFullPath(args[0]));
return await Probe.RunAsync(Path.GetFullPath(args[1]));

internal static class Probe
{
    private const string AttributePrefix = "XrmTools.Meta.Attributes.";

    public static async Task<int> RunAsync(string projectPath)
    {
        var started = Stopwatch.StartNew();
        var events = new List<string>();
        using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["Configuration"] = "Release",
            ["Platform"] = "AnyCPU"
        });
        workspace.RegisterWorkspaceFailedHandler(e => events.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}"));
        var before = GC.GetTotalAllocatedBytes(true);
        var watch = Stopwatch.StartNew();
        var project = await workspace.OpenProjectAsync(projectPath);
        var open = Measure(watch, before);
        before = GC.GetTotalAllocatedBytes(true);
        watch.Restart();
        var compilation = await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("No compilation returned.");
        var compile = Measure(watch, before);
        before = GC.GetTotalAllocatedBytes(true);
        watch.Restart();
        var generated = (await project.GetSourceGeneratedDocumentsAsync()).ToArray();
        var generatedTime = Measure(watch, before);
        before = GC.GetTotalAllocatedBytes(true);
        watch.Restart();
        var diagnostics = compilation.GetDiagnostics();
        var diagnosticsTime = Measure(watch, before);
        var analysis = new List<object>();
        for (var iteration = 0; iteration < 4; iteration++)
        {
            before = GC.GetTotalAllocatedBytes(true);
            watch.Restart();
            var facts = await AnalyzeAsync(project, compilation);
            analysis.Add(new { timing = Measure(watch, before), facts });
        }

        before = GC.GetTotalAllocatedBytes(true);
        watch.Restart();
        var firstInput = project.Documents.First(d => d.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
        var currentText = await firstInput.GetTextAsync();
        var changed = firstInput.WithText(SourceText.From(currentText.ToString() + "\n", currentText.Encoding)).Project;
        var changedCompilation = await changed.GetCompilationAsync()
            ?? throw new InvalidOperationException("No changed compilation returned.");
        await AnalyzeAsync(changed, changedCompilation);
        var changedAnalysis = Measure(watch, before);

        var generators = new List<string>();
        foreach (var reference in project.AnalyzerReferences)
            generators.AddRange(reference.GetGenerators(LanguageNames.CSharp)
                .Select(g => $"{g.GetType().FullName} ({reference.Display})"));

        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        var result = new
        {
            project = Path.GetFileName(projectPath),
            elapsedMs = Math.Round(started.Elapsed.TotalMilliseconds, 2),
            open,
            compilation = compile,
            sourceGeneratedDocuments = generatedTime,
            diagnosticEvaluation = diagnosticsTime,
            documents = project.Documents.Count(),
            references = compilation.References.Count(),
            languageVersion = ((CSharpParseOptions)project.ParseOptions!).LanguageVersion.ToString(),
            nullable = ((CSharpCompilationOptions)compilation.Options).NullableContextOptions.ToString(),
            defines = ((CSharpParseOptions)project.ParseOptions!).PreprocessorSymbolNames.ToArray(),
            generatorReferences = generators,
            generatedDocuments = generated.Select(d => d.Name).OrderBy(n => n).ToArray(),
            attributeTypes = new[] { "PluginAttribute", "EntityAttribute", "StepAttribute", "ImageAttribute", "DependencyAttribute" }
                .ToDictionary(n => n, n => compilation.GetTypeByMetadataName(AttributePrefix + n) is not null),
            dependencyScope = compilation.GetTypeByMetadataName("XrmTools.DependencyScope`1") is not null,
            pluginAttributeAccessibility = compilation.GetTypeByMetadataName(AttributePrefix + "PluginAttribute")?.DeclaredAccessibility.ToString(),
            conditionalType = compilation.GetTypeByMetadataName("G1Conditional.TrueBranch") is not null,
            errorCount = errors.Length,
            errorGroups = errors.GroupBy(e => e.Id).OrderByDescending(g => g.Count()).Take(12)
                .Select(g => new { id = g.Key, count = g.Count(), example = g.First().GetMessage() }).ToArray(),
            workspaceDiagnostics = events,
            analysis,
            changedAnalysis
        };
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<object> AnalyzeAsync(Project project, Compilation compilation)
    {
        var attrs = compilation.Assembly.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString().StartsWith(AttributePrefix, StringComparison.Ordinal) == true)
            .Select(a => new
            {
                name = a.AttributeClass!.Name,
                arguments = a.ConstructorArguments.Select(v => v.ToCSharpString()).ToArray(),
                named = a.NamedArguments.Select(v => $"{v.Key}={v.Value.ToCSharpString()}").ToArray()
            }).OrderBy(a => a.name).ToArray();
        var plugins = new List<object>();
        foreach (var document in project.Documents.Where(d => d.FilePath is not null &&
                     !d.Name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) &&
                     !d.Name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) &&
                     !d.Name.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase)))
        {
            var root = await document.GetSyntaxRootAsync();
            var semantic = await document.GetSemanticModelAsync();
            if (root is null || semantic is null) continue;
            foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (semantic.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol) continue;
                var relevant = symbol.GetAttributes()
                    .Where(a => a.AttributeClass?.ToDisplayString().StartsWith(AttributePrefix, StringComparison.Ordinal) == true)
                    .Select(a => a.AttributeClass!.Name).ToArray();
                if (!relevant.Contains("PluginAttribute")) continue;
                var dependencies = symbol.GetMembers().OfType<IPropertySymbol>()
                    .Where(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == AttributePrefix + "DependencyAttribute"))
                    .Select(p => $"{p.Name}:{p.Type.ToDisplayString()}").ToArray();
                plugins.Add(new { name = symbol.ToDisplayString(), attributes = relevant, dependencies });
            }
        }
        var orchestrator = compilation.GetTypeByMetadataName("XrmGenTest.ContactOrchestrator");
        var constructorParameters = orchestrator?.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared)
            .SelectMany(c => c.Parameters.Select(p => p.Type.ToDisplayString())).ToArray() ?? [];
        return new
        {
            assemblyAttributes = attrs,
            plugins,
            crossDocumentConstructorParameters = constructorParameters,
            generatedAttachmentResolved = compilation.GetTypeByMetadataName("XrmGenTest.Attachment") is not null
        };
    }

    private static object Measure(Stopwatch watch, long before) => new
    {
        ms = Math.Round(watch.Elapsed.TotalMilliseconds, 2),
        allocatedBytes = GC.GetTotalAllocatedBytes(true) - before
    };
}
