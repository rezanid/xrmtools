#nullable enable
namespace XrmTools.DataverseExplorer.ViewModels;

using CommunityToolkit.Mvvm.Input;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.Services;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Resources;
using XrmTools.Services;
using XrmTools.UI;

internal class DataverseExplorerViewModel : ViewModelBase, IDisposable
{
    internal const string AllComponents = "All components";
    private readonly IReadOnlyList<IExplorerCategoryProvider> _categories;
    private readonly ILogger _logger;
    private CancellationTokenSource _session = new();
    private SemaphoreSlim _operations = new(1, 1);
    private readonly Dictionary<ExplorerNodeBase, CancellationTokenSource> _lifetimes = [];
    private readonly IPluginRegistrationService? _registration;
    private readonly Func<Task<DataverseEnvironment?>>? _getEnvironment;
    private readonly IExplorerDataService? _data;
    private readonly AuthenticationCoordinator? _authentication;
    private Uri? _environmentUrl;
    private DataverseEnvironment? _environment;
    // Set while this view prepares authentication, so the resulting status notification does not reload it again.
    private bool _preparing;
    // Nodes that could not load because sign-in or application credentials are required. A later sign-in loads them in place.
    private readonly HashSet<ExplorerNodeBase> _blockedNodes = [];
    // The account this view's content was loaded with, when known. Another account after an interactive sign-in reloads it.
    private string? _loadedAccount;
    private bool _disposed;
    private bool _matchCase;
    private TimeSpan? _updatedWithin;
    private bool _isLoading;
    private string _searchText = string.Empty;
    private ExplorerNodeBase? _selectedNode;
    private ExplorerCollectionSession? _collection;
    private string _workspaceNotice = string.Empty;
    private ExplorerSolution? _solution;
    private bool _isChangingSolution;

    public ExplorerCollectionSession? Collection
    {
        get => _collection;
        private set
        {
            if (!SetProperty(ref _collection, value)) return;
            OnPropertyChanged(nameof(CanShowSolutionPicker));
            OnPropertyChanged(nameof(CanPickSolution));
        }
    }
    public string WorkspaceNotice { get => _workspaceNotice; private set => SetProperty(ref _workspaceNotice, value); }
    public ExplorerSolution? Solution
    {
        get => _solution;
        private set { if (SetProperty(ref _solution, value)) OnPropertyChanged(nameof(SolutionCaption)); }
    }

    public string SolutionCaption => Solution?.FriendlyName ?? AllComponents;
    public bool CanShowSolutionPicker => !_disposed && !IsLoading && _data != null &&
        _environmentUrl != null && Collection == null;
    public bool CanPickSolution => CanShowSolutionPicker && !_isChangingSolution;

    internal async Task<ExplorerSolution[]> ListSolutionsAsync(CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_session.Token, cancellationToken);
        try
        {
            var solutions = _data == null ? [] : await WithRecoveryAsync(() => _data.ListSolutionsAsync(lifetime.Token), lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            return solutions;
        }
        catch (Exception error) when (AuthenticationCoordinator.IsAuthenticationFailure(error) && !lifetime.IsCancellationRequested)
        {
            ReportAuthentication(error);
            throw;
        }
    }

    /// <summary>
    /// Runs a read. If sign-in is required and the call belongs to a deliberate user action, offers the coordinated sign-in
    /// once and reads again. Reads are safe to repeat; background work never prompts.
    /// </summary>
    private async Task<T> WithRecoveryAsync<T>(Func<Task<T>> read, CancellationToken token)
    {
        try { return await read(); }
        catch (Exception error) when (!token.IsCancellationRequested && _authentication != null && AuthenticationGesture.Current != null &&
            _environment is { ProfileId: not null } environment &&
            AuthenticationCoordinator.FindBackendError(error) is { Code: "signInRequired" })
        {
            // A successful sign-in also notifies this view, which then loads the other blocked nodes.
            await _authentication.PrepareAsync(environment, true, token);
            token.ThrowIfCancellationRequested();
            return await read();
        }
    }

    private Task WithRecoveryAsync(Func<Task> read, CancellationToken token) =>
        WithRecoveryAsync(async () => { await read(); return true; }, token);

    private void ReportAuthentication(Exception error)
    {
        if (_environment is { } environment && _authentication != null)
            _authentication.Report(environment, error);
    }

