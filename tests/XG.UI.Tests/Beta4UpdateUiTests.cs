// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;
using XGLauncher;

internal static class Beta4UpdateUiTests
{
    internal static void Run(string home,string? images)
    {
        var root=Path.Combine(home,"beta4-background");
        var store=new InstanceStore(root);
        var primary=new Instance(Guid.NewGuid(),"update source","1.21.1","Fabric",LoaderVersion:"0.16.4");
        var other=primary with{Id=Guid.NewGuid(),Name="other target"};
        var empty=primary with{Id=Guid.NewGuid(),Name="empty target"};
        store.Save(primary); store.Save(other); store.Save(empty);
        var folder=Path.Combine(store.GameDirectoryFor(primary),"mods");
        Directory.CreateDirectory(folder);
        var old=Path.Combine(folder,"existing.jar");
        using(var zip=ZipFile.Open(old,ZipArchiveMode.Create))
        using(var writer=new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()))
            writer.Write("""{"id":"updates_test","version":"1.0","depends":{"minecraft":"1.21.x"}}""");
        var second = Path.Combine(store.GameDirectoryFor(other), "mods", "existing.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.Copy(old, second);
        using var transport=new UpdateWire(Convert.ToHexStringLower(SHA512.HashData(File.ReadAllBytes(old))));
        using var http=new HttpClient(transport);
        var window=new MainWindow(root,new Modrinth(http),http,http);
        window.Show();
        Wait(()=>transport.Calls==1);
        Click("模组管理");
        Wait(()=>Buttons().Any(b=>Equals(b.Content,"更新 (2)")));
        Click("更新 (2)");
        Wait(()=>window.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains("1.0 → 1.10.0")==true));
        Wait(() => window.GetVisualDescendants().OfType<ModInstanceGroup>().Count(group => group.IsVisible) == 2);
        var visible = window.GetVisualDescendants().OfType<ModInstanceGroup>().Where(group => group.IsVisible).ToArray();
        Check(visible.Length == 2 && visible.Any(group => group.Instance.Id == other.Id) &&
            visible.All(group => group.Instance.Id != empty.Id), "available updates did not conceal confirmed empty profile");
        Check(Directory.GetFiles(folder).SequenceEqual([old]) && transport.Downloads==0,"background check installed anything");
        Check(transport.Calls==1,"page entry refetched current cache");
        if(images!=null)
        {
            Directory.CreateDirectory(images);
            using var shot=window.CaptureRenderedFrame();
            shot!.Save(Path.Combine(images,"hotfix3-updates-multiple.png"));
        }
        var model=(LauncherModel)typeof(MainWindow).GetField("model",System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        model.Selected=empty;
        Click("首页"); Click("模组管理");
        Wait(()=>Buttons().Any(b=>Equals(b.Content,"更新 (2)")));
        Check(transport.Downloads==0 && transport.Calls==1, "instance switch discarded or repeated aggregate check");
        window.Close(); Pump();
        Console.WriteLine("PASS beta.4 actual Avalonia startup check, stable count, cache reuse, no auto-install and instance isolation");

        IEnumerable<Button> Buttons()=>window.GetVisualDescendants().OfType<Button>().Where(b=>b.IsEffectivelyVisible);
        void Click(string name)
        {
            var button=Buttons().First(b=>Equals(b.Content,name) || Avalonia.Automation.AutomationProperties.GetName(b)==name);
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            Pump();
        }
    }
    private sealed class UpdateWire(string hash) : HttpMessageHandler
    {
        internal int Calls;
        internal int Downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var uri=request.RequestUri!;
            object Version(string id,string number,string type,string sha)=>new
            {
                id,project_id="update-proj",version_number=number,version_type=type,game_versions=new[]{"1.21.1"},loaders=new[]{"fabric"},
                files=new[]{new{filename=id+".jar",size=3,url="https://cdn.modrinth.com/"+id,primary=true,hashes=new{sha512=sha}}}
            };
            if(uri.Host=="cdn.modrinth.com")
            {
                Interlocked.Increment(ref Downloads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            object data=new{};
            if(uri.AbsolutePath=="/v2/version_files") data=new Dictionary<string,object>{{hash,Version("old","1.0","release",hash)}};
            if(uri.AbsolutePath=="/v2/project/update-proj/version")
            {
                Interlocked.Increment(ref Calls);
                data=new[]{Version("beta","9.0-beta.1","beta",new('a',128)),Version("stable","1.10.0","release",new('b',128))};
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(data)),RequestMessage=request});
        }
    }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Wait(Func<bool> done)
    {
        var until=DateTime.UtcNow.AddSeconds(8);
        while(!done() && DateTime.UtcNow<until){Pump();Thread.Sleep(10);}
        Check(done(),"background update timed out");
    }
    private static void Check(bool yes,string detail){if(!yes)throw new Exception(detail);}
}
