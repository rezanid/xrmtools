#nullable enable
namespace XrmTools.DataverseExplorer.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using System.ComponentModel;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using XrmTools.DataverseExplorer.Services;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.ViewModels;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using MenuItem = XrmTools.Shell.Controls.MenuItem;

/// <summary>
/// Interaction logic for DataverseExplorerWindowControl.xaml
/// </summary>
public partial class DataverseExplorerWindowControl : UserControl
{
    private const string AllComponents = "All components";
    private const string SolutionArrow = " \u25BE";
    internal IEnumerable<IExplorerCommandProvider> CommandProviders { get; set; } = [];
    internal IEnumerable<IExplorerCollectionOperation> CollectionOperations { get; set; } = [];
    private FrameworkElement? _returnFocus;
    private ExplorerSolution[]? _solutions;
    private bool _loadingSolutions;
    private ListCollectionView? _solutionChoices;
    private int _solutionListVersion;
    internal ILogger? Logger { get; set; }
    internal event System.Action? FocusSearchRequested;

    private void TreeViewItem_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not XrmTools.Shell.Controls.TreeViewItem item || item.DataContext is not ExplorerNodeBase node) return;
        e.Handled = true;
        item.IsSelected = true;
        _returnFocus = item;
        var entries = CommandProviders.SelectMany(provider => provider.GetCommands(node)).ToList();
        if (DataContext is DataverseExplorerViewModel viewModel)
            foreach (var operation in CollectionOperations.Where(operation => operation.SupportsScope(node)))
                entries.Add(new ExplorerMenuItem { Header = operation.Title + "…",
                    Command = new AsyncRelayCommand(() => viewModel.BeginCollectionAsync(operation, node), () => viewModel.Collection == null && !node.SessionToken.IsCancellationRequested) });
        if (entries.Count == 0) return;
        var menu = new ContextMenu
        {
            PlacementTarget = item,
            Placement = e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint,
        };
        foreach (var entry in entries) menu.Items.Add(CreateMenuItem(entry));
        menu.IsOpen = true;
    }

    private static MenuItem CreateMenuItem(ExplorerMenuItem entry)
    {
        var item = new MenuItem
        {
            Header = entry.Header, ToolTip = entry.ToolTip, IsEnabled = entry.IsEnabled,
            Command = entry.Command, CommandParameter = entry.CommandParameter,
        };
        ToolTipService.SetShowOnDisabled(item, true);
        foreach (var child in entry.Children) item.Items.Add(CreateMenuItem(child));
        return item;
    }

    public DataverseExplorerWindowControl()
    {
        InitializeComponent();
        Unloaded += (_, _) => SolutionPicker.IsOpen = false;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            { FocusSearchRequested?.Invoke(); e.Handled = true; }
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is DataverseExplorerViewModel oldModel) oldModel.PropertyChanged -= WorkspaceChanged;
            if (e.NewValue is DataverseExplorerViewModel newModel) newModel.PropertyChanged += WorkspaceChanged;
            ResetSolutionList();
        };
    }

    private void WorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DataverseExplorerViewModel.IsLoading) && sender is DataverseExplorerViewModel { IsLoading: true })
            ResetSolutionList();
        if (sender is DataverseExplorerViewModel { CanPickSolution: false }) SolutionPicker.IsOpen = false;
        if (e.PropertyName != nameof(DataverseExplorerViewModel.Collection) || sender is not DataverseExplorerViewModel { Collection: null }) return;
        // Restore keyboard focus on cancellation, but do not steal it from a newly opened document.
        if (Keyboard.FocusedElement is DependencyObject focused && IsAncestorOf(focused))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(() => _returnFocus?.Focus()));
    }

    private void ResetSolutionList()
    {
        _solutionListVersion++;
        _solutions = null;
        _loadingSolutions = false;
        SolutionPicker.IsOpen = false;
        _solutionChoices = null;
        SolutionList.ItemsSource = null;
    }

    internal string GetSolutionToolbarCaption(string? solutionName)
    {
        var availableWidth = ActualWidth > 0 ? ActualWidth - 80 : 120;
        var caption = solutionName ?? AllComponents;
        if (Fits(caption + SolutionArrow)) return EscapeAccessKeys(caption + SolutionArrow);
        if (!Fits("…" + SolutionArrow)) return "\u25BE";

        var characters = StringInfo.ParseCombiningCharacters(caption);
        var min = 0;
        var max = characters.Length;
        while (min + 1 < max)
        {
            var middle = (min + max) / 2;
            if (Fits(caption.Substring(0, characters[middle]) + "…" + SolutionArrow)) min = middle;
            else max = middle;
        }
        return EscapeAccessKeys(caption.Substring(0, characters[min]).TrimEnd() + "…" + SolutionArrow);

        bool Fits(string value) => new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize,
            Brushes.Transparent, VisualTreeHelper.GetDpi(this).PixelsPerDip).Width <= availableWidth;
        static string EscapeAccessKeys(string value) => value.Replace("&", "&&");
    }

    private void PositionSolutionPicker()
    {
        // The shell owns the toolbar. Use its WPF command bounds when invoked from the toolbar.
        var position = FindButtonEdge(Mouse.DirectlyOver as DependencyObject)
            ?? FindButtonEdge(Keyboard.FocusedElement as DependencyObject)
            ?? new Point(32, -26);
        SolutionPicker.PlacementRectangle = new Rect(position, new Size(0, 0));

        Point? FindButtonEdge(DependencyObject? element)
        {
            for (var visual = element as Visual; visual != null; visual = VisualTreeHelper.GetParent(visual) as Visual)
            {
                if (visual is not FrameworkElement button ||
                    visual is not (ButtonBase or System.Windows.Controls.MenuItem)) continue;
                if (PresentationSource.FromVisual(button) != PresentationSource.FromVisual(BrowseTree)) return null;
                var edge = button.TranslatePoint(new Point(0, button.ActualHeight), BrowseTree);
                // Ignore commands from other windows or overflow menus.
                if (edge.X >= -1 && edge.X < BrowseTree.ActualWidth && edge.Y is >= -70 and <= 0)
                    return edge;
            }
            return null;
        }
    }

    internal async Task ToggleSolutionPickerAsync()
    {
        if (SolutionPicker.IsOpen)
        {
            SolutionPicker.IsOpen = false;
            return;
        }
        if (DataContext is not DataverseExplorerViewModel { CanPickSolution: true }) return;
        PositionSolutionPicker();
        SolutionSearch.Clear();
        SetSolutionStatus(_solutions == null ? "Loading solutions..." : null);
        PopulateSolutionChoices();
        SolutionPicker.IsOpen = true;
        await LoadSolutionListAsync();
    }

    private async Task LoadSolutionListAsync()
    {
        if (DataContext is not DataverseExplorerViewModel { CanPickSolution: true } viewModel || _solutions != null || _loadingSolutions) return;
        _loadingSolutions = true;
        var version = _solutionListVersion;
        try
        {
            var solutions = await viewModel.ListSolutionsAsync(CancellationToken.None);
            if (version != _solutionListVersion) return;
            _solutions = solutions;
            PopulateSolutionChoices();
            UpdateSolutionSearchStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger?.LogError(ex, "Could not load Dataverse solutions.");
            if (version == _solutionListVersion) SetSolutionStatus("Could not load solutions. Reopen the picker to retry.");
        }
        finally
        {
            if (version == _solutionListVersion) _loadingSolutions = false;
        }
    }

    private void PopulateSolutionChoices()
    {
        var selected = (DataContext as DataverseExplorerViewModel)?.Solution;
        var choices = new List<SolutionChoice> { new(AllComponents, null) };
        if (_solutions != null) choices.AddRange(_solutions.Select(solution => new SolutionChoice(SolutionLabel(solution), solution)));
        _solutionChoices = new ListCollectionView(choices) { Filter = MatchesSolutionQuery };
        SolutionList.ItemsSource = _solutionChoices;
        SolutionList.SelectedItem = choices.FirstOrDefault(choice => choice.Solution?.SolutionId == selected?.SolutionId);
        if (SolutionList.SelectedItem is { } current) SolutionList.ScrollIntoView(current);
    }

    private bool MatchesSolutionQuery(object item)
    {
        var query = SolutionSearch.Text.Trim();
        return item is SolutionChoice choice && (choice.Solution == null || choice.Caption.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private void SolutionSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _solutionChoices?.Refresh();
        UpdateSolutionSearchStatus();
    }

    private void UpdateSolutionSearchStatus()
    {
        if (_solutions != null)
            SetSolutionStatus(SolutionList.Items.Count == 1 && SolutionSearch.Text.Trim().Length != 0 ? "No matching solutions." : null);
    }

    private async void SolutionList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SolutionList, source) is ListBoxItem { DataContext: SolutionChoice choice })
            await ApplySolutionAsync(choice.Solution);
    }

    private async void SolutionPicker_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && SolutionSearch.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            var first = SolutionList.Items.Cast<SolutionChoice>().FirstOrDefault(choice => choice.Solution != null)
                ?? SolutionList.Items.Cast<SolutionChoice>().FirstOrDefault();
            if (first != null)
            {
                SolutionList.SelectedItem = first;
                SolutionList.ScrollIntoView(first);
                if (SolutionList.ItemContainerGenerator.ContainerFromItem(first) is ListBoxItem item) item.Focus();
                else SolutionList.Focus();
            }
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var input = SolutionSearch.Text.Trim();
        if ((SolutionList.IsKeyboardFocusWithin || input.Length == 0) && SolutionList.SelectedItem is SolutionChoice selected)
            await ApplySolutionAsync(selected.Solution);
        else if (input.Equals(AllComponents, StringComparison.OrdinalIgnoreCase))
            await ApplySolutionAsync(null);
        else if (_solutions != null && input.Length != 0)
        {
            var matches = FindSolutions(_solutions, input);
            if (matches.Length == 1) await ApplySolutionAsync(matches[0]);
            else SetSolutionStatus(matches.Length == 0 ? "No matching solutions." : "Several solutions match. Select one from the list.");
        }
    }

    internal async Task ApplySolutionAsync(ExplorerSolution? solution)
    {
        SolutionPicker.IsOpen = false;
        if (DataContext is not DataverseExplorerViewModel { CanPickSolution: true } viewModel) return;
        await viewModel.SetSolutionAsync(solution);
    }

    private void SetSolutionStatus(string? message)
    {
        SolutionPickerStatus.Text = message ?? string.Empty;
        SolutionPickerStatus.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static ExplorerSolution[] FindSolutions(ExplorerSolution[] solutions, string name)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var exact = solutions.FirstOrDefault(solution => SolutionLabel(solution).Equals(name, comparison) || solution.UniqueName.Equals(name, comparison));
        if (exact != null) return [exact];
        var names = solutions.Where(solution => solution.FriendlyName.Equals(name, comparison)).ToArray();
        return names.Length != 0 ? names : solutions.Where(solution => solution.FriendlyName.IndexOf(name, comparison) >= 0 ||
            solution.UniqueName.IndexOf(name, comparison) >= 0).ToArray();
    }

    private static string SolutionLabel(ExplorerSolution solution) => $"{solution.FriendlyName} ({solution.UniqueName})";

    private sealed record SolutionChoice(string Caption, ExplorerSolution? Solution);

    private void TreeViewItem_Expanded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (e.OriginalSource is XrmTools.Shell.Controls.TreeViewItem { DataContext: var node } &&
            DataContext is DataverseExplorerViewModel viewModel)
        {
            viewModel.NodeExpandedCommand.Execute(node);
        }
    }

    private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is DataverseExplorerViewModel viewModel)
        {
            viewModel.SelectedNode = e.NewValue as ExplorerNodeBase;
        }
    }
}

#nullable restore
