// SPDX-License-Identifier: MIT
using System.Net.Http.Json;
using System.Text.Json;

namespace XG.Core;

public sealed record Project(string Id, string Slug, string Name, string Description, string Author,
    string? Icon, long Downloads, bool Pack)
{
    public string[] GameVersions { get; init; } = [];
    public string[] Loaders { get; init; } = [];
    public string[] Categories { get; init; } = [];

    public string Url => "https://modrinth.com/" + (Pack ? "modpack/" : "mod/") + Uri.EscapeDataString(Slug);
}
public sealed record ModFile(string Name, Uri Url, long Size, string Sha512);
public sealed record ModDependency(string Type, string ProjectId, string VersionId, string FileName)
{
    public override string ToString() => string.Join(" / ", new[] { ProjectId, VersionId, FileName }.Where(s => s.Length > 0));
}

public sealed record ProjectVersion(string Id, string Number, ModFile File, string[] Required, string[] Incompatible)
{
    public ModChannel Channel { get; init; } = ModChannel.Release;
    public DateTimeOffset? Published { get; init; }
    public string[] GameVersions { get; init; } = [];
    public string[] Loaders { get; init; } = [];
    public string ProjectId { get; init; } = "";
    public ModDependency[] Dependencies { get; init; } = [];
}

public sealed record ProjectPage(Project[] Results, int? TotalHits);

/// <summary>
/// 调用Modrinth接口查询项目、版本、许可及文件哈希对应信息。
/// </summary>
public sealed class Modrinth(HttpClient http)
{
    private readonly object versionLock = new();
    private readonly Dictionary<string, (DateTimeOffset Time, Task<ProjectVersion[]> Fetch)> versionRequests = new();
    private readonly SemaphoreSlim versionGate = new(3);
    private readonly Dictionary<string, (DateTimeOffset Time, Task<string?> Fetch)> iconRequests = new();

    private const string Api = "https://api.modrinth.com/v2/";
    public async Task<Project[]> SearchAsync(string query, bool pack, string version, string loader, string category, string sort, CancellationToken cancellationToken = default) =>
        (await SearchPageAsync(query, pack, version, loader, category, sort, 0, 30, cancellationToken)).Results;

    /// <summary>
    /// 按现有查询、筛选与分页参数读取一页项目，不把返回条数推测为全部结果。
    /// </summary>
    public async Task<ProjectPage> SearchPageAsync(string query, bool pack, string version, string loader, string category,
        string sort, int offset, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        List<string[]> facets = [[pack ? "project_type:modpack" : "project_type:mod"]];
        if (version.Length > 0) facets.Add(["versions:" + version]);
        if (loader.Length > 0 && loader != "原版") facets.Add(["categories:" + loader.ToLowerInvariant()]);
        if (category.Length > 0) facets.Add(["categories:" + category]);
        var response = await http.GetFromJsonAsync<JsonElement>(Api + $"search?limit={limit}&offset={offset}&query=" +
            Uri.EscapeDataString(query) + "&index=" + Uri.EscapeDataString(sort) + "&facets=" +
            Uri.EscapeDataString(JsonSerializer.Serialize(facets)), cancellationToken);
        var hits = response.GetProperty("hits").EnumerateArray().Select(h => new Project(
            S(h,"project_id"), S(h,"slug"), S(h,"title"), S(h,"description"), S(h,"author"),
            S(h,"icon_url"), h.GetProperty("downloads").GetInt64(), pack)
        {
            GameVersions = Values(h, "versions"),
            Loaders = Values(h, "categories").Where(IsLoader).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Categories = Values(h, "display_categories").Concat(Values(h, "categories"))
                .Where(value => !IsLoader(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        }).ToArray();
        int? total = response.TryGetProperty("total_hits", out var count) && count.TryGetInt32(out var number) && number >= 0
            ? number : null;
        return new ProjectPage(hits, total);
    }

    public Task<string?> ProjectIconAsync(string id, CancellationToken cancellationToken)
    {
        Task<string?> request;
        lock (versionLock)
        {
            if (iconRequests.TryGetValue(id, out var cached) && DateTimeOffset.UtcNow - cached.Time <
                (cached.Fetch.IsFaulted || cached.Fetch.IsCanceled ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(30)))
                request = cached.Fetch;
            else
            {
                if (iconRequests.Count >= 128) iconRequests.Remove(iconRequests.Keys.First());
                request = FetchAsync();
                iconRequests[id] = (DateTimeOffset.UtcNow, request);
            }
        }
        return request.WaitAsync(cancellationToken);

        async Task<string?> FetchAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await versionGate.WaitAsync(timeout.Token);
            try
            {
                var data = await http.GetFromJsonAsync<JsonElement>(Api + "project/" + Uri.EscapeDataString(id), timeout.Token);
                return S(data, "icon_url");
            }
            finally { versionGate.Release(); }
        }
    }

    public async Task<string> LicenseAsync(Project project, CancellationToken cancellationToken = default)
    {
        var data = await http.GetFromJsonAsync<JsonElement>(Api + "project/" + Uri.EscapeDataString(project.Id), cancellationToken);
        return S(data.GetProperty("license"),"id");
    }

    public async Task<ProjectVersion[]> VersionsAsync(Project project, Instance? instance, CancellationToken cancellationToken = default)
    {
        var url = Api + "project/" + Uri.EscapeDataString(project.Id) + "/version?include_changelog=false";
        if (instance != null) url += "&game_versions=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { instance.Version }));
        if (instance != null && instance.Loader != "原版")
            url += "&loaders=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { instance.Loader.ToLowerInvariant() }));
        Task<ProjectVersion[]> request;
        lock (versionLock)
        {
            if (versionRequests.TryGetValue(url, out var cached) && !cached.Fetch.IsFaulted &&
                !cached.Fetch.IsCanceled && DateTimeOffset.UtcNow - cached.Time < TimeSpan.FromMinutes(2))
                request = cached.Fetch;
            else
            {
                if (versionRequests.Count >= 128 && !versionRequests.ContainsKey(url))
                    versionRequests.Remove(versionRequests.Keys.First());
                request = FetchAsync();
                versionRequests[url] = (DateTimeOffset.UtcNow, request);
            }
        }
        return await request.WaitAsync(cancellationToken);

        async Task<ProjectVersion[]> FetchAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await versionGate.WaitAsync(timeout.Token);
            try
            {
                var data = await http.GetFromJsonAsync<JsonElement>(url, timeout.Token);
                return data.EnumerateArray().Where(x => x.GetProperty("files").GetArrayLength() != 0)
                    .Select(x => ReadVersion(x, project.Id)).ToArray();
            }
            finally { versionGate.Release(); }
        }
    }

