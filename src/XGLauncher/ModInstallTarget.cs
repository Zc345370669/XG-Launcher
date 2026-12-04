// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private async Task<Instance?> PickModInstanceAsync(string title, IEnumerable<(Instance Instance, bool Available, string Status)> candidates,
        string? projectName = null)
    {
        var options = candidates.OrderByDescending(item => item.Available)
            .ThenByDescending(item => item.Instance.LastPlayed).ToArray();
        var dialog = Dialog(title, editor: true);
        dialog.Name = "ModInstallTargetDialog";
        var panel = new StackPanel { Spacing = 6 };
        if (projectName != null) panel.Children.Add(Label(projectName, 15, true, localize: false));
        if (options.Length == 0) panel.Children.Add(Label("暂无游戏实例"));
        else if (!options.Any(item => item.Available)) panel.Children.Add(Label("没有符合条件的实例。"));
        var preselect = options.Count(item => item.Available) == 1;
        Button? selectedButton = null;
        Instance? selected = null;
        Instance? confirmed = null;
        var apply = Action("确认目标", () =>
        {
            confirmed = selected;
            dialog.Close();
            return Task.CompletedTask;
        }, true);
        apply.Name = "ConfirmModTarget";
        apply.IsEnabled = false;

        foreach (var item in options)
        {
            var name = SingleLine("", 14, true);
            LocalizedView.Preserve(name);
            name.Text = item.Instance.Name;
            var metadata = SingleLine($"Minecraft {item.Instance.Version} · {item.Instance.Loader}", 12);
            var availability = SingleLine(item.Status, 12);
            availability.Foreground = Muted;
            var text = Column(name, metadata, availability);
            text.Spacing = 2;
            var row = new Button { Name = "ModInstallTargetRow", Content = text, Padding = new(10, 6),
                CornerRadius = new(8), Background = ThemePalette.Panel, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = item.Available };
            AutomationProperties.SetName(row, item.Instance.Name);
            ToolTip.SetTip(row, $"{item.Instance.Name}\n{metadata.Text}\n{Localizer.Text(item.Status)}");
            row.Click += (_, _) => Select(item.Instance, row);
            panel.Children.Add(row);
            if (item.Available && preselect) Select(item.Instance, row);
        }

        dialog.SetBody(panel, CloseDialog(dialog), apply);
        await dialog.ShowDialog(this);
        return confirmed;

        void Select(Instance instance, Button row)
        {
            if (selectedButton != null) selectedButton.Background = ThemePalette.Panel;
            selected = instance;
            selectedButton = row;
            row.Background = ThemePalette.Hover;
            apply.IsEnabled = true;
        }
    }
}
