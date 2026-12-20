#nullable enable
namespace XrmTools.FetchXml;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using XrmTools.FetchXml.Model;
using XrmTools.Shell.Styles;
using Button = XrmTools.Shell.Controls.Button;
using DialogWindow = XrmTools.Shell.Controls.DialogWindow;
using TextBlock = XrmTools.Shell.Controls.TextBlock;
using TextBox = XrmTools.Shell.Controls.TextBox;

internal sealed class FetchXmlParameterDialog : DialogWindow
{
    private readonly List<(FetchParameter Parameter, TextBox Input)> fields = [];

    internal FetchXmlParameterDialog(IReadOnlyList<FetchParameter> parameters,
        string title = "FetchXML Query Parameters", string action = "Execute")
    {
        Title = title;
        Width = 480;
        MaxHeight = Math.Min(600, SystemParameters.WorkArea.Height);
        SizeToContent = SizeToContent.Height;

        var layout = new DockPanel { Margin = new Thickness(16) };
        var buttons = new StackPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Orientation = Orientation.Horizontal,
        };
        var execute = new Button { Content = action, IsDefault = true, MinWidth = 80, Kind = ButtonKind.Standard };
        execute.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(execute);
        buttons.Children.Add(new Button
        {
            Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0),
            Kind = ButtonKind.Standard,
        });
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);

        var inputs = new StackPanel();
        foreach (var group in parameters.GroupBy(parameter => (parameter.Name, parameter.IsElementParameter)))
        {
            var parameter = group.First();
            var label = parameter.IsElementParameter ? $"{parameter.Name} (XML)" : parameter.Name;
            inputs.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            var input = new TextBox
            {
                Text = parameter.DefaultValue ?? string.Empty,
                AcceptsReturn = parameter.IsElementParameter,
                MinLines = parameter.IsElementParameter ? 3 : 1,
                MaxLines = parameter.IsElementParameter ? 8 : 1,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 4, 0, 10),
            };
            AutomationProperties.SetName(input, label);
            inputs.Children.Add(input);
            fields.Add((parameter, input));
        }
        layout.Children.Add(new ScrollViewer { Content = inputs, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
        Loaded += (_, _) =>
        {
            var input = fields[0].Input;
            input.Focus();
            input.SelectAll();
        };
    }

    internal IReadOnlyDictionary<(string Name, bool IsElementParameter), string> GetOverrides(bool includeUnchanged = false)
    {
        var values = new Dictionary<(string Name, bool IsElementParameter), string>();
        foreach (var (parameter, input) in fields)
        {
            if (includeUnchanged || !string.Equals(input.Text, parameter.DefaultValue ?? string.Empty, StringComparison.Ordinal))
                values.Add((parameter.Name, parameter.IsElementParameter), input.Text);
        }
        return values;
    }
}
