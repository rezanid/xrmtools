#nullable enable
namespace XrmTools.OData;

using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Utilities;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.Win32;
using System.IO;
using Microsoft.VisualStudio.PlatformUI;
using System.Windows.Input;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Threading;
using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Threading;
using System.Collections.Generic;
using XrmTools.Environments;
using XrmTools.Options;
using XrmTools.Shell.Styles;
using Button = XrmTools.Shell.Controls.Button;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using MenuItem = XrmTools.Shell.Controls.MenuItem;
using ScrollViewer = XrmTools.Shell.Controls.ScrollViewer;

internal sealed class ODataResponseMargin : Grid, IWpfTextViewMargin
{
    private readonly IWpfTextView view;
    private readonly IEnvironmentSelection environments;
    private readonly ODataBufferSession session;
    private readonly ODataRemoteExecution coordinator;
    private readonly JoinableTaskFactory tasks = ThreadHelper.JoinableTaskContext.CreateFactory(ThreadHelper.JoinableTaskContext.CreateCollection());
    private readonly TextBlock environmentText = new() { Margin = new Thickness(6), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock status = new() { Text = "Select a request and choose Send Request.", Margin = new Thickness(6), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock statusCode = new() { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border statusBadge = new() { CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 12, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock time = new() { Text = "--", FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock size = new() { Text = "--", FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button executeRequest = IconButton();
    private readonly Button runDocument = IconButton();
    private Guid? toolbarExecutionId;
    private bool keyboardScopeAttached;
    private readonly DataGrid results = ResultTable();
    private readonly RowDefinition resultRow = new() { Height = new GridLength(0) };
    private readonly RowDefinition splitterRow = new() { Height = new GridLength(0) };
    private readonly GridSplitter resultSplitter = new() { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Visibility = Visibility.Collapsed };
    private double resultHeight = 60;
    private bool updatingResults;
    private bool selectionPinned;
    private ODataExecutionResult? displayedResult;
    private ResultItem[] resultItems = [];
    private ODataExecutionRow? renderedRow;
    private ODataResponse? renderedResponse;
    private bool renderedBodyAvailable;
    private string? renderedState;
    private string? renderedMessage;
    private Guid? trackedRequestId;
    private readonly TextBox body = ResponseText();
    private readonly DockPanel bodyPage = new();
    private readonly Button copyTab = ResponseActionButton(KnownMonikers.Copy, "Copy response tab");
    private readonly DispatcherTimer copyFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(1.25) };
    private readonly Button saveTab = ResponseActionButton(KnownMonikers.Save, "Save response tab");
    private readonly Button saveAllBodies = ResponseActionButton(KnownMonikers.SaveAll, "Save all available response bodies as ZIP");
    private readonly TextBlock previewNotice = new() { Text = "Preview truncated. Use Save Body for the full response.",
        Margin = new Thickness(6), Visibility = Visibility.Collapsed };
    private bool saving;
    private IWpfTextViewHost? jsonHost;
    private readonly DataGrid headers = ResponseHeaders();
    private readonly TextBox requestInfo = ResponseText();
    private ScrollViewer rawScroll = null!;
    private readonly TextBox assertionInfo = ResponseText();
    private readonly TextBlock assertionSummary = new() { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton[] responseTabs = new RadioButton[4];
    private ITrackingPoint? activeRequestPosition;
    internal Guid? ActiveRequestId => coordinator.ActiveId;
    internal bool IsExecuting => coordinator.IsExecuting;
    internal event EventHandler? ExecutionStateChanged;

    internal bool IsRequestExecuting(ITextSnapshot snapshot, int line) =>
        !coordinator.IsDocumentRun && activeRequestPosition != null &&
        activeRequestPosition.GetPoint(snapshot).GetContainingLine().LineNumber == line;

    internal void Cancel(Guid? requestId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!disposed) coordinator.Cancel(requestId);
    }
    private DataverseEnvironment? displayedEnvironment;
    private bool environmentUnavailable;
    private bool disposed;
    private int environmentRevision;
    private double sideWidth = 600;
    private double bottomHeight = 280;
    internal ODataMarginPlacement Placement { get; }
    private Community.VisualStudio.Toolkit.InfoBar? configurationNotice;
    private string? configurationNoticeKey;
    private int configurationNoticeRevision;
    private const string OpenEnvironmentFileText = "Open environment file";
    // Capture once per text view: both MEF providers and request adornments share this instance.
    internal bool IsRightLayout { get; private set; } = GeneralOptions.Instance.ODataResponseLayout == ODataResponseLayout.Right;

    public ODataResponseMargin(IWpfTextView view, IEnvironmentSelection environments, ODataRunClient execution)
    {
        this.view = view;
        this.environments = environments;
        string? filePath = view.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument textDocument)
            ? textDocument.FilePath : null;
        session = ODataBufferSession.Attach(view.TextBuffer, filePath);
        coordinator = session.GetRemoteExecution(execution);
        coordinator.Changed += CoordinatorChanged;
        Visibility = Visibility.Collapsed;
        if (IsRightLayout) { Width = 600; MinWidth = 320; }
        else { Height = 280; MinHeight = 120; }
        Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
            new Uri("/XrmTools;component/OData/ODataResponseStyles.xaml", UriKind.Relative)));
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        environmentText.SetResourceReference(TextBlock.ForegroundProperty, ShellColors.TextFillSecondaryBrushKey);
        status.SetResourceReference(TextBlock.ForegroundProperty, ShellColors.TextFillPrimaryBrushKey);
        time.ToolTip = "HTTP send and response-body download time; excludes authentication and display formatting.";
        size.ToolTip = "Response body bytes, before text decoding or JSON formatting; excludes headers.";
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(IsRightLayout ? 0 : 5) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());
        var resize = new System.Windows.Controls.Primitives.Thumb { Cursor = IsRightLayout ? Cursors.SizeWE : Cursors.SizeNS, HorizontalAlignment = HorizontalAlignment.Stretch };
        var resizeTemplate = new ControlTemplate(typeof(System.Windows.Controls.Primitives.Thumb));
        var resizeBorder = new FrameworkElementFactory(typeof(Border));
        resizeBorder.SetResourceReference(Border.BackgroundProperty, ShellColors.ControlStrokeDefaultBrushKey);
        resizeTemplate.VisualTree = resizeBorder;
        resize.Template = resizeTemplate;
        resize.DragDelta += (_, e) =>
        {
            if (IsRightLayout) Width = Math.Max(320, Math.Min(1600, Width - e.HorizontalChange));
            else Height = Math.Max(120, Math.Min(800, Height - e.VerticalChange));
        };
        Children.Add(resize);
        var toolbar = new DockPanel();
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        var refresh = IconButton();
        SetIconButtonAction(refresh, KnownMonikers.Refresh, "Refresh environment");
        UpdateRunButtons();
        actions.Children.Add(executeRequest);
        actions.Children.Add(runDocument);
        actions.Children.Add(refresh);
        DockPanel.SetDock(actions, Dock.Right);
        toolbar.Children.Add(actions);
        toolbar.Children.Add(environmentText);
        SetRow(toolbar, 1);
        Children.Add(toolbar);
        var summary = new StackPanel();
        var metrics = new StackPanel { Orientation = Orientation.Horizontal };
        statusBadge.Child = statusCode;
        metrics.Children.Add(statusBadge);
        metrics.Children.Add(Metric("Time: ", time));
        metrics.Children.Add(Metric("Size: ", size));
        metrics.Children.Add(assertionSummary);
        var summaryRow = new DockPanel();
        saveAllBodies.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(saveAllBodies, Dock.Right);
        summaryRow.Children.Add(saveAllBodies);
        summaryRow.Children.Add(metrics);
        var metricsBorder = new Border { Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = new Thickness(0, 0, 0, 1), Child = summaryRow };
        metricsBorder.SetResourceReference(BackgroundProperty, EnvironmentColors.CommandBarGradientBrushKey);
        metricsBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        summary.Children.Add(metricsBorder);
        summary.Children.Add(status);
        results.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source ||
                ItemsControl.ContainerFromElement(results, source) is not DataGridRow row) return;
            selectionPinned = true;
            if (row.IsSelected)
            {
                ShowSelectedResult();
                NavigateToSelectedRequest();
            }
        };
        results.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Home || e.Key == Key.End ||
                e.Key == Key.PageUp || e.Key == Key.PageDown || e.Key == Key.Space) selectionPinned = true;
        };
        results.SelectionChanged += (_, _) =>
        {
            if (updatingResults) return;
            selectionPinned = true;
            ShowSelectedResult();
            NavigateToSelectedRequest();
        };
        SetRow(summary, 2);
        Children.Add(summary);
        var resultContent = new Grid();
        resultContent.RowDefinitions.Add(resultRow);
        resultContent.RowDefinitions.Add(splitterRow);
        resultContent.RowDefinitions.Add(new RowDefinition());
        resultContent.Children.Add(results);
        resultSplitter.SetResourceReference(BackgroundProperty, ShellColors.ControlStrokeDefaultBrushKey);
        resultSplitter.DragCompleted += (_, _) => { if (resultRow.ActualHeight > 0) resultHeight = resultRow.ActualHeight; };
        SetRow(resultSplitter, 1);
        resultContent.Children.Add(resultSplitter);
        var response = new Grid();
        response.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        response.RowDefinitions.Add(new RowDefinition());
        var tabBar = new StackPanel { Orientation = Orientation.Horizontal };
        KeyboardNavigation.SetTabNavigation(tabBar, KeyboardNavigationMode.Once);
        KeyboardNavigation.SetDirectionalNavigation(tabBar, KeyboardNavigationMode.Contained);
        var tabRow = new DockPanel();
        var tabActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        tabActions.Children.Add(copyTab);
        tabActions.Children.Add(saveTab);
        DockPanel.SetDock(tabActions, Dock.Right);
        tabRow.Children.Add(tabActions);
        tabRow.Children.Add(tabBar);
        var tabBorder = new Border { Padding = new Thickness(10, 8, 10, 0), Child = tabRow };
        tabBorder.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        response.Children.Add(tabBorder);
        var content = new Grid { Margin = new Thickness(1) };
        DockPanel.SetDock(previewNotice, Dock.Top);
        copyTab.Click += async (_, _) => await CopyTabAsync();
        copyFeedbackTimer.Tick += (_, _) => ResetCopyFeedback(fade: SystemParameters.ClientAreaAnimation);
        saveTab.Click += async (_, _) => await ExportAsync(archive: false);
        saveAllBodies.Click += async (_, _) => await ExportAsync(archive: true);
        bodyPage.Children.Add(previewNotice);
        bodyPage.Children.Add(ResponseScroll(body));
        rawScroll = ResponseScroll(requestInfo);
        var pages = new FrameworkElement[] { bodyPage, headers, rawScroll, ResponseScroll(assertionInfo) };
        var names = new[] { "Body", "Headers", "Raw", "Assertions" };
        for (int i = 0; i < names.Length; i++)
        {
            int index = i;
            var tab = new RadioButton { Content = names[i], Style = (Style)FindResource("ViewTabStyle") };
            responseTabs[i] = tab;
            tab.Checked += (_, _) =>
            {
                ResetCopyFeedback();
                for (int page = 0; page < pages.Length; page++)
                    pages[page].Visibility = page == index ? Visibility.Visible : Visibility.Collapsed;
                UpdateExportButtons();
            };
            tab.KeyDown += (_, e) =>
            {
                int delta = e.Key == Key.Right || e.Key == Key.Down ? 1 :
                    e.Key == Key.Left || e.Key == Key.Up ? -1 : 0;
                if (delta == 0) return;
                int nextIndex = index;
                do { nextIndex = (nextIndex + delta + responseTabs.Length) % responseTabs.Length; }
                while (responseTabs[nextIndex].Visibility != Visibility.Visible && nextIndex != index);
                var next = responseTabs[nextIndex];
                next.IsChecked = true;
                next.Focus();
                e.Handled = true;
            };
            tabBar.Children.Add(tab);
            content.Children.Add(pages[i]);
        }
        responseTabs[2].ToolTip = "Request and response with credential headers redacted. This is not a wire capture.";
        responseTabs[3].Visibility = Visibility.Collapsed;
        responseTabs[0].IsChecked = true;
        var contentBorder = new Border { Margin = new Thickness(10, 4, 10, 10),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = content };
        contentBorder.SetResourceReference(BackgroundProperty, EnvironmentColors.CommandBarGradientBrushKey);
        contentBorder.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        SetRow(contentBorder, 1);
        response.Children.Add(contentBorder);
        SetRow(response, 2);
        resultContent.Children.Add(response);
        SetRow(resultContent, 3);
        Children.Add(resultContent);
        response.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            view.VisualElement.Focus();
            e.Handled = true;
        };
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IsRightLayout ? 5 : 0) });
        ColumnDefinitions.Add(new ColumnDefinition());
        foreach (UIElement child in Children) SetColumn(child, 1);
        if (IsRightLayout)
        {
            SetColumn(resize, 0);
            SetRowSpan(resize, RowDefinitions.Count);
            DockPanel.SetDock(actions, Dock.Top);
        }
        Placement = new ODataMarginPlacement(this, IsRightLayout, right =>
        {
            if (IsRightLayout) sideWidth = Width; else bottomHeight = Height;
            IsRightLayout = right;
            MinWidth = right ? 320 : 0;
            MinHeight = right ? 0 : 120;
            Width = right ? sideWidth : double.NaN;
            Height = right ? double.NaN : bottomHeight;
            RowDefinitions[0].Height = new GridLength(right ? 0 : 5);
            ColumnDefinitions[0].Width = new GridLength(right ? 5 : 0);
            resize.Cursor = right ? Cursors.SizeWE : Cursors.SizeNS;
            SetColumn(resize, right ? 0 : 1);
            SetRowSpan(resize, right ? RowDefinitions.Count : 1);
            DockPanel.SetDock(actions, right ? Dock.Top : Dock.Right);
        });
        ContextMenu = LayoutMenu(() => Placement.IsRight, () => Placement.CanSwitch, Placement.Toggle);
        runDocument.Click += (_, _) => RunOrCancel(document: true);
        refresh.Click += (_, _) => RefreshEnvironment();
        executeRequest.Click += (_, _) => RunOrCancel(document: false);
        view.GotAggregateFocus += OnViewFocus;
        AttachKeyboardScope();
        view.Closed += Closed;
        session.VariablesChanged += VariablesChanged;
        DataverseEnvironmentProvider.EnvironmentChanged += EnvironmentChanged;
        GeneralOptions.Saved += OptionsSaved;
        if (coordinator.Result != null) UpdateExecution();
        RefreshEnvironment();
    }

    private void RunOrCancel(bool document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (toolbarExecutionId is Guid id) Cancel(id);
        else if (document) RunDocument();
        else ExecuteRequestAtCaret();
    }

    internal void ExecuteRequestAtCaret()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposed || coordinator.IsExecuting) return;
        var document = ODataDocument.Parse(view.TextSnapshot.GetText());
        int line = view.Caret.Position.BufferPosition.GetContainingLine().LineNumber;
        var request = document.FindRequestAtLine(line);
        if (request != null) Send(request);
        else ShowError("Error", "No request found. Start with GET /WhoAmI.");
    }

    internal bool CanCopyRequestUrl => !disposed &&
        FindRequestForCopy(ODataDocument.Parse(view.TextSnapshot.GetText())) != null;

    internal async Task CopyRequestUrlAsync(bool absolute)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (disposed) return;
        string source = view.TextSnapshot.GetText();
        var document = session.CreateDocument(source);
        if (FindRequestForCopy(document) is not { } request) return;

        string title = absolute ? "Copy absolute URL" : "Copy relative URL";
        try
        {
            string target = document.ResolveTarget(request, session.Captures.Get, _ => { });
            Uri? serviceRoot = displayedEnvironment is { IsValid: true } environment ? environment.BaseServiceUrl : null;
            Clipboard.SetText(ODataRequestBuilder.FormatUrlForCopy(target, absolute, serviceRoot));
        }
        catch (ExternalException)
        {
            await Community.VisualStudio.Toolkit.VS.MessageBox.ShowErrorAsync(title,
                "The clipboard is unavailable. Try copying the URL again.");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or IOException)
        {
            await Community.VisualStudio.Toolkit.VS.MessageBox.ShowErrorAsync(title, ex.Message);
        }
    }

    private ODataRequest? FindRequestForCopy(ODataDocument document)
    {
        if (view.Selection.IsEmpty)
        {
            int line = view.Caret.Position.BufferPosition.GetContainingLine().LineNumber;
            var request = document.FindRequestAtLine(line);
            return request is { Error: null } && request.Line <= line ? request : null;
        }

        var selection = view.Selection.StreamSelectionSpan.SnapshotSpan;
        int firstLine = selection.Start.GetContainingLine().LineNumber;
        int lastLine = (selection.IsEmpty ? selection.Start : selection.End - 1).GetContainingLine().LineNumber;
        var selected = document.FindRequestAtLine(firstLine);
        return selected is { Error: null } && selected.Line <= lastLine && lastLine < selected.EndLine ? selected : null;
    }

    public void Send(ODataRequest request)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposed || coordinator.IsExecuting) return;
        Visibility = Visibility.Visible;
        if (!TrySnapshot(out var captured, out var effectiveDocument, out var snapshot)) return;
        var effectiveRequest = effectiveDocument.FindRequestAtLine(request.Line);
        if (effectiveRequest == null) { ShowError("Error", "The request changed. Select it again and send."); return; }
        if (coordinator.TryStart(snapshot, effectiveDocument, effectiveRequest, captured))
        {
            session.ClearRunNavigation();
            activeRequestPosition = view.TextSnapshot.CreateTrackingPoint(
                view.TextSnapshot.GetLineFromLineNumber(effectiveRequest.Line).Start.Position, PointTrackingMode.Positive);
            trackedRequestId = coordinator.ActiveId;
            UpdateExecution();
        }
    }

    internal void RunDocument()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposed || coordinator.IsExecuting) return;
        Visibility = Visibility.Visible;
        var sourceSnapshot = view.TextSnapshot;
        if (!TrySnapshot(out var captured, out var document, out var snapshot)) return;
        if (document.Requests.Count == 0) { ShowError("Error", "No requests found. Start with GET /WhoAmI."); return; }
        var writes = document.Requests.Where(r => !string.Equals(r.Method, "GET", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(r.Method, "HEAD", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(r.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase)).ToArray();
        string writeList = writes.Length == 0 ? "No write methods." : string.Join(Environment.NewLine, writes.Select(r => $"{r.Method} {r.Target}"));
        var dialog = new ODataRunConfirmation(captured, document.Requests.Count, writeList);
        if (dialog.ShowModal() != true) return;
        if (!ReferenceEquals(sourceSnapshot, view.TextSnapshot) || !session.IsExecutionDocumentCurrent(snapshot))
        {
            ShowError("Error", "The document or environment changed. Review it and run again.");
            return;
        }
        if (coordinator.TryStart(snapshot, document, null, captured) && coordinator.Result is ODataExecutionResult result)
        {
            session.SetRunNavigation(result, sourceSnapshot);
            UpdateExecution();
        }
    }

    private bool TrySnapshot(out DataverseEnvironment environment, out ODataDocument document, out ODataRunDocument snapshot)
    {
        environment = displayedEnvironment!;
        document = null!;
        snapshot = null!;
        if (displayedEnvironment?.IsValid != true)
        {
            ShowError("Error", "Select an environment in Xrm Tools, then refresh the environment.");
            return false;
        }
        environment = displayedEnvironment with { };
        string source = view.TextSnapshot.GetText();
        if (session.TryCreateDocument(source, environment.Name, out document, out var error) &&
            session.GetExecutionDocument(source) is { } proposed && !proposed.Loading &&
            proposed.Environment == environment.Name && proposed.OrganizationUrl == environment.Url)
        {
            snapshot = proposed;
            return true;
        }
        ShowError("Error", error ?? "Environment variables are not ready. Refresh and try again.");
        return false;
    }

    internal sealed class ResultItem : INotifyPropertyChanged
    {
        public ODataExecutionRow Row { get; }
        public ResultItem(ODataExecutionRow row) => Row = row;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        public string Method => Row.Request.Method;
        public string Name => !string.IsNullOrEmpty(Row.Request.Name) ? Row.Request.Name :
            !string.IsNullOrEmpty(Row.Request.RequestName) ? Row.Request.RequestName : Row.Request.Target;
        public string Elapsed => Row.State == "Pending" || Row.State == "Skipped" ? "--" : ODataResponseFormatter.Time(Row.ElapsedMilliseconds);
        public string Outcome => Row.Response == null ? Row.State :
            $"{Row.State} ({(Row.BodyAvailable ? Row.Response.Status : Row.Response.StatusCode.ToString())})";
        public ImageMoniker Icon => Row.State == "Succeeded" ? KnownMonikers.StatusOK : Row.State == "Failed" ? KnownMonikers.StatusError : default;
        public Visibility IconVisibility => Row.State == "Succeeded" || Row.State == "Failed" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NavigateToSelectedRequest()
    {
        if (displayedResult == null || results.SelectedItem is not ResultItem item) return;
        var point = session.GetRunNavigation(displayedResult, item.Row.Id, view.TextSnapshot);
        if (!point.HasValue) return;
        view.Caret.MoveTo(point.Value);
        view.ViewScroller.EnsureSpanVisible(new SnapshotSpan(point.Value, 0));
    }

    private void CoordinatorChanged(object? sender, EventArgs e)
    {
        tasks.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            UpdateExecution();
        }).FileAndForget("XrmTools/OData/ExecutionProgress");
    }

    private void UpdateExecution()
    {
        var result = coordinator.Result;
        if (result == null) return;
        Visibility = Visibility.Visible;
        if (!ReferenceEquals(displayedResult, result))
        {
            displayedResult = result;
            selectionPinned = false;
            trackedRequestId = null;
            renderedRow = null;
            resultItems = result.IsDocument ? result.Rows.Select(row => new ResultItem(row)).ToArray() : [];
            updatingResults = true;
            results.ItemsSource = resultItems;
            updatingResults = false;
            responseTabs[0].IsChecked = true;
        }
        if (coordinator.IsExecuting && !result.IsDocument && trackedRequestId != coordinator.ActiveId)
        {
            trackedRequestId = coordinator.ActiveId;
            int line = result.Rows[0].Request.Line;
            activeRequestPosition = line < view.TextSnapshot.LineCount
                ? view.TextSnapshot.CreateTrackingPoint(view.TextSnapshot.GetLineFromLineNumber(line).Start.Position, PointTrackingMode.Positive) : null;
        }
        if (!coordinator.IsExecuting) { activeRequestPosition = null; trackedRequestId = null; }
        UpdateRunButtons();
        bool showingTable = results.Visibility == Visibility.Visible;
        if (result.IsDocument != showingTable)
        {
            if (showingTable && resultRow.ActualHeight > 0) resultHeight = resultRow.ActualHeight;
            results.Visibility = result.IsDocument ? Visibility.Visible : Visibility.Collapsed;
            resultSplitter.Visibility = results.Visibility;
            resultRow.Height = new GridLength(result.IsDocument ? resultHeight : 0);
            splitterRow.Height = new GridLength(result.IsDocument ? 5 : 0);
        }
        status.Visibility = result.IsDocument ? Visibility.Collapsed : Visibility.Visible;
        UpdateEnvironmentLabel();
        if (result.IsDocument)
        {
            var follow = result.Rows.LastOrDefault(row => row.State != "Pending" && row.State != "Skipped") ?? result.Rows.FirstOrDefault();
            updatingResults = true;
            foreach (var item in resultItems) item.Refresh();
            if (!selectionPinned)
            {
                var selected = resultItems.FirstOrDefault(item => item.Row.Id == follow?.Id);
                if (!ReferenceEquals(results.SelectedItem, selected))
                {
                    results.SelectedItem = selected;
                    if (selected != null) results.ScrollIntoView(selected);
                }
            }
            updatingResults = false;
        }
        ShowSelectedResult();
        UpdateExportButtons();
        ExecutionStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowSelectedResult()
    {
        var result = displayedResult;
        var row = result?.IsDocument == true ? (results.SelectedItem as ResultItem)?.Row : result?.Rows.FirstOrDefault();
        if (row == null) return;
        status.Visibility = result?.IsDocument == true ? Visibility.Collapsed : Visibility.Visible;
        var response = row.Response;
        if (result is not null && response is not null && row.BodyAvailable && !row.DetailsLoaded &&
            (!result.IsDocument || selectionPinned || !coordinator.IsExecuting) && !row.DetailsLoading)
            tasks.RunAsync(() => LoadResponseAsync(result, row)).FileAndForget("XrmTools/OData/ResponsePreview");
        if (ReferenceEquals(renderedRow, row) && ReferenceEquals(renderedResponse, response) &&
            renderedBodyAvailable == row.BodyAvailable && renderedState == row.State && renderedMessage == row.Message) return;
        ResetCopyFeedback();
        renderedRow = row;
        renderedResponse = response;
        renderedBodyAvailable = row.BodyAvailable;
        renderedState = row.State;
        renderedMessage = row.Message;
        UpdateExportButtons();
        bool hasAssertions = response != null && (response.Assertions.Count != 0 || response.AssertionResultsEvicted);
        responseTabs[3].Visibility = hasAssertions ? Visibility.Visible : Visibility.Collapsed;
        if (!hasAssertions && responseTabs[3].IsChecked == true) responseTabs[0].IsChecked = true;
        assertionSummary.Text = response == null ? "" : ODataResponseFormatter.AssertionSummary(response);
        assertionInfo.Text = response == null ? "" : ODataResponseFormatter.AssertionDetails(response);
        if (response == null)
        {
            headers.ItemsSource = null;
            string message = row.State == "Canceled" ? "Canceled or timed out. A request already sent may still complete on the server." :
                row.Message ?? (row.State == "Running" ? "Authenticating and sending…" : row.State);
            ShowError(row.State, message);
            if (result?.IsDocument == true) status.Visibility = Visibility.Collapsed;
            return;
        }
        if (row.BodyAvailable && !row.DetailsLoaded)
        {
            ShowError(row.State, "Response preview is available when selected.");
            return;
        }
        ShowBadge(row.BodyAvailable ? response.Status : response.StatusCode.ToString(), response.StatusCode);
        time.Text = ODataResponseFormatter.Time(response.ElapsedMilliseconds);
        size.Text = ODataResponseFormatter.Size(response.ContentByteLength);
        status.Text = response.Request;
        headers.ItemsSource = response.Headers.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.IndexOf(':') is int colon && colon > 0
                ? new KeyValuePair<string, string>(line.Substring(0, colon), line.Substring(colon + 1).Trim())
                : new KeyValuePair<string, string>(line, "")).ToArray();
        requestInfo.Text = row.BodyAvailable ? response.Raw : "The raw response is no longer available (retention limit reached).";
        SetPreviewWrapping(requestInfo, rawScroll, row.BodyAvailable &&
            (response.IsTruncated || response.Raw.Length > ODataTransport.PreviewLimit));
        if (!row.BodyAvailable) { SetBody("The response body is no longer available (retention limit reached).", false, false); return; }
        string preview = response.IsJson && !response.IsTruncated ? PrettyPrint(response.Body) : response.Body;
        SetBody(preview.Length <= ODataTransport.PreviewLimit ? preview : response.Body, response.IsJson, response.IsTruncated);
    }

    private async Task LoadResponseAsync(ODataExecutionResult result, ODataExecutionRow row)
    {
        try
        {
            await coordinator.LoadDetailsAsync(result, row);
            if (!disposed && ReferenceEquals(displayedResult, result) && row.DetailsLoaded)
                ShowSelectedResult();
        }
        catch (Exception error)
        {
            if (!disposed && ReferenceEquals(displayedResult, result) && ReferenceEquals(renderedRow, row))
                ShowError("Error", error.Message);
        }
    }

    private void RefreshEnvironment()
    {
        tasks.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            int revision = ++environmentRevision;
            try
            {
                var environment = await environments.GetSelectedEnvironmentAsync();
                var selected = environment is null ? null : environment with { };
                await session.SetEnvironmentAsync(selected);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (disposed || revision != environmentRevision) return;
                displayedEnvironment = selected;
                environmentUnavailable = false;
                UpdateEnvironmentLabel();
            }
            catch (Exception)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (disposed || revision != environmentRevision) return;
                displayedEnvironment = null;
                environmentUnavailable = true;
                _ = session.SetEnvironmentAsync(null);
                UpdateEnvironmentLabel();
            }
        }).FileAndForget("XrmTools/OData/Environment");
    }

    private void UpdateEnvironmentLabel()
    {
        environmentText.Text = EnvironmentLabel(displayedEnvironment, environmentUnavailable, session.IsLoading, session.ConfigurationError, session.ProfileWarning, displayedResult);
        string? detail = session.ConfigurationError ?? session.ProfileWarning;
        environmentText.ToolTip = detail == null ? environmentText.Text : environmentText.Text + Environment.NewLine + detail;
        UpdateConfigurationNotice();
    }

    internal static string EnvironmentLabel(DataverseEnvironment? environment, bool unavailable, bool loading, string? error, string? warning, ODataExecutionResult? result)
    {
        bool valid = environment?.IsValid == true;
        string text = valid ? environment!.Name ?? environment.Url! :
            unavailable ? "Environment unavailable — refresh to try again" : "No environment selected";
        if (result?.IsDocument == true)
        {
            bool differentTarget = !valid || environment!.Name != result.Environment.Name || environment.ConnectionString != result.Environment.ConnectionString;
            if (differentTarget) text += $" · Run target: {result.Environment.Name ?? result.Environment.Url}";
            int finished = result.Rows.Count(row => row.State != "Pending" && row.State != "Running");
            int succeeded = result.Rows.Count(row => row.State == "Succeeded");
            int failed = result.Rows.Count(row => row.State == "Failed");
            int skipped = result.Rows.Count(row => row.State == "Skipped");
            text += $" — {finished}/{result.Rows.Count} finished · {succeeded} succeeded · {failed} failed · {skipped} skipped";
            if (!string.IsNullOrEmpty(result.StopReason)) text += " · " + result.StopReason;
            if (valid && environment!.Name != null) text += $" · {environment.Url}";
            if (differentTarget && result.Environment.Name != null) text += $" · Run URL: {result.Environment.Url}";
        }
        else if (valid && environment!.Name != null) text += $" · {environment.Url}";
        if (loading) text += " · Loading environment variables…";
        else if (error != null) text += " · Environment variable configuration error";
        else if (warning != null) text += " · No matching variable profile";
        return text;
    }

    private void UpdateConfigurationNotice()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposed || session.IsLoading) return;
        if (session.ConfigurationNoticeOwner == null) session.ConfigurationNoticeOwner = this;
        if (!ReferenceEquals(session.ConfigurationNoticeOwner, this)) return;

        string? error = session.ConfigurationError;
        string? warning = session.ProfileWarning;
        string? path = session.EnvironmentFilePath;
        string? key = error == null && warning == null ? null : path + "\n" + error + "\n" + warning;
        if (key == configurationNoticeKey) return;
        configurationNoticeKey = key;
        int revision = ++configurationNoticeRevision;
        CloseConfigurationNotice();
        if (error == null && warning == null) return;

        tasks.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed || revision != configurationNoticeRevision) return;
            string message = error != null
                ? $"Environment variables are unavailable because {(path == null ? "the environment file" : Path.GetFileName(path))} is invalid: {error} "
                : $"Environment variables are unavailable: {warning} ";
            var spans = new List<InfoBarTextSpan> { new(message) };
            if (path != null) spans.Add(new InfoBarHyperlink(OpenEnvironmentFileText));
            var model = new InfoBarModel(spans, Microsoft.VisualStudio.Imaging.KnownMonikers.StatusWarning, isCloseButtonVisible: true);
            var notice = await view.CreateInfoBarAsync(model);
            if (notice == null) return;
            if (disposed || revision != configurationNoticeRevision) { notice.Close(); return; }
            notice.ActionItemClicked += (_, args) =>
            {
                if (path == null || args.ActionItem is not InfoBarHyperlink { Text: OpenEnvironmentFileText }) return;
                tasks.RunAsync(async () =>
                {
                    // Let the click finish before opening another document.
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                    if (File.Exists(path)) await Community.VisualStudio.Toolkit.VS.Documents.OpenAsync(path);
                    else await Community.VisualStudio.Toolkit.VS.StatusBar.ShowMessageAsync("The environment file no longer exists.");
                }).FileAndForget("XrmTools/OData/OpenEnvironmentFile");
            };
            configurationNotice = notice;
            if (!await notice.TryShowInfoBarUIAsync() && ReferenceEquals(configurationNotice, notice)) configurationNotice = null;
        }).FileAndForget("XrmTools/OData/ConfigurationNotice");
    }

    private void CloseConfigurationNotice()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        configurationNotice?.Close();
        configurationNotice = null;
    }

    private static FrameworkElement Metric(string label, TextBlock value)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock { Text = label, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(value);
        return panel;
    }

    internal static DataGrid ResultTable()
    {
        var grid = new DataGrid
        {
            Visibility = Visibility.Collapsed, Margin = new Thickness(6, 0, 6, 0), AutoGenerateColumns = false,
            IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false,
            CanUserResizeRows = false, SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var image = new FrameworkElementFactory(typeof(CrispImage));
        image.SetValue(WidthProperty, 16.0);
        image.SetValue(HeightProperty, 16.0);
        image.SetBinding(CrispImage.MonikerProperty, new Binding(nameof(ResultItem.Icon)));
        image.SetBinding(VisibilityProperty, new Binding(nameof(ResultItem.IconVisibility)));
        grid.Columns.Add(new DataGridTemplateColumn { Header = "", Width = 32, CellTemplate = new DataTemplate { VisualTree = image } });
        grid.Columns.Add(new DataGridTextColumn { Header = "Method", Binding = new Binding(nameof(ResultItem.Method)), Width = 70 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Request", Binding = new Binding(nameof(ResultItem.Name)), Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 120 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Status", Binding = new Binding(nameof(ResultItem.Outcome)), Width = 150 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Time", Binding = new Binding(nameof(ResultItem.Elapsed)), Width = 90 });
        return grid;
    }

    internal static TextBox ResponseText()
    {
        var text = new TextBox { IsReadOnly = true, IsReadOnlyCaretVisible = false,
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, IsTabStop = false,
            BorderThickness = new Thickness(0), FontFamily = new FontFamily("Consolas"), FontSize = 13 };
        text.SetResourceReference(StyleProperty, "RawTextBoxStyle");
        text.ContextMenu = ClipboardMenu(text);
        return text;
    }

    internal static ContextMenu LayoutMenu(Func<bool> isRight, Func<bool> canSwitch, Action toggle)
    {
        var menu = new ContextMenu();
        var move = new MenuItem();
        menu.Items.Add(move);
        menu.Opened += (_, _) =>
        {
            move.Header = isRight() ? "Move to bottom" : "Move to right";
            move.IsEnabled = canSwitch();
        };
        move.Click += (_, _) => toggle();
        return menu;
    }

    private static ContextMenu ClipboardMenu(UIElement target)
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "_Copy", Command = ApplicationCommands.Copy, CommandTarget = target, InputGestureText = "Ctrl+C" });
        menu.Items.Add(new MenuItem { Header = "Select _All", Command = ApplicationCommands.SelectAll, CommandTarget = target, InputGestureText = "Ctrl+A" });
        return menu;
    }

    private static ScrollViewer ResponseScroll(TextBox text) => new()
    {
        Content = text, Focusable = true, IsTabStop = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static void SetPreviewWrapping(TextBox text, ScrollViewer scroll, bool wrap)
    {
        text.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        scroll.HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    internal static DataGrid ResponseHeaders()
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            CanUserDeleteRows = false, CanUserResizeRows = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.Cell,
            ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"), FontSize = 13
        };
        KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.Once);
        grid.ContextMenu = ClipboardMenu(grid);
        grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding("Key"), Width = new DataGridLength(200) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Value", Binding = new Binding("Value"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        return grid;
    }

    private static string PrettyPrint(string value)
    {
        try { using var json = JsonDocument.Parse(value); return JsonSerializer.Serialize(json.RootElement, new JsonSerializerOptions { WriteIndented = true }); }
        catch (JsonException) { return value; }
    }

    private void ShowBadge(string text, int code)
    {
        statusBadge.Visibility = Visibility.Visible;
        statusCode.Text = text;
        // Match the native HTTP editor's badge palette, with system colors in high contrast.
        statusBadge.Background = SystemParameters.HighContrast ? SystemColors.HighlightBrush :
            new SolidColorBrush(code >= 400 ? Color.FromRgb(205, 51, 51) : code >= 200 ? Color.FromRgb(46, 139, 87) : Color.FromRgb(128, 128, 128));
        statusCode.Foreground = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Brushes.White;
    }

    private void ShowError(string label, string message)
    {
        ResetCopyFeedback();
        renderedRow = null;
        UpdateExportButtons();
        assertionSummary.Text = "";
        assertionInfo.Text = "";
        responseTabs[3].Visibility = Visibility.Collapsed;
        if (responseTabs[3].IsChecked == true) responseTabs[0].IsChecked = true;
        ShowBadge(label, label == "Error" || label == "Failed" ? 500 : 0);
        time.Text = "--";
        size.Text = "--";
        status.Text = message;
        status.Visibility = Visibility.Visible;
        headers.ItemsSource = null;
        SetBody(message, false, false);
        SetPreviewWrapping(requestInfo, rawScroll, false);
        requestInfo.Text = "=== " + label.ToUpperInvariant() + " ===" + Environment.NewLine + message;
    }
    private void OnViewFocus(object sender, EventArgs e)
    {
        AttachKeyboardScope();
        RefreshEnvironment();
    }

    private void AttachKeyboardScope()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (keyboardScopeAttached ||
            !view.Properties.TryGetProperty(typeof(IVsTextView), out IVsTextView adapter) ||
            adapter is not IVsTextViewEx textView || ErrorHandler.Failed(textView.GetWindowFrame(out var frameObject)) ||
            frameObject is not IVsWindowFrame frame)
            return;

        // Add an editor-local table to the standard document frame.
        var scope = PackageGuids.ODataKeyboardScope;
        keyboardScopeAttached = ErrorHandler.Succeeded(frame.SetGuidProperty((int)__VSFPROPID.VSFPROPID_InheritKeyBindings, ref scope));
    }
    private void VariablesChanged(object? sender, EventArgs e)
    {
        tasks.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!disposed) UpdateEnvironmentLabel();
        }).FileAndForget("XrmTools/OData/EnvironmentVariables");
    }
    private void EnvironmentChanged(DataverseEnvironment environment)
    {
        _ = session.SetEnvironmentAsync(environment);
        RefreshEnvironment();
    }
    private void OptionsSaved(GeneralOptions options) => RefreshEnvironment();
    private void Closed(object sender, EventArgs e) => Dispose();

    private void SetBody(string text, bool json, bool truncated)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        previewNotice.Visibility = truncated ? Visibility.Visible : Visibility.Collapsed;
        if (bodyPage.Children.Count > 1) bodyPage.Children.RemoveAt(1);
        jsonHost?.Close();
        jsonHost = null;
        if (json && text.Length > 0 && Package.GetGlobalService(typeof(SComponentModel)) is IComponentModel services &&
            services.GetService<IContentTypeRegistryService>().GetContentType("JSON") is IContentType jsonType)
        {
            var buffer = services.GetService<ITextBufferFactoryService>().CreateTextBuffer(text, jsonType);
            using var edit = buffer.CreateReadOnlyRegionEdit();
            edit.CreateReadOnlyRegion(new Microsoft.VisualStudio.Text.Span(0, buffer.CurrentSnapshot.Length), SpanTrackingMode.EdgeInclusive, EdgeInsertionMode.Deny);
            edit.Apply();
            var factory = services.GetService<ITextEditorFactoryService>();
            var roles = factory.CreateTextViewRoleSet(PredefinedTextViewRoles.Analyzable, PredefinedTextViewRoles.Interactive);
            jsonHost = factory.CreateTextViewHost(factory.CreateTextView(buffer, roles), setFocus: false);
            if (truncated)
                jsonHost.TextView.Options.SetOptionValue(DefaultTextViewOptions.WordWrapStyleId, WordWrapStyles.WordWrap);
            EnableJsonCopy(jsonHost.TextView, services.GetService<IEditorOperationsFactoryService>());
            bodyPage.Children.Add(jsonHost.HostControl);
        }
        else
        {
            body.Text = text;
            var scroll = ResponseScroll(body);
            SetPreviewWrapping(body, scroll, truncated);
            bodyPage.Children.Add(scroll);
        }
    }

    internal static void EnableJsonCopy(IWpfTextView textView, IEditorOperationsFactoryService factory)
    {
        var operations = factory.GetEditorOperations(textView);
        var element = textView.VisualElement;
        var copy = new MenuItem { Header = "_Copy", InputGestureText = "Ctrl+C" };
        var selectAll = new MenuItem { Header = "Select _All", InputGestureText = "Ctrl+A" };
        var menu = new ContextMenu();
        menu.Items.Add(copy);
        menu.Items.Add(selectAll);
        menu.Opened += (_, _) => copy.IsEnabled = !textView.Selection.IsEmpty;
        copy.Click += (_, _) => operations.CopySelection();
        selectAll.Click += (_, _) => operations.SelectAll();
        element.ContextMenu = menu;
        element.AddHandler(UIElement.PreviewMouseRightButtonUpEvent, new MouseButtonEventHandler((_, args) =>
        {
            args.Handled = true;
            menu.PlacementTarget = element;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
        }), handledEventsToo: true);

        element.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            if (args.Key == Key.C)
            {
                args.Handled = true;
                if (!textView.Selection.IsEmpty) operations.CopySelection();
            }
            else if (args.Key == Key.A)
            {
                args.Handled = true;
                operations.SelectAll();
            }
        };
    }

    private void UpdateRunButtons()
    {
        // A Stop click targets the execution shown on the toolbar, even if it just finished.
        toolbarExecutionId = coordinator.ActiveId;
        bool executing = toolbarExecutionId.HasValue;
        bool runningDocument = executing && coordinator.Result?.IsDocument == true;
        bool executingRequest = executing && !runningDocument;

        if (executingRequest) SetIconButtonAction(executeRequest, KnownMonikers.Stop, "Cancel request");
        else SetIconButtonAction(executeRequest, KnownMonikers.Play, "Execute request", "Ctrl+Shift+E");
        executeRequest.IsEnabled = !runningDocument;

        if (runningDocument) SetIconButtonAction(runDocument, KnownMonikers.Stop, "Cancel document run");
        else SetIconButtonAction(runDocument, KnownMonikers.RunAll, "Run document");
        runDocument.IsEnabled = !executingRequest;
    }

    private static Button IconButton()
    {
        var image = new CrispImage { Width = 16, Height = 16 };
        var button = new Button
        {
            Content = image,
            Kind = ButtonKind.Subtle,
            Width = 28, MinWidth = 0, Padding = new Thickness(4), Margin = new Thickness(2, 0, 0, 0)
        };
        button.IsEnabledChanged += (_, e) => image.Grayscale = !(bool)e.NewValue;
        return button;
    }

    private static void SetIconButtonAction(Button button, ImageMoniker moniker, string label, string? shortcut = null)
    {
        ((CrispImage)button.Content).Moniker = moniker;
        button.ToolTip = shortcut == null ? label : $"{label} ({shortcut})";
        AutomationProperties.SetName(button, label);
    }

    private static Button ResponseActionButton(ImageMoniker moniker, string label)
    {
        var button = IconButton();
        SetIconButtonAction(button, moniker, label);
        button.IsEnabled = false;
        return button;
    }

    private void UpdateExportButtons()
    {
        int tab = Array.FindIndex(responseTabs, item => item?.IsChecked == true);
        string tabName = tab >= 0 ? responseTabs[tab].Content.ToString() : "response tab";
        string copyLabel = $"Copy {tabName} to clipboard";
        if (!copyFeedbackTimer.IsEnabled) copyTab.ToolTip = copyLabel;
        AutomationProperties.SetName(copyTab, copyLabel);
        copyTab.IsEnabled = renderedRow?.Response is { } response && (ODataExportTab)tab switch
        {
            ODataExportTab.Body => renderedRow.BodyAvailable && response.Body.Length != 0,
            ODataExportTab.Headers => response.Headers.Length != 0,
            ODataExportTab.Raw => renderedRow.BodyAvailable && response.Raw.Length != 0,
            ODataExportTab.Assertions => response.Assertions.Count != 0 || response.AssertionResultsEvicted,
            _ => false
        };
        string saveLabel = $"Save {tabName}";
        saveTab.ToolTip = saveLabel;
        AutomationProperties.SetName(saveTab, saveLabel);
        saveTab.IsEnabled = !saving && tab >= 0 && renderedRow is { BodyAvailable: true, DetailsLoaded: true, Response: not null };
        int executed = displayedResult?.Rows.Count(row => row.Response != null) ?? 0;
        saveAllBodies.Visibility = executed > 1 ? Visibility.Visible : Visibility.Collapsed;
        saveAllBodies.IsEnabled = !saving && !coordinator.IsExecuting && executed > 1 &&
            displayedResult!.Rows.Any(row => row.BodyAvailable);
    }

    private async Task CopyTabAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (disposed || !copyTab.IsEnabled || renderedRow?.Response is not { } response) return;
        int tab = Array.FindIndex(responseTabs, item => item?.IsChecked == true);
        string text = (ODataExportTab)tab switch
        {
            ODataExportTab.Body => jsonHost?.TextView.TextSnapshot.GetText() ?? body.Text,
            ODataExportTab.Headers => response.Headers,
            ODataExportTab.Raw => requestInfo.Text,
            ODataExportTab.Assertions => assertionInfo.Text,
            _ => ""
        };
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            ResetCopyFeedback();
            await Community.VisualStudio.Toolkit.VS.MessageBox.ShowErrorAsync("Copy response",
                "The clipboard is unavailable. Try copying the response again.");
            return;
        }

        var image = (CrispImage)copyTab.Content;
        image.BeginAnimation(OpacityProperty, null);
        image.Moniker = KnownMonikers.StatusOK;
        copyTab.ToolTip = "Copied to clipboard";
        copyFeedbackTimer.Stop();
        copyFeedbackTimer.Start();
    }

    private void ResetCopyFeedback(bool fade = false)
    {
        if (!copyFeedbackTimer.IsEnabled) return;
        copyFeedbackTimer.Stop();
        var image = (CrispImage)copyTab.Content;
        image.Moniker = KnownMonikers.Copy;
        copyTab.ToolTip = AutomationProperties.GetName(copyTab);
        if (fade)
        {
            image.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private async Task ExportAsync(bool archive)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var result = displayedResult;
        int tab = Array.FindIndex(responseTabs, item => item?.IsChecked == true);
        if (saving || disposed || result == null || (archive ? !saveAllBodies.IsEnabled : tab < 0 || !saveTab.IsEnabled)) return;
        string documentName = view.TextBuffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument doc)
            ? Path.GetFileNameWithoutExtension(doc.FilePath) ?? "" : "";
        var row = archive ? null : renderedRow;
        if (!archive && row is null) return;
        var exportTab = archive ? ODataExportTab.Body : (ODataExportTab)tab;
        saving = true;
        UpdateExportButtons();
        try
        {
            string name = archive ? ODataResponseExport.SafeName(documentName, "odata", 0) + "-responses.zip" : ODataResponseExport.GetFileName(row!, exportTab);
            string extension = Path.GetExtension(name);
            var dialog = new SaveFileDialog { FileName = name, DefaultExt = extension, AddExtension = true,
                Filter = $"*{extension}|*{extension}|All files (*.*)|*.*" };
            if (dialog.ShowDialog() != true) return;
            int saved = await coordinator.ExportAsync(result, row, exportTab, dialog.FileName);
            if (saved == 0) throw new InvalidOperationException("The selected response is no longer available.");
            int unavailable = archive ? result.Rows.Count(item => item.Response != null) - saved : 0;
            if (!disposed && unavailable > 0)
                await Community.VisualStudio.Toolkit.VS.MessageBox.ShowWarningAsync("Save response bodies",
                    $"{unavailable} response bodies were no longer available and were omitted from the ZIP.");
        }
        catch (Exception ex)
        {
            if (!disposed) await Community.VisualStudio.Toolkit.VS.MessageBox.ShowErrorAsync("Save response", ex.Message);
        }
        finally
        {
            saving = false;
            if (!disposed) UpdateExportButtons();
        }
    }
    public FrameworkElement VisualElement => this;
    public double MarginSize => Visibility == Visibility.Collapsed ? 0 : IsRightLayout ? ActualWidth : ActualHeight;
    public bool Enabled => !disposed;
    public ITextViewMargin? GetTextViewMargin(string name) => name == (IsRightLayout ? "XrmTools.OData.Response.Right" : "XrmTools.OData.Response") ? this : null;
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        copyFeedbackTimer.Stop();
        jsonHost?.Close();
        coordinator.Changed -= CoordinatorChanged;
        session.VariablesChanged -= VariablesChanged;
        configurationNoticeRevision++;
        CloseConfigurationNotice();
        if (ReferenceEquals(session.ConfigurationNoticeOwner, this)) session.ConfigurationNoticeOwner = null;
        session.Dispose();
        view.GotAggregateFocus -= OnViewFocus;
        view.Closed -= Closed;
        DataverseEnvironmentProvider.EnvironmentChanged -= EnvironmentChanged;
        GeneralOptions.Saved -= OptionsSaved;
    }
}

