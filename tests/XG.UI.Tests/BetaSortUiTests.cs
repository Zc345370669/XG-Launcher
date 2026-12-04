// SPDX-License-Identifier: MIT
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XGLauncher;

internal static class BetaSortUiTests
{
    internal static void Run(string root, string? screenshots)
    {
        var path = Path.Combine(root, "bar-test.json");
        var diagnostics = new List<string>();
        var prefs = new BarPreferences(path, diagnostics.Add);
        var first = new Button { Content = "A", Width = 90, Height = 36 };
        var second = new Button { Content = "B", Width = 90, Height = 36 };
        var third = new Button { Content = "C", Width = 90, Height = 36 };
        var selector = new UnifiedExpandableSelect { Width = 125, ItemsSource = new[] { "Short", "This option is deliberately much wider than the selector" } };
        selector.SelectedIndex = 0;
        var fixedSource = new UnifiedExpandableSelect { Width = 115, FixedSelection = true, ItemsSource = new[] { "Modrinth" } };
        fixedSource.SelectedIndex = 0;
        int clicks = 0;
        first.Click += (_, _) => clicks++;
        var tabs = new SortableBar("mods.tabs", prefs, [("a", first), ("b", second), ("c", third)]) { Height = 41 };
        var filters = new SortableBar("mods.filters", prefs, [("version",selector),("source",fixedSource)]) { Height = 45 };
        var host = new StackPanel { Margin = new(12), Children = { tabs, filters } };
        var window = new Window { Width = 520, Height = 240, Content = host, CanResize = false };
        window.Show();
        Pump();
        Click(first);
        Check(clicks == 1, "normal tab click was lost");
        Hold(first);
        Check(first.Effect != null && first.RenderTransform != null, "hold failed to start animated dragging");
        var initialMotion = first.RenderTransform!.Value;
        Wait(() => first.RenderTransform?.Value != initialMotion);
        var end = Center(third);
        window.MouseMove(end);
        Pump();
        Check(tabs.Children.SequenceEqual([second, third, first]) && second.RenderTransform != null, "drag order or neighbor easing absent");
        Capture("beta2-sort-dragging");
        window.MouseUp(end, MouseButton.Left);
        Pump();
        Check(first.RenderTransform != null && first.Effect == null, "landing did not restore the shadow with easing");
        Wait(() => first.RenderTransform == null);
        Check(clicks == 1, "tab click fired during reorder");
        var stored = prefs.FlushAsync();
        Wait(() => stored.IsCompleted);
        Check(stored.IsCompletedSuccessfully && File.Exists(path), "sort did not persist");

        Hold(first);
        end = Center(second);
        window.MouseMove(end);
        Pump();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        window.MouseUp(end, MouseButton.Left);
        Pump();
        Check(tabs.Children.SequenceEqual([second, third, first]), "Escape did not restore prior order");
        Check(clicks == 1 && first.Effect == null && (first.RenderTransform == null || first.RenderTransform.Value == Matrix.Identity),
            "Escape left drag feedback or fired the tab click");

        Click(selector);
        Check(selector.IsOpen && selector.ExpansionBounds is { Width: > 200, Height: < 125 }, "small popup did not expand horizontally and fit its rows");
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Pump();
        Check(!selector.IsOpen, "popup failed to close");
        Click(fixedSource);
        Check(!fixedSource.IsOpen, "single source exposed a dropdown");
        prefs.SetAnimation(false);
        Hold(selector);
        end = Center(fixedSource);
        window.MouseMove(end);
        Pump();
        window.MouseUp(end, MouseButton.Left);
        Pump();
        Check(filters.Children.SequenceEqual([fixedSource, selector]) && !selector.IsOpen &&
            selector.SelectedIndex == 0 && selector.RenderTransform == null, "reduced-motion filter drag opened a popup, reset selection or failed");
        Hold(selector);
        end = Center(fixedSource);
        window.MouseMove(end);
        Pump();
        host.Children.Remove(filters);
        Pump();
        window.MouseUp(end, MouseButton.Left);
        Pump();
        Check(filters.Children.SequenceEqual([fixedSource, selector]), "detaching did not cancel reorder");
        window.Close();
        Wait(() => prefs.FlushAsync().IsCompleted);
        var reopened = new BarPreferences(path, diagnostics.Add);
        var loaded = reopened.LoadAsync();
        Wait(() => loaded.IsCompleted);
        Check(diagnostics.Count == 0 && !reopened.Animate &&
            reopened.Get("mods.tabs", ["a","b","c"]).SequenceEqual(["b","c","a"]) &&
            reopened.Get("mods.filters", ["version","source"]).SequenceEqual(["source","version"]) &&
            reopened.Get("packs.tabs", ["a","b","c"]).SequenceEqual(["a","b","c"]), "reload lost separate toolbar state");
        reopened.Set("hidden", ["c","a"], ["a","b","c"]);
        Check(reopened.Get("hidden", ["a","b","c"]).SequenceEqual(["c","b","a"]), "hidden slot moved");
        reopened.Reset("mods.tabs");
        Wait(() => reopened.FlushAsync().IsCompleted);
        var reset = new BarPreferences(path, diagnostics.Add);
        var reloaded = reset.LoadAsync();
        Wait(() => reloaded.IsCompleted);
        Check(reset.Get("mods.tabs", ["a","b","c"]).SequenceEqual(["a","b","c"]), "reset was not saved");
        File.WriteAllText(path, "{ invalid JSON");
        var invalid = new BarPreferences(path, diagnostics.Add);
        var invalidLoad = invalid.LoadAsync();
        Wait(() => invalidLoad.IsCompleted);
        Check(diagnostics.Count == 1 && invalid.Get("mods.tabs", ["a","b","c"]).SequenceEqual(["a","b","c"]), "broken configuration did not fall back");
        Console.WriteLine("PASS beta.2 long hold, click isolation, jiggle, neighbor easing, landing, Esc/detach cancellation, reduced motion, popup fit, fixed Modrinth, restart and reset");

        Point Center(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        void Click(Control c)
        {
            var at = Center(c);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Pump();
        }
        void Hold(Control c)
        {
            var at = Center(c);
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            var stop = DateTime.UtcNow + SortableBar.HoldDelay + TimeSpan.FromMilliseconds(45);
            Wait(() => DateTime.UtcNow >= stop);
        }
        void Capture(string name)
        {
            if (screenshots == null) return;
            Directory.CreateDirectory(screenshots);
            window.CaptureRenderedFrame()?.Save(Path.Combine(screenshots, name + ".png"));
        }
    }

    private static void Wait(Func<bool> done)
    {
        var stop = DateTime.UtcNow.AddSeconds(5);
        if (done()) return;
        var frame = new DispatcherFrame();
        using var timer = new Timer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (!frame.Continue) return;
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (done() || DateTime.UtcNow >= stop) frame.Continue = false;
        }), null, 0, 16);
        Dispatcher.UIThread.PushFrame(frame);
        Check(done(), "timed out waiting for layout, animation or persistence");
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
