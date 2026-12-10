#nullable enable
namespace XrmTools.DataverseExplorer.Views;

using System.ComponentModel;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.Services;
using XrmTools.DataverseExplorer.ViewModels;
using XrmTools.Logging.Compatibility;
using XrmTools.Options;
using XrmTools.Helpers;
using XrmTools.Services;

internal class DataverseExplorerSource
{
    public required ILogger Logger { get; init; }
    public required IEnumerable<IExplorerCategoryProvider> Categories { get; init; }
    public required IExplorerDataService Data { get; init; }
    public required IEnumerable<IExplorerCommandProvider> Commands { get; init; }
    public IEnumerable<IExplorerCollectionOperation> CollectionOperations { get; init; } = [];
    public required IPluginRegistrationService Registration { get; init; }
    public required Func<Task<Uri?>> GetEnvironmentUrl { get; init; }

}

[Guid(WindowGuidString)]
internal class DataverseExplorerWindow : ToolWindowPane // BaseToolWindow<DataverseExplorerWindow>
{
    public const string WindowGuidString = "a0dab530-9b3a-4b72-b273-89139ad98537";
    public const string WindowCaption = "Dataverse Explorer";

    private readonly DataverseExplorerViewModel? _viewModel;
    private ITrackSelection? _trackSelection;
    private readonly SelectionContainer _selectionContainer = new();
    private readonly VisualStudioWorkspace _workspace;
    private IVsEnumWindowSearchOptions? _searchOptions;
    private IVsEnumWindowSearchFilters? _searchFilters;
    private WindowSearchBooleanOption? _matchCaseOption;
    private IVsWindowSearchHost? _contentSearchHost;
    private bool _useFrameSearch;
    private IVsWindowSearchHost? ExplorerSearchHost => _contentSearchHost ?? (_useFrameSearch ? SearchHost : null);

    internal static DataverseExplorerWindow? Current { get; private set; }
    internal ExplorerCollectionSession? Collection => _viewModel?.Collection;
    internal bool CanPickSolution => _viewModel?.CanPickSolution == true;
    internal string SolutionCaption => _viewModel?.SolutionCaption ?? DataverseExplorerViewModel.AllComponents;
    internal Task ToggleSolutionPickerAsync() => ((DataverseExplorerWindowControl)Content).ToggleSolutionPickerAsync();
    private ExplorerCollectionSession? _toolbarSession;

    private string _browseQuery = string.Empty;
    private bool _browseMatchCase;

    public ILogger Logger { get; set; }

    public DataverseExplorerWindow(DataverseExplorerSource source) : base()
    {
        var componentModel = (IComponentModel)Microsoft.VisualStudio.Shell.Package.GetGlobalService(typeof(SComponentModel));
        _workspace = componentModel.GetService<VisualStudioWorkspace>();

        BitmapImageMoniker = KnownMonikers.Search;
        Caption = WindowCaption;

        Logger = source.Logger;

        var control = new DataverseExplorerWindowControl();
        _viewModel = new DataverseExplorerViewModel(source.Categories, Logger, source.Registration, source.GetEnvironmentUrl, source.Data);
        _viewModel.SelectedNodeChanged += OnSelectedNodeChanged;
        control.CommandProviders = source.Commands;
        control.CollectionOperations = source.CollectionOperations;
        control.Logger = Logger;
        control.DataContext = _viewModel;
        control.FocusSearchRequested += () => ExplorerSearchHost?.Activate();
        _viewModel.PropertyChanged += OnWorkspaceChanged;
        Content = control;
    }

    public Task RefreshAsync()
    {
        return _viewModel?.RefreshWorkspaceAsync() ?? Task.CompletedTask;
    }

    public override bool SearchEnabled => _useFrameSearch;

    public WindowSearchBooleanOption MatchCaseOption
    {
        get
        {
            return _matchCaseOption ??= new WindowSearchBooleanOption("Match case", "Match case", false);
        }
    }

