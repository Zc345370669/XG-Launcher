// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;

namespace XG.Core;

public enum ModProblem { Unknown, Missing, Version, Loader, Duplicate, DeclaredConflict, Cycle }
public sealed record ModFinding(ModProblem Kind, string Message, string? ModId = null)
{
    public bool Blocks => Kind != ModProblem.Unknown;
}

public static class ModCompatibility
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public static ModFinding[] Check(JarMod incoming, Instance target, IReadOnlyList<JarMod> local, JarMod? replacing = null, int? javaMajor = null)
    {
        incoming = incoming.ForLoader(target.Loader);
        replacing = replacing?.ForLoader(target.Loader);
        if (incoming.Ids.Length == 0) return [new(ModProblem.Unknown, "缺少可识别的模组清单或 Mod ID。")];
        var issues = new List<ModFinding>();
        if (!Ids.Equals(incoming.Loader, target.Loader))
            issues.Add(new(ModProblem.Loader, $"JAR 声明 {incoming.Loader}，实例为 {target.Loader}。"));
        var others = local.Where(x => !Ids.Equals(x.Path, incoming.Path) && !Ids.Equals(x.Path, replacing?.Path))
            .Select(x => x.ForLoader(target.Loader)).ToArray();
        var active = others.Where(x => !x.Disabled && Ids.Equals(x.Loader, target.Loader)).ToArray();
        var duplicate = others.SelectMany(x => x.Ids).Intersect(incoming.Ids, Ids).ToArray();
        if (duplicate.Length > 0) issues.Add(new(ModProblem.Duplicate, "重复 Mod ID：" + string.Join("、", duplicate)));
        if (incoming.Partial || incoming.Version.Length == 0 || !incoming.Requirements.Any(r => r.Id == "minecraft" && !r.Conflict))
            issues.Add(new(ModProblem.Unknown, "清单没有完整声明游戏版本、模组版本或依赖。"));

        var loaderId = target.Loader.ToLowerInvariant() switch { "fabric" => "fabricloader", "quilt" => "quilt_loader", var x => x };
        string[] VersionsFor(string id) => id switch
        {
            "minecraft" => [target.Version],
            "java" => [javaMajor?.ToString(CultureInfo.InvariantCulture) ?? ""],
            _ when id == loaderId => [target.LoaderVersion ?? ""],
            _ => active.Append(incoming).Where(x => x.Ids.Contains(id, Ids)).Select(x => x.Version).ToArray()
        };

        bool? Ignored(JarRequirement requirement, string loader)
        {
            if (requirement.Unless == null) return false;
            var uncertain = false;
            foreach (var alternative in requirement.Unless)
            {
                var bypass = Ignored(alternative, loader);
                if (bypass == true) continue;
                var matches = VersionsFor(alternative.Id).Select(v => MatchesForInstance(v, alternative, loader, target)).ToArray();
                if (matches.Contains(true) && bypass == false) return true;
                uncertain |= matches.Contains(null) || matches.Contains(true);
            }
            return uncertain ? null : false;
        }
        foreach (var requirement in incoming.Requirements)
        {
            var ignored = Ignored(requirement, incoming.Loader);
            if (ignored == true) continue;
            if (ignored == null)
            {
                issues.Add(new(ModProblem.Unknown, $"无法判定 {requirement.Id} 声明的豁免条件。", requirement.Id));
                continue;
            }
            var versions = VersionsFor(requirement.Id);
            var range = string.Join(" / ", requirement.Ranges);
            if (versions.Length == 0)
            {
                if (!requirement.Conflict && !requirement.Optional) issues.Add(new(ModProblem.Missing, $"缺少前置 {requirement.Id}（{range}）。", requirement.Id));
                continue;
            }
            var matches = versions.Select(v => MatchesForInstance(v, requirement, incoming.Loader, target)).ToArray();
            if (matches.Contains(true))
            {
                if (requirement.Conflict) issues.Add(new(ModProblem.DeclaredConflict, $"清单声明与 {requirement.Id}（{range}）冲突。", requirement.Id));
            }
            else if (matches.Contains(null))
                issues.Add(new(ModProblem.Unknown, $"无法判定 {requirement.Id}（{range}）。", requirement.Id));
            else if (!requirement.Conflict)
                issues.Add(new(ModProblem.Version, $"{requirement.Id} 要求 {range}，已发现 {string.Join(" / ", versions)}。", requirement.Id));
        }
        if (replacing != null && !incoming.Ids.ToHashSet(Ids).SetEquals(replacing.Ids))
            issues.Add(new(ModProblem.Version, "新旧 JAR 的 Mod ID 集合不一致。"));
        foreach (var owner in active)
        {
            foreach (var requirement in owner.Requirements.Where(d => incoming.Ids.Contains(d.Id, Ids) ||
                replacing != null && d.Unless != null))
            {
                if (!requirement.Conflict && replacing == null) continue;
                var ignored = Ignored(requirement, owner.Loader);
                var versions = VersionsFor(requirement.Id);
                if (ignored == true || requirement.Optional && versions.Length == 0) continue;
                var results = versions.Select(v => MatchesForInstance(v, requirement, owner.Loader, target)).ToArray();
                bool? match = ignored == null ? null : results.Contains(true) ? true : results.Contains(null) ? null : false;
                var range = string.Join(" / ", requirement.Ranges);
                var name = Path.GetFileName(owner.Path);
                if (requirement.Conflict && match != false)
                    issues.Add(new(match == true ? ModProblem.DeclaredConflict : ModProblem.Unknown,
                        $"{name} 声明与 {requirement.Id}（{range}）冲突。", requirement.Id));
                else if (!requirement.Conflict && match != true)
                    issues.Add(new(match == null ? ModProblem.Unknown : ModProblem.Version, $"{name} 需要 {requirement.Id}（{range}），无法安全替换。", requirement.Id));
            }
        }
        return issues.Distinct().ToArray();
    }

    public static bool? MatchesForInstance(string version, JarRequirement req, string loader, Instance target)
    {
        var standard = Matches(version, req, loader);
        if (standard == true || loader != "NeoForge" || target.Loader != "NeoForge" || target.Version != "1.21.1" ||
            target.LoaderVersion?.StartsWith("21.1.", StringComparison.Ordinal) != true ||
            Compare(target.LoaderVersion, "21.1.1") is not >= 0) return standard;
        // Official FancyModLoader 1.21.1 VersionSupportMatrix, limited to platform IDs.
        var equivalent = req.Id switch { "minecraft" => "1.21", "neoforge" => "21.0.166", _ => null };
        return equivalent != null && Matches(equivalent, req, loader) == true ? true : standard;
    }

    public static bool? Matches(string version, JarRequirement requirement, string loader)
    {
        var answers = requirement.Ranges.Select(range => Range(version, range.Trim(), loader is "Forge" or "NeoForge", loader == "Quilt")).ToArray();
        if (answers.Contains(true)) return true;
        return answers.Length == 0 || answers.Contains(null) ? null : false;
    }

    private static bool? Range(string version, string range, bool maven, bool quilt)
    {
        if (range is "" or "*") return true;
        if (version.Length == 0) return null;
        if (range[0] is '[' or '(') return IntervalSet(version, range);
        if (maven) return version == range ? true : null;
        var terms = range.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => Term(version, quilt && t.Length > 0 && char.IsAsciiDigit(t[0]) && t.All(c => char.IsAsciiDigit(c) || c == '.') ? "^" + t : t)).ToArray();
        return terms.Contains(false) ? false : terms.Contains(null) ? null : true;
    }

    private static bool? IntervalSet(string version, string range)
    {
        var rest = range.AsSpan();
        var uncertain = false;
        var matched = false;
        for (var i = 0; i < 32; i++)
        {
            rest = rest.TrimStart();
            if (rest.IsEmpty || rest[0] is not ('[' or '(')) return null;
            var end = rest.IndexOfAny(']', ')');
            if (end < 2) return null;
            var bounds = rest[1..end].ToString().Split(',', StringSplitOptions.TrimEntries);
            if (bounds.Any(x => x.IndexOfAny(['[', ']', '(', ')']) >= 0)) return null;
            if (bounds.Length == 1 && rest[0] == '[' && rest[end] == ']' && bounds[0].Length != 0)
            {
                var exact = Compare(version, bounds[0]);
                uncertain |= exact == null;
                matched |= exact == 0;
            }
            else if (bounds.Length == 2)
            {
                var low = bounds[0].Length == 0 ? 1 : Compare(version, bounds[0]);
                var high = bounds[1].Length == 0 ? -1 : Compare(version, bounds[1]);
                uncertain |= low == null || high == null;
                matched |= (low > 0 || low == 0 && rest[0] == '[') && (high < 0 || high == 0 && rest[end] == ']');
            }
            else return null;
            rest = rest[(end + 1)..].Trim();
            if (rest.IsEmpty) return matched ? true : uncertain ? null : false;
            if (rest[0] != ',') return null;
            rest = rest[1..];
        }
        return null;
    }

    private static bool? Term(string version, string term)
    {
        if (term is "*" or "x" or "X") return true;
        var raw = term.TrimStart('>', '<', '=', '^', '~');
        var op = term[..(term.Length - raw.Length)];
        var parts = raw.Split('.');
        if (op.Length == 0 && parts[^1] is "x" or "X" or "*")
        {
            if (!Numbers(version, out var current) || !Numbers(string.Join(".", parts[..^1]), out var prefix)) return null;
            return current.Take(prefix.Length).SequenceEqual(prefix);
        }
        var compare = Compare(version, raw);
        if (compare == null) return null;
        if (op is "^" or "~")
        {
            if (!Numbers(raw, out var basis) || !Numbers(version, out var current)) return null;
            var index = op == "~" ? Math.Min(1, basis.Length - 1) : Array.FindIndex(basis, n => n != 0);
            if (index < 0) index = basis.Length - 1;
            return compare >= 0 && current.Take(index + 1).SequenceEqual(basis.Take(index + 1));
        }
        return op switch { ">=" => compare >= 0, ">" => compare > 0, "<=" => compare <= 0,
            "<" => compare < 0, "" or "=" => compare == 0, _ => null };
    }

    public static int? Compare(string left, string right)
    {
        var a = left.Split('+', 2)[0].Split('-', 2);
        var b = right.Split('+', 2)[0].Split('-', 2);
        if (left == right && left.Length > 0) return 0;
        if (!Numbers(a[0], out var av) || !Numbers(b[0], out var bv)) return null;
        for (int i = 0; i < Math.Max(av.Length, bv.Length); i++)
        {
            var order = av.ElementAtOrDefault(i).CompareTo(bv.ElementAtOrDefault(i));
            if (order != 0) return order;
        }
        if (a.Length != b.Length) return b.Length.CompareTo(a.Length);
        if (a.Length == 1 || a[1] == b[1]) return 0;
        var ac = a[1].Split('.');
        var bc = b[1].Split('.');
        for (var i = 0; i < Math.Min(ac.Length, bc.Length); i++)
        {
            var an = int.TryParse(ac[i], NumberStyles.None, CultureInfo.InvariantCulture, out var ai);
            var bn = int.TryParse(bc[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bi);
            var order = an && bn ? ai.CompareTo(bi) : an != bn ? bn.CompareTo(an) : string.CompareOrdinal(ac[i], bc[i]);
            if (order != 0) return order;
        }
        return ac.Length.CompareTo(bc.Length);
    }

    private static bool Numbers(string value, out int[] numbers)
    {
        var parts = value.Split('+', 2)[0].Split('.');
        numbers = new int[parts.Length];
        if (parts.Length > 8 || value.Length > 80) return false;
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        return true;
    }
}

