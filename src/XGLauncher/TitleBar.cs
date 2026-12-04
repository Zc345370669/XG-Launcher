// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private UnifiedExpandableSelect? titleAccounts;
    private const double CaptionButtonSize = 38;
    private Image? captionLogo;
    private Border? captionFrame;
    private Button? modeButton;
    private Button? maximizeButton;
    private Button? minimizeButton;

    private void UpdateCaptionMode()
    {
        if (modeButton == null) return;
        var text = IsCompact ? "切换完整模式" : "切换精简模式";
        ToolTip.SetTip(modeButton, text);
        AutomationProperties.SetName(modeButton, text);
        if (captionLogo != null) captionLogo.IsVisible = !IsCompact;
        if (captionFrame != null) { captionFrame.BorderThickness = IsCompact ? new(0) : new(0, 0, 0, 1); captionFrame.Background = IsCompact ? ThemePalette.Background : ThemePalette.Panel; }
        maximizeButton!.IsVisible = minimizeButton!.IsVisible = !IsCompact;
    }

    private Control CreateTitleBar(Image logo)
    {
        var english = SingleLine("XG Launcher", 12, true);
        english.Foreground = Muted;
        english.VerticalAlignment = VerticalAlignment.Center;
        var chinese = SingleLine("", 17, true);
        LocalizedView.Preserve(chinese);
        chinese.Text = "瞎搞启动器";
        chinese.VerticalAlignment = VerticalAlignment.Center;
        var brand = Row(logo, chinese, english);
        brand.Name = "FullBrand";
        brand.VerticalAlignment = VerticalAlignment.Center;
        brand.Spacing = 10;
        captionLogo = logo;
        var caption = new Border
        {
            Background = Brushes.Transparent, Padding = new(14, 0, 0, 0),
            Child = brand
        };
        logo.Width = 43;
        logo.Height = 31;
        logo.VerticalAlignment = VerticalAlignment.Center;
        caption.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (args.ClickCount == 2) ToggleMaximized();
            else if (args.ClickCount == 1) BeginMoveDrag(args);
            args.Handled = true;
        };

        var minimize = CaptionButton("最小化", "minus", () => WindowState = WindowState.Minimized);
        var maximize = CaptionButton("最大化", "square", ToggleMaximized);
        minimizeButton = minimize; maximizeButton = maximize;
        modeButton = CaptionButton("切换精简模式", "panels-top-left", ToggleMode);
        modeButton.Name = "SwitchMode";
        var close = CaptionButton("关闭", "x", () => { exitRequested = true; Close(); });
        PropertyChanged += (_, args) =>
        {
            if (args.Property != WindowStateProperty) return;
            var maximized = WindowState == WindowState.Maximized;
            ((LucideIcon)maximize.Content!).Icon = maximized ? "copy" : "square";
            var label = maximized ? "还原" : "最大化";
            ToolTip.SetTip(maximize, label);
            AutomationProperties.SetName(maximize, label);
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2, Margin = new(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        titleAccounts = CreateAccountSelector();
        actions.Children.Add(titleAccounts);
        foreach (var button in new[] { modeButton, minimize, maximize, close }) actions.Children.Add(button);
        var grid = new Grid { Name = "LauncherTitleBar", Height = WindowChrome.CaptionHeight, ColumnDefinitions = new("*,Auto") };
        grid.Children.Add(caption);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        captionFrame = Frame(grid, new(0), new(0, 0, 0, 1));
        return captionFrame;
    }

    internal void ToggleMaximized() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private static Button CaptionButton(string label, string path, System.Action click)
    {
        var button = new Button
        {
            Width = CaptionButtonSize, Height = CaptionButtonSize, CornerRadius = new(7), Padding = new(0),
            Background = Brushes.Transparent, BorderThickness = new(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            Content = new LucideIcon(path, 17)

        };
        button.Classes.Add("xg-caption");
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }
}