    public override IVsEnumWindowSearchOptions SearchOptionsEnum
    {
        get
        {
            if (_searchOptions == null)
            {
                var list = new List<IVsWindowSearchOption> { MatchCaseOption };
                _searchOptions = new WindowSearchOptionEnumerator(list);
            }

            return _searchOptions;
        }
    }

    public override IVsEnumWindowSearchFilters SearchFiltersEnum
    {
        get
        {
            if (_searchFilters == null)
            {
                var list = new List<IVsWindowSearchFilter>
                {
                    new WindowSearchSimpleFilter("Updated in last 3 hours", "Updated in last 3 hours", "updated", "3h")
                };
                _searchFilters = new WindowSearchFilterEnumerator(list);
            }

            return _searchFilters;
        }
    }

    public override void ProvideSearchSettings(IVsUIDataSource pSearchSettings)
    {
        Utilities.SetValue(
            pSearchSettings,
            SearchSettingsDataSource.SearchStartTypeProperty.Name,
            (uint)VSSEARCHSTARTTYPE.SST_INSTANT);
        Utilities.SetValue(
            pSearchSettings,
            SearchSettingsDataSource.ControlMaxWidthProperty.Name,
            (uint)10000);
    }

    public override IVsSearchTask? CreateSearch(uint dwCookie, IVsSearchQuery pSearchQuery, IVsSearchCallback pSearchCallback)
    {
        if (_viewModel == null || pSearchQuery == null || pSearchCallback == null)
        {
            return null;
        }

        return new DataverseExplorerSearchTask(dwCookie, pSearchQuery, pSearchCallback, this);
    }