    /// <summary>Marks a node that could not load because of authentication. Expected, so no stack trace is logged.</summary>
    private void BlockOnAuthentication(ExplorerNodeBase node, Exception error)
    {
        ReportAuthentication(error);
        node.LoadError = AuthenticationMessage(error);
        if (_blockedNodes.Count == 0)
            _logger.LogWarning(string.Format(Strings.Explorer_AuthenticationLog, _environment?.Name, node.LoadError));
        _blockedNodes.Add(node);
    }

    private static string AuthenticationMessage(Exception error) =>
        AuthenticationCoordinator.FindBackendError(error) is { Code: "signInRequired" } required && required.Reason == "noSession"
            ? Strings.Explorer_SignedOut
            : AuthenticationCoordinator.FindBackendError(error) is { Code: "signInRequired" }
                ? Strings.Explorer_SignInRequired
                : Strings.Explorer_CredentialsUnavailable;

    internal async Task SetSolutionAsync(ExplorerSolution? solution)
    {
        if (!CanPickSolution || Solution?.SolutionId == solution?.SolutionId) return;
        var token = _session.Token;
        var operations = _operations;
        try
        {
            await operations.WaitAsync(token);
            try
            {
                if (!CanPickSolution || Solution?.SolutionId == solution?.SolutionId) return;
                _isChangingSolution = true;
                OnPropertyChanged(nameof(CanPickSolution));
                try
                {
                    var roots = RootNodes.ToArray();
                    var replacements = await Task.WhenAll(_categories.Select((provider, index) =>
                        PrepareSolutionRootAsync(roots[index], provider, solution?.SolutionId, token)));
                    token.ThrowIfCancellationRequested();
                    if (Collection != null || replacements.Any(root => root == null)) return;
                    for (var index = 0; index < roots.Length; index++)
                        ReplaceNode(roots[index], replacements[index]);
                    Solution = solution;
                    ApplyFilter();
                }
                finally
                {
                    _isChangingSolution = false;
                    OnPropertyChanged(nameof(CanPickSolution));
                }
            }
            finally { operations.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<CategoryNode?> PrepareSolutionRootAsync(ExplorerNodeBase root, IExplorerCategoryProvider provider,
        Guid? solutionId, CancellationToken token)
    {
        try
        {
            root.IsLoading = true;
            root.LoadError = null;
            var replacement = CreateRoot(provider, solutionId);
            await WithRecoveryAsync(() => LoadReplacementAsync(root, replacement, token), token);
            return replacement;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            if (!token.IsCancellationRequested) BlockOnAuthentication(root, ex);
            return null;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                root.LoadError = "Unable to apply the solution filter. Select the solution again to retry.";
                _logger.LogError(ex, "Error applying the solution filter to {0}", root.DisplayName);
            }
            return null;
        }
        finally { root.IsLoading = false; }
    }

    internal async Task BeginCollectionAsync(IExplorerCollectionOperation operation, ExplorerNodeBase scope)
    {
        if (_disposed || Collection != null || !IsAttached(scope) || !operation.SupportsScope(scope)) return;
        var token = _session.Token;
        try
        {
            var environment = _getEnvironment == null ? null : (await _getEnvironment())?.BaseServiceUrl;
            token.ThrowIfCancellationRequested();
            if (environment == null) { WorkspaceNotice = "Select a Dataverse environment first."; return; }
            if (Collection != null) return;
            WorkspaceNotice = string.Empty;
            var session = new ExplorerCollectionSession(operation, scope, environment, _logger, () => EndCollection());
            Collection = session;
            await session.LoadAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "Unable to start collection operation."); WorkspaceNotice = ex.Message; }
    }

    internal void EndCollection(string notice = "")
    {
        Collection?.Dispose(); Collection = null; WorkspaceNotice = notice;
    }

    internal Task RefreshWorkspaceAsync() => Collection is { } collection
        ? collection.IsBusy ? Task.CompletedTask : collection.LoadAsync()
        : RefreshAsync();

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (!SetProperty(ref _isLoading, value)) return;
            OnPropertyChanged(nameof(CanShowSolutionPicker));
            OnPropertyChanged(nameof(CanPickSolution));
        }
    }
    public string SearchText { get => _searchText; set { if (SetProperty(ref _searchText, value)) ApplyFilter(); } }
    public bool MatchCase { get => _matchCase; set { if (SetProperty(ref _matchCase, value)) ApplyFilter(); } }
    public ObservableCollection<ExplorerNodeBase> RootNodes { get; } = [];
    public ICollectionView VisibleRoots { get; }
    public ExplorerNodeBase? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (SetProperty(ref _selectedNode, value)) SelectedNodeChanged?.Invoke(this, value);
        }
    }
    public event EventHandler<ExplorerNodeBase?>? SelectedNodeChanged;
    public ICommand RefreshCommand { get; }
    public ICommand CollapseAllCommand { get; }
    public ICommand NodeExpandedCommand { get; }

    public DataverseExplorerViewModel(IEnumerable<IExplorerCategoryProvider> categories, ILogger logger,
        IPluginRegistrationService? registration = null, Func<Task<DataverseEnvironment?>>? getEnvironment = null,
        IExplorerDataService? data = null, AuthenticationCoordinator? authentication = null)
    {
        _categories = categories.OrderBy(category => category.Order).ToList();
        _logger = logger;
        _registration = registration;
        _getEnvironment = getEnvironment;
        _data = data;
        _authentication = authentication;
        VisibleRoots = new ListCollectionView(RootNodes) { Filter = item => ((ExplorerNodeBase)item).IsVisible };
        RefreshCommand = new AsyncRelayCommand(RefreshDeliberatelyAsync);
        CollapseAllCommand = new RelayCommand(CollapseAll);
        NodeExpandedCommand = new AsyncRelayCommand<ExplorerNodeBase>(LoadNodeAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        DataverseEnvironmentProvider.EnvironmentChanged += OnEnvironmentChanged;
        if (_registration != null) _registration.RegistrationChanged += OnRegistrationChanged;
    }

    /// <summary>The user's Refresh. It may offer sign-in once for all categories; automatic reloads never do.</summary>
    internal async Task RefreshDeliberatelyAsync()
    {
        using var gesture = AuthenticationGesture.Begin(Strings.Auth_Operation_RefreshExplorer);
        await RefreshWorkspaceAsync();
    }

    /// <summary>
    /// Loads an expanded node. <paramref name="deliberate"/> is true only for the user's own click or key press; expansion
    /// restored by the tree, virtualization or search stays silent.
    /// </summary>
    internal async Task ExpandNodeAsync(ExplorerNodeBase? node, bool deliberate)
    {
        if (!deliberate)
        {
            await LoadNodeAsync(node);
            return;
        }
        using var gesture = AuthenticationGesture.Begin(string.Format(Strings.Auth_Operation_ExpandExplorer, node?.DisplayName));
        await LoadNodeAsync(node);
    }

    /// <summary>
    /// Follows authentication changes for this view's environment, silently. A sign-in loads the nodes that were blocked in
    /// place, keeping expansion, search and the solution filter. An interactive sign-in with another account, or signing out,
    /// reloads the whole view so nothing loaded for the previous identity remains.
    /// </summary>
    internal Task OnAuthenticationChangedAsync(AuthenticationStateChangedEventArgs change)
    {
        if (_disposed || _preparing || _environment?.ProfileId is not { } id || id != change.ProfileId) return Task.CompletedTask;
        if (_authentication?.GetStatus(_environment) != change.Status) return Task.CompletedTask;
        if (change.State == XrmTools.Environments.AuthenticationState.SignedIn)
        {
            if (change.Interactive && _loadedAccount != null &&
                !string.Equals(_loadedAccount, change.Status.Account, StringComparison.OrdinalIgnoreCase))
                return RefreshAsync();
            return _blockedNodes.Count > 0 ? RecoverAsync() : Task.CompletedTask;
        }
        return change.Status.IsSignedOut && _blockedNodes.Count == 0 && RootNodes.Count > 0 ? RefreshAsync() : Task.CompletedTask;
    }

    private async Task RecoverAsync()
    {
        var blocked = _blockedNodes.ToArray();
        _blockedNodes.Clear();
        if (_environment is { } environment) _loadedAccount = _authentication?.GetStatus(environment)?.Account;
        foreach (var node in blocked)
        {
            if (_disposed) return;
            if (!IsAttached(node) || !node.CanLoadChildren || node.AreChildrenLoaded) continue;
            node.LoadError = null;
            await LoadNodeAsync(node);
        }
    }

    private void OnRegistrationChanged(object? sender, PluginRegistrationChangedEventArgs change)
    {
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await RefreshRegistrationAsync(change);
        }).FileAndForget("XrmTools/DataverseExplorer/RegistrationChanged");
    }

    internal async Task RefreshRegistrationAsync(PluginRegistrationChangedEventArgs change)
    {
        if (_disposed) return;
        if (Collection is { } collection && SameEnvironment(_environmentUrl, change.EnvironmentUrl))
        {
            if (collection.IsBusy) EndCollection("The collection operation was canceled because registrations changed.");
            else await collection.LoadAsync();
        }
        var token = _session.Token;
        var operations = _operations;
        try
        {
            await operations.WaitAsync(token);
            try
            {
                if (_disposed || !SameEnvironment(_environmentUrl, change.EnvironmentUrl)) return;
                var category = change.PackageId.HasValue ? "Packages" : "Assemblies";
                var root = RootNodes.FirstOrDefault(node => node.ArtifactCategory == category);
                if (root != null) await RefreshNodeCoreAsync(root, token, (change.PackageId ?? change.AssemblyId)?.ToString());
                // Registering an existing standalone assembly into a package also changes standalone membership.
                if (change.PackageId.HasValue && change.AssemblyId.HasValue)
                {
                    var assemblies = RootNodes.FirstOrDefault(node => node.ArtifactCategory == "Assemblies");
                    if (assemblies?.Children.OfType<AssemblyNode>().Any(node => node.AssemblyId == change.AssemblyId) == true)
                        await RefreshNodeCoreAsync(assemblies, token, change.AssemblyId.ToString());
                }
            }
            finally { operations.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "Error refreshing changed registration."); }
    }

    private static bool SameEnvironment(Uri? first, Uri second) => first != null &&
        string.Equals(first.AbsoluteUri.TrimEnd('/'), second.AbsoluteUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private void OnEnvironmentChanged(DataverseEnvironment environment)
    {
        // The environment provider can raise this event from a worker thread.
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_environment?.ProfileId != environment.ProfileId) Solution = null;
            await RefreshAsync();
        }).FileAndForget("XrmTools/DataverseExplorer/EnvironmentChanged");
    }

    public Task InitializeAsync() => RefreshAsync();

    public async Task RefreshAsync()
    {
        if (_disposed) return;
        if (Collection != null) EndCollection("The collection operation ended because the Explorer environment or tree changed.");
        _session.Cancel();
        _session.Dispose();
        _session = new CancellationTokenSource();
        _operations = new SemaphoreSlim(1, 1);
        foreach (var lifetime in _lifetimes.Values) lifetime.Dispose();
        _lifetimes.Clear();
        var token = _session.Token;
        IsLoading = true;
        SelectedNode = null;
        RootNodes.Clear();
        try
        {
            var environment = _getEnvironment == null ? null : await _getEnvironment();
            token.ThrowIfCancellationRequested();
            var environmentUrl = environment is { IsValid: true } ? environment.BaseServiceUrl : null;
            if (environmentUrl == null || !SameEnvironment(_environmentUrl, environmentUrl) ||
                _environment?.ProfileId != environment?.ProfileId) Solution = null;
            _environmentUrl = environmentUrl;
            _environment = environment;
            _blockedNodes.Clear();
            _loadedAccount = null;
            // Without an environment there is nothing to load; the environment picker reports it with its own actions.
            if (_getEnvironment != null && environmentUrl == null) return;
            foreach (var provider in _categories)
            {
                var root = CreateRoot(provider, Solution?.SolutionId);
                RootNodes.Add(root);
                BindTree(root);
            }
            ApplyFilter();
            // One authentication check covers every category: at most one prompt for the user's Refresh, and one
            // reported requirement instead of a failure per category for automatic loads.
            if (!await PrepareAsync(token)) return;
            // Each category owns its loading and errors; a failed category does not hide the others.
            foreach (var root in RootNodes.ToList())
            {
                token.ThrowIfCancellationRequested();
                if (_blockedNodes.Count > 0)
                {
                    // Authentication failed for an earlier category; the remaining ones would fail the same way.
                    root.LoadError ??= RootNodes.Select(node => node.LoadError).FirstOrDefault(error => error != null);
                    _blockedNodes.Add(root);
                    continue;
                }
                await LoadNodeAsync(root);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing Dataverse Explorer");
        }
        finally
        {
            if (!token.IsCancellationRequested) IsLoading = false;
        }
    }

    /// <summary>
    /// Authenticates for this load: silently, or with the coordinated sign-in when the load is the user's own action. Sends
    /// no Dataverse request. Returns false, with every category marked, if the environment needs sign-in or credentials.
    /// </summary>
    private async Task<bool> PrepareAsync(CancellationToken token)
    {
        if (_authentication == null || _environment is not { ProfileId: not null } environment) return true;
        _preparing = true;
        try
        {
            await _authentication.PrepareAsync(environment, true, token);
            token.ThrowIfCancellationRequested();
            _loadedAccount = _authentication.GetStatus(environment)?.Account;
            return true;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // A newer load or the environment change replaced this one; its nodes are no longer shown.
            throw new OperationCanceledException(token);
        }
        catch (Exception error) when (error is OperationCanceledException || AuthenticationCoordinator.IsAuthenticationFailure(error))
        {
            // A cancelled sign-in leaves the requirement in place; the categories say so without an error.
            var message = error is OperationCanceledException ? Strings.Explorer_SignInCancelled : AuthenticationMessage(error);
            if (error is not OperationCanceledException) ReportAuthentication(error);
            if (_blockedNodes.Count == 0 && error is not OperationCanceledException)
                _logger.LogWarning(string.Format(Strings.Explorer_AuthenticationLog, environment.Name, message));
            foreach (var root in RootNodes)
            {
                root.LoadError = message;
                _blockedNodes.Add(root);
            }
            return false;
        }
        catch (CliBackendException error)
        {
            // Connectivity, throttling or backend failures. The backend message is already sanitized and actionable.
            foreach (var root in RootNodes) root.LoadError = error.Message;
            _logger.LogWarning(string.Format(Strings.Explorer_AuthenticationLog, environment.Name, error.Message));
            return false;
        }
        finally { _preparing = false; }
    }

    internal async Task LoadNodeAsync(ExplorerNodeBase? node)
    {
        if (_disposed) return;
        var token = _session.Token;
        var operations = _operations;
        try
        {
            await operations.WaitAsync(token);
            try { await LoadNodeCoreAsync(node, token); }
            finally { operations.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private static CategoryNode CreateRoot(IExplorerCategoryProvider provider, Guid? solutionId)
    {
        var root = provider.CreateRoot(solutionId);
        root.ReloadAsync = _ => Task.FromResult<ExplorerNodeBase?>(CreateRoot(provider, solutionId));
        return root;
    }

    private async Task LoadNodeCoreAsync(ExplorerNodeBase? node, CancellationToken token)
    {
        if (_disposed || node == null || !node.CanLoadChildren || node.IsLoading) return;
        // Ignore expansion events from containers belonging to a previous environment/tree.
        if (!IsAttached(node)) return;
        try
        {
            node.IsLoading = true;
            node.LoadError = null;
            await WithRecoveryAsync(() => node.LoadChildrenAsync!(token), token);
            token.ThrowIfCancellationRequested();
            node.AreChildrenLoaded = true;
            BindTree(node);
            ApplyFilter();
        }
        catch (SignInCancelledException) when (!token.IsCancellationRequested)
        {
            // The user declined the sign-in; the node stays expandable so a later expansion can offer it again.
            node.LoadError = Strings.Explorer_SignInCancelled;
            _blockedNodes.Add(node);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            if (!token.IsCancellationRequested) BlockOnAuthentication(node, ex);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                node.LoadError = "Unable to load children. Collapse and expand to retry.";
                _logger.LogError(ex, "Error expanding node {0}", node.DisplayName);
            }
        }
        finally { node.IsLoading = false; }
    }

    internal async Task RefreshNodeAsync(ExplorerNodeBase node)
    {
        if (_disposed) return;
        var token = _session.Token;
        var operations = _operations;
        try
        {
            await operations.WaitAsync(token);
            try { await RefreshNodeCoreAsync(node, token); }
            finally { operations.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshNodeCoreAsync(ExplorerNodeBase node, CancellationToken token, string? changedId = null)
    {
        if (_disposed || !IsAttached(node) || node.ReloadAsync is not { } reload) return;
        try
        {
            node.IsLoading = true;
            node.LoadError = null;
            var replacement = await WithRecoveryAsync(() => reload(token), token);
            token.ThrowIfCancellationRequested();
            if (replacement != null) await WithRecoveryAsync(() => LoadReplacementAsync(node, replacement, token, changedId), token);
            token.ThrowIfCancellationRequested();
            if (!IsAttached(node)) return;
            ReplaceNode(node, replacement);
            ApplyFilter();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            if (!token.IsCancellationRequested) BlockOnAuthentication(node, ex);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                node.LoadError = "Unable to refresh. Use Refresh to retry.";
                _logger.LogError(ex, "Error refreshing node {0}", node.DisplayName);
            }
        }
        finally { node.IsLoading = false; }
    }

    private static async Task LoadReplacementAsync(ExplorerNodeBase node, ExplorerNodeBase replacement,
        CancellationToken token, string? changedId = null)
    {
        replacement.IsExpanded = node.IsExpanded;
        if (replacement.LoadChildrenAsync != null)
        {
            await replacement.LoadChildrenAsync(token);
            replacement.AreChildrenLoaded = true;
        }
        if (changedId != null)
        {
            // Category membership is re-read for additions/deletions; unrelated branches keep their objects and loaded state.
            for (var index = 0; index < replacement.Children.Count; index++)
            {
                var child = replacement.Children[index];
                var previous = node.Children.FirstOrDefault(old => SameNode(old, child));
                if (previous != null && child.Id != changedId) replacement.Children[index] = previous;
            }
        }
        await RestoreChildrenAsync(node, replacement, token);
    }

    private void ReplaceNode(ExplorerNodeBase node, ExplorerNodeBase? replacement)
    {
        var oldNodes = Descendants(node).ToList();
        var newNodes = replacement == null ? [] : Descendants(replacement).ToList();
        var selected = SelectedNode;
        var selectionWasInside = selected != null && oldNodes.Contains(selected);
        var restoredSelection = selectionWasInside && replacement != null ? FindReplacement(node, replacement, selected!) : null;
        foreach (var retired in oldNodes.Except(newNodes))
        {
            if (_lifetimes.TryGetValue(retired, out var lifetime))
            {
                lifetime.Cancel();
                lifetime.Dispose();
                _lifetimes.Remove(retired);
            }
        }
        var siblings = node.Parent?.Children ?? RootNodes;
        var index = siblings.IndexOf(node);
        if (replacement == null) siblings.RemoveAt(index);
        else
        {
            replacement.Parent = node.Parent;
            BindTree(replacement);
            siblings[index] = replacement;
        }
        if (selectionWasInside) SelectedNode = restoredSelection;
    }

    private static async Task RestoreChildrenAsync(ExplorerNodeBase old, ExplorerNodeBase current, CancellationToken token)
    {
        foreach (var child in current.Children)
        {
            token.ThrowIfCancellationRequested();
            var previous = old.Children.FirstOrDefault(candidate => SameNode(candidate, child));
            if (previous == null || ReferenceEquals(previous, child)) continue;
            child.IsExpanded = previous.IsExpanded;
            if ((previous.AreChildrenLoaded || previous.IsExpanded) && child.CanLoadChildren)
            {
                await child.LoadChildrenAsync!(token);
                child.AreChildrenLoaded = true;
            }
            await RestoreChildrenAsync(previous, child, token);
        }
    }

    private static bool SameNode(ExplorerNodeBase first, ExplorerNodeBase second) => first.GetType() == second.GetType() && first.Id == second.Id;

    private static ExplorerNodeBase? FindReplacement(ExplorerNodeBase old, ExplorerNodeBase current, ExplorerNodeBase selected)
    {
        if (ReferenceEquals(old, selected)) return current;
        foreach (var child in old.Children)
        {
            var replacement = current.Children.FirstOrDefault(candidate => SameNode(child, candidate));
            if (replacement != null && FindReplacement(child, replacement, selected) is { } found) return found;
        }
        return null;
    }

    private static IEnumerable<ExplorerNodeBase> Descendants(ExplorerNodeBase node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child)) yield return descendant;
    }

    private bool IsAttached(ExplorerNodeBase node)
    {
        while (node.Parent != null)
        {
            if (!node.Parent.Children.Contains(node)) return false;
            node = node.Parent;
        }
        return RootNodes.Contains(node);
    }

    private void BindTree(ExplorerNodeBase node)
    {
        if (!_lifetimes.TryGetValue(node, out var lifetime))
        {
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
            _lifetimes[node] = lifetime;
            node.SessionToken = lifetime.Token;
            node.RefreshAsync = () => RefreshNodeAsync(node);
        }
        foreach (var child in node.Children)
        {
            child.Parent = node;
            BindTree(child);
        }
    }

    private void CollapseAll()
    {
        foreach (var root in RootNodes) Collapse(root);
    }

    private static void Collapse(ExplorerNodeBase node)
    {
        node.IsExpanded = false;
        foreach (var child in node.Children) Collapse(child);
    }

    public Task ClearSearchAsync() => ApplySearchAsync(string.Empty, false, null);

    public Task<uint> ApplySearchAsync(string searchText, bool matchCase, TimeSpan? updatedWithin)
    {
        SetProperty(ref _searchText, searchText, nameof(SearchText));
        SetProperty(ref _matchCase, matchCase, nameof(MatchCase));
        _updatedWithin = updatedWithin;
        return Task.FromResult(ApplyFilter());
    }

    // Search intentionally covers loaded nodes. Views preserve node identity, parents and load state.
    private uint ApplyFilter()
    {
        var (text, updatedWithin, names) = ExplorerSearch.ParseBrowseQuery(SearchText);
        var threshold = ExplorerSearch.Cutoff(updatedWithin ?? _updatedWithin);
        var hasText = !string.IsNullOrWhiteSpace(text);
        var hasGeneralFilters = hasText || threshold.HasValue;
        var required = ExplorerSearchKind.None;
        foreach (var kind in names.Keys) required |= kind;
        var active = hasGeneralFilters || required != ExplorerSearchKind.None;
        var comparison = _matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var count = FilterNodes(RootNodes, VisibleRoots, required);
        if (SelectedNode is { IsVisible: false }) SelectedNode = null;
        return count;

        uint FilterNodes(IEnumerable<ExplorerNodeBase> nodes, ICollectionView view, ExplorerSearchKind remaining)
        {
            uint visible = 0;
            var visibilityChanged = false;
            foreach (var node in nodes)
            {
                var wasVisible = node.IsVisible;
                visible += FilterNode(node, remaining);
                visibilityChanged |= wasVisible != node.IsVisible;
            }

            // Refresh raises a Reset that can discard the TreeView's selection and scroll position.
            if (visibilityChanged) view.Refresh();
            return visible;
        }

        uint FilterNode(ExplorerNodeBase node, ExplorerSearchKind remaining)
        {
            if (remaining != ExplorerSearchKind.None)
            {
                var (kind, logicalName) = node switch
                {
                    TableNode table => (ExplorerSearchKind.Table, table.LogicalName),
                    TableColumnNode column => (ExplorerSearchKind.Column, column.LogicalName),
                    PackageNode => (ExplorerSearchKind.Package, string.Empty),
                    AssemblyNode => (ExplorerSearchKind.Assembly, string.Empty),
                    _ => (ExplorerSearchKind.None, string.Empty)
                };
                if ((remaining & kind) != 0 && names[kind].All(name =>
                    node.DisplayName.IndexOf(name, comparison) >= 0 || logicalName.IndexOf(name, comparison) >= 0))
                {
                    remaining &= ~kind;
                }
            }

            var descendants = FilterNodes(node.Children, node.VisibleChildren, remaining);
            var inScope = remaining == ExplorerSearchKind.None;
            var matchesText = !hasText ||
                node.DisplayName.IndexOf(text, comparison) >= 0 || node.Description.IndexOf(text, comparison) >= 0;
            var matchesTime = threshold == null || node is ExplorerNodeBaseWithDates { ModifiedOn: { } modified } && modified >= threshold;
            node.IsVisible = (inScope && matchesText && matchesTime) || descendants > 0;
            if (active && descendants > 0 && (!inScope || hasGeneralFilters)) node.IsExpanded = true;
            return descendants + (node.IsVisible ? 1u : 0u);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        EndCollection();
        _disposed = true;
        DataverseEnvironmentProvider.EnvironmentChanged -= OnEnvironmentChanged;
        if (_registration != null) _registration.RegistrationChanged -= OnRegistrationChanged;
        _session.Cancel();
        _session.Dispose();
        foreach (var lifetime in _lifetimes.Values) lifetime.Dispose();
        _lifetimes.Clear();
    }
}
