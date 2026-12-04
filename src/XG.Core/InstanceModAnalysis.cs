// SPDX-License-Identifier: MIT
namespace XG.Core;

public enum ModAssessment { Compatible, Risk, Conflict, Unknown }
public sealed record InstanceModIssue(string Owner, ModProblem Kind, ModAssessment Assessment, string Evidence, string? ModId = null);
public sealed record InstanceModReport(int ActiveCount, InstanceModIssue[] Issues, string[] Notes)
{
    public ModAssessment Assessment => Issues.Any(x => x.Assessment == ModAssessment.Conflict) ? ModAssessment.Conflict :
        Issues.Any(x => x.Assessment == ModAssessment.Unknown) ? ModAssessment.Unknown :
        Issues.Length > 0 ? ModAssessment.Risk : ModAssessment.Compatible;
}

public static class InstanceModAnalysis
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    public static InstanceModReport Analyze(Instance instance, IReadOnlyList<JarMod> jars,
        IReadOnlyList<InstalledMod> platform, int? javaMajor = null, CancellationToken token = default)
    {
        var active = jars.Where(j => !j.Disabled).Select(j => j.ForLoader(instance.Loader)).ToArray();
        var files = active.ToLookup(x => x.Path, Ids);
        var publish = platform.Where(x => files.Contains(x.Path) && x.Version != null).ToArray();
        var byPath = publish.ToLookup(x => x.Path, Ids);
        var byProject = publish.ToLookup(x => x.Version!.ProjectId, Ids);
        var byVersion = publish.ToLookup(x => x.Version!.Id, Ids);
        var usable = active.Where(j => Ids.Equals(j.Loader, instance.Loader)).ToArray();
        var byId = usable.SelectMany(j => j.Ids.Where(id => !j.Provides.Any(a => Ids.Equals(a.Id,id))).Select(id => (Id: id, Version: j.Version, Owner: j))
            .Concat(j.Provides.Select(a => (a.Id, a.Version, Owner: j)))).ToLookup(x => x.Id, Ids);
        var edges = files.ToDictionary(g => g.Key, _ => new HashSet<string>(Ids), Ids);
        var issues = new List<InstanceModIssue>();
        var notes = new List<string>();
        var loaderId = instance.Loader.ToLowerInvariant() switch { "fabric" => "fabricloader", "quilt" => "quilt_loader", var x => x };
        var missingIdentity = active.Any(x => !byPath.Contains(x.Path));
        foreach (var duplicate in active.SelectMany(j => j.Ids.Select(id => (id, j.Path))).ToLookup(x => x.id, Ids))
        {
            if (duplicate.Count() <= 1) continue;
            var names = string.Join("、", duplicate.Select(d => Path.GetFileName(d.Path)));
            foreach (var item in duplicate) Add(item.Path, ModProblem.Duplicate, ModAssessment.Conflict,
                $"有效实例中 {duplicate.Key} 重复：{names}。", duplicate.Key);
        }
        foreach (var jar in active)
        {
            token.ThrowIfCancellationRequested();
            if (jar.Ids.Length == 0)
            {
                Add(jar.Path, ModProblem.Unknown, ModAssessment.Unknown, jar.Diagnostic ?? "没有可验证的 Mod ID。");
                continue;
            }
            if (!Ids.Equals(jar.Loader, instance.Loader))
                Add(jar.Path, ModProblem.Loader, ModAssessment.Conflict, $"JAR 声明 {jar.Loader}，实例为 {instance.Loader}。");
            var wire = byPath[jar.Path].FirstOrDefault()?.Version;
            if (wire != null && !ModInstallPlanner.Compatible(wire, instance))
                Add(jar.Path, ModProblem.Version, ModAssessment.Conflict, "Modrinth 版本未声明支持当前游戏及加载器。", "minecraft");
            if (jar.Partial || jar.Version.Length == 0 ||
                wire == null && !jar.Requirements.Any(r => r.Id == "minecraft" && !r.Optional && !r.Conflict))
                Add(jar.Path, ModProblem.Unknown, ModAssessment.Unknown, "游戏版本、模组版本或依赖字段未能完整验证。");
            foreach (var req in jar.Requirements)
            {
                var ignored = Ignored(req, jar.Loader);
                if (ignored == true) continue;
                var id = req.Id;
                if (ignored == null)
                {
                    Add(jar.Path, ModProblem.Unknown, ModAssessment.Unknown, $"无法验证 {id} 的条件豁免。", id);
                    continue;
                }
                var versions = Versions(id);
                var matches = versions.Select(v => ModCompatibility.MatchesForInstance(v, req, jar.Loader, instance)).ToArray();
                var range = string.Join(" / ", req.Ranges);
                if (matches.Contains(true))
                {
                    if (req.Conflict)
                        Add(jar.Path, ModProblem.DeclaredConflict, req.Advisory ? ModAssessment.Risk : ModAssessment.Conflict,
                            $"JAR 清单{(req.Advisory ? "不建议" : "禁止")}与 {id}（{range}）同时启用。", id);
                    else if (!req.Optional)
                    {
                        foreach (var provider in byId[id].Where(x => ModCompatibility.Matches(x.Version, req, jar.Loader) == true))
                            edges[jar.Path].Add(provider.Owner.Path);
                        if (versions.All(v => ModCompatibility.Matches(v, req, jar.Loader) != true))
                            notes.Add($"{Path.GetFileName(jar.Path)} · {id}（{range}）由 NeoForge 1.21.1 版本矩阵满足。");
                    }
                }
                else if (matches.Contains(null))
                    Add(jar.Path, ModProblem.Unknown, req.Advisory ? ModAssessment.Risk : ModAssessment.Unknown,
                        $"{id}（{range}）的版本无法验证。", id);
                else if (!req.Conflict && (versions.Length > 0 || !req.Optional))
                    Add(jar.Path, versions.Length == 0 ? ModProblem.Missing : ModProblem.Version,
                        req.Advisory ? ModAssessment.Risk : ModAssessment.Conflict,
                        versions.Length == 0 ? $"JAR 缺少必要前置 {id}（{range}）。" :
                        $"{id} 需要 {range}，当前为 {string.Join(" / ", versions)}。", id);
            }
            foreach (var dep in wire?.Dependencies ?? [])
            {
                if (dep.Type is not ("required" or "incompatible")) continue;
                var matches = (dep.VersionId.Length != 0 ? byVersion[dep.VersionId] : byProject[dep.ProjectId])
                    .Where(other => !Ids.Equals(other.Path, jar.Path)).ToArray();
                if (dep.Type == "incompatible")
                {
                    if (matches.Length != 0) Add(jar.Path, ModProblem.DeclaredConflict, ModAssessment.Conflict,
                        "Modrinth 声明冲突：" + string.Join("、", matches.Select(x => Path.GetFileName(x.Path))), dep.ToString());
                }
                else if (matches.Length == 0)
                {
                    var conflict = dep.ProjectId.Length > 0 && byProject.Contains(dep.ProjectId);
                    var uncertain = !conflict && (missingIdentity || (dep.ProjectId.Length == 0 && dep.VersionId.Length == 0));
                    Add(jar.Path, uncertain ? ModProblem.Unknown : conflict ? ModProblem.Version : ModProblem.Missing,
                        uncertain ? ModAssessment.Unknown : ModAssessment.Conflict, "Modrinth 必需前置未满足：" + dep, dep.ToString());
                }
                else foreach (var match in matches) edges[jar.Path].Add(match.Path);
            }
        }
        // The explicit DFS stack bounds call-stack use for large packs.
        var colors = new Dictionary<string, byte>(Ids);
        var seenCycles = new HashSet<string>(Ids);
        foreach (var start in edges.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (colors.ContainsKey(start)) continue;
            var stack = new List<(string Path, IEnumerator<string> Next)>();
            Enter(start);
            while (stack.Count != 0)
            {
                var (path, next) = stack[^1];
                if (!next.MoveNext())
                {
                    next.Dispose();
                    colors[path] = 2;
                    stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                var child = next.Current;
                if (!colors.TryGetValue(child, out var color)) Enter(child);
                else if (color == 1 && !Ids.Equals(path, child))
                {
                    var begin = stack.FindLastIndex(x => Ids.Equals(x.Path, child));
                    var cycle = stack.Skip(begin).Select(x => x.Path).ToArray();
                    var detail = string.Join(" → ", cycle.Append(child).Take(30).Select(Path.GetFileName));
                    foreach (var member in cycle.Where(seenCycles.Add))
                        Add(member, ModProblem.Cycle, ModAssessment.Conflict, "必需依赖形成循环：" + detail);
                }
            }
            void Enter(string path)
            {
                colors[path] = 1;
                stack.Add((path, edges[path].GetEnumerator()));
            }
        }
        return new(active.Length, issues.Distinct().ToArray(), notes.Distinct().ToArray());

        string[] Versions(string id) => id switch
        {
            "minecraft" => [instance.Version],
            "java" => [javaMajor?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""],
            _ when id == loaderId => [instance.LoaderVersion ?? ""],
            _ => byId[id].Select(x => x.Version).Distinct().ToArray()
        };

        bool? Ignored(JarRequirement req, string loader)
        {
            if (req.Unless == null) return false;
            var uncertain = false;
            foreach (var alt in req.Unless)
            {
                var bypass = Ignored(alt, loader);
                if (bypass == true) continue;
                foreach (var version in Versions(alt.Id))
                {
                    var match = ModCompatibility.MatchesForInstance(version, alt, loader, instance);
                    if (match == true && bypass == false) return true;
                    uncertain |= match != false;
                }
            }
            return uncertain ? null : false;
        }
        void Add(string owner, ModProblem kind, ModAssessment state, string evidence, string? id = null) =>
            issues.Add(new(owner, kind, state, evidence, id));
    }
}
