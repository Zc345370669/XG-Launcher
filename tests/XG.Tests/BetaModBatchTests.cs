// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using XG.Core;

internal static class BetaModBatchTests
{
    internal static async Task RunAsync(string root)
    {
        var game = Path.Combine(root, "beta2-mod-batch");
        var folder = Path.Combine(game, "mods");
        var staging = Path.Combine(game, ".xg-mod-stage");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(folder);
        var changed = Path.Combine(folder, "existing.jar");
        var next = Path.Combine(folder, "next.jar");
        var collision = Path.Combine(folder, "external.jar");
        File.WriteAllText(changed, "old-original");
        var upgrade = Stage("updated", changed, Digest("old-original"));
        var newMod = Stage("new", next);
        var last = Stage("races", collision);
        int commits = 0;
        await FailsAsync(() => ModBatchCommit.ApplyAsync(folder, [upgrade, newMod, last], () =>
        {
            if (++commits == 4) File.WriteAllText(collision, "external");
        }, default));
        Check(File.ReadAllText(changed) == "old-original" && !File.Exists(next) &&
            File.ReadAllText(collision) == "external" && File.Exists(upgrade.Stage) && File.Exists(newMod.Stage),
            "failed commit did not restore the original file and remove newly installed artifacts");
        await ModBatchCommit.ApplyAsync(folder, [upgrade, newMod], () => { }, default);
        Check(File.ReadAllText(changed) == "updated" && File.ReadAllText(next) == "new" &&
            !Directory.Exists(Path.Combine(game, ".xg-mod-backups")) &&
            !Directory.EnumerateFiles(Path.Combine(game, ".xg-mod-transaction"), "*.rollback").Any() &&
            !File.Exists(upgrade.Stage) && !File.Exists(newMod.Stage) && !ModBatchCommit.NeedsRecovery(folder),
            "successful update retained an old file, stage or transaction");
        var legacy = Path.Combine(root, "old-format-mod-batch");
        var legacyMods = Directory.CreateDirectory(Path.Combine(legacy, "mods")).FullName;
        var legacyTransaction = Directory.CreateDirectory(Path.Combine(legacy, ".xg-mod-transaction")).FullName;
        var historic = Directory.CreateDirectory(Path.Combine(legacy, ".xg-mod-backups")).FullName;
        var backup = Guid.NewGuid().ToString("N") + ".jar";
        var legacyTarget = Path.Combine(legacyMods, "existing.jar");
        var legacyStage = Directory.CreateDirectory(Path.Combine(legacy, ".xg-mod-stage")).FullName;
        var journal = Path.Combine(legacyTransaction, "active.json");
        File.WriteAllText(Path.Combine(historic, "user-history.jar"), "history outside the active transaction");
        foreach (var committed in new[] { false, true })
        {
            File.Delete(Path.Combine(legacyStage, "update.part"));
            File.WriteAllText(Path.Combine(historic, backup), "old");
            File.WriteAllText(legacyTarget, "new");
            InstanceStore.WriteJson(journal, new { Schema = 1, Batch = (Guid?)null, Committed = committed,
                Files = new[] { new { Stage = ".xg-mod-stage/update.part", Target = "existing.jar",
                    Hash = Digest("new"), OldHash = Digest("old"), Backup = backup } } });
            var restored = await ModBatchCommit.RecoverAsync(legacyMods, default);
            Check(restored?.Committed == committed && !File.Exists(journal) &&
                File.ReadAllText(legacyTarget) == (committed ? "new" : "old") &&
                File.Exists(Path.Combine(historic, backup)) == committed &&
                File.ReadAllText(Path.Combine(historic, "user-history.jar")) == "history outside the active transaction",
                "legacy journal recovery or historical files changed");
        }
        Console.WriteLine("PASS hotfix-era journal recovery preserves unrelated historical backups and resumes unfinished replacements");
        using (var cancel = new CancellationTokenSource())
        {
            var first = Stage("one", Path.Combine(folder, "cancel-one.jar"));
            var second = Stage("two", Path.Combine(folder, "cancel-two.jar"));
            var steps = 0;
            try
            {
                await ModBatchCommit.ApplyAsync(folder, [first, second], () =>
                {
                    if (++steps == 2) cancel.Cancel();
                    cancel.Token.ThrowIfCancellationRequested();
                }, cancel.Token);
                throw new Exception("cancel during commit did not propagate");
            }
            catch (OperationCanceledException) { }
            Check(!File.Exists(first.Target) && !File.Exists(second.Target) && File.Exists(first.Stage),
                "cancellation retained a final file or lost verified staged bytes");
        }
        var preflight = Stage("unstaged", Path.Combine(folder, "must-not-appear.jar"));
        File.WriteAllText(preflight.Stage, "changed after scan");
        await FailsAsync(() => ModBatchCommit.ApplyAsync(folder, [preflight], () => { }, default));
        Check(!File.Exists(preflight.Target), "file failing staged hash verification was installed");

        var local = Path.Combine(staging, "quilt.jar");
        using (var stream = ZipFile.Open(local, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(stream.CreateEntry("quilt.mod.json").Open()))
            writer.Write("""{"quilt_loader":{"id":"quilt_test","version":"1.2.0","depends":[{"id":"minecraft","versions":{"all":[">=1.21","<1.22"]}},{"id":"required_mod","versions":">=2","unless":[{"id":"replacement","versions":{"any":["=1.3","=1.4"]}},"other_replacement"]},{"id":"optional_mod","versions":">=2","optional":true}],"breaks":[{"id":"blocked","unless":"replacement"}]}}""");
        var inventory = new ModInventory();
        var mod = (await inventory.ScanAsync([local], default)).Single();
        var instance = new Instance(Guid.NewGuid(), "Quilt fixture", "1.21.1", "Quilt");
        JarMod Installed(string id, string version) => mod with { Ids = [id], Version = version, Path = $"{id}.jar", Requirements = [] };
        var onlyBlocked = ModCompatibility.Check(mod, instance, [Installed("blocked", "1.0")]);
        Check(onlyBlocked.Any(i => i is { Kind: ModProblem.Missing, ModId: "required_mod" }) &&
            onlyBlocked.Any(i => i is { Kind: ModProblem.DeclaredConflict, ModId: "blocked" }) &&
            !onlyBlocked.Any(i => i.ModId == "optional_mod"), "Quilt conditions, optionality or conflict failed");
        var withUnless = ModCompatibility.Check(mod, instance, [Installed("replacement", "1.4"), Installed("blocked", "1.0")]);
        Check(withUnless.Length == 0, "Quilt unless alternatives did not bypass required/conflicting mods");
        var wrong = ModCompatibility.Check(mod, instance with { Version = "1.22" },
            [Installed("replacement", "1.3"), Installed("optional_mod", "1.0")]);
        Check(wrong.Any(i => i is { Kind: ModProblem.Version, ModId: "minecraft" }) &&
            wrong.Any(i => i is { Kind: ModProblem.Version, ModId: "optional_mod" }), "Quilt version logic did not enforce all predicates");
        Console.WriteLine("PASS beta.2 staged hash verification, late collision rollback, successful cleanup without history and Quilt unless/optional/all/any fixture");

        StagedMod Stage(string text, string destination, string? original = null)
        {
            var stage = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".part");
            File.WriteAllText(stage, text);
            return new(stage, destination, Digest(text), original);
        }
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA512.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private static async Task FailsAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (IOException) { return; }
        throw new Exception("expected an I/O failure");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
