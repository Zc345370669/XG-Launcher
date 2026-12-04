// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using XG.Core;

namespace XGLauncher;

internal sealed class BarPreferences(string path, Action<string> report)
{
    private sealed record Data(Dictionary<string, string[]>? Order = null, bool Animate = true);
    private readonly Dictionary<string, string[]> orders = new(StringComparer.Ordinal);
    private readonly HashSet<string> edited = new(StringComparer.Ordinal);
    private Task pending = Task.CompletedTask;
    private bool animationEdited;
    private Task? loading;
    private bool reading;
    private bool saveAfterLoad;
    internal bool Animate { get; private set; } = true;
    internal event Action? Loaded;

    internal Task LoadAsync() => loading ??= ReadAsync();

    private async Task ReadAsync()
    {
        reading = true;
        try
        {
            var state = await Task.Run(() => File.Exists(path) ? JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) : null);
            if (!animationEdited && state != null) Animate = state.Animate;
            if (state?.Order != null)
                foreach (var (key, order) in state.Order.Where(x => x.Value is { Length: <= 64 }))
                    if (!edited.Contains(key)) orders[key] = order.Where(id => id != null && id.Length <= 64).Distinct().ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { report(Localizer.Text("拖拽排序配置无法读取，已使用默认顺序。")); }
        finally
        {
            reading = false;
            if (saveAfterLoad) Save();
        }
        Loaded?.Invoke();
    }

    internal string[] Get(string key, string[] defaults) => Merge(orders.GetValueOrDefault(key) ?? [], defaults);
    internal static string[] Merge(IEnumerable<string> stored, string[] defaults)
    {
        var order = stored.Where(defaults.Contains).Distinct().ToList();
        for (int i = 0; i < defaults.Length; i++)
        {
            if (order.Contains(defaults[i])) continue;
            var previous = Array.FindLast(defaults[..i], order.Contains);
            var next = Array.Find(defaults[(i+1)..], order.Contains);
            if (previous != null) order.Insert(order.IndexOf(previous) + 1, defaults[i]);
            else if (next != null) order.Insert(order.IndexOf(next), defaults[i]);
            else order.Add(defaults[i]);
        }
        return order.ToArray();
    }

    internal void Set(string key, string[] visible, string[] defaults)
    {
        // Hidden IDs occupy their historical slots while the visible subset is rearranged.
        var prior = Get(key, defaults);
        var reordered = new Queue<string>(visible);
        var set = visible.ToHashSet(StringComparer.Ordinal);
        orders[key] = prior.Select(id => set.Contains(id) ? reordered.Dequeue() : id).ToArray();
        edited.Add(key);
        Save();
    }

    internal void Reset(string key) { orders.Remove(key); edited.Add(key); Save(); }
    internal void SetAnimation(bool enabled) { Animate = enabled; animationEdited = true; Save(); }

    private void Save()
    {
        if (reading) { saveAfterLoad = true; return; }
        saveAfterLoad = false;
        var data = new Data(new(orders), Animate);
        pending = PersistAsync(pending, data);
    }

