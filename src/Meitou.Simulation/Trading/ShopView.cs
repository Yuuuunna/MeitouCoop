using Meitou.Simulation.Items;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Trading;

/// <summary>
/// A shop's trader window (docs/game/economy.md "Building shops", <b>Observed</b> decompile): its goods stay in the stock containers (a squad
/// shop's in its <see cref="Shop.Stock"/>) and the window (<see cref="Shop.Window"/>) shows copies of them. The write-back compares the grid with
/// what it last mirrored (<see cref="Write"/>), distinguishing same-record instances by quality, level, limb wear/damage/stun, crafter, uniform,
/// colour, unique flag, and consumable charges so instance-level trades (<see cref="TradeSystem.TradeItem"/>) remove and add the exact matching
/// backing items.
/// </summary>
sealed class ShopView
{
    /// <summary>
    /// What the grid held when it last matched the containers, by kind of stack (each sample a copy).
    /// </summary>
    List<Kind> _mirrored = [];

    /// <summary>
    /// Whether the grid holds copies the containers follow (built, or a save's goods not yet handed to the containers).
    /// </summary>
    public bool Live { get; private set; }

    /// <summary>
    /// Whether the grid holds an older save's goods that no container has yet (<see cref="Adopt"/>): they wait for all the containers.
    /// </summary>
    public bool Pending { get; private set; }

    /// <summary>
    /// Builds the trader window from what <paramref name="boxes"/> hold.
    /// </summary>
    public void Build(World world, Shop shop, IReadOnlyList<StockBox> boxes)
    {
        var (columns, rows) = shop.ViewSize;
        shop.Window = new Inventory(columns, rows) { StackBonusMult = Shop.StockStackMult };

        foreach (var box in boxes)
        {
            foreach (var item in box.Grid.Items)
                if (item.ItemFunction != PlayerSystem.MoneyFunction) Put(shop.Window, item.Copy());
        }

        InventoryCommands.Arrange(world, shop.Window, ItemOwner.Stock, InventoryArrangeReason.StockShown);
        _mirrored = Frozen(Tally(shop.Window.Items));
        Live = true;
        Pending = false;
    }

    /// <summary>
    /// The grid holds goods the containers do not (an older save's stock, read into it): the next <see cref="Write"/> hands them all over.
    /// </summary>
    public void Adopt()
    {
        _mirrored = [];
        Live = true;
        Pending = true;
    }

    /// <summary>
    /// Writes what changed in the grid since it last matched into <paramref name="boxes"/>: units gone leave them, new units go in.
    /// </summary>
    public void Write(Shop shop, IReadOnlyList<StockBox> boxes)
    {
        if (!Live) return;

        var now = Tally(shop.Window.Items);
        bool changed = false;

        foreach (var was in _mirrored)
        {
            var left = Matching(now, was);
            int units = was.Units - left.Units;
            double charges = was.Charges - left.Charges;
            if (units <= 0 && charges <= 0) continue;

            Remove(boxes, was, units, charges);
            changed = true;
        }

        foreach (var kind in now)
        {
            var was = Matching(_mirrored, kind);
            int units = kind.Units - was.Units;
            double charges = kind.Charges - was.Charges;
            if (units <= 0 && charges <= 0) continue;

            Add(boxes, kind, units, charges);
            changed = true;
        }

        if (changed) _mirrored = Frozen(now);
        Pending = false;
    }

    /// <summary>
    /// Empties the window back to its first size (its goods are the containers').
    /// </summary>
    public void Drop(Shop shop)
    {
        var (columns, rows) = shop.ViewSize;
        shop.Window = new Inventory(columns, rows) { StackBonusMult = Shop.StockStackMult };
        _mirrored = [];
        Live = false;
        Pending = false;
    }

    /// <summary>
    /// Auto-adds <paramref name="item"/> to the trader window's grid (<c>ShopTraderInventorySection::addItem</c>, <c>FUN_140954ba0</c>), growing
    /// it by twice the item's height while it has no room; false when the item is wider than the grid.
    /// </summary>
    internal static bool Put(Inventory window, ItemInstance item)
    {
        if (item.Width > window.Width || item.Height <= 0) return false;

        while (!window.AddTo("main", item)) window.Grow(2 * item.Height);
        return true;
    }

    /// <summary>
    /// First free cell in the trader window's grid for a <paramref name="width"/> x <paramref name="height"/> footprint, growing the grid by twice
    /// <paramref name="height"/> while it has no room (<c>FUN_140954ba0</c>); false when the footprint is wider than the grid.
    /// </summary>
    internal static bool FindCell(Inventory window, int width, int height, out int x, out int y)
    {
        if (width > window.Width || height <= 0)
        {
            x = y = 0;
            return false;
        }

        while (!window.FindCell("main", width, height, out x, out y)) window.Grow(2 * height);
        return true;
    }

