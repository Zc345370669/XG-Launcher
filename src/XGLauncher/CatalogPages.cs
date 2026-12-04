// SPDX-License-Identifier: MIT
using Avalonia.Platform.Storage;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private BarPreferences bars = null!;
    private static readonly (string Id, string Text)[] ModTabs = [("installed","已安装"), ("online","在线下载"), ("updates","更新")];
    private static readonly (string Id, string Text)[] PackTabs = [("market","整合包市场"), ("local","本地整合包")];
    private static readonly (string Id, string Text)[] DownloadTabs = [("active","下载中"), ("complete","已完成"), ("failed","失败")];

    private Control Tabs(string page, (string Id, string Text)[] names, int selected, Action<int> update)
    {
        var items = names.Select((item, index) =>
        {
            var tab = Action(item.Text, () => { update(index); Refresh(); return Task.CompletedTask; }, index == selected);
            if (page == "mods" && item.Id == "updates")
            {
                Avalonia.Automation.AutomationProperties.SetName(tab, "模组更新");
                updateTabButtons.Add(new(tab));
                SetModUpdateTabCaption();
            }
            if (page == "mods")
            {
                tab.Padding = new(9, 4);
                tab.MinHeight = 29;
                tab.CornerRadius = new(15);
                tab.Margin = new(0, 0, 3, 0);
                tab.Foreground = ThemePalette.Text;
                tab.Background = index == selected ? ThemePalette.Hover : Brushes.Transparent;
                tab.BorderThickness = index == selected ? new(1) : new(0);
                tab.Classes.Remove("xg-primary");
                tab.Tag = item.Id switch { "online" => "download", "installed" => "circle-check", _ => "refresh-cw" };
                DrawModTab(tab, compact: false);
                if (item.Id == "installed")
                {
                    Avalonia.Automation.AutomationProperties.SetName(tab, "已安装模组");
                    BindInstalledCount(tab);
                }
            }
            else tab.Margin = new(0, 0, 6, 5);
            return (item.Id, (Control)tab);
        }).ToArray();
        return new SortableBar(page + ".tabs", bars, items, page == "mods" ? ["online", "installed", "updates"] : null);
    }

    private static void DrawModTab(Button tab, bool compact)
    {
        tab.Padding = compact ? new(6, 4) : new(9, 4);
        tab.Margin = compact ? new(0, 0, 1, 0) : new(0, 0, 3, 0);
        tab.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((text, _) =>
        {
            var label = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            return !compact && tab.Tag is string icon ? Row(new LucideIcon(icon, 13) { VerticalAlignment = VerticalAlignment.Center }, label) : label;
        });
    }

    private void BindInstalledCount(Button tab)
    {
        CancellationTokenSource? active = null;
        tab.AttachedToVisualTree += (_, _) => { ModFilesChanged += Load; Load(); };
        tab.DetachedFromVisualTree += (_, _) => { ModFilesChanged -= Load; active?.Cancel(); };

        async void Load()
        {
            active?.Cancel();
            var instances = ModInstanceFolders().GroupBy(item => item.Folder, LauncherModel.ModPathComparer)
                .Select(group => group.First().Instance).ToArray();
            tab.Content = "已安装 …";
            using var request = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            active = request;
            try
            {
                var counts = await Task.WhenAll(instances.Select(async instance =>
                {
                    try { return (int?)(await LocalModMetadataAsync(instance, request.Token)).Length; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
                }));
                if (request.IsCancellationRequested) return;
                tab.Content = $"已安装 ({counts.Sum() ?? 0})";
                ToolTip.SetTip(tab, counts.Any(n => n == null) ? "部分实例的模组目录无法读取。" : null);
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(active, request)) active = null; }
        }
    }

    private Control Mods() => modTab == 1 ? OnlineCatalog(false) : GroupedMods(modTab == 2);

    private Control Packs()
    {
        if (packTab == 0) return OnlineCatalog(true);
        var root = Column(Label("整合包", 22, true),
            Tabs("packs", PackTabs, packTab, i => packTab = i));
        root.Children.Add(Action("导入整合包", ImportLocalPackAsync, true));
        foreach (var instance in model.Store.Entries.Where(x => x.Pack)) root.Children.Add(InstanceRow(instance));
        if (root.Children.Count == 3) root.Children.Add(Label("暂无本地整合包"));
        if (status.Parent is Panel previous) previous.Children.Remove(status);
        root.Children.Insert(3, status);
        return root;
    }

    private readonly Dictionary<Guid, (double Percent, string Text)> transferProgress = [];
    private readonly Dictionary<Guid, (ProgressBar Bar, TextBlock Text)> transferControls = [];

    private readonly Dictionary<Guid, (ProgressBar Total, TextBlock Percent, TextBlock Summary, TextBlock Current, TextBlock Counts, Canvas Stages)> resourceControls = [];

    private static string TransferText(long bytes, long total, double speed)
    {
        var size = total > 0 ? $"{Math.Clamp(100.0 * bytes / total, 0, 100):0.0}% · {bytes / 1048576.0:0.00} / {total / 1048576.0:0.00} MB"
            : $"{bytes / 1048576.0:0.00} MB · 总大小未知";
        var eta = total > bytes && speed > 0
            ? $" · 剩余约 {TimeSpan.FromSeconds(Math.Min(86400, Math.Ceiling((total - bytes) / speed))):\\hh\\:mm\\:ss}" : "";
        return $"{size} · {speed / 1048576:0.00} MB/s{eta}";
    }

    internal static string ResourceTransferText(ResourceOperation item, IReadOnlyList<ResourceOperation> children)
    {
        var speed = item.State == "下载中" ? item.BytesPerSecond : 0;
        var required = children.Where(child => !child.Skipped).ToArray();
        var known = required.Sum(child => Math.Max(0, child.TotalBytes));
        var partial = required.Any(child => child.TotalBytes <= 0 && (child.Kind == "模组加载器" || child.State != "已完成" || child.TotalFiles > 0 || child.Bytes > 0));
        if (known > 0 && partial)
            // 已知字节仍可展示；不拿部分总量计算整项剩余时间或伪装成完整容量。
            return $"{Localizer.Text("已处理")} {item.Bytes / 1048576.0:0.00} MB · {Localizer.Text("已知总量")} {known / 1048576.0:0.00} MB · {Localizer.Text("部分资源大小未提供")} · {speed / 1048576:0.00} MB/s";
        var total = required.Length > 0 ? partial ? 0 : known : item.TotalBytes;
        var description = TransferText(item.Bytes, total, speed);
        return description.Contains("% · ", StringComparison.Ordinal) ? description[(description.IndexOf("% · ", StringComparison.Ordinal) + 4)..] : description;
    }

    private static ProgressBar TransferBar() => new()
    {
        Maximum = 100, Foreground = ThemePalette.Accent, Background = ThemePalette.Line
    };

    private void UpdateResourceProgress(ResourceOperation item)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        { Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateResourceProgress(item)); return; }
        if (windowClosed) return;
        UpdateCompactProgress();
        if (!resourceControls.TryGetValue(item.Id, out var view)) return;
        var progress = SharedProgress(item);
        view.Total.IsIndeterminate = false;
        view.Percent.Text = $"{Math.Floor(progress.Percent):0}%";
        view.Summary.Text = ResourceTransferText(item, model.Resources.Items.Where(child => child.ParentId == item.Id).ToArray());
        view.Counts.Text = (item.TotalFiles > 0 ? $"{item.CompletedFiles}/{item.TotalFiles}" : "") + " · " + Localizer.Text($"并发 {model.Downloads.Activity.Active}/{model.Downloads.Activity.Limit}");
        view.Current.Text = FriendlyResource(item.CurrentFile, item.CurrentStage ?? item.Kind);
        // 旧任务可能缺少加载器显示元数据，只从该任务恢复目标对应的实例回补。
        var loader = model.Store.Entries.FirstOrDefault(x => x.Id == item.Recovery?.InstanceId)?.Loader;
        var nodes = progress.Stages.Select(stage => stage.Kind == "模组加载器" && stage.DisplayName == null && loader is not (null or "原版")
            ? stage with { DisplayName = loader } : stage).ToArray();
        ((StageRail)view.Stages).Update(nodes,item.CurrentStage,item.State,progress.Percent);
        view.Total.Value = ((StageRail)view.Stages).DisplayedPercent;
    }

    private Control DownloadSettings()
    {
        var limit = Picker(Enumerable.Range(1,32).Select(x=>x.ToString()).ToArray(), model.Downloads.Concurrency - 1, "文件下载并发数");
        limit.SelectionChanged += (_, _) =>
        {
            if (limit.SelectedIndex >= 0 && model.Downloads.Concurrency != limit.SelectedIndex + 1) model.Downloads.SetConcurrency(limit.SelectedIndex + 1);
        };
        int[] rates = [0, 1, 2, 5, 10, 20, 50, 100];
        var speed = Picker(rates.Select(x => x == 0 ? "不限速" : $"{x} MiB/s").ToArray(),
            Math.Max(0, Array.IndexOf(rates, model.Downloads.SpeedLimitMiB)), "下载限速");
        speed.SelectionChanged += (_, _) =>
        {
            if (speed.SelectedIndex >= 0 && model.Downloads.SpeedLimitMiB != rates[speed.SelectedIndex]) model.Downloads.SetSpeedLimit(rates[speed.SelectedIndex]);
        };
        var modes = new[] { "稳定", "均衡", "高速", "手动" };
        var mode=Picker(modes,Math.Max(0,Array.IndexOf(modes,model.Downloads.Mode)),"下载模式");
        mode.SelectionChanged+=(_,_)=> { if(mode.SelectedItem is string value) { model.Downloads.SetMode(value);limit.SelectedIndex=model.Downloads.Concurrency-1; } };
        foreach (var setting in new[] { mode, limit, speed }) setting.AutoContentWidth = true;
        var panel = new SortableBar("downloads.filters", bars,
            [("mode", mode), ("parallelism", limit), ("speed", speed)]) { ItemSpacing = 6 };
        panel.AttachedToVisualTree += (_, _) =>
        {
            limit.SelectedIndex = model.Downloads.Concurrency - 1;
            speed.SelectedIndex = Math.Max(0, Array.IndexOf(rates, model.Downloads.SpeedLimitMiB));
        };
        return panel;
    }

    private Guid? focusedDownload;
    private DownloadSurface? downloadSurface;
    private readonly Dictionary<Guid, TextBlock> transferPercentControls = [];
    private readonly Dictionary<Guid, (ProgressBar Bar, TextBlock Percent)> batchControls = [];
    private readonly HashSet<Guid> expandedModBatches = [];

    private double ModBatchPercent(IEnumerable<Download> jobs)
    {
        var files = jobs.ToArray();
        var total = files.Sum(j => (double)j.File.Size);
        return total <= 0 ? 0 : files.Sum(j => j.File.Size * (j.State is "已完成" or "等待提交"
            ? 100.0 : transferProgress.GetValueOrDefault(j.Id).Percent)) / total;
    }
    private Control Queue()
    {
        var root = Column(Header("下载管理", Action("清理已完成", () =>
        {
            model.Downloads.ClearCompleted();
            model.Resources.ClearCompleted();
            Refresh();
            return Task.CompletedTask;
        })),
            Tabs("downloads", DownloadTabs, downloadTab, i => downloadTab = i));
        root.Children.Add(DownloadSettings());
        var cards = new List<Func<Control>>();
        var jobs = model.Downloads.Items;
        foreach (var job in jobs.Where(j => j.ModBatch == null && InDownloadTab(j.State, downloadTab)))
            cards.Add(() => RenderModDownload(job));
        foreach (var group in jobs.Where(j => j.ModBatch != null).GroupBy(j => j.ModBatch!.Value).Reverse())
        {
            var children = group.ToArray();
            var state = children.FirstOrDefault(j => InDownloadTab(j.State, 0))?.State ??
                (children.Any(j => j.State == "失败") ? "失败" : children.All(j => j.State == "已取消") ? "已取消" : "已完成");
            if (InDownloadTab(state, downloadTab)) cards.Add(() => RenderBatch(group.Key, children, state));
        }

        Control RenderBatch(Guid id, Download[] files, string state)
        {
            var rootJob = files.FirstOrDefault(j => j.Category is "模组" or "模组更新") ?? files.Last();
            var title = rootJob.ModProjectId?.StartsWith("batch-", StringComparison.Ordinal) == true ? "批量模组更新" :
                rootJob.RootVersionId == null ? "本地导入前置" : rootJob.File.Name;
            var plan = files.LastOrDefault(j => j.BatchPlan != null)?.BatchPlan;
            var bar = TransferBar();
            bar.Value = ModBatchPercent(files);
            var percent = Label($"{Math.Floor(bar.Value):0}%");
            batchControls[id] = (bar, percent);
            bar.DetachedFromVisualTree += (_, _) =>
            {
                if (batchControls.TryGetValue(id, out var current) && ReferenceEquals(current.Bar, bar))
                    batchControls.Remove(id);
            };
            var details = new Expander { Header = Localizer.Text("安装计划与文件状态"), IsExpanded = expandedModBatches.Contains(id),
                HorizontalAlignment = HorizontalAlignment.Stretch, Background = ThemePalette.Panel, Foreground = ThemePalette.Text,
                BorderBrush = ThemePalette.Line, CornerRadius = new(8) };
            void Fill()
            {
                if (details.Content != null) return;
                var rows = Column();
                if (!string.IsNullOrEmpty(plan)) rows.Children.Add(Label(plan));
                foreach (var file in files) rows.Children.Add(RenderModDownload(file));
                details.Content = rows;
            }
            details.PropertyChanged += (_, change) =>
            {
                if (change.Property != Expander.IsExpandedProperty) return;
                if (details.IsExpanded) { expandedModBatches.Add(id); Fill(); }
                else expandedModBatches.Remove(id);
            };
            if (details.IsExpanded) Fill();
            var actions = new WrapPanel { ItemSpacing = 6 };
            var active = files.FirstOrDefault(j => j.State is "等待中" or "连接中" or "下载中" or "校验中");
            if (active != null)
                actions.Children.Add(Action("暂停", () => { model.Downloads.Pause(active.Id); return Task.CompletedTask; }));
            else if (files.Any(j => j.State is "已暂停" or "失败"))
                actions.Children.Add(Action("继续 / 重试", () => RunDownloadAsync(rootJob.Id)));
            if (files.Any(j => j.State is not ("已完成" or "已取消")))
                actions.Children.Add(Action("取消", async () =>
                {
                    if (!await ConfirmAsync("取消任务并删除未完成的临时文件？")) return;
                    model.Downloads.Cancel(rootJob.Id);
                    Refresh();
                }));
            return Frame(Column(Label(title,15,true), Label($"{state} · {rootJob.Instance} · {files.Length} 个文件"), actions,
                ProgressRow(bar, percent), details), new(10));
        }

        Control RenderModDownload(Download job)
        {
            var active = job.State is "等待中" or "连接中" or "下载中" or "校验中" or "安装中";
            var action = Action(active ? "暂停" : "继续 / 重试", () =>
            {
                if (active) { model.Downloads.Pause(job.Id); return Task.CompletedTask; }
                return RunDownloadAsync(job.Id);
            });
            action.IsVisible = job.State is not ("已完成" or "已取消");
            var current = transferProgress.GetValueOrDefault(job.Id);
            var text = Label(job.Error ?? current.Text ?? TransferText(job.State == "已完成" ? job.File.Size : 0, job.File.Size, 0));
            var progress = TransferBar();
            progress.Value = job.State == "已完成" ? 100 : current.Percent;
            var percentage = Label($"{Math.Floor(progress.Value):0}%");
            transferPercentControls[job.Id] = percentage;
            transferControls[job.Id] = (progress, text);
            progress.DetachedFromVisualTree += (_, _) =>
            {
                if (transferControls.TryGetValue(job.Id, out var shown) && ReferenceEquals(shown.Bar, progress))
                    transferControls.Remove(job.Id);
            };
            var cancel = Action("取消", async () =>
            {
                if (!await ConfirmAsync("取消任务并删除未完成的临时文件？")) return;
                model.Downloads.Cancel(job.Id);
                Refresh();
            });
            cancel.IsVisible = action.IsVisible;
            var priority = Action(job.Priority == 0 ? "设为优先" : "恢复普通", () =>
            {
                model.Downloads.SetPriority(job.Id, job.Priority == 0);
                Refresh();
                return Task.CompletedTask;
            });
            priority.IsVisible = action.IsVisible;
            var controls = new WrapPanel { Children = { action, cancel, priority } };
            return Frame(Column(Label(job.File.Name, 15, true), controls,
                Label($"{job.Category} · Modrinth · {job.Instance ?? "已有实例"} · {job.File.Size / 1048576.0:0.00} MB"),
                Label($"当前文件　{job.File.Name} · 文件 {(job.State == "已完成" ? 1 : 0)}/1"), Label(job.State), text, ProgressRow(progress, percentage)), new(10));
        }
        foreach (var item in model.Resources.MainJobs.Where(x => InDownloadTab(x.State, downloadTab)).Reverse())
        {
            cards.Add(() => {
            var total = TransferBar();
            total.UseLayoutRounding = false;
            total.MinWidth = 0;
            var percentage = Label("0%");
            var stages = new StageRail { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
            // 下方节点与上方总条使用同一可用宽度，不把右侧百分比列算进100%终点。
            total.SizeChanged += (_, e) => stages.Width = e.NewSize.Width;
            stages.DisplayedPercentChanged += value => total.Value = value;
            var summary = Label("");
            var current = Label("");
            var counts = Label("");
            resourceControls[item.Id] = (total, percentage, summary, current, counts, stages);
            total.DetachedFromVisualTree += (_, _) =>
            {
                if (resourceControls.TryGetValue(item.Id, out var shown) && ReferenceEquals(shown.Total, total))
                    resourceControls.Remove(item.Id);
            };
            UpdateResourceProgress(item);
            var actions = new WrapPanel();
            if (model.Resources.CanControl(item.Id))
            {
                var paused = model.Resources.IsPaused(item.Id);
                actions.Children.Add(Action(paused ? "继续" : "暂停", () =>
                {
                    if (paused) model.Resources.Resume(item.Id); else model.Resources.Pause(item.Id);
                    return Task.CompletedTask;
                }));
                var cancelResource = Action("取消", async () =>
                {
                    if (await ConfirmAsync("取消此资源任务？")) model.Resources.Cancel(item.Id);
                });
                actions.Children.Add(cancelResource);
            }
            if (model.Resources.CanRecover(item.Id))
            {
                actions.Children.Add(Action("恢复 / 重试", async () =>
                {
                    maintenance++;
                    try { await model.ResumeResourceAsync(item, message => status.Text = message); }
                    catch (OperationCanceledException) { status.Text = "已取消恢复"; }
                    finally { maintenance--; }
                    if (section == 4) Refresh();
                }));
                actions.Children.Add(Action("取消任务", async () =>
                {
                    if (await ConfirmAsync("取消这个恢复任务？")) model.Resources.Discard(item.Id);
                }));
            }
            var target = model.Store.Entries.FirstOrDefault(x => x.Id == item.Recovery?.InstanceId);
            var title = target is null ? item.Name : $"Minecraft {target.Version} · {target.Loader}";
            var card = Frame(Column(Header(title, actions),
                Label(item.Error ?? (item.CurrentStage is { } stage ? $"{item.State} · {stage}" : item.State)),
                summary, Header("当前文件", counts), current, ProgressRow(total, percentage), stages), new(10));
            card.Name = "DownloadJob_" + item.Id.ToString("N");
            card.Margin = new(0, 0, 0, 8);
            if (focusedDownload == item.Id)
            {
                card.BorderBrush = ThemePalette.Accent; card.BorderThickness = new(2);
                card.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => card.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
            }
            return card;
            });
        }
        if (cards.Count == 0)
        {
            var failed = downloadTab == 0 ? CountDownloads(2) : 0;
            cards.Add(() => failed == 0 ? Label("暂无任务") :
                Action($"有 {failed} 个失败任务，点击查看", () =>
                {
                    downloadTab = 2;
                    Refresh();
                    return Task.CompletedTask;
                }));
        }
        var sync = Column(); AddSyncTasks(sync);
        if (sync.Children.Count > 0) cards.Add(() => sync);
        downloadSurface ??= new DownloadSurface();
        downloadSurface.Update(root, cards);
        return downloadSurface;
    }

    private static Control ProgressRow(ProgressBar bar, TextBlock percentage)
    {
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10 };
        bar.VerticalAlignment = VerticalAlignment.Center; percentage.MinWidth = 34; percentage.TextAlignment = Avalonia.Media.TextAlignment.Right;
        row.Children.Add(bar); Grid.SetColumn(percentage, 1); row.Children.Add(percentage); return row;
    }

    private async Task<bool> RunDownloadAsync(Guid id, bool stageOnly = false)
    {
        var job = model.Downloads.Items.Single(x => x.Id == id);
        if (job.ModBatch != null && !stageOnly)
        {
            await ResumeModBatchAsync(job);
            return false;
        }
        var mod = job.Category is "模组" or "模组依赖" or "模组更新";
        if (job.Category == "模组更新" && !stageOnly)
            throw new InvalidOperationException("请返回原模组详情确认更新后重试。");
        if (mod) ModImport.NoDirectoryLinks(Path.GetDirectoryName(job.Target)!);
        long? previous = null;
        var timer = Stopwatch.StartNew();
        var completed = await model.Downloads.RunAsync(id, () => { UpdateBadge(); ModJobsChanged?.Invoke(); if (section == 4) Refresh(); },
            (bytes, total) =>
            {
                var speed = previous.HasValue ? Math.Max(0, bytes - previous.Value) / Math.Max(0.001, timer.Elapsed.TotalSeconds) : 0;
                previous = bytes;
                timer.Restart();
                var percent = total > 0 ? Math.Clamp(100.0 * bytes / total, 0, 100) : 0;
                var text = TransferText(bytes, total, speed);
                transferProgress[id] = (percent, text);
                if (job.ModBatch is { } batch && batchControls.TryGetValue(batch, out var aggregate))
                {
                    var overall = ModBatchPercent(model.Downloads.Items.Where(j => j.ModBatch == batch));
                    aggregate.Bar.Value = overall;
                    aggregate.Percent.Text = $"{Math.Floor(overall):0}%";
                }
                if (transferControls.TryGetValue(id, out var shown))
                {
                    shown.Bar.Value = percent;
                    shown.Text.Text = text;
                    if (transferPercentControls.TryGetValue(id, out var label)) label.Text = $"{Math.Floor(Math.Min(99, percent)):0}%";
                }
                status.Text = text;
                ModJobsChanged?.Invoke();
                UpdateCompactProgress();
            }, () => model.Store.Entries.Any(x => !model.Busy.Contains(x.Id) &&
                (job.InstanceId == null || job.InstanceId == x.Id && job.InstanceConfiguration == LauncherModel.GameConfiguration(x)) &&
                string.Equals(Path.GetDirectoryName(job.Target), model.ModsFolder(x), StringComparison.OrdinalIgnoreCase)),
            mod && !stageOnly ? (stage, token) => ValidateModAsync(job, stage, token) : null, stageOnly: stageOnly);
        if (completed && !stageOnly)
        {
            status.Text = "下载完成"; transferProgress.Remove(id);
            if (job.InstanceId is { } owner) InvalidateMods(owner);
        }
        ModJobsChanged?.Invoke();
        if (section is 0 or 4) Refresh();
        return completed;
    }

    private void EnsureIdle(Instance instance)
    {
        if (model.Busy.Contains(instance.Id)) throw new InvalidOperationException("请先关闭游戏。");
    }

    private async Task<bool> ConfirmAsync(string text, Window? owner = null)
    {
        var dialog = Dialog("确认操作", owner);
        var confirmed = false;
        dialog.SetBody(Label(text), CloseDialog(dialog),
            Action("确认", () => { confirmed = true; dialog.Close(); return Task.CompletedTask; }, true));
        await dialog.ShowDialog(owner ?? this);
        return confirmed;
    }

    internal Func<string, Task> OpenExternalLink { get; set; } = destination =>
    {
        Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true });
        return Task.CompletedTask;
    };
    private Button Link(string label, string destination)
    {
        var button = Action(label, () => OpenExternalLink(destination));
        button.Content = Label(label, 12);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Avalonia.Automation.AutomationProperties.SetName(button, destination);
        return button;
    }
}
