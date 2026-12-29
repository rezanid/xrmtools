#nullable enable
namespace XrmTools;

using Community.VisualStudio.Toolkit;
using EnvDTE;
using EnvDTE80;
using Microsoft;
using Microsoft.CodeAnalysis.Elfie.Diagnostics;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.CommandBars;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TaskStatusCenter;
using Microsoft.VisualStudio.TextTemplating.VSHost;
using Microsoft.VisualStudio.Threading;
using System;
using System.ComponentModel.Composition;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Commands;
using XrmTools.DataverseExplorer.Services;
using XrmTools.Environments;
using XrmTools.Helpers;
using XrmTools.Logging;
using XrmTools.Logging.Compatibility;
using XrmTools.OData;
using XrmTools.Options;
using XrmTools.Settings;
using XrmTools.UI.InfoBars;
using XrmTools.Xrm.Generators;
using Task = System.Threading.Tasks.Task;

/// <summary>
/// This is the class that implements the package exposed by this assembly.
/// </summary>
/// <remarks>
/// <para>
/// The minimum requirement for a class to be considered a valid package for Visual Studio
/// is to implement the IVsPackage interface and register itself with the shell.
/// This package uses the helper classes defined inside the Managed Package Framework (MPF)
/// to do it: it derives from the Package class that provides the implementation of the
/// IVsPackage interface and uses the registration attributes defined in the framework to
/// register itself and its components with the shell. These attributes tell the pkgdef creation
/// utility what data to put into .pkgdef file.
/// </para>
/// <para>
/// To get loaded into VS, the package must be referred to by <Asset Type="Microsoft.VisualStudio.VsPackage" ...> in .vsixmanifest file.
/// </para>
/// </remarks>
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[Guid(PackageGuids.XrmToolsPackageIdString)]
[ProvideAutoLoad(UIContextGuids80.SolutionExists, PackageAutoLoadFlags.BackgroundLoad)]
[ProvideAutoLoad(ODataContentType.ActiveEditorContext, PackageAutoLoadFlags.BackgroundLoad)]
[ProvideUIContextRule(ODataContentType.ActiveEditorContext, "OData editor", "OData",
    new[] { "OData" }, new[] { "ActiveEditorContentType:" + ODataContentType.Name })]
[ProvideCodeGenerator(typeof(EntityCodeGenerator), EntityCodeGenerator.Name, EntityCodeGenerator.Description, true, ProjectSystem = ProvideCodeGeneratorAttribute.CSharpProjectGuid, RegisterCodeBase = true)]
[ProvideCodeGeneratorExtension(EntityCodeGenerator.Name, ".entity.yaml")]
[ProvideCodeGenerator(typeof(PluginCodeGenerator), PluginCodeGenerator.Name, PluginCodeGenerator.Description, true, ProjectSystem = ProvideCodeGeneratorAttribute.CSharpProjectGuid, RegisterCodeBase = true)]
[ProvideCodeGeneratorExtension(PluginCodeGenerator.Name, ".plugin.json")]
[ProvideCodeGenerator(typeof(FetchXml.CodeGen.FetchXmlCodeGenerator), "XrmTools FetchXML Generator", "Generates C# code from FetchXML files.", true, ProjectSystem = ProvideCodeGeneratorAttribute.CSharpProjectGuid, RegisterCodeBase = true)]
[ProvideCodeGeneratorExtension("XrmTools FetchXML Generator", ".fetch")]
[ProvideCodeGenerator(typeof(Sql.SqlCodeGenerator), Sql.SqlCodeGenerator.Name, Sql.SqlCodeGenerator.Description, true,
    ProjectSystem = ProvideCodeGeneratorAttribute.CSharpProjectGuid, RegisterCodeBase = true)]
