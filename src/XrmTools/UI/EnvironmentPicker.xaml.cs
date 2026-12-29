#nullable enable
namespace XrmTools.UI;

using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using XrmTools.Resources;

/// <summary>
/// The reusable environment picker: a button showing the selected environment and a searchable list with the current
/// environment's authentication actions. Bind <see cref="FrameworkElement.DataContext"/> to an <see cref="EnvironmentPickerViewModel"/>.
/// </summary>
public partial class EnvironmentPicker : UserControl
{
    public EnvironmentPicker()
    {
        InitializeComponent();
        DropdownContent.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = PickerButton });
        Filter.HintText = Strings.Picker_FilterHint;
        Filter.ToolTip = Strings.Picker_FilterToolTip;
        AutomationProperties.SetName(Filter, Strings.Picker_FilterHint);
        AutomationProperties.SetName(List, Strings.Picker_ListName);
        NoMatches.Text = Strings.Picker_NoMatches;
        SetAction(SignInButton, Strings.Picker_SignIn);
        SetAction(SwitchAccountButton, Strings.Picker_SwitchAccount);
        SetAction(SignOutButton, Strings.Picker_SignOut);
        SetAction(EditButton, Strings.Picker_EditEnvironment);
        SetAction(TestButton, Strings.Picker_TestConnection);
        SetAction(AddButton, Strings.Picker_Add);
        SetAction(ManageButton, Strings.Picker_Manage);
        PickerButton.SetBinding(AutomationProperties.NameProperty,
            new Binding(nameof(EnvironmentPickerViewModel.Caption)) { StringFormat = Strings.Picker_ButtonName });
        // Every action opens a dialog or changes the selection, so the list closes first.
        DropdownContent.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => Dropdown.IsOpen = false));
        Unloaded += (_, _) => Dropdown.IsOpen = false;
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

    /// <summary>Opens the list with the keyboard focus in its filter.</summary>
    public void Open()
    {
        if (ViewModel is not { } viewModel) return;
        viewModel.Query = "";
        List.SelectedItem = viewModel.Current;
        if (List.SelectedItem is { } current) List.ScrollIntoView(current);
        Dropdown.IsOpen = true;
        Filter.Focus();
    }

    private void OnSelectExistingRequested(object? sender, EventArgs e) => Open();

    private void PickerButton_Click(object sender, RoutedEventArgs e)
    {
        if (Dropdown.IsOpen) Dropdown.IsOpen = false;
        else Open();
    }

    private void Dropdown_Closed(object? sender, EventArgs e)
    {
        if (ViewModel is { } viewModel) viewModel.Query = "";
    }

    private async void List_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(List, source) is ListBoxItem { DataContext: EnvironmentChoice choice })
            await SelectAsync(choice);
    }

    private async void Dropdown_PreviewKeyDown(object sender, KeyEventArgs e)
    {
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
        Dropdown.IsOpen = false;
        PickerButton.Focus();
        if (ViewModel is { } viewModel) await viewModel.SelectAsync(choice);
    }
}
#nullable restore
