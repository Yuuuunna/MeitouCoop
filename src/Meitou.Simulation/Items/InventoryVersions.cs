using System.Runtime.CompilerServices;

namespace Meitou.Simulation.Items;

/// <summary>
/// Tracks world-session inventory revisions and intrinsic per-item evidence stamps without mutating untouched items.
/// </summary>
public sealed class InventoryVersions
{
    internal sealed class Stamp
    {
        internal readonly List<ItemState> Items = [];
        public ulong Revision;
    }

    internal readonly record struct ItemState(
        ItemInstance Instance,
        Inventory? Contents,
        string Section,
        int X,
        int Y,
        int Quantity,
        float Quality,
        string Material,
        string Company,
        int Level,
        string Colour,
        string Crafter,
        string Uniform,
        float Charges,
        float MaxCharges,
        float LimbDamage,
        float LimbWear,
        float LimbStun,
        StolenMark Mark,
        bool Locked,
        bool Death,
        bool Unique,
        int Function,
        TradeReceipt? Receipt,
        bool Rotated,
        string ModTag,
        string Tags)
    {
        public static ItemState Of(ItemInstance item) => new(
            item, item.Contents, item.Section, item.X, item.Y, item.Quantity, item.Quality,
            item.MaterialId, item.CompanyId, item.Level, item.ColourId, item.Crafter, item.Uniform,
            item.Charges, item.MaxCharges, item.LimbDamage, item.LimbWear, item.LimbStun,
            item.Mark, item.LockedOn, item.Death, item.Unique, item.ItemFunction, item.Buyback,
            item.Rotated, item.ModTag, item.Tags);
    }

    sealed record ReferenceStamp(ItemState State, ulong Contents, ulong Id);

    readonly ConditionalWeakTable<Inventory, Stamp> _stamps = new();
    readonly ConditionalWeakTable<ItemInstance, ReferenceStamp> _references = new();
    ulong _revision;

    ulong Next() => Interlocked.Increment(ref _revision);

    /// <summary>
    /// Issues or reuses an intrinsic evidence stamp for <paramref name="item"/> independent of grid coordinates or rotation.
    /// </summary>
    public ulong ReferenceOf(ItemInstance item)
    {
        var state = ItemState.Of(item) with { Section = "", X = 0, Y = 0, Rotated = false };
        ulong contents = item.Contents is { } bag ? Read(bag) : 0;
        if (_references.TryGetValue(item, out var stamp) && stamp.State == state && stamp.Contents == contents)
            return stamp.Id;

        ulong id = Next();
        _references.AddOrUpdate(item, new ReferenceStamp(state, contents, id));
        return id;
    }

    /// <summary>
    /// Checks whether <paramref name="item"/> still matches an already-issued intrinsic reference <paramref name="id"/>.
    /// </summary>
    public bool MatchesReference(ItemInstance item, ulong id) =>
        _references.TryGetValue(item, out var stamp) && stamp.Id == id && ReferenceOf(item) == id;

    /// <summary>
    /// Returns the monotonic revision of <paramref name="inventory"/>, advancing only when its item stream or attributes changed.
    /// </summary>
    public ulong Read(Inventory inventory)
    {
        var stamp = _stamps.GetOrCreateValue(inventory);
        int index = 0;
        if (stamp.Revision != 0 && Matches(inventory.Items, stamp.Items, ref index) && index == stamp.Items.Count)
            return stamp.Revision;

        stamp.Items.Clear();
        Capture(inventory.Items, stamp);
        stamp.Revision = Next();
        return stamp.Revision;
    }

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

    static void Capture(List<ItemInstance>? items, Stamp stamp)
    {
        if (items is null) return;
        foreach (var item in items)
        {
            stamp.Items.Add(ItemState.Of(item));
            if (item.Contents is { } bag) Capture(bag.Items, stamp);
        }
    }
}