[ProvideFileIcon(".fetch", "KnownMonikers.XMLFile")]
[ProvideFileIcon(".odata", "KnownMonikers.WebScript")]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideKeyBindingTable(PackageGuids.ODataKeyboardScopeString, 120)]
[ProvideKeyBindingTable(PackageGuids.FetchXmlKeyboardScopeString, 121)]
[ProvideKeyBindingTable(PackageGuids.SqlKeyboardScopeString, 122)]
// Decide the visibility of our commands when the commands are NOT yet loaded.
[ProvideUIContextRule(PackageGuids.SetCustomToolEntitiesCmdUIRuleString,
    name: "UI Context Entity Definition",
    expression: "(Yaml | CSEntity) & CSharp & (SingleProj | MultiProj)",
    termNames: ["Yaml", "CSEntity", "CSharp", "SingleProj", "MultiProj"],
    termValues: [
        "HierSingleSelectionName:\\.(?:yaml|yml)$",
        "HierSingleSelectionName:\\.cs$",
        "ActiveProjectCapability:CSharp",
        VSConstants.UICONTEXT.SolutionHasSingleProject_string,
        VSConstants.UICONTEXT.SolutionHasMultipleProjects_string])]
[ProvideUIContextRule(PackageGuids.SetCustomToolPluginDefitionCmdUIRuleString,
    name: "UI Context Plugin Definition",
    expression: "CSPlugin & CSharp & (SingleProj | MultiProj)",
    termNames: ["CSPlugin", "CSharp", "SingleProj", "MultiProj"],
    termValues: [
        "HierSingleSelectionName:\\.cs$",
        "ActiveProjectCapability:CSharp",
        VSConstants.UICONTEXT.SolutionHasSingleProject_string,
        VSConstants.UICONTEXT.SolutionHasMultipleProjects_string])]
[ProvideUIContextRule(PackageGuids.CodeGenerationTemplateCmdUIRuleString,
    name: "UI Context Code Generator Template",
    expression: "Sbn & CSharp & (SingleProj | MultiProj)",
    termNames: ["Sbn", "CSharp", "SingleProj", "MultiProj"],
    termValues: [
        "HierSingleSelectionName:\\.sbncs$", 
        "ActiveProjectCapability:CSharp", 
        VSConstants.UICONTEXT.SolutionHasSingleProject_string, 
        VSConstants.UICONTEXT.SolutionHasMultipleProjects_string])]
[ProvideUIContextRule(PackageGuids.CSProjOrCodeGenerationTemplateCmdUIRuleString,
    name: "UI Context Code Generator Template or Project or Solution",
    expression: "(TemplateFolder|CSProj) & CSharp & (SingleProj | MultiProj)",
    termNames: ["TemplateFolder", "CSProj" , "CSharp", "SingleProj", "MultiProj"],
    termValues: [
        "HierSingleSelectionName:" + CodeGen.Constants.ScribanTemplatesFolderName + "$",
        "HierSingleSelectionName:\\.(?:csproj|sln|sbncs)$",
        "ActiveProjectCapability:CSharp",
        VSConstants.UICONTEXT.SolutionHasSingleProject_string,
        VSConstants.UICONTEXT.SolutionHasMultipleProjects_string])]
[ProvideUIContextRule(PackageGuids.NewProjectItemUIRuleString,
    name: "UI Context NewPluginConfigCommand",
    expression: "CSharp & (SingleProj | MultiProj)",
    termNames: ["CSharp", "SingleProj", "MultiProj"],
    termValues: [
        "ActiveProjectCapability:CSharp",
        VSConstants.UICONTEXT.SolutionHasSingleProject_string,
        VSConstants.UICONTEXT.SolutionHasMultipleProjects_string])]
[ProvideUIContextRule(PackageGuids.XrmToolsPluginProjectUIRuleString,
    name: "UI Context XrmTools Plugin Project",
    expression: "XrmToolsPlugin",
    termNames: ["XrmToolsPlugin"],
    termValues: ["ActiveProjectBuildProperty:IsXrmToolsPlugin=^true$"])]
