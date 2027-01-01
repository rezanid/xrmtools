using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using XrmTools.CodeGeneration;

internal static class SemanticProfile
{
    private sealed record Sample(double Ms, long Bytes);

    public static async Task<int> RunAsync(string path, int iterations, int syntheticPlugins)
    {
        if (iterations < 2 || syntheticPlugins < 0)
            throw new ArgumentOutOfRangeException(nameof(iterations));
        var result = await ProjectContextLoader.OpenAsync(new(path, "Release", "AnyCPU"));
        using var context = result.Context ?? throw new InvalidOperationException(string.Join("\n", result.Diagnostics));
        var project = context.Project;
        if (syntheticPlugins > 0)
        {
            for (int first = 0; first < syntheticPlugins; first += 10)
            {
                var text = new StringBuilder("""
                    using Meta = XrmTools.Meta.Attributes;
                    namespace G3BProfile;
                    """);
                for (int i = first; i < Math.Min(first + 10, syntheticPlugins); i++)
                    text.AppendLine($$"""
                        [Meta.Plugin]
                        [Meta.Step("Create", "account", "name", Meta.Stages.PostOperation, Meta.ExecutionMode.Synchronous)]
                        public class Plugin{{i}}
                        {
                            [Meta.Dependency] public IService Service { get; set; }
                            public void Execute() { int value = {{i}}; }
                        }
                        """);
                project = project.AddDocument($"Synthetic{first}.cs", SourceText.From(text.ToString()),
                    filePath: Path.Combine(Path.GetDirectoryName(path)!, $"Synthetic{first}.cs")).Project;
            }
            project = project.AddDocument("SyntheticServices.cs", SourceText.From("""
                namespace G3BProfile;
                public interface IService { }
                public interface IShared { }
                public class Service : IService { public Service(IShared shared) { } }
                public class Shared : IShared { }
                """), filePath: Path.Combine(Path.GetDirectoryName(path)!, "SyntheticServices.cs")).Project;
        }

        Document? selected = null;
        CompilationUnitSyntax? root = null;
        foreach (var document in project.Documents)
        {
            var candidate = await document.GetSyntaxRootAsync() as CompilationUnitSyntax;
            if (candidate is null || !candidate.DescendantNodes().OfType<AttributeSyntax>()
                    .Any(a => a.Name.ToString().EndsWith("Step", StringComparison.Ordinal) &&
                              a.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax) ||
                !candidate.DescendantNodes().OfType<MethodDeclarationSyntax>().Any(m => m.Body is not null))
                continue;
            selected = document;
            root = candidate;
            break;
        }
        if (selected is null || root is null)
            throw new InvalidOperationException("No plugin step and method found.");
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().First(m => m.Body is not null);
        var bodyToken = method.Body!.DescendantTokens().First(token =>
            token.IsKind(SyntaxKind.IdentifierToken) && token.Text.Length > 0 &&
            token.Text.All(char.IsLetterOrDigit) && token.Text != new string('_', token.Text.Length));
        var body = root.ReplaceToken(bodyToken, SyntaxFactory.Identifier(new string('_', bodyToken.Text.Length))
            .WithTriviaFrom(bodyToken)).ToFullString();
        var attribute = root.DescendantNodes().OfType<AttributeSyntax>().First(a =>
            a.Name.ToString().EndsWith("Step", StringComparison.Ordinal) &&
            a.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax);
        var literal = (LiteralExpressionSyntax)attribute.ArgumentList!.Arguments[0].Expression;
        var declaration = root.ReplaceNode(literal, SyntaxFactory.LiteralExpression(
            SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal("G3BMeasure"))).ToFullString();
        var initialCompilation = await project.GetCompilationAsync() ?? throw new InvalidOperationException("No compilation.");
        var errors = initialCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        var initial = await GenerationDeclarationAnalyzer.AnalyzeAsync(project, initialCompilation, 0,
            context.TargetFramework, CancellationToken.None);
        if (syntheticPlugins > 0 &&
            initial.Plugins.Count(plugin => plugin.TypeName.StartsWith("G3BProfile.Plugin", StringComparison.Ordinal)) != syntheticPlugins)
            throw new InvalidOperationException("Synthetic plugin declarations were not all discovered.");
        var results = new Dictionary<string, Dictionary<string, List<Sample>>>();
        var original = (await selected.GetTextAsync()).ToString();
        using var incrementalWorkspace = MSBuildWorkspace.Create();
        using var incremental = new ProjectContext(incrementalWorkspace, project, context.TargetFramework,
            context.GenerationEnabled);
        var incrementalResults = new Dictionary<string, List<Sample>>();
        var reuseCounts = new Dictionary<string, int>();

        for (int iteration = -2; iteration < iterations; iteration++)
        {
            foreach (var (name, text) in iteration % 2 == 0
                         ? new[] { ("body", body), ("declaration", declaration) }
                         : new[] { ("declaration", declaration), ("body", body) })
            {
                // Each sample starts from a newly compiled original, rather than a previously edited snapshot.
                var originalProject = project.GetDocument(selected.Id)!.WithText(SourceText.From(original)).Project;
                _ = await originalProject.GetCompilationAsync();
                var phases = new Dictionary<string, Sample>();
                long timestamp = Stopwatch.GetTimestamp();
                long allocated = GC.GetTotalAllocatedBytes(true);
                long totalTimestamp = timestamp;
                long totalAllocated = allocated;
                var edited = originalProject.GetDocument(selected.Id)!.WithText(SourceText.From(text)).Project;
                Record("update");
                var generated = await edited.GetSourceGeneratedDocumentsAsync();
                _ = generated.Count();
                Record("generated-documents-including-compilation");
                var compilation = await edited.GetCompilationAsync() ?? throw new InvalidOperationException("No compilation.");
                Record("compilation-after-generators");
                long analysisTimestamp = Stopwatch.GetTimestamp();
                long analysisAllocated = GC.GetTotalAllocatedBytes(true);
                var snapshot = await GenerationDeclarationAnalyzer.AnalyzeAsync(edited, compilation, iteration,
                    context.TargetFramework, CancellationToken.None, (phase, ms, bytes) =>
                        phases[phase] = new(ms, bytes));
                phases["analysis-total"] = new(Stopwatch.GetElapsedTime(analysisTimestamp).TotalMilliseconds,
                    GC.GetTotalAllocatedBytes(true) - analysisAllocated);
                phases["total"] = new(Stopwatch.GetElapsedTime(totalTimestamp).TotalMilliseconds,
                    GC.GetTotalAllocatedBytes(true) - totalAllocated);
                if ((name == "declaration") == (snapshot.Fingerprint == initial.Fingerprint))
                    throw new InvalidOperationException($"Unexpected fingerprint for {name} edit.");
                if (iteration >= 0)
                {
                    if (!results.TryGetValue(name, out var aggregate))
                        results.Add(name, aggregate = []);
                    foreach (var (phase, sample) in phases)
                    {
                        if (!aggregate.TryGetValue(phase, out var samples))
                            aggregate.Add(phase, samples = []);
                        samples.Add(sample);
                    }
                }

                incremental.UpdateDocument(selected.FilePath!, original);
                var previous = await incremental.AnalyzeDeclarationsAsync();
                long incrementalTimestamp = Stopwatch.GetTimestamp();
                long incrementalAllocated = GC.GetTotalAllocatedBytes(true);
                incremental.UpdateDocument(selected.FilePath!, text);
                var incrementalSnapshot = await incremental.AnalyzeDeclarationsAsync();
                var incrementalSample = new Sample(Stopwatch.GetElapsedTime(incrementalTimestamp).TotalMilliseconds,
                    GC.GetTotalAllocatedBytes(true) - incrementalAllocated);
                if (incrementalSnapshot.Fingerprint != snapshot.Fingerprint)
                    throw new InvalidOperationException($"Incremental result differed for {name} edit.");
                if (iteration >= 0)
                {
                    if (!incrementalResults.TryGetValue(name, out var samples))
                        incrementalResults.Add(name, samples = []);
                    samples.Add(incrementalSample);
                    if (previous.Plugins.Length > 0 && ReferenceEquals(previous.Plugins[0], incrementalSnapshot.Plugins[0]))
                        reuseCounts[name] = reuseCounts.GetValueOrDefault(name) + 1;
                }

                void Record(string phase)
                {
                    long now = Stopwatch.GetTimestamp();
                    long bytes = GC.GetTotalAllocatedBytes(true);
                    phases[phase] = new(Stopwatch.GetElapsedTime(timestamp, now).TotalMilliseconds, bytes - allocated);
                    timestamp = Stopwatch.GetTimestamp();
                    allocated = GC.GetTotalAllocatedBytes(true);
                }
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            project = Path.GetFileName(path),
            syntheticPlugins,
            plugins = initial.Plugins.Length,
            documents = initial.DocumentsAnalyzed,
            mappings = initial.ImplementationMappings.Length,
            iterations,
            incremental = incrementalResults.ToDictionary(pair => pair.Key, pair => Summarize(pair.Value)),
            reuseCounts,
            phases = results.ToDictionary(pair => pair.Key, pair => pair.Value.ToDictionary(
                phase => phase.Key, phase => Summarize(phase.Value)))
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static object Summarize(List<Sample> samples)
    {
        var times = samples.Select(s => s.Ms).Order().ToArray();
        var bytes = samples.Select(s => s.Bytes).Order().ToArray();
        int p50 = (int)Math.Ceiling(samples.Count * .5) - 1;
        int p95 = (int)Math.Ceiling(samples.Count * .95) - 1;
        return new { p50Ms = times[p50], p95Ms = times[p95], p50Bytes = bytes[p50], p95Bytes = bytes[p95] };
    }
}
