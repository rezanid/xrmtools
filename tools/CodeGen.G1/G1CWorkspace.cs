using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

internal static class G1CWorkspace
{
    private record Sample(double Ms, long AllocatedBytes);

    public static async Task<int> RunAsync(string path, string mode, int iterations)
    {
        var failures = new List<string>();
        var process = Process.GetCurrentProcess();
        using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["Configuration"] = "Release", ["Platform"] = "AnyCPU"
        });
        workspace.RegisterWorkspaceFailedHandler(e => failures.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}"));
        process.Refresh();
        var privateBeforeOpen = process.PrivateMemorySize64;
        var allocated = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        var project = await workspace.OpenProjectAsync(path);
        var open = Take(clock, allocated);
        process.Refresh();
        var privateAfterOpen = process.PrivateMemorySize64;
        allocated = GC.GetTotalAllocatedBytes(true);
        clock.Restart();
        var compilation = await project.GetCompilationAsync() ?? throw new InvalidOperationException("No compilation.");
        var firstCompilation = Take(clock, allocated);
        process.Refresh();
        var privateAfterCompilation = process.PrivateMemorySize64;
        if (failures.Count != 0) throw new InvalidOperationException(string.Join("; ", failures));
        if (compilation.GetTypeByMetadataName("XrmTools.Meta.Attributes.PluginAttribute") == null ||
            compilation.GetTypeByMetadataName("XrmTools.DependencyScope`1") == null)
            throw new InvalidOperationException("Configured attribute generator output is missing.");

        var result = new Dictionary<string, object>
        {
            ["project"] = project.Name, ["open"] = open, ["firstCompilation"] = firstCompilation,
            ["privateBytesBeforeOpen"] = privateBeforeOpen, ["privateBytesAfterOpen"] = privateAfterOpen,
            ["privateBytesAfterCompilation"] = privateAfterCompilation,
            ["managedBytesAfterCompilation"] = GC.GetTotalMemory(false),
            ["documents"] = project.Documents.Count(), ["references"] = compilation.References.Count(),
            ["generatedDocuments"] = (await project.GetSourceGeneratedDocumentsAsync()).Count(),
            ["workspaceDiagnostics"] = failures
        };
        if (mode == "warm")
        {
            var name = project.Name == "ClassicPluginsCS13" ? "ContactGreetingPlugin.cs" : "Plugin1.cs";
            var document = project.Documents.Single(d => d.Name == name);
            var original = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync() ?? throw new InvalidOperationException("No syntax root."));
            var step = original.DescendantNodes().OfType<AttributeSyntax>()
                .First(a => a.Name.ToString() == "Step" && a.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax);
            var argument = (LiteralExpressionSyntax)step.ArgumentList!.Arguments[0].Expression;
            var updatedStep = original.ReplaceNode(argument, SyntaxFactory.LiteralExpression(
                SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal("G1Changed")));
            var method = original.DescendantNodes().OfType<MethodDeclarationSyntax>().First(m => m.Body != null);
            var updatedBody = original.ReplaceNode(method.Body!, method.Body!.AddStatements(SyntaxFactory.EmptyStatement()));
            if (!original.IsEquivalentTo(updatedBody, topLevel: true) || original.IsEquivalentTo(updatedStep, topLevel: true))
                throw new InvalidOperationException("Syntax gate did not distinguish method body and attribute edit.");
            var originalTree = await document.GetSyntaxTreeAsync() ?? throw new InvalidOperationException("No syntax tree.");
            var bodyText = SourceText.From(updatedBody.ToFullString());
            var stepText = SourceText.From(updatedStep.ToFullString());
            var originalFact = Fact(compilation, project.Name);
            var changedProject = document.WithText(stepText).Project;
            var changedCompilation = await changedProject.GetCompilationAsync() ?? throw new InvalidOperationException("No updated compilation.");
            var changedFact = Fact(changedCompilation, project.Name);
            if (originalFact == changedFact || !changedFact.Contains("G1Changed", StringComparison.Ordinal))
                throw new InvalidOperationException("Changed attribute was not semantically observed.");
            var direct = compilation.ReplaceSyntaxTree(originalTree, originalTree.WithChangedText(stepText));
            if (Fact(direct, project.Name) != changedFact)
                throw new InvalidOperationException("Direct compilation disagrees on selected changed plugin attribute.");
            var oldGenerated = await GeneratedTexts(project);
            var newGenerated = await GeneratedTexts(changedProject);
            if (!oldGenerated.SequenceEqual(newGenerated))
                throw new InvalidOperationException("This selected edit changed generator output; direct reuse is not comparable.");

            var noChange = new List<Sample>();
            var gate = new List<Sample>();
            var workspaceBody = new List<Sample>();
            var workspaceStep = new List<Sample>();
            var directBody = new List<Sample>();
            var directStep = new List<Sample>();
            for (var i = 0; i < iterations + 5; i++)
            {
                var sample = await MeasureAsync(async () => { var c = await project.GetCompilationAsync(); _ = Fact(c!, project.Name); });
                if (i >= 5) noChange.Add(sample);
                sample = await MeasureAsync(() => { var tree = originalTree.WithChangedText(bodyText); if (!original.IsEquivalentTo(tree.GetRoot(), topLevel: true)) throw new InvalidOperationException("Unexpected gate result."); return Task.CompletedTask; });
                if (i >= 5) gate.Add(sample);
                sample = await MeasureAsync(async () => { var c = await document.WithText(bodyText).Project.GetCompilationAsync(); if (Fact(c!, project.Name) != originalFact) throw new InvalidOperationException("Body changed selected facts."); });
                if (i >= 5) workspaceBody.Add(sample);
                sample = await MeasureAsync(async () => { var c = await document.WithText(stepText).Project.GetCompilationAsync(); if (Fact(c!, project.Name) != changedFact) throw new InvalidOperationException("Step fact differs."); });
                if (i >= 5) workspaceStep.Add(sample);
                sample = await MeasureAsync(() => { var c = compilation.ReplaceSyntaxTree(originalTree, originalTree.WithChangedText(bodyText)); if (Fact(c, project.Name) != originalFact) throw new InvalidOperationException("Direct body fact differs."); return Task.CompletedTask; });
                if (i >= 5) directBody.Add(sample);
                sample = await MeasureAsync(() => { var c = compilation.ReplaceSyntaxTree(originalTree, originalTree.WithChangedText(stepText)); if (Fact(c, project.Name) != changedFact) throw new InvalidOperationException("Direct step fact differs."); return Task.CompletedTask; });
                if (i >= 5) directStep.Add(sample);
            }
            result["warm"] = new { noChange, syntaxBodyGate = gate, workspaceBody, workspaceStep, directBody, directStep };
            result["proof"] = new { originalFact, changedFact, generatedDocumentsUnchanged = true };
            process.Refresh();
            result["privateBytesAfterWarm"] = process.PrivateMemorySize64;
        }
        else if (mode != "cold") throw new ArgumentException("Expected cold or warm mode.");
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    private static string Fact(Compilation compilation, string project)
    {
        var name = project == "ClassicPluginsCS13" ? "XrmGenTest.ContactGreetingPlugin" : "SdkPluginsCS10.Plugin1";
        var symbol = compilation.GetTypeByMetadataName(name) ?? throw new InvalidOperationException("Plugin not found.");
        return string.Join("|", symbol.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.StepAttribute")
            .Select(a => string.Join(",", a.ConstructorArguments.Select(c => c.ToCSharpString()))));
    }

    private static async Task<string[]> GeneratedTexts(Project project)
    {
        var list = new List<string>();
        foreach (var doc in await project.GetSourceGeneratedDocumentsAsync())
            list.Add(doc.Name + ":" + (await doc.GetTextAsync()).ToString());
        list.Sort(StringComparer.Ordinal);
        return list.ToArray();
    }

    private static async Task<Sample> MeasureAsync(Func<Task> action)
    {
        var before = GC.GetTotalAllocatedBytes(true);
        var clock = Stopwatch.StartNew();
        await action();
        return Take(clock, before);
    }

    private static Sample Take(Stopwatch clock, long allocated) =>
        new(clock.Elapsed.TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - allocated);
}