[ProvideUIContextRule(PackageGuids.XrmToolsWebResourceProjectUIRuleString,
    name: "UI Context XrmTools Web Resource Project",
    expression: "XrmToolsWebResource",
    termNames: ["XrmToolsWebResource"],
    termValues: ["ActiveProjectBuildProperty:IsXrmToolsWebResourceProject=^true$"])]
[ProvideService(typeof(IXrmCodeGenerator), IsAsyncQueryable = true, IsCacheable = true, IsFreeThreaded = true)]
[ProvideService(typeof(IEnvironmentProvider), IsAsyncQueryable = true, IsCacheable = true, IsFreeThreaded = true)]
[ProvideService(typeof(ISettingsProvider), IsAsyncQueryable = true, IsCacheable = true, IsFreeThreaded = true)]
[ProvideOptionPage(typeof(OptionsProvider.GeneralOptions), Vsix.Name, "General", 0, 0, true, SupportsProfiles = true)]
[ProvideOptionPage(typeof(OptionsProvider.FetchXmlOptions), Vsix.Name, "FetchXML", 0, 0, true, SupportsProfiles = true)]
[ProvideToolWindow(typeof(DataverseExplorer.Views.DataverseExplorerWindow), Window = "DocumentWell", Style = VsDockStyle.Tabbed, DockedWidth = 300, Orientation = ToolWindowOrientation.Left)]
[ProvideToolWindow(typeof(PluginTrace.TraceExplorerWindow), Window = "DocumentWell", Style = VsDockStyle.Tabbed)]
[ProvideBindingPath]
public sealed partial class XrmToolsPackage : ToolkitPackage
{
    private static readonly object _lock = new();


    public const string SolutionPersistanceKey = "XrmToolsProperies";
    private static readonly ExplicitInterfaceInvoker<Package> implicitInvoker = new();
    public DTE2? Dte;

    [Import]
    IOutputLoggerService OutputLoggerService { get; set; } = null!;

    [Import]
    IEnvironmentProvider EnvironmentProvider { get; set; } = null!;

    [Import]
    ISettingsProvider SettingsProvider { get; set; } = null!;

    [ImportMany]
    IEnumerable<IExplorerCategoryProvider> ExplorerCategories { get; set; } = [];

    [Import]
    IExplorerDataService ExplorerData { get; set; } = null!;

    [ImportMany]
    IEnumerable<IExplorerCommandProvider> ExplorerCommands { get; set; } = [];

    [ImportMany]
    IEnumerable<IExplorerCollectionOperation> ExplorerCollectionOperations { get; set; } = [];

    [Import]
    XrmTools.Services.IPluginRegistrationService PluginRegistrationService { get; set; } = null!;

    [Import]
    IEnvironmentSelection EnvironmentSelection { get; set; } = null!;

    [Import]
    AuthenticationCoordinator Authentication { get; set; } = null!;

    [Import]
    IEnvironmentActions EnvironmentActions { get; set; } = null!;

    static XrmToolsPackage()
    {
        AppDomain.CurrentDomain.AssemblyResolve += CurrentDomain_AssemblyResolve;
    }

    private static Assembly? CurrentDomain_AssemblyResolve(object sender, ResolveEventArgs args)
    {
        //System.Security.Cryptography.ProtectedData, Version=4.0.3.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a
        if (args.Name.StartsWith("System.Security.Cryptography.ProtectedData"))
        {
            return Assembly.LoadFile(Path.Combine(Assembly.GetExecutingAssembly().Location, "System.Security.Cryptography.ProtectedData.dll"));
        }
        return null;
    }

    /// <summary>
    /// Initialization of the package; this method is called right after the package is sited, so this is the place
    /// where you can put all the initialization code that rely on services provided by VisualStudio.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to monitor for initialization cancellation, which can occur when VS is shutting down.</param>
    /// <param name="progress">A provider for progress updates.</param>
    /// <returns>A task representing the async work of package initialization, or an already completed task if there is none. Do not return null from this method.</returns>
    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        //In the following article, base.InitializeAsync is at the begining.
        // https://learn.microsoft.com/en-us/visualstudio/extensibility/how-to-provide-an-asynchronous-visual-studio-service?view=vs-2022
        await base.InitializeAsync(cancellationToken, progress);

