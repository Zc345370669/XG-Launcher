// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using Avalonia.Threading;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private Grid? modLaunchBar;
    private TextBlock? modLaunchState;
    private Button? modLaunchButton;
    private Ellipse? modLaunchDot;
    private TextBlock? modLaunchEnvironment;
    private TextBlock? modLaunchMemory;
    private bool gridMods;
    private readonly List<WeakReference<ModResultPresentation>> modPresentations = [];

    private Control CreateModLaunchBar()
    {
        var bar = modLaunchBar = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), ColumnSpacing = 12, Name = "ModLaunchFooter" };
        modLaunchState = SingleLine("", 12, true);
        modLaunchState.VerticalAlignment = VerticalAlignment.Center;
        modLaunchDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        var state = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8 };
        state.Children.Add(modLaunchDot);
        Grid.SetColumn(modLaunchState, 1);
        state.Children.Add(modLaunchState);
        bar.Children.Add(state);
        modLaunchEnvironment = SingleLine("", 12);
        modLaunchEnvironment.Name = "ModLaunchEnvironment";
        modLaunchEnvironment.VerticalAlignment = VerticalAlignment.Center;
        modLaunchEnvironment.MaxWidth = 380;
        Grid.SetColumn(modLaunchEnvironment, 1);
        bar.Children.Add(modLaunchEnvironment);
        modLaunchMemory = SingleLine("", 12);
        modLaunchMemory.Name = "ModLaunchMemory";
        modLaunchMemory.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(modLaunchMemory, 2);
        bar.Children.Add(modLaunchMemory);
        bar.SizeChanged += (_, e) => modLaunchEnvironment.MaxWidth = Math.Clamp(e.NewSize.Width - 270, 145, 380);
        modLaunchButton = Action("启动游戏", async () =>
        {
            if (model.Selected is { } target) await LaunchInstanceAsync(target);
        }, true);
        modLaunchButton.MinHeight = 32;
        modLaunchButton.Content = Row(new LucideIcon("play", 15), new TextBlock { Text = Localizer.Text("启动游戏"), VerticalAlignment = VerticalAlignment.Center });
        modLaunchButton.MinWidth = 115;
        modLaunchButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(modLaunchButton, "启动游戏");
        Grid.SetColumn(modLaunchButton, 3);
        bar.Children.Add(modLaunchButton);
        return new Border { Child = bar, BorderBrush = Line, BorderThickness = new(0, 1, 0, 0),
            Padding = new(12, 4), Background = ThemePalette.Panel, Name = "ModLaunchFooterFrame" };
    }

    private void PaintModLaunchBar()
    {
        if (modLaunchBar?.Parent is not Border frame || modLaunchState == null || modLaunchButton == null) return;
        frame.IsVisible = section == 3;
        if (!frame.IsVisible) return;
        var target = model.Selected;
        modLaunchState.Text = Localizer.Text(target == null ? "请先选中游戏实例" :
            instanceStatuses.GetValueOrDefault(target.Id) ?? InstanceState(target));
        modLaunchButton.IsEnabled = target != null && !model.Busy.Contains(target.Id) && InstanceState(target) == "已安装";
        modLaunchDot!.Fill = modLaunchButton.IsEnabled ? ThemePalette.Accent : ThemePalette.Muted;
        if (target == null)
        {
            modLaunchEnvironment!.Text = modLaunchMemory!.Text = "";
            ToolTip.SetTip(modLaunchEnvironment, null);
            return;
        }
        var loader = target.Loader == "原版" ? "" :
            "  ·  " + Localizer.Text(target.Loader) + (string.IsNullOrWhiteSpace(target.LoaderVersion) ? "" : " " + target.LoaderVersion);
        modLaunchEnvironment!.Text = "Minecraft " + target.Version + loader;
        modLaunchMemory!.Text = "内存 " + (target.AutomaticMemory == true
            ? "自动"
            : FormattableString.Invariant($"{target.Memory} MB"));
        ToolTip.SetTip(modLaunchEnvironment, modLaunchEnvironment.Text);
    }

    private StackPanel ModHeading()
    {
        var tabs = Tabs("mods", ModTabs, modTab, i => modTab = i);
        var title = SingleLine("模组管理", 19, true);
        title.Name = "ModPageTitle";
        title.VerticalAlignment = VerticalAlignment.Center;
        var heading = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 5, Name = "ModPageHeading" };
        heading.Children.Add(title);
        Grid.SetColumn(tabs, 1);
        heading.Children.Add(tabs);
        var compact = false;
        heading.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 420;
            if (compact == narrow || tabs is not Panel controls) return;
            compact = narrow;
            foreach (var tab in controls.Children.OfType<Button>()) DrawModTab(tab, compact);
        };
        return new StackPanel { Spacing = 6, Children = { heading } };
    }

    private void RegisterModPresentation(ModResultPresentation presentation)
    {
        modPresentations.RemoveAll(p => !p.TryGetTarget(out _));
        modPresentations.Add(new(presentation));
        presentation.GridMode = gridMods;
    }

    private Control ModViewSwitch(ModResultPresentation? presentation = null)
    {
        if (presentation != null) RegisterModPresentation(presentation);
        Button list = null!, tiles = null!;
        list = ViewButton("列表视图", "list", false);
        tiles = ViewButton("网格视图", "layout-grid", true);
        void Paint()
        {
            list.Background = gridMods ? ThemePalette.Panel : ThemePalette.Hover;
            tiles.Background = gridMods ? ThemePalette.Hover : ThemePalette.Panel;
        }
        var segment = Row(list, tiles);
        segment.Spacing = 2;
        segment.AttachedToVisualTree += (_, _) => Paint();
        Paint();
        return segment;

        Button ViewButton(string title, string icon, bool grid)
        {
            var button = Action(title, () =>
            {
                gridMods = grid;
                foreach (var item in modPresentations)
                    if (item.TryGetTarget(out var view)) view.GridMode = grid;
                Paint();
                return Task.CompletedTask;
            });
            button.Content = new LucideIcon(icon, 15);
            button.Name = grid ? "ModsGridView" : "ModsListView";
            button.Width = 29;
            button.Height = 32;
            button.Padding = new(0);
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(button, title);
            ToolTip.SetTip(button, title);
            return button;
        }
    }

    private static Control ModSearchBox(TextBox input, Button? search = null)
    {
        input.Padding = new(32, 5, 31, 5);
        input.MinHeight = 33;
        input.CornerRadius = new(9);
        var field = new Grid { Name = "ModSearchField" };
        field.Children.Add(input);
        var magnifier = new LucideIcon("search", 15)
        {
            Name = "ModSearchIcon", IsHitTestVisible = false, Foreground = Muted,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new(10, 0, 0, 0)
        };
        if (search == null) field.Children.Add(magnifier);
        else
        {
            magnifier.Margin = new(0);
            search.Content = magnifier;
            search.HorizontalAlignment = HorizontalAlignment.Left;
            search.VerticalAlignment = VerticalAlignment.Center;
            search.HorizontalContentAlignment = HorizontalAlignment.Center;
            search.VerticalContentAlignment = VerticalAlignment.Center;
            search.Background = Brushes.Transparent;
            search.BorderThickness = new(0);
            search.Width = search.Height = 26;
            search.Padding = new(0);
            search.Margin = new(4, 0, 0, 0);
            field.Children.Add(search);
        }
        var clear = new Button
        {
            Name = "ModSearchClear", Content = new LucideIcon("x", 14), Padding = new(0), Width = 25, Height = 25,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 0, 3, 0), BorderThickness = new(0), Background = Brushes.Transparent,
            IsVisible = !string.IsNullOrEmpty(input.Text)
        };
        AutomationProperties.SetName(clear, "清空搜索");
        ToolTip.SetTip(clear, "清空搜索");
        clear.Click += (_, _) => { input.Clear(); input.Focus(); };
        input.TextChanged += (_, _) => clear.IsVisible = !string.IsNullOrEmpty(input.Text);
        field.Children.Add(clear);
        return field;
    }

    private static Border ModRowFrame(Control layout, bool tile, string name) => new()
    {
        Name = name,
        Child = layout,
        Background = tile ? ThemePalette.Panel : Brushes.Transparent,
        BorderBrush = ThemePalette.Line,
        BorderThickness = tile ? new(1) : new(0, 0, 0, 1),
        CornerRadius = tile ? new(9) : new(0),
        Padding = tile ? new(10, 9) : new(9, 7),
        Margin = tile ? new(0, 0, 0, 7) : new(0),
        ClipToBounds = true
    };

    private static Control ModPills(IEnumerable<string> labels)
    {
        var values = labels.Where(label => !string.IsNullOrWhiteSpace(label)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var row = new StackPanel { Name = "ModPills", Orientation = Orientation.Horizontal, Spacing = 4, ClipToBounds = true };
        foreach (var value in values.Take(9))
        {
            var text = SingleLine(value, 11);
            var pill = new Border { Child = text, Padding = new(7, 1), Background = ThemePalette.Hover,
                BorderBrush = ThemePalette.Line, BorderThickness = new(1), CornerRadius = new(11), MaxWidth = 151 };
            ToolTip.SetTip(pill, value);
            row.Children.Add(pill);
        }
        ToolTip.SetTip(row, string.Join(" · ", values));
        row.SizeChanged += (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                var width = row.Bounds.Width;
                foreach (var pill in row.Children)
                {
                    pill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var desired = pill.DesiredSize.Width;
                    pill.Opacity = desired <= width ? 1 : 0;
                    pill.IsHitTestVisible = desired <= width;
                    width -= desired + row.Spacing;
                }
            }, DispatcherPriority.Loaded);
        return row;
    }

    private static Grid ModSearchRow(Control input, Control action)
    {
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Name = "ModSearchRow" };
        row.Children.Add(input);
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        return row;
    }

    private static Control ModFilterRow(Panel filters, Control view, Button? more = null)
    {
        var bar = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Name = "ModFilterRow" };
        bar.Children.Add(filters);
        var actions = more == null ? view : Row(more, view);
        if (actions is StackPanel row) row.Spacing = 4;
        Grid.SetColumn(actions, 1);
        bar.Children.Add(actions);
        return bar;
    }
}
