// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private sealed class InstalledRows : ObservableCollection<Func<Control>>
    {
        internal void Replace(Func<Control>[] rows)
        {
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private sealed record InstalledPreferences(string Search = "", int Filter = 0, int Order = 0, string[]? ManualOrder = null);
    private sealed record OnlinePreferences(string Search, string Version, int Loader, int Sort, int Category, bool CustomEnvironment = false);
    private sealed record ModViews(Dictionary<Guid, InstalledPreferences> Installed, Dictionary<Guid, OnlinePreferences> Online);
    private ModViews? modViews;
    private string ModViewsPath => Path.Combine(model.Store.Root, "mod-view-preferences.json");
    private ModViews ModViewPreferences => modViews ??= ReadModViews();
    private event Action? ModCheckChanged;

    private ModViews ReadModViews()
    {
        try
        {
            var values = JsonSerializer.Deserialize<ModViews>(File.ReadAllText(ModViewsPath));
            if (values?.Installed != null && values.Online != null) return values;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new([], []);
    }

    private void SaveModViews()
    {
        var ids = model.Store.Entries.Select(i => i.Id).ToHashSet();
        foreach (var id in ModViewPreferences.Installed.Keys.Where(i => !ids.Contains(i)).ToArray())
            ModViewPreferences.Installed.Remove(id);
        foreach (var id in ModViewPreferences.Online.Keys.Where(i => !ids.Contains(i)).ToArray())
            ModViewPreferences.Online.Remove(id);
        InstanceStore.WriteJson(ModViewsPath, ModViewPreferences);
    }

    private string ModInstanceRoster() => string.Join("|", model.Store.Entries.Select(i => $"{i.Id}:{i.Name}:{LauncherModel.GameConfiguration(i)}:{model.AvailableModsFolder(i)}"));

    private Control InstalledModCard(Instance instance, JarMod file, bool tile)
    {
        var path = file.Path;
        var name = file.Name.Length == 0 ? Path.GetFileName(path) : file.Name;
        var title = SingleLine(name, 14, true);
        var details = SingleLine("", 11);
        details.Foreground = Muted;
        var tags = ModPills(new[] { file.Version, file.Loader.Length > 0 ? LoaderName(file.Loader) : "" });
        var texts = Column(title, details, tags);
        texts.Spacing = 2;
        var layout = new Grid { ColumnDefinitions = new(tile ? "Auto,*" : "Auto,*,Auto"),
            RowDefinitions = new(tile ? "*,Auto" : "*"), ColumnSpacing = 9, RowSpacing = tile ? 5 : 0 };
        layout.Children.Add(InstalledIcon(instance, file, tile ? 39 : 43));
        Grid.SetColumn(texts, 1);
        layout.Children.Add(texts);
        var enable = Action(file.Disabled ? "启用" : "禁用", async () =>
        {
            EnsureModEditable(instance);
            GuardModTarget(instance, Path.GetDirectoryName(path)!);
            if (file.Disabled) await EnableModAsync(instance, path);
            else
            {
                ModImport.NoDirectoryLinks(Path.GetDirectoryName(path)!);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("来源文件是链接。");
                File.Move(path, path + ".disabled", false);
                InvalidateMods(instance.Id);
            }
        });
        var remove = Action("卸载", async () =>
        {
            if (!await ConfirmAsync("卸载 " + Path.GetFileName(path) + "？")) return;
            EnsureModEditable(instance);
            GuardModTarget(instance, Path.GetDirectoryName(path)!);
            ModImport.NoDirectoryLinks(Path.GetDirectoryName(path)!);
            File.Delete(path);
            InvalidateMods(instance.Id);
        });
        ModUpdate? candidate = null;
        var update = Action("更新", async () =>
        {
            if (candidate is { } item)
                await InstallModsOnlineAsync(ProjectFor(item.Candidate), item.Candidate, instance);
        });
        foreach (var action in new[] { enable, remove, update }) { action.Padding = new(6, 3); action.MinHeight = 27; }
        var actions = Row(update, enable, remove);
        actions.Spacing = 5;
        actions.VerticalAlignment = VerticalAlignment.Center;
        if (tile) { Grid.SetRow(actions, 1); Grid.SetColumnSpan(actions, 2); actions.HorizontalAlignment = HorizontalAlignment.Right; }
        else Grid.SetColumn(actions, 2);
        layout.Children.Add(actions);
        var card = ModRowFrame(layout, tile, "InstalledModCard");
        var menu = new ContextMenu();
        var detail = new MenuItem { Header = Localizer.Text("查看详情") };
        detail.Click += async (_, _) =>
        {
            var dialog = Dialog(name);
            dialog.SetBody(Label($"{Path.GetFileName(path)}\n{file.Version} · {file.Loader}\n{string.Join(", ", file.Ids)}\n{file.Authors}", localize: false),
                CloseDialog(dialog, "关闭"));
            await dialog.ShowDialog(this);
        };
        menu.Items.Add(detail);
        card.ContextMenu = menu;
        card.AttachedToVisualTree += (_, _) => { ModCheckChanged += Paint; Paint(); };
        card.DetachedFromVisualTree += (_, _) => ModCheckChanged -= Paint;
        return card;

        void Paint()
        {
            var enabled = Localizer.Text(file.Disabled ? "已禁用" : "已启用");
            var report = CurrentModReport(instance);
            candidate = report?.Updates.FirstOrDefault(item => LauncherModel.ModPathComparer.Equals(item.Old.Path, file.Path));
            update.IsVisible = candidate != null;
            var state = Localizer.Text(ModUpdateState(instance, file, report));
            var full = string.Join(" · ", new[] { file.Version, file.Loader, enabled, state }.Where(t => t.Length != 0));
            details.Text = enabled + " · " + state;
            ToolTip.SetTip(texts, $"{name}\n{Path.GetFileName(path)}\n{full}\n{string.Join(", ", file.Ids)}\n{file.Authors}");
        }
    }
}
