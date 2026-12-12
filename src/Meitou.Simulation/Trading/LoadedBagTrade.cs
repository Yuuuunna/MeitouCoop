using System.Runtime.CompilerServices;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Trading;

/// <summary>
/// Validates the sealed contents and the exact buy-back of a packed backpack traded as a single object.
/// </summary>
sealed class LoadedBagTrade
{
    /// <summary>
    /// An item's evidence for a packed sale. Only the shell can change placement between the sale and its reversal.
    /// </summary>
    readonly record struct Line(InventoryVersions.ItemState State, bool Locked)
    {
        /// <summary>
        /// Captures identity, commercial condition and the full stolen mark, independently of the shell's placement.
        /// </summary>
        public static Line Of(ItemInstance item, bool shell = false)
        {
            var state = InventoryVersions.ItemState.Of(item) with { Receipt = null };
            if (shell) state = state with { Section = "", X = 0, Y = 0, Rotated = false };

            return new(state, item.Lock is { EffectivelyLocked: true });
        }
    }

    /// <summary>
    /// A packed sale's total cats and the exact goods eligible for a reversal in the same trade window.
    /// </summary>
    sealed record Receipt(bool Sell, long Price, Line Shell, Line[] Contents);

    /// <summary>
    /// Undo rights are attached to original objects for this window and do not transfer to stock projections or stack copies.
    /// </summary>
    readonly ConditionalWeakTable<ItemInstance, Receipt> _receipts = new();

    /// <summary>
    /// A container carrying goods and requiring a whole-object trade.
    /// </summary>
    public static bool ContainsGoods(ItemInstance item) => item.Contents is { Items.Count: > 0 };

    /// <summary>
    /// The backpack and each stack offered with it. Nested containers are refused before settlement.
    /// </summary>
    public static IEnumerable<ItemInstance> Goods(ItemInstance bag) => bag.Contents!.Items.Prepend(bag);

    /// <summary>
    /// Checks that this is one movable bag and its original grid can legally hold every offered stack.
    /// </summary>
    public static bool CanTrade(ItemInstance bag)
    {
        if (bag is not { Quantity: 1, Contents: { } grid } || !Movable(bag)) return false;

        var occupied = new HashSet<(int X, int Y)>();
        return grid.Items.All(item => Movable(item) && item.Contents is null && item.ItemFunction != PlayerSystem.MoneyFunction
            && item.Section is "main" or "backpack_content" && item.Quantity <= grid.LimitOf(item)
            && item.X >= 0 && item.Y >= 0 && item.X <= grid.Width - item.Width && item.Y <= grid.Height - item.Height
            && MarkCells(occupied, item));
    }

    /// <summary>
    /// Rejects malformed goods whose footprints overlap inside the sealed backpack.
    /// </summary>
    static bool MarkCells(HashSet<(int X, int Y)> occupied, ItemInstance item)
    {
        for (int y = item.Y; y < item.Y + item.Height; y++)
            for (int x = item.X; x < item.X + item.Width; x++)
                if (!occupied.Add((x, y))) return false;

        return true;
    }

    /// <summary>
    /// Death-only goods and effectively locked items cannot be sold by hiding them inside a backpack.
    /// </summary>
    static bool Movable(ItemInstance item) => item.Quantity > 0 && item.Width > 0 && item.Height > 0 && !item.Death
        && item.Lock is not { EffectivelyLocked: true };

    /// <summary>
    /// Totals line prices without wrapping into an affordable price.
    /// </summary>
    public static long? Total(ItemInstance bag, Func<ItemInstance, long> price)
    {
        long sum = 0;
        foreach (var item in Goods(bag))
        {
            long line = price(item);
            if (line < 0 || line > long.MaxValue - sum) return null;

            sum += line;
        }

        return sum;
    }

    /// <summary>
    /// A whole bag's validated destination in the customer's main grid or empty equipment slot.
    /// </summary>
    public readonly record struct Destination(Inventory Grid, string Section, int X = 0, int Y = 0)
    {
        /// <summary>
        /// Places the original object, setting the shell upright if equipped.
        /// </summary>
        public void Put(ItemInstance bag)
        {
            (bag.Section, bag.X, bag.Y) = (Section, X, Y);
            if (Section == "backpack_attach") bag.Rotated = false;
            Grid.Items.Add(bag);
        }
    }

    /// <summary>
    /// Plans placement without swapping out a second item. Only a quick move can choose another free cell.
    /// </summary>
    public static Destination? IntoCustomer(CharacterCold owner, ItemInstance bag, string? section, int x, int y, bool equip, bool dragged)
    {
        if (section is not (null or "main" or "backpack_attach")) return null;

        var grid = owner.Inventory!;
        if ((equip || section == "backpack_attach") && InventoryCommands.CanWearBag(grid, bag, owner)) return new(grid, "backpack_attach");
        if (section == "backpack_attach" || InventoryCommands.MainClosed(owner) || grid.LimitOf(bag) < 1) return null;

        if (section == "main" && ShopLoadedBags.FitsAt(grid, bag, x, y)) return new(grid, "main", x, y);
        return !dragged && grid.FindCell("main", bag.Width, bag.Height, out int cx, out int cy) ? new(grid, "main", cx, cy) : null;
    }

    /// <summary>
    /// The exact price paid for these unchanged goods in the opposite direction, if this is a reversal.
    /// </summary>
    public long? Reversal(ItemInstance bag, bool sell)
    {
        if (!_receipts.TryGetValue(bag, out var receipt) || receipt.Sell != sell || receipt.Shell != Line.Of(bag, shell: true)) return null;

        return receipt.Contents.SequenceEqual(bag.Contents!.Items.Select(item => Line.Of(item))) ? receipt.Price : null;
    }

    /// <summary>
    /// Consumes the old rights on every component and issues a single right for the completed trade when the window is open.
    /// </summary>
    public void Complete(ItemInstance bag, bool sell, long price, bool reversible)
    {
        foreach (var item in Goods(bag)) item.Buyback = null;

        _receipts.Remove(bag);
        if (reversible) _receipts.Add(bag, new(!sell, price, Line.Of(bag, shell: true), [.. bag.Contents!.Items.Select(item => Line.Of(item))]));
    }

    /// <summary>
    /// Closing the trade ends buy-back eligibility.
    /// </summary>
    public void Close() => _receipts.Clear();
}
