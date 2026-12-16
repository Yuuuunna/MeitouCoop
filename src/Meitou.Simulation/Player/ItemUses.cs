using Meitou.Simulation.Items;

namespace Meitou.Simulation.Player;

/// <summary>
/// A right click on an item a code mod handles (docs/modding.md "Item use"): an item of a player character's own window, with no other character's
/// window to move it to, whose record a mod registered (<see cref="SimulationExtensions.ItemUses"/>). The handler runs in the player system's serial
/// step, before the click would equip or move the item (<see cref="QuickMoves"/>), and only for an item a quick move could act on.
/// </summary>
sealed class ItemUses
{
    /// <summary>
    /// The mods' item use handlers (null: no mods).
    /// </summary>
    internal SimulationExtensions? Extensions { get; set; }

    /// <summary>
    /// Runs the handler of the clicked item's record against its displayed inventory revision. Returns true when the handler used the click or the
    /// revision changed. Units it took out of the inventory are reported to observers (<see cref="ItemUseKind.ModUse"/>).
    /// </summary>
    internal bool Use(World world, QuickMoveItem quick)
    {
        if (!world.MayOrder(quick, quick.Character) || quick.Into != CharacterId.None || Extensions is not { ItemUses.Count: > 0 } extensions) return false;
        if (!extensions.ItemUses.TryGetValue(quick.Item.Record, out var handler)) return false;

        var table = world.Characters;
        if (!table.TryResolveNext(quick.Character, out int s) || table.Cold(s) is not { IsPlayer: true, Inventory: { } root }) return false;
        if (!world.InventoryMatches(quick, root))
        {
            quick.Report(ItemOutcome.Changed);
            return true;
        }

        var item = root.All().ElementAtOrDefault(quick.Item.Index);
        if (!QuickMoves.Clickable(root, item, quick.Item, out _) || item.LockedOn) return false;

        int before = item.Quantity;
        bool used = handler(new ItemUse(world, quick.Character, item, root));
        int gone = 0;
        if (used || world.ItemUseObservers.Active)
            gone = root.All().Contains(item) ? before - item.Quantity : before;
        if (gone > 0) ItemUseObservers.Report(world, ItemUseKind.ModUse, item.Record, quick.Character, null, gone, true);

        if (used)
        {
            quick.Report(ItemOutcome.Moved, Math.Max(0, gone));
            return true;
        }

        if (world.InventoryMatches(quick, root)) return false;

        quick.Report(ItemOutcome.Changed);
        return true;
    }

    /// <summary>
    /// Runs a mod-registered item use handler for any character (player or NPC) on a specific <see cref="ItemInstance"/> in <paramref name="root"/>.
    /// Returns null when no handler is registered for the item's record.
    /// </summary>
    internal PhysicalActionResult? UseDirect(World world, CharacterId actor, ItemInstance item, Inventory root)
    {
        if (Extensions is not { ItemUses.Count: > 0 } extensions || !extensions.ItemUses.TryGetValue(item.Record, out var handler))
            return null;

        int before = item.Quantity;
        bool used = handler(new ItemUse(world, actor, item, root));
        int gone = 0;
        if (used || world.ItemUseObservers.Active)
            gone = root.All().Contains(item) ? before - item.Quantity : before;
        if (gone > 0) ItemUseObservers.Report(world, ItemUseKind.ModUse, item.Record, actor, null, gone, true);
        return new(used, used ? null : "use_refused", item);
    }
}