        try
        {
            var componentModel = await GetServiceAsync(typeof(SComponentModel)) as IComponentModel;
            componentModel?.DefaultCompositionService.SatisfyImportsOnce(this);
        }
        catch (Exception ex)
        {
            throw;
        }

        foreach (var key in SettingsProvider.SolutionUserSettings.Keys)
        {
            AddOptionKey(key);
        }

        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        Dte = await GetServiceAsync(typeof(DTE)) as DTE2
            ?? throw new InvalidOperationException(
                string.Format(Resources.Strings.Package_InitializationErroMissingDte, nameof(XrmToolsPackage)));
        Assumes.Present(Dte);

        await InitializeMefServicesAsync();
        var traceService = (await GetServiceAsync(typeof(SComponentModel)) as IComponentModel)?.GetService<PluginTrace.TraceExplorerService>();
        if (traceService != null) await traceService.InitializeTraceLoggingLeasesAsync();

        //await NewPluginDefinitionFileCommand.InitializeAsync(this);
        await SetPluginGeneratorTemplateInProjectCommand.InitializeAsync(this);
        await SetPluginGeneratorTemplateInSolutionCommand.InitializeAsync(this);
        await SetEntityGeneratorTemplateInProjectCommand.InitializeAsync(this);
        await SetEntityGeneratorTemplateInSolutionCommand.InitializeAsync(this);
        await SetCustomToolEntityGeneratorCommand.InitializeAsync(this);
        await SetCustomToolPluginGeneratorCommand.InitializeAsync(this);
        await RegisterPluginCommand.InitializeAsync(this);
        await RegisterWebResourcesCommand.InitializeAsync(this);
        await UnregisterCommand.InitializeAsync(this);
        await AddDataverseSolutionProjectCommand.InitializeAsync(this);
        await AddPcfProjectCommand.InitializeAsync(this);
        await SetUpPcfBuildCommand.InitializeAsync(this);
        await PushPcfProjectCommand.InitializeAsync(this);
        await StartPcfHarnessCommand.InitializeAsync(this);
        await StopPcfHarnessCommand.InitializeAsync(this);
        await RecloneDataverseSolutionCommand.InitializeAsync(this);
        await SynchronizeDataverseSolutionCommand.InitializeAsync(this);
        await ImportDataverseSolutionCommand.InitializeAsync(this);
        await PackDataverseSolutionCommand.InitializeAsync(this);
        await UnpackDataverseSolutionCommand.InitializeAsync(this);
        await ImportAndOpenDataverseSolutionCommand.InitializeAsync(this);
        await SelectEnvironmentCommand.InitializeAsync(this);
        await ResetCodeGenTemplatesCommand.InitializeAsync(this);
        // The following two commands contirbute to the dropdown combo box for selecting environments.
        await ManageEnvironmentsCommand.InitializeAsync(this);
        await ManageEnvironmentsGetListCommand.InitializeAsync(this);
        await NewFetchXmlFileCommand.InitializeAsync(this);
        await NewSqlFileCommand.InitializeAsync(this);
        await ShowDataverseExplorerCommand.InitializeAsync(this);
        await ShowPluginTraceExplorerCommand.InitializeAsync(this);
        await RefreshDataverseExplorerCommand.InitializeAsync(this);
        await FilterExplorerTablesBySolutionCommand.InitializeAsync(this);
        await ExecuteExplorerCollectionCommand.InitializeAsync(this);
        await CancelExplorerCollectionCommand.InitializeAsync(this);
        await SelectMatchingExplorerCollectionCommand.InitializeAsync(this);
        await ClearExplorerCollectionSelectionCommand.InitializeAsync(this);
        await ToggleExplorerCollectionDocumentationCommand.InitializeAsync(this);
        await ExecuteODataRequestCommand.InitializeAsync(this);
        await ExecuteODataDocumentCommand.InitializeAsync(this);
        await ExecuteFetchXmlQueryCommand.InitializeAsync(this);
        await ExecuteSqlQueryCommand.InitializeAsync(this);
        await CopyODataRelativeUrlCommand.InitializeAsync(this);
        await CopyODataAbsoluteUrlCommand.InitializeAsync(this);