    private async Task PersistAsync(Task previous, Data data)
    {
        await previous;
        try { await Task.Run(() => InstanceStore.WriteJson(path, data)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { report(Localizer.Text("拖拽排序设置未能保存。")); }
    }

    internal Task FlushAsync() => reading && saveAfterLoad ? FlushAfterLoadAsync() : pending;
    private async Task FlushAfterLoadAsync() { await loading!; await pending; }
}

internal sealed class SortableBar : WrapPanel
{
    internal static TimeSpan HoldDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    private readonly BarPreferences preferences;
    private readonly string key;
    private readonly string[] defaults;
    private readonly Dictionary<Control, string> ids;
    private CancellationTokenSource? hold;
    private bool framePending;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<Control, DragMotion> motions = [];
    private Dictionary<Control, Point>? beforeArrange;
    private Window? window;
    private IPointer? pointer;
    private IInputElement? previousFocus;
    private Control? picked;
    private Control[]? original;
    private Point origin;
    private Point cursor;
    private Vector grab;
    private readonly InsertionMarker marker = new() { IsHitTestVisible = false };

    private sealed class InsertionMarker : Control
    {
        private Rect? place;
        internal void ShowAt(Rect? value) { place = value; InvalidateVisual(); }
        public override void Render(DrawingContext context)
        {
            if (place is { } rectangle) context.FillRectangle(ThemePalette.Accent, rectangle, 1);
        }
    }
    private bool dragging;
    private bool effects;
    private int draggedLayer;
    private IEffect? draggedEffect;
    private RotateTransform? tilt;
    private TranslateTransform? follow;
    private sealed record DragMotion(Vector Offset, double Start, bool Bounce);

    internal SortableBar(string key, BarPreferences preferences, (string Id, Control Item)[] controls, string[]? defaults = null)
    {
        Focusable = true;
        this.key = key;
        this.preferences = preferences;
        this.defaults = defaults ?? controls.Select(t => t.Id).ToArray();
        ids = controls.ToDictionary(t => t.Item, t => t.Id);
        foreach (var entry in controls) Children.Add(entry.Item);
        Restore();
        SetValue(AdornerLayer.AdornerProperty, marker);
        Name = "Sort_" + key.Replace('.', '_');
        ContextMenu = new ContextMenu();
        var reset = new MenuItem { Header = Localizer.Text("恢复默认排序") };
        reset.Click += (_, _) => { Cancel(); preferences.Reset(key); Restore(); };
        ContextMenu.Items.Add(reset);
        LayoutUpdated += (_, _) => AfterArrange();
        AddHandler(PointerPressedEvent, Press, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, Move, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, Release, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, e) => { if (dragging && e.Pointer == pointer && e.Pointer.Captured != this) Cancel(); });
        AttachedToVisualTree += (_, _) =>
        {
            preferences.Loaded += Restore;
            Restore();
            window = TopLevel.GetTopLevel(this) as Window;
            if (window != null)
            {
                window.Deactivated += Deactivated;
                window.AddHandler(KeyDownEvent, KeyPressed, RoutingStrategies.Tunnel);
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Cancel();
            ResetTransforms();
            preferences.Loaded -= Restore;
            if (window != null) { window.Deactivated -= Deactivated; window.RemoveHandler(KeyDownEvent, KeyPressed); }
            window = null;
        };
    }

    internal bool FitSingleRow { get; init; }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (FitSingleRow && double.IsFinite(availableSize.Width))
        {
            var visible = Children.OfType<UnifiedExpandableSelect>().Where(item => item.IsVisible).ToArray();
            if (visible.Length > 0)
            {
                // Leave room for per-control DPI rounding so WrapPanel never starts an extra row here.
                var width = Math.Min(175, Math.Max(0, Math.Floor((availableSize.Width - (visible.Length - 1) * ItemSpacing) / visible.Length) - 2));
                foreach (var item in visible)
                {
                    item.Width = width;
                    item.ShortCaption = width < 134;
                }
            }
        }
        return base.MeasureOverride(availableSize);
    }

    private void Restore()
    {
        if (dragging) return;
        var order = preferences.Get(key, defaults);
        Apply(order.Where(id => ids.ContainsValue(id)).Select(id => ids.Single(x => x.Value == id).Key).ToArray());
    }

    private void Apply(Control[] order)
    {
        for (var index = 0; index < order.Length; index++)
        {
            var current = Children.IndexOf(order[index]);
            if (current != index) Children.Move(current, index);
        }
    }

    private void Press(object? _, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Cancel();
        var point = e.GetPosition(this);
        var item = Children.FirstOrDefault(x => x.IsVisible && x.Bounds.Contains(point));
        if (item == null || item is UnifiedExpandableSelect { IsOpen: true }) return;
        picked = item;
        pointer = e.Pointer;
        origin = cursor = point;
        grab = point - item.Bounds.Position;
        hold = new CancellationTokenSource();
        _ = WaitForHoldAsync(hold.Token);
    }

    private async Task WaitForHoldAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(HoldDelay, token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => { if (!token.IsCancellationRequested) Activate(); }, DispatcherPriority.Input);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ClearHold()
    {
        hold?.Cancel();
        hold?.Dispose();
        hold = null;
    }

    private void Activate()
    {
        ClearHold();
        if (picked == null || pointer == null) return;
        original = Children.ToArray();
        dragging = true;
        effects = preferences.Animate && Motion.Enabled;
        draggedLayer = picked.ZIndex;
        draggedEffect = picked.Effect;
        picked.ZIndex = draggedLayer + 10;
        if (effects) picked.Effect = new DropShadowEffect { BlurRadius = 7, OffsetY = 2, Opacity = .22, Color = Colors.Black };
        tilt = new RotateTransform();
        follow = new TranslateTransform();
        var transform = new TransformGroup();
        transform.Children.Add(tilt);
        transform.Children.Add(follow);
        picked.RenderTransform = transform;
        previousFocus = window?.FocusManager?.GetFocusedElement();
        Focus(NavigationMethod.Pointer);
        pointer.Capture(this);
        Paint();
    }

    private void Move(object? _, PointerEventArgs e)
    {
        if (pointer != e.Pointer || picked == null) return;
        cursor = e.GetPosition(this);
        if (!dragging)
        {
            if (((Vector)(cursor - origin)).Length > 7) Cancel();
            return;
        }
        e.Handled = true;
        if (!new Rect(Bounds.Size).Contains(cursor)) { Paint(); return; }
        var closest = Children.FirstOrDefault(c => c != picked && c.IsVisible && c.Bounds.Deflate(new Thickness(
            Math.Min(12, c.Bounds.Width / 6), Math.Min(5, c.Bounds.Height / 6))).Contains(cursor));
        if (closest != null && beforeArrange == null)
        {
            if (effects) beforeArrange = Children.Where(c => c != picked).ToDictionary(c => c,
                c => c.Bounds.Position + (c.RenderTransform is TranslateTransform t ? new Vector(t.X, t.Y) : default));
            var from = Children.IndexOf(picked);
            var to = Children.IndexOf(closest);
            var box = closest.Bounds;
            marker.ShowAt(new Rect(Math.Clamp(to > from ? box.Right : box.Left - 2, 0, Math.Max(0, Bounds.Width - 2)), box.Y + 4, 2, Math.Max(0, box.Height - 8)));
            Children.Move(from, to);
            InvalidateVisual();
        }
        Paint();
    }

    private void AfterArrange()
    {
        if (beforeArrange == null) return;
        foreach (var (control, old) in beforeArrange)
            if (old != control.Bounds.Position) motions[control] = new DragMotion(old - control.Bounds.Position, clock.Elapsed.TotalMilliseconds, false);
        beforeArrange = null;
        Paint();
    }

    private void Release(object? _, PointerReleasedEventArgs e)
    {
        if (pointer != e.Pointer) return;
        if (!dragging) { Cancel(); return; }
        e.Handled = true;
        if (!new Rect(Bounds.Size).Contains(e.GetPosition(this))) { Cancel(); return; }
        Finish(save: true);
    }

    private void KeyPressed(object? _, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !dragging) return;
        e.Handled = true;
        Cancel();
    }

