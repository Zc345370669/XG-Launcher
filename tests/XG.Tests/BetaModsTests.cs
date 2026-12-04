// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using XG.Core;

internal static class BetaModsTests
{
    internal static async Task RunAsync(string root)
    {
        var work = Path.Combine(root, "beta-mods");
        var source = Path.Combine(work, "source");
        var mods = Path.Combine(work, "mods");
        Directory.CreateDirectory(Path.Combine(source, "nested"));
        var mod = Path.Combine(source, "nested", "renamed.jar");
        var lib = Path.Combine(source, "lib.jar");
        Write(mod, "fabric.mod.json", """{"name":"Fixture","id":"fixture","version":"1.0.0","authors":["Demo"],"icon":"test/icon.png","depends":{"minecraft":"1.21.x","fabricloader":">=0.16.0","lib":">=1.0 <2.0"}}""");
        Write(lib, "fabric.mod.json", """{"id":"lib","version":"1.2.0+mc1.21.1","depends":{"minecraft":"1.21.x"}}""");
        var inputs = ModImport.Find([source, mod], default);
        Check(inputs.Length == 2, "folder and file input was not deduplicated");
        var inventory = new ModInventory();
        var parsed = await inventory.ScanAsync(inputs, default);
        var main = parsed.Single(x => x.Ids.Contains("fixture"));
        var dependency = parsed.Single(x => x.Ids.Contains("lib"));
        Check(main is { Loader: "Fabric", Name: "Fixture", Version: "1.0.0", Authors: "Demo" }, "manifest identity missing");
        Check((await inventory.ReadIconAsync(main, default))?.Length == 4 &&
            await inventory.ReadIconAsync(main with { Icon = "../test/icon.png" }, default) == null, "unsafe image path or image bounds");
        var instance = new Instance(Guid.NewGuid(), "Fixture", "1.21.1", "Fabric", LoaderVersion: "0.16.4");
        Check(ModCompatibility.Check(main, instance, [dependency]).Length == 0, "matching version range was rejected");
        Check(ModCompatibility.Check(main, instance, []).Any(c => c.Kind == ModProblem.Missing), "missing requirement was missed");
        Check(ModCompatibility.Check(main, instance with { Version = "1.20.1" }, [dependency]).Any(c => c.Kind == ModProblem.Version),
            "wrong Minecraft version accepted");
        Check(ModCompatibility.Check(main, instance with { Loader = "Forge" }, [dependency]).Any(c => c.Kind == ModProblem.Loader),
            "wrong loader accepted");
        Check(ModCompatibility.Check(main, instance, [dependency, main with { Path = "copy.jar.disabled" }])
            .Any(c => c.Kind == ModProblem.Duplicate), "renamed or disabled duplicate missed");
        Check(ModCompatibility.Check(main, instance, [dependency with { Requirements = [new("fixture", ["*"], true)] }])
            .Any(c => c.Kind == ModProblem.DeclaredConflict), "reverse conflict missed");
        Check(ModCompatibility.Check(dependency with { Path = "stage.part", Version = "2.0" }, instance, parsed, dependency)
            .Any(c => c.Kind == ModProblem.Version), "update ignored a dependent's upper bound");
        var updatePath = await ModImport.InstallAsync(main, mods, () => { }, default);
        Check(File.Exists(updatePath) && !Directory.GetFiles(mods, "*.part").Any(), "staged copy did not commit");
        try { await ModImport.InstallAsync(main, mods, () => { }, default); throw new Exception("duplicate file was replaced"); }
        catch (IOException) { }

        var cases = new[]
        {
            ("Forge","META-INF/mods.toml","[[mods]]\nmodId=\"demo\"\nversion=\"1.0\""),
            ("NeoForge","META-INF/neoforge.mods.toml","[[mods]]\nmodId=\"demo\"\nversion=\"1.0\"\n[[dependencies.demo]]\nmodId=\"minecraft\"\ntype=\"required\"\nversionRange=\"[1.21,1.22)\""),
            ("Quilt","quilt.mod.json","{\"quilt_loader\":{\"id\":\"demo\",\"version\":\"1.0\"}}")
        };
        foreach (var (loader, path, text) in cases)
        {
            var file = Path.Combine(work, loader + ".jar");
            Write(file, path, text);
            var jar = (await inventory.ScanAsync([file], default)).Single();
            Check(jar.Loader == loader && jar.Ids.Single() == "demo", "loader metadata was not recognized");
        }
        File.WriteAllText(lib, "corrupt archive");
        Check((await inventory.ScanAsync([lib], default)).Single().Ids.Length == 0, "modified corrupt file used stale metadata");

        var artifact = File.ReadAllBytes(mod);
        using var http = new HttpClient(new Fixture(artifact));
        var planner = new ModInstallPlanner(new(http));
        var project = new Project("root", "root", "Root", "", "", null, 0, false);
        var chosen = Version("root", "root-1", new("required","library","",""), new("required","middle","",""));
        var plan = await planner.PlanAsync(project, chosen, instance, [], default);
        Check(plan.Files.Select(x => x.Id).SequenceEqual(["library-1", "middle-1", "root-1"]), "dependency backtracking did not satisfy transitive pin");
        await Blocks(chosen with { Dependencies = [new("required", "cycle", "", "")] }, "循环");
        await Blocks(chosen with { Dependencies = [new("required", "missing", "", "")] }, "未找到");
        await Blocks(chosen, "冲突", [new InstalledMod("old.jar", Version("library", "library-2"))]);

        var separate = Path.Combine(work, "second-instance");
        Directory.CreateDirectory(separate);
        Check((await inventory.ScanAsync(Directory.GetFiles(separate), default)).Length == 0, "inventory leaks between instances");
        var downloads = new Downloads(http, work);
        var queued = downloads.Enqueue(new("fixture.jar", new("https://cdn.modrinth.com/fixture.jar"), artifact.Length,
            Convert.ToHexStringLower(SHA512.HashData(artifact))), separate);
        var blocked = await downloads.RunAsync(queued.Id, () => { }, (_,_) => { }, () => true,
            (_,_) => throw new InvalidDataException("blocked by fixture validation"));
        Check(!blocked && !File.Exists(queued.Target), "validation callback did not prevent commit");
        var retried = await downloads.RunAsync(queued.Id, () => { }, (_,_) => { }, () => true,
            async (stage, token) => Check((await inventory.ScanAsync([stage], token)).Single().Ids.Contains("fixture"), "retry staged an invalid JAR"));
        Check(retried && File.Exists(queued.Target), "validated retry did not commit");
        Console.WriteLine("PASS beta real ZIP fixtures: bounded import, cached metadata, four loaders, icon path safety, renamed/disabled duplicates, required/declared conflicts, reverse update checks, dependency backtracking/cycle/missing/conflict, per-instance isolation, staged download rejection and retry");

        async Task Blocks(ProjectVersion v, string cause, InstalledMod[]? local = null)
        {
            try { await planner.PlanAsync(project, v, instance, local ?? [], default); }
            catch (InvalidOperationException e) when (e.Message.Contains(cause)) { return; }
            throw new Exception("Expected dependency block: " + cause);
        }
    }

