namespace XrmTools.FetchXml.Margin;

using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Imaging;
using XrmTools.Environments;
using XrmTools.FetchXml.Model;
using XrmTools.Sql;
using XrmTools.Helpers;
using XrmTools.Logging.Compatibility;
using XrmTools.Options;
using XrmTools.Shell.Styles;
using XrmTools.WebApi;
using EditorMarginPlacement = XrmTools.Shell.Controls.EditorMarginPlacement;
using ShellButton = XrmTools.Shell.Controls.Button;
using ShellReadOnlyCodeView = XrmTools.Shell.Controls.ReadOnlyCodeView;
using ShellContextMenu = XrmTools.Shell.Controls.ContextMenu;
using ShellDataGrid = XrmTools.Shell.Controls.DataGrid;
using ShellDataGridTextColumn = XrmTools.Shell.Controls.DataGridTextColumn;
using ShellMenuItem = XrmTools.Shell.Controls.MenuItem;
using ShellProgressControl = XrmTools.Shell.Controls.ProgressControl;
using ShellTextBlock = XrmTools.Shell.Controls.TextBlock;
using static XrmTools.Shell.Controls.EditorToolbarButton;

internal class BrowserMargin : DockPanel, IDisposable
{
    private readonly FetchXmlQueryService? queries;
    private readonly FetchXmlDocument? document;
    private readonly Func<SqlEditorInput, int, CancellationToken, Task<FetchXmlRun>>? startSql;
    private readonly Func<SqlEditorInput, bool, CancellationToken, Task<string>>? previewSql;
    private readonly SqlCodeGenerationToggle? codeGenerationToggle;
    private CancellationTokenSource? activePreview;
    private bool hasSqlPreview;
    private ShellReadOnlyCodeView? fetchXmlPreview;
    private ShellButton? fetchXmlPreviewButton;
    private readonly string? fileName;
    private readonly ITextView textView;
    private readonly Dictionary<DataGridColumn, int> columnIndexes = [];
    private readonly Thumb splitter = new();
    private ShellDataGrid resultsGrid = null!;
    private ShellTextBlock statusText = null!;
    private ShellButton actionButton = null!;
    private FetchXmlResultActions resultActions = null!;
    private ShellProgressControl progressIndicator = null!;
    private CancellationTokenSource? activeFetchCts;
    private Guid? activeRequestId;
    private bool isDisposed;
    private bool keyboardScopeAttached;
    private CancellationTokenSource? pendingFetchCts;
    private Border statusBadge = null!;
    private TextBlock statusLabel = null!;
    private TextBox errorDetails = null!;
    private FetchXmlResultSet? displayedResults;
    private FetchXmlRun? displayedRun;
    private StackPanel pager = null!;
    private ShellButton previousPage = null!;
    private ShellButton nextPage = null!;
    private ShellTextBlock pageLabel = null!;
    private bool isExplicitExecution;
    private bool explicitlyShown;
    private bool previewEnabled = FetchXmlOptions.Instance.EnableFetchXmlPreviewWindow;
    internal EditorMarginPlacement Placement { get; }
    internal bool IsExecuting => activeFetchCts is { IsCancellationRequested: false };
    internal event EventHandler? ExecutionStateChanged;

    public BrowserMargin(ITextView textView, FetchXmlQueryService queries, ILogger logger)
        : this(textView, queries, textView.TextBuffer.GetFetchXmlDocument(logger), null, null, null)
    { }

    internal BrowserMargin(ITextView textView, ITextDocument? sqlDocument,
        Func<SqlEditorInput, int, CancellationToken, Task<FetchXmlRun>> startSql,
        Func<SqlEditorInput, bool, CancellationToken, Task<string>> previewSql)
        : this(textView, null, null, sqlDocument, startSql, previewSql)
    { }

