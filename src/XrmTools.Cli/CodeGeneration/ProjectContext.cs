using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace XrmTools.CodeGeneration;

public sealed class ProjectContext : IDisposable
{
    private readonly MSBuildWorkspace _workspace;
    private readonly object _gate = new();
    private bool _disposed;

    internal ProjectContext(
        MSBuildWorkspace workspace,
        Project project,
        string? targetFramework,
        bool generationEnabled)
    {
        _workspace = workspace;
        Project = project;
        TargetFramework = targetFramework;
        GenerationEnabled = generationEnabled;
    }

    internal Project Project { get; private set; }
    public string ProjectPath => Project.FilePath!;
    public string? TargetFramework { get; }
    public bool GenerationEnabled { get; }

    internal Task<Compilation?> GetCompilationAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Project.GetCompilationAsync(cancellationToken);
        }
    }

    public void UpdateDocument(string documentPath, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var fullPath = Path.GetFullPath(documentPath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var documents = Project.Documents.Where(d => d.FilePath is not null &&
                string.Equals(Path.GetFullPath(d.FilePath), fullPath, comparison)).ToArray();
            if (documents.Length != 1)
                throw new ArgumentException("The path must identify exactly one document in this project.", nameof(documentPath));
            Project = documents[0].WithText(SourceText.From(text)).Project;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _workspace.Dispose();
        }
    }
}
