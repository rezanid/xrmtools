using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

internal static class BootstrapSnapshot
{
    public static async Task<int> SaveAsync(string projectPath, string destination)
    {
        var failures = new List<string>();
        using var workspace = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["Configuration"] = "Release",
            ["Platform"] = "AnyCPU"
        });
        workspace.RegisterWorkspaceFailedHandler(e => failures.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}"));
        var project = await workspace.OpenProjectAsync(projectPath);
        var compilation = await project.GetCompilationAsync() ?? throw new InvalidOperationException("No compilation.");
        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
        var documents = new List<object>();
        foreach (var document in project.Documents.Where(d => d.FilePath is not null && File.Exists(d.FilePath)))
            documents.Add(new { document.Name, document.FilePath, Text = (await document.GetTextAsync()).ToString() });
        foreach (var document in await project.GetSourceGeneratedDocumentsAsync())
            documents.Add(new { document.Name, document.FilePath, Text = (await document.GetTextAsync()).ToString() });
        var references = compilation.References.Select(r =>
            r is PortableExecutableReference p && p.FilePath is not null
                ? p.FilePath
                : throw new InvalidOperationException("Snapshot cannot represent reference: " + r.Display)).ToArray();
        var options = (CSharpParseOptions)project.ParseOptions!;
        var snapshot = new
        {
            project.Name,
            LanguageVersion = options.LanguageVersion.ToString(),
            Defines = options.PreprocessorSymbolNames.ToArray(),
            Nullable = ((CSharpCompilationOptions)compilation.Options).NullableContextOptions.ToString(),
            References = references,
            Documents = documents
        };
        await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(snapshot));
        return 0;
    }
}
