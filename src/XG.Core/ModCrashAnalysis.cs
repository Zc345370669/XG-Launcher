// SPDX-License-Identifier: MIT
namespace XG.Core;

public sealed record ModLogFinding(string Source, bool Explicit, string Category, string Evidence, string Advice);
public static class ModCrashAnalysis
{
    private const int Tail = 320 * 1024;
    private static readonly (string Category, string Advice, string[] Clues)[] Rules =
    [
        ("重复 Mod ID", "核对重复的 Mod ID，保留符合实例要求的版本。",
            ["duplicate mod", "duplicatemodsfoundexception"]),
        ("Java 版本", "在实例设置核对 Java 主版本和架构。",
            ["unsupportedclassversionerror", "class file version", "requires java", "requires version of 'java'"]),
        ("加载器版本", "核对加载器及版本，使用该加载器发布的模组。",
            ["requires fabric loader", "requires version of 'fabricloader'", "requires neoforge", "requires forge",
             "requires quilt loader", "requires language provider", "different loader", "missing language javafml"]),
        ("Minecraft 版本", "选择清单明确支持当前 Minecraft 版本的文件。",
            ["requires minecraft", "requires version of 'minecraft'", "newer version of minecraft"]),
        ("缺少前置", "按日志核对所缺 Mod ID 和版本，再补齐必要前置。",
            ["missing mandatory dependencies", "missing dependency", "which is missing", "missing or unsupported mandatory dependencies"]),
        ("明确依赖冲突", "核对日志列出的双方和版本范围，在实例副本中验证。",
            ["incompatible mod set", "conflicting mods found", "is incompatible with", "dependency conflict"])
    ];

    public static ModLogFinding[] Analyze(string game, CancellationToken token = default)
    {
        var files = new List<string> { Path.Combine(game,"logs","latest.log"), Path.Combine(game,"logs","debug.log") };
        var report = new DirectoryInfo(Path.Combine(game, "crash-reports"));
        try
        {
            ModImport.NoDirectoryLinks(report.FullName);
            if (report.Exists) files.AddRange(report.EnumerateFiles("*.txt").Take(512).OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(3).Select(f => f.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var results = new List<ModLogFinding>();
        var sanitizer = new GameLogSanitizer(null);
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(path)) continue;
                ModImport.NoDirectoryLinks(Path.GetDirectoryName(path)!);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var offset = Math.Max(0, stream.Length - Tail);
                stream.Position = offset;
                var bytes = new byte[Tail];
                var length = stream.ReadAtLeast(bytes, Tail, false);
                using var reader = new StringReader(System.Text.Encoding.UTF8.GetString(bytes, 0, length));
                if (offset > 0) reader.ReadLine();
                var count = 0;
                while (reader.ReadLine() is { } line && count < 24)
                {
                    token.ThrowIfCancellationRequested();
                    if (line.Length > 2000) line = line[..2000];
                    var rule = Rules.FirstOrDefault(r => r.Clues.Any(c => line.Contains(c, StringComparison.OrdinalIgnoreCase)));
                    var suspect = line.Contains("Suspected Mod", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("MixinApplyError", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Mixin apply for mod", StringComparison.OrdinalIgnoreCase);
                    if (rule.Category == null && !suspect) continue;
                    var evidence = sanitizer.Redact(line.Trim());
                    results.Add(rule.Category == null ?
                        new(Path.GetFileName(path), false, "疑似关联", evidence, "核对异常栈和相关模组更新说明，在实例副本中复现。") :
                        new(Path.GetFileName(path), true, rule.Category, evidence, rule.Advice));
                    count++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return results.Distinct().Take(40).ToArray();
    }
}