internal sealed class ODataRunConfirmation : XrmTools.Shell.Controls.DialogWindow
{
    public ODataRunConfirmation(DataverseEnvironment environment, int requestCount, string writeList)
    {
        Title = "Run Document";
        Width = 620;
        MinWidth = 500;
        SizeToContent = SizeToContent.Height;
        Padding = new Thickness(24, 12, 24, 12);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var run = new Button { Content = "_Run", Kind = ButtonKind.Accent, MinWidth = 100, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 100, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        run.Click += (_, _) => DialogResult = true;
        footer.Children.Add(run);
        footer.Children.Add(cancel);
        FooterContent = footer;
        var content = new StackPanel();
        content.Children.Add(new XrmTools.Shell.Controls.TextBlock { Text = $"Environment: {environment.Name} · {environment.Url}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        content.Children.Add(new XrmTools.Shell.Controls.TextBlock { Text = $"Requests: {requestCount}", Margin = new Thickness(0, 0, 0, 16) });
        content.Children.Add(new XrmTools.Shell.Controls.TextBlock { Text = "Write methods", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 240,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new XrmTools.Shell.Controls.TextBlock { Text = writeList, TextWrapping = TextWrapping.Wrap }
        });
        content.Children.Add(new XrmTools.Shell.Controls.TextBlock { Text = "Requests run in order and stop on failure. Continue?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) });
        Content = content;
    }
}
