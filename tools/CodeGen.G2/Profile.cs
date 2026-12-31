using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis.MSBuild;
using XrmTools.CodeGeneration;

internal static class Profile
{
    internal static async Task<int> RunAsync(string path)
    {
        path = Path.GetFullPath(path);
        var type = typeof(ProjectContextLoader);
        var findSdk = type.GetMethod("FindSdkAsync", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("SDK resolver not found.");
        var register = type.GetMethod("RegisterSdk", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("SDK registration not found.");
        var timer = Stopwatch.StartNew();
        var sdk = await (Task<string>)findSdk.Invoke(null, [Path.GetDirectoryName(path)!, CancellationToken.None])!;
        var discoveryMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        register.Invoke(null, [sdk]);
        var registrationMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var evaluated = MsBuildEvaluation.Evaluate(new(path, "Release", "AnyCPU"));
        var evaluationMs = timer.Elapsed.TotalMilliseconds;
        var properties = new Dictionary<string, string> { ["Configuration"] = "Release", ["Platform"] = "AnyCPU" };
        if (evaluated.TargetFramework is not null)
            properties["TargetFramework"] = evaluated.TargetFramework;
        timer.Restart();
        using var workspace = MSBuildWorkspace.Create(properties);
        var creationMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var project = await workspace.OpenProjectAsync(path);
        var openMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        _ = await project.GetCompilationAsync() ?? throw new InvalidOperationException("No compilation.");
        var compilationMs = timer.Elapsed.TotalMilliseconds;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            discoveryMs, registrationMs, evaluationMs, creationMs, openMs, compilationMs
        }));
        return 0;
    }
}
