#nullable enable
namespace XrmTools.Tests.DataverseExplorer;

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.Services;
using XrmTools.DataverseExplorer.ViewModels;
using XrmTools.DataverseExplorer.Views;
using XrmTools.Environments;
using XrmTools.FetchXml;
using XrmTools.Logging.Compatibility;
using XrmTools.CodeGen.CustomApi;
using XrmTools.OData;
using XrmTools.WebApi;
using XrmTools.WebApi.Entities;
using XrmTools.Services;
using XrmTools.UI;

public sealed class ExplorerTests
{
    /// <summary>A saved environment at the URL's organization, as the environment selection returns it.</summary>
    internal static DataverseEnvironment? EnvironmentAt(Uri url) => new()
    {
        Name = url.Host,
        ConnectionString = "AuthType=OAuth;Url=" + url.GetLeftPart(UriPartial.Authority),
        ProfileId = new Guid(System.Security.Cryptography.MD5.Create().ComputeHash(System.Text.Encoding.UTF8.GetBytes(url.Host))),
    };

    [Fact]
    public void SolutionFlyoutFiltersChoicesAndAppliesScopeToEveryRoot() => OnSta(() =>
    {
        var data = new Mock<IExplorerDataService>(MockBehavior.Strict);
        var solution = new ExplorerSolution(Guid.NewGuid(), "Contoso", "contoso");
        data.Setup(service => service.ListSolutionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([solution]);
        data.Setup(service => service.LoadTablesAsync(It.IsAny<CancellationToken>(), null)).ReturnsAsync(Array.Empty<TableNode>());
        data.Setup(service => service.LoadTablesAsync(It.IsAny<CancellationToken>(), solution.SolutionId))
            .ReturnsAsync([new TableNode { DisplayName = "Account" }]);
        data.Setup(service => service.LoadPackagesAsync(It.IsAny<CancellationToken>(), null)).ReturnsAsync(Array.Empty<PackageNode>());
        data.SetupSequence(service => service.LoadPackagesAsync(It.IsAny<CancellationToken>(), solution.SolutionId))
            .ThrowsAsync(new InvalidOperationException("Request failed"))
            .ReturnsAsync([new PackageNode { DisplayName = "Contoso package" }]);
        data.Setup(service => service.LoadAssembliesAsync(It.IsAny<CancellationToken>(), null, null)).ReturnsAsync(Array.Empty<AssemblyNode>());
        data.Setup(service => service.LoadAssembliesAsync(It.IsAny<CancellationToken>(), null, solution.SolutionId))
            .ReturnsAsync([new AssemblyNode { DisplayName = "Contoso assembly" }]);
        using var vm = new DataverseExplorerViewModel(
            [new PluginPackagesCategoryProvider(data.Object), new PluginAssembliesCategoryProvider(data.Object), new TablesCategoryProvider(data.Object)],
            Mock.Of<ILogger>(),
            getEnvironment: () => Task.FromResult(ExplorerTests.EnvironmentAt(new Uri("https://contoso.crm.dynamics.com"))), data: data.Object);
        var view = new DataverseExplorerWindowControl { DataContext = vm };
        var navigation = view.EnvironmentPicker;
        var picker = Assert.IsType<XrmTools.Shell.Controls.Popup>(navigation.FindName("Dropdown"));
        var search = Assert.IsType<XrmTools.Shell.Controls.TextBox>(navigation.FindName("SolutionSearch"));
        var choices = Assert.IsType<XrmTools.Shell.Controls.ListBox>(navigation.FindName("SolutionList"));

        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.False(picker.IsOpen);
        navigation.ToggleSolutionPickerAsync().GetAwaiter().GetResult();
        Assert.Equal(2, choices.Items.Count);
        search.Text = "other";
        Assert.Single(choices.Items);
        search.Text = "contoso";
        Assert.Equal(2, choices.Items.Count);
        navigation.ApplySolutionAsync(solution).GetAwaiter().GetResult();
        Assert.Null(vm.Solution);
        Assert.All(vm.RootNodes, root => Assert.Empty(root.Children));
        navigation.ApplySolutionAsync(solution).GetAwaiter().GetResult();
        Assert.False(picker.IsOpen);
        Assert.Same(solution, vm.Solution);
        Assert.Equal(new[] { "Contoso package", "Contoso assembly", "Account" },
            vm.RootNodes.Select(root => Assert.Single(root.Children).DisplayName));
        navigation.ApplySolutionAsync(null).GetAwaiter().GetResult();
        Assert.Null(vm.Solution);
        Assert.All(vm.RootNodes, root => Assert.Empty(root.Children));
    });

    [Fact]
    public void SolutionButtonFillsHeaderAndAnchorsTheFlyout() => OnSta(() =>
    {
        using var vm = new DataverseExplorerViewModel([], Mock.Of<ILogger>());
        var view = new DataverseExplorerWindowControl { DataContext = vm };
        var header = Assert.IsType<System.Windows.Controls.Grid>(view.FindName("ExplorerHeader"));
        var navigation = view.EnvironmentPicker;
        var refresh = Assert.IsType<XrmTools.Shell.Controls.Button>(view.FindName("RefreshButton"));
        var picker = Assert.IsType<XrmTools.Shell.Controls.Popup>(navigation.FindName("Dropdown"));
        var surface = Assert.IsType<System.Windows.Controls.Border>(navigation.FindName("PickerSurface"));
        var search = Assert.IsType<System.Windows.Controls.ContentControl>(view.FindName("ExplorerSearchContainer"));
        Assert.Equal(System.Windows.Visibility.Collapsed, search.Visibility);
        search.Content = new System.Windows.Controls.Border { Height = 24 };
        Assert.Same(surface, picker.PlacementTarget);
        Assert.Equal(System.Windows.Controls.Primitives.PlacementMode.Bottom, picker.Placement);
        foreach (var width in new[] { 180d, 900d })
        {
            view.Measure(new System.Windows.Size(width, 400));
            view.Arrange(new System.Windows.Rect(0, 0, width, 400));
            Assert.Equal(header.ActualWidth - refresh.ActualWidth - refresh.Margin.Right, navigation.ActualWidth, 1);
            Assert.True(search.TranslatePoint(new System.Windows.Point(), view).Y >=
                header.TranslatePoint(new System.Windows.Point(0, header.ActualHeight), view).Y);
        }
    });

    [Fact]
    public void SolutionPickerAcceptsUniqueNamesAndLeavesAmbiguousDisplayNamesUnselected()
    {
        var core = new ExplorerSolution(Guid.NewGuid(), "Contoso", "contoso_core");
        var sales = new ExplorerSolution(Guid.NewGuid(), "Contoso", "contoso_sales");
        ExplorerSolution[] solutions = [core, sales];

        Assert.Equal(core, Assert.Single(EnvironmentPicker.FindSolutions(solutions, "CONTOSO_CORE")));
        Assert.Equal(sales, Assert.Single(EnvironmentPicker.FindSolutions(solutions, "sales")));
        Assert.Equal(sales, Assert.Single(EnvironmentPicker.FindSolutions(solutions, "Contoso (contoso_sales)")));
        Assert.Equal(solutions, EnvironmentPicker.FindSolutions(solutions, "Contoso"));
        Assert.Empty(EnvironmentPicker.FindSolutions(solutions, "Other"));
    }

    [Fact]
    public void InvalidatingNavigationDiscardsAnInFlightSolutionList() => OnSta(() =>
    {
        var pending = new TaskCompletionSource<ExplorerSolution[]>();
        var data = new Mock<IExplorerDataService>(MockBehavior.Strict);
        data.Setup(service => service.ListSolutionsAsync(It.IsAny<CancellationToken>())).Returns(pending.Task);
        using var vm = new DataverseExplorerViewModel([], Mock.Of<ILogger>(),
            getEnvironment: () => Task.FromResult(EnvironmentAt(new Uri("https://contoso.crm.dynamics.com"))), data: data.Object);
        vm.RefreshAsync().GetAwaiter().GetResult();
        var view = new DataverseExplorerWindowControl { DataContext = vm };
        var navigation = view.EnvironmentPicker;
        var choices = Assert.IsType<XrmTools.Shell.Controls.ListBox>(navigation.FindName("SolutionList"));

        var loading = navigation.OpenTabAsync(1);
        Assert.False(loading.IsCompleted);
        navigation.InvalidateSolutions();
        pending.SetResult([new ExplorerSolution(Guid.NewGuid(), "Obsolete", "obsolete")]);
        loading.GetAwaiter().GetResult();

        Assert.Empty(choices.Items);
    });

    [Fact]
    public void SwitchingProfilesForTheSameUrlClearsTheSolution() => OnSta(() =>
    {
        var current = EnvironmentAt(new Uri("https://contoso.crm.dynamics.com"))!;
        var data = new Mock<IExplorerDataService>(MockBehavior.Strict);
        using var vm = new DataverseExplorerViewModel([], Mock.Of<ILogger>(),
            getEnvironment: () => Task.FromResult<DataverseEnvironment?>(current), data: data.Object);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.SetSolutionAsync(new ExplorerSolution(Guid.NewGuid(), "Sales", "sales")).GetAwaiter().GetResult();
        Assert.NotNull(vm.Solution);

        current = new DataverseEnvironment { Name = current.Name, ConnectionString = current.ConnectionString, ProfileId = Guid.NewGuid() };
        vm.RefreshAsync().GetAwaiter().GetResult();

        Assert.Null(vm.Solution);
    });

    [Theory]
    [InlineData("updated:3h", "", 180)]
    [InlineData("updated:\"3h\"", "", 180)]
    [InlineData("account UPDATED:30M", "account", 30)]
    [InlineData("updated:\"15m\" contact", "contact", 15)]
    [InlineData("sales updated:3h account updated:30m", "sales account", 30)]
    [InlineData("updated:0m", "", 0)]
    [InlineData("updated:-3h", "updated:-3h", null)]
    [InlineData("updated:3h30m", "updated:3h30m", null)]
    [InlineData("updated:\"3h", "updated:\"3h", null)]
    public void SearchParsesOptionalQuotesAndPreservesText(string query, string text, int? minutes)
    {
        var parsed = ExplorerSearch.Parse(query);
        Assert.Equal(text, parsed.Text);
        Assert.Equal(minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value) : (TimeSpan?)null, parsed.UpdatedWithin);
    }

