using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;

namespace XrmTools.CodeGeneration;

internal sealed record EvaluatedProject(
    string? TargetFramework,
    string GenerationEnabled,
    bool IsSdkStyle,
    bool HasPackageReferences,
    string AssetsFile);

internal static class MsBuildEvaluation
{
    internal static bool IsProjectLoadFailure(Exception exception) => exception is InvalidProjectFileException;

    internal static EvaluatedProject Evaluate(ProjectLoadRequest request)
    {
        var globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = request.Configuration,
            ["Platform"] = request.Platform
        };
        using var collection = new ProjectCollection(globals);
        var project = collection.LoadProject(request.ProjectPath);
        var frameworks = project.GetPropertyValue("TargetFrameworks")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var singleFramework = project.GetPropertyValue("TargetFramework");
        if (string.IsNullOrWhiteSpace(request.TargetFramework) && frameworks.Length > 1)
            throw new InvalidOperationException(
                $"Project targets multiple frameworks ({string.Join(", ", frameworks)}); specify a target framework.");
        if (!string.IsNullOrWhiteSpace(request.TargetFramework) &&
            ((frameworks.Length > 0 && !frameworks.Contains(request.TargetFramework, StringComparer.OrdinalIgnoreCase)) ||
             (frameworks.Length == 0 && !string.IsNullOrWhiteSpace(singleFramework) &&
              !string.Equals(singleFramework, request.TargetFramework, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException(
                $"Target framework '{request.TargetFramework}' is not declared by the project.");

        var framework = request.TargetFramework ?? frameworks.SingleOrDefault() ?? singleFramework;
        if (frameworks.Length > 0 && !string.IsNullOrWhiteSpace(framework))
        {
            globals["TargetFramework"] = framework;
            using var innerCollection = new ProjectCollection(globals);
            return ReadProperties(innerCollection.LoadProject(request.ProjectPath), framework);
        }

        return ReadProperties(project, framework);
    }

    private static EvaluatedProject ReadProperties(Project project, string? framework)
    {
        var assetsFile = project.GetPropertyValue("ProjectAssetsFile");
        if (!string.IsNullOrEmpty(assetsFile) && !Path.IsPathRooted(assetsFile))
            assetsFile = Path.GetFullPath(assetsFile, Path.GetDirectoryName(project.FullPath)!);

        return new EvaluatedProject(
            string.IsNullOrWhiteSpace(framework) ? null : framework,
            project.GetPropertyValue("XrmToolsGenerate"),
            string.Equals(project.GetPropertyValue("UsingMicrosoftNETSdk"), "true", StringComparison.OrdinalIgnoreCase),
            project.GetItems("PackageReference").Count != 0,
            assetsFile);
    }
}