public static class ModImport
{
    public static string[] Find(string[] paths, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<(string Path, int Depth)>(paths.Select(p => (Path.GetFullPath(p), 0)));
        var result = new List<string>();
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(item.Path)) continue;
            if (seen.Count > 4096) throw new IOException("扫描项太多，请分批导入。");
            if ((File.GetAttributes(item.Path) & FileAttributes.ReparsePoint) != 0) continue;
            if (Directory.Exists(item.Path))
            {
                if (item.Depth < 8)
                    foreach (var next in Directory.EnumerateFileSystemEntries(item.Path).Take(4097))
                        pending.Push((next, item.Depth + 1));
            }
            else if (item.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) result.Add(item.Path);
        }
        return result.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static void NoDirectoryLinks(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("目标目录的路径含链接。");
    }

    public static async Task<string> InstallAsync(JarMod incoming, string folder, Action guard, CancellationToken token)
    {
        NoDirectoryLinks(folder);
        var target = InstanceStore.SafeFile(folder, Path.GetFileName(incoming.Path));
        if (File.Exists(target) || File.Exists(target + ".disabled")) throw new IOException("同名文件已存在。");
        if ((File.GetAttributes(incoming.Path) & FileAttributes.ReparsePoint) != 0) throw new IOException("来源文件是链接。");
        Directory.CreateDirectory(folder);
        var stage = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await Task.Run(async () =>
            {
                await using var source = File.OpenRead(incoming.Path);
                await using (var destination = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await source.CopyToAsync(destination, token).ConfigureAwait(false);
                await using var copy = File.OpenRead(stage);
                var hash = Convert.ToHexStringLower(await SHA512.HashDataAsync(copy, token).ConfigureAwait(false));
                if (hash != incoming.Hash) throw new IOException("来源文件在扫描后已变更。");
            }, token);
            token.ThrowIfCancellationRequested();
            guard();
            NoDirectoryLinks(folder);
            if (File.Exists(target + ".disabled")) throw new IOException("禁用的同名文件已存在。");
            File.Move(stage, target, false);
            return target;
        }
        finally { File.Delete(stage); }
    }
}
