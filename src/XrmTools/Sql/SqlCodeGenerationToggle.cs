#nullable enable
namespace XrmTools.Sql;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Threading;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using XrmTools.Helpers;
using ShellButton = XrmTools.Shell.Controls.Button;
using static XrmTools.Shell.Controls.EditorToolbarButton;

internal sealed class SqlCodeGenerationToggle : IDisposable
{
    private readonly ITextView view;
    private readonly ITextDocument? document;
    private readonly Action<string> showError;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool disposed;

    internal ShellButton Button { get; } = IconButton();

    internal SqlCodeGenerationToggle(ITextView view, ITextDocument? document, Action<string> showError)
    {
        this.view = view;
        this.document = document;
        this.showError = showError;
        Button.Visibility = Visibility.Collapsed;
        ToolTipService.SetShowOnDisabled(Button, true);
        Button.Click += OnClick;
        view.GotAggregateFocus += OnFocus;
        if (document is not null) document.FileActionOccurred += OnFileAction;
    }

    internal void Refresh() => Run(toggle: false);

    private void OnFocus(object sender, EventArgs e) => Refresh();
    private void OnFileAction(object sender, TextDocumentFileActionEventArgs e) => Refresh();
    private void OnClick(object sender, RoutedEventArgs e) => Run(toggle: true);

    private void Run(bool toggle) =>
        ThreadHelper.JoinableTaskFactory.RunAsync(() => UpdateAsync(toggle)).FileAndForget("XrmTools/Sql/CodeGenerationToggle");