    /// <summary>
    /// The units and charges of <paramref name="items"/> by kind of stack (<see cref="Kind.Is"/>), each sample one of the items.
    /// </summary>
    static List<Kind> Tally(IEnumerable<ItemInstance> items)
    {
        var tally = new List<Kind>();

        foreach (var item in items)
        {
            bool bag = item.Contents is not null;
            int k = tally.FindIndex(t => t.Is(item, bag));
            double charges = TotalCharges(item);

            if (k < 0) tally.Add(new Kind(item, bag, item.Quantity, charges));
            else
            {
                var kind = tally[k];
                tally[k] = kind with { Units = kind.Units + item.Quantity, Charges = kind.Charges + charges };
            }
        }

        return tally;
    }

    /// <summary>
    /// <paramref name="tally"/> with each sample copied, so later changes to the grid's items leave it alone.
    /// </summary>
    static List<Kind> Frozen(List<Kind> tally) => [.. tally.Select(k => k with { Sample = k.Sample.WithQuantity(k.Units) })];

    /// <summary>
    /// The matching kind in <paramref name="tally"/>; an absent kind contributes no units or charges.
    /// </summary>
    static (int Units, double Charges) Matching(List<Kind> tally, Kind kind)
    {
        foreach (var k in tally)
            if (k.Is(kind.Sample, kind.Bag)) return (k.Units, k.Charges);

        return default;
    }

    /// <summary>
    /// Removes goods from the first matching containers, preserving remaining charges and distinct instance attributes.
    /// </summary>
    static void Remove(IReadOnlyList<StockBox> boxes, Kind kind, int units, double charges)
    {
        foreach (var box in boxes)
        {
            foreach (var item in box.Grid.Items.Where(i => kind.Is(i, i.Contents is not null)).ToList())
            {
                int take = RemoveUnits(box.Grid, item, units, ref charges);
                units -= take;
                if (units <= 0 && charges <= 0) return;
            }
        }
    }

    static int RemoveUnits(Inventory grid, ItemInstance item, int units, ref double charges)
    {
        int before = item.Quantity;
        double total = TotalCharges(item);
        if (total > 0)
        {
            double take = Math.Min(total, Math.Max(0, charges));
            charges -= take;
            SetCharges(item, total - take);
        }
        else
        {
            item.Quantity -= Math.Min(before, Math.Max(0, units));
        }

        if (item.Quantity == 0) grid.Items.Remove(item);
        return before - item.Quantity;
    }

    /// <summary>
    /// Puts <paramref name="units"/> of <paramref name="kind"/> into the first containers that take them.
    /// </summary>
    static void Add(IReadOnlyList<StockBox> boxes, Kind kind, int units, double charges)
    {
        for (int k = 0; k < (kind.Bag ? units : 1); k++)
        {
            var copy = kind.Bag ? kind.Sample.Copy() : kind.Sample.WithQuantity(Math.Max(1, units));
            copy.Buyback = null;
            if (charges > 0) SetCharges(copy, charges);
            else if (copy.MaxCharges > 1) copy.Charges = 0;

            foreach (var box in boxes)
                if (box.Take(copy)) break;
        }
    }

    static double TotalCharges(ItemInstance item) =>
        item.MaxCharges > 1 ? (item.Quantity - 1) * (double)item.MaxCharges + item.Charges : 0;

    static void SetCharges(ItemInstance item, double charges)
    {
        item.Quantity = (int)Math.Ceiling(charges / item.MaxCharges);
        item.Charges = charges > 0 ? (float)(charges - (item.Quantity - 1) * (double)item.MaxCharges) : 0;
    }

    /// <summary>
    /// A kind of stack in the grid and its units: items that share <see cref="Inventory.SameStack"/> and have identical instance-distinguishing
    /// attributes (unique flag, quality, level, limb wear/damage/stun, crafter, uniform, colour, type, and attach slot), bags apart from the rest.
    /// </summary>
    readonly record struct Kind(ItemInstance Sample, bool Bag, int Units, double Charges)
    {
        /// <summary>
        /// Whether <paramref name="item"/> (<paramref name="bag"/>: a bag) is of this kind.
        /// </summary>
        public bool Is(ItemInstance item, bool bag) =>
            bag == Bag
            && item.Unique == Sample.Unique
            && Inventory.SameStack(Sample, item)
            && Sample.Type == item.Type
            && Sample.AttachSlot == item.AttachSlot
            && Sample.Quality == item.Quality
            && Sample.Level == item.Level
            && Sample.LimbDamage == item.LimbDamage
            && Sample.LimbWear == item.LimbWear
            && Sample.LimbStun == item.LimbStun
            && Sample.Crafter == item.Crafter
            && Sample.Uniform == item.Uniform
            && Sample.ColourId == item.ColourId;
    }
}
