// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text.Json;

namespace XG.Core;

public sealed record StagedMod(string Stage, string Target, string Hash, string? ReplaceHash = null);
public sealed record ModBatchRecovery(Guid? Batch, bool Committed);

public static class ModBatchCommit
{
    private const int TemporaryRollbackSchema = 2;
    private sealed record Entry(string Stage, string Target, string Hash, string? OldHash, string? Backup);
    private sealed record Journal(int Schema, Guid? Batch, bool Committed, Entry[] Files);
    public static bool NeedsRecovery(string folder) => File.Exists(JournalPath(folder));

    public static async Task ApplyAsync(string folder, IReadOnlyList<StagedMod> files, Action guard,
        CancellationToken token, Guid? batch = null, Func<Task>? preflight = null)
    {
        folder = Path.GetFullPath(folder);
        if (files.Count == 0) return;
        using var lease = Lock(folder);
        var path = JournalPath(folder);
        if (Exists(path)) throw new IOException("实例有未完成的模组事务，请先恢复。");
        if (files.Any(f => !string.Equals(Path.GetDirectoryName(Path.GetFullPath(f.Target)), folder,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new IOException("安装计划有跨实例的目标文件。");

        var entries = files.Select(f => new Entry(Path.GetRelativePath(Game(folder), Path.GetFullPath(f.Stage)).Replace('\\','/'),
            Path.GetFileName(f.Target), f.Hash, f.ReplaceHash, f.ReplaceHash == null ? null : Guid.NewGuid().ToString("N") + ".rollback")).ToArray();
        var record = new Journal(TemporaryRollbackSchema, batch, false, entries);
        Validate(folder, record);
        foreach (var entry in entries)
        {
            var stage = Stage(folder, entry);
            ModImport.NoDirectoryLinks(Path.GetDirectoryName(stage)!);
            if (!await Matches(stage, entry.Hash, token)) throw new IOException("暂存文件在提交前已变化：" + entry.Target);
        }
        if (preflight != null) await preflight();
        token.ThrowIfCancellationRequested();
        InstanceStore.WriteJson(path, record);
        try
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                guard();
                ModImport.NoDirectoryLinks(folder);
                var stage = Stage(folder, entry);
                ModImport.NoDirectoryLinks(Path.GetDirectoryName(stage)!);
                var target = Target(folder, entry);
                var counterpart = entry.Target.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase) ? target[..^9] : target + ".disabled";
                if (Exists(counterpart)) throw new IOException("目标出现另一种启用状态的副本：" + entry.Target);
                if (entry.Backup == null) File.Move(stage, target, false);
                else
                {
                    if (!await Matches(target, entry.OldHash!, token))
                        throw new IOException("获准替换的原文件已发生变化：" + entry.Target);
                    token.ThrowIfCancellationRequested();
                    guard();
                    var backup = Backup(folder, record.Schema, entry);
                    ModImport.NoDirectoryLinks(Path.GetDirectoryName(backup)!);
                    if (Exists(backup)) throw new IOException("模组回滚位置已经有文件。");
                    File.Replace(stage, target, backup);
                }
            }
            InstanceStore.WriteJson(path, record with { Committed = true });
        }
        catch (Exception error)
        {
            try
            {
                await Rollback(folder, record);
                File.Delete(path);
            }
            catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException)
            { throw new IOException(recovery.Message, new AggregateException(error, recovery)); }
            throw;
        }
        if (batch == null)
        {
            await RemoveRollbackFilesAsync(folder, record, CancellationToken.None);
            File.Delete(path);
        }
    }

    public static async Task<ModBatchRecovery?> RecoverAsync(string folder, CancellationToken token)
    {
        var path = JournalPath(folder);
        if (!Exists(path)) return null;
        using var lease = Lock(folder);
        if (!Exists(path)) return null;
        var record = Read(folder);
        token.ThrowIfCancellationRequested();
        if (record.Committed)
        {
            foreach (var entry in record.Files)
                if (!await Matches(Target(folder, entry), entry.Hash, token))
                    throw new IOException("已提交的文件在恢复前发生变化：" + entry.Target);
            await RemoveRollbackFilesAsync(folder, record, token);
            if (record.Batch == null) File.Delete(path);
        }
        else
        {
            await Rollback(folder, record);
            File.Delete(path);
        }
        return new(record.Batch, record.Committed);
    }

    public static async Task FinalizeBatchAsync(string folder, Guid batch)
    {
        using var lease = Lock(folder);
        var path = JournalPath(folder);
        if (!Exists(path)) return;
        var record = Read(folder);
        if (!record.Committed || record.Batch != batch) throw new IOException("模组事务确认记录不一致。");
        await RemoveRollbackFilesAsync(folder, record, CancellationToken.None);
        File.Delete(path);
    }

    private static async Task RemoveRollbackFilesAsync(string folder, Journal record, CancellationToken token)
    {
        // Schema 1 backups belong to older releases. Only remove rollback files owned by this transaction.
        if (record.Schema != TemporaryRollbackSchema) return;
        foreach (var entry in record.Files.Where(file => file.Backup != null))
        {
            var backup = Backup(folder, record.Schema, entry);
            ModImport.NoDirectoryLinks(Path.GetDirectoryName(backup)!);
            if (!Exists(backup)) continue;
            if (!await Matches(backup, entry.OldHash!, token))
                throw new IOException("回滚文件已发生变化，无法清理：" + entry.Target);
            File.Delete(backup);
        }
    }

    private static async Task Rollback(string folder, Journal record)
    {
        var residual = new List<string>();
        foreach (var entry in record.Files.Reverse())
        {
            try
            {
                var stage = Stage(folder, entry);
                var target = Target(folder, entry);
                var stageDirectory = Path.GetDirectoryName(stage)!;
                ModImport.NoDirectoryLinks(folder);
                ModImport.NoDirectoryLinks(stageDirectory);
                var stillStaged = await Matches(stage, entry.Hash, default);
                if (entry.Backup == null)
                {
                    if (stillStaged) continue;
                    if (Exists(stage) || !await Matches(target, entry.Hash, default))
                        throw new IOException("新文件的磁盘状态已经变化。");
                    Directory.CreateDirectory(stageDirectory);
                    File.Move(target, stage, false);
                    continue;
                }
                var backup = Backup(folder, record.Schema, entry);
                ModImport.NoDirectoryLinks(Path.GetDirectoryName(backup)!);
                if (stillStaged && !Exists(backup)) continue;
                if (!await Matches(backup, entry.OldHash!, default))
                    throw new IOException("原文件回滚副本缺失或已变化。");
                if (stillStaged && !Exists(target))
                {
                    File.Move(backup, target, false);
                    continue;
                }
                if (Exists(stage) || !await Matches(target, entry.Hash, default))
                    throw new IOException("安装文件被外部更改。");
                Directory.CreateDirectory(stageDirectory);
                File.Replace(backup, target, stage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { residual.Add(entry.Target + (entry.Backup == null ? "" : $"（回滚副本 {entry.Backup}）")); }
        }
        if (residual.Count > 0)
            throw new IOException("无法安全恢复以下模组，已保留事务和现场文件：" + string.Join("、", residual));
    }

    private static Journal Read(string folder)
    {
        var file = new FileInfo(JournalPath(folder));
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is < 1 or > (1024 * 1024))
            throw new IOException("模组事务记录无效。");
        try
        {
            var record = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(file.FullName)) ?? throw new IOException("空事务记录。");
            Validate(folder, record);
            return record;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { throw new IOException("无法读取模组事务记录。", ex); }
    }

    private static void Validate(string folder, Journal record)
    {
        if (record.Schema is not (1 or TemporaryRollbackSchema) || record.Files is not { Length: > 0 and <= 128 })
            throw new IOException("模组事务格式或文件数不正确。");
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in record.Files)
        {
            if (entry == null || entry.Target == null || entry.Stage == null ||
                !(entry.Target.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                    entry.OldHash != null && entry.Target.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) ||
                !targets.Add(Target(folder, entry)) ||
                !entry.Stage.StartsWith(".xg-mod-stage/", StringComparison.Ordinal) || !stages.Add(Stage(folder, entry)) ||
                !(entry.Stage.EndsWith(".part", StringComparison.Ordinal) || entry.Stage.EndsWith(".import", StringComparison.Ordinal)) ||
                !ValidHash(entry.Hash) || (entry.OldHash == null) != (entry.Backup == null) ||
                entry.OldHash != null && (!ValidHash(entry.OldHash) ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(Backup(folder, record.Schema, entry)), "N", out _) ||
                    !string.Equals(Path.GetExtension(entry.Backup), record.Schema == 1 ? ".jar" : ".rollback", StringComparison.Ordinal)))
                throw new IOException("模组事务中的哈希、暂存路径或目标无效。");
        }
    }

    private static FileStream Lock(string folder)
    {
        if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)).Equals("mods", StringComparison.OrdinalIgnoreCase))
            throw new IOException("模组事务目标目录无效。");
        var directory = Path.GetDirectoryName(JournalPath(folder))!;
        ModImport.NoDirectoryLinks(folder);
        ModImport.NoDirectoryLinks(directory);
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, "transaction.lock");
        if (Exists(lockPath) && File.GetAttributes(lockPath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("模组事务锁是链接。");
        return new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool ValidHash(string? hash) => hash is { Length: 128 } && hash.All(Uri.IsHexDigit);
    private static string Game(string folder) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder))!;
    private static string JournalPath(string folder) => Path.Combine(Game(folder), ".xg-mod-transaction", "active.json");
    private static string Target(string folder, Entry entry) => InstanceStore.SafeFile(folder, entry.Target);
    private static string Stage(string folder, Entry entry) => entry.Stage.Split('/').Aggregate(Game(folder), InstanceStore.SafeFile);
    private static string Backup(string folder, int schema, Entry entry) => InstanceStore.SafeFile(
        Path.Combine(Game(folder), schema == 1 ? ".xg-mod-backups" : ".xg-mod-transaction"), entry.Backup!);

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static async Task<bool> Matches(string path, string hash, CancellationToken token)
    {
        if (!Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        return Convert.ToHexString(await SHA512.HashDataAsync(stream, token)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }
}
