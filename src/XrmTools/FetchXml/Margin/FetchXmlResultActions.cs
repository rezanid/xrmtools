#nullable enable
namespace XrmTools.FetchXml.Margin;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using XrmTools.Shell.Styles;
using ContextMenu = XrmTools.Shell.Controls.ContextMenu;
using DropDownButton = XrmTools.Shell.Controls.DropDownButton;
using MenuItem = XrmTools.Shell.Controls.MenuItem;
using Button = XrmTools.Shell.Controls.Button;
using ProgressControl = XrmTools.Shell.Controls.ProgressControl;
using Separator = XrmTools.Shell.Controls.Separator;
using TextBlock = XrmTools.Shell.Controls.TextBlock;
using static XrmTools.Shell.Controls.EditorToolbarButton;

internal sealed class FetchXmlResultActions : StackPanel
{
    private static readonly ExportChoice Csv = new(FetchXmlExportFormat.Csv, "CSV", ".csv");
    private static readonly ExportChoice[] Choices =
    [
        Csv,
        new(FetchXmlExportFormat.Json, "JSON", ".json"),
        new(FetchXmlExportFormat.Markdown, "Markdown", ".md"),
    ];

    private readonly Func<FetchXmlResultExport?> capture;
    private readonly Func<FetchXmlRun?> captureRun;
    private readonly string fileName;
    private readonly List<Control> pageControls = [];
    private readonly TextBlock exportLabel = new();
    private readonly ProgressControl exportBar = new() { Kind = ProgressKind.BarIndeterminate, Height = 4 };
    private readonly Button cancelExport = new() { Content = "Cancel", Kind = ButtonKind.Subtle };
    private CancellationTokenSource? exportCancellation;
    private bool closed;
    private bool hasRows;
    private bool busy;

    internal FetchXmlResultActions(Func<FetchXmlResultExport?> capture, Func<FetchXmlRun?> captureRun, string? documentName)
    {
        this.capture = capture;
        this.captureRun = captureRun;
        var stem = Path.GetFileNameWithoutExtension(documentName);
        fileName = (string.IsNullOrWhiteSpace(stem) ? "fetchxml" : stem) + "-results";
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        Children.Add(CreateSplitButton(KnownMonikers.Copy, "Copy", CopyAsync));
        Children.Add(CreateSplitButton(KnownMonikers.Save, "Save", SaveAsync, true));
        UpdateAvailability(hasRows: false);

        var exportStatus = new DockPanel();
        DockPanel.SetDock(cancelExport, Dock.Right);
        exportStatus.Children.Add(cancelExport);
        exportLabel.VerticalAlignment = VerticalAlignment.Center;
        exportLabel.SetResourceReference(TextBlock.ForegroundProperty, ShellColors.TextFillPrimaryBrushKey);
        exportStatus.Children.Add(exportLabel);
        var progress = new StackPanel { Margin = Spacings.S, Visibility = Visibility.Collapsed };
        progress.Children.Add(exportStatus);
        progress.Children.Add(exportBar);
        cancelExport.Click += (_, _) =>
        {
            cancelExport.IsEnabled = false;
            exportCancellation?.Cancel();
        };
        ExportProgress = progress;
    }

    internal FrameworkElement ExportProgress { get; }

    internal void CancelExport()
    {
        closed = true;
        exportCancellation?.Cancel();
    }

    internal void UpdateAvailability(bool hasRows)
    {
        this.hasRows = hasRows;
        foreach (var control in pageControls) control.IsEnabled = hasRows;
        IsEnabled = !closed && !busy && (hasRows || captureRun() is not null);
    }

