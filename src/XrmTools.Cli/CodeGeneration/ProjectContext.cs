using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace XrmTools.CodeGeneration;

public sealed class ProjectContext : IDisposable
{
    private readonly MSBuildWorkspace _workspace;
    private readonly object _gate = new();
    private bool _disposed;
    private long _projectVersion;
    private long _analysisVersion = -1;
    private Task<GenerationDeclarationSnapshot>? _declarationAnalysis;
    private Project? _completedProject;
    private GenerationDeclarationSnapshot? _completedSnapshot;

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

    public Task<Compilation?> GetCompilationAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Project.GetCompilationAsync(cancellationToken);
        }
    }

    public Task<GenerationDeclarationSnapshot> AnalyzeDeclarationsAsync(
        CancellationToken cancellationToken = default)
    {
        Task<GenerationDeclarationSnapshot> analysis;
        long version;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            version = _projectVersion;
            if (_declarationAnalysis is not null && _analysisVersion == version)
                analysis = _declarationAnalysis;
            else
            {
                var project = Project;
                analysis = AnalyzeAsync(project, version, TargetFramework, _completedProject,
                    _completedSnapshot, cancellationToken);
                _analysisVersion = version;
                _declarationAnalysis = analysis;
            }
        }
        return ClearFailedAnalysisAsync(analysis, version, cancellationToken);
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
            _projectVersion++;
        }
    }

    public void AddDocument(string documentPath, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentPath);
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var fullPath = Path.GetFullPath(documentPath, Path.GetDirectoryName(ProjectPath)!);
            if (Project.Documents.Any(document => document.FilePath is not null &&
                string.Equals(Path.GetFullPath(document.FilePath), fullPath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new ArgumentException("The path already identifies a project document.", nameof(documentPath));
            Project = Project.AddDocument(Path.GetFileName(fullPath), SourceText.From(text), filePath: fullPath).Project;
            _projectVersion++;
        }
    }

    public void RemoveDocument(string documentPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentPath);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var fullPath = Path.GetFullPath(documentPath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var documents = Project.Documents.Where(document => document.FilePath is not null &&
                string.Equals(Path.GetFullPath(document.FilePath), fullPath, comparison)).ToArray();
            if (documents.Length != 1)
                throw new ArgumentException("The path must identify exactly one document in this project.", nameof(documentPath));
            Project = Project.RemoveDocument(documents[0].Id);
            _projectVersion++;
        }
    }

    public async Task StageDocumentsAsync(
        IReadOnlyCollection<(string Path, string Text)> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        Project current;
        long version;
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var normalized = documents.Select(document =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(document.Path);
            ArgumentNullException.ThrowIfNull(document.Text);
            return (Path: Path.GetFullPath(document.Path, Path.GetDirectoryName(ProjectPath)!), document.Text);
        }).ToArray();
        if (normalized.Select(document => document.Path).Distinct(comparison).Count() != normalized.Length)
            throw new ArgumentException("Staged document paths must be unique.", nameof(documents));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                current = Project;
                version = _projectVersion;
            }

            var candidate = current;
            bool changed = false;
            foreach (var document in normalized)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matches = candidate.Documents.Where(existing => existing.FilePath is not null &&
                    string.Equals(Path.GetFullPath(existing.FilePath), document.Path,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).ToArray();
                if (matches.Length > 1)
                    throw new InvalidOperationException($"Multiple project documents match '{document.Path}'.");
                if (matches.Length == 1)
                {
                    if ((await matches[0].GetTextAsync(cancellationToken).ConfigureAwait(false))
                        .ContentEquals(SourceText.From(document.Text)))
                        continue;
                    candidate = matches[0].WithText(SourceText.From(document.Text)).Project;
                }
                else
                {
                    candidate = candidate.AddDocument(Path.GetFileName(document.Path), SourceText.From(document.Text),
                        filePath: document.Path).Project;
                }
                changed = true;
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_projectVersion != version || !ReferenceEquals(Project, current))
                    continue;
                if (changed)
                {
                    Project = candidate;
                    _projectVersion++;
                }
                return;
            }
        }
    }

    private static async Task<GenerationDeclarationSnapshot> AnalyzeAsync(
        Project project,
        long projectVersion,
        string? targetFramework,
        Project? previousProject,
        GenerationDeclarationSnapshot? previousSnapshot,
        CancellationToken cancellationToken)
    {
        if (previousProject is not null && previousSnapshot is not null &&
            await IsSafeBodyOnlyEditAsync(previousProject, project, cancellationToken).ConfigureAwait(false))
            return previousSnapshot.WithProjectVersion(projectVersion);
        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The project did not produce a C# compilation.");
        return await GenerationDeclarationAnalyzer.AnalyzeAsync(
            project, compilation, projectVersion, targetFramework, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsSafeBodyOnlyEditAsync(
        Project previous, Project current, CancellationToken cancellationToken)
    {
        var changes = current.GetChanges(previous);
        var changed = changes.GetChangedDocuments().ToArray();
        if (changed.Length != 1 || changes.GetAddedDocuments().Any() || changes.GetRemovedDocuments().Any())
            return false;
        var oldDocument = previous.GetDocument(changed[0])!;
        var newDocument = current.GetDocument(changed[0])!;
        var oldText = await oldDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var newText = await newDocument.GetTextAsync(cancellationToken).ConfigureAwait(false);
        // Existing models contain absolute spans and diagnostic line numbers.
        if (oldText.Length != newText.Length || oldText.ContentEquals(newText))
            return false;
        int start = 0;
        while (start < oldText.Length && oldText[start] == newText[start])
            start++;
        int end = oldText.Length;
        while (end > start && oldText[end - 1] == newText[end - 1])
            end--;
        for (int i = start; i < end; i++)
            if ((oldText[i] is '\r' or '\n' || newText[i] is '\r' or '\n') && oldText[i] != newText[i])
                return false;
        var oldRoot = await oldDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var newRoot = await newDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (oldRoot is null || newRoot is null || !SyntaxFactory.AreEquivalent(oldRoot, newRoot, topLevel: true))
            return false;
        var oldBody = FindMethodBody(oldRoot, start, end);
        var newBody = FindMethodBody(newRoot, start, end);
        if (oldBody is null || newBody is null || oldBody.ContainsDirectives || newBody.ContainsDirectives)
            return false;

        // A generator can inspect method bodies even when declarations are equivalent.
        var oldGenerated = await previous.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false);
        var newGenerated = await current.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false);
        var oldById = oldGenerated.ToDictionary(document => document.Id);
        if (oldById.Count != newGenerated.Count())
            return false;
        foreach (var document in newGenerated)
        {
            if (!oldById.TryGetValue(document.Id, out var old) ||
                !string.Equals(old.FilePath, document.FilePath, StringComparison.Ordinal) ||
                !(await old.GetTextAsync(cancellationToken).ConfigureAwait(false))
                    .ContentEquals(await document.GetTextAsync(cancellationToken).ConfigureAwait(false)))
                return false;
        }
        return true;

        static BlockSyntax? FindMethodBody(SyntaxNode root, int start, int end) =>
            root.FindToken(start).Parent?.AncestorsAndSelf().OfType<BlockSyntax>().FirstOrDefault(block =>
                block.SpanStart < start && end < block.Span.End &&
                block.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax);
    }

    private async Task<GenerationDeclarationSnapshot> ClearFailedAnalysisAsync(
        Task<GenerationDeclarationSnapshot> analysis,
        long version,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await analysis.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_disposed && _projectVersion == version && ReferenceEquals(_declarationAnalysis, analysis))
                {
                    _completedProject = Project;
                    _completedSnapshot = snapshot;
                }
            }
            return snapshot;
        }
        catch
        {
            if (analysis.IsFaulted || analysis.IsCanceled)
            {
                lock (_gate)
                {
                    if (_analysisVersion == version && ReferenceEquals(_declarationAnalysis, analysis))
                    {
                        _analysisVersion = -1;
                        _declarationAnalysis = null;
                    }
                }
            }
            throw;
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
