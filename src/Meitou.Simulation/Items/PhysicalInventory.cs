using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Items;

/// <summary>
/// Atomic serial inventory, equipment and prosthetic primitives shared by player characters and NPCs (<see cref="PhysicalWorld"/>).
/// Every operation pre-checks before mutating so failures leave inventories, bodies and ground items untouched.
/// </summary>
internal static class PhysicalInventory
{
    #region Equipment

    /// <summary>
    /// Equips a grid item into a free equipment slot (or <paramref name="slot"/> when specified) without evicting existing gear.
    /// </summary>
    internal static PhysicalActionResult EquipItem(World world, PopulationData? data, CharacterId actor, ItemInstance item, string? slot) =>
        ResolveActor(world, actor, out var cold, out _) is { } err ? err : EquipOnCold(data, cold, item, slot);

    /// <summary>
    /// Equips a grid item onto <paramref name="cold"/> into a free equipment slot (or <paramref name="slot"/> when specified) without mutating on failure.
    /// </summary>
    internal static PhysicalActionResult EquipOnCold(PopulationData? data, CharacterCold cold, ItemInstance item, string? slot)
    {
        if (ValidateCold(cold, out var root) is { } actorErr) return actorErr;
        if (ValidateGridUnit(root, item, out var holder) is { } itemErr) return itemErr;
        var (section, x, y, targetErr) = ResolveEquipTarget(root, cold, item, slot);
        if (targetErr is not null) return new(false, targetErr);
        if (section == "backpack_attach" && ReferenceEquals(holder, root.Backpack?.Contents))
            return new(false, "invalid_slot");

        holder.Items.Remove(item);
        item.Rotated = false;
        (item.Section, item.X, item.Y) = (section, x, y);
        root.Items.Add(item);
        Refresh(data, cold);
        return new(true, Item: item);
    }

    /// <summary>
    /// Unequips a worn equipment item into the actor's main grid or worn backpack without mutating on failure.
    /// </summary>
    internal static PhysicalActionResult UnequipItem(World world, PopulationData? data, CharacterId actor, ItemInstance item)
    {
        if (ResolveActor(world, actor, out var cold, out var root) is { } err) return err;
        if (ValidateWorn(root, item) is { } itemErr) return itemErr;

        int index = root.Items.IndexOf(item);
        var trial = root.Copy();
        var trialItem = trial.Items[index];
        trial.Items.RemoveAt(index);
        if (!TryStow(trial, cold, trialItem, forbidBag: item.Section == "backpack_attach"))
            return new(false, "no_inventory_space");

        root.Items.RemoveAt(index);
        TryStow(root, cold, item, forbidBag: item.Section == "backpack_attach");
        Refresh(data, cold);
        return new(true, Item: item);
    }

    /// <summary>
    /// Atomically equips <paramref name="item"/> in place of worn <paramref name="replaced"/>, counting grid cells freed by <paramref name="item"/>.
    /// </summary>
    internal static PhysicalActionResult ReplaceEquipment(World world, PopulationData? data, CharacterId actor, ItemInstance item,
        ItemInstance replaced, string? slot) =>
        ResolveActor(world, actor, out var cold, out _) is { } err ? err : ReplaceEquipmentOnCold(data, cold, item, replaced, slot);

    /// <summary>
    /// Atomically equips <paramref name="item"/> in place of worn <paramref name="replaced"/> on <paramref name="cold"/>, counting grid cells freed by <paramref name="item"/>.
    /// </summary>
    internal static PhysicalActionResult ReplaceEquipmentOnCold(PopulationData? data, CharacterCold cold, ItemInstance item,
        ItemInstance replaced, string? slot)
    {
        if (ValidateCold(cold, out var root) is { } actorErr) return actorErr;
        if (ReferenceEquals(item, replaced)) return new(false, "invalid_item");
        if (ValidateGridUnit(root, item, out var holder) is { } itemErr) return itemErr;
        if (ValidateWorn(root, replaced) is { } repErr) return repErr;

        string targetSection = slot ?? replaced.Section;
        if (slot is not null && !InventoryCommands.IsEquipmentSection(slot)) return new(false, "invalid_slot");
        if (InventoryCommands.SectionSlot(targetSection) != item.AttachSlot) return new(false, "wrong_slot");

        int repIndex = root.Items.IndexOf(replaced);
        bool inBag = !ReferenceEquals(holder, root);
        int itemIndex = holder.Items.IndexOf(item);
        if (replaced.Section == "backpack_attach" && inBag) return new(false, "invalid_slot");

        var trial = root.Copy();
        var trialHolder = inBag ? trial.Backpack!.Contents! : trial;
        var trialItem = trialHolder.Items[itemIndex];
        var trialReplaced = trial.Items[repIndex];
        trialHolder.Items.RemoveAt(itemIndex);
        trial.Items.Remove(trialReplaced);

        var (w, h) = UprightSize(trialItem);
        if (InventoryCommands.FreeEquipCell(trial, trialItem, targetSection, w, h, cold) is not var (x, y))
            return new(false, EquipFailure(cold, targetSection, item));

        trialItem.Rotated = false;
        (trialItem.Section, trialItem.X, trialItem.Y) = (targetSection, x, y);
        trial.Items.Add(trialItem);
        if (!TryStow(trial, cold, trialReplaced, forbidBag: replaced.Section == "backpack_attach"))
            return new(false, "no_inventory_space");

        holder.Items.Remove(item);
        root.Items.Remove(replaced);
        item.Rotated = false;
        (item.Section, item.X, item.Y) = (targetSection, x, y);
        root.Items.Add(item);
        TryStow(root, cold, replaced, forbidBag: replaced.Section == "backpack_attach");
        Refresh(data, cold);
        return new(true, Item: item);
    }

