// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private static (string Label, JarMod? Local) ResultState(ModSnapshot snapshot, Instance target, string id, ProjectVersion? wanted)
    {
        var exact = wanted == null ? Enumerable.Empty<JarMod>() : snapshot.ByHash[wanted.File.Sha512];
        var candidates = exact.Concat(snapshot.ByProject[id].SelectMany(i => snapshot.JarAtPath[i.Path]))
            .DistinctBy(f => f.Path, StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0) return ("安装", null);
        var local = candidates[0];
        var duplicates = candidates.Length > 1 || local.Ids.Any(id => snapshot.ById[id].Any(j => j.Path != local.Path));
        if (duplicates) return ("重复模组", local);
        if (local.Disabled) return ("已禁用", local);
        if (local.Ids.Length == 0 || local.Version.Length == 0) return ("识别状态未知", local);
        var current = snapshot.ByPath[local.Path].FirstOrDefault()?.Version;
        if (current != null && !ModInstallPlanner.Compatible(current, target) ||
            local.Loader.Length > 0 && !local.Loader.Equals(target.Loader, StringComparison.OrdinalIgnoreCase))
            return ("版本不兼容", local);
        if (wanted == null || wanted.Id == current?.Id || local.Hash.Equals(wanted.File.Sha512, StringComparison.OrdinalIgnoreCase))
            return ("✓ 已安装", local);
        return (ModCompatibility.Compare(current?.Number ?? local.Version, wanted.Number) switch
        { < 0 => "更新", > 0 => "已安装较新版本", _ => "已安装 · 版本待核对" }, local);
    }

    private async Task<string> DetailsModStateAsync(Instance instance, ProjectVersion version)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var snapshot = await SnapshotAsync(instance, deadline.Token);
            var (state, file) = ResultState(snapshot, instance, version.ProjectId, version);
            if (state is "✓ 已安装" or "已禁用" or "重复模组" or "版本不兼容") return state;
            var install = new ModInstallPlanner(model.Mods);
            await install.PlanAsync(ProjectFor(version), version, instance,
                snapshot.Found.Where(i => i.Path != file?.Path).ToArray(), deadline.Token);
            return state;
        }
        catch (Exception error) when (error is ModCandidateRejected or InvalidDataException or InvalidOperationException)
        { return "没有可用的前置组合"; }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        { return "兼容性未知"; }
    }

    private Button ModResultButton(Project project, Func<Task> install)
    {
        Button button = null!;
        CancellationTokenSource? lifetime = null;
        bool active = false;
        var state = ("安装", (JarMod?)null);
        (string Context, string? Version)? candidateTarget = null;
        ProjectVersion? candidate = null;
        var generation = 0;
        button = Action("安装", async () =>
        {
            active = true;
            try
            {
                await install();
            }
            finally { active = false; Dispatcher.UIThread.Post(Paint); }
        }, true);

        button.MinWidth = 75;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((text, _) =>
        {
            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            return text == Localizer.Text("安装")
                ? Row(new LucideIcon("download", 14) { VerticalAlignment = VerticalAlignment.Center }, label)
                : label;
        });

        void Paint()
        {
            var target = model.Selected;
            var job = target == null ? default : modJobs.GetValueOrDefault((target.Id, project.Id));
            var transfer = job.Job is { } id ? model.Downloads.Items.FirstOrDefault(i => i.Id == id) :
                model.Downloads.Items.LastOrDefault(i => target != null && i.InstanceId == target.Id && i.ModProjectId == project.Id &&
                    i.State is "失败" or "已暂停" or "等待中" or "连接中" or "下载中" or "安装中" or "校验中");
            var label = job.State == "安装中" ? job.State : transfer?.State switch
            {
                "安装中" => "安装中",
                "校验中" => "校验中",
                "失败" or "已暂停" => "重试",
                "等待中" or "连接中" => transfer.State,
                "下载中" => $"下载中 {Math.Floor(Math.Min(99, transferProgress.GetValueOrDefault(transfer.Id).Percent)):0}%",
                _ => job.State ?? state.Item1
            };
            button.Content = label == "已禁用" ? "已禁用 · 选择实例" : label;
            button.IsEnabled = !active;
            ToolTip.SetTip(button, label switch
            {
                "重复模组" => Localizer.Text("检查实例中的相同 Mod ID，启动器会保留现有文件。"),
                "识别状态未知" => Localizer.Text("文件已找到，但无法确认其模组清单或版本。"),
                _ => target?.Name
            });
        }

        void Reload()
        {
            if (model.Selected is not { } target || lifetime == null) return;
            _ = LoadAsync(target, ++generation, lifetime.Token);
            Paint();
        }

        async Task LoadAsync(Instance target, int stamp, CancellationToken token)
        {
            try
            {
                var snapshot = await SnapshotAsync(target, token);
                var current = snapshot.ByProject[project.Id].FirstOrDefault()?.Version;
                var key = (CheckKey(target), current?.Id);
                if (candidateTarget != key && current != null)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var versions = await model.Mods.VersionsAsync(project, target, timeout.Token);
                    var fetched = ModVersionPolicy.Candidates(versions, target)
                        .FirstOrDefault(v => ModVersionPolicy.IsUpdate(current, v, target)) ?? current;
                    if (generation != stamp) return;
                    candidateTarget = key;
                    candidate = fetched;
                }
                if (token.IsCancellationRequested || generation != stamp || model.Selected?.Id != target.Id) return;
                state = ResultState(snapshot, target, project.Id, key == candidateTarget ? candidate : null);
                Paint();
            }
            catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or
                System.Text.Json.JsonException or InvalidOperationException or UnauthorizedAccessException)
            {
                if (token.IsCancellationRequested || generation != stamp) return;
                if (CachedSnapshot(target) is { } snap)
                    state = ResultState(snap, target, project.Id, null);
                Paint();
            }
        }

        button.AttachedToVisualTree += (_, _) =>
        {
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            ModFilesChanged += Reload;
            ModJobsChanged += Paint;
            Reload();
        };
        button.DetachedFromVisualTree += (_, _) =>
        {
            ModFilesChanged -= Reload;
            ModJobsChanged -= Paint;
            lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null; generation++;
        };
        return button;
    }

    private Control InstalledIcon(Instance target, JarMod jar, double size)
    {
        var image = new Image { Name = "InstalledProjectIcon", Stretch = Avalonia.Media.Stretch.Uniform, IsVisible = false };
        var fallback = new LucideIcon("package", 18) { Foreground = Muted };
        var icon = new Border { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new(7),
            Background = ThemePalette.Hover, ClipToBounds = true, Child = new Grid { Children = { fallback, image } } };
        CancellationTokenSource? loaded = null;
        icon.AttachedToVisualTree += (_, _) =>
        {
            loaded = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            _ = LoadIcon(loaded.Token);
        };
        icon.DetachedFromVisualTree += (_, _) =>
        {
            loaded?.Cancel();
            loaded?.Dispose();
            loaded = null;
            var bitmap = image.Source as Bitmap;
            image.Source = null;
            bitmap?.Dispose();
            image.IsVisible = false;
            fallback.IsVisible = true;
        };
        return icon;

        async Task LoadIcon(CancellationToken token)
        {
            try
            {
                var bitmap = await JarIconAsync(jar, token);
                if (bitmap == null && jar.Hash.Length > 0 && jar.Ids.Length > 0)
                {
                    var mapping = identities.GetValueOrDefault(jar.Hash);
                    if (mapping == null && target.Loader != "原版")
                        mapping = (await SnapshotAsync(target, token)).ByPath[jar.Path].FirstOrDefault()?.Version;
                    if (mapping?.ProjectId is { Length: > 0 } projectId)
                    {
                        var url = await model.Mods.ProjectIconAsync(projectId, token);
                        bitmap = await (catalogIcons ??= new CatalogIcons(IconClient, CatalogDiagnostic)).LoadAsync(url, token);
                    }
                }
                if (token.IsCancellationRequested) { bitmap?.Dispose(); return; }
                image.Source = bitmap;
                image.IsVisible = bitmap != null;
                fallback.IsVisible = bitmap == null;
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or HttpRequestException or System.Text.Json.JsonException)
            { CatalogDiagnostic("mod-icon: " + e.GetType().Name); }
        }
    }

    private static JarMod? ProjectJar(Project project, ModSnapshot? snapshot)
    {
        if (snapshot == null) return null;
        var found = snapshot.ByProject[project.Id].FirstOrDefault();
        return found == null ? null : snapshot.JarAtPath[found.Path].FirstOrDefault();
    }

    private async Task<Bitmap?> JarIconAsync(JarMod jar, CancellationToken token)
    {
        if (jar.Hash.Length == 0 || string.IsNullOrEmpty(jar.Icon)) return null;
        await iconGate.WaitAsync(token);
        try
        {
            var key = jar.Hash + ":" + jar.Icon;
            if (!modIcons.TryGetValue(key, out var png))
            {
                var bytes = await inventory.ReadIconAsync(jar, token);
                png = bytes == null ? null : await Task.Run(() => CatalogIcons.Decode(bytes), token);
                if (modIcons.Count >= 128) modIcons.Remove(modIcons.Keys.First());
                modIcons[key] = png;
            }
            if (png == null) return null;
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }
        finally { iconGate.Release(); }
    }

    private async Task ShowModHealthAsync(Instance instance)
    {
        var snapshot = await SnapshotAsync(instance, catalogLifetime.Token, fresh: true);
        var java = await ModJavaMajorAsync(instance);
        var token = catalogLifetime.Token;
        var game = Path.GetDirectoryName(model.ModsFolder(instance))!;
        var (report, logs) = await Task.Run(() =>
            (InstanceModAnalysis.Analyze(instance, snapshot.Files, snapshot.Found, java, token), ModCrashAnalysis.Analyze(game, token)), token);
        var messages = new List<string>
        {
            $"{instance.Name} · Minecraft {instance.Version} · {instance.Loader}",
            $"模组文件 {snapshot.Files.Length} 个 · 已启用 {report.ActiveCount} 个",
            "实例结论：" + AssessmentText(report.Assessment)
        };
        foreach (var group in report.Issues.GroupBy(i => i.Assessment))
        {
            messages.Add($"{AssessmentText(group.Key)} · {group.Count()} 条");
            messages.AddRange(group.Take(80).Select(i => $"  {Path.GetFileName(i.Owner)} · {i.Evidence}"));
        }
        messages.AddRange(report.Notes.Take(40));
        messages.Add("游戏日志诊断：" + (logs.Length == 0 ? "未匹配具体错误证据。" : ""));
        messages.AddRange(logs.Select(x =>
            $"  {x.Source} · {(x.Explicit ? "日志证据" : "疑似线索")} · {x.Category}\n  {x.Evidence}\n  建议：{x.Advice}"));
        var repairable = report.Issues.GroupBy(i => i.Owner).Where(g => g.Any(i => i.Kind == ModProblem.Missing) &&
            !g.Any(i => i.Assessment != ModAssessment.Risk && i.Kind != ModProblem.Missing))
            .Select(g => snapshot.ByPath[g.Key].FirstOrDefault()?.Version).OfType<ProjectVersion>()
            .Where(x => x.ProjectId.Length > 0 && x.Dependencies.Any(d => d.Type == "required")).DistinctBy(x => x.Id).ToArray();
        var dialog = Dialog("模组兼容性检查", editor: true);
        var repair = Action("补齐可识别的前置", async () =>
        {
            dialog.Close();
            foreach (var file in repairable)
                await InstallModsOnlineAsync(new(file.ProjectId, file.ProjectId, file.ProjectId, "", "", null, 0, false), file, instance);
            if (!windowClosed) await ShowModHealthAsync(instance);
        }, true);
        repair.IsEnabled = repairable.Length > 0;
        dialog.SetBody(new TextBox { Height = 320, Text = string.Join("\n", messages), IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap }, CloseDialog(dialog,"关闭"), repair);
        await dialog.ShowDialog(this);
    }

    private static string AssessmentText(ModAssessment state) => Localizer.Text(state switch
    {
        ModAssessment.Compatible => "兼容",
        ModAssessment.Risk => "存在风险",
        ModAssessment.Conflict => "明确冲突",
        _ => "无法确认"
    });
}