    private async Task UpdateAsync(bool toggle)
    {
        await gate.WaitAsync();
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            var path = document?.FilePath;
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) ||
                !string.Equals(Path.GetExtension(path), ".xsql", StringComparison.OrdinalIgnoreCase))
            {
                Button.Visibility = Visibility.Collapsed;
                return;
            }

            var file = await PhysicalFile.FromFileAsync(path);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            if (file?.FindParent(SolutionItemType.Project) is not Project project || !project.IsCapabilityMatch("CSharp"))
            {
                Button.Visibility = Visibility.Collapsed;
                return;
            }

            var generator = await file.GetAttributeAsync("Generator");
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            if (toggle)
            {
                Button.IsEnabled = false;
                var next = SqlCodeGenerationSettings.NextGenerator(generator);
                if (next is not null && project.IsSdkStyle())
                    await PrepareSdkOutputAsync(file, project, path);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (disposed) return;
                var latest = await file.GetAttributeAsync("Generator");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (disposed) return;
                if (!string.Equals(path, document?.FilePath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(generator ?? "", latest ?? "", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The file or its Custom Tool changed. Try again.");
                if (next is null)
                    await RemoveOutputAsync(file, project, path);
                var attribute = project.IsSdkStyle() ? PhysicalFileAttribute.Generator : PhysicalFileAttribute.CustomTool;
                if (!await file.TrySetAttributeAsync(attribute, next ?? string.Empty))
                    throw new InvalidOperationException("Visual Studio could not update the file's Custom Tool.");
                generator = await file.GetAttributeAsync("Generator");
                if (!string.Equals(generator ?? "", next ?? "", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Visual Studio did not retain the requested Custom Tool.");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (disposed) return;
            bool enabled = SqlCodeGenerationSettings.IsEnabled(generator);
            bool available = SqlCodeGenerationSettings.CanToggle(generator);
            SetIconButtonAction(Button, enabled ? KnownMonikers.DisableCode : KnownMonikers.EnableCode,
                !available ? $"Custom Tool is already set to '{generator}'. Clear it to enable SQL code generation." :
                enabled ? "Disable SQL code generation" : "Enable SQL code generation");
            Button.IsEnabled = available;
            Button.Visibility = Visibility.Visible;
        }
        catch (Exception error)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!disposed)
            {
                Button.IsEnabled = false;
                showError($"Unable to update SQL code generation: {error.Message}");
            }
        }
        finally { gate.Release(); }
    }

    private static async Task PrepareSdkOutputAsync(PhysicalFile file, Project project, string path)
    {
        var output = Path.ChangeExtension(path, ".g.cs");
        var outputName = Path.GetFileName(output);
        var lastOutput = await file.GetAttributeAsync("LastGenOutput");
        bool exists = File.Exists(output);
        SqlCodeGenerationSettings.ValidateOutput(outputName, lastOutput, exists);
        if (!exists)
            await FileHelper.AddItemAsync(output, "", file);

        var generated = await PhysicalFile.FromFileAsync(output);
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (generated?.FindParent(SolutionItemType.Project) is not Project generatedProject ||
            !string.Equals(project.FullPath, generatedProject.FullPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Could not find '{outputName}' in the SQL file's project.");
        if (!await generated.TrySetAttributeAsync(PhysicalFileAttribute.AutoGen, true) ||
            !await generated.TrySetAttributeAsync(PhysicalFileAttribute.DesignTime, true) ||
            !await generated.TrySetAttributeAsync(PhysicalFileAttribute.DependentUpon, Path.GetFileName(path)) ||
            !await file.TrySetAttributeAsync(PhysicalFileAttribute.LastGenOutput, outputName))
            throw new InvalidOperationException("Visual Studio could not set the generated file's project metadata.");
    }

    private static async Task RemoveOutputAsync(PhysicalFile file, Project project, string path)
    {
        var output = Path.ChangeExtension(path, ".g.cs");
        var outputName = Path.GetFileName(output);
        var lastOutput = await file.GetAttributeAsync("LastGenOutput");
        await SqlCodeGenerationSettings.RemoveOutputAsync(output, lastOutput, async () =>
        {
            var generated = await PhysicalFile.FromFileAsync(output);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (generated?.FindParent(SolutionItemType.Project) is not Project generatedProject ||
                !string.Equals(project.FullPath, generatedProject.FullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Could not find '{outputName}' in the SQL file's project.");
            return await generated.TryRemoveAsync();
        });

        if (project.IsSdkStyle() &&
            !await file.TrySetAttributeAsync(PhysicalFileAttribute.LastGenOutput, string.Empty))
            throw new InvalidOperationException("Visual Studio could not clear the generated file's project metadata.");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Button.Click -= OnClick;
        view.GotAggregateFocus -= OnFocus;
        if (document is not null) document.FileActionOccurred -= OnFileAction;
    }
}

internal static class SqlCodeGenerationSettings
{
    internal static bool IsEnabled(string? generator) =>
        string.Equals(generator, SqlCodeGenerator.Name, StringComparison.OrdinalIgnoreCase);

    internal static bool CanToggle(string? generator) => string.IsNullOrWhiteSpace(generator) || IsEnabled(generator);

    internal static string? NextGenerator(string? generator)
    {
        if (!CanToggle(generator))
            throw new InvalidOperationException($"Custom Tool is already set to '{generator}'.");
        return IsEnabled(generator) ? null : SqlCodeGenerator.Name;
    }

    internal static void ValidateOutput(string outputName, string? lastOutput, bool exists)
    {
        bool matches = string.Equals(lastOutput, outputName, StringComparison.OrdinalIgnoreCase);
        if (!matches && (!string.IsNullOrWhiteSpace(lastOutput) || exists))
            throw new InvalidOperationException($"'{outputName}' conflicts with an existing generated file or project setting.");
    }

    internal static async Task RemoveOutputAsync(string output, string? lastOutput, Func<Task<bool>> removeProjectItem)
    {
        bool exists = File.Exists(output);
        ValidateOutput(Path.GetFileName(output), lastOutput, exists);
        if (!exists) return;
        if (!await removeProjectItem())
            throw new InvalidOperationException($"Visual Studio could not remove '{Path.GetFileName(output)}' from the project.");
        File.Delete(output);
    }
}
