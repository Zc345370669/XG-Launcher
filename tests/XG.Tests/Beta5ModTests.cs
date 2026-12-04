// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using XG.Core;

internal static class Beta5ModTests
{
    internal static async Task RunAsync(string root)
    {
        var folder = Path.Combine(root, "beta5", "mods");
        var stage = Path.Combine(Path.GetDirectoryName(folder)!, ".xg-mod-stage");
        Directory.CreateDirectory(stage);
        Directory.CreateDirectory(folder);
        var archive = Path.Combine(folder, "multi.jar");
        using (var jar = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(jar.CreateEntry("fabric.mod.json").Open()))
                writer.Write("""{"id":"multi_fabric","version":"1.0","depends":{"minecraft":"1.21.x"}}""");
            using (var writer = new StreamWriter(jar.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                writer.Write("[[mods]]\nmodId='multi_neo'\nversion='2.0'\n");
        }
        var scanner = new ModInventory();
        var fabric = (await scanner.ScanAsync([archive], default, "Fabric")).Single();
        var neo = (await scanner.ScanAsync([archive], default, "NeoForge")).Single();
        Check(fabric.Hash == neo.Hash && fabric.Ids.SequenceEqual(["multi_fabric"]) && neo.Ids.SequenceEqual(["multi_neo"]) &&
            neo.Version == "2.0", "one JAR must retain separate loader metadata without losing its hash");
        var target = Path.Combine(folder, "disabled.jar.disabled");
        var stageFile = Path.Combine(stage, "replace.part");
        await File.WriteAllTextAsync(target, "old");
        await File.WriteAllTextAsync(stageFile, "new");
        string Hash(string path) => Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(path)));
        await ModBatchCommit.ApplyAsync(folder, [new(stageFile, target, Hash(stageFile), Hash(target))], () => { }, default);
        Check(File.ReadAllText(target) == "new" && !File.Exists(target[..^9]), "replacement changed the disabled flag");
        File.WriteAllText(stageFile, "other");
        File.WriteAllText(target[..^9], "active");
        try
        {
            await ModBatchCommit.ApplyAsync(folder, [new(stageFile, target, Hash(stageFile), Hash(target))], () => { }, default);
            throw new Exception("paired active file was not guarded");
        }
        catch (IOException error) when (error.Message.Contains("另一种启用状态")) { }
        Check(File.ReadAllText(target) == "new" && File.ReadAllText(target[..^9]) == "active" && File.ReadAllText(stageFile) == "other",
            "failed replacement changed either original");
        Check(!Directory.Exists(Path.Combine(Path.GetDirectoryName(folder)!, ".xg-mod-backups")) &&
            !Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(folder)!, ".xg-mod-transaction"), "*.rollback").Any(),
            "disabled update created a history file");
        Console.WriteLine("PASS loader-specific manifests, disabled update and collision rollback with no retained history");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
