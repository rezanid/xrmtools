using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using XrmTools.CodeGeneration;

if (args.Length == 2 && args[0] == "render" && int.TryParse(args[1], out var renderIterations))
    return await RenderBench.RunAsync(renderIterations);

if (args.Length == 3 && args[0] == "semantic" && int.TryParse(args[2], out var semanticIterations))
    return await SemanticBench.RunAsync(args[1], semanticIterations);

if (args.Length == 4 && args[0] == "semantic-profile" && int.TryParse(args[2], out var profileIterations) &&
    int.TryParse(args[3], out var syntheticPlugins))
    return await SemanticProfile.RunAsync(args[1], profileIterations, syntheticPlugins);

if (args.Length == 3 && args[2] == "profile")
    return await Profile.RunAsync(args[0]);

if (args.Length != 3 || !int.TryParse(args[2], out var iterations) || iterations < 0)
    throw new ArgumentException("Expected: project.csproj classic|sdk iterations");
var classic = args[1] == "classic";
var stopwatch = Stopwatch.StartNew();
var result = await ProjectContextLoader.OpenAsync(new(args[0], "Release", "AnyCPU"));
if (result.Context is null)
    throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
using var context = result.Context;
var openMs = stopwatch.Elapsed.TotalMilliseconds;
var compilation = await context.GetCompilationAsync() ?? throw new InvalidOperationException("No compilation.");
if (compilation.GetTypeByMetadataName("XrmTools.Meta.Attributes.PluginAttribute") is null ||
    compilation.GetTypeByMetadataName("XrmTools.DependencyScope`1") is null)
    throw new InvalidOperationException("The configured attribute generator did not run.");
var name = classic ? "XrmGenTest.ContactGreetingPlugin" : "SdkPluginsCS10.Plugin1";
string Fact(Compilation c) => string.Join("|", (c.GetTypeByMetadataName(name) ??
        throw new InvalidOperationException($"Missing {name}.")).GetAttributes()
    .Where(a => a.AttributeClass?.ToDisplayString() == "XrmTools.Meta.Attributes.StepAttribute")
    .Select(a => string.Join(",", a.ConstructorArguments.Select(v => v.ToCSharpString()))));
var originalFact = Fact(compilation);
if (string.IsNullOrEmpty(originalFact))
    throw new InvalidOperationException("The selected plugin has no step facts.");
var documentName = classic ? "ContactGreetingPlugin.cs" : "Plugin1.cs";
var document = context.Project.Documents.Single(d => d.Name == documentName);
var root = (CompilationUnitSyntax)(await document.GetSyntaxRootAsync() ?? throw new InvalidOperationException("No syntax root."));
var step = root.DescendantNodes().OfType<AttributeSyntax>()
    .First(a => a.Name.ToString() == "Step" && a.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax);
var argument = (LiteralExpressionSyntax)step.ArgumentList!.Arguments[0].Expression;
var stepText = root.ReplaceNode(argument, SyntaxFactory.LiteralExpression(
    SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal("G1Changed"))).ToFullString();
var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().First(m => m.Body != null);
var bodyText = root.ReplaceNode(method.Body!, method.Body!.AddStatements(SyntaxFactory.EmptyStatement())).ToFullString();
var originalText = root.ToFullString();
var body = new List<double>();
var changed = new List<double>();
for (var index = 0; index < iterations + (iterations == 0 ? 0 : 5); index++)
{
    foreach (var (text, samples, expectedChange) in new[] { (bodyText, body, false), (stepText, changed, true) })
    {
        context.UpdateDocument(document.FilePath!, originalText);
        _ = await context.GetCompilationAsync();
        stopwatch.Restart();
        context.UpdateDocument(document.FilePath!, text);
        var current = await context.GetCompilationAsync() ?? throw new InvalidOperationException("No updated compilation.");
        var fact = Fact(current);
        if (expectedChange != fact.Contains("G1Changed", StringComparison.Ordinal))
            throw new InvalidOperationException("The selected changed fact was not observed.");
        stopwatch.Stop();
        if (index >= 5)
            samples.Add(stopwatch.Elapsed.TotalMilliseconds);
    }
}
using var process = Process.GetCurrentProcess();
process.Refresh();
Console.WriteLine(JsonSerializer.Serialize(new
{
    openAndCompilationMs = openMs,
    documentCount = context.Project.Documents.Count(),
    references = compilation.References.Count(),
    generatedDocuments = (await context.Project.GetSourceGeneratedDocumentsAsync()).Count(),
    sdkSymbols = ((CSharpParseOptions)context.Project.ParseOptions!).PreprocessorSymbolNames
        .Where(value => value.StartsWith("SELECTED_SDK_", StringComparison.Ordinal)).ToArray(),
    privateBytes = process.PrivateMemorySize64,
    bodyMs = body,
    stepMs = changed
}));
return 0;
