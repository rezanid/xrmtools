#nullable enable
namespace XrmTools.Commands;

using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;
using XrmTools.Helpers;
using XrmTools.Logging.Compatibility;
using XrmTools.Resources;

[Command(PackageGuids.XrmToolsCmdSetIdString, PackageIds.NewFetchXmlFileCmdId)]
internal sealed class NewFetchXmlFileCommand : BaseCommand<NewFetchXmlFileCommand>
{
    private const string content = """
<?xml version="1.0" encoding="utf-8" ?>
<fetch>
  <entity name="account">
  </entity>
</fetch>
""";
    [Import]
    public ILogger<NewFetchXmlFileCommand>? Logger { get; set; }

    protected override async Task InitializeCompletedAsync()
    {
        Command.Supported = false;
        var componentModel = await Package.GetServiceAsync<SComponentModel, IComponentModel>().ConfigureAwait(false);
        componentModel?.DefaultCompositionService.SatisfyImportsOnce(this);
        EnsureDependencies();
    }

    protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
    {
        var proj = await VS.Solutions.GetActiveProjectAsync();
        if (proj == null)
        {
            await VS.MessageBox.ShowErrorAsync(
                Vsix.Name,
                "Could not determine the active project. Select a file or folder in Solution Explorer and try again.");
            return;
        }
        var activeItem = await FileHelper.FindActiveItemAsync();

        await FileHelper.AddItemAsync(GenerateUniqueFilename, content, activeItem ?? proj, selectItem: true);
    }

    protected override void BeforeQueryStatus(EventArgs e)
    {
        ThreadHelper.JoinableTaskFactory.Run(async () =>
        {
            var uiContext = UIContext.FromUIContextGuid(PackageGuids.XrmToolsPluginProjectUIRule);
            var project = await VS.Solutions.GetActiveProjectAsync();
            Command.Supported = true;
            Command.Visible = project is not null
                && (uiContext?.IsActive is true || await project.IsXrmToolsPluginProjectAsync().ConfigureAwait(false));
        });
    }

    [MemberNotNull(nameof(Logger))]
    private void EnsureDependencies()
    {
        if (Logger == null) throw new InvalidOperationException(string.Format(Strings.MissingServiceDependency, nameof(NewFetchXmlFileCommand), nameof(Logger)));
    }

    internal static string GenerateUniqueFilename(string directory)
    {
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*.fetch"))
            existingNames.Add(Path.GetFileName(path));
        for (int i = 1; i < 1000; i++)
        {
            var name = $"Fetch{i}.fetch";
            if (!existingNames.Contains(name))
                return name;
        }
        throw new InvalidOperationException("Unable to generate a unique filename.");
    }
}
#nullable restore
