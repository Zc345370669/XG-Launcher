// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XG.Core;

namespace XGLauncher;

public sealed partial class MainWindow
{
    private CatalogIcons? catalogIcons;
    private readonly CancellationTokenSource catalogLifetime = new();
    private static readonly HttpClient IconClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private CatalogSurface? modsOnline;
    private CatalogSurface? packsOnline;
    private string? onlineModContext;
    private static readonly string[] EnabledCatalogSources = ["Modrinth"];
    private static readonly Dictionary<string, string> ChineseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sodium"] = "钠", ["lithium"] = "锂", ["iris"] = "鸢尾花光影",
        ["jei"] = "JEI 物品管理器", ["fabric-api"] = "Fabric API",
        ["create"] = "机械动力", ["appleskin"] = "苹果皮", ["jade"] = "玉",
        ["journeymap"] = "旅行地图", ["alexs-mobs"] = "Alex 的生物"
    };

    private CatalogSurface OnlineCatalog(bool pack)
    {
        ref var stored = ref (pack ? ref packsOnline : ref modsOnline);
        var context = pack ? null : (model.Selected is { } instance ? CheckKey(instance) : "") + ModInstanceRoster() + "|" + Localizer.Language;
        if (stored == null || !pack && onlineModContext != context)
        {
            if (!pack) onlineModContext = context;
            stored = CreateCatalog(pack);
        }
        return stored;
    }

    /// <summary>
    /// 建立Modrinth目录视图；查询世代、取消和分页防止迟到结果覆盖最新筛选。
    /// </summary>
    private CatalogSurface CreateCatalog(bool pack)
    {
        var query = Input(pack ? "搜索整合包或项目 ID" : "搜索模组名称、作者或 Mod ID…");
        var owner = pack ? null : model.Selected;
        var saved = owner == null ? null : ModViewPreferences.Online.GetValueOrDefault(owner.Id);
        query.Text = saved?.Search ?? "";
        var customEnvironment = saved?.CustomEnvironment == true;
        var defaultGame = owner?.Version ?? "全部";
        var loaderChoices = new[] { "全部", "NeoForge", "Forge", "Fabric", "Quilt" };
        var defaultLoader = Math.Max(0, Array.IndexOf(loaderChoices, owner?.Loader));
        var applyingEnvironment = false;
        var versionPicker = new MinecraftVersionPicker("版本", true);
        versionPicker.Update(model.Game.CachedVersions(), customEnvironment ? saved?.Version : defaultGame);
        var game = versionPicker.Select;
        var choice = Picker(loaderChoices, customEnvironment ? Math.Clamp(saved!.Loader, 0, 4) : defaultLoader, "加载器");
        var source = new UnifiedExpandableSelect { ItemsSource = EnabledCatalogSources, Title = "来源",
            FixedSelection = EnabledCatalogSources.Length == 1, AutoContentWidth = true, PopupMinimumWidth = 170 };
        source.SelectedIndex = 0;

        var order = Picker(["相关性最高", "下载量最多", "更新时间最新"], Math.Clamp(saved?.Sort ?? 0, 0, 2), "排序");
        string[] sortKeys = ["relevance", "downloads", "updated"];
        var category = Picker(["全部", "科技", "冒险", "武器战斗", "建筑装饰", "生物", "性能", "世界生成", "HUD", "前置 API"], Math.Clamp(saved?.Category ?? 0, 0, 9), "分类");
        string[] categoryKeys = ["", "technology", "adventure", "equipment", "decoration", "mobs", "optimization", "worldgen", "utility", "library"];
        (string Id, Control Item)[] filterItems =
            [("version", game), ("loader", choice), ("source", source), ("sort", order), ("category", category)];
        if (!pack) filterItems = filterItems.Where(filter => filter.Id != "category").ToArray();
        foreach (var filter in filterItems.Select(p => (UnifiedExpandableSelect)p.Item))
        {
            filter.AutoContentWidth = pack; filter.MinWidth = pack ? 100 : 0; filter.PopupMinimumWidth = 170;
            if (pack) filter.Margin = new(0, 0, 6, 5);
            else filter.ClosedCornerRadius = 17;
        }
        var filters = new SortableBar((pack ? "packs" : "mods") + ".filters", bars, filterItems)
            { ItemSpacing = pack ? 6 : 4, LineSpacing = pack ? 6 : 0, FitSingleRow = !pack };
        var detail = Column();
        CatalogSurface surface = null!;
        Guid? detailTarget = model.Selected?.Id;
        CancellationTokenSource? detailJob = null;
        var detailGeneration = 0;
        var searchGeneration = 0;
        CancellationTokenSource? searchJob = null;
        (string Query, string Game, string Loader, string Category, string Sort)? request = null;
        const int pageSize = 30;
        var offset = 0;
        var more = false;
        var failed = false;
        var resumeOnAttach = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void CloseDetails()
        {
            detailGeneration++;
            detailJob?.Cancel();
            detailJob = null;
            surface.SetDetails(false);
            surface.Results.SelectedIndex = -1;
            detail.Children.Clear();
        }
        var close = Action("关闭", () => { CloseDetails(); return Task.CompletedTask; });
        close.Content = new LucideIcon("x", 14); ToolTip.SetTip(close,"关闭");
        close.Name = "CatalogDetailClose";
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new(0, 0, 0, 8);
        AutomationProperties.SetName(close, "关闭详情");

        var search = new Button { Content = "搜索", Background = ThemePalette.Accent, Foreground = ThemePalette.OnAccent, Padding = new(14, 8) };
        search.Click += async (_, _) => await SearchAsync();
        query.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && search.IsEnabled) search.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        };
        var advanced = Action("更多筛选", () => Task.CompletedTask);
        advanced.Name = "ModAdvancedFilters";
        var searchBar = pack ? ModSearchRow(query, search) : ModSearchRow(ModSearchBox(query, search), advanced);
        if (!pack)
        {
            AutomationProperties.SetName(search, "搜索");
            ToolTip.SetTip(search, "搜索");
        }
        if (pack) searchBar.ColumnSpacing = 8;
        var header = pack ? Column(Label("整合包", 22, true), Tabs("packs", PackTabs, packTab, i => packTab = i)) : ModHeading();
        header.Children.Add(searchBar);
        var filterHost = new Border();
        var detailHeader = (Control)close;
        if (!pack)
        {
            var detailLabel = SingleLine("模组详情", 15, true);
            detailLabel.VerticalAlignment = VerticalAlignment.Center;
            detailHeader = ModSearchRow(detailLabel, close);
        }
        surface = new CatalogSurface(header, pack ? filters : filterHost, detailHeader, detail, alignDetailWithHeader: !pack);
        if (!pack)
        {
            var advancedText = Label("更多筛选", 12, true);
            advancedText.VerticalAlignment = VerticalAlignment.Center;
            advanced.Content = Row(new LucideIcon("list-filter", 16) { VerticalAlignment = VerticalAlignment.Center }, advancedText);
            advanced.Height = 33;
            advanced.Padding = new(8, 0);
            advanced.HorizontalContentAlignment = HorizontalAlignment.Center;
            advanced.VerticalContentAlignment = VerticalAlignment.Center;
            searchBar.SizeChanged += (_, e) => advancedText.IsVisible = e.NewSize.Width >= 465;
            AutomationProperties.SetName(advanced, "更多筛选");
            ToolTip.SetTip(advanced, "更多筛选");
            var options = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
            var reset = new MenuItem { Header = Localizer.Text("使用当前实例筛选"), IsEnabled = owner != null };
            reset.Click += async (_, _) =>
            {
                applyingEnvironment = true;
                customEnvironment = false;
                game.SelectedItem = defaultGame;
                choice.SelectedIndex = defaultLoader;
                applyingEnvironment = false;
                await SearchAsync();
            };
            options.Items.Add(reset);
            var classes = new MenuItem { Header = Localizer.Text("分类") };
            foreach (var (name, index) in category.ItemsSource!.Cast<string>().Select((name, index) => (name, index)))
            {
                var item = new MenuItem { Header = Localizer.Text(name) };
                item.Click += (_, _) => category.SelectedIndex = index;
                classes.Items.Add(item);
            }
            options.Items.Add(classes);
            options.Items.Add(new MenuItem { Header = "Modrinth", IsEnabled = false });
            options.Opening += (_, _) =>
            {
                for (var i = 0; i < classes.Items.Count; i++)
                    ((MenuItem)classes.Items[i]!).Icon = i == category.SelectedIndex ? new LucideIcon("check", 13) : null;
            };
            advanced.ContextMenu = options;
            advanced.Click += (_, _) => options.Open(advanced);
            filterHost.Child = ModFilterRow(filters, ModViewSwitch(surface.Presentation));
            filterHost.SizeChanged += (_, e) => source.IsVisible = e.NewSize.Width >= 485;
        }
        surface.Name = pack ? "PackCatalog" : "ModCatalog";
        var initialSearch = saved?.Search.Length > 0 || owner is { Loader: not "原版" };
        surface.AttachedToVisualTree += (_, _) =>
        {
            if (initialSearch)
            {
                initialSearch = false;
                Dispatcher.UIThread.Post(() => _ = SearchAsync(), DispatcherPriority.Background);
            }
            if (!pack && surface.IsDetailOpen && detailTarget != model.Selected?.Id) CloseDetails();
            if (resumeOnAttach)
            {
                resumeOnAttach = false;
                Dispatcher.UIThread.Post(() => _ = LoadPageAsync(), DispatcherPriority.Background);
            }
        };
        surface.SetFeedback(Label(pack ? "搜索 Modrinth 整合包" : "搜索 Modrinth 模组"));
        surface.DetachedFromVisualTree += (_, _) =>
        {
            resumeOnAttach = searchJob != null && request != null;
            searchJob?.Cancel();
            searchJob = null;
            if (detailJob != null) CloseDetails();
            searchGeneration++;
        };

        surface.NearEnd += () => { if (!failed) _ = LoadPageAsync(); };
        query.TextChanged += async (_, _) => await SearchAsync(debounce: true);
        foreach (var filter in new[] { game, choice, source, order, category })
            filter.SelectionChanged += async (_, _) =>
            {
                if (applyingEnvironment) return;
                if (!pack && (filter == game || filter == choice)) customEnvironment = true;
                await SearchAsync();
            };
        game.Opening += async (_, _) =>
        {
            if (game.IsLoading) return;
            game.IsLoading = true;
            try
            {
                var versions = await model.Game.OfficialVersionsAsync(token: catalogLifetime.Token);
                applyingEnvironment = true;
                try { versionPicker.Update(versions); }
                finally { applyingEnvironment = false; }
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
            { CatalogDiagnostic("catalog-versions: " + error.GetType().Name); }
            finally { game.IsLoading = false; }
        };
        return surface;

        Task SearchAsync(bool debounce = false)
        {
            searchGeneration++;
            searchJob?.Cancel();
            searchJob = null;
            failed = false;
            resumeOnAttach = false;
            CloseDetails();
            surface.Rows.Clear();
            seen.Clear();
            offset = 0;
            more = false;
            request = null;
            var value = query.Text?.Trim() ?? "";
            if (owner != null && surface.IsAttachedToVisualTree() && model.Selected?.Id == owner.Id)
            {
                var state = new OnlinePreferences(value, game.SelectedItem as string ?? "全部",
                    choice.SelectedIndex, order.SelectedIndex, category.SelectedIndex, customEnvironment);
                if (ModViewPreferences.Online.GetValueOrDefault(owner.Id) != state)
                {
                    ModViewPreferences.Online[owner.Id] = state;
                    SaveModViews();
                }
            }
            var gameVersion = game.SelectedIndex > 0 ? (string)game.SelectedItem! : "";
            var loaderFilterValue = choice.SelectedIndex > 0 ? (string)choice.SelectedItem! : "";
            if (source.SelectedItem is string platform && platform is "CurseForge 原站" or "MC百科原站")
            {
                var link = platform == "CurseForge 原站" ? ("CurseForge 原站", "https://www.curseforge.com/minecraft") :
                    ("MC百科原站", "https://search.mcmod.cn/s?key=" + Uri.EscapeDataString(value));
                surface.SetFeedback(Link(link.Item1, link.Item2));
                return Task.CompletedTask;
            }

            request = (value, gameVersion, loaderFilterValue, categoryKeys[Math.Max(0, category.SelectedIndex)],
                sortKeys[Math.Max(0, order.SelectedIndex)]);
            more = true;
            return LoadPageAsync(debounce);
        }

        async Task LoadPageAsync(bool debounce = false)
        {
            if (!more || searchJob != null || request is not { } selected || catalogLifetime.IsCancellationRequested) return;
            var generation = searchGeneration;
            var next = offset;
            using var job = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            job.CancelAfter(TimeSpan.FromSeconds(25));
            searchJob = job;
            failed = false;
            surface.SetFeedback(Label(next == 0 ? "正在搜索…" : "正在加载更多内容…"));
            try
            {
                if (debounce) await Task.Delay(350, job.Token);
                var page = await model.Mods.SearchPageAsync(selected.Query, pack, selected.Game, selected.Loader,
                    selected.Category, selected.Sort, next, pageSize, job.Token);
                if (generation != searchGeneration) return;
                job.Token.ThrowIfCancellationRequested();
                foreach (var project in page.Results)
                {
                    if (!seen.Add(project.Id.Length > 0 ? project.Id : project.Slug)) continue;
                    Func<Control>? result = null;
                    result = new ModResultPresentation.Card(tile => CatalogRow(project, selected.Game, selected.Loader,
                        () =>
                        {
                            if (!tile && !pack) surface.Results.SelectedItem = result;
                            return ShowAsync(project, selected.Game, selected.Loader);
                        },
                        () => InstallProjectAsync(project, null, selected.Game, selected.Loader), tile)).Row;
                    surface.Rows.Add(result);
                }

                offset = checked(next + page.Results.Length);
                more = page.Results.Length >= pageSize && (page.TotalHits == null || offset < page.TotalHits.Value);
                if (next == 0) surface.ScrollToFirst();
                surface.SetFeedback(seen.Count == 0 ? Label("没有找到符合条件的内容") :
                    more ? null : Label("已经到底了，没有更多内容了"));
            }
            catch (Exception error)
            {
                if (generation != searchGeneration || catalogLifetime.IsCancellationRequested) return;
                failed = true;
                surface.SetFeedback(Action("加载失败，点击重试", () => LoadPageAsync()));
                if (error is not OperationCanceledException) CatalogDiagnostic("catalog-search: " + error.GetType().Name);
            }
            finally { if (ReferenceEquals(searchJob, job)) searchJob = null; }
        }

        async Task ShowAsync(Project project, string version, string loaderChoice)
        {
            var generation = ++detailGeneration;
            detailJob?.Cancel();
            using var job = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            detailJob = job;
            detail.Children.Clear();
            surface.ResetDetailsOffset();
            var identity = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 9 };
            identity.Children.Add(CatalogIcon(project, project.Pack ? 44 : 58));
            var title = project.Pack
                ? Column(Label(ChineseNames.GetValueOrDefault(project.Slug, project.Name), 18, true), Label(project.Name))
                : Column(SingleLine(ModDisplayName(project), 17, true));
            if (!project.Pack) title.Children.Add(ModPills(CatalogCategories(project)));
            title.Spacing = 3;
            Grid.SetColumn(title, 1); identity.Children.Add(title);
            detail.Children.Add(identity);
            detail.Children.Add(Label($"作者  {project.Author}"));
            detail.Children.Add(Label(project.Description));
            detail.Children.Add(Link("查看 Modrinth", project.Url));
            var feedback = Label("正在读取版本与依赖…");
            detail.Children.Add(feedback);
            surface.SetDetails(true);
            Dispatcher.UIThread.Post(surface.ResetDetailsOffset, DispatcherPriority.Loaded);
            try
            {
                var instance = model.Selected;
                detailTarget = instance?.Id;
                if (!project.Pack && instance != null && DifferentBrowseTarget(instance, version, loaderChoice))
                    detail.Children.Add(Label("浏览筛选与当前实例环境不同，安装时请选择目标实例。", 12));
                var versions = await RelevantVersionsAsync(project, instance, version, loaderChoice, job.Token);
                if (!project.Pack && versions.Length == 0)
                    versions = await model.Mods.VersionsAsync(project, null, job.Token);
                if (generation != detailGeneration) return;
                if (versions.Length == 0)
                {
                    feedback.Text = !project.Pack && instance is null ? "请选择实例以查看兼容版本。" : "未找到符合条件的文件。";
                    await LoadLicenseAsync();
                    return;
                }
                if (!project.Pack)
                    versions = versions.OrderBy(value => value.Channel switch
                    { ModChannel.Release => 0, ModChannel.Beta => 1, ModChannel.Alpha => 2, _ => 3 }).DistinctBy(value => value.Id).ToArray();
                if (versions.Length == 0)
                {
                    feedback.Text = "未找到符合条件的文件。";
                    await LoadLicenseAsync();
                    return;
                }
                var versionsBox = new UnifiedExpandableSelect
                {
                    Title = "项目版本", Searchable = true, ItemsSource = versions,
                    FilterLabels = project.Pack ? [] : ["正式版", "Beta", "Alpha", "其他版本"],
                    GroupFilter = project.Pack ? null : (group, value) => value is ProjectVersion item &&
                        (group switch { 0 => item.Channel == ModChannel.Release, 1 => item.Channel == ModChannel.Beta,
                            2 => item.Channel == ModChannel.Alpha, _ => item.Channel == ModChannel.Unknown }),
                    DisplayMember = value => value is ProjectVersion item && !project.Pack
                        ? $"{item.Channel} · {item.Number}" : (value as ProjectVersion)?.Number ?? ""
                };
                versionsBox.SelectedItem = project.Pack ? versions[0] : versions.FirstOrDefault(v => v.Channel == ModChannel.Release);
                versionsBox.HorizontalAlignment = HorizontalAlignment.Stretch;
                detail.Children.Add(versionsBox);
                var selected = Label("");
                detail.Children.Add(selected);
                Button install = null!;
                install = Action("安装选中版本", async () =>
                {
                    if (versionsBox.SelectedIndex >= 0)
                        await InstallProjectAsync(project, versions[versionsBox.SelectedIndex], version, loaderChoice);
                    Describe();
                }, true);
                detail.Children.Add(install);
                versionsBox.SelectionChanged += (_, _) => Describe();
                Describe();
                feedback.IsVisible = versionsBox.SelectedItem == null;
                if (feedback.IsVisible) feedback.Text = "没有兼容的正式版，可在项目版本中查看其他渠道。";
                if (versionsBox.SelectedItem == null) install.IsEnabled = false;
                await LoadLicenseAsync();

                async Task LoadLicenseAsync()
                {
                    try
                    {
                        var license = await model.Mods.LicenseAsync(project, job.Token);
                        if (generation == detailGeneration) detail.Children.Add(Label($"许可证  {license}"));
                    }
                    catch (Exception error) when (!job.IsCancellationRequested &&
                        error is HttpRequestException or KeyNotFoundException or System.Text.Json.JsonException or InvalidOperationException)
                    { CatalogDiagnostic("catalog-license: " + error.GetType().Name); }
                }

                void Describe()
                {
                    if (versionsBox.SelectedIndex < 0) return;
                    var candidate = versions[versionsBox.SelectedIndex];
                    install.IsEnabled = false;
                    feedback.IsVisible = false;
                    _ = ShowStateAsync(candidate);

                    async Task ShowStateAsync(ProjectVersion value)
                    {
                        var state = project.Pack ? "目标为新实例" :
                            instance == null || !ModInstallPlanner.Compatible(value, instance) ? "安装时请选择目标实例。" :
                            await DetailsModStateAsync(instance, value);
                        if (generation != detailGeneration || versionsBox.SelectedIndex < 0 || versions[versionsBox.SelectedIndex] != value) return;
                        selected.Text = project.Pack
                            ? $"Minecraft  {ShortList(value.GameVersions)}\n加载器  {ShortList(value.Loaders)}\n依赖  {string.Join("、", value.Required.DefaultIfEmpty("无"))}\n冲突  {string.Join("、", value.Incompatible.DefaultIfEmpty("无"))}\n状态  {Localizer.Text(state)}"
                            : Localizer.Text(state) +
                                (value.Required.Length == 0 ? "" : "\n" + Localizer.Text("依赖") + "  " + string.Join("、", value.Required)) +
                                (value.Incompatible.Length == 0 ? "" : "\n" + Localizer.Text("冲突") + "  " + string.Join("、", value.Incompatible));
                        install.IsEnabled = true;
                    }
                }
            }
            catch (OperationCanceledException) when (job.IsCancellationRequested) { }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or
                InvalidDataException or KeyNotFoundException or InvalidOperationException or UriFormatException or IOException)
            {
                CatalogDiagnostic("catalog-details: " + ex.GetType().Name);
                if (generation == detailGeneration) feedback.Text = "读取详情失败，请检查网络后重试。";
            }
            finally
            {
                if (ReferenceEquals(detailJob, job)) detailJob = null;
            }
        }
    }

    private Control CatalogRow(Project project, string version, string loader, Func<Task> open, Func<Task> install, bool tile)
    {
        var info = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
        info.Children.Add(CatalogIcon(project, project.Pack ? 44 : tile ? 40 : 49));
        var primaryName = project.Pack ? ChineseNames.GetValueOrDefault(project.Slug, project.Name) : ModDisplayName(project);
        var labels = new StackPanel { Spacing = 3 };
        labels.Children.Add(SingleLine(primaryName, 15, true));
        if (project.Pack && primaryName != project.Name) labels.Children.Add(SingleLine(project.Name, 12));
        var description = SingleLine(project.Description, 12);
        description.Foreground = Muted;
        labels.Children.Add(description);
        if (project.Pack)
            labels.Children.Add(SingleLine($"MC {FilterText(version.Length == 0 ? ShortList(project.GameVersions) : version)}  ·  {(loader.Length == 0 ? ShortList(project.Loaders) : loader)}  ·  Modrinth", 11));
        else
        {
            var games = (version.Length > 0 ? project.GameVersions.Where(v => v == version) : project.GameVersions.TakeLast(2));
            var loaders = project.Loaders.OrderByDescending(value => value.Equals(loader, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(value => value is "fabric" or "forge" or "neoforge" or "quilt").Select(LoaderName).ToArray();
            var categories = CatalogCategories(project).ToArray();
            labels.Children.Add(ModPills(games.Concat(loaders.Take(1)).Concat(categories.Take(1))
                .Concat(loaders.Skip(1)).Concat(categories.Skip(1))));
        }
        Grid.SetColumn(labels, 1); info.Children.Add(labels);
        var openButton = Action(project.Name, open);
        openButton.Content = info;
        openButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        openButton.VerticalContentAlignment = VerticalAlignment.Center;
        openButton.BorderThickness = new Thickness(0);
        if (!project.Pack) openButton.Background = Brushes.Transparent;
        openButton.Padding = project.Pack ? new Thickness(6) : new Thickness(3, 2);
        AutomationProperties.SetName(openButton, $"查看 {project.Name} 详情");
        ToolTip.SetTip(openButton, project.Pack ? project.Description : primaryName + "\n" + project.Description);
        var installButton = project.Pack ? Action("安装", install, true) : ModResultButton(project, install);
        installButton.VerticalAlignment = VerticalAlignment.Center;
        if (!project.Pack) { installButton.Padding = new(8, 4); installButton.MinHeight = 29; }
        AutomationProperties.SetName(installButton, $"安装 {project.Name}");
        var layout = new Grid { ColumnDefinitions = new(tile ? "*" : "*,Auto"), RowDefinitions = new(tile ? "*,Auto" : "*"),
            ColumnSpacing = 8, RowSpacing = tile ? 5 : 0 };
        layout.Children.Add(openButton);
        if (tile) { Grid.SetRow(installButton, 1); installButton.HorizontalAlignment = HorizontalAlignment.Right; }
        else Grid.SetColumn(installButton, 1);
        layout.Children.Add(installButton);
        if (!project.Pack) return ModRowFrame(layout, tile, "CatalogResultCard");
        var card = Frame(layout, new Thickness(6, 4, 9, 4));
        card.Name = "CatalogResultCard";
        return card;
    }

    private static string LoaderName(string value) => value.ToLowerInvariant() switch
    {
        "fabric" => "Fabric", "forge" => "Forge", "neoforge" => "NeoForge", "quilt" => "Quilt", _ => value
    };

    private static IEnumerable<string> CatalogCategories(Project project) => project.Categories.Select(value => Localizer.Text(value switch
    {
        "optimization" => "性能", "technology" => "科技", "adventure" => "冒险", "equipment" => "武器战斗",
        "decoration" => "建筑装饰", "mobs" => "生物", "worldgen" => "世界生成", "library" => "前置 API",
        "utility" => "实用工具", "storage" => "存储", "management" => "管理", "magic" => "魔法", _ => value
    }));

    private static string ModDisplayName(Project project) => Localizer.Language == "zh-CN" &&
        ChineseNames.TryGetValue(project.Slug, out var translated) &&
        translated != project.Name ? $"{translated}  {project.Name}" : project.Name;

    private static bool DifferentBrowseTarget(Instance i, string game, string loader) =>
        game.Length > 0 && !game.Equals(i.Version, StringComparison.OrdinalIgnoreCase) ||
        loader.Length > 0 && !loader.Equals(i.Loader, StringComparison.OrdinalIgnoreCase);

    private static string FilterText(string? value) => string.IsNullOrWhiteSpace(value) ? "全部" :
        value.Length > 17 ? value[..16] + "…" : value;
    private static string ShortList(string[] values) => values.Length == 0 ? "未标注" :
        string.Join(" / ", values.TakeLast(2)) + (values.Length > 2 ? $" +{values.Length - 2}" : "");

    private static TextBlock SingleLine(string text, double size, bool bold = false) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
    };

    private Control CatalogIcon(Project project, double size)
    {
        var image = new Image { Stretch = project.Pack ? Stretch.UniformToFill : Stretch.Uniform, Name = "CatalogProjectIcon" };
        var fallback = new LucideIcon(project.Pack ? "layers" : "package", 21) { Foreground = Muted };
        var layers = new Grid();
        layers.Children.Add(fallback);
        layers.Children.Add(image);
        var icon = new Border { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new(7),
            Background = ThemePalette.Hover, ClipToBounds = true, Child = layers };
        CancellationTokenSource? active = null;
        icon.AttachedToVisualTree += (_, _) =>
        {
            active?.Cancel();
            active = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
            _ = ApplyIconAsync(active);
        };
        icon.DetachedFromVisualTree += (_, _) =>
        {
            active?.Cancel();
            active = null;
            if (image.Source is Bitmap old)
            {
                image.Source = null;
                fallback.IsVisible = true;
                old.Dispose();
            }
        };

        async Task ApplyIconAsync(CancellationTokenSource job)
        {
            try
            {
                var loader = catalogIcons ??= new CatalogIcons(IconClient, CatalogDiagnostic);
                var target = project.Pack ? null : model.Selected;
                var cached = target == null ? null : ProjectJar(project, CachedSnapshot(target));
                var bitmap = await loader.LoadAsync(project.Icon, job.Token);
                if (bitmap == null && cached != null) bitmap = await JarIconAsync(cached, job.Token);
                if (bitmap == null && cached == null && target != null && !job.IsCancellationRequested &&
                    ProjectJar(project, await SnapshotAsync(target, job.Token)) is { } jar)
                    bitmap = await JarIconAsync(jar, job.Token);
                if (bitmap == null) return;
                if (ReferenceEquals(active, job) && !job.IsCancellationRequested)
                {
                    image.Source = bitmap;
                    fallback.IsVisible = false;
                }
                else bitmap.Dispose();
            }
            catch (Exception error) { CatalogDiagnostic("catalog-ui: " + error.GetType().Name); }
            finally
            {
                if (ReferenceEquals(active, job)) active = null;
                job.Dispose();
            }
        }
        return icon;
    }

    private void CatalogDiagnostic(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(model.LogsDirectory, "catalog-diagnostic.log"),
                $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("Catalog diagnostic unavailable: " + error.GetType().Name); }
    }

    private async Task<ProjectVersion[]> RelevantVersionsAsync(Project project, Instance? target,
        string version, string loader, CancellationToken token = default)
    {
        if (!project.Pack && target is null) return [];
        var choices = await model.Mods.VersionsAsync(project, project.Pack ? null : target, token);
        if (!project.Pack) return choices;
        return choices.Where(candidate =>
            (version.Length == 0 || candidate.GameVersions.Contains(version)) &&
            (loader.Length == 0 || candidate.Loaders.Contains(loader, StringComparer.OrdinalIgnoreCase))).ToArray();
    }

    private async Task InstallProjectAsync(Project project, ProjectVersion? chosen, string version, string loader)
    {
        var instance = model.Selected;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        if (!project.Pack)
        {
            var versions = chosen == null ? await model.Mods.VersionsAsync(project, null, deadline.Token) : [chosen];
            var environments = ModInstanceFolders();
            var candidatesByInstance = environments.ToDictionary(item => item.Instance.Id, item =>
                (chosen == null
                    ? ModVersionPolicy.Candidates(versions, item.Instance)
                    : versions.Where(candidate => ModInstallPlanner.Compatible(candidate, item.Instance)))
                .Take(32).ToArray());
            instance = await PickModInstanceAsync("选择安装实例", environments.Select(item =>
            {
                var target = item.Instance;
                var compatible = target.Loader != "原版" && candidatesByInstance[target.Id].Length > 0;
                var busy = compatible && (model.Busy.Contains(target.Id) || ModDirectoryBusy(target));
                return (target, compatible && !busy, busy ? "此实例正在游戏或处理模组。" :
                    compatible ? "游戏版本及加载器匹配 · 安装前验证依赖" : target.Loader == "原版" ?
                    "请选择使用模组加载器的实例。" : "没有适用此实例的兼容正式版本。");
            }), project.Name);
            if (instance == null) return;
            var expected = environments.Single(item => item.Instance.Id == instance.Id);
            GuardModTarget(instance, expected.Folder);
            var candidates = candidatesByInstance[instance.Id];
            if (chosen == null)
            {
                using var inspection = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token);
                inspection.CancelAfter(TimeSpan.FromSeconds(15));
                var local = await SnapshotAsync(instance, inspection.Token);
                var first = candidates[0];
                if (local.ByHash[first.File.Sha512].FirstOrDefault(jar => jar.Disabled) is { } disabled)
                {
                    await EnableModAsync(instance, disabled.Path);
                    return;
                }
            }
            ModCandidateRejected? rejected = null;
            foreach (var candidate in candidates)
            {
                try { await InstallModsOnlineAsync(project, candidate, instance, manual: chosen != null); return; }
                catch (ModCandidateRejected error)
                {
                    rejected = error;
                    if (candidate == candidates[^1]) break;
                    var failed = model.Downloads.Items.FirstOrDefault(job => job.InstanceId == instance.Id &&
                        job.ModProjectId == project.Id && job.RootVersionId == candidate.Id && job.State == "失败");
                    if (failed != null) model.Downloads.Cancel(failed.Id);
                }
            }
            throw rejected ?? new ModCandidateRejected("没有适用此实例的兼容正式版本。");
        }

        var file = chosen ?? (await RelevantVersionsAsync(project, instance, version, loader, deadline.Token)).FirstOrDefault();
        if (file is null) throw new InvalidOperationException("没有找到兼容的安装文件。");
        if (project.Pack)
        {
            if (!file.File.Name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("此文件不是 .mrpack。");
            if (!await ConfirmAsync($"安装整合包「{project.Name} · {file.Number}」并创建独立实例？\nMinecraft {string.Join(" / ", file.GameVersions)} · {string.Join(" / ", file.Loaders)}\n{file.File.Name} · {file.File.Size / 1048576.0:0.00} MB")) return;
            maintenance++;
            try
            {
                model.Selected = await model.QueuePackAsync(project.Name, file.File, null, progress => status.Text = progress);
                status.Text = "整合包安装完成";
                packTab = 1;
                Refresh();
            }
            finally { maintenance--; }
            return;
        }
    }
}
