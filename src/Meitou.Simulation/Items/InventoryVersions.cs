using System.Runtime.CompilerServices;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Items;

/// <summary>
/// World-session inventory revisions, including object replacement with identical visible token fields.
/// </summary>
internal sealed class InventoryVersions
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
    }

    /// <summary>
    /// Mutable item data copied out of the original instance so direct edits remain visible.
    /// </summary>
    internal readonly record struct ItemState(ItemInstance Instance, Inventory? Contents, string Section, int X, int Y, int Quantity, float Quality,
        string Material, string Company, int Level, string Colour, string Crafter, string Uniform, float Charges, float MaxCharges,
        float LimbDamage, float LimbWear, float LimbStun, int StolenFrom, bool Locked, bool Death, bool Unique, int Function, TradeReceipt? Receipt, bool Rotated, string ModTag)
    {
        /// <summary>
        /// Captures one item and the identity of its nested grid.
        /// </summary>
        public static ItemState Of(ItemInstance item) => new(item, item.Contents, item.Section, item.X, item.Y, item.Quantity, item.Quality,
            item.MaterialId, item.CompanyId, item.Level, item.ColourId, item.Crafter, item.Uniform, item.Charges, item.MaxCharges,
            item.LimbDamage, item.LimbWear, item.LimbStun, item.StolenFrom, item.LockedOn, item.Death, item.Unique, item.ItemFunction, item.Buyback, item.Rotated, item.ModTag);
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

        var id = _revision = checked(_revision + 1);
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

        stamp.Items.Clear();
        Capture(items, stamp.Items);
        stamp.Revision = _revision = checked(_revision + 1);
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
    static void Capture(List<ItemInstance>? items, List<ItemState> saved)
    {
        if (items is null) return;

        foreach (var item in items)
        {
            saved.Add(ItemState.Of(item));
            if (item.Contents is { } bag) Capture(bag.Items, saved);
        }
    }
}
