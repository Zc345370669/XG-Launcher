// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XG.Core;

internal static class Beta3ModsTests
{
    internal static async Task RunAsync(string root)
    {
        var folder = Path.Combine(root, "beta3");
        Directory.CreateDirectory(folder);
        var instance = new Instance(Guid.NewGuid(), "Fixture", "1.21.1", "Fabric", LoaderVersion: "0.16.4");
        JarMod Jar(string id, params JarRequirement[] deps) =>
            new(id + ".jar", "", "Fabric", [id], id, "1.0", "", null, [new("minecraft", ["1.21.x"]), ..deps], false);
        var a = Jar("aa", new JarRequirement("bb", [">=1.0"]));
        var b = Jar("bb", new JarRequirement("cc", [">=2.0"]));
        var c = Jar("cc", new JarRequirement("aa", ["*"])) with { Version = "2.0" };
        Check(InstanceModAnalysis.Analyze(instance, [a,b,c], []).Issues.Any(x => x.Kind == ModProblem.Cycle), "missed dependency cycle");
        var good = c with { Requirements = [new("minecraft", ["1.21.x"])] };
        Check(InstanceModAnalysis.Analyze(instance, [a,b,good], []).Assessment == ModAssessment.Compatible, "valid chain rejected");
        var advisory = Jar("optional", new JarRequirement("cc", [">=3"], Optional: true, Advisory: true));
        var broken = InstanceModAnalysis.Analyze(instance, [a,a with { Path = "dup.jar" }, b,good with { Version = "1.1" },advisory], []);
        Check(broken.Issues.Any(i => i.Kind == ModProblem.Duplicate) && broken.Issues.Any(i => i.Owner == b.Path &&
            i.Kind == ModProblem.Version) && broken.Issues.Any(i => i.Assessment == ModAssessment.Risk), "missing classification");
        Check(InstanceModAnalysis.Analyze(instance, [a,b], []).Issues.Any(i => i.Kind == ModProblem.Missing), "missing transitive prerequisite");
        Check(InstanceModAnalysis.Analyze(instance, [good with { Partial = true }], []).Assessment == ModAssessment.Unknown, "unknown conflated with compatible");

        var optional = Jar("opt", new JarRequirement("cc", [">=3"], Optional: true));
        Check(InstanceModAnalysis.Analyze(instance, [optional], []).Assessment == ModAssessment.Compatible &&
            InstanceModAnalysis.Analyze(instance, [optional, good], []).Assessment == ModAssessment.Conflict,
            "optional version constraint ignored when installed");
        var range = new JarRequirement("example", ["(,1.0],[1.4,2.0)"]);
        Check(ModCompatibility.Matches("0.9", range, "Forge") == true &&
            ModCompatibility.Matches("1.3", range, "Forge") == false && ModCompatibility.Matches("1.8", range, "Forge") == true,
            "disjoint Maven ranges");
        var archive = Path.Combine(folder,"arbitrary.part");
        using (var zip = ZipFile.Open(archive,ZipArchiveMode.Create))
        {
            using (var toml = new StreamWriter(zip.CreateEntry("META-INF/mods.toml").Open()))
                toml.Write("""
                    [[mods]] # comment after table header
                    modId="real_id"
                    version="${file.jarVersion}"
                    displayName='A # B'
                    description='''
                    [[mods]]
                    modId="not_a_mod"
                    '''
                    [[dependencies.real_id]] # comment after dependency table header
                    modId="minecraft"
                    mandatory=true
                    versionRange="[1.21.1]"
                    """);
            using var mf = new StreamWriter(zip.CreateEntry("META-INF/MANIFEST.MF").Open());
            mf.Write("Manifest-Version: 1.0\r\nImplementation-Version: 1.2.\r\n 3\r\n\r\n");
        }
        var inventory = new ModInventory();
        var parsed = (await inventory.ScanAsync([archive],default)).Single();
        Check(parsed.Ids.SequenceEqual(["real_id"]) && parsed.Version == "1.2.3" && parsed.Name == "A # B" &&
            parsed.Requirements.Single().Ranges[0] == "[1.21.1]", "TOML comments/multiline/folded manifest regression");
        var damaged = Path.Combine(folder, "damaged.part");
        File.WriteAllText(damaged, "not a ZIP");
        Check((await inventory.ScanAsync([damaged],default)).Single().Diagnostic?.Contains("ZIP/JAR") == true, "no corrupt ZIP evidence");

        Directory.CreateDirectory(Path.Combine(folder,"logs"));
        Directory.CreateDirectory(Path.Combine(folder,"crash-reports"));
        File.WriteAllText(Path.Combine(folder,"logs","latest.log"),"Loaded innocent_file\nMissing mandatory dependencies: lib\n");
        File.WriteAllText(Path.Combine(folder,"logs","debug.log"),"UnsupportedClassVersionError: class file version 65.0\n");
        File.WriteAllText(Path.Combine(folder,"crash-reports","crash.txt"),"Suspected Mods: fixture\nDuplicate Mod ID: repeated\n");
        var findings = ModCrashAnalysis.Analyze(folder);
        Check(findings.Length == 4 && findings.Any(i => !i.Explicit && i.Source == "crash.txt") &&
            findings.Any(i => i.Explicit && i.Source == "debug.log") && !findings.Any(i => i.Evidence.Contains("innocent_file")), "log evidence vs suspicion");
        await KillAndRecover(folder, false);
        await KillAndRecover(folder, true);
        Console.WriteLine("PASS beta.3 instance dependency analysis, TOML/MANIFEST regressions, log evidence and real process kill before and after transaction commit");

        if (Environment.GetEnvironmentVariable("XG_REAL_JEI_DIR") is { Length: > 0 } fixtures)
            await RealMods(fixtures, folder);
        else Console.WriteLine("SKIP live fixture replay (XG_REAL_JEI_DIR not configured).");
    }

