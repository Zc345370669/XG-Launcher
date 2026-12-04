// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private readonly ModInventory inventory = new();
    private readonly Dictionary<Guid, string> modBusy = [];
    private bool ModDirectoryBusy(Instance instance) => modBusy.ContainsKey(instance.Id) ||
        model.AvailableModsFolder(instance) is { } folder &&
        (modBusy.Values.Contains(folder, LauncherModel.ModPathComparer) || ModBatchCommit.NeedsRecovery(folder));

    private bool BeginModWork(Instance instance)
    {
        var folder = model.ModsFolder(instance);
        if (ModBatchCommit.NeedsRecovery(folder))
            throw new IOException("实例有未完成的模组事务，请查看恢复状态。");
        if (ModDirectoryBusy(instance)) return false;
        GuardModTarget(instance, folder);
        modBusy.Add(instance.Id, folder);
        return true;
    }

    private void EnsureModEditable(Instance instance)
    {
        EnsureIdle(instance);
        if (ModDirectoryBusy(instance)) throw new InvalidOperationException("此实例正在安装模组。");
    }
    private async Task RecoverModTransactionsAsync()
    {
        var folders = model.Store.Entries.Select(model.AvailableModsFolder).OfType<string>().Distinct(LauncherModel.ModPathComparer).ToArray();
        var recovered = 0;
        var problems = new List<string>();
        maintenance++;
        try
        {
            foreach (var folder in folders)
            {
                try
                {
                    var state = await ModBatchCommit.RecoverAsync(folder, catalogLifetime.Token);
                    if (state == null) continue;
                    if (state.Batch is { } batch)
                    {
                        if (state.Committed)
                        {
                            model.Downloads.CompleteModBatch(batch, recovered: true);
                            await ModBatchCommit.FinalizeBatchAsync(folder, batch);
                        }
                        else model.Downloads.SetModBatchOutcome(batch);
                    }
                    recovered++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { problems.Add(new GameLogSanitizer(null).Redact(ex.Message)); }
            }
        }
        catch (OperationCanceledException) when (catalogLifetime.IsCancellationRequested) { }
        finally { maintenance--; }
        if (windowClosed || recovered == 0 && problems.Count == 0) return;
        foreach (var folder in folders) InvalidateFolder(folder);
        NotifyModChanges();
        status.Text = problems.Count == 0 ? $"已恢复 {recovered} 个模组事务。" : string.Join("\n", problems);
        compactStatus.Text = status.Text;
        if (section == 4) Refresh();
    }

    private sealed class FolderScan(CancellationTokenSource cancel, Task<JarMod[]> files)
    {
        internal CancellationTokenSource Cancel { get; } = cancel;
        internal Task<JarMod[]> Files { get; } = files;
        internal Task<ModSnapshot>? Identified { get; set; }
        internal Task Work => (Task?)Identified ?? Files;
        internal int Users { get; set; }
    }
    private readonly Dictionary<string, FolderScan> snapshots = new(LauncherModel.ModPathComparer);
    private readonly Dictionary<string, ProjectVersion?> identities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (JarMod Jar, ProjectVersion Version)> trustedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Guid, string), (string State, Guid? Job)> modJobs = [];
    private readonly Dictionary<string, byte[]?> modIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim iconGate = new(2);
    private event Action? ModFilesChanged;
    private event Action? ModJobsChanged;
    private sealed record ModFolderWatch(FileSystemWatcher Directory, FileSystemWatcher? Files) : IDisposable
    {
        public void Dispose() { Files?.Dispose(); Directory.Dispose(); }
    }
    private readonly Dictionary<string, ModFolderWatch> modWatchers = new(LauncherModel.ModPathComparer);
    private readonly HashSet<string> changedModFolders = new(LauncherModel.ModPathComparer);
    private readonly DispatcherTimer modDebounce = new() { Interval = TimeSpan.FromMilliseconds(350) };

    private sealed record ModSnapshot(JarMod[] Files, InstalledMod[] Found, bool IdentityOffline = false)
    {
        internal ILookup<string, InstalledMod> ByPath { get; } = Found.ToLookup(i => i.Path, StringComparer.Ordinal);
        internal ILookup<string, InstalledMod> ByProject { get; } = Found.Where(i => i.Version?.ProjectId.Length > 0)
            .ToLookup(i => i.Version!.ProjectId, StringComparer.Ordinal);
        internal ILookup<string, JarMod> ByHash { get; } = Files.Where(i => i.Hash.Length > 0)
            .ToLookup(i => i.Hash, StringComparer.OrdinalIgnoreCase);
        internal ILookup<string, JarMod> ById { get; } = Files.SelectMany(i => i.Ids.Select(id => (id, i)))
            .ToLookup(x => x.id, x => x.i, StringComparer.OrdinalIgnoreCase);
        internal ILookup<string, JarMod> JarAtPath { get; } = Files.ToLookup(i => i.Path, StringComparer.Ordinal);
    }

    private void InvalidateFolder(string folder)
    {
        if (snapshots.Remove(folder, out var scan) && scan.Users == 0) RetireScan(scan);
        foreach (var id in modChecks.Where(pair => LauncherModel.ModPathComparer.Equals(pair.Value.Folder, folder))
            .Select(pair => pair.Key).ToArray()) modChecks.Remove(id);
    }

    private static void RetireScan(FolderScan scan)
    {
        if (scan.Work.IsCompleted) scan.Cancel.Dispose();
        else
        {
            scan.Cancel.Cancel();
            _ = ReleaseAsync();
        }

        async Task ReleaseAsync()
        {
            try { await scan.Work; }
            catch (Exception) { /* Scan consumers report errors during normal reads. */ }
            finally { scan.Cancel.Dispose(); }
        }
    }

    private void InvalidateMods(Guid id)
    {
        var target = model.Store.Entries.FirstOrDefault(i => i.Id == id);
        var folder = target == null ? null : model.AvailableModsFolder(target);
        if (folder != null) CancelAndInvalidateFolder(folder);
        modChecks.Remove(id);
        NotifyModChanges();
    }

    private void CancelAndInvalidateFolder(string folder)
    {
        if (ModInstanceFolders().Any(item => LauncherModel.ModPathComparer.Equals(item.Folder, folder) &&
            runningModCheck == CheckKey(item.Instance))) currentModCheck?.Cancel();
        InvalidateFolder(folder);
    }

    private void NotifyModChanges()
    {
        ModFilesChanged?.Invoke();
        PaintModUpdates();
        StartModCheck();
    }

    private void FlushModChanges()
    {
        foreach (var folder in changedModFolders) CancelAndInvalidateFolder(folder);
        changedModFolders.Clear();
        NotifyModChanges();
    }

    private (Instance Instance, string Folder)[] ModInstanceFolders() => model.Store.Entries
        .Select(instance => (Instance: instance, Folder: model.AvailableModsFolder(instance)))
        .Where(item => item.Folder != null).Select(item => (item.Instance, item.Folder!)).ToArray();

    private void StopWatchingMods()
    {
        modDebounce.Stop();
        foreach (var watch in modWatchers.Values) watch.Dispose();
        modWatchers.Clear();
        changedModFolders.Clear();
    }

    private void WatchModFolders()
    {
        var folders = ModInstanceFolders().Select(item => item.Folder).ToHashSet(LauncherModel.ModPathComparer);
        foreach (var old in modWatchers.Keys.Where(folder => !folders.Contains(folder)).ToArray())
        {
            modWatchers[old].Dispose();
            modWatchers.Remove(old);
            InvalidateFolder(old);
        }
        foreach (var folder in folders)
        {
            var exists = Directory.Exists(folder);
            var parent = Path.GetDirectoryName(folder);
            var parentExists = Directory.Exists(parent);
            if (modWatchers.TryGetValue(folder, out var old))
            {
                if ((old.Files != null) == exists && parentExists) continue;
                old.Dispose();
                modWatchers.Remove(folder);
                CancelAndInvalidateFolder(folder);
            }
            if (!parentExists) continue;
            FileSystemWatcher? directory = null;
            FileSystemWatcher? files = null;
            try
            {
                ModImport.NoDirectoryLinks(folder);
                directory = new FileSystemWatcher(parent!) { NotifyFilter = NotifyFilters.DirectoryName };
                AddHandlers(directory, name => name.Equals("mods", StringComparison.OrdinalIgnoreCase));
                if (exists)
                {
                    files = new FileSystemWatcher(folder)
                    { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                    AddHandlers(files, IsJar);
                }
                directory.EnableRaisingEvents = true;
                if (files != null) files.EnableRaisingEvents = true;
                modWatchers.Add(folder, new(directory, files));
                if (old == null && exists && snapshots.ContainsKey(folder)) CancelAndInvalidateFolder(folder);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                files?.Dispose();
                directory?.Dispose();
                CatalogDiagnostic("mod-watch: " + error.GetType().Name);
            }

            void AddHandlers(FileSystemWatcher watcher, Func<string, bool> matches)
            {
                watcher.Created += (_, e) => Queue(e.Name);
                watcher.Deleted += (_, e) => Queue(e.Name);
                watcher.Changed += (_, e) => Queue(e.Name);
                watcher.Renamed += (_, e) => { Queue(e.OldName); Queue(e.Name); };
                watcher.Error += (_, _) => Queue(null);
                void Queue(string? name)
                {
                    if (name != null && !matches(name)) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (windowClosed || !modWatchers.TryGetValue(folder, out var current) ||
                            current.Directory != watcher && current.Files != watcher) return;
                        changedModFolders.Add(folder);
                        modDebounce.Stop();
                        modDebounce.Start();
                    });
                }
            }
        }
    }

    private static bool IsJar(string name) => name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase);

    private ModSnapshot? CachedSnapshot(Instance target)
    {
        var folder = model.AvailableModsFolder(target);
        return folder != null && snapshots.TryGetValue(folder, out var scan) && scan.Identified is { IsCompletedSuccessfully: true } result
            ? SnapshotFor(result.Result, target.Loader) : null;
    }

    private FolderScan GetFolderScan(string folder, bool fresh)
    {
        if (snapshots.TryGetValue(folder, out var scan) && (!fresh || !scan.Work.IsCompleted)) return scan;
        if (scan is { Users: 0 }) RetireScan(scan);
        if (snapshots.Count >= Math.Max(16, model.Store.Entries.Count))
            foreach (var old in snapshots.Where(p => p.Value.Users == 0 && p.Value != scan).Take(1).ToArray())
            {
                snapshots.Remove(old.Key);
                RetireScan(old.Value);
            }
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
        snapshots[folder] = scan = new(cancel, ScanFolderAsync(folder, cancel.Token));
        return scan;
    }

    private void ReleaseFolderScan(string folder, FolderScan scan)
    {
        if (--scan.Users != 0) return;
        if (snapshots.GetValueOrDefault(folder) != scan) { RetireScan(scan); return; }
        if (!scan.Work.IsCompletedSuccessfully)
        {
            snapshots.Remove(folder);
            RetireScan(scan);
        }
        else if (scan.Identified is { IsCompletedSuccessfully: true } identified && identified.Result.IdentityOffline)
            scan.Identified = null;
    }

    private async Task<JarMod[]> LocalModMetadataAsync(Instance instance, CancellationToken token)
    {
        var folder = model.ModsFolder(instance);
        var scan = GetFolderScan(folder, false);
        scan.Users++;
        try { return (await scan.Files.WaitAsync(token)).Select(file => file.ForLoader(instance.Loader)).ToArray(); }
        finally { ReleaseFolderScan(folder, scan); }
    }

    private async Task<ModSnapshot> SnapshotAsync(Instance instance, CancellationToken token, bool fresh = false)
    {
        var folder = model.ModsFolder(instance);
        var scan = GetFolderScan(folder, fresh);
        scan.Users++;
        try
        {
            scan.Identified ??= IdentifyModsAsync(scan, scan.Cancel.Token);
            return SnapshotFor(await scan.Identified.WaitAsync(token), instance.Loader);
        }
        finally { ReleaseFolderScan(folder, scan); }
    }

    private static ModSnapshot SnapshotFor(ModSnapshot snapshot, string loader) =>
        snapshot.Files.Any(file => file.AlternateManifests.Length > 0) ?
            new(snapshot.Files.Select(file => file.ForLoader(loader)).ToArray(), snapshot.Found, snapshot.IdentityOffline) : snapshot;

    private async Task<JarMod[]> ScanFolderAsync(string folder, CancellationToken token)
    {
        var paths = await Task.Run(() =>
        {
            ModImport.NoDirectoryLinks(folder);
            return Directory.Exists(folder) ? Directory.GetFiles(folder).Where(IsJar).ToArray() : [];
        }, token);
        return await inventory.ScanAsync(paths, token);
    }

    private async Task<ModSnapshot> IdentifyModsAsync(FolderScan scan, CancellationToken token)
    {
        var files = await scan.Files;
        token.ThrowIfCancellationRequested();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromSeconds(10));
        var hashes = files.Where(x => x.Ids.Length > 0 && x.Hash.Length > 0 && !identities.ContainsKey(x.Hash)).Select(x => x.Hash).Distinct().ToArray();
        var identityOffline = false;
        if (hashes.Length > 0)
        {
            try
            {
                var versions = await model.Mods.VersionsForHashesAsync(hashes, request.Token);
                foreach (var hash in hashes) Remember(hash, versions.GetValueOrDefault(hash));
            }
            catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or IOException or
                System.Text.Json.JsonException or InvalidOperationException or OperationCanceledException)
            { identityOffline = true; CatalogDiagnostic("mod-identification: " + e.GetType().Name); }
        }
        foreach (var file in files) RememberManifest(file, identities.GetValueOrDefault(file.Hash));
        return new(files, files.Select(f => new InstalledMod(f.Path, identities.GetValueOrDefault(f.Hash))).ToArray(), identityOffline);
    }

    private void RememberManifest(JarMod jar, ProjectVersion? version)
    {
        if (jar.Ids.Length == 0 || version is not { ProjectId.Length: > 0, Id.Length: > 0 } ||
            !jar.Hash.Equals(version.File.Sha512, StringComparison.OrdinalIgnoreCase)) return;
        if (trustedFiles.Count >= 512 && !trustedFiles.ContainsKey(jar.Hash)) trustedFiles.Remove(trustedFiles.Keys.First());
        trustedFiles[jar.Hash] = (jar, version);
    }

    private ModDependency[] TrustedDependencies(Instance instance, IEnumerable<(JarMod Jar, ModFinding Finding)> missing)
    {
        var result = new List<ModDependency>();
        foreach (var (id, owners) in missing.ToLookup(x => x.Finding.ModId!).Select(group => (group.Key, group)))
        {
            var requirements = owners.SelectMany(x => x.Jar.Requirements.Where(r => r.Id == id && !r.Conflict && !r.Optional)
                .Select(r => (r, x.Jar.Loader))).ToArray();
            var compatible = trustedFiles.Values.Where(x => x.Jar.Ids.Contains(id, StringComparer.OrdinalIgnoreCase) &&
                ModInstallPlanner.Compatible(x.Version, instance) &&
                requirements.All(r => ModCompatibility.Matches(x.Jar.Version, r.r, r.Loader) == true)).ToArray();
            var projects = compatible.Select(x => x.Version.ProjectId).Distinct().ToArray();
            if (projects.Length != 1)
            {
                var official = id switch { "fabric-api" => "P7dR8mSH", "mezz_config" => "7tEfOcA7", _ => null };
                if (projects.Length == 0 && official != null) result.Add(new("required", official, "", ""));
                continue;
            }
            var choice = compatible.Aggregate((best, next) =>
                ModCompatibility.Compare(best.Jar.Version, next.Jar.Version) is < 0 ? next : best).Version;
            result.Add(new ModDependency("required", choice.ProjectId, choice.Id, ""));
        }
        return result.Distinct().ToArray();
    }

    private void Remember(string hash, ProjectVersion? value)
    {
        if (identities.Count >= 2048 && !identities.ContainsKey(hash)) identities.Remove(identities.Keys.First());
        identities[hash] = value;
    }

    private void AttachModDrop(Control root, Instance instance, TextBlock progress)
    {
        DragDrop.SetAllowDrop(root, true);
        root.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.TryGetFiles()?.Length > 0 && !ModDirectoryBusy(instance)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        root.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray() ?? [];
            try { await ImportModsAsync(instance, paths, progress); }
            catch (OperationCanceledException) when (catalogLifetime.IsCancellationRequested) { }
            catch (Exception ex) { await ErrorAsync(root, ex.Message); }
        });
    }

    private async Task ImportModsAsync(Instance instance, string[] source, TextBlock progress)
    {
        if (source.Length == 0 || !BeginModWork(instance)) return;
        maintenance++;
        var token = catalogLifetime.Token;
        var installed = 0;
        var skipped = 0;
        var notes = new List<string>();
        try
        {
            var folder = model.ModsFolder(instance);
            GuardModTarget(instance, folder);
            progress.Text = "正在识别模组…";
            progress.IsVisible = true;
            var files = await Task.Run(() => ModImport.Find(source, token), token);
            var local = (await inventory.ScanAsync(model.LocalFiles(instance), token, instance.Loader)).ToList();
            var java = await ModJavaMajorAsync(instance);
            var pending = (await inventory.ScanAsync(files, token, instance.Loader)).ToList();
            if (pending.Count == 0) notes.Add("未找到可导入的 JAR。");
            while (pending.Count > 0)
            {
                var before = pending.Count;
                foreach (var jar in pending.ToArray())
                {
                    var name = Path.GetFileName(jar.Path);
                    if (local.Any(x => jar.Hash.Length > 0 && x.Hash == jar.Hash ||
                        jar.Ids.Length > 0 && jar.Loader == x.Loader && jar.Version.Length > 0 && jar.Version == x.Version &&
                        jar.Ids.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(x.Ids)))
                    { pending.Remove(jar); skipped++; continue; }
                    var issues = ModCompatibility.Check(jar, instance, local, javaMajor: java);
                    var blocking = issues.Where(x => x.Blocks).ToArray();
                    if (blocking.Length > 0 && blocking.All(x => x.Kind == ModProblem.Missing &&
                        pending.Any(dep => dep != jar && dep.Ids.Contains(x.ModId!, StringComparer.OrdinalIgnoreCase)))) continue;
                    pending.Remove(jar);
                    if (jar.Ids.Length > 0 && blocking.Length > 0 && blocking.All(x => x.Kind == ModProblem.Missing))
                    {
                        try
                        {
                            if (await FillImportDependenciesAsync(instance, jar, token))
                            {
                                local = (await inventory.ScanAsync(model.LocalFiles(instance), token, instance.Loader)).ToList();
                                installed++;
                                continue;
                            }
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested &&
                            ex is IOException or HttpRequestException or InvalidOperationException or OperationCanceledException or
                            System.Text.Json.JsonException or InvalidDataException)
                        { notes.Add(name + " · 自动补齐失败：" + ex.Message); continue; }
                    }
                    if (jar.Ids.Length == 0 || blocking.Length > 0)
                    { notes.Add(name + " · " + string.Join("；", issues.Select(i => i.Message))); continue; }
                    if (issues.Length > 0 && !await ConfirmAsync($"{name} 兼容性未知，仍导入到 {instance.Name}？\n" +
                        string.Join("\n", issues.Select(i => i.Message))))
                    { skipped++; continue; }
                    progress.Text = $"正在安装 {files.Length - pending.Count}/{files.Length} · {name}";
                    try
                    {
                        var saved = await ModImport.InstallAsync(jar, folder, () => GuardModTarget(instance, folder), token);
                        local.Add(jar with { Path = saved });
                        installed++;
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                    { notes.Add(name + " · " + e.Message); }
                }
                if (before == pending.Count)
                {
                    notes.AddRange(pending.Select(j => Path.GetFileName(j.Path) + " · 批次内存在循环或无法满足的前置。"));
                    break;
                }
            }
        }
        finally { maintenance--; modBusy.Remove(instance.Id); progress.IsVisible = false; InvalidateMods(instance.Id); }
        if (section == 3 && modTab == 0) Refresh();
        var dialog = Dialog("模组导入结果");
        dialog.SetBody(Label($"已导入 {installed} 个，跳过 {skipped} 个。\n" + string.Join("\n", notes.Take(70))), CloseDialog(dialog, "关闭"));
        await dialog.ShowDialog(this);
    }

    private async Task<bool> FillImportDependenciesAsync(Instance instance, JarMod incoming, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromSeconds(20));
        if (!identities.TryGetValue(incoming.Hash, out var known))
        {
            known = (await model.Mods.VersionsForHashesAsync([incoming.Hash], request.Token)).GetValueOrDefault(incoming.Hash);
            Remember(incoming.Hash, known);
        }
        if (known is not { ProjectId.Length: > 0 } ||
            !known.File.Sha512.Equals(incoming.Hash, StringComparison.OrdinalIgnoreCase)) return false;
        var snapshot = await SnapshotAsync(instance, request.Token, fresh: true);
        var missing = ModCompatibility.Check(incoming, instance, snapshot.Files, javaMajor: await ModJavaMajorAsync(instance))
            .Where(f => f.Kind == ModProblem.Missing && f.ModId != null).Select(f => (incoming, f));
        var supplement = TrustedDependencies(instance, missing);
        var project = new Project(known.ProjectId, known.ProjectId, known.ProjectId, "", "", null, 0, false);
        var planner = new ModInstallPlanner(model.Mods);
        InstalledMod[] installed = [.. snapshot.Found, new InstalledMod(incoming.Path, known)];
        var augmented = known with { Dependencies = known.Dependencies.Concat(supplement).Distinct().ToArray() };
        var plan = await planner.PlanAsync(project, augmented, instance, installed, request.Token);
        if (plan.Files.Length == 0) return false;
        return await ApplyModPlanAsync(instance, augmented, plan, null, incoming, token, async (version, excluded) =>
        {
            using var resolution = CancellationTokenSource.CreateLinkedTokenSource(token);
            resolution.CancelAfter(TimeSpan.FromSeconds(30));
            return await planner.PlanAsync(project, version, instance, installed, resolution.Token, excluded);
        });
    }

    private void GuardModTarget(Instance expected, string path)
    {
        var current = model.Store.Entries.FirstOrDefault(x => x.Id == expected.Id);
        if (current == null || LauncherModel.GameConfiguration(current) != LauncherModel.GameConfiguration(expected) ||
            !model.ModsFolder(current).Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("实例路径或配置已变化。");
        EnsureIdle(current);
        if (model.Store.Entries.Any(i => i.Id != expected.Id && model.Busy.Contains(i.Id) &&
            LauncherModel.ModPathComparer.Equals(path, model.AvailableModsFolder(i))))
            throw new InvalidOperationException("共享此目录的游戏实例正在运行。");
    }

    private async Task<int?> ModJavaMajorAsync(Instance instance)
    {
        try
        {
            var receipt = await InstallationReceipt.ReadAsync(model.Store, instance);
            return receipt.Configuration == InstallationReceipt.Configuration(instance) && receipt.JavaMajor > 0
                ? receipt.JavaMajor : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return null; }
    }

    private async Task EnableModAsync(Instance instance, string path)
    {
        EnsureModEditable(instance);
        var local = await inventory.ScanAsync(model.LocalFiles(instance), catalogLifetime.Token, instance.Loader);
        var jar = local.FirstOrDefault(j => j.Path == path && j.Disabled) ?? throw new IOException("禁用文件已变动。");
        var issues = ModCompatibility.Check(jar, instance, local, javaMajor: await ModJavaMajorAsync(instance));
        if (issues.Any(x => x.Blocks)) throw new IOException(string.Join("\n", issues.Select(x => x.Message)));
        if (issues.Length > 0 && !await ConfirmAsync("兼容性未知，仍要启用？")) return;
        var folder = model.ModsFolder(instance);
        EnsureModEditable(instance);
        GuardModTarget(instance, folder);
        ModImport.NoDirectoryLinks(folder);
        File.Move(path, path[..^9], false);
        InvalidateMods(instance.Id);
    }

    private async Task ValidateModAsync(Download job, string staged, CancellationToken token)
    {
        var target = model.Store.Entries.FirstOrDefault(i => i.Id == job.InstanceId ||
            job.InstanceId == null && model.ModsFolder(i).Equals(Path.GetDirectoryName(job.Target), StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("找不到下载任务的实例。");
        var folder = model.ModsFolder(target);
        ModImport.NoDirectoryLinks(folder);
        if (File.Exists(job.Target + ".disabled")) throw new IOException("目标文件存在禁用副本。");
        var scanned = await inventory.ScanAsync([staged, .. model.LocalFiles(target)], token, target.Loader);
        var incoming = scanned[0];
        var existing = scanned.Skip(1).ToArray();
        if (incoming.Ids.Length == 0) throw new InvalidDataException(incoming.Diagnostic ?? "JAR 没有可验证的 Mod ID。");
        if (existing.Any(j => j.Hash == incoming.Hash && (j.Disabled || j.Path != job.Target)))
            throw new IOException("相同模组已存在或被禁用。");
        var findings = ModCompatibility.Check(incoming, target, existing.Where(j => j.Path != job.Target).ToArray(), javaMajor: await ModJavaMajorAsync(target));
        if (findings.Length > 0)
            throw new InvalidDataException(string.Join("\n", findings.Select(i => i.Message)));
        GuardModTarget(target, folder);
    }

    private async Task InstallModsOnlineAsync(Project project, ProjectVersion chosen, Instance instance, bool manual = false)
    {
        if (!manual && chosen.Channel != ModChannel.Release)
            throw new ModCandidateRejected("未找到兼容的正式版本。可在模组详情中手动选择测试版。");
        if (!BeginModWork(instance)) return;
        maintenance++;
        var key = (instance.Id, project.Id);
        try
        {
            modJobs[key] = ("检查中", null);
            ModJobsChanged?.Invoke();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var folder = model.ModsFolder(instance);
            var snapshot = await SnapshotAsync(instance, deadline.Token, fresh: true);
            if (snapshot.Files.Any(j => j.Hash.Equals(chosen.File.Sha512, StringComparison.OrdinalIgnoreCase)))
                Remember(chosen.File.Sha512, chosen);
            var installed = snapshot.Files.Select(j => new InstalledMod(j.Path, identities.GetValueOrDefault(j.Hash))).ToArray();
            var old = installed.Where(x => x.Version?.ProjectId == project.Id && x.Version.Id != chosen.Id).ToArray();
            JarMod? replacement = null;
            if (old.Length > 0)
            {
                if (old.Length != 1 || !manual && !ModVersionPolicy.IsUpdate(old[0].Version!, chosen, instance))
                    throw new InvalidOperationException("现有版本不能安全更新，请核对版本详情。");
                replacement = snapshot.Files.Single(j => j.Path == old[0].Path);
                if (replacement.Ids.Length == 0)
                    throw new InvalidOperationException("无法识别的文件需手动处理。");
                var requiredBy = installed.Where(i => i.Path != replacement.Path &&
                    !i.Path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) &&
                    i.Version?.Dependencies.Any(d => d.Type == "required" && d.VersionId == old[0].Version!.Id) == true)
                    .Select(i => Path.GetFileName(i.Path)).ToArray();
                if (!replacement.Disabled && requiredBy.Length > 0)
                    throw new InvalidOperationException("以下模组要求现有精确版本（Modrinth 声明）：" + string.Join("、", requiredBy));
                var previous = old[0].Version!;
                var mode = ModVersionPolicy.CompareVersions(previous.Number, chosen.Number) is < 0 ? "更新" : "替换（可能降级）";
                if (!await ConfirmAsync($"{mode} {project.Name} · {previous.Number} ({previous.Channel}) → {chosen.Number} ({chosen.Channel})？更新失败时将恢复原文件。")) return;
            }
            var planner = new ModInstallPlanner(model.Mods);
            var available = installed.Where(x => x.Path != replacement?.Path).ToArray();
            var plan = await planner.PlanAsync(project, chosen, instance, available, deadline.Token);
            await ApplyModPlanAsync(instance, chosen, plan, replacement, null, catalogLifetime.Token,
                async (version, excluded) =>
                {
                    using var resolution = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
                    resolution.CancelAfter(TimeSpan.FromSeconds(30));
                    return await planner.PlanAsync(project, version, instance, available, resolution.Token, excluded);
                });
        }
        catch { modJobs[key] = ("重试", null); throw; }
        finally
        {
            if (modJobs.GetValueOrDefault(key).State != "重试") modJobs.Remove(key);
            maintenance--;
            modBusy.Remove(instance.Id);
            InvalidateMods(instance.Id);
            ModJobsChanged?.Invoke();
        }
    }
    private async Task ResumeModBatchAsync(Download job)
    {
        if (job.InstanceId is not { } id || model.Store.Entries.FirstOrDefault(x => x.Id == id) is not { } instance ||
            job.InstanceConfiguration != LauncherModel.GameConfiguration(instance) ||
            !LauncherModel.ModPathComparer.Equals(model.AvailableModsFolder(instance), Path.GetDirectoryName(job.Target)))
            throw new IOException("实例或目录已变化，请从原入口重试。");
        if (job.ModProjectId?.StartsWith("batch-", StringComparison.Ordinal) == true)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            request.CancelAfter(TimeSpan.FromSeconds(30));
            var snapshot = await SnapshotAsync(instance, request.Token, fresh: true);
            var updates = new List<ModUpdate>();
            foreach (var file in model.Downloads.Items.Where(j => j.ModBatch == job.ModBatch && j.Category == "模组更新"))
            {
                var old = snapshot.JarAtPath[file.Target].SingleOrDefault();
                var current = snapshot.ByPath[file.Target].SingleOrDefault()?.Version;
                if (old == null || current == null || string.IsNullOrEmpty(file.ModVersionId))
                    throw new IOException("无法核实批量更新的原文件。");
                var next = await model.Mods.VersionAsync(file.ModVersionId, request.Token);
                if (next.ProjectId != current.ProjectId) throw new IOException("批次项目身份不一致。");
                updates.Add(new(Path.GetFileName(file.Target), current, next, old));
            }
            if (updates.Count == 0) throw new IOException("批次已没有可恢复的目标。");
            await UpdateSeveralAsync(instance, updates.ToArray());
            return;
        }
        if (job.RootVersionId is not { Length: > 0 } rootVersion)
            throw new IOException("请重新提供本地原始 JAR。");
        var chosen = await model.Mods.VersionAsync(rootVersion, catalogLifetime.Token);
        if (chosen.ProjectId != job.ModProjectId) throw new IOException("任务的 Modrinth 项目身份不匹配。");
        await InstallModsOnlineAsync(ProjectFor(chosen), chosen, instance, manual: true);
    }

    private async Task<bool> ApplyModPlanAsync(Instance instance, ProjectVersion chosen, ModInstallPlan plan,
        JarMod? replacement, JarMod? imported, CancellationToken token,
        Func<ProjectVersion, IReadOnlySet<string>, Task<ModInstallPlan>>? extendPlan = null, int extension = 0,
        HashSet<string>? excluded = null, IReadOnlyDictionary<string, JarMod>? batchReplacements = null)
    {
        if (plan.Files.Length == 0) return false;
        var folder = model.ModsFolder(instance);
        var config = LauncherModel.GameConfiguration(instance);
        var jobs = new List<Download>();
        JarMod? Replaces(ProjectVersion item) => batchReplacements == null
            ? item.Id == chosen.Id ? replacement : null : batchReplacements.GetValueOrDefault(item.ProjectId);
        var replacedPaths = plan.Files.Select(Replaces).OfType<JarMod>().ToDictionary(j => j.Path, StringComparer.OrdinalIgnoreCase);
        var proposed = plan.Files.Select(item =>
        {
            var replace = Replaces(item);
            var file = replace == null ? item.File : item.File with { Name = Path.GetFileName(replace.Path) };
            var kind = replace != null ? "模组更新" : item.Id == chosen.Id ? "模组" : "模组依赖";
            return (item, file, kind, target: InstanceStore.SafeFile(folder, file.Name));
        }).ToArray();
        var unfinished = model.Downloads.Items.Where(j => j.State is not ("已完成" or "已取消")).ToArray();
        var rootVersion = imported == null && batchReplacements == null ? chosen.Id : null;
        var matching = unfinished.Where(j => j.ModBatch != null && j.InstanceId == instance.Id && j.ModProjectId == chosen.ProjectId &&
            j.RootVersionId == rootVersion).ToArray();
        var batch = matching.FirstOrDefault()?.ModBatch ?? Guid.NewGuid();
        excluded ??= new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in matching.Where(j => j.ModVersionId != null && excluded.Contains(j.ModVersionId)))
            model.Downloads.DiscardModChoice(job);
        matching = matching.Where(j => j.ModVersionId == null || !excluded.Contains(j.ModVersionId)).ToArray();
        var summary = "计划顺序：" + string.Join(" → ", proposed.Select(p => $"{p.file.Name} ({p.item.Number})")) +
            "\n已满足：" + string.Join("、", plan.Satisfied.Select(x => x.File.Name).DefaultIfEmpty("无")) +
            "\n平台约束：" + string.Join("、", plan.Constraints.DefaultIfEmpty("无")) +
            "\n可选前置：" + string.Join("、", plan.Optional.DefaultIfEmpty("无")) +
            (replacement == null ? "" : "\n已确认替换：" + Path.GetFileName(replacement.Path));
        foreach (var j in matching)
            if (j.ModBatch != batch || j.InstanceConfiguration != config || proposed.Any(p =>
                j.Target.Equals(p.target, StringComparison.OrdinalIgnoreCase) &&
                (j.Category != p.kind || !j.File.Sha512.Equals(p.file.Sha512, StringComparison.OrdinalIgnoreCase))))
                throw new IOException("前置计划已变化。请取消原任务后重新安装。");
        foreach (var p in proposed)
            if (unfinished.Any(j => j.ModBatch != batch && j.Target.Equals(p.target, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("同路径已有其他下载任务：" + p.file.Name);
        var validated = false;
        string? importStage = null;
        try
        {
            GuardModTarget(instance, folder);
            ModImport.NoDirectoryLinks(folder);
            Directory.CreateDirectory(folder);
            foreach (var p in proposed)
            {
                Remember(p.file.Sha512, p.item);
                jobs.Add(matching.FirstOrDefault(j => j.Target.Equals(p.target, StringComparison.OrdinalIgnoreCase)) ??
                    model.Downloads.Enqueue(p.file, folder, instance.Name, p.kind, instance.Id, config, chosen.ProjectId, batch, rootVersion, p.item.Id));
            }
            model.Downloads.UpdateModBatchPlan(batch, summary);
            var key = (instance.Id, chosen.ProjectId);
            foreach (var job in jobs)
            {
                token.ThrowIfCancellationRequested();
                GuardModTarget(instance, folder);
                if (imported == null)
                {
                    modJobs[key] = ("下载中", job.Id);
                    ModJobsChanged?.Invoke();
                }
                if (await RunDownloadAsync(job.Id, stageOnly: true)) continue;
                var state = model.Downloads.Items.FirstOrDefault(x => x.Id == job.Id);
                if (state?.State is "已取消" or "已暂停")
                {
                    model.Downloads.SetModBatchOutcome(batch);
                    return false;
                }
                throw new IOException(state?.Error ?? "安装未完成。");
            }

            void Guard()
            {
                token.ThrowIfCancellationRequested();
                GuardModTarget(instance, folder);
                if (jobs.Any(j => !model.Downloads.Items.Any(x => x.Id == j.Id && x.State == "等待提交")))
                    throw new OperationCanceledException("安装任务已取消。");
            }

            Guard();
            validated = true;
            if (imported == null)
            {
                modJobs[key] = ("安装中", null);
                ModJobsChanged?.Invoke();
            }
            var staged = jobs.Select(Downloads.StagingPath).ToArray();
            var originalPaths = await Task.Run(() => model.LocalFiles(instance), token);
            var scanned = await inventory.ScanAsync([.. staged, .. originalPaths], token, instance.Loader);
            var existing = scanned.Skip(staged.Length).ToArray();
            var candidates = scanned.Take(staged.Length).ToList();
            if (imported != null) candidates.Add(imported);
            var java = await ModJavaMajorAsync(instance);
            for (var i = 0; i < proposed.Length; i++) RememberManifest(candidates[i], proposed[i].item);
            var incoming = candidates.Select((j, i) => j with
                { Path = i < proposed.Length ? proposed[i].target : InstanceStore.SafeFile(folder, Path.GetFileName(j.Path)) }).ToArray();
            foreach (var jar in incoming)
            {
                if (jar.Ids.Length == 0) throw new InvalidDataException(jar.Diagnostic ?? "JAR 没有可验证的 Mod ID。");
                if (existing.Any(j => j.Hash == jar.Hash)) throw new IOException("实例中已有相同文件。");
                var replacing = replacedPaths.GetValueOrDefault(jar.Path);
                if (existing.Any(j => j.Disabled && !LauncherModel.ModPathComparer.Equals(j.Path, replacing?.Path) &&
                    j.Ids.Intersect(jar.Ids, StringComparer.OrdinalIgnoreCase).Any()))
                    throw new IOException("实例中存在相同 Mod ID 的禁用文件。");
            }
            foreach (var (path, old) in replacedPaths)
                if (!incoming.Single(j => j.Path == path).Ids.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(old.Ids))
                    throw new IOException("新旧文件的 Mod ID 不一致：" + Path.GetFileName(path));

            var oldWire = existing.Select(j => new InstalledMod(j.Path, identities.GetValueOrDefault(j.Hash))).ToArray();
            var newWire = oldWire.Where(x => !replacedPaths.ContainsKey(x.Path)).Concat(
                incoming.Select((j, i) => new InstalledMod(j.Path, i < proposed.Length ? proposed[i].item : chosen))).ToArray();
            var next = existing.Where(j => !replacedPaths.ContainsKey(j.Path)).Concat(incoming).ToArray();
            var (before, after) = await Task.Run(() =>
                (InstanceModAnalysis.Analyze(instance, existing, oldWire, java, token),
                 InstanceModAnalysis.Analyze(instance, next, newWire, java, token)), token);
            var paths = incoming.Select(j => j.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var previous = before.Issues.ToHashSet();
            var disabledChecks = incoming.Where(j => j.Disabled).SelectMany(j =>
                ModCompatibility.Check(j, instance, next, replacedPaths[j.Path], java).Select(f =>
                    new InstanceModIssue(j.Path, f.Kind, f.Kind == ModProblem.Unknown ? ModAssessment.Unknown :
                        f.Blocks ? ModAssessment.Conflict : ModAssessment.Risk, f.Message, f.ModId)));
            var changes = after.Issues.Where(i => paths.Contains(i.Owner) || !previous.Contains(i)).Concat(disabledChecks).ToArray();
            var blocking = changes.Where(i => i.Assessment is ModAssessment.Conflict or ModAssessment.Unknown).ToArray();
            var ranges = incoming.SelectMany(j => j.Requirements.Select(r =>
                $"{Path.GetFileName(j.Path)} → {r.Id} ({string.Join(" / ", r.Ranges)})")).Distinct().Take(35);
            var reviewed = summary + "\n清单约束：" + string.Join("、", ranges.DefaultIfEmpty("无")) +
                "\n兼容性说明：" + string.Join("、", after.Notes.Take(10).DefaultIfEmpty("无"));
            if (blocking.Length > 0)
            {
                model.Downloads.UpdateModBatchPlan(batch, reviewed + "\n待解决：" + string.Join("、", blocking.Take(12).Select(i => i.Evidence)));
                var missing = blocking.Where(i => i.Kind == ModProblem.Missing && i.ModId != null)
                    .Select(i => (Jar: next.First(j => j.Path == i.Owner), Finding: new ModFinding(i.Kind, i.Evidence, i.ModId)))
                    .Where(x => x.Jar.Requirements.Any(r => r.Id == x.Finding.ModId && !r.Optional && !r.Conflict));
                var more = TrustedDependencies(instance, missing).Except(chosen.Dependencies).ToArray();
                var rejects = blocking.Where(i => i.Kind == ModProblem.Version && i.ModId != null)
                    .SelectMany(i => incoming.Take(proposed.Length).Select((j,n) => (j, Item: proposed[n].item))
                        .Where(x => x.Item.Id != chosen.Id && Replaces(x.Item) == null && (x.j.Ids.Contains(i.ModId!, StringComparer.OrdinalIgnoreCase) ||
                            x.j.Provides.Any(a => a.Id.Equals(i.ModId, StringComparison.OrdinalIgnoreCase)))).Select(x => x.Item.Id))
                    .Where(id => !excluded.Contains(id)).Distinct().ToArray();
                if (extendPlan != null && extension < 12 && (more.Length > 0 || rejects.Length > 0))
                {
                    var augmented = chosen with { Dependencies = [.. chosen.Dependencies, .. more] };
                    excluded.UnionWith(rejects);
                    var expanded = await extendPlan(augmented, excluded);
                    if (!expanded.Files.Select(x => x.Id).SequenceEqual(plan.Files.Select(x => x.Id)))
                        return await ApplyModPlanAsync(instance, augmented, expanded, replacement, imported, token, extendPlan, extension + 1, excluded, batchReplacements);
                }
                var failure = "安装模拟未通过：\n" + string.Join("\n", blocking.Take(30)
                    .Select(i => Path.GetFileName(i.Owner) + " · " + i.Evidence));
                if (blocking.All(i => i.Assessment == ModAssessment.Conflict)) throw new ModCandidateRejected(failure);
                throw new InvalidDataException(failure);
            }
            if (matching.Any(j => jobs.All(x => x.Id != j.Id)))
                throw new IOException("前置计划已变化，请取消原任务后重试。");
            var risks = changes.Where(i => i.Assessment == ModAssessment.Risk).ToArray();
            model.Downloads.UpdateModBatchPlan(batch, reviewed + "\n风险：" +
                string.Join("、", risks.Take(12).Select(x => x.Evidence).DefaultIfEmpty("无")));
            var previews = proposed.Where(p => p.item.Channel != ModChannel.Release)
                .Select(p => $"{p.file.Name} · {p.item.Channel}").ToArray();
            if ((risks.Length != 0 || previews.Length != 0) && !await ConfirmAsync("以下文件为测试版、渠道未知或存在建议性风险，是否继续？\n" +
                string.Join("\n", previews.Concat(risks.Take(12).Select(x => x.Evidence)))))
                throw new OperationCanceledException();
            var files = jobs.Select((job, i) => new StagedMod(staged[i], job.Target, job.File.Sha512,
                Replaces(proposed[i].item)?.Hash)).ToList();
            if (imported != null)
            {
                var stage = Path.Combine(Path.GetDirectoryName(staged[0])!, Guid.NewGuid().ToString("N") + ".import");
                ModImport.NoDirectoryLinks(Path.GetDirectoryName(stage)!);
                if ((File.GetAttributes(imported.Path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("来源文件是链接。");
                await using (var source = new FileStream(imported.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
                await using (var target = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    importStage = stage;
                    await source.CopyToAsync(target, token);
                }
                files.Add(new(stage, InstanceStore.SafeFile(folder, Path.GetFileName(imported.Path)), imported.Hash));
            }
            await ModBatchCommit.ApplyAsync(folder, files, Guard, token, batch, async () =>
            {
                Guard();
                var current = await Task.Run(() => model.LocalFiles(instance), token);
                if (!current.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(originalPaths))
                    throw new IOException("实例模组列表在分析期间发生变化，请重试。");
                var compared = await inventory.ScanAsync(originalPaths, token, force: true);
                if (compared.Where((j,i) => j.Hash != existing[i].Hash).Any())
                    throw new IOException("现有模组在分析期间发生变化，请重试。");
            });
            model.Downloads.CompleteModBatch(batch);
            await ModBatchCommit.FinalizeBatchAsync(folder, batch);
            foreach (var job in jobs) transferProgress.Remove(job.Id);
            var completed = await inventory.ScanAsync(files.Select(f => f.Target).ToArray(), token);
            if (completed.Where((file, i) => !file.Hash.Equals(files[i].Hash, StringComparison.OrdinalIgnoreCase)).Any())
                throw new IOException("安装已提交，但重新扫描时发现文件变化。请检查实例。");
            return true;
        }
        catch (OperationCanceledException)
        {
            var cancelled = model.Downloads.Items.Any(j => j.ModBatch == batch && j.State == "已取消");
            model.Downloads.SetModBatchOutcome(batch, discardStaged: cancelled);
            return false;
        }
        catch (Exception ex)
        {
            model.Downloads.SetModBatchOutcome(batch, ex.Message, discardStaged: validated);
            throw;
        }
        finally
        {
            if (importStage != null)
            {
                try { File.Delete(importStage); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { status.Text = "未能移除暂存文件：" + Path.GetFileName(importStage); }
            }
        }
    }
}