    #endregion

    #region Prosthetics

    /// <summary>
    /// Fits a carried prosthetic onto its matching stump, transferring limb wear once and refreshing body/equipment state.
    /// </summary>
    internal static PhysicalActionResult FitProsthetic(World world, PopulationData? data, CharacterId actor, ItemInstance item) =>
        ResolveActor(world, actor, out var cold, out _) is { } err ? err : FitProstheticOnCold(data, cold, item);

    /// <summary>
    /// Fits a carried prosthetic onto <paramref name="cold"/>'s matching stump, transferring limb wear once and refreshing body/equipment state.
    /// </summary>
    internal static PhysicalActionResult FitProstheticOnCold(PopulationData? data, CharacterCold cold, ItemInstance item)
    {
        if (ValidateCold(cold, out var root) is { } actorErr) return actorErr;
        if (ValidateGridUnit(root, item, out var holder) is { } itemErr) return itemErr;
        if (ResolveLimb(data, cold, item, out var limb, out string section) is { } limbErr) return limbErr;
        if (cold.Medical!.LimbPart(limb.LimbSlot) is not { Limb: LimbState.Stump }) return new(false, "limb_not_stump");
        if (root.Items.Exists(i => i.Section == section)) return new(false, "slot_occupied");

        holder.Items.Remove(item);
        item.Rotated = false;
        (item.Section, item.X, item.Y) = (section, 0, 0);
        root.Items.Add(item);
        cold.Medical.FitReplacement(limb, item, item.LimbDamage, item.LimbWear, item.LimbStun);
        (item.LimbDamage, item.LimbWear, item.LimbStun) = (0, 0, 0);
        Refresh(data, cold);
        return new(true, Item: item);
    }

    /// <summary>
    /// Removes a fitted prosthetic into the actor's inventory, transferring limb wear back once; fails with zero side effects if full.
    /// </summary>
    internal static PhysicalActionResult RemoveProsthetic(World world, PopulationData? data, CharacterId actor, ItemInstance item)
    {
        if (ResolveActor(world, actor, out var cold, out var root) is { } err) return err;
        if (ValidateFittedLimb(cold, root, item, out int limbSlot) is { } limbErr) return limbErr;

        int index = root.Items.IndexOf(item);
        var trial = root.Copy();
        var trialItem = trial.Items[index];
        trial.Items.RemoveAt(index);
        if (!TryStow(trial, cold, trialItem, forbidBag: false)) return new(false, "no_inventory_space");

        root.Items.RemoveAt(index);
        cold.Medical!.RemoveReplacement(limbSlot);
        TryStow(root, cold, item, forbidBag: false);
        Refresh(data, cold);
        return new(true, Item: item);
    }

    /// <summary>
    /// Atomically replaces a fitted prosthetic with a carried replacement for the same limb slot, counting freed grid cells and transferring wear once.
    /// </summary>
    internal static PhysicalActionResult ReplaceProsthetic(World world, PopulationData? data, CharacterId actor, ItemInstance item,
        ItemInstance replaced) =>
        ResolveActor(world, actor, out var cold, out _) is { } err ? err : ReplaceProstheticOnCold(data, cold, item, replaced);

