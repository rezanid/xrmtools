namespace XrmTools.Tests.FetchXml;

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using XrmTools.FetchXml.Margin;
using XrmTools.Shell.Styles;
using Xunit;
using DropDownButton = XrmTools.Shell.Controls.DropDownButton;
using ProgressControl = XrmTools.Shell.Controls.ProgressControl;
using Separator = XrmTools.Shell.Controls.Separator;

public class FetchXmlResultActionsTests
{
    [Fact]
    public Task ResultHeaderTreatsUnderscoresAsLiteralText() => OnStaThread(() =>
    {
        var presenter = new ContentPresenter
        {
            Content = "joined_business_unit",
            ContentTemplate = BrowserMargin.CreateResultHeaderTemplate(),
            RecognizesAccessKey = true
        };
        presenter.Measure(new Size(400, 50));
        presenter.Arrange(new Rect(0, 0, 400, 50));
        presenter.UpdateLayout();
        var text = Assert.IsType<TextBlock>(VisualTreeHelper.GetChild(presenter, 0));
        Assert.Equal("joined_business_unit", text.Text);
    });

    [Fact]
    public Task SaveMenuUsesTheShellSeparator() => OnStaThread(() =>
    {
        var actions = new FetchXmlResultActions(() => null, () => null, null);
        var save = Assert.IsType<StackPanel>(actions.Children[1]);
        var menu = Assert.IsType<XrmTools.Shell.Controls.ContextMenu>(Assert.IsType<DropDownButton>(save.Children[1]).DropDown);
        Assert.IsType<Separator>(menu.Items[3]);
        Assert.Equal("Save all results", Assert.IsType<XrmTools.Shell.Controls.MenuItem>(menu.Items[4]).Header);
    });

    [Fact]
    public Task ExportBarAnimatesAfterLayoutAndUpdatesWhenResized() => OnStaThread(() =>
    {
        var actions = new FetchXmlResultActions(() => null, () => null, null);
        var panel = Assert.IsType<StackPanel>(actions.ExportProgress);
        var bar = Assert.IsType<ProgressControl>(panel.Children[1]);
        Assert.Equal(ProgressKind.BarIndeterminate, bar.Kind);
        using var source = new HwndSource(new HwndSourceParameters("FetchXML progress test") { Width = 400, Height = 100 });
        source.RootVisual = panel;
        bar.IsRunning = true;
        panel.Visibility = Visibility.Visible;
        Arrange(200);
        var indicator = Assert.IsAssignableFrom<FrameworkElement>(bar.Template.FindName("PART_Indicator", bar));
        var first = Assert.IsType<TranslateTransform>(indicator.RenderTransform);
        Assert.True(first.HasAnimatedProperties);
        Assert.Equal(50, indicator.ActualWidth);

        Arrange(320);
        Assert.Equal(80, indicator.ActualWidth);
        var resized = Assert.IsType<TranslateTransform>(indicator.RenderTransform);
        Assert.NotSame(first, resized);
        Assert.True(resized.HasAnimatedProperties);
        bar.IsRunning = false;
        Assert.False(resized.HasAnimatedProperties);

        void Arrange(double width)
        {
            panel.Width = width;
            panel.Measure(new Size(width, 100));
            panel.Arrange(new Rect(0, 0, width, 100));
            panel.UpdateLayout();
        }
    });

    private static Task OnStaThread(Action action)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { action(); completion.SetResult(true); }
            catch (Exception exception) { completion.SetException(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
