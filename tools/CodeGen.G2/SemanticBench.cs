using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using XrmTools.CodeGeneration;

internal static class SemanticBench
{
    private sealed record Sample(double Ms, long AllocatedBytes);

    public static async Task<int> RunAsync(string projectPath, int iterations)
    {
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations), "At least one sample is required.");

        var openWatch = Stopwatch.StartNew();
        var result = await ProjectContextLoader.OpenAsync(new(projectPath, "Release", "AnyCPU"));
        if (result.Context is null)
            throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
        using var context = result.Context;
        double openMs = openWatch.Elapsed.TotalMilliseconds;
        var compilation = await context.GetCompilationAsync() ??
            throw new InvalidOperationException("The evaluated project did not produce a compilation.");
        var compilationErrors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).ToArray();

        var documents = context.Project.Documents.Where(document =>
            document.FilePath is not null &&
            !document.Name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) &&
            !document.Name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) &&
            !document.Name.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        Document? selected = null;
        CompilationUnitSyntax? originalRoot = null;
        foreach (var document in documents)
        {
            var root = await document.GetSyntaxRootAsync();
            if (root is null || !root.DescendantNodes().OfType<AttributeSyntax>()
                    .Any(attribute => attribute.Name.ToString().EndsWith("Plugin", StringComparison.Ordinal)))
                continue;
            var step = root.DescendantNodes().OfType<AttributeSyntax>().FirstOrDefault(attribute =>
                attribute.Name.ToString().EndsWith("Step", StringComparison.Ordinal) &&
                attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax);
            if (step is null)
                continue;
            selected = document;
            originalRoot = (CompilationUnitSyntax)root;
            break;
        }
        if (selected is null || originalRoot is null)
            throw new InvalidOperationException("No source plugin with a literal step declaration was found.");

        var originalText = (await selected.GetTextAsync()).ToString();
        var method = originalRoot.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(declaration => declaration.Body is not null)
            ?? throw new InvalidOperationException("The selected plugin has no block-bodied method.");
        var bodyEdit = originalRoot.ReplaceNode(method.Body!, method.Body!.AddStatements(SyntaxFactory.EmptyStatement()))
            .ToFullString();
        var stepAttribute = originalRoot.DescendantNodes().OfType<AttributeSyntax>().First(attribute =>
            attribute.Name.ToString().EndsWith("Step", StringComparison.Ordinal) &&
            attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax);
        var firstArgument = (LiteralExpressionSyntax)stepAttribute.ArgumentList!.Arguments[0].Expression;
        var declarationEdit = originalRoot.ReplaceNode(firstArgument, SyntaxFactory.LiteralExpression(
            SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal("G3BMeasure"))).ToFullString();

        var coldBefore = GC.GetTotalAllocatedBytes(true);
        var coldWatch = Stopwatch.StartNew();
        var first = await context.AnalyzeDeclarationsAsync();
        var cold = new Sample(coldWatch.Elapsed.TotalMilliseconds,
            GC.GetTotalAllocatedBytes(true) - coldBefore);

        var warm = new List<Sample>(iterations);
        for (int index = 0; index < iterations; index++)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            var watch = Stopwatch.StartNew();
            var cached = await context.AnalyzeDeclarationsAsync();
            warm.Add(new(watch.Elapsed.TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - before));
            if (!ReferenceEquals(first, cached))
                throw new InvalidOperationException("A repeated unchanged snapshot was not reused.");
        }

        var body = await MeasureEditsAsync(bodyEdit, first.Fingerprint, expectChangedFingerprint: false);
        var declaration = await MeasureEditsAsync(declarationEdit, first.Fingerprint, expectChangedFingerprint: true);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            project = Path.GetFileName(projectPath),
            targetFramework = first.TargetFramework,
            workspaceOpenMs = Math.Round(openMs, 2),
            documents = first.DocumentsAnalyzed,
            references = context.Project.MetadataReferences.Count(),
            entities = first.Entities.Length,
            entityNames = first.Entities.Select(entity => entity.LogicalName).Order(StringComparer.OrdinalIgnoreCase),
            plugins = first.Plugins.Length,
            customApis = first.Plugins.Count(plugin => plugin.CustomApi is not null),
            pluginDeclarations = first.Plugins.Select(plugin => new
            {
                plugin.TypeName,
                plugin.SourcePaths,
                steps = plugin.Steps.Select(step => new
                {
                    step.MessageName,
                    step.PrimaryEntityName,
                    images = step.Images.Select(image => new
                    {
                        image.ImageType,
                        image.Name,
                        image.EntityAlias,
                        image.Attributes
                    })
                }),
                customApi = plugin.CustomApi is { } api ? new
                {
                    api.UniqueName,
                    api.RequestTypeName,
                    api.ResponseTypeName,
                    request = api.RequestParameters.Select(parameter => new
                    {
                        parameter.Name,
                        parameter.TypeName,
                        parameter.CustomApiType,
                        parameter.IsOptional
                    }),
                    response = api.ResponseProperties.Select(property => new
                    {
                        property.Name,
                        property.TypeName,
                        property.CustomApiType
                    })
                } : null,
                dependencyNodes = CountDependencies(plugin.DependencyGraph)
            }),
            compilationErrorCount = compilationErrors.Length,
            compilationErrors,
            implementationMappings = first.ImplementationMappings.Length,
            diagnosticCount = first.Diagnostics.Length,
            fingerprint = first.Fingerprint,
            cold,
            warm = Summarize(warm),
            unrelatedMethodBodyEdit = Summarize(body),
            declarationEdit = Summarize(declaration)
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;

        async Task<List<Sample>> MeasureEditsAsync(
            string editedText,
            string originalFingerprint,
            bool expectChangedFingerprint)
        {
            var samples = new List<Sample>(iterations);
            for (int index = 0; index < iterations; index++)
            {
                context.UpdateDocument(selected.FilePath!, originalText);
                _ = await context.AnalyzeDeclarationsAsync();
                var before = GC.GetTotalAllocatedBytes(true);
                var watch = Stopwatch.StartNew();
                context.UpdateDocument(selected.FilePath!, editedText);
                var snapshot = await context.AnalyzeDeclarationsAsync();
                samples.Add(new(watch.Elapsed.TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - before));
                if (expectChangedFingerprint == string.Equals(snapshot.Fingerprint, originalFingerprint, StringComparison.Ordinal))
                    throw new InvalidOperationException("Fingerprint did not match the expected edit classification.");
            }
            return samples;
        }
    }

    private static object Summarize(IReadOnlyCollection<Sample> samples)
    {
        var orderedTimes = samples.Select(sample => sample.Ms).Order().ToArray();
        var orderedAllocations = samples.Select(sample => sample.AllocatedBytes).Order().ToArray();
        return new
        {
            count = samples.Count,
            p50Ms = Percentile(orderedTimes, .50),
            p95Ms = Percentile(orderedTimes, .95),
            allocatedBytesP50 = Percentile(orderedAllocations, .50)
        };
    }

    private static double Percentile(double[] values, double percentile) =>
        values[Math.Clamp((int)Math.Ceiling(percentile * values.Length) - 1, 0, values.Length - 1)];

    private static long Percentile(long[] values, double percentile) =>
        values[Math.Clamp((int)Math.Ceiling(percentile * values.Length) - 1, 0, values.Length - 1)];

    private static int CountDependencies(GenerationDependencyNode root)
    {
        var count = 0;
        var pending = new Stack<GenerationDependencyNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            count++;
            foreach (var dependency in node.Dependencies)
                pending.Push(dependency);
        }
        return count;
    }
}
