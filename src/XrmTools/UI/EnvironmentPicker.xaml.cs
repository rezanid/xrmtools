#nullable enable
namespace XrmTools.UI;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using XrmTools.DataverseExplorer.Models;
using XrmTools.DataverseExplorer.Services;
using XrmTools.DataverseExplorer.ViewModels;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.Resources;

/// <summary>
/// Combined Explorer navigation. Environment selection and solution filtering retain their separate view models.
/// </summary>
public partial class EnvironmentPicker : UserControl
{
    private DataverseExplorerViewModel? explorer;
    private ExplorerSolution[]? solutions;
    private ListCollectionView? solutionChoices;
    private bool loadingSolutions;
    private bool settingTab;
    private int solutionListVersion;
    internal ILogger? Logger { get; set; }

    public EnvironmentPicker()
    {
        InitializeComponent();
        DropdownContent.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = PickerSurface });
        Filter.HintText = Strings.Picker_FilterHint;
        Filter.ToolTip = Strings.Picker_FilterToolTip;
        AutomationProperties.SetName(Filter, Strings.Picker_FilterHint);
        AutomationProperties.SetName(List, Strings.Picker_ListName);
        NoMatches.Text = Strings.Picker_NoMatches;
        SetAction(SignInButton, Strings.Picker_SignIn);
        SetAction(SwitchAccountButton, Strings.Picker_SwitchAccount);
        SetAction(SignOutButton, Strings.Picker_SignOut);
        SetAction(EditButton, Strings.Picker_EditEnvironment);
        SetAction(AddButton, Strings.Picker_Add);
        SetAction(ManageButton, Strings.Picker_Manage);
        EnvironmentsTab.Header = Strings.Picker_EnvironmentsTab;
        SolutionsTab.Header = Strings.Picker_SolutionsTab;
        AutomationProperties.SetName(ChevronButton, Strings.Picker_OpenNavigation);
        PickerButton.SetBinding(AutomationProperties.NameProperty,
            new Binding(nameof(EnvironmentPickerViewModel.Caption)) { StringFormat = Strings.Picker_ButtonName });
        foreach (var button in new[] { SignInButton, SwitchAccountButton, SignOutButton, EditButton, AddButton, ManageButton })
            button.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => Dropdown.IsOpen = false));
        Unloaded += (_, e) => { if (ReferenceEquals(e.OriginalSource, this)) Dropdown.IsOpen = false; };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is EnvironmentPickerViewModel previous) previous.SelectExistingRequested -= OnSelectExistingRequested;
            if (e.NewValue is EnvironmentPickerViewModel next) next.SelectExistingRequested += OnSelectExistingRequested;
        };
    }

    private EnvironmentPickerViewModel? ViewModel => DataContext as EnvironmentPickerViewModel;

    private static void SetAction(ContentControl button, string text)
    {
        button.Content = text;
        AutomationProperties.SetName(button, text.Replace("_", ""));
    }

    internal void SetExplorer(DataverseExplorerViewModel? value)
    {
        if (explorer != null) explorer.PropertyChanged -= ExplorerChanged;
        explorer = value;
        SolutionButton.DataContext = value;
        SolutionsTab.DataContext = value;
        if (explorer != null) explorer.PropertyChanged += ExplorerChanged;
        InvalidateSolutions();
    }

    private void ExplorerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DataverseExplorerViewModel.IsLoading) && explorer?.IsLoading == true)
            InvalidateSolutions();
        if (explorer?.IsLoading == true && Tabs.SelectedItem == SolutionsTab && Dropdown.IsOpen)
            Dropdown.IsOpen = false;
    }

    internal void InvalidateSolutions()
    {
        solutionListVersion++;
        solutions = null;
        loadingSolutions = false;
        solutionChoices = null;
        SolutionList.ItemsSource = null;
        SetSolutionStatus(null);
    }

    /// <summary>Opens the environment tab for an InfoBar selection action.</summary>
    public void Open() => _ = OpenTabAsync(0);

    private void OnSelectExistingRequested(object? sender, EventArgs e) => Open();
    private async void PickerButton_Click(object sender, RoutedEventArgs e) => await OpenTabAsync(0);
    private async void SolutionButton_Click(object sender, RoutedEventArgs e) => await OpenTabAsync(1);
    private async void ChevronButton_Click(object sender, RoutedEventArgs e)
    {
        if (Dropdown.IsOpen) Dropdown.IsOpen = false;
        else await OpenTabAsync(Tabs.SelectedIndex == 1 && explorer?.CanPickSolution == true ? 1 : 0);
    }

    internal Task ToggleSolutionPickerAsync()
    {
        if (Dropdown.IsOpen && Tabs.SelectedIndex == 1)
        {
            Dropdown.IsOpen = false;
            return Task.CompletedTask;
        }
        return OpenTabAsync(1);
    }

    internal async Task OpenTabAsync(int tab)
    {
        if (tab == 1 && explorer?.CanPickSolution != true) return;
        if (Dropdown.IsOpen && Tabs.SelectedIndex == tab)
        {
            FocusFilter(tab);
            return;
        }
        settingTab = true;
        try { Tabs.SelectedIndex = tab; }
        finally { settingTab = false; }
        if (tab == 0 && ViewModel is { } viewModel)
        {
            List.SelectedItem = viewModel.Current;
            if (List.SelectedItem is { } current) List.ScrollIntoView(current);
        }
        Dropdown.IsOpen = true;
        await ActivateTabAsync(tab);
    }

    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Tabs) || settingTab || !Dropdown.IsOpen) return;
        await ActivateTabAsync(Tabs.SelectedIndex);
    }

    private async Task ActivateTabAsync(int tab)
    {
        FocusFilter(tab);
        if (tab != 1) return;
        SetSolutionStatus(solutions == null ? "Loading solutions..." : null);
        PopulateSolutionChoices();
        using var gesture = AuthenticationGesture.Begin(Strings.Auth_Operation_ListSolutions);
        await LoadSolutionListAsync();
    }

    private void FocusFilter(int tab)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (Dropdown.IsOpen && Tabs.SelectedIndex == tab)
                (tab == 0 ? Filter : SolutionSearch).Focus();
        }));
    }

    private async void List_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(List, source) is ListBoxItem { DataContext: EnvironmentChoice choice })
            await SelectAsync(choice);
    }

    private async void Dropdown_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dropdown.IsOpen = false;
            (Tabs.SelectedIndex == 0 ? PickerButton : SolutionButton).Focus();
            return;
        }
        if (Tabs.SelectedIndex == 1)
        {
            await SolutionPickerKeyDownAsync(e);
            return;
        }
        if (e.Key == Key.Down && Filter.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            var first = List.Items.Cast<EnvironmentChoice>().FirstOrDefault();
            if (first == null) return;
            List.SelectedItem = first;
            List.ScrollIntoView(first);
            if (List.ItemContainerGenerator.ContainerFromItem(first) is ListBoxItem item) item.Focus();
            else List.Focus();
            return;
        }
        if (e.Key != Key.Enter || !(Filter.IsKeyboardFocusWithin || List.IsKeyboardFocusWithin)) return;
        e.Handled = true;
        // Enter in the filter picks the single match; in the list it picks the highlighted environment.
        var choice = List.IsKeyboardFocusWithin
            ? List.SelectedItem as EnvironmentChoice
            : List.Items.Count == 1 ? List.Items[0] as EnvironmentChoice : null;
        if (choice != null) await SelectAsync(choice);
    }

    private async System.Threading.Tasks.Task SelectAsync(EnvironmentChoice choice)
    {
        if (ViewModel is { } viewModel) await viewModel.SelectAsync(choice);
        Dropdown.IsOpen = false;
        PickerButton.Focus();
    }

    private async Task LoadSolutionListAsync()
    {
        if (explorer is not { CanPickSolution: true } viewModel || solutions != null || loadingSolutions) return;
        loadingSolutions = true;
        var version = solutionListVersion;
        try
        {
            var result = await viewModel.ListSolutionsAsync(CancellationToken.None);
            if (version != solutionListVersion) return;
            solutions = result;
            PopulateSolutionChoices();
            UpdateSolutionSearchStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            if (version == solutionListVersion) SetSolutionStatus(ex.Message);
        }
        catch (Exception ex)
        {
            Logger?.LogError(ex, "Could not load Dataverse solutions.");
            if (version == solutionListVersion) SetSolutionStatus("Could not load solutions. Reopen the picker to retry.");
        }
        finally { if (version == solutionListVersion) loadingSolutions = false; }
    }

    private void PopulateSolutionChoices()
    {
        var selected = explorer?.Solution;
        var choices = new List<SolutionChoice> { new(DataverseExplorerViewModel.AllComponents, null) };
        if (solutions != null) choices.AddRange(solutions.Select(solution => new SolutionChoice(SolutionLabel(solution), solution)));
        solutionChoices = new ListCollectionView(choices) { Filter = MatchesSolutionQuery };
        SolutionList.ItemsSource = solutionChoices;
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
        solutionChoices?.Refresh();
        UpdateSolutionSearchStatus();
    }

    private void UpdateSolutionSearchStatus()
    {
        if (solutions != null)
            SetSolutionStatus(SolutionList.Items.Count == 1 && SolutionSearch.Text.Trim().Length != 0 ? "No matching solutions." : null);
    }

    private async void SolutionList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SolutionList, source) is ListBoxItem { DataContext: SolutionChoice choice })
            await ApplySolutionAsync(choice.Solution);
    }

    private async Task SolutionPickerKeyDownAsync(KeyEventArgs e)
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
        if (e.Key != Key.Enter || !(SolutionSearch.IsKeyboardFocusWithin || SolutionList.IsKeyboardFocusWithin)) return;
        e.Handled = true;
        var input = SolutionSearch.Text.Trim();
        if ((SolutionList.IsKeyboardFocusWithin || input.Length == 0) && SolutionList.SelectedItem is SolutionChoice selected)
            await ApplySolutionAsync(selected.Solution);
        else if (input.Equals(DataverseExplorerViewModel.AllComponents, StringComparison.OrdinalIgnoreCase))
            await ApplySolutionAsync(null);
        else if (solutions != null && input.Length != 0)
        {
            var matches = FindSolutions(solutions, input);
            if (matches.Length == 1) await ApplySolutionAsync(matches[0]);
            else SetSolutionStatus(matches.Length == 0 ? "No matching solutions." : "Several solutions match. Select one from the list.");
        }
    }

    internal async Task ApplySolutionAsync(ExplorerSolution? solution)
    {
        if (explorer is not { CanPickSolution: true } viewModel) return;
        await viewModel.SetSolutionAsync(solution);
        if (viewModel.Solution?.SolutionId != solution?.SolutionId) return;
        Dropdown.IsOpen = false;
        SolutionButton.Focus();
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
}
#nullable restore
