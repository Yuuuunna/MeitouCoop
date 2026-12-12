using System.Runtime.CompilerServices;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Items;

/// <summary>
/// World-session inventory revisions, including object replacement with identical visible token fields.
/// </summary>
internal sealed class InventoryVersions(bool trackClicks = true)
{
    /// <summary>
    /// The last observed state of an inventory or a machine's finished items.
    /// </summary>
    internal sealed class Stamp
    {
        /// <summary>
        /// Items in the same depth-first order used for inventory tokens.
        /// </summary>
        internal readonly List<ItemState> Items = [];

        /// <summary>
        /// The revision issued for this state.
        /// </summary>
        public ulong Revision;

        /// <summary>
        /// A destination may accept automatic placement across unrelated edits only while the worn bag is the same.
        /// </summary>
        internal Inventory? Bag;

        /// <summary>
        /// Superseded revisions of this inventory, allocated only on mutation.
        /// </summary>
        internal RecentRevisions<Inventory?>? Previous;

        /// <summary>
        /// Current visible cells, rebuilt with the revision after list indices shift. A site uses direct indices.
        /// </summary>
        internal Dictionary<(string Section, int X, int Y), (int Flat, int Direct)>? Cells;

        /// <summary>
        /// Accepts a recently displayed revision of this grid, never one from another inventory.
        /// </summary>
        internal bool Recognizes(ulong revision) => revision != 0 &&
            (Revision == revision || Previous?.TryGet(revision, out var bag) == true && ReferenceEquals(Bag, bag));
    }

    /// <summary>
    /// Mutable item data copied out of the original instance so direct edits remain visible.
    /// </summary>
    internal readonly record struct ItemState(ItemInstance Instance, Inventory? Contents, string Section, int X, int Y, int Quantity, float Quality,
        string Material, string Company, int Level, string Colour, string Crafter, string Uniform, float Charges, float MaxCharges,
        float LimbDamage, float LimbWear, float LimbStun, StolenMark Mark, bool Locked, bool Death, bool Unique, int Function, TradeReceipt? Receipt, bool Rotated, string Tags)
    {
        /// <summary>
        /// Captures one item and the identity of its nested grid.
        /// </summary>
        public static ItemState Of(ItemInstance item) => new(item, item.Contents, item.Section, item.X, item.Y, item.Quantity, item.Quality,
            item.MaterialId, item.CompanyId, item.Level, item.ColourId, item.Crafter, item.Uniform, item.Charges, item.MaxCharges,
            item.LimbDamage, item.LimbWear, item.LimbStun, item.Mark, item.LockedOn, item.Death, item.Unique, item.ItemFunction, item.Buyback, item.Rotated, item.Tags);
    }

    /// <summary>
    /// Revisions owned by live inventory instances.
    /// </summary>
    readonly ConditionalWeakTable<Inventory, Stamp> _stamps = new();

    /// <summary>
    /// Last issued inventory revision.
    /// </summary>
    ulong _revision;

    /// <summary>
    /// Character projections can publish distinct stacks on parallel workers.
    /// </summary>
    ulong Next() => Interlocked.Increment(ref _revision);

    /// <summary>
    /// Evidence stamps follow one stack's native identity and intrinsic state, independently of its placement.
    /// </summary>
    readonly ConditionalWeakTable<ItemInstance, ReferenceStamp> _references = new();

    /// <summary>
    /// The most recently issued intrinsic state of an item.
    /// </summary>
    sealed record ReferenceStamp(ItemState State, ulong Contents, ulong Id);

    /// <summary>
    /// Issues or reuses the authority's evidence stamp. Coordinates, section and rotation are not evidence about the goods.
    /// </summary>
    internal ulong ReferenceOf(ItemInstance item)
    {
        var state = ItemState.Of(item) with { Section = "", X = 0, Y = 0, Rotated = false };
        ulong contents = item.Contents is { } bag ? Read(bag) : 0;
        if (_references.TryGetValue(item, out var stamp) && stamp.State == state && stamp.Contents == contents) return stamp.Id;

        var id = Next();
        _references.AddOrUpdate(item, new(state, contents, id));
        return id;
    }

    /// <summary>
    /// Rechecks only an already issued candidate; untouched items are not issued ids by a lookup.
    /// </summary>
    internal bool MatchesReference(ItemInstance item, ulong id) =>
        _references.TryGetValue(item, out var stamp) && stamp.Id == id && ReferenceOf(item) == id;

    /// <summary>
    /// Reads the live inventory during a serial world phase.
    /// </summary>
    public ulong Read(Inventory inventory) => Read(_stamps.GetOrCreateValue(inventory), inventory.Items);

    /// <summary>
    /// Reads a loose list of items without making a temporary inventory.
    /// </summary>
    internal ulong Read(Stamp stamp, List<ItemInstance>? items)
    {
        int index = 0;
        if (stamp.Revision != 0 && Matches(items, stamp.Items, ref index) && index == stamp.Items.Count) return stamp.Revision;

        if (trackClicks && stamp.Revision != 0 && items is not null)
        {
            (stamp.Previous ??= new()).Remember(stamp.Revision, stamp.Bag);
            (stamp.Cells ??= []).Clear();
        }
        stamp.Items.Clear();
        stamp.Bag = null;
        Capture(items, stamp, root: true);
        stamp.Revision = Next();
        return stamp.Revision;
    }

