using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace XrmTools.CodeGeneration;

public static class ProjectContextLoader
{
    private static readonly object RegistrationLock = new();
    private static string? _registeredSdkPath;

    public static async Task<ProjectLoadResult> OpenAsync(
        ProjectLoadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ProjectPath) ||
            string.IsNullOrWhiteSpace(request.Configuration) ||
            string.IsNullOrWhiteSpace(request.Platform))
            return Failure("project.invalid_request", "A project path, configuration and platform are required.");

        string projectPath;
        try
        {
            projectPath = Path.GetFullPath(request.ProjectPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Failure("project.invalid_path", ex.Message);
        }
        if (!File.Exists(projectPath))
            return Failure("project.not_found", $"Project '{projectPath}' was not found.");
        if (!string.Equals(Path.GetExtension(projectPath), ".csproj", StringComparison.OrdinalIgnoreCase))
            return Failure("project.unsupported", "Only C# project files are supported.");

        request = request with
        {
            ProjectPath = projectPath,
            TargetFramework = string.IsNullOrWhiteSpace(request.TargetFramework) ? null : request.TargetFramework.Trim()
        };
        try
        {
            var sdkPath = await FindSdkAsync(Path.GetDirectoryName(projectPath)!, cancellationToken).ConfigureAwait(false);
            RegisterSdk(sdkPath);
            return await OpenRegisteredAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Failure("project.load_failed", ex.Message);
        }
        catch (BadImageFormatException ex)
        {
            return Failure("project.incompatible_toolset", $"The selected MSBuild toolset is incompatible with this process: {ex.Message}");
        }
    }

    private static async Task<string> FindSdkAsync(string projectDirectory, CancellationToken cancellationToken)
    {
        var info = await RunDotnetAsync(projectDirectory, "--info", cancellationToken).ConfigureAwait(false);
        const string prefix = "Base Path:";
        var lines = info.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.FirstOrDefault(candidate => candidate.StartsWith(prefix, StringComparison.Ordinal));
        if (!lines.Contains(".NET SDK:", StringComparer.Ordinal) || line is null)
            throw new InvalidOperationException(
                $"No .NET SDK could be selected for '{projectDirectory}'. Install the SDK required by global.json.");
        ValidateSdkHostArchitecture(lines, RuntimeInformation.ProcessArchitecture);
        var sdkPath = Path.GetFullPath(line[prefix.Length..].Trim());
        if (!File.Exists(Path.Combine(sdkPath, "Microsoft.Build.dll")))
            throw new InvalidOperationException($"The selected .NET SDK at '{sdkPath}' is incomplete.");
        return sdkPath;
    }

    internal static void ValidateSdkHostArchitecture(string[] lines, Architecture processArchitecture)
    {
        var hostIndex = Array.IndexOf(lines, "Host:");
        var architecture = hostIndex < 0 ? null : lines.Skip(hostIndex + 1)
            .TakeWhile(line => !line.EndsWith(':'))
            .FirstOrDefault(line => line.StartsWith("Architecture:", StringComparison.Ordinal));
        if (architecture is null)
            throw new InvalidOperationException("The selected .NET SDK host did not report its architecture.");
        var hostArchitecture = architecture["Architecture:".Length..].Trim();
        if (!string.Equals(hostArchitecture, processArchitecture.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The selected .NET SDK host is {hostArchitecture}, but this process is {processArchitecture}. " +
                $"Install a matching {processArchitecture} SDK and put its dotnet host first on PATH.");
    }

    private static async Task<string> RunDotnetAsync(string workingDirectory, string argument, CancellationToken cancellationToken)
    {
        var hostPath = FindDotnetHost(workingDirectory, Environment.GetEnvironmentVariable("PATH"));
        var start = new ProcessStartInfo(hostPath)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        start.ArgumentList.Add(argument);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the .NET SDK host.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"The .NET SDK host '{hostPath}' could not be started: {ex.Message}", ex);
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
                throw;
            }
            var stdout = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"The .NET SDK could not be resolved for '{workingDirectory}'. {stderr.Trim()} {stdout.Trim()}".Trim());
            return stdout;
        }
    }

    internal static string FindDotnetHost(string workingDirectory, string? searchPath)
    {
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var entry in (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            if (directory.Length == 0)
                continue;
            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(directory, executable), workingDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (File.Exists(candidate))
                return candidate;
        }
        throw new InvalidOperationException("The .NET SDK host was not found on PATH.");
    }

    private static void RegisterSdk(string sdkPath)
    {
        lock (RegistrationLock)
        {
            if (_registeredSdkPath is not null)
            {
                if (!string.Equals(_registeredSdkPath, sdkPath,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"This process already uses SDK '{_registeredSdkPath}', but this project requires '{sdkPath}'. Open it in a separate process.");
                return;
            }
            if (!MSBuildLocator.CanRegister)
                throw new InvalidOperationException(
                    "MSBuild was already loaded or registered by another component; its SDK cannot be verified.");
            MSBuildLocator.RegisterMSBuildPath(sdkPath);
            _registeredSdkPath = sdkPath;
        }
    }

    private static async Task<ProjectLoadResult> OpenRegisteredAsync(
        ProjectLoadRequest request,
        CancellationToken cancellationToken)
    {
        EvaluatedProject evaluated;
        try
        {
            evaluated = MsBuildEvaluation.Evaluate(request);
        }
        catch (Exception ex) when (MsBuildEvaluation.IsProjectLoadFailure(ex))
        {
            return Failure("project.load_failed", ex.Message);
        }
        if (!evaluated.IsSdkStyle && !OperatingSystem.IsWindows())
            return Failure("project.unsupported", "Classic C# projects are currently supported only on Windows.");
        if (!evaluated.IsSdkStyle && request.TargetFramework is not null)
            return Failure("project.invalid_configuration", "Classic projects use their evaluated TargetFrameworkVersion; do not specify a target framework.");
        if ((evaluated.IsSdkStyle || evaluated.HasPackageReferences) &&
            (string.IsNullOrWhiteSpace(evaluated.AssetsFile) || !File.Exists(evaluated.AssetsFile)))
            return Failure("project.restore_required",
                $"Restore assets are missing for '{request.ProjectPath}'. Restore the project explicitly before generation.");
        if (!string.IsNullOrWhiteSpace(evaluated.GenerationEnabled) &&
            !bool.TryParse(evaluated.GenerationEnabled, out _))
            return Failure("project.invalid_configuration",
                $"XrmToolsGenerate must be true or false, not '{evaluated.GenerationEnabled}'.");
        var generationEnabled = bool.TryParse(evaluated.GenerationEnabled, out var enabled) && enabled;

        var properties = new Dictionary<string, string>
        {
            ["Configuration"] = request.Configuration,
            ["Platform"] = request.Platform
        };
        if (evaluated.TargetFramework is not null)
            properties["TargetFramework"] = evaluated.TargetFramework;

        var diagnostics = new List<ProjectLoadDiagnostic>();
        var workspace = MSBuildWorkspace.Create(properties);
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            lock (diagnostics)
                diagnostics.Add(new ProjectLoadDiagnostic(
                    e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure ? "project.workspace_failure" : "project.workspace_warning",
                    e.Diagnostic.Message));
        });
        try
        {
            var project = await workspace.OpenProjectAsync(request.ProjectPath, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
                throw new InvalidOperationException("The project did not produce a C# compilation.");
            ProjectLoadDiagnostic[] snapshot;
            lock (diagnostics)
                snapshot = diagnostics.ToArray();
            if (snapshot.Any(d => d.Code == "project.workspace_failure"))
            {
                workspace.Dispose();
                return new ProjectLoadResult(null, snapshot);
            }
            return new ProjectLoadResult(
                new ProjectContext(workspace, project, evaluated.TargetFramework, generationEnabled),
                snapshot);
        }
        catch (Exception ex) when (MsBuildEvaluation.IsProjectLoadFailure(ex))
        {
            workspace.Dispose();
            return Failure("project.load_failed", ex.Message);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static ProjectLoadResult Failure(string code, string message) =>
        new(null, [new ProjectLoadDiagnostic(code, message)]);
}
