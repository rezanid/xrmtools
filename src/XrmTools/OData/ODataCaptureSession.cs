#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

internal sealed class ODataBufferSession : IDisposable
{
    private readonly object gate = new();
    private readonly ITextBuffer buffer;
    private string? documentPath;
    private string? sidecarPath;
    private FileSystemWatcher[] watchers = [];
    private string text;
    private Dictionary<string, string> environmentVariables = new(StringComparer.Ordinal);
    private string? environmentName;
    private string? configurationError;
    private string? profileWarning;
    private Task profileLoad = Task.CompletedTask;
    private int revision;
    private bool loading;
    private bool disposed;
    private int views;
    private ODataExecutionCoordinator? coordinator;
    private ODataRemoteExecution? remote;
    private DataverseEnvironment? selectedEnvironment;
    private readonly string executionSession = Guid.NewGuid().ToString("N");
    private long executionRevision;
    private ODataExecutionResult? navigationResult;
    private ITrackingSpan[] navigationSpans = [];
    private ODataCaptureSession? captures;
    public ODataCaptureSession Captures
    {
        get
        {
            lock (gate)
            {
                if (captures is not null) return captures;
                captures = new();
                captures.SetEnvironment(selectedEnvironment);
                captures.Update(CreateDocument(text));
                if (disposed) captures.Close();
                return captures;
            }
        }
    }
    public event EventHandler? VariablesChanged;

    public ODataExecutionCoordinator GetCoordinator(ODataExecutionService execution)
    {
        lock (gate)
        {
            if (coordinator == null)
            {
                coordinator = new ODataExecutionCoordinator(execution, Captures);
                if (disposed) coordinator.Dispose();
            }
            return coordinator;
        }
    }

    internal ODataRemoteExecution GetRemoteExecution(ODataRunClient client)
    {
        lock (gate) return remote ??= new ODataRemoteExecution(client, executionSession);
    }

    internal ODataRunDocument? GetExecutionDocument(string source)
    {
        lock (gate) return disposed || !string.Equals(source, text, StringComparison.Ordinal) ? null : ExecutionDocumentLocked();
    }

    internal bool IsExecutionDocumentCurrent(ODataRunDocument document)
    {
        lock (gate) return !disposed && document.Revision == executionRevision;
    }

    private ODataRunDocument ExecutionDocumentLocked() => new(executionSession, executionRevision, text, documentPath,
        selectedEnvironment?.Name, selectedEnvironment?.Url, environmentVariables, loading, configurationError);

    internal void SetRunNavigation(ODataExecutionResult result, ITextSnapshot snapshot)
    {
        var spans = result.Rows.Select(row => snapshot.CreateTrackingSpan(
            snapshot.GetLineFromLineNumber(row.Request.Line).Extent.Span, SpanTrackingMode.EdgeExclusive)).ToArray();
        lock (gate) { navigationResult = result; navigationSpans = spans; }
    }

    internal SnapshotPoint? GetRunNavigation(ODataExecutionResult result, int rowId, ITextSnapshot snapshot)
    {
        lock (gate)
        {
            if (disposed || !ReferenceEquals(navigationResult, result) || rowId < 0 || rowId >= navigationSpans.Length) return null;
            var span = navigationSpans[rowId].GetSpan(snapshot);
            return span.IsEmpty ? null : span.Start;
        }
    }

    internal void ClearRunNavigation()
    {
        lock (gate) { navigationResult = null; navigationSpans = []; }
    }

    private ODataBufferSession(ITextBuffer buffer, string? filePath)
    {
        this.buffer = buffer;
        text = buffer.CurrentSnapshot.GetText();
        buffer.Changed += Changed;
        SetDocumentPath(filePath);
    }

    public static ODataBufferSession Attach(ITextBuffer buffer, string? filePath = null)
    {
        var session = buffer.Properties.GetOrCreateSingletonProperty(() => new ODataBufferSession(buffer, filePath));
        session.views++;
        return session;
    }

    public void SetDocumentPath(string? filePath)
    {
        string? nextDocumentPath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        lock (gate)
            if (string.Equals(documentPath, nextDocumentPath, StringComparison.OrdinalIgnoreCase)) return;

        var nextWatchers = nextDocumentPath == null ? [] : ODataEnvironmentFile.GetSearchDirectories(nextDocumentPath)
            .Select(directory => CreateWatcher(directory)).ToArray();
        FileSystemWatcher[] previousWatchers;
        bool refresh;
        lock (gate)
        {
            if (disposed || string.Equals(documentPath, nextDocumentPath, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in nextWatchers) item.Dispose();
                return;
            }
            previousWatchers = watchers;
            watchers = nextWatchers;
            documentPath = nextDocumentPath;
            UpdateExecutionDocumentLocked();
            sidecarPath = null;
            refresh = environmentName != null;
        }
        foreach (var item in previousWatchers)
        {
            item.EnableRaisingEvents = false;
            item.Dispose();
        }
        foreach (var item in nextWatchers) item.EnableRaisingEvents = true;
        if (refresh) ScheduleReload();
    }

