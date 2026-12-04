// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;
using XGLauncher;

internal static class ReleasePolicyUiTests
{
    internal static void Run(string parent, string? images)
    {
        var root = Path.Combine(parent, "release-only");
        var store = new InstanceStore(root);
        var instance = new Instance(Guid.NewGuid(), "Preview fixture", "1.21.1", "Fabric", LoaderVersion: "0.16.4");
        store.Save(instance);
        File.WriteAllText(Path.Combine(root, "mod-version-preference.json"), "\"AllowAll\"");
        using var wire = new PreviewWire();
        using var http = new HttpClient(wire);
        var window = new MainWindow(root, new Modrinth(http), http, http);
        window.Show();
        Click(window, "模组管理");
        Click(window, "在线下载");
        var catalog = Find<CatalogSurface>(window, "ModCatalog");
        catalog.GetVisualDescendants().OfType<TextBox>().First().Text = "Preview Fixture";
        Click(window, "搜索");
        Wait(() => catalog.Rows.Count > 0, "preview project not shown");
        Click(window, "安装 Preview Fixture");
        var chooser = TargetDialog(window);
        Check(!Find<Button>(chooser, "ConfirmModTarget").IsEnabled &&
            chooser.GetVisualDescendants().OfType<Button>().All(b => b.Name != "ModInstallTargetRow" || !b.IsEnabled),
            "legacy preference enabled automatic installation of a Beta-only project");
        Check(wire.Downloads == 0, "Beta was downloaded automatically");
        Capture(chooser, images, "release-beta-only-automatic-blocked");
        chooser.Close();
        Pump();

        Click(window, "查看 Preview Fixture 详情");
        UnifiedExpandableSelect VersionPicker() => catalog.GetVisualDescendants().OfType<UnifiedExpandableSelect>()
            .Single(v => v.Title == "项目版本");
        Wait(() => catalog.GetVisualDescendants().OfType<UnifiedExpandableSelect>().Any(v => v.Title == "项目版本"), "manual versions missing");
        var picker = VersionPicker();
        Check(picker.SelectedItem == null, "test version automatically selected in details");
        picker.SelectedItem = picker.ItemsSource!.Cast<ProjectVersion>().Single(v => v.Channel == ModChannel.Beta);
        Wait(() => Buttons(window).Any(b => Equals(b.Content, "安装选中版本") && b.IsEnabled), "manual Beta unavailable");
        Click(window, "安装选中版本");
        chooser = TargetDialog(window);
        Invoke(Find<Button>(chooser, "ConfirmModTarget"));
        var previewConsent = WaitDialog(window, "确认操作");
        Click(previewConsent, "确认");
        var installed = Path.Combine(store.GameDirectoryFor(instance), "mods", "preview.jar");
        Wait(() => File.Exists(installed), "explicit preview did not install");
        Check(File.ReadAllBytes(installed).SequenceEqual(wire.Bytes) && wire.Downloads == 1, "preview bytes or download count");
        Wait(() => !window.OwnedWindows.OfType<LauncherDialog>().Any(), "unexpected modal after preview install");

        Click(window, "下载管理");
        window.Width = 530;
        Pump();
        var settings = Find<SortableBar>(window, "Sort_downloads_filters")
            .GetVisualDescendants().OfType<UnifiedExpandableSelect>().ToArray();
        Check(settings.Select(s => s.Title).Order(StringComparer.Ordinal)
            .SequenceEqual(new[] { "下载模式", "下载限速", "文件下载并发数" }.Order(StringComparer.Ordinal)), "download settings found: " + string.Join(", ", settings.Select(s => s.Title)));
        Capture(window, images, "release-downloads-three-settings-narrow");
        Check(File.ReadAllText(Path.Combine(root, "mod-version-preference.json")) == "\"AllowAll\"", "legacy preference was modified");
        window.Close();
        Pump();
        Console.WriteLine("PASS legacy AllowAll ignored, Beta-only automatic install refused, explicit Beta downloaded and verified, exactly three download settings");
    }

