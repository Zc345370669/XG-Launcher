// SPDX-License-Identifier: MIT
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private sealed record GroupPreferences(Guid[]? Installed = null, Guid[]? Updates = null, string Search = "",
        int Filter = 0, int Order = 0, string UpdateSearch = "");
    private sealed record GroupEntry(ModInstanceGroup View, InstalledRows Rows)
    {
        internal JarMod[] Files = [];
        internal string[] VisiblePaths = [];
        internal bool Loading = true;
        internal string? Error;
        internal Dictionary<string, (JarMod File, Func<Control> Render)> Cards { get; } = new(LauncherModel.ModPathComparer);
        internal Dictionary<ModUpdate, Func<Control>> UpdateCards { get; } = [];
    }
    private readonly Dictionary<bool, (string Roster, Control View)> groupedViews = [];
    private GroupPreferences? groups;
    private string GroupPreferencesPath => Path.Combine(model.Store.Root, "mod-instance-groups.json");

    private GroupPreferences ReadGroupPreferences()
    {
        try { return JsonSerializer.Deserialize<GroupPreferences>(File.ReadAllText(GroupPreferencesPath)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void SaveGroupPreferences()
    {
        try { InstanceStore.WriteJson(GroupPreferencesPath, groups); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { CatalogDiagnostic("mod-groups: " + error.GetType().Name); }
    }

    private Control GroupedMods(bool updates)
    {
        var roster = ModInstanceRoster() + "|" + Localizer.Language;
        if (groupedViews.TryGetValue(updates, out var cached) && cached.Roster == roster) return cached.View;
        groups ??= ReadGroupPreferences();
        var sources = ModInstanceFolders();
        var first = sources.OrderByDescending(source => source.Instance.LastPlayed).FirstOrDefault().Instance;
        var saved = updates ? groups.Updates : groups.Installed;
        var expanded = saved?.Intersect(sources.Select(item => item.Instance.Id)).ToHashSet() ??
            (first == null ? [] : new HashSet<Guid> { first.Id });
        var searchCollapsed = new HashSet<Guid>();
        var root = new Grid { Name = updates ? "ModUpdatesSurface" : "InstalledModsSurface",
            Margin = new(18, 14), RowDefinitions = new("Auto,*") };
        var heading = ModHeading();
        if (!updates) heading.Name = "InstalledModsList";
        root.Children.Add(heading);
        var stack = new StackPanel { Spacing = 8 };
        var scroll = new ScrollViewer { Name = "ModGroupsScroll", Content = stack, Padding = new(0, 0, 9, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        var query = Input(updates ? "搜索更新" : "搜索已安装模组", updates ? groups.UpdateSearch : groups.Search);
        query.MaxLength = 160;
        var filter = Picker(["全部", "已启用", "已禁用", "有可用更新"], Math.Clamp(groups.Filter, 0, 3), "状态");
        filter.Name = "InstalledModStatusFilter";
        var order = Picker(["名称升序", "名称降序", "文件名", "手动排序"], Math.Clamp(groups.Order, 0, 3), "排序");
        order.Name = "InstalledModSort";
        foreach (var selector in new[] { filter, order }) { selector.MinWidth = 0; selector.PopupMinimumWidth = 155; selector.ClosedCornerRadius = 17; }

        var feedback = Label("", 12);
        feedback.IsVisible = false;
        var summary = Label("", 12);
        var import = Action("导入模组", async () =>
        {
            var target = await PickModInstanceAsync("选择导入实例", sources.Select(item =>
                (item.Instance, item.Instance.Loader != "原版", item.Instance.Loader == "原版" ? "请选择使用模组加载器的实例。" : "可导入")));
            if (target == null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = Localizer.Text("选择模组"), AllowMultiple = true, FileTypeFilter = [new("JAR") { Patterns = ["*.jar"] }]
            });
            await ImportModsAsync(target, files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray(), feedback);
        }, true);
        import.IsEnabled = sources.Length > 0;
        import.Padding = new(9, 5);
        if (updates) heading.Children.Add(ModSearchBox(query));
        else heading.Children.Add(ModSearchRow(ModSearchBox(query), import));
        var toolbar = updates ? (Panel)new StackPanel() : new SortableBar("mods.installed.filters", bars,
            [("state", filter), ("sort", order)]) { FitSingleRow = true, ItemSpacing = 6 };

        var entries = new List<GroupEntry>();
        var viewSwitch = ModViewSwitch();
        heading.Children.Add(ModFilterRow(toolbar, viewSwitch));
        heading.Children.Add(summary);
        heading.Children.Add(feedback);
        heading.Margin = new(0, 0, 0, 10);

        var shared = sources.ToLookup(item => item.Folder, LauncherModel.ModPathComparer);
        foreach (var (instance, folder) in sources)
        {
            var rows = new InstalledRows();
            var group = new ModInstanceGroup(instance, updates, shared[folder].Count() > 1, rows,
                Action("批量更新", () => CurrentModReport(instance) is { Updates.Length: > 0 } report
                    ? UpdateSeveralAsync(instance, report.Updates) : Task.CompletedTask));
            group.SetViewport(Math.Max(1, ClientSize.Height - 190));
            RegisterModPresentation(group.Presentation);
            var entry = new GroupEntry(group, rows);
            entries.Add(entry);
            stack.Children.Add(group);
            group.Header.Click += (_, _) =>
            {
                if (Searching())
                {
                    if (!searchCollapsed.Add(instance.Id)) searchCollapsed.Remove(instance.Id);
                    Paint(entry);
                    return;
                }
                if (!expanded.Add(instance.Id)) expanded.Remove(instance.Id);
                groups = updates ? groups with { Updates = expanded.ToArray() } : groups with { Installed = expanded.ToArray() };
                SaveGroupPreferences();
                Paint(entry);
            };
            if (!updates)
            {
                AttachModDrop(group, instance, feedback);
                group.AddHandler(DragDrop.DragOverEvent, (_, e) =>
                {
                    if (e.DataTransfer.TryGetFiles()?.Length > 0) feedback.IsVisible = true;
                }, Avalonia.Interactivity.RoutingStrategies.Bubble, true);
            }
        }

        scroll.SizeChanged += (_, e) =>
        {
            foreach (var entry in entries) entry.View.SetViewport(e.NewSize.Height);
        };
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        debounce.Tick += (_, _) => { debounce.Stop(); FilterChanged(); };
        query.TextChanged += (_, _) => { searchCollapsed.Clear(); debounce.Stop(); debounce.Start(); };
        filter.SelectionChanged += (_, _) => FilterChanged();
        order.SelectionChanged += (_, _) => FilterChanged();
        CancellationTokenSource? active = null;
        root.AttachedToVisualTree += (_, _) =>
        {
            ModCheckChanged += PaintAll;
            if (!updates) ModFilesChanged += Reload;
            if (updates)
            {
                ModJobsChanged += PaintProgress;
                PaintAll();
                PaintProgress();
            }
            else Reload();
        };
        root.DetachedFromVisualTree += (_, _) =>
        {
            ModCheckChanged -= PaintAll;
            ModFilesChanged -= Reload;
            ModJobsChanged -= PaintProgress;
            active?.Cancel();
            if (debounce.IsEnabled) { debounce.Stop(); FilterChanged(); }
        };
        groupedViews[updates] = (roster, root);
        PaintAll();
        return root;

        bool Searching() => !string.IsNullOrWhiteSpace(query.Text);
        bool IsExpanded(Guid id) => Searching() ? !searchCollapsed.Contains(id) : expanded.Contains(id);
        bool Filtering() => Searching() || !updates && filter.SelectedIndex > 0;

        void FilterChanged()
        {
            var term = query.Text ?? "";
            groups = updates ? groups with { UpdateSearch = term } : groups with { Search = term, Filter = filter.SelectedIndex, Order = order.SelectedIndex };
            SaveGroupPreferences();
            PaintAll();
        }

        void PaintAll()
        {
            foreach (var entry in entries) Paint(entry);
            var matches = entries.SelectMany(entry => entry.VisiblePaths).Distinct(LauncherModel.ModPathComparer).Count();
            summary.IsVisible = Filtering() || entries.All(entry => !entry.View.IsVisible);
            summary.Text = entries.Count == 0 ? "暂无游戏实例" :
                Filtering() ? $"匹配 {matches} 个模组" : "暂无兼容的正式版更新。";
        }

        void PaintProgress()
        {
            var batches = model.Downloads.Items.Where(job => job.InstanceId != null && job.ModBatch != null)
                .GroupBy(job => (job.InstanceId, job.ModBatch))
                .Where(batch => batch.Any(job => job.State is "等待中" or "连接中" or "下载中" or "校验中" or "安装中" or "等待提交"))
                .ToLookup(batch => batch.Key.InstanceId);
            foreach (var entry in entries)
            {
                var running = batches[entry.View.Instance.Id].SelectMany(batch => batch).ToArray();
                entry.View.SetProgress(running.Length == 0 ? "" :
                    $"正在处理模组 · {Math.Floor(Math.Min(99, ModBatchPercent(running))):0}%");
            }
        }

        async void Reload()
        {
            active?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            active = request;
            try
            {
                await Task.WhenAll(entries.Select(async entry =>
                {
                    try
                    {
                        var files = await LocalModMetadataAsync(entry.View.Instance, request.Token);
                        if (request.IsCancellationRequested) return;
                        entry.Files = files;
                        entry.Error = null;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        if (!request.IsCancellationRequested) entry.Error = "无法读取此实例的模组目录。";
                    }
                    if (!request.IsCancellationRequested) entry.Loading = false;
                }));
                if (!request.IsCancellationRequested) PaintAll();
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(active, request)) active = null; }
        }

        void Paint(GroupEntry entry)
        {
            var instance = entry.View.Instance;
            var term = query.Text?.Trim() ?? "";
            var targetMatch = Match([instance.Name, instance.Version, instance.Loader], term);
            if (updates)
            {
                var report = CurrentModReport(instance);
                var possible = instance.Loader != "原版";
                var note = !possible ? "" : report?.Message ?? "正在后台检查模组更新…";
                var available = report?.Updates ?? [];
                var matching = available.Where(item => targetMatch ||
                    Match([item.Name, item.Old.Name, item.Current.Number, item.Candidate.Number, .. item.Old.Ids], term)).ToArray();
                foreach (var old in entry.UpdateCards.Keys.Except(available).ToArray()) entry.UpdateCards.Remove(old);
                var rows = matching.Select(item =>
                {
                    if (!entry.UpdateCards.TryGetValue(item, out var maker))
                        entry.UpdateCards[item] = maker = new ModResultPresentation.Card(tile => ModUpdateCard(instance, item, tile)).Row;
                    return maker;
                }).ToArray();
                ReconcileRows(entry.Rows, rows);
                entry.VisiblePaths = matching.Select(item => item.Old.Path).ToArray();
                var updateCaption = report == null || matching.Length == 0 && note.Length > 0 ? "—" : $"({matching.Length})";
                entry.View.SetResult(updateCaption, note, available.Length > 1, rows.Length);
                entry.View.Present(possible && (matching.Length > 0 || !Searching() && note.Length > 0), IsExpanded(instance.Id));
                return;
            }

            var all = entry.Files;
            var installedReport = CurrentModReport(instance);
            var results = all.Where(file =>
            {
                var update = ModUpdateState(instance, file, installedReport);
                var accepted = filter.SelectedIndex switch { 1 => !file.Disabled, 2 => file.Disabled, 3 => update == "有可用更新", _ => true };
                return accepted && (targetMatch || Match([file.Name, file.Version, Path.GetFileName(file.Path), update,
                    Localizer.Text(update), Localizer.Text(file.Disabled ? "已禁用" : "已启用"), file.Disabled ? "已禁用" : "已启用", .. file.Ids], term));
            });
            var prefs = ModViewPreferences.Installed.GetValueOrDefault(instance.Id) ?? new();
            var manual = prefs.ManualOrder ?? [];
            var rank = manual.Select((file, index) => (file, index)).DistinctBy(x => x.file, LauncherModel.ModPathComparer)
                .ToDictionary(x => x.file, x => x.index, LauncherModel.ModPathComparer);
            var ordered = order.SelectedIndex switch
            {
                1 => results.OrderByDescending(file => file.Name, StringComparer.CurrentCultureIgnoreCase),
                2 => results.OrderBy(file => Path.GetFileName(file.Path), StringComparer.CurrentCultureIgnoreCase),
                3 => results.OrderBy(file => rank.GetValueOrDefault(Path.GetFileName(file.Path), int.MaxValue)).ThenBy(file => file.Name),
                _ => results.OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase)
            };
            var valid = all.Select(file => file.Path).ToHashSet(LauncherModel.ModPathComparer);
            foreach (var path in entry.Cards.Keys.Where(path => !valid.Contains(path)).ToArray()) entry.Cards.Remove(path);
            var sorted = ordered.ThenBy(file => file.Path, LauncherModel.ModPathComparer).ToArray();
            var factories = sorted.Select(file =>
            {
                if (!entry.Cards.TryGetValue(file.Path, out var card) || card.File.Hash != file.Hash || card.File.Diagnostic != file.Diagnostic)
                    entry.Cards[file.Path] = card = (file, new ModResultPresentation.Card(tile =>
                    {
                        var control = InstalledModCard(instance, file, tile);
                        BindModSort(control, file, entry, () => order.SelectedIndex = 3, PaintAll);
                        return control;
                    }).Row);
                return card.Render;
            }).ToArray();
            ReconcileRows(entry.Rows, factories);
            entry.VisiblePaths = sorted.Select(file => file.Path).ToArray();
            var caption = entry.Loading ? "…" : $"({factories.Length})";
            var message = entry.Error ?? (entry.Loading ? "正在读取已安装模组…" : factories.Length == 0 ? "此实例没有匹配的模组。" : "");
            entry.View.SetResult(caption, message, false, factories.Length);
            entry.View.Present(!Filtering() || factories.Length > 0, IsExpanded(instance.Id));
        }
    }

    private static bool Match(IEnumerable<string> values, string term) => term.Length == 0 ||
        values.Any(value => value.Contains(term, StringComparison.CurrentCultureIgnoreCase));

    private static void ReconcileRows(InstalledRows rows, Func<Control>[] desired)
    {
        var prefix = 0;
        while (prefix < rows.Count && prefix < desired.Length && rows[prefix] == desired[prefix]) prefix++;
        var suffix = 0;
        while (suffix < rows.Count - prefix && suffix < desired.Length - prefix &&
               rows[rows.Count - suffix - 1] == desired[desired.Length - suffix - 1]) suffix++;
        if (rows.Count - prefix - suffix + desired.Length - prefix - suffix > 30) rows.Replace(desired);
        else
        {
            while (rows.Count > prefix + suffix) rows.RemoveAt(prefix);
            for (var i = prefix; i < desired.Length - suffix; i++) rows.Insert(i, desired[i]);
        }
    }

    private (Guid Instance, string File, string Key)? modDrag;

    private void BindModSort(Control card, JarMod file, GroupEntry entry, Action manualMode, Action refresh)
    {
        var instance = entry.View.Instance;
        var grip = ((Grid)((Border)card).Child!).Children[0];
        ToolTip.SetTip(grip, "拖动调整模组显示顺序");
        grip.PointerPressed += async (_, press) =>
        {
            if (!press.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            var key = Guid.NewGuid().ToString("N");
            modDrag = (instance.Id, Path.GetFileName(file.Path), key);
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(key));
            try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move); }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
            { CatalogDiagnostic("mod-sort: " + error.GetType().Name); }
            finally { if (modDrag?.Key == key) modDrag = null; }
        };
        DragDrop.SetAllowDrop(card, true);
        card.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (Matches(e)) { e.DragEffects = DragDropEffects.Move; e.Handled = true; }
        });
        card.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (!Matches(e) || modDrag is not { } drag) return;
            e.Handled = true;
            var prefs = ModViewPreferences.Installed.GetValueOrDefault(instance.Id) ?? new();
            var filenames = (prefs.ManualOrder ?? []).Concat(entry.Files.OrderBy(f => f.Name)
                .Select(f => Path.GetFileName(f.Path))).Distinct(LauncherModel.ModPathComparer).ToList();
            var old = filenames.IndexOf(drag.File);
            var next = filenames.IndexOf(Path.GetFileName(file.Path));
            if (old < 0 || next < 0 || old == next) return;
            filenames.RemoveAt(old);
            filenames.Insert(next, drag.File);
            ModViewPreferences.Installed[instance.Id] = prefs with { ManualOrder = filenames.ToArray() };
            SaveModViews();
            manualMode();
            refresh();
        });
        bool Matches(DragEventArgs e) => modDrag is { } drag && drag.Instance == instance.Id && e.DataTransfer.TryGetText() == drag.Key;
    }
}