    private FileSystemWatcher CreateWatcher(string directory)
    {
        var item = new FileSystemWatcher(directory, "odata-client.env.json")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        item.Changed += SidecarChanged;
        item.Created += SidecarChanged;
        item.Deleted += SidecarChanged;
        item.Renamed += SidecarRenamed;
        item.Error += WatcherError;
        return item;
    }

    public string? SavedDocumentPath { get { lock (gate) return documentPath; } }
    public string? SelectedEnvironmentName { get { lock (gate) return environmentName; } }
    public static ODataBufferSession? Get(ITextBuffer buffer)
        => buffer.Properties.TryGetProperty(typeof(ODataBufferSession), out ODataBufferSession session) ? session : null;

    public ODataDocument CreateDocument(string source)
    {
        lock (gate)
        {
            var document = ODataDocument.Parse(source);
            document.SetEnvironmentVariables(environmentVariables);
            return document;
        }
    }

    public bool TryCreateDocument(string source, string? expectedEnvironment, out ODataDocument document, out string? error)
    {
        lock (gate)
        {
            document = ODataDocument.Parse(source);
            document.SetEnvironmentVariables(environmentVariables);
            error = configurationError;
            if (loading)
            {
                error = "Environment variables are still loading. Wait and send again.";
                return false;
            }
            if (!string.Equals(environmentName, expectedEnvironment, StringComparison.OrdinalIgnoreCase))
            {
                error = "The selected environment changed. Refresh the environment and send again.";
                return false;
            }
            return true;
        }
    }

    internal async Task<ODataInspection?> InspectAsync(string source, string expression, CancellationToken token)
    {
        ODataDocument document;
        string? selected;
        int expectedRevision;
        long expectedEpoch;
        bool variablesLoading;
        lock (gate)
        {
            if (disposed || source != text) return null;
            document = CreateDocument(source);
            selected = environmentName;
            expectedRevision = revision;
            expectedEpoch = Captures.Epoch;
            variablesLoading = loading;
        }
        var inspected = new Dictionary<string, ODataCapturedResponse?>(StringComparer.Ordinal);
        var result = variablesLoading && !ODataBuiltInVariables.All.ContainsKey(expression)
            ? new ODataInspection("Environment variables", "Environment variables are still loading. Hover again when loading completes.") { IsValue = false }
            : await ODataInspector.InspectAsync(document, expression, selected, name =>
            {
                var capture = Captures.Get(name);
                inspected[name] = capture;
                return capture;
            }, _ => { }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return IsCurrent() ? result with { IsCurrent = IsCurrent } : null;

        bool IsCurrent()
        {
            lock (gate)
                return !disposed && source == text && expectedRevision == revision && loading == variablesLoading &&
                    Captures.AreInspectionsCurrent(inspected, expectedEpoch);
        }
    }

    public string? ConfigurationError { get { lock (gate) return configurationError; } }
    public string? ProfileWarning { get { lock (gate) return profileWarning; } }
    public string? EnvironmentFilePath { get { lock (gate) return sidecarPath; } }
    public bool IsLoading { get { lock (gate) return loading; } }
    // UI-thread only: lets one view of a shared buffer own the configuration InfoBar, avoiding duplicates in split views.
    internal object? ConfigurationNoticeOwner { get; set; }

    public Task SetEnvironmentAsync(DataverseEnvironment? environment)
    {
        string? selected = environment?.IsValid == true ? environment.Name : null;
        TaskCompletionSource<bool>? completion = null;
        int loadRevision = 0;
        string? loadDocumentPath = null;
        lock (gate)
        {
            coordinator?.EnvironmentChanged(environment);
            captures?.SetEnvironment(environment);
            var active = environment?.IsValid == true ? environment with { } : null;
            if (selectedEnvironment?.Name != active?.Name || selectedEnvironment?.Url != active?.Url)
            {
                selectedEnvironment = active;
                if (string.Equals(environmentName, selected, StringComparison.OrdinalIgnoreCase))
                    UpdateExecutionDocumentLocked();
            }
            if (string.Equals(environmentName, selected, StringComparison.OrdinalIgnoreCase))
                return loading ? profileLoad : Task.CompletedTask;

            environmentName = selected;
            environmentVariables = new Dictionary<string, string>(StringComparer.Ordinal);
            configurationError = null;
            profileWarning = null;
            loading = selected != null && documentPath != null;
            loadRevision = ++revision;
            if (loading)
            {
                loadDocumentPath = documentPath;
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                profileLoad = completion.Task;
            }
            UpdateCapturesLocked();
        }
        VariablesChanged?.Invoke(this, EventArgs.Empty);
        if (completion == null) return Task.CompletedTask;
        _ = LoadProfileAsync(selected!, loadDocumentPath, loadRevision, completion);
        return completion.Task;
    }

    private async Task LoadProfileAsync(string selected, string? sourcePath, int loadRevision, TaskCompletionSource<bool> completion)
    {
        var loaded = await Task.Run(() =>
        {
            string? path = sourcePath == null ? null : ODataEnvironmentFile.FindNearest(sourcePath);
            return (Path: path, Profile: ReadProfile(selected, path));
        }).ConfigureAwait(false);
        bool changed = false;
        lock (gate)
        {
            if (!disposed && loadRevision == revision)
            {
                sidecarPath = loaded.Path;
                environmentVariables = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var variable in loaded.Profile.Variables) environmentVariables.Add(variable.Key, variable.Value);
                configurationError = loaded.Profile.Error;
                profileWarning = loaded.Profile.ProfileMissing
                    ? $"No profile matches the selected environment '{selected}'. Add or rename a profile to match it."
                    : null;
                loading = false;
                UpdateCapturesLocked();
                changed = true;
            }
        }
        if (changed) VariablesChanged?.Invoke(this, EventArgs.Empty);
        completion.TrySetResult(true);
    }