    private FrameworkElement CreateSplitButton(ImageMoniker icon, string action,
        Func<FetchXmlResultExport, ExportChoice, Task> execute, bool includeFullExport = false)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 0) };
        var primary = IconButton();
        primary.Margin = new Thickness(0);
        primary.CornerRadius = new CornerRadius(4, 0, 0, 4);
        SetIconButtonAction(primary, icon, $"{action} current page as CSV");
        primary.Click += async (_, _) => await RunAsync(action, Csv, execute);
        pageControls.Add(primary);

        var menu = new ContextMenu();
        foreach (var choice in Choices)
        {
            var item = new MenuItem { Header = choice.Label };
            item.Click += async (_, _) => await RunAsync(action, choice, execute);
            menu.Items.Add(item);
            pageControls.Add(item);
        }
        if (includeFullExport)
        {
            menu.Items.Add(new Separator());
            var all = new MenuItem { Header = "Save all results" };
            foreach (var choice in Choices)
            {
                var item = new MenuItem { Header = choice.Label + "…" };
                item.Click += async (_, _) => await SaveAllAsync(choice);
                all.Items.Add(item);
            }
            menu.Items.Add(all);
        }

        string label = includeFullExport ? "Save page or all results" : "Copy current page in another format";
        var arrow = new DropDownButton
        {
            DropDown = menu, Kind = ButtonKind.Subtle, ShowDropDownGlyph = true,
            Width = 18, MinWidth = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(0, 4, 4, 0),
            ToolTip = label,
        };
        AutomationProperties.SetName(arrow, label);
        if (!includeFullExport) pageControls.Add(arrow);
        group.Children.Add(primary);
        group.Children.Add(arrow);
        return group;
    }

    private async Task RunAsync(string action, ExportChoice choice, Func<FetchXmlResultExport, ExportChoice, Task> execute)
    {
        if (closed || busy || capture() is not { } result) return;
        busy = true;
        UpdateAvailability(hasRows);
        try
        {
            await execute(result, choice);
        }
        catch (ExternalException) when (action == "Copy")
        {
            await VS.MessageBox.ShowErrorAsync("Copy FetchXML results", "The clipboard is unavailable. Try copying the results again.");
        }
        catch (Exception ex)
        {
            await VS.MessageBox.ShowErrorAsync($"{action} FetchXML results", ex.Message);
        }
        finally
        {
            busy = false;
            UpdateAvailability(hasRows);
        }
    }

    private static async Task CopyAsync(FetchXmlResultExport result, ExportChoice choice)
    {
        var text = await Task.Run(() => result.GetText(choice.Format));
        Clipboard.SetText(text);
        await VS.StatusBar.ShowMessageAsync($"FetchXML results copied as {choice.Label}.");
    }

    private async Task SaveAsync(FetchXmlResultExport result, ExportChoice choice)
    {
        if (ChooseDestination(choice, false) is not { } destination) return;
        await Task.Run(() => result.Save(destination, choice.Format));
        await VS.StatusBar.ShowMessageAsync($"FetchXML page saved as {choice.Label}.");
    }

    private async Task SaveAllAsync(ExportChoice choice)
    {
        if (closed || busy || captureRun() is not { } run) return;
        busy = true;
        UpdateAvailability(hasRows);
        try
        {
            if (ChooseDestination(choice, true) is not { } destination || closed) return;
            using var cancellation = new CancellationTokenSource();
            exportCancellation = cancellation;
            exportLabel.Text = "Exporting FetchXML rows…";
            cancelExport.IsEnabled = true;
            ExportProgress.Visibility = Visibility.Visible;
            exportBar.IsRunning = true;
            var progress = new Progress<long>(rows =>
            {
                if (ReferenceEquals(exportCancellation, cancellation) && !closed)
                    exportLabel.Text = $"{rows:N0} rows exported";
            });
            try
            {
                await Task.Run(() => FetchXmlResultExport.SaveAllAsync(destination, choice.Format, run, progress, cancellation.Token));
                if (!closed) await VS.StatusBar.ShowMessageAsync($"All FetchXML results saved as {choice.Label}.");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (!closed) await VS.StatusBar.ShowMessageAsync("FetchXML export canceled.");
            }
            finally
            {
                exportCancellation = null;
                exportBar.IsRunning = false;
                ExportProgress.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            if (!closed) await VS.MessageBox.ShowErrorAsync("Save all FetchXML results", ex.Message);
        }
        finally
        {
            busy = false;
            UpdateAvailability(hasRows);
        }
    }

    private string? ChooseDestination(ExportChoice choice, bool all)
    {
        var dialog = new SaveFileDialog
        {
            FileName = fileName + (all ? "-all" : "") + choice.Extension,
            DefaultExt = choice.Extension,
            AddExtension = true,
            Filter = $"{choice.Label} (*{choice.Extension})|*{choice.Extension}",
            Title = all ? "Save all FetchXML results" : "Save current FetchXML page",
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private sealed record ExportChoice(FetchXmlExportFormat Format, string Label, string Extension);
}
