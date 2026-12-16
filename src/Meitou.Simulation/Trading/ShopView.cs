using Meitou.Simulation.Items;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Trading;

/// <summary>
/// A shop's trader window (docs/game/economy.md "Building shops", <b>Observed</b> decompile): its goods stay in the stock containers (a squad
/// shop's in its <see cref="Shop.Stock"/>) and the window (<see cref="Shop.Window"/>) shows copies of them. Each time the window opens (<c>FUN_1406e6af0</c> makes the shop wrapper <c>FUN_140953850</c> anew) the grid
/// takes a copy of every item of the containers but money (item function 14) by auto-add (<c>FUN_1409528d0</c>; an item with no room grows it by
/// twice its footprint height, <c>FUN_140954ba0</c>) and is arranged (<c>FUN_140749d30</c>). What the trade changes in the grid goes back to the
/// containers (the section callbacks <c>FUN_140952c70</c>, <c>FUN_140952cf0</c>, <c>FUN_140952da0</c>): units taken out leave the containers'
/// matching items (<c>FUN_140952a70</c>), units put in go to the first container that takes them (<c>FUN_1409529e0</c>), and what none takes is
/// destroyed (<c>FUN_140799af0</c>) while its copy stays in the grid. <b>Engine choice</b>: the write-back compares the grid with what it last
/// mirrored (<see cref="Write"/>) where the original reacts to each change. The write-back matches the stack kind and carries its charges.
/// </summary>
sealed class ShopView
{
    /// <summary>
    /// Exact backing objects for packed backpacks shown or lifted from this window.
    /// </summary>
    public ShopLoadedBags LoadedBags { get; } = new();

    /// <summary>
    /// What the grid held when it last matched the containers, by kind of stack (each sample a copy).
    /// </summary>
    List<Kind> _mirrored = [];
    ulong _containersHash;
    readonly InventoryVersions _containerVersions = new(trackClicks: false);

    /// <summary>Physical stock changed outside the trader window since its last write.</summary>
    public bool ContainersChanged(IReadOnlyList<StockBox> boxes) => _containersHash != HashOf(boxes);

    ulong HashOf(IReadOnlyList<StockBox> boxes)
    {
        var hash = new StateHasher();
        foreach (var box in boxes)
        {
            hash.Add(Rng.StableHash(box.Fixture?.Id ?? ""));
            hash.Add(_containerVersions.Read(box.Grid));
        }
        return hash.Value;
    }

    /// <summary>
    /// Whether the grid holds copies the containers follow (built, or a save's goods not yet handed to the containers).
    /// </summary>
    public bool Live { get; private set; }
    /// <summary>
    /// Whether the grid holds an older save's goods that no container has yet (<see cref="Adopt"/>): they wait for all the containers.
    /// </summary>
    public bool Pending { get; private set; }

    /// <summary>
    /// A legacy window with packed goods cannot trade while its physical stock is still waiting for the migration.
    /// </summary>
    public bool AwaitingPackedStock(Shop shop) => Pending && shop.Window.Items.Any(LoadedBagTrade.ContainsGoods);

    /// <summary>
    /// Builds the trader window from canonical goods. An external refresh preserves active receipts only for matching surviving units;
    /// a restock or a freshly opened projection starts without old window receipts.
    /// </summary>
    public void Build(World world, Shop shop, IReadOnlyList<StockBox> boxes, bool preserveReceipts = false)
    {
        var receipts = preserveReceipts ? Receipts(shop.Window) : null;
        var (columns, rows) = shop.ViewSize;
        shop.Window = new Inventory(columns, rows) { StackBonusMult = Shop.StockStackMult };
        var heldBags = LoadedBags.Held(world, shop);

        foreach (var box in boxes)
        {
            foreach (var item in box.Grid.Items)
            {
                if (item.ItemFunction == PlayerSystem.MoneyFunction || heldBags.Contains(item)) continue;
                if (LoadedBagTrade.ContainsGoods(item)) LoadedBags.Show(world, shop.Window, box.Grid, item);
                else PutCopy(shop, item, receipts);
            }
        }

        InventoryCommands.Arrange(world, shop.Window, ItemOwner.Stock, InventoryArrangeReason.StockShown);
        _mirrored = Frozen(Tally(shop.Window.Items));
        _containersHash = HashOf(boxes);
        Live = true;
        Pending = false;
    }

    /// <summary>
    /// One receipt from the previous window, with whether its last covered unit was partly charged.
    /// </summary>
    readonly record struct StockReceipt(ItemInstance Sample, TradeReceipt? Receipt, bool Part);

    /// <summary>
    /// Captures receipt prefixes from the previous projection.
    /// </summary>
    static List<StockReceipt> Receipts(Inventory window)
    {
        var receipts = new List<StockReceipt>();
        foreach (var item in window.Items)
            if (item.Buyback is { } receipt && !LoadedBagTrade.ContainsGoods(item))
                receipts.Add(new(item, receipt, receipt.Units == item.Quantity && HasPart(item)));

        return receipts;
    }