    private static void Write(string path, string name, string contents)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var file = new StreamWriter(zip.CreateEntry(name).Open())) file.Write(contents);
        using var icon = zip.CreateEntry("test/icon.png").Open();
        icon.Write([5,6,7,8]);
    }

    private static ProjectVersion Version(string id, string version, params ModDependency[] deps) =>
        new(version, version, new(version + ".jar", new("https://cdn.modrinth.com/" + version + ".jar"), 1, new string('a',128)), [], [])
        { ProjectId = id, GameVersions = ["1.21.1"], Loaders = ["fabric"], Dependencies = deps };

    private static void Check(bool ok, string problem) { if (!ok) throw new Exception(problem); }

    private sealed class Fixture(byte[] artifact) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "cdn.modrinth.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(artifact), RequestMessage = request });
            static object Wire(ProjectVersion v) => new
            {
                project_id = v.ProjectId, id = v.Id, version_type = "release", version_number = v.Number, game_versions = v.GameVersions, loaders = v.Loaders,
                dependencies = v.Dependencies.Select(d => new { project_id = d.ProjectId, version_id = d.VersionId, dependency_type = d.Type }),
                files = new[] { new { filename = v.File.Name, url = v.File.Url, size = v.File.Size, hashes = new { sha512 = v.File.Sha512 } } }
            };
            object data = request.RequestUri.AbsolutePath switch
            {
                "/v2/project/library/version" => new[] { Wire(Version("library", "library-2")), Wire(Version("library", "library-1")) },
                "/v2/project/middle/version" => new[] { Wire(Version("middle", "middle-1", new ModDependency("required","library","library-1",""))) },
                "/v2/version/library-1" => Wire(Version("library", "library-1")),
                "/v2/project/cycle/version" => new[] { Wire(Version("cycle", "cycle-1", new ModDependency("required","root","",""))) },
                "/v2/project/missing/version" => Array.Empty<object>(),
                _ => throw new IOException("Unexpected fixture URL")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)) });
        }
    }
}
