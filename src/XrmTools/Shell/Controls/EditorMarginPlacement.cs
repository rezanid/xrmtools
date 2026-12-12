#nullable enable
namespace XrmTools.Shell.Controls;

using Microsoft.VisualStudio.Text.Editor;
using System;
using System.Windows;
using System.Windows.Controls;

/// <summary>Moves one results view between the editor's right and bottom margins.</summary>
internal sealed class EditorMarginPlacement(FrameworkElement content, bool isRight, Action<bool> configure)
{
    private EditorMarginHost? bottom;
    private EditorMarginHost? right;
    internal bool IsRight { get; private set; } = isRight;
    internal bool CanSwitch => bottom is not null && right is not null;

    internal void Attach(EditorMarginHost host, bool onRight)
    {
        if (onRight) right = host; else bottom = host;
        host.Visibility = onRight == IsRight ? Visibility.Visible : Visibility.Collapsed;
        if (onRight == IsRight) host.Children.Add(content);
    }

    internal void Detach(EditorMarginHost host, bool onRight)
    {
        host.Children.Remove(content);
        if (onRight && ReferenceEquals(right, host)) right = null;
        if (!onRight && ReferenceEquals(bottom, host)) bottom = null;
    }

    internal void Toggle()
    {
        if (!CanSwitch) return;
        var oldHost = IsRight ? right! : bottom!;
        var newHost = IsRight ? bottom! : right!;
        oldHost.Children.Remove(content);
        oldHost.Visibility = Visibility.Collapsed;
        IsRight = !IsRight;
        configure(IsRight);
        newHost.Children.Add(content);
        newHost.Visibility = Visibility.Visible;
    }

    internal void AddMoveCommand(ContextMenu menu)
    {
        var move = new MenuItem();
        menu.Items.Add(move);
        menu.Opened += (_, _) =>
        {
            move.Header = IsRight ? "Move to bottom" : "Move to right";
            move.IsEnabled = CanSwitch;
        };
        move.Click += (_, _) => Toggle();
    }
}

internal sealed class EditorMarginHost : Grid, IWpfTextViewMargin
{
    private readonly EditorMarginPlacement placement;
    private readonly string name;
    private readonly bool isRight;
    private bool disposed;

    internal EditorMarginHost(EditorMarginPlacement placement, string name, bool isRight)
    {
        this.placement = placement;
        this.name = name;
        this.isRight = isRight;
        placement.Attach(this, isRight);
    }

    public FrameworkElement VisualElement => this;
    public double MarginSize => Visibility != Visibility.Visible ? 0 : isRight ? ActualWidth : ActualHeight;
    public bool Enabled => !disposed;
    public ITextViewMargin? GetTextViewMargin(string marginName) => marginName == name ? this : null;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        placement.Detach(this, isRight);
    }
}