    [Fact]
    public void LargeSearchDurationsDoNotOverflowTheCutoff()
    {
        var search = ExplorerSearch.Parse("updated:99999999999999999999h");
        Assert.Equal(string.Empty, search.Text);
        Assert.Equal(DateTimeOffset.MinValue, ExplorerSearch.Cutoff(search.UpdatedWithin));
    }

    [Fact]
    public void SearchPreservesIdentityAndSupportsNewNodeTypes() => OnSta(() =>
    {
        var root = new CategoryNode { DisplayName = "Root" };
        var child = new FutureNode { DisplayName = "Needle", Parent = root };
        var sibling = new FutureNode { DisplayName = "Other", Parent = root };
        root.Children.Add(child);
        root.Children.Add(sibling);
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.ApplySearchAsync("Needle", false, null).GetAwaiter().GetResult();
        Assert.Same(root, vm.VisibleRoots.Cast<ExplorerNodeBase>().Single());
        Assert.Same(child, root.VisibleChildren.Cast<ExplorerNodeBase>().Single());
        Assert.Same(root, child.Parent);
        Assert.Equal(2, root.Children.Count);
        vm.ClearSearchAsync().GetAwaiter().GetResult();
        Assert.Equal(2, root.VisibleChildren.Cast<ExplorerNodeBase>().Count());
    });