        VS.Events.SolutionEvents.OnAfterOpenSolution += (solution) => OnAfterOpenSolution(solution, cancellationToken);
        VS.Events.SolutionEvents.OnAfterCloseSolution += () => OnAfterCloseSolution(cancellationToken);

        if (await VS.Solutions.IsOpenAsync())
        {
            // If the solution is already open, we need to run the handler manually.
            OnAfterOpenSolution(await VS.Solutions.GetCurrentSolutionAsync(), cancellationToken);
        }

        var options = await GeneralOptions.GetLiveInstanceAsync();
        if (options?.IsFirstRun == true)
        {
            CommandBars commandBars = (CommandBars)Dte.CommandBars;
            CommandBar myBar = commandBars[Vsix.Name];
            myBar.Visible = true;
            options.IsFirstRun = false;
            await options.SaveAsync();
        }
    }

    public override IVsAsyncToolWindowFactory GetAsyncToolWindowFactory(Guid toolWindowType)
    {
        return toolWindowType.Equals(Guid.Parse(DataverseExplorer.Views.DataverseExplorerWindow.WindowGuidString))
            || toolWindowType.Equals(Guid.Parse(PluginTrace.TraceExplorerWindow.WindowGuidString)) ? this : null!;
    }

    protected override string GetToolWindowTitle(Type toolWindowType, int id)
    {
        if (toolWindowType == typeof(PluginTrace.TraceExplorerWindow)) return "Plugin Trace Explorer";
        return toolWindowType == typeof(DataverseExplorer.Views.DataverseExplorerWindow) ? DataverseExplorer.Views.DataverseExplorerWindow.WindowCaption : base.GetToolWindowTitle(toolWindowType, id);
    }

    protected override async Task<object> InitializeToolWindowAsync(Type toolWindowType, int id, CancellationToken cancellationToken)
    {
        if (toolWindowType == typeof(PluginTrace.TraceExplorerWindow))
        {
            var componentModel = await GetServiceAsync(typeof(SComponentModel)) as IComponentModel
                ?? throw new InvalidOperationException("Visual Studio's component service is unavailable.");
            return componentModel.GetService<PluginTrace.TraceExplorerService>()
                ?? throw new InvalidOperationException("The Plugin Trace Explorer service could not be loaded.");
        }
        if (toolWindowType == typeof(DataverseExplorer.Views.DataverseExplorerWindow))
        {
            return new DataverseExplorer.Views.DataverseExplorerSource
            { 
                Categories = ExplorerCategories,
                Data = ExplorerData,
                Commands = ExplorerCommands,
                CollectionOperations = ExplorerCollectionOperations,
                Registration = PluginRegistrationService,
                GetEnvironment = EnvironmentSelection.GetSelectedEnvironmentAsync,
                Authentication = Authentication,
                Actions = EnvironmentActions,
                Logger = new OutputLogger("Xrm Tools", OutputLoggerService)
            };
        }
        return await base.InitializeToolWindowAsync(toolWindowType, id, cancellationToken);
    }    

    private void OnAfterOpenSolution(Community.VisualStudio.Toolkit.Solution? solution, CancellationToken cancellationToken)
    {
        ThreadHelper.JoinableTaskFactory.Run(async () =>
        {
            await ProposeNewEnvironmentFromSolutionAsync(solution).ConfigureAwait(false);

            StartBackgroundOperations(cancellationToken);
        });
        NotifyScopedSelectionChanged();
    }

    private void OnAfterCloseSolution(CancellationToken cancellationToken)
    {
        FoundNewEnvironmentInfoBar.Close();
        NugetUpdateInfoBar.Close();
        NotifyScopedSelectionChanged();
    }

    /// <summary>
    /// A solution or project scoped selection changes with the open solution. Tells the toolbar, Explorer and editors, so
    /// they show and use the selection of the solution now open. Local only: no authentication or Dataverse request.
    /// </summary>
    private void NotifyScopedSelectionChanged()
    {
        JoinableTaskFactory.RunAsync(async () =>
        {
            if ((await GeneralOptions.GetLiveInstanceAsync()).CurrentEnvironmentStorage == SettingsStorageTypes.Options) return;
            DataverseEnvironmentProvider.NotifyChanged(await EnvironmentSelection.GetSelectedEnvironmentAsync());
        }).FileAndForget("XrmTools/Environments/ScopedSelectionChanged");
    }

    private async Task ProposeNewEnvironmentFromSolutionAsync(Community.VisualStudio.Toolkit.Solution? solution)
    {
        var rawUrl = SettingsProvider.SolutionSettings.EnvironmentUrl()?.Trim();
        if (string.IsNullOrWhiteSpace(rawUrl)) return;
        var environmentUrl = new Uri(rawUrl);
        var environments = await EnvironmentProvider.GetAvailableEnvironmentsAsync();
        var environment = environments
            .FirstOrDefault(e => e.IsValid && new Uri(e.Url) == environmentUrl);
        // If the environment is not found, we will prompt the user to add it.
        if (environment is null)
        {
            var infoBar = new FoundNewEnvironmentInfoBar
            {
                PromptMessage = $"New environment found in the {solution?.Name} solution, would you like to add it to your list? ",
                EnvironmentUrl = environmentUrl.ToString()!
            };
            await infoBar.TryShowAsync();
        }
    }

    private async Task InitializeMefServicesAsync()
    {
        AddService(
            typeof(ISettingsProvider),
            async (container, cancellationToken, type) =>
                await Task.FromResult(SettingsProvider)
            // Add service at global level to make it available to Single-File generators.
            , promote: true);
        AddService(
            typeof(IEnvironmentProvider),
            async (container, cancellationToken, type) =>
                await Task.FromResult(EnvironmentProvider)
                , promote: true);
        await Task.CompletedTask;
    }

    private void StartBackgroundOperations(CancellationToken cancellationToken)
    {
        var taskCenter = GetService(typeof(SVsTaskStatusCenterService)) as IVsTaskStatusCenterService;
        Assumes.Present(taskCenter);
        var options = default(TaskHandlerOptions);
        options.Title = "Scanning XrmTools NuGets";
        options.ActionsAfterCompletion = CompletionActions.None;

        var handler = taskCenter.PreRegister(options, new TaskProgressData
        {
            CanBeCanceled = false,
        });
        handler.RegisterTask(AuditNugetsAsync(handler, cancellationToken));
        //handler.RegisterTask(InitializeXrmMetadataAsync(data, handler));
    }

    private async Task InitializeXrmMetadataAsync(ITaskHandler handler)
    {
        var options = await GeneralOptions.GetLiveInstanceAsync();
        var environments = options.Environments
            .Where(e => e.IsValid).ToList();
        var currentIndex = 0;
        foreach (var env in environments)
        {
            handler.Progress.Report(new TaskProgressData
            {
                ProgressText = $"Refreshing metadata for {env.Url}",
                PercentComplete = 100 * currentIndex / environments.Count
            });
            //TODO: Write code to prefetch data if possible.
            //await XrmSchemaProviderFactory.EnsureInitializedAsync(env).ConfigureAwait(false);
        }
        handler.Progress.Report(new TaskProgressData
        {
            ProgressText = "Metadata refresh completed",
            PercentComplete = 100
        });
    }
}
#nullable restore
