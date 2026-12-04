// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using XG.Core;

internal static class Beta4ModTests
{
    internal static async Task RunAsync(string root)
    {
        var instance = new Instance(Guid.NewGuid(),"policy","1.21.1","Fabric",LoaderVersion:"0.16.4");
        ProjectVersion Version(string id,string number,ModChannel channel,string game="1.21.1") =>
            new(id, number, new(id+".jar",new("https://cdn.modrinth.com/"+id),1,new('a',128)),[],[])
            { Channel=channel,GameVersions=[game],Loaders=["fabric"],ProjectId="project" };
        var stable=Version("stable","1.10.0",ModChannel.Release);
        var beta=Version("beta","1.11.0-beta.1",ModChannel.Beta);
        var alpha=Version("alpha","1.12.0-alpha.1",ModChannel.Alpha);
        var foreign=Version("incompatible","9.0",ModChannel.Release,"1.20.1");
        ProjectVersion[] all=[alpha,beta,foreign,stable];
        Check(ModVersionPolicy.Candidates(all, instance).SequenceEqual([stable]), "automatic release only");
        var older = Version("older","1.9.0",ModChannel.Release) with { Published = DateTimeOffset.UtcNow };
        Check(ModVersionPolicy.Candidates([older,stable], instance).SequenceEqual([stable,older]), "publish date masked higher version");
        Check(!ModVersionPolicy.Candidates([alpha,beta], instance).Any(), "automatic preview fallback");
        Check(!ModVersionPolicy.IsUpdate(stable,beta,instance), "release fell into beta");
        Check(!ModVersionPolicy.IsUpdate(stable,older,instance), "automatic downgrade");
        Check(!ModVersionPolicy.IsUpdate(beta,stable,instance), "current beta was forced onto an older release");
        Check(!ModVersionPolicy.IsUpdate(older,foreign,instance) &&
            !ModVersionPolicy.IsUpdate(older,stable with { Loaders = ["forge"] },instance), "cross version/loader update");
        Check(ModVersionPolicy.IsUpdate(Version("preview","v1.10.0-beta.2",ModChannel.Beta),stable,instance), "newer compatible release rejected");

        var dir=Path.Combine(root,"beta4"); Directory.CreateDirectory(dir);
        using var handler=new Wire();
        using var http=new HttpClient(handler);
        var api=new Modrinth(http);
        var project=new Project("project","project","project","","",null,0,false);
        using var obsolete=new CancellationTokenSource();
        var first=api.VersionsAsync(project,instance,obsolete.Token);
        var second=api.VersionsAsync(project,instance);
        obsolete.Cancel();
        try { await first; throw new Exception("obsolete waiter did not cancel"); } catch(OperationCanceledException) { }
        handler.Ready.SetResult();
        Check((await second).Single().Channel==ModChannel.Beta && handler.Calls==1,"wire type or shared request");
        await api.VersionsAsync(project,instance);
        Check(handler.Calls==1,"version results were not reused");
        await api.VersionsAsync(project,instance with { Version="1.20.1" });
        Check(handler.Calls==2,"Minecraft keys not isolated");

        var mods=Path.Combine(dir,"mods"); var stage=Path.Combine(dir,".xg-mod-stage");
        Directory.CreateDirectory(mods); Directory.CreateDirectory(stage);
        var a=Path.Combine(mods,"a.jar"); var b=Path.Combine(mods,"b.jar");
        var sa=Path.Combine(stage,"a.part"); var sb=Path.Combine(stage,"b.part");
        File.WriteAllText(a,"A old"); File.WriteAllText(b,"B old");
        File.WriteAllText(sa,"A new"); File.WriteAllText(sb,"B new");
        string Hash(string path)=>Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(path)));
        var guardCount=0;
        try
        {
            await ModBatchCommit.ApplyAsync(mods,[new(sa,a,Hash(sa),Hash(a)),new(sb,b,Hash(sb),Hash(b))],()=>
            {
                if(++guardCount==4) throw new IOException("second replacement stopped");
            },default,Guid.NewGuid());
            throw new Exception("expected a rollback");
        }
        catch(IOException ex) when(ex.Message=="second replacement stopped") { }
        Check(File.ReadAllText(a)=="A old" && File.ReadAllText(b)=="B old" && File.Exists(sa) && !ModBatchCommit.NeedsRecovery(mods),
            "multi-replacement rollback");
        Console.WriteLine("PASS beta.4 two-replacement transaction rollback preserves both originals");

        var json=Path.Combine(dir,"bom.part");
        using(var zip=ZipFile.Open(json,ZipArchiveMode.Create))
        using(var writer=new StreamWriter(zip.CreateEntry("fabric.mod.json").Open(),new UTF8Encoding(true)))
            writer.Write("""{"id":"bom_test","version":"1.0","depends":{"minecraft":"1.21.x"}}""");
        var toml=Path.Combine(dir,"multi.part");
        using(var zip=ZipFile.Open(toml,ZipArchiveMode.Create))
        using(var writer=new StreamWriter(zip.CreateEntry("META-INF/neoforge.mods.toml").Open(),new UTF8Encoding(true)))
            writer.Write("""
                [[mods]] # shared archive
                "modId" = "first"
                version = '''1.0'''
                displayName = "Name with \"quotes\" # data"
                [[mods]]
                modId = 'second'
                version = '2.0'
                [[dependencies.first]]
                modId = "minecraft"
                versionRange = "[1.21.1]"
                """);
        var scanner=new ModInventory();
        var parsed=await scanner.ScanAsync([json,toml],default);
        Check(parsed[0].Ids.SequenceEqual(["bom_test"]) && parsed[1].Ids.SequenceEqual(["first","second"]) &&
            parsed[1].Provides.Single().Version=="2.0" && parsed[1].Name=="Name with \"quotes\" # data" &&
            !parsed[1].Partial && parsed[1].Requirements.Length==1,"BOM and structured TOML");
        Console.WriteLine("PASS beta.4 release preference, stable promotion, API types, cancellation, cache, BOM and multi-ID metadata");

        if(Environment.GetEnvironmentVariable("XG_COMMON_MODS_DIR") is { } samples)
        {
            var real=await scanner.ScanAsync(Directory.GetFiles(samples,"*.jar"),default);
            foreach(var (file,id) in new[]{("sodium","sodium"),("ysm","yes_steve_model"),("lithium","lithium"),("ferrite","ferritecore")})
            {
                var mod=real.SingleOrDefault(j=>Path.GetFileName(j.Path).StartsWith(file,StringComparison.OrdinalIgnoreCase));
                if(mod==null) { Console.WriteLine("SKIP unavailable official archive: "+file); continue; }
                Check(mod.Ids.Contains(id),mod.Diagnostic??string.Join(",",mod.Ids));
                Console.WriteLine($"PASS real JAR parsed {Path.GetFileName(mod.Path)} as {string.Join(",",mod.Ids)} · {mod.Version} · {mod.Loader}");
            }
        }
    }
    private sealed class Wire : HttpMessageHandler
    {
        internal int Calls;
        internal TaskCompletionSource Ready {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            await Ready.Task.WaitAsync(token);
            var data="""[{"id":"beta-real","project_id":"project","version_type":"beta","version_number":"1.0","loaders":["fabric"],"game_versions":["1.21.1"],"files":[{"size":1,"filename":"beta.jar","url":"https://cdn.modrinth.com/beta.jar","hashes":{"sha512":"test"}}]}]""";
            return new(HttpStatusCode.OK){Content=new StringContent(data)};
        }
    }
    private static void Check(bool yes,string detail) { if(!yes) throw new Exception(detail); }
}
