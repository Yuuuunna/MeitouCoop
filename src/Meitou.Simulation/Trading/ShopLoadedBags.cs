using System.Runtime.CompilerServices;
using Meitou.Simulation.Items;

namespace Meitou.Simulation.Trading;

/// <summary>
/// Binds each visual backpack to its exact physical stock item. A packed backpack only changes physical ownership on a paid trade.
/// </summary>
sealed class ShopLoadedBags
{
    /// <summary>
    /// A physical shop grid cell ready to accept a whole backpack.
    /// </summary>
    public readonly record struct Cell(Inventory Grid, int X, int Y)
    {
        /// <summary>
        /// Places the exact object into a previously checked free cell.
        /// </summary>
        public void Put(ItemInstance item)
        {
            (item.Section, item.X, item.Y) = ("main", X, Y);
            Grid.Items.Add(item);
        }
    }

    /// <summary>
    /// The canonical backpack and the evidence captured when it was projected or lifted.
    /// </summary>
    public sealed record Source(Inventory Grid, ItemInstance Item, ulong Evidence)
    {
        /// <summary>
        /// A reservation on the window is valid only while the same physical backpack is available without changes to the goods.
        /// </summary>
        public bool Current(World world) => Grid.Items.Contains(Item) && world.MatchesReference(Item, Evidence);
    }

    /// <summary>
    /// Display objects, including a cursor's display object, hold the association only for as long as they are in use.
    /// </summary>
    readonly ConditionalWeakTable<ItemInstance, Source> _sources = new();

    /// <summary>
    /// Returns the source of this specific projected backpack.
    /// </summary>
    public Source? Find(ItemInstance projection) => _sources.TryGetValue(projection, out var source) ? source : null;

    /// <summary>
    /// Physical backpacks hidden by a stock lift that a stock refresh must not offer twice.
    /// </summary>
    public HashSet<ItemInstance> Held(World world, Shop shop) => [.. world.Players.All.Select(player => player.State.Held)
        .Where(held => held?.SourceShop == shop)
        .Select(held => Find(held!.Item))
        .OfType<Source>()
        .Where(source => source.Current(world))
        .Select(source => source.Item)];

    /// <summary>
    /// Adds a display copy of the whole backpack, keeping its source separate from loose stock.
    /// </summary>
    public void Show(World world, Inventory window, Inventory grid, ItemInstance item, int? x = null, int y = 0)
    {
        if (!FitsWindow(window, item)) return;

        var copy = item.Copy();
        if (x is { } px && FitsAt(window, item, px, y)) new Cell(window, px, y).Put(copy);
        else if (ShopView.FindCell(window, item.Width, item.Height, out int cx, out int cy)) new Cell(window, cx, cy).Put(copy);
        else throw new InvalidOperationException("The packed backpack does not fit its stock window.");

        _sources.Add(copy, new(grid, item, world.ReferenceOf(item)));
    }

    /// <summary>
    /// The merged shop grid can grow downward to display the backpack.
    /// </summary>
    public static bool FitsWindow(Inventory window, ItemInstance item) => item is { Quantity: 1, Width: > 0, Height: > 0 } && item.Width <= window.Width;

    /// <summary>
    /// A chosen grid cell must be within bounds and clear of other objects.
    /// </summary>
    public static bool FitsAt(Inventory grid, ItemInstance item, int x, int y) => x >= 0 && y >= 0
        && x <= grid.Width - item.Width && y <= grid.Height - item.Height && grid.IsFree("main", x, y, item.Width, item.Height);

    /// <summary>
    /// Resolves the first real storage that accepts and fits the entire backpack, without changing any stock.
    /// </summary>
    public static Cell? FindCell(IReadOnlyList<StockBox> boxes, ItemInstance item)
    {
        foreach (var box in boxes)
        {
            if (box.Data?.TakesByHand(item.Record, item.Type) == false || box.Grid.LimitOf(item) < item.Quantity) continue;
            if (box.Grid.FindCell("main", item.Width, item.Height, out int x, out int y)) return new(box.Grid, x, y);
        }

        return null;
    }

    /// <summary>
    /// Migrates packed goods from an older save when the physical stock can hold all of them.
    /// </summary>
    public bool Adopt(World world, Inventory window, IReadOnlyList<StockBox> boxes)
    {
        var goods = window.Items.Where(LoadedBagTrade.ContainsGoods).ToArray();
        if (goods.Length == 0) return true;

        var pairs = boxes.DistinctBy(box => box.Grid).Select(box => (Live: box, Trial: box with { Grid = box.Grid.Copy() })).ToArray();
        var trials = pairs.Select(pair => pair.Trial).ToArray();
        var originals = pairs.ToDictionary(pair => pair.Trial.Grid, pair => pair.Live.Grid);
        var planned = new List<(ItemInstance Projection, ItemInstance Item, Cell Cell)>(goods.Length);
        foreach (var projection in goods)
        {
            var item = projection.Copy();
            if (!FitsWindow(window, item) || FindCell(trials, item) is not { } cell) return false;

            cell.Put(item);
            planned.Add((projection, item, cell with { Grid = originals[cell.Grid] }));
        }

        foreach (var (projection, item, cell) in planned)
        {
            cell.Put(item);
            _sources.Add(projection, new(cell.Grid, item, world.ReferenceOf(item)));
        }

        return true;
    }
}