    public override void ClearSearch()
    {
        if (_viewModel == null)
        {
            return;
        }

        ThreadHelper.JoinableTaskFactory.Run(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_viewModel.Collection is { } collection) collection.ApplySearch(string.Empty, MatchCaseOption.Value, null);
            else await ((DataverseExplorerWindowControl)Content).ClearBrowseSearchAsync(MatchCaseOption.Value);
        });
    }


    protected override void OnCreate()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        base.OnCreate();
        Current = this;
        _trackSelection = GetService(typeof(STrackSelection)) as ITrackSelection;
        UpdatePropertiesWindowSelection(_viewModel?.SelectedNode);
        _ = InitializeViewModelAsync();
    }

    public override void OnToolWindowCreated()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        base.OnToolWindowCreated();
        if (_contentSearchHost != null) return;
        var container = ((DataverseExplorerWindowControl)Content).ExplorerSearchContainer;
        if (GetService(typeof(SVsWindowSearchHostFactory)) is IVsWindowSearchHostFactory factory)
        {
            try
            {
                _contentSearchHost = factory.CreateWindowSearchHost(container, null);
                if (_contentSearchHost != null)
                {
                    ApplySearchStyle(container);
                    _contentSearchHost.SetupSearch(new ExplorerSearchProvider(this));
                    _contentSearchHost.IsEnabled = true;
                    _contentSearchHost.IsVisible = true;
                    return;
                }
            }
            catch (COMException ex)
            {
                Logger.LogError(ex, "Unable to initialize the embedded Dataverse Explorer search control.");
                _contentSearchHost?.TerminateSearch();
                _contentSearchHost = null;
                container.Content = null;
            }
        }

        _useFrameSearch = true;
        if (Frame is IVsWindowFrame frame)
            frame.SetProperty((int)__VSFPROPID5.VSFPROPID_SearchPlacement, (int)__VSSEARCHPLACEMENT.SP_STRETCH);
    }

    private void ApplySearchStyle(ContentControl container)
    {
        if (container.Content is not SearchControl searchControl) return;

        // The frame applies this style to its own search control. Use its resource
        // dictionary here so the embedded control also picks up newer shell templates.
        try
        {
            var source = new Uri("/Microsoft.VisualStudio.Platform.WindowManagement;component/Themes/SearchControlStyle.xaml", UriKind.Relative);
            container.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = source });
        }
        catch (Exception ex) when (ex is IOException or XamlParseException)
        {
            Logger.LogWarning(ex, "Unable to load the Visual Studio frame search style. Using the available search toolbar style.");
        }

        searchControl.SetResourceReference(FrameworkElement.StyleProperty, SearchControl.ToolBarStyleKey);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _viewModel != null)
        {
            if (_contentSearchHost is { } contentSearchHost)
            {
                _contentSearchHost = null;
                ThreadHelper.JoinableTaskFactory.Run(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    contentSearchHost.TerminateSearch();
                });
            }
            _viewModel.SelectedNodeChanged -= OnSelectedNodeChanged;
            _viewModel.PropertyChanged -= OnWorkspaceChanged;
            if (_toolbarSession != null) _toolbarSession.PropertyChanged -= OnCollectionStateChanged;
            if (ReferenceEquals(Current, this)) Current = null;
            _viewModel.Dispose();
            if (ThreadHelper.CheckAccess())
            {
                UpdatePropertiesWindowSelection(null);
            }
        }

        base.Dispose(disposing);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD102:Implement internal logic asynchronously", Justification = "Event Handler")]
    private void OnSelectedNodeChanged(object? sender, ExplorerNodeBase? node)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        UpdatePropertiesWindowSelection(node);
        ThreadHelper.JoinableTaskFactory.Run(
            async () => await SyncWithProjectSystemAsync(node));
    }

    private void UpdatePropertiesWindowSelection(ExplorerNodeBase? node)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (_trackSelection == null)
        {
            return;
        }

        object[] selectedObjects = node switch
        {

            CategoryNode or null => [],
            _ => [node]
        };

        _selectionContainer.SelectableObjects = selectedObjects;
        _selectionContainer.SelectedObjects = selectedObjects;
        _ = _trackSelection.OnSelectChange(_selectionContainer);
    }

    private async Task SyncWithProjectSystemAsync(ExplorerNodeBase? node)
    {
        if (node == null || _viewModel?.Collection != null)
        {
            return;
        }

        var options = await GeneralOptions.GetLiveInstanceAsync();
        if (!options.DataverseExplorerSynchronizeWithSolutionExplorer)
        {
            return;
        }
        var openPreview = options.DataverseExplorerOpenInPreviewTab;

        AssemblyNode? assemblyNode;
        PluginTypeNode? pluginTypeNode;
        CustomApiNode? customApiNode;

        assemblyNode = node as AssemblyNode;
        if (assemblyNode != null)
        {
            await SolutionNavigator.SelectInSolutionExplorerAsync(assemblyNode.DisplayName, null);
            return;
        }
        pluginTypeNode = node as PluginTypeNode;
        if (pluginTypeNode != null)
        {
            assemblyNode = pluginTypeNode.Parent as AssemblyNode;
            if (assemblyNode == null)
            {
                return;
            }
            await SolutionNavigator.SelectInSolutionExplorerAsync(assemblyNode.DisplayName, pluginTypeNode.TypeName, openPreview);
        }
        customApiNode = node as CustomApiNode;
        if (customApiNode != null)
        {
            assemblyNode = customApiNode.Parent as AssemblyNode;
            if (assemblyNode == null)
            {
                return;
            }
            await SolutionNavigator.SelectInSolutionExplorerAsync(assemblyNode.DisplayName, customApiNode.TypeName, openPreview);
        }
    }

    private async Task InitializeViewModelAsync()
    {
        if (_viewModel != null)
        {
            await _viewModel.InitializeAsync();
        }
    }

    private async Task<uint> ApplySearchAsync(string searchQuery)
    {
        if (_viewModel == null)
        {
            return 0;
        }

        if (_viewModel.Collection is { } collection)
        {
            var (searchText, updatedWithin) = ExplorerSearch.Parse(searchQuery);
            return collection.ApplySearch(searchText, MatchCaseOption.Value, updatedWithin);
        }
        return string.IsNullOrWhiteSpace(searchQuery)
            ? await ((DataverseExplorerWindowControl)Content).ClearBrowseSearchAsync(MatchCaseOption.Value)
            : await _viewModel.ApplySearchAsync(searchQuery, MatchCaseOption.Value, null);
    }

    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DataverseExplorerViewModel.Solution) or nameof(DataverseExplorerViewModel.CanPickSolution))
        {
            UpdateToolbar();
            return;
        }
        if (e.PropertyName != nameof(DataverseExplorerViewModel.Collection)) return;
        if (_toolbarSession != null) _toolbarSession.PropertyChanged -= OnCollectionStateChanged;
        _toolbarSession = _viewModel?.Collection;
        if (_toolbarSession != null) _toolbarSession.PropertyChanged += OnCollectionStateChanged;
        UpdateToolbar();
        if (ExplorerSearchHost is not { } searchHost) return;
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_viewModel?.Collection != null)
        {
            _browseQuery = searchHost.SearchQuery?.SearchString ?? string.Empty;
            _browseMatchCase = MatchCaseOption.Value;
            searchHost.SearchAsync(null!);
            MatchCaseOption.Value = false;
        }
        else
        {
            searchHost.SearchAsync(null!);
            MatchCaseOption.Value = _browseMatchCase;
            if (!string.IsNullOrEmpty(_browseQuery)) searchHost.SearchAsync(SearchUtilities.CreateSearchQuery(_browseQuery));
        }
        UpdateToolbar();
    }

    private void OnCollectionStateChanged(object? sender, PropertyChangedEventArgs e) => UpdateToolbar();

    private void UpdateToolbar()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (GetService(typeof(SVsUIShell)) is IVsUIShell shell) shell.UpdateCommandUI(0);
    }

    // The embedded host uses the same search implementation without requesting a shell search row.
    private sealed class ExplorerSearchProvider(DataverseExplorerWindow window) : IVsWindowSearch
    {
        public bool SearchEnabled => true;
        public Guid Category => new(WindowGuidString);
        public IVsEnumWindowSearchOptions SearchOptionsEnum => window.SearchOptionsEnum;
        public IVsEnumWindowSearchFilters SearchFiltersEnum => window.SearchFiltersEnum;
        public void ProvideSearchSettings(IVsUIDataSource settings) => window.ProvideSearchSettings(settings);
        public IVsSearchTask? CreateSearch(uint cookie, IVsSearchQuery query, IVsSearchCallback callback) =>
            window.CreateSearch(cookie, query, callback);
        public void ClearSearch() => window.ClearSearch();
        public bool OnNavigationKeyDown(uint key, uint modifiers) =>
            ((IVsWindowSearch)window).OnNavigationKeyDown(key, modifiers);
    }

    private sealed class DataverseExplorerSearchTask(
        uint cookie,
        IVsSearchQuery searchQuery,
        IVsSearchCallback searchCallback,
        DataverseExplorerWindow toolWindow)
        : VsSearchTask(cookie, searchQuery, searchCallback)
    {
        private readonly ExplorerCollectionSession? _workspace = toolWindow._viewModel?.Collection;

        protected override void OnStartSearch()
        {
            ErrorCode = VSConstants.S_OK;
            try
            {
                var resultCount = ThreadHelper.JoinableTaskFactory.Run(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (!ReferenceEquals(_workspace, toolWindow._viewModel?.Collection)) return 0u;
                    return await toolWindow.ApplySearchAsync(SearchQuery.SearchString);
                });
                SearchResults = resultCount;
            }
            catch
            {
                ErrorCode = VSConstants.E_FAIL;
                SearchResults = 0;
            }
            finally
            {
                base.OnStartSearch();
            }
        }

        protected override void OnStopSearch()
        {
            SearchResults = 0;
        }
    }
}

#nullable restore
