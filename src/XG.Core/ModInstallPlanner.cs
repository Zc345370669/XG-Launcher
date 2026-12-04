// SPDX-License-Identifier: MIT
using System.Security.Cryptography;

namespace XG.Core;

public sealed record InstalledMod(string Path, ProjectVersion? Version);
public sealed record ModInstallPlan(ProjectVersion[] Files, string[] Optional)
{
    public ProjectVersion[] Satisfied { get; init; } = [];
    public string[] Constraints { get; init; } = [];
}

/// <summary>
/// 解析兼容版本与依赖关系，生成安装计划并检查冲突，不直接写入模组目录。
/// </summary>
public sealed class ModInstallPlanner(Modrinth catalog)
{
    private readonly Dictionary<(string Project, string Game, string Loader), ProjectVersion[]> versionCache = [];
    private readonly Dictionary<string, ProjectVersion> exact = new(StringComparer.Ordinal);
    public static bool Compatible(ProjectVersion value, Instance instance) =>
        value.GameVersions.Contains(instance.Version, StringComparer.OrdinalIgnoreCase) &&
        value.Loaders.Contains(instance.Loader, StringComparer.OrdinalIgnoreCase);

    public async Task<InstalledMod[]> IdentifyAsync(IEnumerable<string> files, CancellationToken token)
    {
        var paths = new List<(string Path, string Hash)>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            {
                paths.Add((file, ""));
                continue;
            }
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            paths.Add((file, Convert.ToHexString(await SHA512.HashDataAsync(input, token)).ToLowerInvariant()));
        }
        var metadata = await catalog.VersionsForHashesAsync(paths.Where(x => x.Hash.Length > 0).Select(x => x.Hash).ToArray(), token);
        return paths.Select(x => new InstalledMod(x.Path, metadata.GetValueOrDefault(x.Hash))).ToArray();
    }

    /// <summary>
    /// 递归解析必要依赖并检查已有模组冲突，可选依赖作为提示返回。
    /// </summary>
    /// <param name="root">用户选择的项目。</param>
    /// <param name="chosen">用户选择且待检查的项目版本。</param>
    /// <param name="instance">用于游戏版本及加载器兼容检查的实例。</param>
    /// <param name="installed">已识别的本地模组文件与版本信息。</param>
    /// <param name="token">取消查询与依赖遍历的令牌。</param>
    /// <param name="excluded">重试时排除的 Modrinth 版本 ID。</param>
    /// <returns>按依赖解析顺序排列的文件计划及可选依赖提示。</returns>
    public async Task<ModInstallPlan> PlanAsync(Project root, ProjectVersion chosen, Instance instance,
        IReadOnlyList<InstalledMod> installed, CancellationToken token, IReadOnlySet<string>? excluded = null)
    {
        if (chosen.ProjectId.Length > 0 && chosen.ProjectId != root.Id)
            throw new ModCandidateRejected("版本返回了不同的 Modrinth 项目身份。");
        return await PlanManyAsync([chosen with { ProjectId = root.Id }], instance, installed, token, excluded);
    }

    public async Task<ModInstallPlan> PlanManyAsync(IReadOnlyList<ProjectVersion> roots, Instance instance,
        IReadOnlyList<InstalledMod> installed, CancellationToken token, IReadOnlySet<string>? excluded = null)
    {
        var selected = roots.ToDictionary(v => v.ProjectId, StringComparer.Ordinal);
        var active = installed.Where(x => !x.Path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)).ToArray();
        var edges = new Dictionary<string, List<string>>();
        var reason = "无法解析依赖组合。";
        var attempts = 0;
        if (roots.Any(v => !Allowed(v, v.ProjectId)) ||
            !await Resolve(roots.SelectMany(v => v.Dependencies.Where(d => d.Type == "required").Select(d => (v.ProjectId, d))).ToArray(), 0))
            throw new ModCandidateRejected(reason);
        var sequence = Order();
        var files = sequence.Where(v => !active.Any(x => x.Version?.Id == v.Id)).ToArray();
        var optional = sequence.SelectMany(v => v.Dependencies).Where(d => d.Type == "optional" && !active.Any(x => Matches(d, x)))
            .Select(d => d.ToString()).Distinct().ToArray();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in files)
        {
            Downloads.Validate(item.File);
            if (!item.File.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || !targets.Add(item.File.Name) ||
                installed.Any(x => FileName(x.Path).Equals(item.File.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("模组文件名冲突：" + item.File.Name);
        }
        return new(files, optional)
        {
            Satisfied = sequence.Except(files).ToArray(),
            Constraints = sequence.SelectMany(v => v.Dependencies.Where(d => d.Type == "required")
                .Select(d => $"{v.ProjectId} {v.Number} → {d}")).Distinct().ToArray()
        };

        bool Allowed(ProjectVersion candidate, string id)
        {
            if (id.Length > 0 && excluded?.Contains(candidate.Id) != true && (candidate.ProjectId.Length == 0 || candidate.ProjectId == id) &&
                Compatible(candidate, instance) && !installed.Any(i => i.Version?.ProjectId == id &&
                    (i.Version.Id != candidate.Id || !active.Contains(i)))) return true;
            reason = "与目标实例不兼容、依赖版本冲突或已有禁用文件：" + id + " " + candidate.Number;
            return false;
        }

        async Task<bool> Resolve((string Owner, ModDependency Dep)[] pending, int index)
        {
            token.ThrowIfCancellationRequested();
            if (++attempts > 2000 || pending.Length > 512 || selected.Count > 100)
                throw new InvalidOperationException("依赖组合超过安全搜索限制。");
            if (index == pending.Length)
            {
                var all = selected.Values.Select(v => new InstalledMod(v.File.Name, v)).Concat(active).ToArray();
                if (all.Any(v => v.Version?.Dependencies.Any(d => d.Type == "incompatible" &&
                    all.Any(other => other.Version?.Id != v.Version.Id && Matches(d, other))) == true))
                { reason = "检测到不兼容模组（Modrinth 声明）。"; return false; }
                try { _ = Order(); return true; }
                catch (InvalidOperationException e) { reason = e.Message; return false; }
            }
            var (owner, dep) = pending[index];
            var present = active.Where(i => Matches(dep, i) && i.Version is { } v && Compatible(v, instance))
                .Select(i => i.Version!).ToArray();
            var id = dep.ProjectId;
            ProjectVersion? pinned = null;
            if (dep.VersionId.Length != 0)
            {
                pinned = present.FirstOrDefault();
                if (pinned == null && !exact.TryGetValue(dep.VersionId, out pinned))
                    exact[dep.VersionId] = pinned = await catalog.VersionAsync(dep.VersionId, token);
                if (id.Length == 0) id = pinned.ProjectId;
            }
            if (id.Length == 0) { reason = "无法确认必要前置的项目身份：" + dep; return false; }
            if (!edges.TryGetValue(owner, out var children)) edges[owner] = children = [];
            children.Add(id);
            var success = false;
            try
            {
                if (selected.TryGetValue(id, out var current))
                {
                    if (pinned == null || current.Id == pinned.Id) return success = await Resolve(pending, index + 1);
                    reason = "依赖版本约束冲突：" + dep;
                    return false;
                }
                ProjectVersion[] candidates;
                if (pinned != null) candidates = [pinned];
                else if (present.Length > 0) candidates = present;
                else if (!versionCache.TryGetValue((id, instance.Version, instance.Loader), out candidates!))
                    versionCache[(id, instance.Version, instance.Loader)] = candidates = ModVersionPolicy.Candidates(
                        await catalog.VersionsAsync(new(id, "", "", "", "", null, 0, false), instance, token), instance).Take(64).ToArray();
                if (candidates.Length == 0) reason = "未找到兼容的必要前置：" + dep;
                foreach (var v in candidates)
                {
                    if (!Allowed(v, id) || v.Channel != ModChannel.Release && !present.Any(x => x.Id == v.Id))
                    { reason = "没有可自动安装的兼容正式版前置：" + id; continue; }
                    selected[id] = v;
                    if (await Resolve([.. pending, .. v.Dependencies.Where(d => d.Type == "required").Select(d => (id, d))], index + 1))
                        return success = true;
                    selected.Remove(id);
                }
                return false;
            }
            finally { if (!success) children.RemoveAt(children.Count - 1); }
        }

        List<ProjectVersion> Order()
        {
            var sequence = new List<ProjectVersion>();
            var path = new HashSet<string>();
            var seen = new HashSet<string>();
            foreach (var root in roots) Walk(root.ProjectId);
            return sequence;
            void Walk(string id)
            {
                if (seen.Contains(id)) return;
                if (!path.Add(id)) throw new InvalidOperationException("检测到循环依赖：" + id);
                foreach (var child in edges.GetValueOrDefault(id) ?? []) Walk(child);
                path.Remove(id);
                seen.Add(id);
                sequence.Add(selected[id]);
            }
        }
    }

    private static string FileName(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? name[..^9] : name;
    }

    private static bool Matches(ModDependency dependency, InstalledMod item)
    {
        if (dependency.VersionId.Length > 0) return item.Version?.Id == dependency.VersionId;
        if (dependency.ProjectId.Length > 0) return item.Version?.ProjectId == dependency.ProjectId;
        return false;
    }
}
