#nullable enable
namespace XrmTools.DataverseExplorer.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Collections.Generic;
using System.Linq;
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
using XrmTools.FetchXml;
using XrmTools.Logging.Compatibility;
using XrmTools.OData;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using MenuItem = XrmTools.Shell.Controls.MenuItem;

/// <summary>
/// Interaction logic for DataverseExplorerWindowControl.xaml
/// </summary>
public partial class DataverseExplorerWindowControl : UserControl
{
    internal IEnumerable<IExplorerCommandProvider> CommandProviders { get; set; } = [];
    internal IEnumerable<IExplorerCollectionOperation> CollectionOperations { get; set; } = [];
    private FrameworkElement? _returnFocus;
    private (FrameworkElement Header, ExplorerNodeBase Node, Point Start)? _browseDrag;
    private bool _restoringBrowseSelection;
    internal ILogger? Logger { get; set; }
    internal event System.Action? FocusSearchRequested;

    private void BrowseHeader_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _browseDrag = null;
        if (e.ClickCount == 1 && sender is FrameworkElement { DataContext: ExplorerNodeBase node } header &&
            node is TableNode or TableColumnNode or TableRelationshipNode or
                TableKeyNode { ODataKeyColumns.Length: > 0 })
            _browseDrag = (header, node, e.GetPosition(BrowseTree));
    }

    private void BrowseTree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _browseDrag = null;

    private void BrowseTree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _browseDrag = null;
            return;
        }
        if (_browseDrag is not { } drag) return;
        var current = e.GetPosition(BrowseTree);
        if (Math.Abs(current.X - drag.Start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - drag.Start.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _browseDrag = null;
        if (drag.Node.SessionToken.IsCancellationRequested || !ReferenceEquals(drag.Header.DataContext, drag.Node)) return;
        var item = drag.Node switch
        {
            TableNode { EntitySetName: { Length: > 0 } set } => new ExplorerODataDragItem(set, null),
            TableColumnNode { LogicalName.Length: > 0, Parent.Parent: TableNode { EntitySetName: { Length: > 0 } set } } column
                => new ExplorerODataDragItem(set, column.LogicalName),
            TableRelationshipNode { ODataRelationship: { } relationship,
                Parent.Parent: TableNode { EntitySetName: { Length: > 0 } set } }
                => new ExplorerODataDragItem(set, null, relationship),
            TableKeyNode { ODataKeyColumns: { Length: > 0 } keys,
                Parent.Parent: TableNode { EntitySetName: { Length: > 0 } set } }
                => new ExplorerODataDragItem(set, null, KeyColumns: keys),
            _ => null
        };
        var fetchXmlItem = FetchXmlExplorerDragItem.FromNode(drag.Node);
        if (item is null && fetchXmlItem is null) return;
        var data = item?.CreateDataObject() ?? new DataObject(DataFormats.UnicodeText,
            fetchXmlItem!.Column ?? fetchXmlItem.Join?.Table ?? fetchXmlItem.Table);
        fetchXmlItem?.WriteTo(data);
        e.Handled = true;
        DragDrop.DoDragDrop(drag.Header, data, DragDropEffects.Copy);
    }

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
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            { FocusSearchRequested?.Invoke(); e.Handled = true; }
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is DataverseExplorerViewModel oldModel) oldModel.PropertyChanged -= WorkspaceChanged;
            if (e.NewValue is DataverseExplorerViewModel newModel) newModel.PropertyChanged += WorkspaceChanged;
            EnvironmentPicker.SetExplorer(e.NewValue as DataverseExplorerViewModel);
        };
    }

    private void WorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DataverseExplorerViewModel.Collection) || sender is not DataverseExplorerViewModel { Collection: null }) return;
        // Restore keyboard focus on cancellation, but do not steal it from a newly opened document.
        if (Keyboard.FocusedElement is DependencyObject focused && IsAncestorOf(focused))
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(() => _returnFocus?.Focus()));
    }

    private void TreeViewItem_Expanded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (e.OriginalSource is XrmTools.Shell.Controls.TreeViewItem { DataContext: ExplorerNodeBase node } &&
            DataContext is DataverseExplorerViewModel viewModel)
        {
            // Only the user's own click or key press may offer sign-in; the tree also expands items it restores.
            _ = viewModel.ExpandNodeAsync(node, _deliberateInput);
        }
    }

    // True while the tree handles the user's mouse or keyboard input. Reset once that input has been processed.
    private bool _deliberateInput;

    private void BrowseTree_PreviewMouseDown(object sender, MouseButtonEventArgs e) => MarkDeliberateInput();

    private void BrowseTree_PreviewKeyDown(object sender, KeyEventArgs e) => MarkDeliberateInput();

    private void MarkDeliberateInput()
    {
        if (_deliberateInput) return;
        _deliberateInput = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new System.Action(() => _deliberateInput = false));
    }

    private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!_restoringBrowseSelection && DataContext is DataverseExplorerViewModel viewModel)
        {
            viewModel.SelectedNode = e.NewValue as ExplorerNodeBase;
        }
    }

    internal async Task<uint> ClearBrowseSearchAsync(bool matchCase)
    {
        if (DataContext is not DataverseExplorerViewModel viewModel) return 0;
        if (BrowseTree.SelectedItem is not ExplorerNodeBase selected)
            return await viewModel.ApplySearchAsync(string.Empty, matchCase, null);

        // Refreshing filtered views resets item containers and can temporarily change the tree selection.
        _restoringBrowseSelection = true;
        try
        {
            var count = await viewModel.ApplySearchAsync(string.Empty, matchCase, null);
            var path = new Stack<ExplorerNodeBase>();
            for (var node = selected; node != null; node = node.Parent)
                path.Push(node);

            ItemsControl owner = BrowseTree;
            while (path.Count > 0)
            {
                var node = path.Pop();
                BrowseTree.UpdateLayout();
                if (owner.ItemContainerGenerator.ContainerFromItem(node) is not XrmTools.Shell.Controls.TreeViewItem item)
                {
                    var index = owner.Items.IndexOf(node);
                    if (index < 0 || FindItemsPanel(owner, owner) is not { } panel) break;
                    panel.BringIndexIntoViewPublic(index);
                    BrowseTree.UpdateLayout();
                    if (owner.ItemContainerGenerator.ContainerFromItem(node) is not XrmTools.Shell.Controls.TreeViewItem realizedItem) break;
                    item = realizedItem;
                }

                if (path.Count > 0) item.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
                else
                {
                    item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
                    item.BringIntoView(new Rect(0, 0, 1, Math.Max(1, item.HeaderHeight)));
                }
                owner = item;
            }
            return count;
        }
        finally
        {
            _restoringBrowseSelection = false;
            viewModel.SelectedNode = BrowseTree.SelectedItem as ExplorerNodeBase;
        }
    }

    private static VirtualizingPanel? FindItemsPanel(DependencyObject visual, ItemsControl owner)
    {
        if (visual is Panel { IsItemsHost: true } panel)
            return ItemsControl.GetItemsOwner(panel) == owner ? panel as VirtualizingPanel : null;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
        {
            if (FindItemsPanel(VisualTreeHelper.GetChild(visual, index), owner) is { } found) return found;
        }
        return null;
    }
}

#nullable restore