    /// <summary>
    /// Copies one canonical stack, keeping at most its surviving units' receipt coins from the previous window.
    /// </summary>
    static void PutCopy(Shop shop, ItemInstance source, List<StockReceipt>? receipts)
    {
        var copy = source.Copy();
        copy.Buyback = null;
        if (receipts is not null)
        {
            for (int i = 0; i < receipts.Count; i++)
            {
                var prior = receipts[i];
                if (prior.Receipt is not { } receipt || !ReceiptMatches(copy, prior.Sample)) continue;

                bool hasPart = HasPart(copy);
                int full = Math.Min(copy.Quantity - (hasPart ? 1 : 0), receipt.Units - (prior.Part ? 1 : 0));
                bool takePart = prior.Part && full == receipt.Units - 1 && hasPart && copy.Charges == prior.Sample.Charges;
                int count = full + (takePart ? 1 : 0);
                if (count == 0) continue;

                var unit = count == copy.Quantity ? copy : copy.WithQuantity(count);
                if (takePart) unit.Charges = copy.Charges;
                unit.Buyback = receipt.Take(count);
                receipts[i] = prior with { Receipt = receipt.Skip(count) };
                Put(shop.Window, unit);
                if (ReferenceEquals(unit, copy)) return;
                copy.Quantity -= count;
                if (takePart) copy.Charges = copy.MaxCharges;
            }
        }
        Put(shop.Window, copy);
    }

    /// <summary>
    /// Goods of the same intrinsic kind as the prior receipt. Partial charges are matched per unit after the kind is known.
    /// </summary>
    static bool ReceiptMatches(ItemInstance item, ItemInstance prior) => Inventory.SameStack(item, prior)
        && item.Type == prior.Type && item.Level == prior.Level
        && item.Crafter == prior.Crafter && item.Uniform == prior.Uniform && item.ColourId == prior.ColourId
        && (item.MaxCharges > 1 || item.Charges == prior.Charges) && item.AttachSlot == prior.AttachSlot
        && (item.Contents is null && prior.Contents is null || item.Contents is { Items.Count: 0 } && prior.Contents is { Items.Count: 0 });

    /// <summary>
    /// Whether the last unit is partly charged.
    /// </summary>
    static bool HasPart(ItemInstance item) => item.MaxCharges > 1 && item.Charges < item.MaxCharges;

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
    public void Write(World world, Shop shop, IReadOnlyList<StockBox> boxes)
    {
        if (!Live) return;
        if (Pending && !LoadedBags.Adopt(world, shop.Window, boxes)) return;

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
        _containersHash = HashOf(boxes);
        Pending = false;
    }

    /// <summary>
    /// Records a packed bag's simultaneous physical and visual stock changes as already synchronized.
    /// </summary>
    public void PhysicalTrade(IReadOnlyList<StockBox> boxes) => _containersHash = HashOf(boxes);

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
    /// The units of <paramref name="items"/> by kind of stack (<see cref="Kind.Is"/>), each sample one of the items.
    /// </summary>
    static List<Kind> Tally(IEnumerable<ItemInstance> items)
    {
        var tally = new List<Kind>();

        foreach (var item in items)
        {
            if (LoadedBagTrade.ContainsGoods(item)) continue;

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
    /// Removes goods from the first matching containers, preserving remaining charges when several stacks were shown as one.
    /// </summary>
    static void Remove(IReadOnlyList<StockBox> boxes, Kind kind, int units, double charges)
    {
        foreach (var box in boxes)
        {
            foreach (var item in box.Grid.Items.Where(i => !LoadedBagTrade.ContainsGoods(i) && kind.Is(i, i.Contents is not null)).ToList())
            {
                int take = RemoveUnits(box.Grid, item, units, ref charges);
                units -= take;
                if (units <= 0 && charges <= 0) return;
            }
        }
    }

    /// <summary>
    /// Removes charge-bearing stock by charge and ordinary stock by count. Returns the number of whole units removed.
    /// </summary>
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
        else item.Quantity -= Math.Min(before, Math.Max(0, units));

        if (item.Quantity == 0) grid.Items.Remove(item);
        return before - item.Quantity;
    }

    /// <summary>
    /// Puts <paramref name="units"/> of <paramref name="kind"/> (a sample of the grid's own items) into the first containers that take them, a bag
    /// one by one with a copy of what it holds; what none takes is lost.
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

    /// <summary>
    /// Charges across every unit of a stack with consumable charges.
    /// </summary>
    static double TotalCharges(ItemInstance item) => item.MaxCharges > 1 ? (item.Quantity - 1) * (double)item.MaxCharges + item.Charges : 0;

    /// <summary>
    /// Expresses a quantity of charges as full units and the final partial unit.
    /// </summary>
    static void SetCharges(ItemInstance item, double charges)
    {
        item.Quantity = (int)Math.Ceiling(charges / item.MaxCharges);
        item.Charges = charges > 0 ? (float)(charges - (item.Quantity - 1) * (double)item.MaxCharges) : 0;
    }

    /// <summary>
    /// A kind of stack in the grid and its units: items that would share a stack (<see cref="Inventory.SameStack"/>) and have the same
    /// instance-distinguishing attributes (quality, level, limb wear/damage/stun, crafter, uniform, colour, type and slot), bags apart from the rest.
    /// </summary>
    readonly record struct Kind(ItemInstance Sample, bool Bag, int Units, double Charges)
    {
        /// <summary>
        /// Whether <paramref name="item"/> (<paramref name="bag"/>: a bag) is of this kind.
        /// </summary>
        public bool Is(ItemInstance item, bool bag) => bag == Bag && Inventory.SameStack(Sample, item)
            && Sample.Type == item.Type && Sample.AttachSlot == item.AttachSlot
            && Sample.Quality == item.Quality && Sample.Level == item.Level
            && Sample.LimbDamage == item.LimbDamage && Sample.LimbWear == item.LimbWear && Sample.LimbStun == item.LimbStun
            && Sample.Crafter == item.Crafter && Sample.Uniform == item.Uniform && Sample.ColourId == item.ColourId;
    }
}