    private static ODataEnvironmentProfile ReadProfile(string selected, string? path)
    {
        if (path == null) return ODataEnvironmentVariables.Missing();
        try { return ODataEnvironmentVariables.Parse(File.ReadAllText(path), selected); }
        catch (FileNotFoundException) { return ODataEnvironmentVariables.Missing(); }
        catch (DirectoryNotFoundException) { return ODataEnvironmentVariables.Missing(); }
        catch (IOException) { return ODataEnvironmentVariables.Invalid("The file could not be read."); }
        catch (UnauthorizedAccessException) { return ODataEnvironmentVariables.Invalid("The file could not be read."); }
        catch (SecurityException) { return ODataEnvironmentVariables.Invalid("The file could not be read."); }
    }

    private void Changed(object sender, TextContentChangedEventArgs e)
    {
        lock (gate)
        {
            text = e.After.GetText();
            UpdateCapturesLocked();
        }
    }

    private void UpdateCapturesLocked()
    {
        UpdateExecutionDocumentLocked();
        if (captures is null) return;
        var document = ODataDocument.Parse(text);
        document.SetEnvironmentVariables(environmentVariables);
        captures.Update(document);
    }

    private void UpdateExecutionDocumentLocked()
    {
        executionRevision++;
        remote?.UpdateDocument(ExecutionDocumentLocked());
    }

    private void SidecarChanged(object sender, FileSystemEventArgs e) => ScheduleReload();
    private void SidecarRenamed(object sender, RenamedEventArgs e) => ScheduleReload();

    private void ScheduleReload()
    {
        string? selected;
        string? sourcePath;
        int loadRevision;
        TaskCompletionSource<bool> completion;
        lock (gate)
        {
            if (disposed || environmentName == null) return;
            selected = environmentName;
            sourcePath = documentPath;
            loading = true;
            loadRevision = ++revision;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            profileLoad = completion.Task;
            UpdateExecutionDocumentLocked();
        }
        captures?.AdvanceEpoch();
        VariablesChanged?.Invoke(this, EventArgs.Empty);
        _ = ReloadAfterDelayAsync(selected, sourcePath, loadRevision, completion);
    }

    private async Task ReloadAfterDelayAsync(string selected, string? sourcePath, int loadRevision, TaskCompletionSource<bool> completion)
    {
        await Task.Delay(150).ConfigureAwait(false);
        await LoadProfileAsync(selected, sourcePath, loadRevision, completion).ConfigureAwait(false);
    }

    private void WatcherError(object sender, ErrorEventArgs e)
    {
        lock (gate)
        {
            if (disposed) return;
            revision++;
            loading = false;
            environmentVariables = new(StringComparer.Ordinal);
            configurationError = "The environment configuration file could not be monitored.";
            profileWarning = null;
            UpdateCapturesLocked();
        }
        captures?.AdvanceEpoch();
        VariablesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (--views != 0) return;
            disposed = true;
            navigationResult = null;
            navigationSpans = [];
        }
        buffer.Changed -= Changed;
        coordinator?.Dispose();
        remote?.Dispose();
        foreach (var item in watchers)
        {
            item.EnableRaisingEvents = false;
            item.Dispose();
        }
        captures?.Close();
        buffer.Properties.RemoveProperty(typeof(ODataBufferSession));
    }
}