    /// <summary>
    /// Compares the depth-first item stream directly against the saved state.
    /// </summary>
    static bool Matches(List<ItemInstance>? items, List<ItemState> saved, ref int index)
    {
        if (items is null) return true;

        foreach (var item in items)
        {
            if (index >= saved.Count || saved[index++] != ItemState.Of(item)) return false;
            if (item.Contents is { } bag && !Matches(bag.Items, saved, ref index)) return false;
        }

        return true;
    }

    /// <summary>
    /// Refreshes the cached item stream after a change.
    /// </summary>
    static void Capture(List<ItemInstance>? items, Stamp stamp, bool root, bool worn = false)
    {
        if (items is null) return;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (root || worn) stamp.Cells?.TryAdd((item.Section, item.X, item.Y), (stamp.Items.Count, root ? i : -1));
            stamp.Items.Add(ItemState.Of(item));
            if (item.Contents is not { } bag) continue;

            bool attached = root && item.Section == "backpack_attach";
            if (attached) stamp.Bag = bag;
            Capture(bag.Items, stamp, false, attached);
        }
    }

    /// <summary>
    /// A player can keep taking one unit from their own partially depleted stack, never from a replacement or another player's split.
    /// </summary>
    sealed record Remainder(PlayerId Player, Inventory Grid, ulong Current, RecentRevisions<int> Quantities);

    /// <summary>
    /// Only partially moved stacks need a continuation.
    /// </summary>
    readonly ConditionalWeakTable<ItemInstance, Remainder> _remainders = new();

    /// <summary>
    /// Remember a committed decrement only when every other property of the original stack stayed intact.
    /// </summary>
    void Decrement(PlayerId player, Inventory grid, ItemState before, ulong reference, int units)
    {
        var item = before.Instance;
        if (units >= before.Quantity || ItemState.Of(item) != (before with { Quantity = before.Quantity - units }))
        {
            _remainders.Remove(item);
            return;
        }

        var history = _remainders.TryGetValue(item, out var old) && old.Player == player && old.Grid == grid && old.Current == reference
            ? old.Quantities : new RecentRevisions<int>();
        history.Remember(reference, before.Quantity);
        _remainders.AddOrUpdate(item, new(player, grid, ReferenceOf(item), history));
    }

    /// <summary>
    /// An echo of an earlier quantity is usable only by the issuer who took every missing unit.
    /// </summary>
    bool OwnSplit(PlayerId player, Inventory grid, ItemInstance item, InventoryItemToken token, ulong reference) =>
        _remainders.TryGetValue(item, out var split) && split.Player == player && split.Grid == grid && split.Current == reference
        && split.Quantities.TryGet(token.ReferenceStamp, out int quantity) && quantity == token.Quantity;

    /// <summary>
    /// Resolve native automatic placement. Explicit storage cells and legacy index-only inputs keep strict revisions.
    /// </summary>
    internal bool Resolve(SimCommand command, Inventory source, ulong revision, InventoryItemToken token,
        Inventory? destination, ulong target, out InventoryItemToken current, out ItemInstance item, bool site = false)
    {
        current = token;
        item = null!;
        bool local = command.Issuer is null;
        bool stamped = !local && token.ReferenceStamp != 0;
        if (destination is not null && !MatchesGrid(destination, target, local, stamped)) return false;

        ulong live = Read(source);
        var stamp = _stamps.GetOrCreateValue(source);
        bool exact = live == revision || local && revision == 0;
        if (!exact && (!stamped || !stamp.Recognizes(revision))) return false;

        int index = token.Index;
        if (index < 0) return false;
        if (!exact)
        {
            string section = site && command is Production.TakeFromMachine take ? GroundBags.GridSection(take.Site) : token.Section;
            if (stamp.Cells?.TryGetValue((section, token.X, token.Y), out var at) != true) return false;
            index = site ? at.Direct : at.Flat;
        }
        if (site && (uint)index >= source.Items.Count || (uint)index >= stamp.Items.Count) return false;

        item = site ? source.Items[index] : stamp.Items[index].Instance;
        current = token with { Index = index };
        if (!stamped) return HeldItems.Matches(item, current, !site);

        var actor = command.Issuer!.Value;
        ulong reference = ReferenceOf(item);
        if (reference != token.ReferenceStamp)
        {
            if (exact || !OwnSplit(actor, source, item, token, reference)) return false;
            current = current with { Quantity = item.Quantity, ReferenceStamp = reference };
        }
        if (!HeldItems.Matches(item, current, !site)) return false;
        if (item.Quantity > 1)
        {
            var before = ItemState.Of(item);
            (command.Operation ??= new()).Committed = units => Decrement(actor, source, before, reference, units);
        }
        return true;
    }

    /// <summary>
    /// Automatic destinations re-evaluate room and equipment against live state. A missing or replaced grid is never a candidate.
    /// </summary>
    bool MatchesGrid(Inventory grid, ulong revision, bool local, bool stamped) =>
        local && revision == 0 || Read(grid) == revision || stamped && _stamps.GetOrCreateValue(grid).Recognizes(revision);
}
