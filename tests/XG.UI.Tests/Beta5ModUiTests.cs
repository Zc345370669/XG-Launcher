// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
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

internal static class Beta5ModUiTests
{
    internal static void Run(string root, string? screenshots)
    {
        root = Path.Combine(root, "beta5-list");
        var store = new InstanceStore(root);
        var fabric = new Instance(Guid.NewGuid(), "A Shared Fabric", "1.21.1", "Fabric", LoaderVersion: "0.16.4");
        var neoforge = fabric with { Id = Guid.NewGuid(), Name = "B Shared NeoForge", Loader = "NeoForge", LoaderVersion = "21.1.8",
            ReferencedGameDirectory = store.DirectoryFor(fabric) };
        var forge = fabric with { Id = Guid.NewGuid(), Name = "C Forge", Loader = "Forge", LoaderVersion = "52.0.1" };
        var quilt = fabric with { Id = Guid.NewGuid(), Name = "D Quilt", Loader = "Quilt", LoaderVersion = "0.26.0" };
        var same = fabric with { Id = Guid.NewGuid(), Name = "E Independent Fabric" };
        var tiny = fabric with { Id = Guid.NewGuid(), Name = "F Tiny Fabric" };
        var ten = fabric with { Id = Guid.NewGuid(), Name = "G Ten Fabric" };
        var remainder = fabric with { Id = Guid.NewGuid(), Name = "H Remainder Fabric" };
        foreach (var entry in new[] { fabric, neoforge, forge, quilt, same, tiny, ten, remainder }) store.Save(entry);
        Fill(fabric, 99); Fill(forge, 300); Fill(quilt, 500);
        Fill(same, 50); Fill(tiny, 1); Fill(ten, 10); Fill(remainder, 39);
        var old = Path.Combine(store.GameDirectoryFor(fabric), "mods", "disabled.jar.disabled");
        using (var archive = ZipFile.Open(old, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("fabric.mod.json").Open()))
            writer.Write("""{"id":"disabled","version":"1.0","depends":{"minecraft":"1.21.x"}}""");
        using var transport = new ModWire();
        using var http = new HttpClient(transport);
        var window = new MainWindow(root, new Modrinth(http), http, http);
        window.Show();
        Click("模组管理");
        Wait(() => Group(fabric).List.ItemCount == 100, "initial shared directory size");
        Wait(() => Buttons().Any(button => Equals(button.Content, "已安装 (1000)")), "shared paths were counted twice");
        Check(Groups().Length == 8 && Group(fabric).List.IsAttachedToVisualTree() && !Group(same).List.IsAttachedToVisualTree(),
            "first effective group or separate same-version group missing");
        Wait(() => Summary("共享 mods 目录"), "shared folder did not appear in UI");
        Shoot("hotfix3-group-single");
        ClickGroup(fabric);
        Check(Groups().All(group => !group.List.IsAttachedToVisualTree()), "collapsed groups kept visual lists");
        Shoot("hotfix3-groups-collapsed");
        ClickGroup(fabric); ClickGroup(neoforge);
        Wait(() => Group(neoforge).List.ItemCount == 100 && Group(neoforge).List.IsAttachedToVisualTree(), "shared instance view");
        Check(Group(same).List.ItemCount == 50, "same-version instance was merged");
        ClickGroup(neoforge);
        ClickGroup(forge);
        CheckVirtual(forge, 300);
        window.Height = 910; Pump();
        Shoot("hotfix3-groups-multiple-list");
        var firstScroll = (ScrollViewer)Group(fabric).List.Scroll!;
        var secondScroll = (ScrollViewer)Group(forge).List.Scroll!;
        firstScroll.Offset = new Vector(0, 430); Pump();
        Check(firstScroll.Offset.Y > 100 && secondScroll.Offset.Y == 0, "group offsets are not independent");
        var outer = Find<ScrollViewer>("ModGroupsScroll");
        Group(fabric).Header.BringIntoView(); Pump();
        outer.Offset = default;
        firstScroll.Offset = default;
        Pump();
        var wheelPoint = firstScroll.TranslatePoint(new Point(120, 80), window)!.Value;
        window.MouseWheel(wheelPoint, new Vector(0, -1)); Pump();
        Check(firstScroll.Offset.Y > 0 && outer.Offset.Y == 0 && secondScroll.Offset.Y == 0, "wheel did not stay in the inner viewport");
        firstScroll.Offset = new Vector(0, firstScroll.Extent.Height);
        Pump();
        window.MouseWheel(wheelPoint, new Vector(0, -2)); Pump();
        Check(outer.Offset.Y > 0 && secondScroll.Offset.Y == 0, "wheel did not reach outer viewport at inner boundary");
        firstScroll.Offset = new Vector(0, 430);
        Pump();
        var initialOffset = firstScroll.Offset.Y;
        ClickGroup(fabric); ClickGroup(fabric);
        Wait(() => ((ScrollViewer)Group(fabric).List.Scroll!).Offset.Y > 100, "collapse did not restore offset");
        Check(Math.Abs(((ScrollViewer)Group(fabric).List.Scroll!).Offset.Y - initialOffset) < 50, "restored offset drifted");
        ClickGroup(fabric); ClickGroup(forge); ClickGroup(quilt);
        CheckVirtual(quilt, 500);
        var list = Group(quilt).List;
        foreach (var width in new[] { 1130, 760, 580, 520, 1230, 520 })
        {
            window.Width = width; Pump();
            foreach (var card in Cards(quilt))
                Check(card.TranslatePoint(new Point(card.Bounds.Width, 0), Group(quilt)) is { } right &&
                    right.X <= Group(quilt).Bounds.Width && card.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.IsEffectivelyVisible).All(button => button.TranslatePoint(new Point(button.Bounds.Width, 0), card)
                    is { } edge && edge.X <= card.Bounds.Width + .1), "narrow row actions clipped");
        }
        window.Height = 395; Pump();
        Group(quilt).BringIntoView(); Pump();
        Check(list.Bounds.Height <= Find<ScrollViewer>("ModGroupsScroll").Viewport.Height + .1,
            "max group viewport did not shrink at the minimum window size");
        Shoot("hotfix3-group-minimum-500");
        list.ScrollIntoView(499);
        Wait(() => Cards(quilt).SelectMany(card => card.GetVisualDescendants().OfType<TextBlock>())
            .Any(text => text.Text?.Contains("0499") == true), "last virtualized row could not scroll into view");
        window.Height = 910; Pump();
        ClickGroup(quilt);
        ClickGroup(tiny);
        var small = Group(tiny).List;
        Check(small.Bounds.Height < small.MaxHeight && ((ScrollViewer)small.Scroll!).Extent.Height <=
            ((ScrollViewer)small.Scroll!).Viewport.Height + 1, "one item group should shrink without scrollbar");
        ClickGroup(ten);
        Check(Group(ten).List.ItemCount == 10, "ten item classification");
        ClickGroup(same);
        CheckVirtual(same, 50);
        window.Width = 1270; Pump();
        Click("网格视图");
        Wait(() => Group(same).List.ItemCount < 50, "grid did not form columns within the group viewport");
        Shoot("hotfix3-groups-grid");
        window.WindowState = WindowState.Maximized; Pump();
        Shoot("hotfix3-groups-maximized");
        window.WindowState = WindowState.Normal;
        window.Width = 520; Pump();
        Wait(() => Group(same).List.ItemCount == 50, "grid did not shrink to one column");
        Check(Cards(same).All(card => card.Bounds.Width <= Group(same).List.Bounds.Width), "narrow tiles overflowed");
        Shoot("hotfix3-groups-narrow-grid");
        Click("列表视图");
        ClickGroup(tiny); ClickGroup(ten); ClickGroup(same);
        var input = window.GetVisualDescendants().OfType<TextBox>().First(box => box.Watermark == "搜索已安装模组");
        input.Text = "mod-0049";
        Wait(() => Groups().Count(group => group.IsVisible) == 5, "search did not include all instance groups");
        Check(Group(quilt).List.ItemCount == 1 && Group(quilt).List.IsAttachedToVisualTree() && !Group(tiny).IsVisible,
            "search results did not expand or hide matching categories");
        Shoot("hotfix3-group-search");
        input.Text = "";
        Wait(() => Groups().All(group => group.IsVisible && !group.List.IsAttachedToVisualTree()), "search changed saved expansion");
        ClickGroup(fabric);
        Find<UnifiedExpandableSelect>("InstalledModStatusFilter").SelectedIndex = 2;
        Wait(() => Group(fabric).List.ItemCount == 1, "disabled filter excluded the disabled file");
        Check(File.Exists(old), "viewing groups mutated a disabled file");
        var sharedFolder = Path.GetDirectoryName(old)!;
        var external = Path.Combine(sharedFolder, "filewatch-external.jar");
        File.Copy(Path.Combine(sharedFolder, "mod-0000.jar"), external);
        Wait(() => Buttons().Any(button => Equals(button.Content, "已安装 (1001)")), "external file add did not refresh total");
        File.Delete(external);
        Wait(() => Buttons().Any(button => Equals(button.Content, "已安装 (1000)")), "external file removal did not refresh shared total");
        window.Width = 980;
        Click("在线下载");
        var catalog = Find<CatalogSurface>("ModCatalog");
        catalog.GetVisualDescendants().OfType<TextBox>().First().Text = "Preview";
        Click("搜索");
        Wait(() => catalog.Rows.Count == 1, "preview search");
        Click("查看 Preview 详情");
        Wait(() => catalog.GetVisualDescendants().OfType<UnifiedExpandableSelect>().Any(s => s.Title == "项目版本"), "version picker");
        var version = catalog.GetVisualDescendants().OfType<UnifiedExpandableSelect>().Single(s => s.Title == "项目版本");
        Check(version.SelectedItem is ProjectVersion { Channel: ModChannel.Release }, "project picker did not default to Release");
        version.BringIntoView(); Pump();
        version.Open(); Pump();
        Click("Beta");
        var choices = window.GetVisualDescendants().OfType<ListBox>().Single(l => l != catalog.Results && l.ItemsSource?.Cast<object>().Any() == true);
        Check(choices.ItemsSource!.Cast<ProjectVersion>().Single().Channel == ModChannel.Beta, "manual Beta filter");
        Click("Alpha");
        var alpha = choices.ItemsSource!.Cast<ProjectVersion>().Single();
        Check(alpha.Channel == ModChannel.Alpha, "manual Alpha filter");
        version.SelectedItem = alpha;
        version.Close();
        Wait(() => Summary("Alpha ·"), "manual choice did not show release channel");
        Check(transport.Downloads == 0, "merely viewing versions downloaded a JAR");
        window.Close(); Pump();
        window = new MainWindow(root, new Modrinth(http), http, http);
        window.Show(); Click("模组管理");
        Wait(() => Group(fabric).List.ItemCount == 1 && Group(fabric).List.IsAttachedToVisualTree() &&
            Find<UnifiedExpandableSelect>("InstalledModStatusFilter").SelectedIndex == 2,
            "filter was not persisted across launcher restart");
        window.Close(); Pump();
        Console.WriteLine("PASS hotfix.3 real Avalonia 1000 unique JARs in eight groups, shared count, separate same-version profiles, collapse, wheel chaining and scroll restoration, directory watcher refresh, 1/10/50/100/300/500 rows, grid resizing, search, restart and preview channels");
        return;

