// SPDX-License-Identifier: MIT
using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;
using XGLauncher;

internal static class HotfixLayoutUiTests
{
    internal static void Run(string temp, string? images, bool live)
    {
        var root = Path.Combine(temp, live ? "hotfix-live" : "hotfix-layout");
        var store = new InstanceStore(root);
        var neo = new Instance(Guid.NewGuid(), "测试实例 · NeoForge", "1.21.1", "NeoForge", LoaderVersion: "21.1.235");
        var fabric = new Instance(Guid.NewGuid(), "Fabric 实例名称很长，开启右侧详情时也必须在侧栏截断", "1.20.1", "Fabric", LoaderVersion: "0.16.5");
        var vanilla = new Instance(Guid.NewGuid(), "原版实例", "1.21.1");
        foreach (var instance in new[] { neo, fabric, vanilla }) store.Save(instance);
        InstanceStore.WriteJson(Path.Combine(root, "official-versions.json"), new[]
        {
            new GameService.OfficialVersion("1.21.1", "release"), new GameService.OfficialVersion("1.20.1", "release"),
            new GameService.OfficialVersion("25w04a", "snapshot")
        });
        if (live)
        {
            var samplePath = Environment.GetEnvironmentVariable("XG_COMMON_MODS_DIR");
            if (samplePath != null && Directory.Exists(samplePath))
            {
                var mods = Path.Combine(store.GameDirectoryFor(neo), "mods");
                Directory.CreateDirectory(mods);
                foreach (var sample in Directory.GetFiles(samplePath, "*.jar")
                    .Where(file => Path.GetFileName(file).Contains("neoforge", StringComparison.OrdinalIgnoreCase)))
                    File.Copy(sample, Path.Combine(mods, Path.GetFileName(sample)));
            }
        }
        if (!live) CheckArtworkCache();
        using var wire = new CatalogWire();
        using var http = live ? new HttpClient() : new HttpClient(wire);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("XGLauncher/0.1.4 (UI verification)");
        var window = new MainWindow(root, new Modrinth(http), http, http);
        window.Show();
        Capture("hotfix3-home");
        Click("模组管理");
        var sidebar = Find<Grid>("FullSidebar");
        Check(!sidebar.GetVisualDescendants().OfType<UnifiedExpandableSelect>().Any(), "the sidebar still has an instance picker");
        var model = (LauncherModel)typeof(MainWindow).GetField("model", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        Check(Find<Border>("ModLaunchFooterFrame").IsVisible, "mod launch footer missing");
        var heading = Find<Grid>("ModPageHeading");
        var tabs = heading.GetVisualDescendants().OfType<SortableBar>().Single();
        Check(tabs.Children.OfType<Button>().Select(b => (b.Content?.ToString() ?? "").Split(' ')[0]).SequenceEqual(["在线下载", "已安装", "更新"]),
            "original tab order or captions changed");
        var installedTab = tabs.Children.OfType<Button>().Single(b => AutomationProperties.GetName(b) == "已安装模组");
        Wait(() => (installedTab.Content?.ToString() ?? "").Contains(live ? "(2)" : "(0)"), "installed count did not reflect the selected instance");
        Check(Find<TextBlock>("ModLaunchEnvironment").Text == "Minecraft 1.21.1  ·  NeoForge 21.1.235" &&
            Find<TextBlock>("ModLaunchMemory").Text?.Contains(neo.Memory.ToString()) == true, "footer does not use actual instance settings");
        Click("在线下载");
        var catalog = Find<CatalogSurface>("ModCatalog");
        Check(!window.GetVisualDescendants().Any(v => v is Control c && c.Name == "ModInstancePicker"), "instance selector remained");
        var filters = Find<SortableBar>("Sort_mods_filters");
        var version = filters.Children.OfType<UnifiedExpandableSelect>().Single(s => s.Title == "版本");
        var loader = filters.Children.OfType<UnifiedExpandableSelect>().Single(s => s.Title == "加载器");
        Check(Equals(version.SelectedItem, neo.Version) && Equals(loader.SelectedItem, neo.Loader), "instance defaults missing");
        var query = catalog.GetVisualDescendants().OfType<TextBox>().First();
        query.Text = live ? "" : "Layout";
        Click("搜索");
        Wait(() => catalog.Rows.Count >= 8, "catalogue request did not return real rows");
        var firstRow = catalog.Results.GetVisualDescendants().OfType<Border>().First(b => b.Name == "CatalogResultCard");
        Check(firstRow.BorderThickness == new Thickness(0, 0, 0, 1) && firstRow.Bounds.Height is >= 58 and <= 98,
            "list row lost compact separators");
        Check(Find<LucideIcon>("ModSearchIcon").IsVisible, "missing search icon");
        Wait(() => catalog.Results.GetVisualDescendants().OfType<StackPanel>().Where(x => x.Name == "ModPills")
            .Any(x => x.Children.OfType<Border>().Any(b => b.CornerRadius.TopLeft >= 10 && b.Child is TextBlock t &&
                (t.Text == "性能" || t.Text == "实用工具" || t.Text == "前置 API"))), "no data-backed category capsules");
        if (live)
        {
            Wait(() => catalog.Results.GetVisualDescendants().OfType<Image>().Count(i => i.Name == "CatalogProjectIcon" && i.Source != null) >= 3,
                "real Modrinth project icons did not render");
            Capture("hotfix3-live-online");
            version.Open();
            Pump();
            Capture("hotfix3-live-versions-open");
            version.Close();
            var install = catalog.GetVisualDescendants().OfType<Button>().First(button =>
                AutomationProperties.GetName(button)?.StartsWith("安装 ", StringComparison.Ordinal) == true);
            Invoke(install);
            Wait(() => window.OwnedWindows.OfType<LauncherDialog>().Any(d => d.Name == "ModInstallTargetDialog"), "live target selection");
            var dialog = window.OwnedWindows.OfType<LauncherDialog>().Single(d => d.Name == "ModInstallTargetDialog");
            var targets = dialog.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ModInstallTargetRow").ToArray();
            Check(targets.Length == 3 && targets.Any(button => button.IsEnabled) &&
                targets.Any(button => !button.IsEnabled && AutomationProperties.GetName(button) == vanilla.Name), "live compatibility choice");
            if (images != null)
            {
                using var shot = dialog.CaptureRenderedFrame();
                shot!.Save(Path.Combine(images, "hotfix3-live-target.png"));
            }
            dialog.Close();
            Pump();
            Click("网格视图");
            Wait(() => Tiles() >= 2 && catalog.Results.GetVisualDescendants().OfType<Image>()
                .Count(i => i.Name == "CatalogProjectIcon" && i.Source != null) >= 3, "real icons did not render in grid view");
            Capture("hotfix3-live-grid");
            Click("列表视图");
            Wait(() => Tiles() == 0, "live list mode");
            var first = catalog.Results.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b)?.StartsWith("查看 ") == true);
            Invoke(first);
            Wait(() => catalog.IsDetailOpen && first.IsEnabled &&
                catalog.Details.GetVisualDescendants().OfType<TextBlock>()
                    .Any(label => label.Text?.StartsWith("许可证", StringComparison.Ordinal) == true), "live project details");
            var detailFrame = catalog.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "CatalogDetailsFrame");
            Wait(() => detailFrame.RenderTransform is not Avalonia.Media.TranslateTransform t ||
                Math.Abs(t.X) < 0.5, "detail animation did not finish");
            Pump();
            Capture("hotfix3-live-details");
            Click("关闭详情");
            Click("已安装模组");
            Wait(() => Find<ListBox>("VirtualInstalledMods").ItemCount > 0, "live samples were not scanned");
            Wait(() => Find<ListBox>("VirtualInstalledMods").GetVisualDescendants().OfType<Image>().Any(i => i.Source != null),
                "a real local JAR icon did not render");
            Capture("hotfix3-live-installed");
            Click("模组更新");
            Wait(() => Find<Grid>("ModUpdatesSurface").IsVisible, "updates tab did not open");
            Capture("hotfix3-live-updates");
            Click("在线下载");
            window.Width = 620;
            Pump();
            Capture("hotfix3-live-narrow");
            window.Width = 1420;
            window.WindowState = WindowState.Maximized;
            Pump();
            Capture("hotfix3-live-maximized-headless");
            window.WindowState = WindowState.Normal;
            Click("个人游玩");
            Capture("hotfix3-personal");
            Click("切换精简模式");
            Pump();
            Capture("hotfix3-compact");
            window.Close(); Pump();
            Console.WriteLine("PASS hotfix live HTTP Modrinth projects and CDN icons in list, grid, and details; actual installed JAR icon");
            return;
        }

        Check(wire.LastQuery.Contains("versions:1.21.1", StringComparison.Ordinal) &&
            wire.LastQuery.Contains("categories:neoforge", StringComparison.Ordinal), "outbound default facets do not match target");
        var searches = wire.Searches;
        Click("网格视图");
        Wait(() => Tiles() >= 2 && catalog.Results.ItemCount < catalog.Rows.Count, "virtualized grid not used");
        Capture("hotfix-fixture-grid");
        Click("列表视图");
        Wait(() => Tiles() == 0 && catalog.Results.ItemCount == catalog.Rows.Count, "list did not restore");
        Check(wire.Searches == searches && query.Text == "Layout", "view toggle reissued search or changed query");
        Click("清空搜索");
        Check(string.IsNullOrEmpty(query.Text), "clear action did not clear text");
        query.Text = "Layout";
        Click("搜索");
        Wait(() => catalog.Rows.Count == 18, "new search did not settle after clearing");
        version.SelectedItem = "1.20.1";
        loader.SelectedItem = "Fabric";
        Wait(() => wire.LastQuery.Contains("versions:1.20.1", StringComparison.Ordinal) &&
            wire.LastQuery.Contains("categories:fabric", StringComparison.Ordinal) && catalog.Rows.Count > 0, "browse facets not applied");
        Check(model.Selected?.Id == neo.Id, "changing browse filters moved installed target");
        var detailButton = catalog.Results.GetVisualDescendants().OfType<Button>()
            .First(b => AutomationProperties.GetName(b) == "查看 Layout 0 详情");
        Invoke(detailButton);
        Wait(() => catalog.Details.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => (t.Text ?? "").Contains("浏览筛选与当前实例环境不同", StringComparison.Ordinal)), "browse/target distinction not displayed");
        Click("关闭详情");
        window.Width = 575;
        Pump();
        var visible = filters.Children.Where(c => c.IsVisible).ToArray();
        Check(visible.Length == 3 && visible.Max(c => c.Bounds.Top) - visible.Min(c => c.Bounds.Top) <= 1,
            "narrow filter toolbar wrapped or overflow did not collapse the fixed source");
        Check(filters.Bounds.Height <= 42 && Find<Grid>("ModFilterRow").Bounds.Height <= 42, "filter area uses multiple lines");
        Capture("hotfix-fixture-narrow");
        window.Width = 1400;
        window.WindowState = WindowState.Maximized;
        Pump();
        Check(filters.Children.Count(c => c.IsVisible) == 4, "the full filter row did not return at wide width");
        Capture("hotfix-fixture-maximized-headless");
        window.WindowState = WindowState.Normal;
        model.Selected = fabric;
        Click("首页"); Click("模组管理");
        Pump();
        catalog = Find<CatalogSurface>("ModCatalog");
        filters = Find<SortableBar>("Sort_mods_filters");
        version = filters.Children.OfType<UnifiedExpandableSelect>().Single(s => s.Title == "版本");
        loader = filters.Children.OfType<UnifiedExpandableSelect>().Single(s => s.Title == "加载器");
        Check(Equals(version.SelectedItem, fabric.Version) && Equals(loader.SelectedItem, fabric.Loader), "switch reused another instance's browse filters");
        model.Selected = vanilla;
        Click("首页"); Click("模组管理");
        Pump();
        filters = Find<SortableBar>("Sort_mods_filters");
        loader = filters.Children.OfType<UnifiedExpandableSelect>().Single(s => s.Title == "加载器");
        Check(Equals(loader.SelectedItem, "全部"), "vanilla target invented a mod loader");
        Check(Find<TextBlock>("ModLaunchEnvironment").Text == "Minecraft 1.21.1", "vanilla footer exposes a nonexistent loader");
        window.Close(); Pump();
        Console.WriteLine("PASS hotfix layout: six-item sidebar, original tabs, fixed footer, single-row filters, list/grid virtualization, browse/target independence and vanilla handling");

        int Tiles() => catalog.Results.GetVisualDescendants().OfType<Grid>().Count(g => g.Name == "ModTileRow");
        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
        void Click(string name)
        {
            var button = window.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible &&
                (Equals(b.Content, name) || AutomationProperties.GetName(b) == name));
            Invoke(button);
        }
        void Invoke(Button button)
        {
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            Pump();
        }
        void Capture(string name)
        {
            if (images == null) return;
            Directory.CreateDirectory(images);
            using var frame = window.CaptureRenderedFrame();
            frame!.Save(Path.Combine(images, name + ".png"));
        }
    }

    private static void CheckArtworkCache()
    {
        using var source = new SkiaSharp.SKBitmap(120, 60);
        source.Erase(SkiaSharp.SKColors.Purple);
        using var png = source.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var wire = new ArtworkWire(png.ToArray());
        using var http = new HttpClient(wire);
        var icons = new CatalogIcons(http, _ => { });
        var check = TestAsync();
        Wait(() => check.IsCompleted, "artwork cache test timed out");
        check.GetAwaiter().GetResult();
        Console.WriteLine("PASS Modrinth icon size/aspect, positive and missing CDN cache, and coalesced project artwork metadata");

        async Task TestAsync()
        {
            const string url = "https://cdn.modrinth.com/data/fixture/icon.png";
            using var first = await icons.LoadAsync(url, default);
            using var repeat = await icons.LoadAsync(url, default);
            Check(first?.PixelSize == new PixelSize(68, 34) && repeat?.PixelSize == first.PixelSize && wire.Downloads == 1,
                "icon dimensions or positive cache incorrect");
            Check(await icons.LoadAsync(url + "/missing", default) == null &&
                await icons.LoadAsync(url + "/missing", default) == null && wire.Downloads == 2, "missing CDN icons are not cached");
            var catalog = new Modrinth(http);
            var locations = await Task.WhenAll(catalog.ProjectIconAsync("fixture", default), catalog.ProjectIconAsync("fixture", default));
            Check(locations.All(x => x == url) && wire.Lookups == 1, "project icon metadata was requested twice");
        }
    }

    private sealed class ArtworkWire(byte[] image) : HttpMessageHandler
    {
        internal int Downloads;
        internal int Lookups;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.modrinth.com")
            {
                Lookups++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"icon_url\":\"https://cdn.modrinth.com/data/fixture/icon.png\"}")
                });
            }
            Downloads++;
            return Task.FromResult(uri.AbsolutePath.EndsWith("/missing", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) });
        }
    }

    private sealed class CatalogWire : HttpMessageHandler
    {
        internal string LastQuery = "";
        internal int Searches;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/v2/search") { LastQuery = Uri.UnescapeDataString(uri.Query); Searches++; }
            object data = uri.AbsolutePath == "/v2/search" ? new
            {
                hits = Enumerable.Range(0, 18).Select(i => new { project_id = $"layout{i}", slug = $"layout{i}", title = $"Layout {i}",
                    description = "Fixture with a long description for truncation", downloads = 20, categories = new[] { "neoforge", "fabric", "optimization" }, display_categories = new[] { "optimization" }, versions = new[] { "1.21.1" } }),
                total_hits = 18
            } : uri.AbsolutePath.EndsWith("/version", StringComparison.Ordinal) ? Array.Empty<object>() : new { license = new { id = "MIT" } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { RequestMessage = request, Content = new StringContent(JsonSerializer.Serialize(data)) });
        }
    }

    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Wait(Func<bool> condition, string message)
    {
        var end = DateTime.UtcNow.AddSeconds(24);
        while (!condition() && DateTime.UtcNow < end) { Pump(); Thread.Sleep(10); }
        Check(condition(), message);
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
