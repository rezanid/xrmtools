#nullable enable
namespace XrmTools.Shell.Controls;

using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using System.Windows;
using System.Windows.Automation;
using XrmTools.Shell.Styles;

internal static class EditorToolbarButton
{
    internal static Button IconButton()
    {
        var image = new CrispImage { Width = 16, Height = 16 };
        var button = new Button
        {
            Content = image,
            Kind = ButtonKind.Subtle,
            Width = 28, MinWidth = 0, Padding = new Thickness(4), Margin = new Thickness(2, 0, 0, 0),
        };
        button.IsEnabledChanged += (_, e) => image.Grayscale = !(bool)e.NewValue;
        return button;
    }

    internal static void SetIconButtonAction(Button button, ImageMoniker moniker, string label, string? shortcut = null)
    {
        ((CrispImage)button.Content).Moniker = moniker;
        button.ToolTip = shortcut is null ? label : $"{label} ({shortcut})";
        AutomationProperties.SetName(button, label);
    }
}
