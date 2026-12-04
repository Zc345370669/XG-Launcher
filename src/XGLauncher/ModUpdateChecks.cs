// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private sealed record ModUpdate(string Name, ProjectVersion Current, ProjectVersion Candidate, JarMod Old);
    private sealed record ModCheck(string Key, string Folder, string Fingerprint, DateTimeOffset Due, string Message,
        ModUpdate[] Updates, IReadOnlyDictionary<string, string> States, InstanceModReport? Health);
    private readonly Dictionary<Guid, ModCheck> modChecks = [];
    private readonly DispatcherTimer modCheckTimer = new() { Interval = TimeSpan.FromMinutes(2) };
    private CancellationTokenSource? currentModCheck;
    private string? runningModCheck;

    private string CheckKey(Instance i) => $"{i.Id}|{LauncherModel.GameConfiguration(i)}|{model.AvailableModsFolder(i)}|Modrinth";

    private ModCheck? CurrentModReport(Instance instance)
    {
        var report = modChecks.GetValueOrDefault(instance.Id);
        return report?.Key == CheckKey(instance) ? report : null;
    }

    private static string ModUpdateState(Instance instance, JarMod file, ModCheck? report) =>
        file.Ids.Length == 0 || instance.Loader == "原版" ? "暂无法识别" :
        report?.States.GetValueOrDefault(file.Path) ?? (report?.Message.Length > 0 ? "检查失败" : "正在检查");

    private void StartModCheck()
    {
        if (windowClosed) return;
        var candidates = ModInstanceFolders().Where(item => item.Instance.Loader != "原版").ToArray();
        WatchModFolders();
        foreach (var removed in modChecks.Keys.Except(candidates.Select(item => item.Instance.Id)).ToArray())
            modChecks.Remove(removed);
        if (currentModCheck != null)
        {
            if (!candidates.Any(item => CheckKey(item.Instance) == runningModCheck))
                currentModCheck.Cancel();
            return;
        }
        var next = candidates.OrderByDescending(item => item.Instance.Id == model.Selected?.Id)
            .FirstOrDefault(item => !ModDirectoryBusy(item.Instance) &&
                (CurrentModReport(item.Instance) == null || CurrentModReport(item.Instance)!.Due <= DateTimeOffset.UtcNow));
        if (next.Instance == null) return;
        var request = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
        currentModCheck = request;
        runningModCheck = CheckKey(next.Instance);
        _ = CheckModsAsync(next.Instance, runningModCheck, next.Folder, request);
    }

    private bool IsCurrentCheck(Instance instance, string key) =>
        !windowClosed && model.Store.Entries.Any(current => current.Id == instance.Id && CheckKey(current) == key);

    private async Task CheckModsAsync(Instance instance, string key, string folder, CancellationTokenSource request)
    {
        var token = request.Token;
        var old = CurrentModReport(instance);
        var statuses = new ConcurrentDictionary<string, string>(LauncherModel.ModPathComparer);
        var updates = new ConcurrentBag<ModUpdate>();
        var fingerprint = "";
        InstanceModReport? health = null;
        var backoffMinutes = 0;
        try
        {
            await Task.Delay(250, token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var snapshot = await SnapshotAsync(instance, timeout.Token);
            var java = await ModJavaMajorAsync(instance);
            fingerprint = string.Join("\n", snapshot.Files.OrderBy(f => f.Path, LauncherModel.ModPathComparer)
                .Select(f => $"{f.Path}|{f.Hash}|{f.Diagnostic}")) + $"|Java:{java}";
            if (!snapshot.IdentityOffline && old?.Fingerprint == fingerprint && old.Due > DateTimeOffset.UtcNow)
            {
                if (!token.IsCancellationRequested && IsCurrentCheck(instance, key)) PaintModUpdates();
                return;
            }
            health = await Task.Run(() => InstanceModAnalysis.Analyze(instance, snapshot.Files, snapshot.Found, java, timeout.Token), timeout.Token);
            if (snapshot.IdentityOffline) throw new IOException("Modrinth 文件身份查询不可用。");
            var active = snapshot.Found.Where(f => !f.Path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)).ToArray();
            var duplicates = snapshot.Found.Where(f => f.Version?.ProjectId.Length > 0).GroupBy(f => f.Version!.ProjectId)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var blocked = health.Issues.Where(i => i.Kind is ModProblem.Duplicate or ModProblem.Loader)
                .Select(i => i.Owner).ToHashSet(LauncherModel.ModPathComparer);
            var requirements = snapshot.Files.Where(j => !j.Disabled).SelectMany(j => j.Requirements
                .Where(r => r.Unless == null && !r.Optional).Select(r => (Mod: j, Requirement: r)))
                .ToLookup(x => x.Requirement.Id, StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(snapshot.Found, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = timeout.Token },
                async (entry, checkToken) =>
                {
                    var jar = snapshot.JarAtPath[entry.Path].Single();
                    var current = entry.Version;
                    if (jar.Ids.Length == 0 || current == null || current.Channel == ModChannel.Unknown)
                    {
                        statuses[entry.Path] = "暂无法识别";
                        return;
                    }
                    if (duplicates.Contains(current.ProjectId) || blocked.Contains(jar.Path) ||
                        !ModInstallPlanner.Compatible(current, instance) ||
                        !jar.Disabled && active.Any(f => f.Path != entry.Path && f.Version?.Dependencies.Any(d =>
                            d.Type == "required" && d.VersionId == current.Id) == true))
                    {
                        statuses[entry.Path] = "未找到兼容更新";
                        return;
                    }
                    try
                    {
                        var project = ProjectFor(current);
                        var versions = await model.Mods.VersionsAsync(project, instance, checkToken);
                        var compatible = ModVersionPolicy.Candidates(versions, instance).ToArray();
                        foreach (var candidate in compatible.Where(v => ModVersionPolicy.IsUpdate(current, v, instance)).Take(24))
                        {
                            var wouldBreak = !jar.Disabled && jar.Ids.SelectMany(id => requirements[id]).Any(r =>
                                r.Mod.Path != jar.Path && ModCompatibility.Matches(candidate.Number, r.Requirement, r.Mod.Loader) != !r.Requirement.Conflict);
                            if (wouldBreak) continue;
                            var planner = new ModInstallPlanner(model.Mods);
                            try { await planner.PlanAsync(project, candidate, instance, snapshot.Found.Where(i => i.Path != entry.Path).ToArray(), checkToken); }
                            catch (Exception error) when (error is InvalidOperationException or InvalidDataException) { continue; }
                            updates.Add(new(Path.GetFileName(jar.Path), current, candidate, jar));
                            statuses[entry.Path] = "有可用更新";
                            return;
                        }
                        var comparisonKnown = versions.Length > 0 && current.Channel == ModChannel.Release &&
                            compatible.Any(v => v.Id == current.Id) &&
                            versions.Where(v => v.Channel == ModChannel.Release)
                                .All(v => ModVersionPolicy.CompareVersions(current.Number, v.Number) is >= 0);
                        statuses[entry.Path] = comparisonKnown ? "已是最新版本" : "未找到兼容更新";
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or
                        System.Text.Json.JsonException or KeyNotFoundException)
                    {
                        statuses[entry.Path] = "检查失败";
                        if (error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                            Interlocked.Exchange(ref backoffMinutes, 15);
                        else Interlocked.CompareExchange(ref backoffMinutes, 5, 0);
                    }
                });
            if (token.IsCancellationRequested || !IsCurrentCheck(instance, key) || ModDirectoryBusy(instance)) return;
            var failed = statuses.Values.Contains("检查失败");
            var message = failed ? "部分更新检查失败，稍后会自动重试。"
                : statuses.Values.Contains("暂无法识别") ? "部分模组暂无法识别。" : "";
            SetCheck(message, failed ? Math.Max(5, backoffMinutes) : 30);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or ArgumentException or
            System.Text.Json.JsonException or UnauthorizedAccessException or InvalidDataException or KeyNotFoundException)
        {
            if (token.IsCancellationRequested || !IsCurrentCheck(instance, key)) return;
            SetCheck("更新检查暂不可用，稍后会自动重试。",
                ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } ? 15 : 5);
        }
        finally
        {
            if (ReferenceEquals(currentModCheck, request)) { runningModCheck = null; currentModCheck = null; }
            request.Dispose();
            if (!windowClosed) Dispatcher.UIThread.Post(StartModCheck, DispatcherPriority.Background);
        }

        void SetCheck(string message, int minutes)
        {
            modChecks[instance.Id] = new(key, folder, fingerprint, DateTimeOffset.UtcNow.AddMinutes(minutes), message,
                updates.OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(), statuses, health);
            PaintModUpdates();
        }
    }

    private static Project ProjectFor(ProjectVersion v) => new(v.ProjectId, v.ProjectId, v.ProjectId, "", "", null, 0, false);

    private async Task UpdateSeveralAsync(Instance instance, ModUpdate[] updates)
    {
        if (!BeginModWork(instance)) return;
        maintenance++;
        try
        {
            var token = catalogLifetime.Token;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var snapshot = await SnapshotAsync(instance, timeout.Token, fresh: true);
            var replacements = updates.ToDictionary(x => x.Candidate.ProjectId, x => x.Old);
            if (updates.Any(u => !ModVersionPolicy.IsUpdate(u.Current, u.Candidate, instance) ||
                !snapshot.Files.Any(j => j.Path == u.Old.Path && j.Hash == u.Old.Hash && j.Disabled == u.Old.Disabled && j.Ids.Length != 0)))
                throw new IOException("实例状态已变化，请重新检查。");
            var oldPaths = replacements.Values.Select(j => j.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var available = snapshot.Found.Where(j => !oldPaths.Contains(j.Path)).ToArray();
            if (available.Any(j => !j.Path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) &&
                j.Version?.Dependencies.Any(d => d.Type == "required" && updates.Any(u => !u.Old.Disabled && d.VersionId == u.Current.Id)) == true))
                throw new IOException("其他已装模组要求当前精确版本。");
            var roots = updates.Select(x => x.Candidate).ToArray();
            var planner = new ModInstallPlanner(model.Mods);
            var plan = await planner.PlanManyAsync(roots, instance, available, timeout.Token);
            if (!await ConfirmAsync("在同一事务中更新以下模组？失败时将恢复原文件。\n" + string.Join("\n", updates.Select(u =>
                $"{u.Name} · {u.Current.Number} ({u.Current.Channel}) → {u.Candidate.Number} ({u.Candidate.Channel})")))) return;
            var marker = roots[0] with { ProjectId = "batch-" + string.Join("-", roots.Select(r => r.Id).Order(StringComparer.Ordinal)), Id = "" };
            await ApplyModPlanAsync(instance, marker, plan, null, null, token, async (expanded, excluded) =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(35));
                var extras = expanded.Dependencies.Except(marker.Dependencies).ToArray();
                return await planner.PlanManyAsync([roots[0] with { Dependencies = [..roots[0].Dependencies, ..extras] }, ..roots.Skip(1)],
                    instance, available, deadline.Token, excluded);
            }, batchReplacements: replacements);
        }
        finally
        {
            maintenance--;
            modBusy.Remove(instance.Id);
            InvalidateMods(instance.Id);
        }
    }

    private void PaintModUpdates()
    {
        if (windowClosed) return;
        ModCheckChanged?.Invoke();
        SetModUpdateTabCaption();
    }

    private Control ModUpdateCard(Instance target, ModUpdate item, bool tile)
    {
        var layout = new Grid { ColumnDefinitions = new(tile ? "Auto,*" : "Auto,*,Auto"),
            RowDefinitions = new(tile ? "*,Auto" : "*"), ColumnSpacing = 9, RowSpacing = tile ? 5 : 0 };
        layout.Children.Add(InstalledIcon(target, item.Old, tile ? 39 : 43));
        var name = item.Old.Name.Length == 0 ? item.Name : item.Old.Name;
        var number = $"{item.Current.Number} → {item.Candidate.Number}";
        var title = SingleLine(name, 14, true);
        var versions = SingleLine(number, 12);
        versions.Foreground = Muted;
        ToolTip.SetTip(title, item.Name);
        ToolTip.SetTip(versions, number);
        var details = Column(title, versions, ModPills(item.Candidate.Loaders.Select(LoaderName)));
        details.Spacing = 1;
        Grid.SetColumn(details, 1);
        layout.Children.Add(details);
        var install = Action("更新", () => InstallModsOnlineAsync(ProjectFor(item.Candidate), item.Candidate, target));
        install.Padding = new(7, 3);
        install.VerticalAlignment = VerticalAlignment.Center;
        if (tile) { Grid.SetRow(install, 1); Grid.SetColumn(install, 1); install.HorizontalAlignment = HorizontalAlignment.Right; }
        else Grid.SetColumn(install, 2);
        layout.Children.Add(install);
        return ModRowFrame(layout, tile, "ModUpdateRow");
    }

    private readonly List<WeakReference<Button>> updateTabButtons = [];
    private void SetModUpdateTabCaption()
    {
        updateTabButtons.RemoveAll(x => !x.TryGetTarget(out _));
        var reports = ModInstanceFolders().Where(item => item.Instance.Loader != "原版")
            .Select(item => CurrentModReport(item.Instance)).ToArray();
        var pending = reports.Any(report => report == null);
        var count = reports.OfType<ModCheck>().SelectMany(report => report.Updates)
            .Select(item => item.Old.Path).Distinct(LauncherModel.ModPathComparer).Count();
        var note = pending ? "正在后台检查模组更新…" : reports.FirstOrDefault(report => report?.Message.Length > 0)?.Message;
        foreach (var item in updateTabButtons)
        {
            if (!item.TryGetTarget(out var button)) continue;
            button.Content = "更新" + (count > 0 ? $" ({count})" : pending ? " …" : "");
            ToolTip.SetTip(button, note);
        }
    }

    private async Task<bool> CheckBeforeGameAsync(Instance instance)
    {
        if (instance.Loader == "原版") return true;
        var token = catalogLifetime.Token;
        var files = await inventory.ScanAsync(await Task.Run(() => model.LocalFiles(instance), token), token);
        var java = await ModJavaMajorAsync(instance);
        var known = files.Select(f => new InstalledMod(f.Path, identities.GetValueOrDefault(f.Hash))).ToArray();
        var report = await Task.Run(() => InstanceModAnalysis.Analyze(instance, files, known, java, token), token);
        var problems = report.Issues.Where(x => x.Assessment == ModAssessment.Conflict).ToArray();
        if (problems.Length == 0) return true;
        var prompt = Dialog("启动前发现模组冲突");
        prompt.SetBody(Label(string.Join("\n", problems.Take(12).Select(i => Path.GetFileName(i.Owner) + " · " + i.Evidence))),
            CloseDialog(prompt, "关闭"), Action("查看详情", async () => { prompt.Close(); await ShowModHealthAsync(instance); }));
        await prompt.ShowDialog(this);
        return false;
    }
}
