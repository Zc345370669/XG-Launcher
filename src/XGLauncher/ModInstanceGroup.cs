// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;

namespace XGLauncher;

internal sealed class ModInstanceGroup : Border
{
    private readonly StackPanel content = new();
    private readonly StackPanel body = new() { Spacing = 5, Margin = new(9, 0, 9, 7) };
    private readonly LucideIcon arrow = new("chevron-right", 14);
    private readonly RotateTransform direction = new();
    private readonly TextBlock count = Line("", 12);
    private readonly TextBlock status = Line("", 12);
    private readonly TextBlock detail = Line("", 12);
    private readonly TextBlock progress = Line("", 12);
    private double scrollY;
    private bool restoring;
    private bool open;

    internal Instance Instance { get; }
    internal Button Header { get; }
    internal ListBox List { get; } = new()
    {
        Background = Brushes.Transparent, Padding = new(0, 0, 9, 0), BorderThickness = new(0),
        MinWidth = 0, MinHeight = 0,
        ItemTemplate = new FuncDataTemplate<Func<Control>>((render, _) => render?.Invoke())
    };
    internal ModResultPresentation Presentation { get; }

    internal ModInstanceGroup(Instance instance, bool updates, bool shared, ObservableCollection<Func<Control>> rows,
        Button batch)
    {
        Instance = instance;
        Name = "ModInstanceGroup";
        BorderBrush = ThemePalette.Line;
        BorderThickness = new(1);
        CornerRadius = new(10);
        Background = ThemePalette.Panel;
        ClipToBounds = true;
        var header = new Grid { ColumnDefinitions = new("Auto,Auto,*,Auto"), ColumnSpacing = 7 };
        arrow.RenderTransform = direction;
        if (Motion.Enabled)
            direction.Transitions = [new DoubleTransition { Property = RotateTransform.AngleProperty, Duration = TimeSpan.FromMilliseconds(110) }];
        header.Children.Add(arrow);
        var icon = new LucideIcon("gamepad-2", 18);
        Grid.SetColumn(icon, 1);
        header.Children.Add(icon);
        var name = Line(instance.Name, 14, true);
        LocalizedView.Preserve(name);
        name.Text = instance.Name;
        var environment = Line($"Minecraft {instance.Version} · {instance.Loader}", 11);
        var info = new StackPanel { Spacing = 1, Children = { name, environment } };
        Grid.SetColumn(info, 2);
        header.Children.Add(info);
        Grid.SetColumn(count, 3);
        header.Children.Add(count);
        Header = new Button
        {
            Content = header, Name = "ModGroupHeader", Background = Brushes.Transparent, BorderThickness = new(0),
            CornerRadius = new(9), Padding = new(9, 6), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, MinWidth = 0
        };
        AutomationProperties.SetName(Header, instance.Name);
        ToolTip.SetTip(Header, $"{instance.Name}\nMinecraft {instance.Version} · {instance.Loader}" +
            (shared ? "\n" + Localizer.Text("共享 mods 目录") : ""));
        content.Children.Add(Header);
        if (shared)
        {
            status.Text = "共享 mods 目录";
            status.Foreground = ThemePalette.Muted;
            status.Margin = new(12, 0, 10, 5);
            content.Children.Add(status);
        }
        detail.Foreground = ThemePalette.Muted;
        detail.TextWrapping = TextWrapping.Wrap;
        detail.Margin = new(12, 0, 10, 5);
        content.Children.Add(detail);
        progress.Margin = detail.Margin;
        progress.Foreground = ThemePalette.Muted;
        progress.IsVisible = false;
        content.Children.Add(progress);
        batch.HorizontalAlignment = HorizontalAlignment.Right;
        batch.IsVisible = false;
        Batch = batch;
        body.Children.Add(batch);
        List.Name = updates ? "VirtualModUpdates" : "VirtualInstalledMods";
        List.Classes.Add("xg-catalog-list");
        List.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        ScrollViewer.SetVerticalScrollBarVisibility(List, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);
        ScrollViewer.SetIsScrollChainingEnabled(List, true);
        body.Children.Add(List);
        Child = content;
        Presentation = new(List, rows, useViewport: true);
        List.TemplateApplied += (_, _) =>
        {
            if (List.Scroll is ScrollViewer viewer) IdleScrollbar.KeepVerticalVisible(viewer);
        };
        List.LayoutUpdated += (_, _) =>
        {
            if (!restoring || List.Scroll is not ScrollViewer viewer || viewer.Viewport.Height <= 0 || !open) return;
            restoring = false;
            viewer.Offset = new Vector(0, Math.Min(scrollY, Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height)));
        };
    }

    internal Button Batch { get; }

    internal void SetViewport(double height)
    {
        if (height <= 0) return;
        List.MaxHeight = Math.Min(height, Math.Max(height * .68, height - 140));
    }

    internal void SetResult(string caption, string note, bool batch, int rows)
    {
        count.Text = caption;
        detail.Text = note;
        detail.IsVisible = note.Length > 0;
        Batch.IsVisible = batch;
        List.IsVisible = rows > 0;
    }

    internal void SetProgress(string message)
    {
        progress.Text = message;
        progress.IsVisible = message.Length > 0;
    }

    internal void Present(bool visible, bool expanded)
    {
        IsVisible = visible;
        var next = visible && expanded;
        if (open == next) return;
        open = next;
        direction.Angle = next ? 90 : 0;
        if (next)
        {
            content.Children.Add(body);
            restoring = scrollY > 0;
        }
        else
        {
            if (List.Scroll is ScrollViewer viewer && !restoring) scrollY = viewer.Offset.Y;
            restoring = false;
            content.Children.Remove(body);
        }
    }

    private static TextBlock Line(string text, double size, bool bold = false) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };
}
