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

internal static class InstanceUpdateTransactionsTests
{
    internal static void Run(string temp)
    {
        var root = Path.Combine(temp, "group-update-transactions");
        var store = new InstanceStore(root);
        var a = new Instance(Guid.NewGuid(), "A solo update", "1.21.1", "Fabric", LoaderVersion: "0.16.4");
        var b = a with { Id = Guid.NewGuid(), Name = "B independent batch" };
        var c = a with { Id = Guid.NewGuid(), Name = "C independent batch" };
        using var wire = new UpdateFixture();
        using var http = new HttpClient(wire);
        foreach (var instance in new[] { a, b, c })
        {
            store.Save(instance);
            Directory.CreateDirectory(Path.Combine(store.GameDirectoryFor(instance), "mods"));
            foreach (var name in new[] { "alpha", "bravo" })
                File.WriteAllBytes(PathFor(instance, name), wire.Old[name]);
        }
        var window = new MainWindow(root, new Modrinth(http), http, http);
        window.Show();
        Invoke(Named("模组管理"));
        Wait(() => window.GetVisualDescendants().OfType<Button>().Any(button => Equals(button.Content, "更新 (6)")), "aggregate update count");
        Invoke(Named("更新 (6)"));
        Wait(() => Group(a).List.ItemCount == 2 && Group(b).List.ItemCount == 2 && Group(c).List.ItemCount == 2, "classification results");
        var row = Group(a).List.GetVisualDescendants().OfType<Border>().First(border => border.Name == "ModUpdateRow");
        Invoke(row.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "更新")));
        Confirm();
        Wait(() => Updated(a, "alpha"), "single update did not commit to A");
        Check(!Updated(a, "bravo") && !Updated(b, "alpha") && !Updated(c, "alpha"), "singular update mutated another file");

        Invoke(Group(b).Header);
        Invoke(Group(b).Batch);
        Confirm();
        Wait(() => TransactionFinished(b, "alpha", "bravo"), "batch did not commit to B");
        Check(!Updated(a, "bravo") && !Updated(c, "alpha"), "batch B modified another profile");

        Invoke(Group(c).Header);
        Invoke(Group(c).Batch);
        Confirm();
        Wait(() => TransactionFinished(c, "alpha", "bravo"), "batch did not commit to C");
        Check(PathFor(b, "bravo").EndsWith(".disabled", StringComparison.Ordinal) &&
            !File.Exists(PathFor(b, "bravo")[..^9]), "batch enabled a disabled mod");
        Wait(() => window.GetVisualDescendants().OfType<Button>().Any(button => Equals(button.Content, "更新 (1)")), "aggregate update count did not refresh");
        window.Close();
        Pump();
        Console.WriteLine("PASS per-instance UI update actions verified files for one singular update and two independent batch commits, disabled state retained");

        bool TransactionFinished(Instance instance, params string[] names)
        {
            if (window.OwnedWindows.OfType<LauncherDialog>().FirstOrDefault(d => d.Title == "操作失败") is { } failed)
                throw new InvalidOperationException(string.Join(" / ", failed.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)));
            return names.All(name => Updated(instance, name));
        }
        string PathFor(Instance instance, string id) => Path.Combine(store.GameDirectoryFor(instance), "mods",
            id + (instance.Id == b.Id && id == "bravo" ? ".jar.disabled" : ".jar"));
        bool Updated(Instance instance, string name) => File.Exists(PathFor(instance, name)) &&
            File.ReadAllBytes(PathFor(instance, name)).SequenceEqual(wire.New[name]);
        ModInstanceGroup Group(Instance instance) => window.GetVisualDescendants().OfType<ModInstanceGroup>()
            .Single(group => group.Instance.Id == instance.Id);
        Button Named(string caption) => window.GetVisualDescendants().OfType<Button>().First(button =>
            Equals(button.Content, caption) || Avalonia.Automation.AutomationProperties.GetName(button) == caption);
        void Confirm()
        {
            Wait(() => window.OwnedWindows.OfType<LauncherDialog>().Any(d => d.Title == "确认操作"), "transaction confirmation never opened");
            var dialog = window.OwnedWindows.OfType<LauncherDialog>().Single(d => d.Title == "确认操作");
            Invoke(dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "确认")));
        }
    }

    private sealed class UpdateFixture : HttpMessageHandler
    {
        private static readonly string[] names = ["alpha", "bravo"];
        internal Dictionary<string, byte[]> Old { get; } = names.ToDictionary(name => name, name => Jar(name, "1.0"));
        internal Dictionary<string, byte[]> New { get; } = names.ToDictionary(name => name, name => Jar(name, "1.10.0"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host == "cdn.modrinth.com")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(New[segments[0]]), RequestMessage = request };
            object data = new { };
            if (uri.AbsolutePath == "/v2/version_files")
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var hashes = payload.RootElement.GetProperty("hashes").EnumerateArray().Select(value => value.GetString()).ToHashSet();
                data = names.SelectMany(name => new[] { (Name: name, New: false), (Name: name, New: true) })
                    .ToDictionary(item => Hash((item.New ? New : Old)[item.Name]), item => Version(item.Name, item.New))
                    .Where(pair => hashes.Contains(pair.Key)).ToDictionary();
            }
            else if (segments is ["v2", "project", var project, "version"] && names.Contains(project))
                data = new[] { Version(project, true), Version(project, false) };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)), RequestMessage = request };
        }

        private object Version(string name, bool next)
        {
            var bytes = (next ? New : Old)[name];
            return new
            {
                id = name + (next ? "-new" : "-old"), project_id = name, version_number = next ? "1.10.0" : "1.0",
                version_type = "release", game_versions = new[] { "1.21.1" }, loaders = new[] { "fabric" },
                files = new[] { new { filename = name + ".jar", size = bytes.Length, url = "https://cdn.modrinth.com/" + name,
                    primary = true, hashes = new { sha512 = Hash(bytes) } } }
            };
        }

        private static byte[] Jar(string name, string version)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var text = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open());
                text.Write(JsonSerializer.Serialize(new { id = name, version, depends = new { minecraft = "1.21.x" } }));
            }
            return stream.ToArray();
        }
        private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA512.HashData(bytes));
    }

    private static void Invoke(Button button) { ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke(); Pump(); }
    private static void Pump() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Dispatcher.UIThread.RunJobs(); }
    private static void Wait(Func<bool> ready, string message)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!ready() && DateTime.UtcNow < until) { Pump(); Thread.Sleep(8); }
        Check(ready(), message);
    }
    private static void Check(bool passed, string message) { if (!passed) throw new Exception(message); }
}