    /// <summary>
    /// Atomically replaces a fitted prosthetic on <paramref name="cold"/> with a carried replacement for the same limb slot.
    /// </summary>
    internal static PhysicalActionResult ReplaceProstheticOnCold(PopulationData? data, CharacterCold cold, ItemInstance item,
        ItemInstance replaced)
    {
        if (ValidateCold(cold, out var root) is { } actorErr) return actorErr;
        if (ReferenceEquals(item, replaced)) return new(false, "invalid_item");
        if (ValidateGridUnit(root, item, out var holder) is { } itemErr) return itemErr;
        if (ValidateFittedLimb(cold, root, replaced, out int limbSlot) is { } repErr) return repErr;
        if (ResolveLimb(data, cold, item, out var limb, out string section) is { } limbErr) return limbErr;
        if (limb.LimbSlot != limbSlot) return new(false, "wrong_slot");

        int repIndex = root.Items.IndexOf(replaced);
        bool inBag = !ReferenceEquals(holder, root);
        int itemIndex = holder.Items.IndexOf(item);
        var trial = root.Copy();
        var trialHolder = inBag ? trial.Backpack!.Contents! : trial;
        var trialReplaced = trial.Items[repIndex];
        trialHolder.Items.RemoveAt(itemIndex);
        trial.Items.Remove(trialReplaced);
        if (!TryStow(trial, cold, trialReplaced, forbidBag: false)) return new(false, "no_inventory_space");

        holder.Items.Remove(item);
        root.Items.Remove(replaced);
        cold.Medical!.RemoveReplacement(limbSlot);
        TryStow(root, cold, replaced, forbidBag: false);
        item.Rotated = false;
        (item.Section, item.X, item.Y) = (section, 0, 0);
        root.Items.Add(item);
        cold.Medical.FitReplacement(limb, item, item.LimbDamage, item.LimbWear, item.LimbStun);
        (item.LimbDamage, item.LimbWear, item.LimbStun) = (0, 0, 0);
        Refresh(data, cold);
        return new(true, Item: item);
    }

    #endregion

    #region Drop, split, rotate and arrange

    /// <summary>
    /// Drops a positive quantity of a grid item ahead of <paramref name="actor"/> using native <see cref="HeldItems.DropAhead"/> rules.
    /// Equipped items must be unequipped first.
    /// </summary>
    internal static PhysicalActionResult DropItem(World world, CharacterId actor, ItemInstance item, int count)
    {
        if (ResolveActor(world, actor, out _, out var root) is { } err) return err;
        if (count <= 0 || count > item.Quantity) return new(false, "invalid_count");
        if (item.LockedOn) return new(false, "item_locked");
        if (item.Death) return new(false, "item_death");
        if (!InventoryCommands.IsGridSection(item.Section)) return new(false, "item_equipped");
        if (count < item.Quantity && item.Contents is not null) return new(false, "cannot_split_container");
        if (HeldItems.HolderOf(root, item) is not { } holder) return new(false, "item_unavailable");

        var unit = count == item.Quantity ? item : HeldItems.Part(item, count);
        if (ReferenceEquals(unit, item)) holder.Items.Remove(item);
        HeldItems.DropAhead(world, actor.Slot, unit);
        int groundId = world.GroundItems.All is [.., var last] && ReferenceEquals(last.Item, unit) ? last.Id : 0;
        return new(true, Item: unit, GroundItemId: groundId);
    }

    /// <summary>
    /// Splits <paramref name="count"/> units off a grid stack into a free cell of the same grid section without merging back.
    /// </summary>
    internal static PhysicalActionResult SplitStack(World world, PhysicalOwner owner, Inventory? root, ItemInstance item, int count)
    {
        if (root is null) return new(false, "owner_unavailable");
        if (count <= 0 || count >= item.Quantity) return new(false, "invalid_count");
        if (item.LockedOn) return new(false, "item_locked");
        if (item.Death) return new(false, "item_death");
        if (item.Contents is not null) return new(false, "cannot_split_container");
        if (!InventoryCommands.IsGridSection(item.Section)) return new(false, "invalid_section");
        if (HeldItems.HolderOf(root, item) is not { } holder) return new(false, "item_unavailable");

        bool rotated = item.Rotated;
        if (!holder.FindCell(item.Section, item.Width, item.Height, out int x, out int y))
        {
            if (item.Width == item.Height || !holder.FindCell(item.Section, item.Height, item.Width, out x, out y))
                return new(false, "no_inventory_space");
            rotated = !rotated;
        }

        var split = HeldItems.Part(item, count);
        split.Rotated = rotated;
        (split.Section, split.X, split.Y) = (item.Section, x, y);
        holder.Items.Add(split);
        if (owner.FixtureId is not null) world.Machines.Touch();
        return new(true, Item: split);
    }