    public async Task<ProjectVersion> VersionAsync(string versionId, CancellationToken token)
    {
        var data = await http.GetFromJsonAsync<JsonElement>(Api + "version/" + Uri.EscapeDataString(versionId), token);
        return ReadVersion(data);
    }

    public async Task<IReadOnlyDictionary<string, ProjectVersion>> VersionsForHashesAsync(string[] sha512, CancellationToken token)
    {
        var result = new Dictionary<string, ProjectVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in sha512.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(100))
        {
            using var response = await http.PostAsJsonAsync(Api + "version_files",
                new { hashes = batch, algorithm = "sha512" }, token);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            foreach (var entry in data.EnumerateObject())
            {
                if (!batch.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) continue;
                var file = entry.Value.GetProperty("files").EnumerateArray().FirstOrDefault(x =>
                    S(x.GetProperty("hashes"), "sha512").Equals(entry.Name, StringComparison.OrdinalIgnoreCase));
                if (file.ValueKind == JsonValueKind.Object) result[entry.Name] = ReadVersion(entry.Value, matched: file);
            }
        }
        return result;
    }

    private static ProjectVersion ReadVersion(JsonElement value, string fallbackProject = "", JsonElement matched = default)
    {
        var files = value.GetProperty("files").EnumerateArray().ToArray();
        if (files.Length == 0) throw new InvalidDataException("版本不包含可用文件。");
        var file = matched.ValueKind == JsonValueKind.Object ? matched : files.FirstOrDefault(f => f.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.True, files[0]);
        var dependencies = value.TryGetProperty("dependencies", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(d => new ModDependency(S(d,"dependency_type"), S(d,"project_id"), S(d,"version_id"), S(d,"file_name"))).ToArray()
            : [];
        return new ProjectVersion(S(value, "id"), S(value, "version_number"),
            new ModFile(S(file,"filename"), new Uri(S(file,"url")), file.GetProperty("size").GetInt64(), S(file.GetProperty("hashes"),"sha512")),
            dependencies.Where(d => d.Type == "required").Select(d => d.ToString()).ToArray(),
            dependencies.Where(d => d.Type == "incompatible").Select(d => d.ToString()).ToArray())
        {
            Channel = S(value, "version_type") switch
            { "release" => ModChannel.Release, "beta" => ModChannel.Beta, "alpha" => ModChannel.Alpha, _ => ModChannel.Unknown },
            Published = DateTimeOffset.TryParse(S(value, "date_published"), out var published) ? published : null,
            ProjectId = S(value, "project_id") is { Length: > 0 } pid ? pid : fallbackProject,
            GameVersions = Values(value, "game_versions"), Loaders = Values(value, "loaders"), Dependencies = dependencies
        };
    }

    private static bool IsLoader(string value) => value is "fabric" or "forge" or "neoforge" or "quilt" or "liteloader" or "rift"
        or "minecraft" or "babric" or "bta-babric" or "bukkit" or "bungeecord" or "datapack" or "folia" or "geyser"
        or "java-agent" or "legacy-fabric" or "modloader" or "nilloader" or "ornithe" or "paper" or "purpur"
        or "spigot" or "sponge" or "velocity" or "waterfall" or "canvas" or "iris" or "optifine" or "vanilla";

    private static string[] Values(JsonElement value, string key) =>
        value.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray() : [];

    private static string S(JsonElement value, string key) => value.TryGetProperty(key, out var property)
        && property.ValueKind == JsonValueKind.String ? property.GetString()! : "";
}