        void Fill(Instance instance, int count)
        {
            var dir = Path.Combine(store.GameDirectoryFor(instance), "mods");
            Directory.CreateDirectory(dir);
            for (var i = 0; i < count; i++)
            {
                var name = $"mod-{i:0000}";
                using var archive = ZipFile.Open(Path.Combine(dir, name + ".jar"), ZipArchiveMode.Create);
                var display = name + " " + new string('x', 180);
                var version = i == 0 ? "1.0+" + new string('v', 126) : "1.0";
                var path = instance.Loader switch { "Forge" => "META-INF/mods.toml", "Quilt" => "quilt.mod.json", _ => "fabric.mod.json" };
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(instance.Loader switch
                {
                    "Forge" => $"[[mods]]\nmodId='{name.Replace('-', '_')}'\nversion='{version}'\ndisplayName='{display}'\n",
                    "Quilt" => JsonSerializer.Serialize(new { quilt_loader = new { id = name.Replace('-', '_'), version, metadata = new { name = display } } }),
                    _ => JsonSerializer.Serialize(new { id = name.Replace('-', '_'), version, name = display })
                });
            }
        }
        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        ModInstanceGroup[] Groups() => window.GetVisualDescendants().OfType<ModInstanceGroup>().ToArray();
        ModInstanceGroup Group(Instance instance) => Groups().Single(group => group.Instance.Id == instance.Id);
        Button[] Buttons() => window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToArray();
        Border[] Cards(Instance instance) => Group(instance).List.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "InstalledModCard").ToArray();
        void CheckVirtual(Instance instance, int count)
        {
            Group(instance).BringIntoView();
            Wait(() => Group(instance).List.ItemCount == count && Cards(instance).Length is > 0 and < 45,
                $"{count} rows were not virtualized");
        }
        bool Summary(string text) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(text) == true);
        void ClickGroup(Instance instance) => Click(instance.Name);
        void Click(string name)
        {
            var button = window.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible &&
                (Equals(b.Content, name) || AutomationProperties.GetName(b) == name));
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            Pump();
        }
        void Shoot(string name)
        {
            if (screenshots == null) return;
            Directory.CreateDirectory(screenshots);
            using var image = window.CaptureRenderedFrame();
            image!.Save(Path.Combine(screenshots, name + ".png"));
        }
    }

    private sealed class ModWire : HttpMessageHandler
    {
        internal int HashRequests;
        internal int Downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "cdn.modrinth.com") Interlocked.Increment(ref Downloads);
            if (uri.AbsolutePath == "/v2/version_files") Interlocked.Increment(ref HashRequests);
            object Version(string id, string type) => new
            {
                id, project_id = "preview", version_type = type, version_number = "1.0-" + type,
                game_versions = new[] { "1.21.1" }, loaders = new[] { "fabric" },
                files = new[] { new { filename = id + ".jar", size = 3, url = "https://cdn.modrinth.com/" + id,
                    primary = true, hashes = new { sha512 = new string('b', 128) } } }
            };
            object data = uri.AbsolutePath switch
            {
                "/v2/project/preview/version" => new[] { Version("a", "alpha"), Version("b", "beta"), Version("r", "release") },
                "/v2/search" => new { hits = new[] { new { project_id = "preview", slug = "preview", title = "Preview",
                    description = "Release filter fixture", downloads = 1, categories = new[] { "fabric" }, versions = new[] { "1.21.1" } } }, total_hits = 1 },
                _ => new { }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)), RequestMessage = request });
        }
    }

    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Wait(Func<bool> found, string message)
    {
        var end = DateTime.UtcNow.AddSeconds(9);
        while (!found() && DateTime.UtcNow < end)
        {
            Pump();
            using var pause = new CancellationTokenSource(12);
            Dispatcher.UIThread.MainLoop(pause.Token);
        }
        Check(found(), message);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
