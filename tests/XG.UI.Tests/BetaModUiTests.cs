// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;
using XGLauncher;

internal static class BetaModUiTests
{
    internal static void Run(string root, string? images)
    {
        root = Path.Combine(root, "beta-mod-ui");
        var store = new InstanceStore(root);
        var primary = new Instance(Guid.NewGuid(), "Mod instance A", "1.21.1", "Fabric", LoaderVersion:"0.16.4");
        var secondary = primary with { Id = Guid.NewGuid(), Name = "Mod instance B" };
        store.Save(primary);
        store.Save(secondary);
        using var fixture = new ModTransport();
        using var http = new HttpClient(fixture, false);
        var window = new MainWindow(root, new Modrinth(http), http, http);
        window.Show();
        Pump();
        Button Named(string label) => window.GetVisualDescendants().OfType<Button>()
            .Single(x => x.IsEffectivelyVisible && (AutomationProperties.GetName(x) == label || Equals(x.Content, label)));
        void Click(Button button) { ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke(); Pump(); }
        Click(Named("模组管理"));
        Click(Named("在线下载"));
        var catalog = window.GetVisualDescendants().OfType<CatalogSurface>().Single(x => x.Name == "ModCatalog");
        catalog.GetVisualDescendants().OfType<TextBox>().First().Text = "Beta Fixture";
        Click(Named("搜索"));
        Wait(() => catalog.Rows.Count > 0);
        var model = (LauncherModel)typeof(MainWindow).GetField("model", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        var buttons = () => window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "安装 Beta Fixture").ToArray();
        Wait(() => buttons().Length == 1);
        var install = buttons().Single();
        ChooseTarget(install, primary.Name);
        Wait(() => window.OwnedWindows.OfType<LauncherDialog>().Any());
        var failure = window.OwnedWindows.OfType<LauncherDialog>().Single();
        Check(fixture.Transfers.SequenceEqual(["leaf.jar","bad-dependency.jar","root.jar"]), "first click did not resolve and download in dependency order");
        Check(!File.Exists(Path.Combine(model.ModsFolder(primary), "root.jar")) &&
            !File.Exists(Path.Combine(model.ModsFolder(primary), "bad-dependency.jar")) &&
            !File.Exists(Path.Combine(model.ModsFolder(primary), "leaf.jar")), "failed batch committed a file");
        failure.Close();
        Pump();
        Wait(() => Equals(install.Content,"重试") && install.IsEnabled);
        ChooseTarget(install, primary.Name);
        Wait(() => Equals(install.Content,"✓ 已安装"));
        Check(install.IsEnabled && !window.OwnedWindows.Any() &&
            File.Exists(Path.Combine(model.ModsFolder(primary), "root.jar")), "one-click retry did not update real install state");
        Check(fixture.Transfers.SequenceEqual(["leaf.jar","bad-dependency.jar","root.jar","root.jar","dependency.jar"]),
            "dependency replay did not resume and backtrack");
        Check(File.Exists(Path.Combine(model.ModsFolder(primary),"leaf.jar")) &&
            File.Exists(Path.Combine(model.ModsFolder(primary),"dependency.jar")) &&
            !File.Exists(Path.Combine(model.ModsFolder(primary),"bad-dependency.jar")), "incompatible candidate committed");
        Capture("beta-one-click-installed");
        Click(Named("下载管理"));
        Click(Named("已完成"));
        var group = window.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Header, "安装计划与文件状态"));
        Check(!group.IsExpanded,"group starts expanded");
        group.IsExpanded = true;
        Pump();
        Check(group.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("清单约束")==true) &&
            group.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text?.StartsWith("当前文件")==true)==3,
            "group does not contain plan and three per-file states");
        Capture("beta3-mod-download-group");
        Click(Named("模组管理"));
        Click(Named("已安装模组"));
        var importArea = Path.Combine(root, "drop-input");
        var sub = Path.Combine(importArea, "nested");
        Directory.CreateDirectory(sub);
        var dropJar = Path.Combine(sub, "first.jar");
        var secondJar = Path.Combine(sub, "second.jar");
        File.WriteAllBytes(dropJar, ModTransport.Jar("""{"id":"drop_one","version":"1.0","depends":{"minecraft":"1.21.x"}}"""));
        File.WriteAllBytes(secondJar, ModTransport.Jar("""{"id":"drop_two","version":"1.0","depends":{"minecraft":"1.21.x","drop_one":"1.0"}}"""));
        File.Copy(dropJar, Path.Combine(sub, "renamed-copy.jar"));
        var panel = window.GetVisualDescendants().OfType<ModInstanceGroup>().Single(x => x.Instance.Id == primary.Id);
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateFile(StorageItem(new DirectoryInfo(importArea))));
        transfer.Add(DataTransferItem.CreateFile(StorageItem(new FileInfo(dropJar))));
        var dropConstructor = typeof(DragEventArgs).GetConstructors(System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(c => c.GetParameters().Any(p => p.ParameterType == typeof(IDataTransfer)));
        var candidateArgs = new object[] { DragDrop.DropEvent, transfer, panel, new Point(8,8), DragDropEffects.Copy, KeyModifiers.None };
        var dropEvent = (DragEventArgs)dropConstructor.Invoke(dropConstructor.GetParameters()
            .Select(p => candidateArgs.First(arg => p.ParameterType.IsInstanceOfType(arg))).ToArray());
        panel.RaiseEvent(dropEvent);
        Wait(() => window.OwnedWindows.OfType<LauncherDialog>().Any());
        Check(File.Exists(Path.Combine(model.ModsFolder(primary), "first.jar")) &&
            File.Exists(Path.Combine(model.ModsFolder(primary), "second.jar")) &&
            !File.Exists(Path.Combine(model.ModsFolder(primary), "renamed-copy.jar")), "headless drop failed import or deduplication");
        window.OwnedWindows.OfType<LauncherDialog>().Single().Close();
        Pump();
        Capture("beta-installed-mods");
        Check(!window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "检查兼容性")), "manual health button remains");
        Click(Named("模组更新"));
        Check(!window.GetVisualDescendants().OfType<Button>().Any(b => b.Content is string t &&
            t is "检查 Modrinth 更新" or "打开在线下载"), "obsolete update buttons remain");
        Click(Named("在线下载"));
        model.Selected = secondary;
        Click(Named("首页"));
        Click(Named("模组管理"));
        Wait(() => buttons().Length == 1 && Equals(buttons()[0].Content,"安装"));
        Check(!Directory.Exists(model.ModsFolder(secondary)), "state or files leaked into the second instance");
        window.Close();
        Pump();
        Console.WriteLine("PASS beta UI headless: explicit local target, multi-level queue, download failure and verified reuse, manifest version backtracking, grouped plan, drop import and instance isolation");

        void ChooseTarget(Button trigger, string name)
        {
            Click(trigger);
            Wait(() => window.OwnedWindows.OfType<LauncherDialog>().Any(d => d.Name == "ModInstallTargetDialog"));
            var target = window.OwnedWindows.OfType<LauncherDialog>().Single(d => d.Name == "ModInstallTargetDialog");
            var options = target.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "ModInstallTargetRow").ToArray();
            Check(options.Length == 2, "same environment did not keep two selectable instance IDs");
            if (images != null)
            {
                Directory.CreateDirectory(images);
                using var frame = target.CaptureRenderedFrame();
                frame!.Save(Path.Combine(images, "hotfix3-install-target-fixture.png"));
            }
            Click(options.Single(b => AutomationProperties.GetName(b) == name));
            Click(target.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmModTarget"));
        }
        void Capture(string name)
        {
            if (images == null) return;
            Directory.CreateDirectory(images);
            using var frame = window.CaptureRenderedFrame();
            frame!.Save(Path.Combine(images,name + ".png"));
        }
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Wait(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(9);
        while (!ready() && DateTime.UtcNow < until) { Pump(); Thread.Sleep(8); }
        Check(ready(), "beta UI condition not reached");
    }

    private static IStorageItem StorageItem(FileSystemInfo info)
    {
        // Avalonia's fallback filesystem implementation is internal to the runtime.
        var name = info is FileInfo ? "BclStorageFile" : "BclStorageFolder";
        var type = typeof(IStorageItem).Assembly.GetTypes().Single(t => t.Name == name);
        var ctor = type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance).Single(c => c.GetParameters().Length == 1 &&
                c.GetParameters()[0].ParameterType.IsInstanceOfType(info));
        return (IStorageItem)ctor.Invoke([info]);
    }

    private sealed class ModTransport : HttpMessageHandler
    {
        private readonly byte[] main = Jar("""{"id":"beta_root","version":"1.0","depends":{"minecraft":"1.21.x","beta_dep":">=1.0"}}""");
        private readonly byte[] dep = Jar("""{"id":"beta_dep","version":"1.0","depends":{"minecraft":"1.21.x","beta_leaf":">=1.0"}}""");
        private readonly byte[] bad = Jar("""{"id":"beta_dep","version":"0.5","depends":{"minecraft":"1.21.x","beta_leaf":">=1.0"}}""");
        private readonly byte[] leaf = Jar("""{"id":"beta_leaf","version":"1.0","depends":{"minecraft":"1.21.x"}}""");
        internal readonly List<string> Transfers = [];
        private bool fail = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            HttpResponseMessage Response(HttpStatusCode status, HttpContent? content = null) => new(status) { Content = content, RequestMessage = request };
            if (uri.Host == "cdn.modrinth.com")
            {
                var name = Path.GetFileName(uri.AbsolutePath);
                Transfers.Add(name);
                if (name == "root.jar" && fail) { fail = false; return Task.FromResult(Response(HttpStatusCode.Forbidden)); }
                return Task.FromResult(Response(HttpStatusCode.OK, new ByteArrayContent(name switch { "root.jar"=>main, "bad-dependency.jar"=>bad, "leaf.jar"=>leaf, _=>dep })));
            }
            object Wire(string id, string name, byte[] bytes, object[] dependencies, string? project = null, string number = "1.0") => new
            {
                id, project_id = project ?? id, version_type = "release", version_number = number, game_versions = new[]{"1.21.1"}, loaders = new[]{"fabric"}, dependencies,
                files = new[]{ new { primary = true, filename = name, size = bytes.Length,
                    url = "https://cdn.modrinth.com/" + name, hashes = new { sha512 = Convert.ToHexStringLower(SHA512.HashData(bytes)) } } }
            };
            var rootVersion = Wire("beta-root", "root.jar", main,
                [new { dependency_type = "required", project_id = "beta-dep" }]);
            object[] deeper = [new { dependency_type = "required", project_id = "beta-leaf", version_id = "beta-leaf" }];
            var depVersion = Wire("beta-dep", "dependency.jar", dep, deeper);
            // A newer version advertised by the platform contains an older, incompatible JAR.
            var badVersion = Wire("beta-dep-bad","bad-dependency.jar",bad,deeper,"beta-dep","1.1");
            var leafVersion = Wire("beta-leaf","leaf.jar",leaf,[]);
            object body = uri.AbsolutePath switch
            {
                "/v2/project/beta-root/version" => new[] { rootVersion },
                "/v2/project/beta-dep/version" => new[] { badVersion,depVersion },
                "/v2/version/beta-dep" => depVersion,
                "/v2/version/beta-leaf" => leafVersion,
                "/v2/version_files" => new Dictionary<string,object>
                {
                    [Convert.ToHexStringLower(SHA512.HashData(main))] = rootVersion,
                    [Convert.ToHexStringLower(SHA512.HashData(dep))] = depVersion,
                    [Convert.ToHexStringLower(SHA512.HashData(leaf))] = leafVersion
                },
                "/v2/search" => new { hits = new[] { new { project_id = "beta-root", slug = "beta-root", title = "Beta Fixture",
                    description = "Fixture", downloads = 1, categories = new[] { "fabric" }, versions = new[] { "1.21.1" } } }, total_hits = 1 },
                _ => new { versions = Array.Empty<object>() }
            };
            return Task.FromResult(Response(HttpStatusCode.OK, new StringContent(JsonSerializer.Serialize(body))));
        }

        internal static byte[] Jar(string json)
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen:true))
            using (var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open())) writer.Write(json);
            return bytes.ToArray();
        }
    }
}