    private void Deactivated(object? _, EventArgs __) => Cancel();
    private void Cancel() => Finish(save: false);

    private void Finish(bool save)
    {
        ClearHold();
        var capture = pointer;
        pointer = null;
        if (dragging && picked is { } item)
        {
            var moved = original != null && !Children.SequenceEqual(original);
            if (save && moved) preferences.Set(key, Children.Where(c => c.IsVisible).Select(c => ids[c]).ToArray(), defaults);
            if (!save && original != null) Apply(original);
            if (effects && save)
                motions[item] = new DragMotion(DragOffset(item), clock.Elapsed.TotalMilliseconds, true);
            item.ZIndex = draggedLayer;
            item.Effect = draggedEffect;
        }
        picked = null;
        tilt = null;
        follow = null;
        original = null;
        dragging = false;
        marker.ShowAt(null);
        beforeArrange = null;
        if (capture?.Captured == this) capture.Capture(null);
        if (IsFocused && previousFocus != null && previousFocus != this)
            previousFocus.Focus(NavigationMethod.Pointer);
        previousFocus = null;
        if (!save || !effects) ResetTransforms();
        else Paint();
        InvalidateVisual();
    }

    private Vector DragOffset(Control item)
    {
        var desired = cursor - grab;
        var x = Math.Clamp(desired.X, 0, Math.Max(0, Bounds.Width - item.Bounds.Width));
        var y = Math.Clamp(desired.Y, 0, Math.Max(0, Bounds.Height - item.Bounds.Height));
        return new Point(x, y) - item.Bounds.Position;
    }

    private void Paint()
    {
        var now = clock.Elapsed.TotalMilliseconds;
        foreach (var (control, motion) in motions.ToArray())
        {
            if (dragging && control == picked) continue;
            var t = (now - motion.Start) / (motion.Bounce ? 250 : 145);
            if (t >= 1)
            {
                control.RenderTransform = null;
                motions.Remove(control);
            }
            else
            {
                var amplitude = motion.Bounce ? Math.Pow(1 - t, 2) * Math.Cos(t * 4.8) : Math.Pow(1 - t, 3);
                var offset = motion.Offset * amplitude;
                if (control.RenderTransform is not TranslateTransform translate)
                    control.RenderTransform = translate = new TranslateTransform();
                translate.X = offset.X;
                translate.Y = offset.Y;
            }
        }
        if (dragging && picked is { } item && tilt != null && follow != null)
        {
            var offset = DragOffset(item);
            tilt.Angle = effects ? Math.Sin(now * .022) * 2 : 0;
            follow.X = offset.X;
            follow.Y = offset.Y;
        }
        if (!framePending && (motions.Count != 0 || dragging && effects) && window != null)
        {
            framePending = true;
            _ = PaintNextFrameAsync();
        }
    }

    private void ResetTransforms()
    {
        motions.Clear();
        foreach (var child in Children) child.RenderTransform = null;
    }

    private async Task PaintNextFrameAsync()
    {
        await Task.Delay(TimeSpan.FromMilliseconds(12)).ConfigureAwait(false);
        Dispatcher.UIThread.Post(() => { framePending = false; Paint(); }, DispatcherPriority.Render);
    }
}