    internal static void RunOnline(string parent, string? images)
    {
        var root = Path.Combine(parent, "release-live-online");
        var store = new InstanceStore(root);
        var instance = new Instance(Guid.NewGuid(), "Fabric live update", "1.21.1", "Fabric", LoaderVersion: "0.16.14");
        store.Save(instance);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("XGLauncher/0.1.4");
        var api = new Modrinth(http);
        var project = new Project("uXXizFIs", "ferrite-core", "FerriteCore", "", "", null, 0, false);
        var task = Seed();
        Wait(() => task.IsCompleted, "live stable download did not complete", 45);
        var seed = task.GetAwaiter().GetResult();

        var window = new MainWindow(root, api, http, http);
        window.Show();
        Click(window, "模组管理");
        Wait(() => Buttons(window).Any(b => Equals(b.Content, "更新 (1)")), "online compatible update not detected", 45);
        Click(window, "更新 (1)");
        var row = Find<Border>(window, "ModUpdateRow");
        Capture(window, images, "release-live-ferritecore-update");
        Click(row, "更新");
        var confirm = WaitDialog(window, "确认操作");
        Click(confirm, "确认");
        Wait(() => File.Exists(seed.Path) && Hash(File.ReadAllBytes(seed.Path)) == seed.New.File.Sha512 &&
            !ModBatchCommit.NeedsRecovery(Path.GetDirectoryName(seed.Path)!), "real update failed to complete", 60);
        var game = store.GameDirectoryFor(instance);
        Check(!Directory.Exists(Path.Combine(game, ".xg-mod-backups")) &&
            !Directory.EnumerateFiles(Path.Combine(game, ".xg-mod-transaction"), "*.rollback").Any() &&
            !Directory.EnumerateFiles(Path.Combine(game, ".xg-mod-stage"), "*", SearchOption.AllDirectories).Any(),
            "live update left history or temporary files");
        Console.WriteLine($"PASS live Modrinth HTTP/CDN {seed.Old.Id} {seed.Old.Number} -> {seed.New.Id} {seed.New.Number}: " +
            $"SHA-512 {seed.New.File.Sha512}; update committed and rollback/staging files cleaned");
        window.Close();
        Pump();

        async Task<(string Path, ProjectVersion Old, ProjectVersion New)> Seed()
        {
            var versions = await api.VersionsAsync(project, instance, default);
            var stable = ModVersionPolicy.Candidates(versions, instance).ToArray();
            var old = stable.Single(v => v.Id == "W4lg2p7U");
            var next = stable.First(v => ModVersionPolicy.IsUpdate(old, v, instance));
            var mods = Path.Combine(store.GameDirectoryFor(instance), "mods");
            Directory.CreateDirectory(mods);
            var plan = await new ModInstallPlanner(api).PlanAsync(project, old, instance, [], default);
            var downloads = new Downloads(http, root);
            var batch = Guid.NewGuid();
            var job = downloads.Enqueue(plan.Files.Single().File, mods, modBatch: batch);
            Check(await downloads.RunAsync(job.Id, () => { }, (_, _) => { }, () => true, stageOnly:true), "live initial JAR did not stage");
            var stage = Downloads.StagingPath(job);
            var jar = (await new ModInventory().ScanAsync([stage], default, instance.Loader)).Single();
            Check(jar.Ids.Contains("ferritecore") && jar.Hash.Equals(old.File.Sha512, StringComparison.OrdinalIgnoreCase), "real initial JAR mismatch");
            await ModBatchCommit.ApplyAsync(mods, [new StagedMod(stage, job.Target, old.File.Sha512)], () => { }, default, batch);
            downloads.CompleteModBatch(batch);
            await ModBatchCommit.FinalizeBatchAsync(mods, batch);
            Console.WriteLine($"PASS live Modrinth initial verified download {old.Id} {old.Number}: SHA-512 {old.File.Sha512}");
            return (job.Target, old, next);
        }
    }

    private static LauncherDialog TargetDialog(MainWindow window)
    {
        Wait(() => window.OwnedWindows.OfType<LauncherDialog>().Any(d => d.Name == "ModInstallTargetDialog"), "target modal missing");
        return window.OwnedWindows.OfType<LauncherDialog>().Single(d => d.Name == "ModInstallTargetDialog");
    }

    private static LauncherDialog WaitDialog(MainWindow window, string title)
    {
        Wait(() =>
        {
            if (window.OwnedWindows.OfType<LauncherDialog>().FirstOrDefault(d => d.Title == "操作失败") is { } failed)
                throw new InvalidOperationException(string.Join(" / ", failed.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
            return window.OwnedWindows.OfType<LauncherDialog>().Any(d => d.Title == title);
        }, "modal missing: " + title, 30);
        return window.OwnedWindows.OfType<LauncherDialog>().Single(d => d.Title == title);
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA512.HashData(data));
    private sealed class PreviewWire : HttpMessageHandler
    {
        internal readonly byte[] Bytes = Jar();
        internal int Downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.Host == "cdn.modrinth.com")
            {
                Downloads++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes), RequestMessage = request });
            }
            object version = new
            {
                id = "preview-beta", project_id = "preview", version_type = "beta", version_number = "2.0-beta.1",
                game_versions = new [] { "1.21.1" }, loaders = new [] { "fabric" }, dependencies = Array.Empty<object>(),
                files = new [] { new { filename = "preview.jar", size = Bytes.Length, primary = true, url = "https://cdn.modrinth.com/preview.jar",
                    hashes = new { sha512 = Hash(Bytes) } } }
            };
            object data = url.AbsolutePath switch
            {
                "/v2/search" => new { hits = new [] { new { project_id = "preview", slug = "preview", title = "Preview Fixture",
                    downloads = 1, description = "Preview-only fixture", versions = new [] { "1.21.1" }, categories = new [] { "fabric" } } }, total_hits = 1 },
                "/v2/project/preview/version" => new [] { version },
                "/v2/project/preview" => new { license = new { id = "MIT" } },
                _ => new { }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)), RequestMessage = request });
        }
        private static byte[] Jar()
        {
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(archive.CreateEntry("fabric.mod.json").Open()))
                writer.Write("""{"id":"preview_fixture","version":"2.0-beta.1","depends":{"minecraft":"1.21.x"}}""");
            return buffer.ToArray();
        }
    }

    private static IEnumerable<Button> Buttons(Control owner) => owner.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible);
    private static T Find<T>(Control owner, string name) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
    private static void Click(Control owner, string caption) =>
        Invoke(Buttons(owner).First(b => Equals(b.Content, caption) || AutomationProperties.GetName(b) == caption));
    private static void Invoke(Button button)
    {
        ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
        Pump();
    }
    private static void Wait(Func<bool> ready, string reason, int timeout = 12)
    {
        var end = DateTime.UtcNow.AddSeconds(timeout);
        while (!ready() && DateTime.UtcNow < end)
        {
            Pump();
            using var stop = new CancellationTokenSource(15);
            Dispatcher.UIThread.MainLoop(stop.Token);
        }
        Check(ready(), reason);
    }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Check(bool okay, string reason) { if (!okay) throw new Exception(reason); }
    private static void Capture(Window window, string? images, string name)
    {
        if (images == null) return;
        Directory.CreateDirectory(images);
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(Path.Combine(images, name + ".png"));
    }
}
