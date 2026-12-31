namespace XrmTools.CodeGeneration;

public sealed record ProjectLoadRequest(
    string ProjectPath,
    string Configuration,
    string Platform,
    string? TargetFramework = null);

public sealed record ProjectLoadDiagnostic(string Code, string Message);

public sealed record ProjectLoadResult(
    ProjectContext? Context,
    IReadOnlyList<ProjectLoadDiagnostic> Diagnostics);
