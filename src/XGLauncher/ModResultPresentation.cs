// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace XGLauncher;

/// <summary>Tile mode groups a finite number of cards into each virtualized list row.</summary>
internal sealed class ModResultPresentation
{
    private readonly ListBox list;
    private readonly ObservableCollection<Func<Control>> source;
    private readonly ObservableCollection<Func<Control>> tiles = [];
    private bool queued;
    private bool gridMode;
    private int columns;
    private int restoreGeneration;
    private readonly bool useViewport;

    internal sealed class Card(Func<bool, Control> render)
    {
        internal Control Row() => render(false);
        internal Control Tile() => render(true);
    }

    internal bool GridMode
    {
        get => gridMode;
        set
        {
            if (gridMode == value) return;
            var anchor = VisibleItem();
            gridMode = value;
            if (value)
            {
                BuildTiles(reset: true);
                list.ItemsSource = tiles;
            }
            else list.ItemsSource = source;
            RestoreItem(anchor);
        }
    }

    internal ModResultPresentation(ListBox list, ObservableCollection<Func<Control>> source, bool useViewport = false)
    {
        this.list = list;
        this.source = source;
        this.useViewport = useViewport;
        if (useViewport)
            list.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
            {
                if (gridMode && e.ViewportDelta.X != 0) Schedule();
            });
        list.ItemsSource = source;
        list.SizeChanged += (_, _) => { if (gridMode) Schedule(); };
        source.CollectionChanged += SourceChanged;
    }

    private void SourceChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (gridMode) Schedule();
    }

    private void Schedule()
    {
        if (queued) return;
        queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            queued = false;
            if (!gridMode) return;
            var anchor = VisibleItem();
            var previousColumns = columns;
            BuildTiles();
            if (previousColumns != columns) RestoreItem(anchor);
        }, DispatcherPriority.Background);
    }

    private Func<Control>? VisibleItem()
    {
        if (list.Scroll is not ScrollViewer viewer) return null;
        var first = list.GetRealizedContainers().OfType<ListBoxItem>().Select(container =>
            (Index: list.IndexFromContainer(container), Position: container.TranslatePoint(default, viewer), Height: container.Bounds.Height))
            .Where(item => item.Index >= 0 && item.Position is { } p && p.Y + item.Height > 0 && p.Y < viewer.Bounds.Height)
            .OrderBy(item => item.Index).FirstOrDefault((-1, null, 0d));
        var index = gridMode ? first.Index * columns : first.Index;
        return index >= 0 && index < source.Count ? source[index] : null;
    }

    private void RestoreItem(Func<Control>? anchor)
    {
        var generation = ++restoreGeneration;
        if (anchor == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != restoreGeneration || !list.IsAttachedToVisualTree()) return;
            var index = source.IndexOf(anchor);
            if (index >= 0) list.ScrollIntoView(gridMode ? index / columns : index);
        }, DispatcherPriority.Loaded);
    }

    private void BuildTiles(bool reset = false)
    {
        var width = useViewport && list.Scroll is ScrollViewer scroll && scroll.Viewport.Width > 0
            ? scroll.Viewport.Width : list.Bounds.Width - 12;
        const int spacing = 7;
        var count = Math.Clamp((int)Math.Max(0, width + spacing) / (260 + spacing), 1, 5);
        if (reset || columns != count) tiles.Clear();
        columns = count;
        var rows = source.Count == 0 ? 0 : (source.Count + count - 1) / count;
        if (tiles.Count > rows) while (tiles.Count > rows) tiles.RemoveAt(tiles.Count - 1);
        for (var i = 0; i < rows; i++)
        {
            var start = i * count;
            var chunk = new Func<Control>[Math.Min(count, source.Count - start)];
            for (var item = 0; item < chunk.Length; item++) chunk[item] = source[start + item];
            if (i < tiles.Count && tiles[i].Target is TileRow previous && previous.Cards.SequenceEqual(chunk)) continue;
            var maker = new TileRow(chunk, count);
            if (i < tiles.Count) tiles[i] = maker.Create;
            else tiles.Add(maker.Create);
        }
    }

    private sealed record TileRow(Func<Control>[] Cards, int Columns)
    {
        internal Control Create()
        {
            var row = new Grid { Name = "ModTileRow", ColumnSpacing = 7,
                ColumnDefinitions = new(string.Join(",", Enumerable.Repeat("*", Columns))) };
            for (var i = 0; i < Cards.Length; i++)
            {
                var card = Cards[i].Target is Card variant ? variant.Tile() : Cards[i]();
                Grid.SetColumn(card, i);
                row.Children.Add(card);
            }
            return row;
        }
    }
}
