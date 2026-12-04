// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace XG.Core;

public sealed record JarRequirement(string Id, string[] Ranges, bool Conflict = false, JarRequirement[]? Unless = null, bool Optional = false, bool Advisory = false);
public sealed record JarAlias(string Id, string Version);
public sealed record JarMod(string Path, string Hash, string Loader, string[] Ids, string Name,
    string Version, string Authors, string? Icon, JarRequirement[] Requirements, bool Partial)
{
    public string? Diagnostic { get; init; }
    public JarAlias[] Provides { get; init; } = [];
    public JarMod[] AlternateManifests { get; init; } = [];
    public JarMod ForLoader(string loader) => Loader.Equals(loader, StringComparison.OrdinalIgnoreCase) ? this :
        AlternateManifests.FirstOrDefault(m => m.Loader.Equals(loader, StringComparison.OrdinalIgnoreCase)) ?? this;
    public bool Disabled => Path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
}

public sealed class ModInventory
{
    private const int EntryLimit = 256 * 1024;
    private const long FileLimit = 512L * 1024 * 1024;
    private readonly SemaphoreSlim readGate = new(1);
    private readonly Dictionary<string, (long Size, DateTime Write, DateTime Created, JarMod Mod)> cache =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public async Task<JarMod[]> ScanAsync(string[] paths, CancellationToken token, string? loader = null, bool force = false)
    {
        await readGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var mods = new List<JarMod>(paths.Length);
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    var mod = ReadCached(path, token, force);
                    mods.Add(loader == null ? mod : mod.ForLoader(loader));
                }
                return mods.ToArray();
            }, token).ConfigureAwait(false);
        }
        finally { readGate.Release(); }
    }

    private JarMod ReadCached(string path, CancellationToken token, bool force)
    {
        var blank = new JarMod(path, "", "", [], "", "", "", null, [], true);
        try
        {
            var file = new FileInfo(path);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return blank with { Diagnostic = "文件是链接。" };
            if (file.Length is < 1 or > FileLimit) return blank with { Diagnostic = "空文件或超过扫描上限。" };
            var size = file.Length;
            var write = file.LastWriteTimeUtc;
            var created = file.CreationTimeUtc;
            if (!force && cache.TryGetValue(path, out var prior) && prior.Size == size && prior.Write == write && prior.Created == created) return prior.Mod;
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexStringLower(SHA512.HashDataAsync(stream, token).GetAwaiter().GetResult());
            stream.Position = 0;
            var mod = blank with { Hash = hash };
            try
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                var seed = mod;
                var budget = new NestedBudget();
                mod = ReadManifest(seed, zip, budget);
                if (zip.Entries.Count <= 50_000)
                {
                    var alternatives = new List<JarMod>();
                    foreach (var loader in Manifests.Where(pair => pair.Loader != mod.Loader && zip.GetEntry(pair.Name) != null)
                        .Select(pair => pair.Loader).Distinct())
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var alternative = ReadManifest(seed, zip, budget, selectedLoader: loader);
                            if (alternative is { Ids.Length: > 0, Diagnostic: null }) alternatives.Add(alternative);
                        }
                        catch (Exception error) when (error is JsonException or InvalidDataException or IOException) { }
                    }
                    if (alternatives.Count > 0) mod = mod with { AlternateManifests = alternatives.ToArray() };
                }
            }
            catch (JsonException error) { mod = mod with { Diagnostic = $"JSON 清单无效（行 {error.LineNumber + 1}）。" }; }
            catch (InvalidDataException error) { mod = mod with { Diagnostic = "ZIP/JAR 内容无效：" + error.Message }; }
            catch (IOException) { mod = mod with { Diagnostic = "读取 ZIP/JAR 内容失败。" }; }
            if (cache.Count >= 768 && !cache.ContainsKey(path)) cache.Remove(cache.Keys.First());
            file.Refresh();
            if (file.Length != size || file.LastWriteTimeUtc != write || file.CreationTimeUtc != created)
                return blank with { Diagnostic = "文件在扫描期间发生变化。" };
            cache[path] = (size, write, created, mod);
            return mod;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { return blank with { Diagnostic = "无法打开文件，或文件在扫描期间发生变化。" }; }
    }

    public async Task<byte[]?> ReadIconAsync(JarMod mod, CancellationToken token)
    {
        var name = mod.Icon;
        if (string.IsNullOrEmpty(name) || name.Contains('\\') ||
            name.Split('/').Any(p => p is "" or "." or ".." || p.Contains(':'))) return null;
        await readGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                try
                {
                    var file = new FileInfo(mod.Path);
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is < 1 or > FileLimit) return null;
                    using var zip = ZipFile.OpenRead(mod.Path);
                    return zip.GetEntry(name) is { } entry ? EntryBytes(entry) : null;
                }
                catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
                { return null; }
            }, token).ConfigureAwait(false);
        }
        finally { readGate.Release(); }
    }

    private static JsonDocument ReadJson(byte[] data) =>
        JsonDocument.Parse(data.AsMemory(data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0));

    private static byte[] EntryBytes(ZipArchiveEntry entry)
    {
        if (entry.Length is < 1 or > EntryLimit) throw new InvalidDataException("清单或图标超过大小限制。");
        var bytes = new byte[(int)entry.Length];
        using var data = entry.Open();
        data.ReadExactly(bytes);
        if (data.ReadByte() != -1) throw new InvalidDataException("JAR 条目长度无效。");
        return bytes;
    }

    private sealed class NestedBudget
    {
        internal int Count = 80;
        internal long Bytes = 40L * 1024 * 1024;
    }

    private const string MissingManifest = "JAR 中没有有效的 Forge、NeoForge、Fabric 或 Quilt 清单。";

    private static readonly (string Name, string Loader)[] Manifests =
        [("quilt.mod.json", "Quilt"), ("fabric.mod.json", "Fabric"),
         ("META-INF/neoforge.mods.toml", "NeoForge"), ("META-INF/mods.toml", "Forge"), ("mcmod.info", "Forge")];

    private static JarMod ReadManifest(JarMod blank, ZipArchive zip, NestedBudget budget, int depth = 0, string? selectedLoader = null)
    {
        if (zip.Entries.Count > 50_000) return blank with { Diagnostic = "JAR 条目数量超过扫描上限。" };
        var entries = zip.Entries.ToLookup(e => e.FullName, StringComparer.Ordinal);
        var main = blank;
        var declared = new List<string>();
        foreach (var (name, loader) in Manifests)
        {
            if (selectedLoader != null && selectedLoader != loader) continue;
            var matches = entries[name].Take(2).ToArray();
            if (matches.Length == 0) continue;
            if (matches.Length != 1) return blank with { Diagnostic = "JAR 内有重复清单：" + name };
            var bytes = EntryBytes(matches[0]);
            if (name.EndsWith(".toml", StringComparison.Ordinal))
            {
                var manifest = entries["META-INF/MANIFEST.MF"].Take(2).ToArray();
                main = Toml(blank, loader, System.Text.Encoding.UTF8.GetString(bytes), manifest.Length == 1 ? manifest[0] : null);
                break;
            }
            using var json = ReadJson(bytes);
            if (name == "mcmod.info")
            {
                var list = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement : Field(json.RootElement, "modList");
                var mods = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
                var first = mods.FirstOrDefault();
                main = blank with { Loader = loader, Ids = mods.Select(m => Text(m, "modid")).Where(IsId).ToArray(),
                    Name = Text(first, "name"), Version = Text(first, "version"), Authors = string.Join(", ", Values(Field(first,"authorList"))),
                    Icon = Text(first, "logoFile") };
            }
            else
            {
                main = JsonManifest(blank, loader, json.RootElement);
                var embedded = Field(loader == "Quilt" ? Field(json.RootElement, "quilt_loader") : json.RootElement, "jars");
                if (embedded.ValueKind == JsonValueKind.Array)
                    declared.AddRange(embedded.EnumerateArray().Select(i => loader == "Quilt" && i.ValueKind == JsonValueKind.String
                        ? i.GetString()! : Text(i,"file")));
            }
            break;
        }
        if (main.Diagnostic != null) return main;
        var indexes = entries["META-INF/jarjar/metadata.json"].Take(2).ToArray();
        if (indexes.Length > 1) return blank with { Diagnostic = "嵌套模组索引重复。" };
        if (indexes.Length == 1)
        {
            using var json = ReadJson(EntryBytes(indexes[0]));
            var embedded = Field(json.RootElement, "jars");
            if (embedded.ValueKind != JsonValueKind.Array) return blank with { Diagnostic = "嵌套模组索引无效。" };
            declared.AddRange(embedded.EnumerateArray().Select(i => Text(i, "path")));
        }
        if (declared.Count == 0) return main.Ids.Length > 0 ? main :
            blank with { Diagnostic = main.Loader.Length == 0 ? MissingManifest : "清单没有有效 Mod ID。" };
        if (depth >= 2) return Limited();
        var nested = new List<JarMod>();
        var partial = main.Partial && main.Ids.Length > 0;
        foreach (var path in declared.Distinct(StringComparer.Ordinal))
        {
            if (path.Contains('\\') || path.Split('/').Any(x => x is "" or "." or ".." || x.Contains(':')) ||
                !path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                return blank with { Diagnostic = "嵌套模组索引路径无效。" };
            var match = entries[path].Take(2).ToArray();
            if (match.Length != 1) return blank with { Diagnostic = "嵌套档案缺失或重复：" + path };
            var entry = match[0];
            if (--budget.Count < 0 || entry.Length is < 1 or > (12 * 1024 * 1024) || (budget.Bytes -= entry.Length) < 0) return Limited();
            var data = new byte[(int)entry.Length];
            using var stream = entry.Open();
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) return blank with { Diagnostic = "嵌套档案长度无效。" };
            using var archive = new ZipArchive(new MemoryStream(data, writable: false), ZipArchiveMode.Read);
            var family = Manifests.Any(pair => pair.Loader == main.Loader && archive.GetEntry(pair.Name) != null) ? main.Loader : null;
            var parsed = ReadManifest(blank, archive, budget, depth + 1, family);
            if (parsed.Ids.Length > 0) nested.Add(parsed);
            else if (parsed.Diagnostic != MissingManifest) partial = true;
        }
        if (nested.Count == 0) return main.Ids.Length > 0 ? main with { Partial = partial } :
            blank with { Diagnostic = "嵌套 JAR 中没有可验证的模组清单。" };
        if (main.Ids.Length == 0)
        {
            main = nested[0] with { Icon = null };
            nested.RemoveAt(0);
            partial |= nested.Count != 0;
        }
        var aliases = main.Provides.Concat(nested.SelectMany(x => x.Ids.Select(id => new JarAlias(id,x.Version)).Concat(x.Provides)))
            .Distinct().ToArray();
        return main with { Provides = aliases, Requirements = main.Requirements.Concat(nested.SelectMany(x => x.Requirements)).ToArray(),
            Partial = main.Partial || partial || nested.Any(x => x.Partial || x.Loader != main.Loader) ||
                aliases.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1) };

        JarMod Limited() => main with { Partial = true, Diagnostic = main.Ids.Length == 0 ? "嵌套 JAR 超过扫描限额。" : null };
    }

    private static JarMod JsonManifest(JarMod blank, string loader, JsonElement root)
    {
        var quilt = loader == "Quilt";
        var data = quilt ? Field(root, "quilt_loader") : root;
        var details = quilt ? Field(data, "metadata") : data;
        var requirements = new List<JarRequirement>();
        var partial = false;
        foreach (var (name, conflict) in new[] { ("depends", false), ("breaks", true), ("conflicts", true), ("recommends", false) })
        {
            var section = Field(data, name);
            if (!quilt && section.ValueKind == JsonValueKind.Object)
            {
                foreach (var dep in section.EnumerateObject())
                {
                    var ranges = Values(dep.Value);
                    if (ranges.Length == 0) partial = true;
                    else requirements.Add(new(dep.Name, ranges, conflict, Optional: name is "conflicts" or "recommends", Advisory: name is "conflicts" or "recommends"));
                }
            }
            else if (quilt && section.ValueKind == JsonValueKind.Array)
            {
                foreach (var dep in section.EnumerateArray())
                {
                    var predicate = QuiltDependency(dep, conflict, 0);
                    if (predicate == null) partial = true;
                    else requirements.Add(predicate);
                }
            }
            else partial |= section.ValueKind != JsonValueKind.Undefined;
        }
        var icon = Field(details, "icon");
        if (icon.ValueKind == JsonValueKind.Object)
            icon = icon.EnumerateObject().OrderBy(p => int.TryParse(p.Name, out var n) ? Math.Abs(64L - n) : long.MaxValue)
                .Select(p => p.Value).FirstOrDefault();
        var authors = quilt && Field(details, "contributors") is { ValueKind: JsonValueKind.Object } contributors
            ? contributors.EnumerateObject().Select(x => x.Name) : Values(Field(details, "authors"));
        var idValue = Text(data, "id");
        var version = Text(data, "version");
        var aliases = Field(data, "provides");
        JarAlias[] provides = aliases.ValueKind == JsonValueKind.Array ? aliases.EnumerateArray()
            .Select(i => new JarAlias(i.ValueKind == JsonValueKind.String ? i.GetString()! : Text(i,"id"),
                Text(i,"version") is { Length: > 0 } v ? v : version)).Where(i => IsId(i.Id) && i.Id != idValue).Distinct().ToArray() : [];
        return blank with { Loader = loader, Ids = IsId(idValue) ? [idValue] : [], Name = Text(details, "name"),
            Version = Text(data, "version"), Authors = string.Join(", ", authors), Icon = icon.ValueKind == JsonValueKind.String ? icon.GetString() : null,
            Requirements = requirements.ToArray(), Provides = provides, Partial = partial || Text(data, "environment") == "server" };
    }

    private static JarRequirement? QuiltDependency(JsonElement dep, bool conflict, int depth)
    {
        if (depth > 8 || dep.ValueKind is not (JsonValueKind.String or JsonValueKind.Object)) return null;
        var id = dep.ValueKind == JsonValueKind.String ? dep.GetString()! : Text(dep, "id");
        if (!IsId(id) || Field(dep, "environment").ValueKind != JsonValueKind.Undefined) return null;
        var versions = Field(dep, "versions");
        var ranges = versions.ValueKind == JsonValueKind.Undefined ? ["*"] : QuiltRanges(versions, 0);
        if (ranges.Length == 0) return null;
        var condition = Field(dep, "unless");
        JarRequirement[]? unless = null;
        if (condition.ValueKind != JsonValueKind.Undefined)
        {
            IEnumerable<JsonElement> alternatives = condition.ValueKind == JsonValueKind.Array ? condition.EnumerateArray() : [condition];
            var parsed = alternatives.Take(65).Select(item => QuiltDependency(item, false, depth + 1)).ToArray();
            if (parsed.Length is 0 or > 64 || parsed.Any(item => item == null)) return null;
            unless = parsed.Select(item => item!).ToArray();
        }
        return new(id, ranges, conflict, unless, Field(dep, "optional").ValueKind == JsonValueKind.True);
    }

    private static string[] QuiltRanges(JsonElement value, int depth)
    {
        if (depth > 8) return [];
        if (value.ValueKind == JsonValueKind.String) return [value.GetString()!];
        if (value.ValueKind == JsonValueKind.Array)
        {
            var terms = value.EnumerateArray().Take(65).ToArray();
            return terms.Length <= 64 && terms.All(x => x.ValueKind == JsonValueKind.String)
                ? terms.Select(x => x.GetString()!).ToArray() : [];
        }
        if (value.ValueKind != JsonValueKind.Object) return [];
        var op = value.EnumerateObject().Take(2).ToArray();
        if (op.Length != 1 || op[0].Name is not ("any" or "all") || op[0].Value.ValueKind != JsonValueKind.Array) return [];
        var groups = op[0].Value.EnumerateArray().Take(65).Select(term => QuiltRanges(term, depth + 1)).ToArray();
        if (groups.Length is 0 or > 64 || groups.Any(group => group.Length == 0)) return [];
        if (op[0].Name == "any")
        {
            var options = groups.SelectMany(g => g).Take(65).ToArray();
            return options.Length <= 64 ? options : [];
        }
        string[] conjunctions = [""];
        foreach (var group in groups)
        {
            conjunctions = conjunctions.SelectMany(left => group.Select(right => (left + " " + right).Trim())).Take(65).ToArray();
            if (conjunctions.Length > 64) return [];
        }
        return conjunctions;
    }

    private static JarMod Toml(JarMod blank, string loader, string text, ZipArchiveEntry? manifest)
    {
        var tables = new List<(string Name, Dictionary<string, string> Values)> { ("", new()) };
        var partial = false;
        string? multiline = null;
        string? multilineKey = null;
        var contents = new System.Text.StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (multiline != null)
            {
                var end = raw.IndexOf(multiline, StringComparison.Ordinal);
                if (end < 0) { contents.AppendLine(raw.TrimEnd('\r')); continue; }
                contents.Append(raw.AsSpan(0,end));
                Store(multilineKey!, contents.ToString(), multiline[0]);
                multiline = multilineKey = null;
                continue;
            }
            line = StripComment(line).TrimEnd();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                var array = line.StartsWith("[[", StringComparison.Ordinal);
                if (!line.EndsWith(array ? "]]" : "]", StringComparison.Ordinal))
                    return blank with { Diagnostic = "TOML 表头括号不匹配。" };
                var table = array ? line[2..^2] : line[1..^1];
                tables.Add((string.Join(".", table.Split('.').Select(x => x.Trim().Trim('"','\''))), new()));
                continue;
            }
            var equals = line.IndexOf('=');
            if (equals < 1) continue;
            var key = line[..equals].Trim().Trim('"','\'');
            var value = line[(equals+1)..].Trim();
            if (value is "true" or "false") { tables[^1].Values[key] = value; continue; }
            if (value.Length < 2 || value[0] is not ('"' or '\'')) continue;
            var quote = value[0];
            if (value.Length >= 3 && value[1] == quote && value[2] == quote)
            {
                var delimiter = value[..3];
                var end = value.IndexOf(delimiter,3,StringComparison.Ordinal);
                if (end >= 3) Store(key,value[3..end],quote);
                else { multiline = delimiter; multilineKey = key; contents.Clear(); if (value.Length > 3) contents.AppendLine(value[3..]); }
            }
            else if (value[^1] == quote) Store(key, value[1..^1], quote);
            else if (tables[^1].Name.StartsWith("dependencies.", StringComparison.Ordinal)) partial = true;
        }
        void Store(string key, string value, char quote)
        {
            if (tables[^1].Values.ContainsKey(key)) partial = true;
            try
            {
                if (quote == '"' && value.Contains('\\') && !value.Contains('\n'))
                    value = JsonSerializer.Deserialize<string>("\"" + value + "\"") ?? "";
                tables[^1].Values[key] = value;
            }
            catch (JsonException)
            {
                if (key is "modId" or "version" or "versionRange" or "type" or "side") partial = true;
            }
        }
        if (multiline != null) return blank with { Diagnostic = "TOML 多行字符串未闭合。" };
        var mods = tables.Where(t => t.Name == "mods").Select(t => t.Values).ToArray();
        var first = mods.FirstOrDefault() ?? new();
        var requirements = new List<JarRequirement>();
        foreach (var (_, fields) in tables.Where(t => t.Name.StartsWith("dependencies.", StringComparison.Ordinal)))
        {
            var id = fields.GetValueOrDefault("modId", "");
            var type = fields.GetValueOrDefault("type", fields.GetValueOrDefault("mandatory") switch { "true" => "required", "false" => "optional", _ => loader == "NeoForge" ? "required" : "" });
            if (type is not ("required" or "incompatible" or "optional" or "discouraged") || fields.GetValueOrDefault("side") == "SERVER") continue;
            if (!IsId(id)) { partial = true; continue; }
            requirements.Add(new(id, [fields.GetValueOrDefault("versionRange", "*")], type is "incompatible" or "discouraged", Optional: type is "optional" or "discouraged", Advisory: type == "discouraged"));
        }
        var implementation = "";
        if (manifest != null && mods.Any(m => m.GetValueOrDefault("version") == "$"+"{file.jarVersion}"))
        {
            var lines = System.Text.Encoding.UTF8.GetString(EntryBytes(manifest)).Split('\n');
            const string field = "Implementation-Version: ";
            for (var i=0; i<lines.Length && lines[i].TrimEnd('\r').Length>0; i++)
            {
                if (!lines[i].StartsWith(field, StringComparison.OrdinalIgnoreCase)) continue;
                implementation = lines[i][field.Length..].TrimEnd('\r');
                while (i+1<lines.Length && lines[i+1].StartsWith(' ')) implementation += lines[++i][1..].TrimEnd('\r');
                if (implementation.Length > 128) implementation = "";
                break;
            }
        }
        string Version(Dictionary<string,string> m)
        {
            var v = m.GetValueOrDefault("version", "");
            return v == "$"+"{file.jarVersion}" ? implementation : v.Contains('$') ? "" : v;
        }
        var version = Version(first);
        var ids = mods.Select(m => new JarAlias(m.GetValueOrDefault("modId",""),Version(m))).Where(m => IsId(m.Id)).ToArray();
        return blank with { Loader = requirements.Any(r => r.Id == "neoforge") ? "NeoForge" : loader,
            Ids = ids.Select(m => m.Id).Distinct().ToArray(), Provides = ids.Skip(1).ToArray(),
            Name = first.GetValueOrDefault("displayName", ""), Version = version.Contains('$') ? "" : version,
            Authors = first.GetValueOrDefault("authors", ""), Icon = first.GetValueOrDefault("logoFile"),
            Requirements = requirements.ToArray(), Partial = partial || ids.Length != mods.Length || ids.Any(m => m.Version.Length == 0) ||
                ids.DistinctBy(m => m.Id).Count() != ids.Length };
    }

    private static string StripComment(string line)
    {
        char quote = '\0';
        for (var i=0; i<line.Length; i++)
        {
            var c = line[i];
            if (quote == '"' && c == '\\') { i++; continue; }
            if (c == quote) quote = '\0';
            else if (quote == '\0' && c is '\'' or '"') quote = c;
            else if (quote == '\0' && c == '#') return line[..i];
        }
        return line;
    }

    private static bool IsId(string id) => id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static string Text(JsonElement e, string name) => Field(e, name) is { ValueKind: JsonValueKind.String } val ? val.GetString()! : "";
    private static string[] Values(JsonElement val) => val.ValueKind switch
    {
        JsonValueKind.String => [val.GetString()!],
        JsonValueKind.Array => val.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : Text(v, "name"))
            .Where(v => v.Length != 0).ToArray(),
        _ => []
    };

}