    [Fact]
    public void ClearingBrowseSearchReselectsTheNodeAfterTreeRefresh() => OnSta(() =>
    {
        var root = new CategoryNode { DisplayName = "Tables" };
        for (var index = 0; index < 100; index++)
            root.Children.Add(new TableNode { DisplayName = $"Other table {index}", Parent = root });
        var table = new TableNode { DisplayName = "Question", Parent = root };
        var columns = new TableGroupNode { DisplayName = "Columns", Parent = table };
        var column = new TableColumnNode { DisplayName = "Created On", Parent = columns };
        root.Children.Add(table);
        table.Children.Add(columns);
        columns.Children.Add(column);

        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.ApplySearchAsync("column: Created On", false, null).GetAwaiter().GetResult();
        var view = new DataverseExplorerWindowControl { DataContext = vm };
        var tree = Assert.IsType<XrmTools.Shell.Controls.TreeView>(view.FindName("BrowseTree"));
        using var host = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Explorer test")
        {
            Width = 320,
            Height = 300,
            WindowStyle = unchecked((int)0x80000000) // WS_POPUP without WS_VISIBLE.
        });
        host.RootVisual = view;
        view.Measure(new System.Windows.Size(320, 300));
        view.Arrange(new System.Windows.Rect(0, 0, 320, 300));
        view.UpdateLayout();
        Assert.Same(root, Assert.Single(tree.Items.Cast<ExplorerNodeBase>()));
        var owner = (System.Windows.Controls.ItemsControl)tree;
        foreach (var node in new ExplorerNodeBase[] { root, table, columns, column })
        {
            var container = owner.ItemContainerGenerator.ContainerFromItem(node) as XrmTools.Shell.Controls.TreeViewItem;
            Assert.True(container != null, $"Missing tree container for {node.DisplayName}.");
            owner = container!;
            if (node == column) continue;
            container!.SetCurrentValue(System.Windows.Controls.TreeViewItem.IsExpandedProperty, true);
            view.UpdateLayout();
        }
        Assert.IsType<XrmTools.Shell.Controls.TreeViewItem>(owner).IsSelected = true;
        Assert.Same(column, tree.SelectedItem);

        view.ClearBrowseSearchAsync(false).GetAwaiter().GetResult();
        view.UpdateLayout();

        Assert.Equal(101, root.VisibleChildren.Cast<ExplorerNodeBase>().Count());
        Assert.Same(column, tree.SelectedItem);
        Assert.Same(column, vm.SelectedNode);
        owner = tree;
        foreach (var node in new ExplorerNodeBase[] { root, table, columns, column })
            owner = Assert.IsType<XrmTools.Shell.Controls.TreeViewItem>(owner.ItemContainerGenerator.ContainerFromItem(node));
        Assert.InRange(owner.TranslatePoint(new System.Windows.Point(), tree).Y, 0, tree.ActualHeight - 1);
    });

    [Fact]
    public void TableSearchScopesColumnsAndKeepsLazyChildrenBrowsable() => OnSta(() =>
    {
        var root = new CategoryNode { DisplayName = "Tables" };
        var question = new TableNode { DisplayName = "Question", LogicalName = "ber_question", Parent = root };
        var other = new TableNode { DisplayName = "Other", Parent = root };
        var columns = new TableGroupNode { DisplayName = "Columns", Parent = question };
        var createdOn = new TableColumnNode { DisplayName = "Created On", LogicalName = "createdon", Parent = columns };
        var code = new TableColumnNode { DisplayName = "Code", Parent = columns };
        root.Children.Add(question);
        root.Children.Add(other);
        other.Children.Add(new TableColumnNode { DisplayName = "Created On", LogicalName = "createdon", Parent = other });
        question.LoadChildrenAsync = _ =>
        {
            columns.Children.Add(createdOn);
            columns.Children.Add(code);
            question.Children.Add(columns);
            return Task.CompletedTask;
        };
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();

        vm.ApplySearchAsync("entity: BER_QUESTION", false, null).GetAwaiter().GetResult();
        Assert.False(question.AreChildrenLoaded);
        Assert.False(question.IsExpanded);
        Assert.Same(question, Assert.Single(root.VisibleChildren.Cast<ExplorerNodeBase>()));
        vm.LoadNodeAsync(question).GetAwaiter().GetResult();
        Assert.Equal(2, columns.VisibleChildren.Cast<ExplorerNodeBase>().Count());

        vm.ApplySearchAsync("table: Question field: Created On", false, null).GetAwaiter().GetResult();
        Assert.Same(createdOn, Assert.Single(columns.VisibleChildren.Cast<ExplorerNodeBase>()));
        Assert.False(other.IsVisible);

        vm.ApplySearchAsync("column: \"CREATEDON\"", true, null).GetAwaiter().GetResult();
        Assert.Empty(vm.VisibleRoots.Cast<ExplorerNodeBase>());
        vm.ClearSearchAsync().GetAwaiter().GetResult();
        Assert.Equal(2, columns.VisibleChildren.Cast<ExplorerNodeBase>().Count());
    });

    [Fact]
    public void PluginSearchScopesAssembliesToMatchingPackages() => OnSta(() =>
    {
        var root = new CategoryNode { DisplayName = "Plugins" };
        var package = new PackageNode { DisplayName = "Questionnaire Package", Parent = root };
        var assembly = new AssemblyNode { DisplayName = "Contoso.Plugins", Parent = package };
        var otherAssembly = new AssemblyNode { DisplayName = "Contoso.Workflows", Parent = package };
        var standalone = new AssemblyNode { DisplayName = "Standalone Plugins", Parent = root };
        root.Children.Add(package);
        root.Children.Add(standalone);
        package.Children.Add(assembly);
        package.Children.Add(otherAssembly);
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();

        vm.ApplySearchAsync("pluginpackage: \"Questionnaire Package\"", false, null).GetAwaiter().GetResult();
        Assert.Equal(2, package.VisibleChildren.Cast<ExplorerNodeBase>().Count());
        Assert.False(standalone.IsVisible);

        vm.ApplySearchAsync("pluginassembly: Plugins", false, null).GetAwaiter().GetResult();
        Assert.True(standalone.IsVisible);
        Assert.Same(assembly, Assert.Single(package.VisibleChildren.Cast<ExplorerNodeBase>()));

        vm.ApplySearchAsync("pluginpackage: Questionnaire pluginassembly: Plugins", false, null).GetAwaiter().GetResult();
        Assert.False(standalone.IsVisible);
        Assert.Same(assembly, Assert.Single(package.VisibleChildren.Cast<ExplorerNodeBase>()));
    });

    [Fact]
    public void ExpandingDuringSearchUpdatesTheOriginalTreeAndLoadsOnlyOnce() => OnSta(() =>
    {
        var root = new CategoryNode { DisplayName = "Root" };
        var child = new FutureNode { DisplayName = "Needle", Parent = root };
        root.Children.Add(child);
        var loads = 0;
        child.LoadChildrenAsync = _ =>
        {
            loads++;
            child.Children.Add(new FutureNode { DisplayName = "Needle child", Parent = child });
            return Task.CompletedTask;
        };
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.ApplySearchAsync("Needle", false, null).GetAwaiter().GetResult();
        vm.LoadNodeAsync(child).GetAwaiter().GetResult();
        vm.LoadNodeAsync(child).GetAwaiter().GetResult();
        vm.ClearSearchAsync().GetAwaiter().GetResult();
        Assert.Single(child.Children);
        Assert.Same(child, root.Children.Single());
        Assert.Equal(1, loads);
        Assert.False(child.CanLoadChildren);
    });

    [Theory]
    [InlineData("")]
    [InlineData("Table")]
    public void ExpandingTableKeepsAncestorViewsStable(string searchText) => OnSta(() =>
    {
        var root = new CategoryNode { DisplayName = "Tables" };
        foreach (var index in Enumerable.Range(0, 100))
            root.Children.Add(new TableNode { DisplayName = $"Table {index}" });
        var table = root.Children[90];
        var matchingChild = new FutureNode { DisplayName = "Table column" };
        var otherChild = new FutureNode { DisplayName = "Other column" };
        table.LoadChildrenAsync = _ =>
        {
            table.Children.Add(matchingChild);
            table.Children.Add(otherChild);
            return Task.CompletedTask;
        };
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.ApplySearchAsync(searchText, false, null).GetAwaiter().GetResult();
        vm.SelectedNode = table;
        var ancestorChanges = new List<NotifyCollectionChangedAction>();
        vm.VisibleRoots.CollectionChanged += (_, e) => ancestorChanges.Add(e.Action);
        root.VisibleChildren.CollectionChanged += (_, e) => ancestorChanges.Add(e.Action);

        vm.LoadNodeAsync(table).GetAwaiter().GetResult();

        Assert.Empty(ancestorChanges);
        Assert.Same(table, vm.SelectedNode);
        Assert.Same(table, root.VisibleChildren.Cast<ExplorerNodeBase>().ElementAt(90));
        var visibleChildren = table.VisibleChildren.Cast<ExplorerNodeBase>();
        Assert.Contains(matchingChild, visibleChildren);
        Assert.Equal(searchText.Length == 0, visibleChildren.Contains(otherChild));
    });

    [Fact]
    public void FailedCategoryDoesNotBlockOthersAndCanBeRetried() => OnSta(() =>
    {
        var calls = 0;
        var failed = new CategoryNode();
        failed.LoadChildrenAsync = _ => ++calls == 1 ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
        var healthy = new CategoryNode { LoadChildrenAsync = _ => Task.CompletedTask };
        using var vm = new DataverseExplorerViewModel([new Provider(() => failed), new Provider(() => healthy)], Mock.Of<ILogger>());
        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.NotNull(failed.LoadError);
        Assert.True(failed.CanLoadChildren);
        Assert.True(healthy.AreChildrenLoaded);
        vm.LoadNodeAsync(failed).GetAwaiter().GetResult();
        Assert.Null(failed.LoadError);
        Assert.True(failed.AreChildrenLoaded);
    });

    [Fact]
    public void RefreshIgnoresOldLoadsAndClearsSelection() => OnSta(() =>
    {
        var pending = new TaskCompletionSource<bool>();
        var oldRoot = new CategoryNode { LoadChildrenAsync = _ => pending.Task };
        var newRoot = new CategoryNode { LoadChildrenAsync = _ => Task.CompletedTask };
        var calls = 0;
        using var vm = new DataverseExplorerViewModel([new Provider(() => ++calls == 1 ? oldRoot : newRoot)], Mock.Of<ILogger>());
        var first = vm.RefreshAsync();
        vm.SelectedNode = oldRoot;
        vm.RefreshAsync().GetAwaiter().GetResult();
        pending.SetResult(true);
        first.GetAwaiter().GetResult();
        Assert.Same(newRoot, vm.RootNodes.Single());
        Assert.Null(vm.SelectedNode);
        Assert.False(vm.IsLoading);
        Assert.False(oldRoot.AreChildrenLoaded);
    });

    [Fact]
    public void NodeStateRaisesBindingNotificationsAndCollapseAllUpdatesDescendants() => OnSta(() =>
    {
        var root = new CategoryNode { IsExpanded = true };
        var child = new FutureNode { IsExpanded = true, Parent = root, LoadChildrenAsync = _ => Task.CompletedTask };
        root.Children.Add(child);
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        var notifications = new List<string?>();
        child.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
        vm.CollapseAllCommand.Execute(null);
        child.AreChildrenLoaded = true;
        Assert.False(root.IsExpanded);
        Assert.False(child.IsExpanded);
        Assert.Contains(nameof(ExplorerNodeBase.IsExpanded), notifications);
        Assert.Contains(nameof(ExplorerNodeBase.CanLoadChildren), notifications);
    });

    [Fact]
    public void CustomApiMenuHasTypedGenerationCommands() => OnSta(() =>
    {
        var api = new CustomApiNode { CustomApiId = Guid.NewGuid() };
        var provider = new CustomApiCommandProvider(Mock.Of<ICustomApiClientGenerator>(), Mock.Of<ILogger<CustomApiCommandProvider>>());
        var menu = Assert.Single(provider.GetCommands(api));
        Assert.Equal("Generate client code", menu.Header);
        Assert.Equal(new[] { "C# (for plugins)", "TypeScript (Dataverse forms)", "HTTP", "OData" }, menu.Children.Select(item => item.Header));
        Assert.All(menu.Children, item =>
        {
            Assert.True(item.IsEnabled);
            Assert.NotNull(item.Command);
            Assert.Equal(api.CustomApiId, Assert.IsType<GenerateClientTarget>(item.CommandParameter).ApiId);
        });
        Assert.Empty(provider.GetCommands(new AssemblyNode()));
        Assert.Empty(provider.GetCommands(new CustomApiParameterNode()));
    });

    [Fact]
    public void TableMenuOffersFetchXmlUsingTheLogicalNameWithoutAnEntitySet() => OnSta(() =>
    {
        using var session = new CancellationTokenSource();
        var provider = new TableFetchXmlCommandProvider(Mock.Of<ILogger<TableFetchXmlCommandProvider>>());
        var menu = Assert.Single(provider.GetCommands(new TableNode { LogicalName = "account", SessionToken = session.Token }));
        Assert.Equal("Generate FetchXML query", menu.Header);
        Assert.True(menu.Command!.CanExecute(menu.CommandParameter));
        session.Cancel();
        Assert.False(menu.Command.CanExecute(menu.CommandParameter));
        Assert.Empty(provider.GetCommands(new TableColumnNode { LogicalName = "name" }));
    });

    [Theory]
    [InlineData("One-To-Many", "account", "contact", "parentcustomerid", "accountid")]
    [InlineData("Many-To-One", "contact", "account", "accountid", "parentcustomerid")]
    public void FetchXmlRelationshipDataIncludesTheDirectionalJoin(
        string kind, string owner, string partner, string from, string to) => OnSta(() =>
    {
        var node = new TableRelationshipNode
        {
            Parent = new TableGroupNode { Parent = new TableNode { LogicalName = owner } },
            RelationType = kind,
            ReferencedEntity = "account",
            ReferencedAttribute = "accountid",
            ReferencingEntity = "contact",
            ReferencingAttribute = "parentcustomerid",
        };
        var data = new ExplorerODataDragItem(owner + "s", null).CreateDataObject();
        var item = Assert.IsType<FetchXmlExplorerDragItem>(FetchXmlExplorerDragItem.FromNode(node));
        item.WriteTo(data);
        Assert.Equal(new FetchXmlJoin(partner, from, to), FetchXmlExplorerDragItem.Read(data)?.Join);
        Assert.Equal(owner + "s", ExplorerODataDragItem.Read(data)?.EntitySet);
    });

    [Fact]
    public void TableMenuOffersODataGenerationWhenTheEntitySetIsKnown() => OnSta(() =>
    {
        using var session = new CancellationTokenSource();
        var table = new TableNode { LogicalName = "account", EntitySetName = "accounts", SessionToken = session.Token };
        var provider = new TableODataCommandProvider(Mock.Of<ILogger<TableODataCommandProvider>>());
        var menu = Assert.Single(provider.GetCommands(table));
        Assert.Equal("Generate OData request", menu.Header);
        Assert.Equal(new[] { "GET", "PATCH", "POST", "DELETE" }, menu.Children.Select(item => item.Header));
        Assert.All(menu.Children, item => Assert.True(item.Command!.CanExecute(item.CommandParameter)));
        session.Cancel();
        Assert.All(menu.Children, item => Assert.False(item.Command!.CanExecute(item.CommandParameter)));
        Assert.Empty(provider.GetCommands(new TableNode { LogicalName = "account" }));
        Assert.Empty(provider.GetCommands(new TableColumnNode()));
    });

    [Theory]
    [InlineData("GET", "/accounts?$top=10", "status == 200", false, false)]
    [InlineData("PATCH", "/accounts({{rowId}})", "status == 204", true, true)]
    [InlineData("POST", "/accounts", "status == 204", true, false)]
    [InlineData("DELETE", "/accounts({{rowId}})", "status == 204", false, true)]
    public void GeneratedTableDocumentParsesAsOneRequest(string method, string target, string assertion, bool hasJson, bool needsRowId)
    {
        var template = TableODataCommandProvider.CreateTemplate("accounts", method);
        Assert.Equal($"accounts-{method.ToLowerInvariant()}.odata", template.FileName);
        var document = ODataDocument.Parse(template.Content);
        var request = Assert.Single(document.Requests);
        Assert.Null(request.Error);
        Assert.Equal(method, request.Method);
        Assert.Equal(target, request.Target);
        Assert.Equal(assertion, Assert.Single(request.Assertions).Expression);
        Assert.Equal(hasJson ? "{}" : "", request.Body.Trim());
        Assert.Equal(hasJson, request.Headers.Any(header => header is { Key: "Content-Type", Value: "application/json" }));
        Assert.Equal(method == "PATCH", request.Headers.Any(header => header is { Key: "If-Match", Value: "*" }));
        if (needsRowId)
        {
            var error = Assert.Throws<FormatException>(() => document.Resolve(request));
            Assert.Contains("Undefined variable 'rowId'", error.Message);
            const string rowId = "00000000-0000-0000-0000-000000000001";
            document.Variables["rowId"] = rowId;
            Assert.Equal($"/accounts({rowId})", document.Resolve(request).Target);
        }
    }

    [Fact]
    public void BuiltInRootsSeparatePackagesAndStandaloneAssemblies() => OnSta(() =>
    {
        var data = new Mock<IExplorerDataService>();
        var package = new PackageNode { PackageId = Guid.NewGuid() };
        var assembly = new AssemblyNode { AssemblyId = Guid.NewGuid() };
        data.Setup(service => service.LoadPackagesAsync(It.IsAny<CancellationToken>(), null)).ReturnsAsync(new[] { package });
        data.Setup(service => service.LoadAssembliesAsync(It.IsAny<CancellationToken>(), null, null)).ReturnsAsync(new[] { assembly });
        data.Setup(service => service.LoadTablesAsync(It.IsAny<CancellationToken>(), null)).ReturnsAsync(Array.Empty<TableNode>());
        using var vm = new DataverseExplorerViewModel(
            [new TablesCategoryProvider(data.Object), new PluginAssembliesCategoryProvider(data.Object), new PluginPackagesCategoryProvider(data.Object)], Mock.Of<ILogger>());
        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.Equal(new[] { "Plugin Packages", "Plugin Assemblies", "Tables" }, vm.RootNodes.Select(node => node.DisplayName));
        Assert.Same(package, vm.RootNodes[0].Children.Single());
        Assert.Same(assembly, vm.RootNodes[1].Children.Single());
        Assert.Same(vm.RootNodes[0], package.Parent);
        Assert.Same(vm.RootNodes[1], assembly.Parent);
    });

    private static DataverseExplorerViewModel Create(CategoryNode root) => new([new Provider(() => root)], Mock.Of<ILogger>());

    [Fact]
    public void TableSolutionScopeCombinesWithSearchAndSurvivesRefreshInTheSameEnvironment() => OnSta(() =>
    {
        var data = new Mock<IExplorerDataService>(MockBehavior.Strict);
        var solution = new ExplorerSolution(Guid.NewGuid(), "Contoso Core", "contoso_core");
        data.Setup(service => service.ListSolutionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([solution]);
        data.Setup(service => service.LoadTablesAsync(It.IsAny<CancellationToken>(), null)).ReturnsAsync(() =>
            new[] { new TableNode { DisplayName = "Account" }, new TableNode { DisplayName = "External order" } });
        data.Setup(service => service.LoadTablesAsync(It.IsAny<CancellationToken>(), solution.SolutionId)).ReturnsAsync(() =>
            new[]
            {
                new TableNode { DisplayName = "Account", ModifiedOn = DateTimeOffset.UtcNow.AddHours(-1) },
                new TableNode { DisplayName = "Legacy account", ModifiedOn = DateTimeOffset.UtcNow.AddHours(-4) }
            });
        Uri environment = new("https://contoso.crm.dynamics.com");
        using var vm = new DataverseExplorerViewModel([new TablesCategoryProvider(data.Object)], Mock.Of<ILogger>(),
            getEnvironment: () => Task.FromResult(ExplorerTests.EnvironmentAt(environment)), data: data.Object);
        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.Same(solution, Assert.Single(vm.ListSolutionsAsync(CancellationToken.None).GetAwaiter().GetResult()));

        vm.ApplySearchAsync("order", false, null).GetAwaiter().GetResult();
        vm.SetSolutionAsync(solution).GetAwaiter().GetResult();
        Assert.Same(solution, vm.Solution);
        Assert.Empty(vm.VisibleRoots);
        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.Same(solution, vm.Solution);
        Assert.Equal("order", vm.SearchText);
        Assert.Empty(vm.VisibleRoots);

        var (searchText, updatedWithin) = ExplorerSearch.Parse("account updated:120m");
        vm.ApplySearchAsync(searchText, false, updatedWithin).GetAwaiter().GetResult();
        Assert.Equal("Account", Assert.Single(Assert.Single(vm.RootNodes).VisibleChildren.Cast<ExplorerNodeBase>()).DisplayName);
        vm.ClearSearchAsync().GetAwaiter().GetResult();
        Assert.Equal(2, Assert.Single(vm.RootNodes).VisibleChildren.Cast<ExplorerNodeBase>().Count());
        vm.SetSolutionAsync(null).GetAwaiter().GetResult();
        Assert.Equal(2, Assert.Single(vm.RootNodes).Children.Count);
        vm.SetSolutionAsync(solution).GetAwaiter().GetResult();
        environment = new Uri("https://other.crm.dynamics.com");
        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.Null(vm.Solution);
        Assert.Equal(2, Assert.Single(vm.RootNodes).Children.Count);
    });

    [Fact]
    public void PackageLoaderUsesMetadataOnlyAndLoadsAssembliesForTheSelectedPackage() => OnSta(() =>
    {
        var packageId = Guid.NewGuid();
        var requests = new List<string>();
        var webApi = new Mock<IWebApiService>();
        webApi.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginPackage>>>(), false, It.IsAny<CancellationToken>()))
            .Callback<WebApiRequest<ODataQueryResponse<PluginPackage>>, bool, CancellationToken>((request, _, _) => requests.Add(request.RequestUri!.OriginalString))
            .ReturnsAsync(new ODataQueryResponse<PluginPackage> { Value = [new PluginPackage { Id = packageId, Name = "Contoso", Version = "1.2.3" }] });
        webApi.Setup(service => service.SendAsync(It.IsAny<WebApiRequest<ODataQueryResponse<PluginAssembly>>>(), false, It.IsAny<CancellationToken>()))
            .Callback<WebApiRequest<ODataQueryResponse<PluginAssembly>>, bool, CancellationToken>((request, _, _) => requests.Add(request.RequestUri!.OriginalString))
            .ReturnsAsync(new ODataQueryResponse<PluginAssembly> { Value = [new PluginAssembly { Id = Guid.NewGuid(), Name = "Contoso.Plugins" }] });
        var data = new ExplorerDataService(webApi.Object, Mock.Of<ILogger<ExplorerDataService>>(), Mock.Of<IExplorerTableMetadataClient>());
        var package = Assert.Single(data.LoadPackagesAsync(CancellationToken.None).GetAwaiter().GetResult());
        Assert.Equal(packageId, package.PackageId);
        Assert.Equal("1.2.3", package.Version);
        Assert.True(package.CanLoadChildren);
        package.LoadChildrenAsync!(CancellationToken.None).GetAwaiter().GetResult();
        Assert.Same(package, Assert.Single(package.Children).Parent);
        data.LoadAssembliesAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.Contains("_packageid_value eq " + packageId, requests[1]);
        Assert.Contains("_packageid_value eq null", requests[2]);
        var solutionId = Guid.NewGuid();
        data.LoadPackagesAsync(CancellationToken.None, solutionId).GetAwaiter().GetResult();
        data.LoadAssembliesAsync(CancellationToken.None, solutionId: solutionId).GetAwaiter().GetResult();
        var packageQuery = Uri.UnescapeDataString(requests[3]);
        var assemblyQuery = Uri.UnescapeDataString(requests[4]);
        Assert.Contains("from='objectid' to='pluginpackageid' link-type='exists'", packageQuery);
        Assert.Contains("from='objectid' to='pluginassemblyid' link-type='exists'", assemblyQuery);
        Assert.Contains("attribute='packageid' operator='null'", assemblyQuery);
        Assert.All(new[] { packageQuery, assemblyQuery }, query =>
            Assert.Contains($"attribute='solutionid' operator='eq' value='{solutionId}'", query));
        Assert.All(requests, request => Assert.DoesNotContain("content", request));
    });

    [Fact]
    public void TableListAndSingleTableReloadUseTheBackend() => OnSta(() =>
    {
        var metadata = new Mock<IExplorerTableMetadataClient>(MockBehavior.Strict);
        var account = new ExplorerTable(Guid.NewGuid(), "account", "Account", "accounts", "Account", "Customer account",
            "Standard", "accountid", "name", "UserOwned", null);
        metadata.Setup(client => client.ListAsync(null, CancellationToken.None, null)).ReturnsAsync([account]);
        metadata.SetupSequence(client => client.ListAsync("account", CancellationToken.None, null))
            .ReturnsAsync([account with { DisplayName = "Renamed account" }])
            .ReturnsAsync([]);
        var service = new ExplorerDataService(new Mock<IWebApiService>(MockBehavior.Strict).Object,
            Mock.Of<ILogger<ExplorerDataService>>(), metadata.Object);
        var table = Assert.Single(service.LoadTablesAsync(CancellationToken.None).GetAwaiter().GetResult());
        Assert.Equal(account.MetadataId.ToString(), table.Id);
        Assert.Equal("account", table.LogicalName);
        Assert.Equal("Account", table.DisplayName);
        Assert.Equal("Customer account", table.Description);
        Assert.Equal("UserOwned", table.OwnershipType);
        Assert.False(table.AreChildrenLoaded);
        Assert.NotNull(table.LoadChildrenAsync);
        Assert.Equal("Renamed account", table.ReloadAsync!(CancellationToken.None).GetAwaiter().GetResult()!.DisplayName);
        Assert.Null(table.ReloadAsync!(CancellationToken.None).GetAwaiter().GetResult());
    });

    [Fact]
    public void TableLoaderUsesBackendMetadataAndKeepsTheExistingExplorerGroups() => OnSta(() =>
    {
        var webApi = new Mock<IWebApiService>(MockBehavior.Strict);
        var metadata = new Mock<IExplorerTableMetadataClient>(MockBehavior.Strict);
        var formId = Guid.NewGuid();
        var viewId = Guid.NewGuid();
        var children = new DataverseTableMetadata(
            [
                new("name", "Name", "Account Name", "Display name", "String", false, true, false, null),
                new("parentaccountidname", null, "parentaccountidname", "", "String", null, null, null, null, "parentaccountid"),
                new("accountcategorycodename", null, "accountcategorycodename", "", "Virtual", null, null, null, null, "accountcategorycode"),
                new("example_name", null, "example_name", "", "String", null, null, null, null),
                new("example_virtual", null, "example_virtual", "", "Virtual", null, null, null, null)
            ],
            [new(DataverseRelationshipKind.OneToMany, "account_contacts", "account", "accountid", "contact", "parentcustomerid", null)],
            [new("account_key", "Account_Key", "Account Key", ["name", "accountnumber"])]);
        metadata.Setup(client => client.ReadChildrenAsync("account", CancellationToken.None)).ReturnsAsync(new ExplorerTableChildren(children,
            [new(formId, "General", null, 2, 1, 1, true, null, "accountmain")],
            [new(viewId, "Active Accounts", null, 0, true, false, null)]));
        var data = new ExplorerDataService(webApi.Object, Mock.Of<ILogger<ExplorerDataService>>(), metadata.Object);
        var table = new TableNode { LogicalName = "account" };
        data.LoadTableChildrenAsync(table, CancellationToken.None).GetAwaiter().GetResult();

        Assert.Equal(["Columns", "Relations", "Keys", "Forms", "Views"], table.Children.Select(group => group.DisplayName));
        Assert.All(table.Children, group => Assert.Same(table, group.Parent));
        var columns = table.Children[0].Children.Cast<TableColumnNode>().ToArray();
        Assert.Equal(["name", "example_name", "example_virtual"], columns.Select(columnNode => columnNode.LogicalName));
        var column = columns[0];
        Assert.Equal("account:column:name", column.Id);
        Assert.Equal("Account Name", column.DisplayName);
        Assert.True(column.IsPrimaryName);
        Assert.Same(table.Children[0], column.Parent);
        var relation = Assert.IsType<TableRelationshipNode>(Assert.Single(table.Children[1].Children));
        Assert.Equal("One-To-Many", relation.RelationType);
        Assert.Equal("parentcustomerid", relation.ReferencingAttribute);
        var key = Assert.IsType<TableKeyNode>(Assert.Single(table.Children[2].Children));
        Assert.Equal("name, accountnumber", key.KeyAttributes);
        var form = Assert.IsType<TableFormNode>(Assert.Single(table.Children[3].Children));
        Assert.Equal(formId, form.FormId);
        Assert.Equal("Main", form.FormType);
        Assert.Equal("Active", form.FormActivationState);
        Assert.Equal("AirForm", form.FormPresentation);
        var view = Assert.IsType<TableViewNode>(Assert.Single(table.Children[4].Children));
        Assert.Equal(viewId, view.ViewId);
        Assert.Equal("Active Accounts", view.DisplayName);
        Assert.True(view.IsQuickFindQuery);
        Assert.True(table.AreChildrenLoaded);
        metadata.Verify(client => client.ReadChildrenAsync("account", CancellationToken.None), Times.Once);
    });

    [Fact]
    public void RefreshMenuIsLimitedToUsefulNodes() => OnSta(() =>
    {
        var root = new CategoryNode();
        root.SetArtifactCategory("Assemblies");
        var package = new PackageNode();
        var provider = new RefreshExplorerCommandProvider();
        foreach (var node in new ExplorerNodeBase[] { root, package, new TableNode(), new AssemblyNode { Parent = root } })
        {
            node.ReloadAsync = _ => Task.FromResult<ExplorerNodeBase?>(node);
            node.RefreshAsync = () => Task.CompletedTask;
            Assert.Equal("Refresh", Assert.Single(provider.GetCommands(node)).Header);
        }
        foreach (var node in new ExplorerNodeBase[] { new PluginTypeNode(), new CustomApiNode(), new TableColumnNode(), new AssemblyNode { Parent = package }, new CategoryNode { Parent = package } })
        {
            node.ReloadAsync = _ => Task.FromResult<ExplorerNodeBase?>(node);
            node.RefreshAsync = () => Task.CompletedTask;
            Assert.Empty(provider.GetCommands(node));
        }
    });

    [Fact]
    public void BranchRefreshPreservesSearchExpansionAndSelectionWithoutChangingSiblings() => OnSta(() =>
    {
        var root = new CategoryNode();
        var old = LoadedAssembly("target", "Old name");
        var sibling = LoadedAssembly("other", "Other");
        root.Children.Add(old);
        root.Children.Add(sibling);
        var replacement = LoadedAssembly("target", "New name");
        old.ReloadAsync = _ => Task.FromResult<ExplorerNodeBase?>(replacement);
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        old.IsExpanded = true;
        vm.SelectedNode = old.Children[0];
        vm.ApplySearchAsync("Needle", false, null).GetAwaiter().GetResult();
        var oldToken = old.Children[0].SessionToken;
        vm.RefreshNodeAsync(old).GetAwaiter().GetResult();
        Assert.Same(replacement, root.Children[0]);
        Assert.Same(sibling, root.Children[1]);
        Assert.True(replacement.IsExpanded);
        Assert.Same(replacement.Children[0], vm.SelectedNode);
        Assert.Equal("Needle", vm.SearchText);
        Assert.True(oldToken.IsCancellationRequested);
        Assert.False(sibling.SessionToken.IsCancellationRequested);
        Assert.Same(root, replacement.Parent);
    });

    [Fact]
    public void FailedRefreshKeepsExistingBranchAndCanRetry() => OnSta(() =>
    {
        var root = new CategoryNode();
        var old = LoadedAssembly("target", "Old");
        root.Children.Add(old);
        var attempts = 0;
        old.ReloadAsync = _ => ++attempts == 1
            ? Task.FromException<ExplorerNodeBase?>(new InvalidOperationException("offline"))
            : Task.FromResult<ExplorerNodeBase?>(LoadedAssembly("target", "New"));
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.SelectedNode = old.Children[0];
        vm.RefreshNodeAsync(old).GetAwaiter().GetResult();
        Assert.Same(old, root.Children[0]);
        Assert.NotNull(old.LoadError);
        Assert.False(old.SessionToken.IsCancellationRequested);
        Assert.Same(old.Children[0], vm.SelectedNode);
        vm.RefreshNodeAsync(old).GetAwaiter().GetResult();
        Assert.Equal("New", root.Children[0].DisplayName);
        Assert.Null(root.Children[0].LoadError);
    });

    [Fact]
    public void DeletedNodeIsRemovedAndOldMenusAndExpansionAreIgnored() => OnSta(() =>
    {
        var root = new CategoryNode();
        var old = new PackageNode { Id = "deleted", ReloadAsync = _ => Task.FromResult<ExplorerNodeBase?>(null) };
        root.Children.Add(old);
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.SelectedNode = old;
        var menu = Assert.Single(new RefreshExplorerCommandProvider().GetCommands(old));
        vm.RefreshNodeAsync(old).GetAwaiter().GetResult();
        Assert.Empty(root.Children);
        Assert.Null(vm.SelectedNode);
        Assert.False(menu.Command!.CanExecute(null));
        old.LoadChildrenAsync = _ => throw new InvalidOperationException("Detached load must not run");
        vm.LoadNodeAsync(old).GetAwaiter().GetResult();
        Assert.Null(old.LoadError);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegistrationRefreshChangesOnlyAffectedBranchAndHandlesRemoval(bool removed) => OnSta(() =>
    {
        var environment = new Uri("https://example.crm.dynamics.com/api/data/v9.2/");
        var id = Guid.NewGuid();
        var calls = 0;
        var provider = new Provider(() =>
        {
            var root = new CategoryNode { Id = "Assemblies" };
            root.SetArtifactCategory("Assemblies");
            root.LoadChildrenAsync = _ =>
            {
                calls++;
                if (!removed || calls == 1) root.Children.Add(LoadedAssembly(id.ToString(), "Version " + calls));
                root.Children.Add(LoadedAssembly("unrelated", "Unrelated"));
                return Task.CompletedTask;
            };
            return root;
        });
        using var vm = new DataverseExplorerViewModel([provider], Mock.Of<ILogger>(), getEnvironment: () => Task.FromResult(ExplorerTests.EnvironmentAt(environment)));
        vm.RefreshAsync().GetAwaiter().GetResult();
        var original = vm.RootNodes[0];
        var unrelated = original.Children[1];
        vm.SelectedNode = original.Children[0].Children[0];
        vm.RefreshRegistrationAsync(new(new Uri("https://other.crm.dynamics.com/api/data/v9.2/"), null, id)).GetAwaiter().GetResult();
        Assert.Equal(1, calls);
        vm.RefreshRegistrationAsync(new(environment, null, id)).GetAwaiter().GetResult();
        Assert.Equal(2, calls);
        Assert.Same(unrelated, vm.RootNodes[0].Children.Last());
        Assert.False(unrelated.SessionToken.IsCancellationRequested);
        if (removed) Assert.Null(vm.SelectedNode);
        else
        {
            Assert.Equal("Version 2", vm.RootNodes[0].Children[0].DisplayName);
            Assert.Same(vm.RootNodes[0].Children[0].Children[0], vm.SelectedNode);
        }
    });

    [Fact]
    public void InFlightRefreshCannotPublishAfterFullRefresh() => OnSta(() =>
    {
        var pending = new TaskCompletionSource<ExplorerNodeBase?>();
        var old = new PackageNode { Id = "old", ReloadAsync = _ => pending.Task };
        var root = new CategoryNode();
        root.Children.Add(old);
        var latest = new CategoryNode();
        var calls = 0;
        using var vm = new DataverseExplorerViewModel([new Provider(() => ++calls == 1 ? root : latest)], Mock.Of<ILogger>());
        vm.RefreshAsync().GetAwaiter().GetResult();
        var refresh = vm.RefreshNodeAsync(old);
        vm.RefreshAsync().GetAwaiter().GetResult();
        pending.SetResult(new PackageNode { Id = "stale" });
        refresh.GetAwaiter().GetResult();
        Assert.Same(latest, vm.RootNodes.Single());
        Assert.Same(old, root.Children.Single());
        Assert.True(old.SessionToken.IsCancellationRequested);
    });

    private static AssemblyNode LoadedAssembly(string id, string name)
    {
        var node = new AssemblyNode { Id = id, DisplayName = name, AreChildrenLoaded = true };
        node.Children.Add(new PluginTypeNode { Id = "plugin", DisplayName = "Needle", Parent = node, AreChildrenLoaded = true });
        return node;
    }

    [Fact]
    public void PackageRefreshReloadsPreviouslyLoadedAssembliesAndLeavesUnopenedOnesLazy() => OnSta(() =>
    {
        var root = new CategoryNode();
        var old = new PackageNode { Id = "package", AreChildrenLoaded = true };
        var loaded = LoadedAssembly("loaded", "Loaded");
        loaded.IsExpanded = true;
        old.Children.Add(loaded);
        old.Children.Add(new AssemblyNode { Id = "lazy" });
        root.Children.Add(old);
        var replacement = new PackageNode { Id = "package" };
        var loadedCalls = 0;
        replacement.LoadChildrenAsync = _ =>
        {
            var assembly = new AssemblyNode { Id = "loaded" };
            assembly.LoadChildrenAsync = _ =>
            {
                loadedCalls++;
                assembly.Children.Add(new PluginTypeNode { Id = "plugin", DisplayName = "Updated plugin" });
                return Task.CompletedTask;
            };
            replacement.Children.Add(assembly);
            replacement.Children.Add(new AssemblyNode { Id = "lazy", LoadChildrenAsync = _ => throw new InvalidOperationException("Must remain lazy") });
            return Task.CompletedTask;
        };
        old.ReloadAsync = _ => Task.FromResult<ExplorerNodeBase?>(replacement);
        using var vm = Create(root);
        vm.RefreshAsync().GetAwaiter().GetResult();
        vm.SelectedNode = loaded.Children[0];
        vm.RefreshNodeAsync(old).GetAwaiter().GetResult();
        Assert.Equal(1, loadedCalls);
        Assert.Equal("Updated plugin", vm.SelectedNode!.DisplayName);
        Assert.True(replacement.Children[0].IsExpanded);
        Assert.True(replacement.Children[1].CanLoadChildren);
        Assert.Same(replacement.Children[0], vm.SelectedNode.Parent);
    });

    [Fact]
    public void RegistrationRefreshDiscoversNewPackagesWithoutLoadingTheirAssemblies() => OnSta(() =>
    {
        var environment = new Uri("https://example.crm.dynamics.com/api/data/v9.2/");
        var id = Guid.NewGuid();
        var calls = 0;
        var provider = new Provider(() =>
        {
            var root = new CategoryNode { Id = "Packages" };
            root.SetArtifactCategory("Packages");
            root.LoadChildrenAsync = _ =>
            {
                if (++calls > 1) root.Children.Add(new PackageNode
                {
                    Id = id.ToString(), PackageId = id,
                    LoadChildrenAsync = _ => throw new InvalidOperationException("New packages should remain lazy"),
                });
                return Task.CompletedTask;
            };
            return root;
        });
        using var vm = new DataverseExplorerViewModel([provider], Mock.Of<ILogger>(), getEnvironment: () => Task.FromResult(ExplorerTests.EnvironmentAt(environment)));
        vm.RefreshAsync().GetAwaiter().GetResult();
        Assert.Empty(vm.RootNodes[0].Children);
        vm.RefreshRegistrationAsync(new(environment, id, null)).GetAwaiter().GetResult();
        var package = Assert.IsType<PackageNode>(Assert.Single(vm.RootNodes[0].Children));
        Assert.Equal(id, package.PackageId);
        Assert.True(package.CanLoadChildren);
    });

    [Fact]
    public void DisposalUnsubscribesAndQueuedNotificationsAreIgnored() => OnSta(() =>
    {
        var registration = new Mock<IPluginRegistrationService>();
        var vm = new DataverseExplorerViewModel([], Mock.Of<ILogger>(), registration.Object);
        vm.Dispose();
        registration.VerifyRemove(service => service.RegistrationChanged -= It.IsAny<EventHandler<PluginRegistrationChangedEventArgs>>(), Times.Once);
        vm.RefreshRegistrationAsync(new(new Uri("https://example.crm.dynamics.com/api/data/v9.2/"), null, Guid.NewGuid())).GetAwaiter().GetResult();
    });

    private sealed class Provider(Func<CategoryNode> create) : IExplorerCategoryProvider
    {
        public int Order => 0;
        public CategoryNode CreateRoot(Guid? solutionId) => create();
    }
    private sealed class FutureNode : ExplorerNodeBase
    {
        public override string ArtifactCategory => "Future";
    }
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Explorer test timed out.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