    /// <summary>
    /// Rotates a non-square grid item in place or to the nearest free cell of its grid section.
    /// </summary>
    internal static PhysicalActionResult RotateItem(World world, PhysicalOwner owner, Inventory? root, ItemInstance item)
    {
        if (root is null) return new(false, "owner_unavailable");
        if (item.LockedOn) return new(false, "item_locked");
        if (!InventoryCommands.IsGridSection(item.Section)) return new(false, "invalid_section");
        if (item.Width == item.Height) return new(false, "item_square");
        if (HeldItems.HolderOf(root, item) is null) return new(false, "item_unavailable");
        if (!InventoryCommands.Rotate(root, item)) return new(false, "no_inventory_space");

        if (owner.FixtureId is not null) world.Machines.Touch();
        return new(true, Item: item);
    }

    /// <summary>
    /// Arranges the grids of a character, container or machine using native <see cref="InventoryCommands.Arrange"/> rules.
    /// </summary>
    internal static PhysicalActionResult ArrangeInventory(World world, PhysicalOwner owner, Inventory? root, bool? bag)
    {
        if (root is null) return new(false, "owner_unavailable");

        if (owner.FixtureId is { } site)
        {
            var itemOwner = ItemOwner.AtSite(site);
            string section = (GroundBags.IsKey(site) ? "backpack_content" : "main");
            bool ok = section == "backpack_content"
                ? InventoryCommands.ArrangeSection(world, root, section, itemOwner, InventoryArrangeReason.Button)
                : InventoryCommands.Arrange(world, root, itemOwner, InventoryArrangeReason.Button, false);
            if (!ok) return new(false, "arrange_failed");

            if (world.Fixtures.Find(site) is { } fixture) world.Fixtures.Touch(fixture);
            world.Machines.Touch();
            return new(true);
        }

        bool arranged = InventoryCommands.Arrange(world, root, ItemOwner.Of(owner.Character), InventoryArrangeReason.Button, bag);
        return new(arranged, arranged ? null : "arrange_failed");
    }

    #endregion

    #region Validation helpers

    /// <summary>
    /// Resolves a living character with an inventory.
    /// </summary>
    static PhysicalActionResult? ResolveActor(World world, CharacterId actor, out CharacterCold cold, out Inventory root)
    {
        cold = null!;
        root = null!;
        if (!world.Characters.TryResolveNext(actor, out int slot) || world.Characters.Cold(slot) is not { } found)
            return new(false, "actor_unavailable");

        cold = found;
        return ValidateCold(found, out root);
    }

    /// <summary>
    /// Validates a living <see cref="CharacterCold"/> with an inventory (live or stored off-screen).
    /// </summary>
    static PhysicalActionResult? ValidateCold(CharacterCold cold, out Inventory root)
    {
        root = null!;
        if (cold.DiedTick >= 0 || cold.Inventory is not { } inv || cold.Medical is { Dead: true })
            return new(false, "actor_unavailable");

        root = inv;
        return null;
    }

    /// <summary>
    /// Validates a single-unit movable grid item owned by <paramref name="root"/>.
    /// </summary>
    static PhysicalActionResult? ValidateGridUnit(Inventory root, ItemInstance item, out Inventory holder)
    {
        holder = null!;
        if (item.LockedOn) return new(false, "item_locked");
        if (item.Death) return new(false, "item_death");
        if (item.Quantity != 1) return new(false, "invalid_count");
        if (!InventoryCommands.IsGridSection(item.Section)) return new(false, "item_not_in_grid");
        if (HeldItems.HolderOf(root, item) is not { } found) return new(false, "item_unavailable");

        holder = found;
        return null;
    }

    /// <summary>
    /// Validates a worn non-limb equipment item owned directly by <paramref name="root"/>.
    /// </summary>
    static PhysicalActionResult? ValidateWorn(Inventory root, ItemInstance item)
    {
        if (item.LockedOn) return new(false, "item_locked");
        if (item.Death) return new(false, "item_death");
        if (!InventoryCommands.IsEquipmentSection(item.Section) || !root.Items.Contains(item))
            return new(false, "item_not_equipped");
        return null;
    }

    /// <summary>
    /// Validates a fitted prosthetic in <paramref name="root"/> and its matching <see cref="MedicalState"/> limb part.
    /// </summary>
    static PhysicalActionResult? ValidateFittedLimb(CharacterCold cold, Inventory root, ItemInstance item, out int limbSlot)
    {
        limbSlot = InventoryCommands.LimbSlotOf(item.Section);
        if (item.LockedOn) return new(false, "item_locked");
        if (item.Death) return new(false, "item_death");
        if (limbSlot < 0 || !root.Items.Contains(item)) return new(false, "limb_not_fitted");
        if (cold.Medical?.LimbPart(limbSlot) is not { Limb: LimbState.Replaced } part || !ReferenceEquals(part.ReplacementItem, item))
            return new(false, "limb_not_fitted");
        return null;
    }