    internal static async Task ChildAsync(string game, bool committed)
    {
        var mods = Path.Combine(game,"mods");
        var staged = Path.Combine(game,".xg-mod-stage");
        Directory.CreateDirectory(mods);
        Directory.CreateDirectory(staged);
        var old = Path.Combine(mods,"old.jar");
        var first = Path.Combine(staged,"first.part");
        var second = Path.Combine(staged,"second.part");
        File.WriteAllText(old,"original");
        File.WriteAllText(first,"replacement");
        File.WriteAllText(second,"new");
        void Signal()
        {
            File.WriteAllText(Path.Combine(game,"checkpoint"),"ready");
            Thread.Sleep(Timeout.Infinite);
        }
        await ModBatchCommit.ApplyAsync(mods,
            [new(first,old,Hash("replacement"),Hash("original")),new(second,Path.Combine(mods,"new.jar"),Hash("new"))],
            () => { if (!committed && !File.Exists(first)) Signal(); }, default, Guid.Parse("d5c08421-d57c-4d54-8f90-8b122aaebe5b"));
        Signal();
    }

    private static async Task KillAndRecover(string parent, bool committed)
    {
        var game = Path.Combine(parent, committed ? "after-marker" : "mid-renames");
        var mods = Path.Combine(game,"mods");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var arg in new[] { "--beta3-crash-child", game, committed.ToString() }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(Path.Combine(game,"checkpoint")))
            {
                Check(!process.HasExited, "worker exited before checkpoint");
                await Task.Delay(25,deadline.Token);
            }
            process.Kill();
            await process.WaitForExitAsync(deadline.Token);
        }
        finally { if (!process.HasExited) process.Kill(); }
        Check(ModBatchCommit.NeedsRecovery(mods), "missing durable journal");
        var pendingCopy = Directory.EnumerateFiles(Path.Combine(game, ".xg-mod-transaction"), "*.rollback").Single();
        Check(File.ReadAllText(pendingCopy) == "original", "interrupted transaction did not preserve the original rollback bytes");
        var result = await ModBatchCommit.RecoverAsync(mods,default);
        Check(result?.Committed == committed && result.Batch != null,"incorrect recovery outcome");
        Check(File.ReadAllText(Path.Combine(mods,"old.jar")) == (committed ? "replacement" : "original") &&
            File.Exists(Path.Combine(mods,"new.jar")) == committed,"actual recovery disk state");
        if (committed)
        {
            Check(!Directory.Exists(Path.Combine(game, ".xg-mod-backups")) &&
                !Directory.EnumerateFiles(Path.Combine(game, ".xg-mod-transaction"), "*.rollback").Any(),
                "committed crash recovery retained the rollback copy");
            await ModBatchCommit.FinalizeBatchAsync(mods,result!.Batch!.Value);
        }
        else Check(File.Exists(Path.Combine(game,".xg-mod-stage","first.part")),"resumable checkpoint lost");
        Check(!ModBatchCommit.NeedsRecovery(mods),"journal not retired");
    }

    private static async Task RealMods(string fixtures, string parent)
    {
        using var http = new HttpClient(new Archives(fixtures));
        var api = new Modrinth(http);
        foreach (var (id, game, loader, runtime, allowed) in new[]
        {
            ("9jqubC9n","1.20.1","Forge","47.4.0",true),
            ("f27XokoP","1.21.1","Fabric","0.16.14",true),
            ("ufHUqt9b","1.21.1","NeoForge","21.1.238",true),
            ("iv3KiVkE","1.21.1","NeoForge","21.1.238",true),
            ("ufHUqt9b","1.21.1","NeoForge","21.2.0",false)
        })
        {
            var target = new Instance(Guid.NewGuid(),loader,game,loader,LoaderVersion: runtime);
            var selected = await api.VersionAsync(id,default);
            var project = new Project("u6dRKJwZ","jei","Just Enough Items","","",null,0,false);
            var home = Path.Combine(parent,id+"-"+runtime);
            var mods = Path.Combine(home,"mods");
            Directory.CreateDirectory(mods);
            var needsPreviewDependency = id is "f27XokoP" or "iv3KiVkE";
            if (needsPreviewDependency)
            {
                try
                {
                    await new ModInstallPlanner(api).PlanAsync(project, selected, target, [], default);
                    throw new Exception("Default policy accepted a Beta-only dependency for JEI.");
                }
                catch (ModCandidateRejected) { }
                Check(!Directory.EnumerateFiles(mods).Any(), "default rejection modified the instance");
                Console.WriteLine($"PASS real JEI {loader}: automatic default rejects required Beta-only Mezz Config");
            }
            var planner = new ModInstallPlanner(api);
            var downloads = new Downloads(http,home);
            var existing = new List<InstalledMod>();
            if (needsPreviewDependency)
            {
                var preview = await api.VersionAsync(loader == "Fabric" ? "kgMiIa84" : "V6oWFnxW", default);
                var previewPlan = await planner.PlanAsync(new Project(preview.ProjectId,"mezz-config","Mezz Config","","",null,0,false),
                    preview, target, [], default);
                var previewBatch = Guid.NewGuid();
                var previewJobs = previewPlan.Files.Select(v => downloads.Enqueue(v.File, mods, modBatch: previewBatch)).ToArray();
                foreach (var job in previewJobs)
                    Check(await downloads.RunAsync(job.Id, () => { }, (_,_) => { }, () => true, stageOnly:true), "explicit preview failed to stage");
                await ModBatchCommit.ApplyAsync(mods, previewJobs.Select(j => new StagedMod(Downloads.StagingPath(j),j.Target,j.File.Sha512)).ToArray(),
                    () => { }, default, previewBatch);
                downloads.CompleteModBatch(previewBatch);
                await ModBatchCommit.FinalizeBatchAsync(mods, previewBatch);
                existing.AddRange(previewJobs.Select((j,i) => new InstalledMod(j.Target, previewPlan.Files[i])));
            }
            var plan = await planner.PlanAsync(project,selected,target,existing,default);
            var batch = Guid.NewGuid();
            var jobs = plan.Files.Select(v => downloads.Enqueue(v.File,mods,modBatch:batch)).ToArray();
            foreach (var job in jobs)
                Check(await downloads.RunAsync(job.Id, () => { }, (_,_) => { }, () => true, stageOnly:true),"real official stage failed");
            var metadata = await new ModInventory().ScanAsync(jobs.Select(Downloads.StagingPath).ToArray(),default);
            Check(metadata.Last().Ids.SequenceEqual(["jei"]) && metadata.Last().Version == selected.Number,"real JEI identity");
            var existingMetadata = await new ModInventory().ScanAsync(existing.Select(j => j.Path).ToArray(), default);
            var findings = InstanceModAnalysis.Analyze(target,[..metadata, ..existingMetadata],
                [..metadata.Select((j,i)=>new InstalledMod(j.Path,plan.Files[i])), ..existing],loader=="Forge"?17:21);
            if (!allowed)
            {
                Check(findings.Issues.Any(i=>i.Kind==ModProblem.Version && i.ModId=="minecraft") && !Directory.EnumerateFiles(mods).Any(),
                    "loader matrix applied outside its range");
                Console.WriteLine($"PASS real JEI {selected.Number} rejects incompatible loader family");
                continue;
            }
            if (loader == "NeoForge") Check(findings.Notes.Any(n=>n.Contains("版本矩阵")),"matrix evidence missing");
            Check(findings.Assessment == ModAssessment.Compatible,string.Join(" | ",findings.Issues.Select(i=>i.Evidence)));
            await ModBatchCommit.ApplyAsync(mods,jobs.Select(j=>new StagedMod(Downloads.StagingPath(j),j.Target,j.File.Sha512)).ToArray(),
                () => { },default,batch);
            downloads.CompleteModBatch(batch);
            await ModBatchCommit.FinalizeBatchAsync(mods,batch);
            Check(jobs.All(j=>File.Exists(j.Target)) && downloads.Items.All(j=>j.State=="已完成"),"real files not installed");
            var installed = existing.Concat(jobs.Select((j,i)=>new InstalledMod(j.Target,plan.Files[i]))).ToArray();
            var repeated = await new ModInstallPlanner(api).PlanAsync(project,selected,target,installed,default);
            Check(repeated.Files.Length==0 && repeated.Satisfied.Length==installed.Length,"second plan did not skip installed files");
            Console.WriteLine($"PASS real Modrinth JEI {selected.Number} {loader}: verified SHA-512 and installed {string.Join(" → ",jobs.Select(j=>j.File.Name))}; repeat reused all files");
        }
    }

    private sealed class Archives(string root) : HttpMessageHandler
    {
        private readonly JsonElement[] versions = Directory.GetFiles(root,"*.json").Select(p=>JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(p))).ToArray();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            var parts = uri.AbsolutePath.Split('/');
            var query = Uri.UnescapeDataString(uri.Query);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            if (uri.Host == "cdn.modrinth.com") response.Content = new ByteArrayContent(File.ReadAllBytes(Path.Combine(root,Uri.UnescapeDataString(parts[^1]))));
            else if (parts[^2]=="version") response.Content = new StringContent(versions.Single(v=>v.GetProperty("id").GetString()==parts[^1]).GetRawText());
            else response.Content = new StringContent(JsonSerializer.Serialize(versions.Where(v=>v.GetProperty("project_id").GetString()==parts[^2] &&
                v.GetProperty("loaders").EnumerateArray().Any(x=>query.Contains("\""+x.GetString()+"\"")) &&
                v.GetProperty("game_versions").EnumerateArray().Any(x=>query.Contains("\""+x.GetString()+"\"")))));
            return Task.FromResult(response);
        }
    }
    private static string Hash(string value) => Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(value)));
    private static void Check(bool condition,string message) { if (!condition) throw new Exception(message); }
}