    private BrowserMargin(ITextView textView, FetchXmlQueryService? queries, FetchXmlDocument? document,
        ITextDocument? sqlDocument, Func<SqlEditorInput, int, CancellationToken, Task<FetchXmlRun>>? startSql,
        Func<SqlEditorInput, bool, CancellationToken, Task<string>>? previewSql)
    {
        this.queries = queries;
        this.textView = textView ?? throw new ArgumentNullException(nameof(textView));
        this.document = document;
        this.startSql = startSql;
        this.previewSql = previewSql;
        fileName = document?.FileName ?? sqlDocument?.FilePath;
        if (startSql is not null)
            codeGenerationToggle = new SqlCodeGenerationToggle(textView, sqlDocument, ShowCodeGenerationError);

        Visibility = document is null || previewEnabled ? Visibility.Visible : Visibility.Collapsed;
        SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);

        Placement = new EditorMarginPlacement(this,
            document is not null && FetchXmlOptions.Instance.PreviewWindowLocation == FetchXmlPreviewLocation.Vertical, ConfigureLayout);
        CreateMarginControls(CreateResultsView());
        ConfigureLayout(Placement.IsRight);

        textView.Closed += OnViewClosed;
        textView.GotAggregateFocus += OnViewFocus;
        AttachKeyboardScope();
        var layoutMenu = new ShellContextMenu();
        Placement.AddMoveCommand(layoutMenu);
        ContextMenu = layoutMenu;
        if (document is not null)
        {
            Loaded += OnLoaded;
            document.Parsed += UpdateResults;
            FetchXmlOptions.Saved += OptionsSaved;
        }
        else
        {
            textView.TextBuffer.Changed += SqlTextChanged;
            DataverseEnvironmentProvider.EnvironmentChanged += SqlEnvironmentChanged;
            codeGenerationToggle?.Refresh();
        }
    }

    internal bool Enabled => !isDisposed;

    private void OnViewClosed(object sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (isDisposed) return;

        isDisposed = true;
        Loaded -= OnLoaded;
        textView.GotAggregateFocus -= OnViewFocus;
        textView.Closed -= OnViewClosed;
        if (document is not null) document.Parsed -= UpdateResults;
        FetchXmlOptions.Saved -= OptionsSaved;
        if (document is null)
        {
            textView.TextBuffer.Changed -= SqlTextChanged;
            DataverseEnvironmentProvider.EnvironmentChanged -= SqlEnvironmentChanged;
        }
        resultsGrid.Sorting -= ResultsGridSorting;
        actionButton.Click -= ActionButtonClick;
        resultActions.CancelExport();
        fetchXmlPreview?.Dispose();
        codeGenerationToggle?.Dispose();

        activePreview?.Cancel();
        activeFetchCts?.Cancel();
        pendingFetchCts?.Cancel();
        activeFetchCts = null;
        activeRequestId = null;
    }

    public async Task RefreshAsync()
    {
        var options = await FetchXmlOptions.GetLiveInstanceAsync();
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

        if (isDisposed) return;
        if (previewEnabled != options.EnableFetchXmlPreviewWindow) explicitlyShown = false;
        previewEnabled = options.EnableFetchXmlPreviewWindow;
        Visibility = previewEnabled || explicitlyShown ? Visibility.Visible : Visibility.Collapsed;
    }

    public void TriggerFetch(bool immediate = true) => ScheduleFetch(immediate ? 0 : 350);

    private FrameworkElement CreateResultsView()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var toolbar = new DockPanel { Margin = Spacings.S };
        statusText = new ShellTextBlock
        {
            Text = "Time: -- · Records: --",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, ShellColors.TextFillPrimaryBrushKey);
        actionButton = IconButton();
        SetExecuteButton();
        actionButton.Click += ActionButtonClick;
        DockPanel.SetDock(actionButton, Dock.Right);
        resultActions = new FetchXmlResultActions(CaptureResults, () => displayedRun, fileName);
        DockPanel.SetDock(resultActions, Dock.Right);

        progressIndicator = new ShellProgressControl
        {
            Height = Sizes.IconS,
            Width = Sizes.IconS,
            IsRunning = false,
            Kind = ProgressKind.RingIndeterminate,
            Margin = Spacings.LeftS,
            RingDiameter = Sizes.IconS,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        DockPanel.SetDock(progressIndicator, Dock.Right);

        toolbar.Children.Add(resultActions);
        toolbar.Children.Add(actionButton);
        toolbar.Children.Add(progressIndicator);
        if (previewSql is not null)
        {
            fetchXmlPreviewButton = AddPreviewButton("View FetchXML", explain: false);
            AddPreviewButton("Explain", explain: true);
            if (codeGenerationToggle is not null)
            {
                DockPanel.SetDock(codeGenerationToggle.Button, Dock.Right);
                toolbar.Children.Add(codeGenerationToggle.Button);
            }
        }
        statusLabel = new TextBlock { FontWeight = FontWeights.SemiBold };
        statusBadge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Child = statusLabel };
        DockPanel.SetDock(statusBadge, Dock.Left);
        toolbar.Children.Add(statusBadge);
        toolbar.Children.Add(statusText);
        SetStatus("Ready", 0);
        root.Children.Add(toolbar);

        errorDetails = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0), Margin = Spacings.S, MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        errorDetails.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        errorDetails.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        Grid.SetRow(errorDetails, 1);
        root.Children.Add(errorDetails);

        resultsGrid = new ShellDataGrid
        {
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserReorderColumns = true,
            CanUserResizeColumns = true,
            CanUserResizeRows = false,
            CanUserSortColumns = true,
            ClipboardCopyMode = DataGridClipboardCopyMode.IncludeHeader,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsReadOnly = true,
            SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        resultsGrid.SetResourceReference(Control.ForegroundProperty, ShellColors.TextFillPrimaryBrushKey);
        resultsGrid.Sorting += ResultsGridSorting;
        resultsGrid.ContextMenu = CreateResultsContextMenu();
        Grid.SetRow(resultsGrid, 2);
        root.Children.Add(resultsGrid);
        var pageControls = CreatePager();
        Grid.SetRow(pageControls, 3);
        root.Children.Add(pageControls);
        Grid.SetRow(resultActions.ExportProgress, 4);
        root.Children.Add(resultActions.ExportProgress);

        return root;

        ShellButton AddPreviewButton(string label, bool explain)
        {
            var button = new ShellButton { Content = label, Kind = ButtonKind.Subtle };
            button.Click += (_, _) => ThreadHelper.JoinableTaskFactory.RunAsync(() => PreviewSqlAsync(explain))
                .FileAndForget("XrmTools/Sql/Preview");
            DockPanel.SetDock(button, Dock.Right);
            toolbar.Children.Add(button);
            return button;
        }
    }

    private FrameworkElement CreatePager()
    {
        pager = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = Spacings.S, Visibility = Visibility.Collapsed,
        };
        previousPage = IconButton();
        SetIconButtonAction(previousPage, KnownMonikers.Previous, "Previous page");
        previousPage.Click += (_, _) => Navigate(-1);
        nextPage = IconButton();
        SetIconButtonAction(nextPage, KnownMonikers.Next, "Next page");
        nextPage.Click += (_, _) => Navigate(1);
        pageLabel = new ShellTextBlock { Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        pageLabel.SetResourceReference(TextBlock.ForegroundProperty, ShellColors.TextFillPrimaryBrushKey);
        pager.Children.Add(previousPage);
        pager.Children.Add(pageLabel);
        pager.Children.Add(nextPage);
        return pager;
    }

    private void Navigate(int direction)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var run = displayedRun;
        if (isDisposed || activeFetchCts is not null || run is null ||
            !(direction < 0 ? run.HasPrevious : run.HasNext)) return;
        pendingFetchCts?.Cancel();
        int page = run.CurrentPage + direction;
        ThreadHelper.JoinableTaskFactory.RunAsync(() => ExecuteAndRenderAsync(CancellationToken.None, false, run, page))
            .FileAndForget("XrmTools/FetchXml/Page");
    }

    private void UpdatePager()
    {
        if (displayedRun is not { } run || displayedResults is not { } results) return;
        pager.Visibility = run.HasPrevious || run.HasNext ? Visibility.Visible : Visibility.Collapsed;
        pageLabel.Text = $"Page {run.CurrentPage:N0} | {results.Rows.Count:N0} rows";
        previousPage.IsEnabled = activeFetchCts is null && run.HasPrevious;
        nextPage.IsEnabled = activeFetchCts is null && run.HasNext;
    }

    private ShellContextMenu CreateResultsContextMenu()
    {
        var menu = new ShellContextMenu();
        menu.Items.Add(new ShellMenuItem
        {
            Header = "Copy selected rows",
            Command = ApplicationCommands.Copy,
            CommandTarget = resultsGrid,
        });
        Placement.AddMoveCommand(menu);
        return menu;
    }

    private void OnViewFocus(object sender, EventArgs e) => AttachKeyboardScope();

    private void AttachKeyboardScope()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!keyboardScopeAttached)
            keyboardScopeAttached = EditorCommandRouting.TryAttachKeyboardScope(textView,
                document is null ? PackageGuids.SqlKeyboardScope : PackageGuids.FetchXmlKeyboardScope);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (FetchXmlOptions.Instance.RunQueryOnDocumentOpen)
        {
            ScheduleFetch(200);
        }
    }

    private void SetExecuteButton()
    {
        if (document is null) SetIconButtonAction(actionButton, KnownMonikers.Play, "Execute Dataverse SQL", "Ctrl+Shift+E");
        else SetIconButtonAction(actionButton, KnownMonikers.Play, "Execute query", "Ctrl+Shift+E");
    }

    private SqlEditorInput CaptureSqlText()
    {
        if (textView.Selection.IsEmpty)
            return new(textView.TextDataModel.DocumentBuffer.CurrentSnapshot.GetText());

        var selection = textView.Selection.StreamSelectionSpan.SnapshotSpan;
        var line = selection.Start.GetContainingLine();
        return new(selection.GetText(), line.LineNumber, selection.Start.Position - line.Start.Position);
    }

    private void SqlTextChanged(object sender, Microsoft.VisualStudio.Text.TextContentChangedEventArgs args) =>
        InvalidateSqlPreview("The query changed. Refresh the preview.");

    private void SqlEnvironmentChanged(DataverseEnvironment environment) =>
        InvalidateSqlPreview("The environment changed. Refresh the preview.");

    private void InvalidateSqlPreview(string message)
    {
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (isDisposed || !hasSqlPreview) return;
            activePreview?.Cancel();
            hasSqlPreview = false;
            HideFetchXmlPreview();
            errorDetails.Text = message;
            errorDetails.Visibility = Visibility.Visible;
        }).FileAndForget("XrmTools/Sql/InvalidatePreview");
    }

    private async Task PreviewSqlAsync(bool explain)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (isDisposed || IsExecuting || previewSql is null) return;
        if (!explain && fetchXmlPreview is { Visibility: Visibility.Visible })
        {
            HideFetchXmlPreview();
            hasSqlPreview = false;
            return;
        }
        activePreview?.Cancel();
        HideFetchXmlPreview();
        using var request = new CancellationTokenSource();
        activePreview = request;
        hasSqlPreview = true;
        var snapshot = textView.TextSnapshot;
        var source = CaptureSqlText();
        try
        {
            errorDetails.Text = explain ? "Preparing execution plan..." : "Preparing FetchXML...";
            errorDetails.Visibility = Visibility.Visible;
            var preview = await previewSql(source, explain, request.Token);
            if (isDisposed || activePreview != request || request.IsCancellationRequested) return;
            if (snapshot != textView.TextSnapshot)
                errorDetails.Text = "The query changed. Refresh the preview.";
            else if (explain)
                errorDetails.Text = preview;
            else
                ShowFetchXmlPreview(preview);
        }
        catch (OperationCanceledException)
        {
            if (!isDisposed && activePreview == request && !request.IsCancellationRequested)
                errorDetails.Text = "Preview canceled.";
        }
        catch (Exception error)
        {
            if (!isDisposed && activePreview == request && !request.IsCancellationRequested)
                errorDetails.Text = error.Message;
        }
        finally
        {
            if (activePreview == request) activePreview = null;
        }
    }

    private void ShowFetchXmlPreview(string xml)
    {
        if (fetchXmlPreview is null)
        {
            fetchXmlPreview = new ShellReadOnlyCodeView
            {
                ContentType = FetchXmlPreviewContentType.Name,
                TextWrapping = TextWrapping.NoWrap,
                Height = 140,
                Margin = Spacings.S,
                Visibility = Visibility.Collapsed
            };
            Grid.SetRow(fetchXmlPreview, 1);
            ((Grid)errorDetails.Parent).Children.Add(fetchXmlPreview);
        }
        fetchXmlPreview.Text = xml;
        errorDetails.Clear();
        errorDetails.Visibility = Visibility.Collapsed;
        fetchXmlPreview.Visibility = Visibility.Visible;
        if (fetchXmlPreviewButton is not null) fetchXmlPreviewButton.Content = "Hide FetchXML";
    }

    private void HideFetchXmlPreview()
    {
        if (fetchXmlPreview is null) return;
        fetchXmlPreview.Visibility = Visibility.Collapsed;
        fetchXmlPreview.Text = "";
        if (fetchXmlPreviewButton is not null) fetchXmlPreviewButton.Content = "View FetchXML";
    }

    private void ActionButtonClick(object sender, RoutedEventArgs e) => ExecuteOrCancel();

    internal void ExecuteOrCancel()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (isDisposed) return;
        explicitlyShown = true;
        Visibility = Visibility.Visible;
        if (IsExecuting)
        {
            pendingFetchCts?.Cancel();
            activeFetchCts?.Cancel();
            return;
        }
        ScheduleFetch(0, promptForParameters: true);
    }

    private void OptionsSaved(FetchXmlOptions options) => RefreshAsync().FireAndForget();

    private void UpdateResults(FetchXmlDocument parsedDocument)
    {
        if (!parsedDocument.IsParsing && FetchXmlOptions.Instance.EnableFetchXmlPreviewWindow && FetchXmlOptions.Instance.FetchXmlExecution == FetchXmlExecutionMode.OnChange)
        {
            ScheduleFetch();
        }
    }

    private void ScheduleFetch(int delayMilliseconds = 350, bool promptForParameters = false)
    {
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (isDisposed || (isExplicitExecution && !promptForParameters)) return;
            pendingFetchCts?.Cancel();
            var pending = new CancellationTokenSource();
            pendingFetchCts = pending;
            try
            {
                await Task.Delay(delayMilliseconds, pending.Token);
                await ExecuteAndRenderAsync(pending.Token, promptForParameters);
            }
            catch (OperationCanceledException) { }
            finally
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ReferenceEquals(pendingFetchCts, pending)) pendingFetchCts = null;
                pending.Dispose();
            }
        }).FileAndForget("XrmTools/FetchXml/Execute");
    }

    private async Task ExecuteAndRenderAsync(CancellationToken debounceToken, bool promptForParameters,
        FetchXmlRun? run = null, int page = 0)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (isDisposed) return;
        debounceToken.ThrowIfCancellationRequested();
        activeFetchCts?.Cancel();
        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(debounceToken);
        activeFetchCts = executionCts;
        isExplicitExecution = promptForParameters || run is not null;
        var cancellationToken = executionCts.Token;
        activePreview?.Cancel();
        hasSqlPreview = false;
        HideFetchXmlPreview();
        var queryText = run is null && startSql is null ? textView.TextSnapshot.GetText() : null;
        var sqlInput = run is null && startSql is not null ? CaptureSqlText() : default;
        int pageSize = FetchXmlOptions.Instance.PageSize;
        var requestId = Guid.NewGuid();
        activeRequestId = requestId;

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        SetLoading(true);
        UpdatePager();

        var stopwatch = Stopwatch.StartNew();
        FetchXmlResultSet? resultSet = null;
        Exception? error = null;
        try
        {
            if (run is null)
            {
                if (startSql is not null)
                    run = await startSql(sqlInput, pageSize, cancellationToken).ConfigureAwait(false);
                else
                {
                    var query = await Task.Run(() => FetchXmlExecutionInput.ParseAsync(queryText!, cancellationToken,
                        promptForParameters ? PromptForParametersAsync : null), cancellationToken).ConfigureAwait(false);
                    run = await queries!.StartAsync(query, pageSize, cancellationToken).ConfigureAwait(false);
                }
                page = run.FirstPage;
            }

            var result = await Task.Run(() => run.ReadAsync(page, cancellationToken), cancellationToken).ConfigureAwait(false);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (activeRequestId == requestId && !isDisposed)
            {
                run.Show(page, result);
                resultSet = result.Rows;
            }
        }
        catch (OperationCanceledException)
        {
            executionCts.Cancel();
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var isCurrent = activeRequestId == requestId;
            if (isCurrent && !isDisposed)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    SetStatus("Canceled", 0);
                    statusText.Text = displayedResults is not null ? "Previous results retained." : "Query canceled.";
                }
                else if (error is not null)
                {
                    ShowError(error is ServiceException serviceError ? serviceError.ODataError?.Error?.Message ?? error.Message : error.Message);
                }
                else if (run is not null && resultSet is not null)
                {
                    displayedRun = run;
                    ShowResult(resultSet, stopwatch.ElapsedMilliseconds, run.HasNext);
                    if (run.EnvironmentName is { } environment)
                        statusText.Text = environment + " | " + statusText.Text;
                }
                else
                {
                    ShowError("The query did not return a result.");
                }
                activeFetchCts = null;
                isExplicitExecution = false;
                SetLoading(false);
                UpdatePager();
                activeRequestId = null;
            }
        }
    }

    private async Task<IReadOnlyDictionary<(string Name, bool IsElementParameter), string>?> PromptForParametersAsync(
        IReadOnlyList<FetchParameter> parameters, CancellationToken cancellationToken)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var dialog = new FetchXmlParameterDialog(parameters);
        return dialog.ShowModal() == true ? dialog.GetOverrides() : null;
    }

    internal static DataTemplate CreateResultHeaderTemplate()
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding());
        return new DataTemplate { VisualTree = text };
    }

    private void ShowResult(FetchXmlResultSet resultSet, long elapsedMilliseconds, bool moreRecords)
    {
        columnIndexes.Clear();
        resultsGrid.ItemsSource = null;
        resultsGrid.Columns.Clear();

        var headerTemplate = CreateResultHeaderTemplate();
        foreach (var resultColumn in resultSet.Columns)
        {
            var valuePath = $"[{resultColumn.Index}]";
            var displayPath = nameof(FetchXmlResultRow.DisplayValues) + valuePath;
            const string nullLabel = "<NULL>";
            var elementStyle = new Style(typeof(ShellTextBlock));
            elementStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
            elementStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            elementStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty,
                new Binding(displayPath) { TargetNullValue = nullLabel }));

            var gridColumn = new ShellDataGridTextColumn
            {
                Header = resultColumn.Name,
                HeaderTemplate = headerTemplate,
                Binding = new Binding(displayPath)
                {
                    Converter = SingleLineTextConverter.Instance,
                    TargetNullValue = nullLabel,
                    Mode = BindingMode.OneWay,
                },
                ClipboardContentBinding = new Binding(valuePath) { Mode = BindingMode.OneWay },
                ElementStyle = elementStyle,
                IsReadOnly = true,
                MinWidth = 80,
                SortMemberPath = resultColumn.Index.ToString(CultureInfo.InvariantCulture),
                Width = new DataGridLength(160),
            };
            resultsGrid.Columns.Add(gridColumn);
            columnIndexes.Add(gridColumn, resultColumn.Index);
        }

        resultsGrid.ItemsSource = resultSet.Rows;
        displayedResults = resultSet;
        resultActions.UpdateAvailability(resultSet.Rows.Count > 0 && resultSet.Columns.Count > 0);
        SetStatus("Success", 200);
        statusText.Text = $"Records: {resultSet.Rows.Count:N0} | Time: {elapsedMilliseconds:N0} ms"
            + (moreRecords ? " | More records available" : string.Empty);
    }

    private FetchXmlResultExport? CaptureResults()
    {
        if (isDisposed || displayedResults is not { Rows.Count: > 0, Columns.Count: > 0 } results)
            return null;

        var columns = resultsGrid.Columns.OrderBy(column => column.DisplayIndex)
            .Select(column => results.Columns[columnIndexes[column]]).ToArray();
        return new FetchXmlResultExport(columns, resultsGrid.Items.OfType<FetchXmlResultRow>().ToArray());
    }

    private void ShowError(string message)
    {
        SetStatus("Error", 500);
        statusText.Text = displayedResults is not null ? "Previous results retained." : "Query failed.";
        errorDetails.Text = message;
        errorDetails.Visibility = Visibility.Visible;
    }

    private void ShowCodeGenerationError(string message)
    {
        SetStatus("Error", 500);
        statusText.Text = "Code generation setting failed.";
        errorDetails.Text = message;
        errorDetails.Visibility = Visibility.Visible;
    }

    private void SetStatus(string label, int code)
    {
        statusLabel.Text = label;
        statusBadge.Background = SystemParameters.HighContrast ? SystemColors.HighlightBrush :
            new SolidColorBrush(code >= 400 ? Color.FromRgb(205, 51, 51) :
                code >= 200 ? Color.FromRgb(46, 139, 87) : Color.FromRgb(128, 128, 128));
        statusLabel.Foreground = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Brushes.White;
    }

    private void SetLoading(bool loading)
    {
        if (loading)
        {
            SetStatus("Running", 0);
            statusText.Text = displayedResults is not null ? "Executing query · Previous results retained." : "Executing query…";
            errorDetails.Clear();
            errorDetails.Visibility = Visibility.Collapsed;
        }
        progressIndicator.IsRunning = loading;
        progressIndicator.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (loading) SetIconButtonAction(actionButton, KnownMonikers.Stop, "Cancel query");
        else SetExecuteButton();
        ExecutionStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResultsGridSorting(object sender, DataGridSortingEventArgs e)
    {
        if (!columnIndexes.TryGetValue(e.Column, out var columnIndex)) return;

        e.Handled = true;
        var direction = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;

        foreach (var column in resultsGrid.Columns)
        {
            column.SortDirection = null;
        }

        if (CollectionViewSource.GetDefaultView(resultsGrid.ItemsSource) is ListCollectionView view)
        {
            view.CustomSort = new FetchXmlResultRowComparer(columnIndex, direction);
        }
        e.Column.SortDirection = direction;
    }

    private void CreateMarginControls(FrameworkElement content)
    {
        var template = new ControlTemplate(typeof(Thumb));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetResourceReference(Border.BackgroundProperty, ShellColors.ControlStrokeDefaultBrushKey);
        template.VisualTree = border;
        splitter.Template = template;
        splitter.DragDelta += (_, e) =>
        {
            if (Placement.IsRight) Width = Math.Max(150, Math.Min(1600, Width - e.HorizontalChange));
            else Height = Math.Max(100, Math.Min(800, Height - e.VerticalChange));
        };
        splitter.DragCompleted += (_, _) =>
        {
            if (document is null) return;
            if (Placement.IsRight) FetchXmlOptions.Instance.FetchXmlPreviewWindowWidth = (int)Width;
            else FetchXmlOptions.Instance.FetchXmlPreviewWindowHeight = (int)Height;
            FetchXmlOptions.Instance.Save();
        };
        Children.Add(splitter);
        Children.Add(content);
    }

    private void ConfigureLayout(bool onRight)
    {
        var options = FetchXmlOptions.Instance;
        MinWidth = onRight ? 150 : 0;
        MinHeight = onRight ? 0 : 100;
        Width = onRight ? Math.Max(150, options.FetchXmlPreviewWindowWidth) : double.NaN;
        Height = onRight ? double.NaN : Math.Max(100, options.FetchXmlPreviewWindowHeight);
        splitter.Width = onRight ? 5 : double.NaN;
        splitter.Height = onRight ? double.NaN : 5;
        splitter.Cursor = onRight ? Cursors.SizeWE : Cursors.SizeNS;
        SetDock(splitter, onRight ? Dock.Left : Dock.Top);
    }

    private sealed class SingleLineTextConverter : IValueConverter
    {
        public static SingleLineTextConverter Instance { get; } = new();

        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string text) return value;
            return text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