    /// <summary>
    /// Validates prosthetic data, race wearability and limb section for <paramref name="item"/>.
    /// </summary>
    static PhysicalActionResult? ResolveLimb(PopulationData? data, CharacterCold cold, ItemInstance item,
        out Meitou.Data.Gameplay.Bodies.LimbReplacement limb, out string section)
    {
        limb = null!;
        section = "";
        if (cold.Medical is null || data is null) return new(false, "limb_data_unavailable");
        if (item.Type != FcsRecordType.LimbReplacement || data.Items.Limb(item.Record) is not { LimbSlot: >= 0 and <= 3 } found)
            return new(false, "invalid_prosthetic");
        if (InventoryCommands.LimbSectionOf(found.LimbSlot) is not { } limbSection) return new(false, "invalid_prosthetic");
        if (!InventoryCommands.WearableBy(item, cold, limbSection)) return new(false, "not_wearable");

        limb = found;
        section = limbSection;
        return null;
    }

    /// <summary>
    /// Resolves target equipment section and free upright cell for <paramref name="item"/>.
    /// </summary>
    static (string Section, int X, int Y, string? Error) ResolveEquipTarget(Inventory root, CharacterCold cold, ItemInstance item, string? slot)
    {
        var (w, h) = UprightSize(item);
        if (slot is not null)
        {
            if (!InventoryCommands.IsEquipmentSection(slot)) return ("", 0, 0, "invalid_slot");
            if (InventoryCommands.SectionSlot(slot) != item.AttachSlot) return ("", 0, 0, "wrong_slot");
            if (InventoryCommands.FreeEquipCell(root, item, slot, w, h, cold) is not var (sx, sy))
                return ("", 0, 0, EquipFailure(cold, slot, item));
            return (slot, sx, sy, null);
        }

        if (item.AttachSlot == (int)AttachSlot.Backpack)
        {
            if (InventoryCommands.FreeEquipCell(root, item, "backpack_attach", w, h, cold) is not var (bx, by))
                return ("", 0, 0, EquipFailure(cold, "backpack_attach", item));
            return ("backpack_attach", bx, by, null);
        }

        if (InventoryCommands.EquipCell(root, item, w, h, cold) is not var (section, x, y))
        {
            string fallback = item.AttachSlot == (int)AttachSlot.Weapon ? "back" : item.EquipmentSection;
            return ("", 0, 0, string.IsNullOrEmpty(fallback) ? "wrong_slot" : EquipFailure(cold, fallback, item));
        }

        return (section, x, y, null);
    }

    /// <summary>
    /// Distinguishes why a valid equipment section refused <paramref name="item"/>.
    /// </summary>
    static string EquipFailure(CharacterCold cold, string section, ItemInstance item)
    {
        if (InventoryCommands.SectionClosedFor(cold, section, item)) return "slot_closed";
        if (!InventoryCommands.WearableBy(item, cold, section)) return "not_wearable";
        return "slot_occupied";
    }

    /// <summary>
    /// Upright dimensions of <paramref name="item"/> without mutating <see cref="ItemInstance.Rotated"/>.
    /// </summary>
    static (int Width, int Height) UprightSize(ItemInstance item) =>
        item.Rotated ? (item.Height, item.Width) : (item.Width, item.Height);

    /// <summary>
    /// Places an unequipped or detached item into <c>main</c> (when open) else into the worn backpack when permitted.
    /// </summary>
    static bool TryStow(Inventory root, CharacterCold cold, ItemInstance item, bool forbidBag)
    {
        if (!InventoryCommands.MainClosed(cold) && root.AddTo("main", item)) return true;
        if (forbidBag || !InventoryCommands.FitsInBag(item)) return false;

        var bag = root.Backpack?.Contents;
        return bag is not null && !ReferenceEquals(item.Contents, bag) && bag.AddTo("backpack_content", item);
    }

    /// <summary>
    /// Refreshes derived combat, look and encumbrance state after worn gear or prosthetics change.
    /// </summary>
    static void Refresh(PopulationData? data, CharacterCold cold)
    {
        if (data is not null) CharacterRefresh.Refresh(data, cold, CharacterRefreshKind.Equipment);
    }

    #endregion
}
