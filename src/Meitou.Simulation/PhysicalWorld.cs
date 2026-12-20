using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Meitou.Simulation;

/// <summary>
/// A generation-checked character or the stable instance key of a loaded container.
/// </summary>
public readonly record struct PhysicalOwner(CharacterId Character, string? FixtureId)
{
    /// <summary>
    /// Addresses the character's native inventory.
    /// </summary>
    public static implicit operator PhysicalOwner(CharacterId character) => new(character, null);

    /// <summary>
    /// Addresses a fixture's contents or a storage machine's grid.
    /// </summary>
    public static implicit operator PhysicalOwner(string fixtureId) => new(CharacterId.None, fixtureId);
}

/// <summary>
/// Outcome of an atomic serial item, equipment, prosthetic or use operation on <see cref="PhysicalWorld"/>.
/// </summary>
public readonly record struct PhysicalActionResult(bool Ok, string? Error = null, ItemInstance? Item = null, int GroundItemId = 0);

/// <summary>
/// Serial simulation operations on native inventories, ledgers, buildings and bodies.
/// </summary>
public sealed class PhysicalWorld
{
    #region Serial world access

    /// <summary>
    /// The authority owning these native records.
    /// </summary>
    readonly World _world;
    /// <summary>
    /// The innermost world tick on this thread. Parallel dispatch is checked separately for a single-thread world.
    /// </summary>
    [ThreadStatic] static PhysicalWorld? s_ticking;

    internal PhysicalWorld(World world) => _world = world;
    internal readonly ref struct TickScope(PhysicalWorld? previous)
    {
        public void Dispose() => s_ticking = previous;
    }

    internal TickScope EnterTick()
    {
        var previous = s_ticking;
        s_ticking = this;
        return new(previous);
    }

    /// <summary>
    /// Rejects off-thread calls and phases outside serial tick mutation.
    /// </summary>
    public void RequireSerial()
    {
        if (s_ticking != this || _world.Characters.Phase is TablePhase.Outside or TablePhase.Parallel)
            throw new InvalidOperationException("A serial simulation tick phase is required.");
    }

    PopulationData? Data => _world.SystemOf<PopulationSystem>()?.Data ?? _world.SystemOf<PlayerSystem>()?.Data;
    ItemFactory? Factory => _world.Fixtures.Items ?? Data?.Items ?? _world.SystemOf<FeedSystem>()?.Items;
    CharacterCold? Cold(CharacterId id) => _world.Characters.TryResolveNext(id, out int slot) ? _world.Characters.Cold(slot) : null;
    bool FactionExists(int faction) => faction >= 0 && (Data is { } data ? data.Relations.Knows(faction) : _world.Players.Of(faction) is not null);

    #endregion

    #region Inventories

    /// <summary>
    /// Recalculates derived stats when a worn item is taken from a character.
    /// </summary>
    CharacterAssembly? _assembly;

    Inventory? Grid(PhysicalOwner owner) => owner.FixtureId is { } id
        ? GroundBags.Find(_world, id)?.Contents ?? _world.Machines.Find(id)?.Storage
        : Cold(owner.Character)?.Inventory;

    bool Put(PhysicalOwner owner, Inventory grid, ItemInstance item) => owner.FixtureId is not null
        ? grid.AddTo("main", item) : grid.Add(item, InventoryCommands.MainClosed(Cold(owner.Character)));

    /// <summary>
    /// Lists the current stack objects, including bag contents. Resolve again after a transfer, reload or world switch.
    /// </summary>
    public IReadOnlyList<ItemInstance> QueryItems(PhysicalOwner owner)
    {
        RequireSerial();
        return Grid(owner)?.All().ToArray() ?? [];
    }

    /// <summary>
    /// Revalidates a window's indexed stack token against the native inventory, including its tag or remote digest.
    /// </summary>
    public ItemInstance? ResolveItem(PhysicalOwner owner, InventoryItemToken token)
    {
        RequireSerial();
        var item = Grid(owner)?.All().ElementAtOrDefault(token.Index);
        return HeldItems.Matches(item, token) ? item : null;
    }

    /// <summary>
    /// Issues an intrinsic reference for a native item, independent of its position in a character's inventory.
    /// </summary>
    public ulong ItemReference(ItemInstance item)
    {
        RequireSerial();
        return _world.ReferenceOf(item);
    }

    /// <summary>
    /// Resolves an issued reference among one character's items, without substituting an identical item.
    /// </summary>
    public ItemInstance? ResolveReference(CharacterId owner, ulong reference) =>
        ResolveReference((PhysicalOwner)owner, reference);

    /// <summary>
    /// Resolves an issued reference among one owner's items (character inventory, container fixture, ground bag, or machine storage and craft output),
    /// without substituting an identical item or stamping untouched items.
    /// </summary>
    public ItemInstance? ResolveReference(PhysicalOwner owner, ulong reference)
    {
        RequireSerial();
        if (reference == 0) return null;

        if (owner.FixtureId is { } id)
        {
            if (GroundBags.Find(_world, id)?.Contents is { } contents) return MatchIn(contents, reference);
            if (_world.Machines.Find(id) is not { } machine) return null;
            return MatchIn(machine.Storage, reference) ?? MatchInList(machine.Craft?.Done, reference);
        }

        return MatchIn(Cold(owner.Character)?.Inventory, reference);
    }

    /// <summary>
    /// Resolves an issued reference inside a specific machine slot (<paramref name="slot"/> = -1 storage, -2 crafted output).
    /// </summary>
    public ItemInstance? ResolveMachineReference(string siteId, int slot, ulong reference)
    {
        RequireSerial();
        if (reference == 0 || string.IsNullOrEmpty(siteId) || _world.Machines.Find(siteId) is not { } machine) return null;
        return slot switch
        {
            -1 => MatchIn(machine.Storage, reference),
            -2 => MatchInList(machine.Craft?.Done, reference),
            _ => null,
        };
    }

    /// <summary>
    /// Resolves an issued reference in a shop's stock (squad stock, building stock containers, or live window projection).
    /// </summary>
    public ItemInstance? ResolveShopReference(Shop shop, ulong reference)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(shop);
        if (reference == 0) return null;

        if (shop.Building is null && shop.Containers.Count == 0)
        {
            if (MatchIn(shop.Stock, reference) is { } stockItem) return stockItem;
        }
        else
        {
            foreach (string containerId in shop.Containers)
                if (MatchIn(_world.Fixtures.Find(containerId)?.Contents, reference) is { } boxItem) return boxItem;
        }

        return shop.View.Live ? MatchIn(shop.Window, reference) : null;
    }

    /// <summary>
    /// Resolves an issued reference in the shop belonging to <paramref name="trader"/>.
    /// </summary>
    public ItemInstance? ResolveShopReference(CharacterId trader, ulong reference)
    {
        RequireSerial();
        return reference != 0 && TradeSystem.ShopOf(_world, trader) is { } shop ? ResolveShopReference(shop, reference) : null;
    }

    /// <summary>
    /// Resolves a runtime ground item by <paramref name="groundItemId"/> only if it still holds the exact stamped <paramref name="reference"/>.
    /// </summary>
    public GroundItem? ResolveGroundReference(int groundItemId, ulong reference)
    {
        RequireSerial();
        if (groundItemId <= 0 || reference == 0 || _world.GroundItems.Find(groundItemId) is not { } ground) return null;
        return _world.MatchesReference(ground.Item, reference) ? ground : null;
    }

    /// <summary>
    /// Matches a previously issued reference in <paramref name="inventory"/> without stamping untouched items.
    /// </summary>
    ItemInstance? MatchIn(Inventory? inventory, ulong reference) =>
        inventory?.All().FirstOrDefault(item => _world.MatchesReference(item, reference));

    /// <summary>
    /// Matches a previously issued reference in a loose item list (such as crafted output), including bag contents.
    /// </summary>
    ItemInstance? MatchInList(List<ItemInstance>? items, ulong reference)
    {
        if (items is null) return null;
        foreach (var item in items)
        {
            if (_world.MatchesReference(item, reference)) return item;
            if (item.Contents is { } bag && MatchIn(bag, reference) is { } nested) return nested;
        }
        return null;
    }

    /// <summary>
    /// Handoffs are scoped to the native session, its authenticated player and its speaking character.
    /// </summary>
    public ConversationView? TakeDialogueHandoff(PlayerSeat player, CharacterId actor, ulong session)
    {
        RequireSerial();
        return _world.SystemOf<DialogueSystem>()?.TakeHandoff(_world, player, actor, session);
    }

    /// <summary>
    /// Creates the entire quantity from the game's item database or leaves the inventory unchanged.
    /// </summary>
    public bool SpawnItem(PhysicalOwner owner, string templateId, string modTag, int count)
    {
        RequireSerial();
        if (count <= 0 || modTag is null || Grid(owner) is not { } grid || Factory?.Create(templateId, count) is not { } item) return false;
        item.ModTag = modTag;
        if (!Put(owner, grid.Copy(), item.Copy())) return false;
        return Put(owner, grid, item);
    }

    /// <summary>
    /// Changes the tag of a stack still held by this owner. Native inventory revisions and wire digests follow the new tag.
    /// </summary>
    public bool SetModTag(PhysicalOwner owner, ItemInstance item, string tag)
    {
        RequireSerial();
        if (tag is null || Grid(owner)?.All().Contains(item) != true) return false;
        item.ModTag = tag;
        return true;
    }

    static bool Removable(Inventory grid, ItemInstance item, int count) => count > 0 && count <= item.Quantity && !item.LockedOn
        && !item.Death && InventoryCommands.LimbSlotOf(item.Section) < 0 && (count == item.Quantity || item.Contents is null)
        && grid.All().Contains(item);

    static ItemInstance Take(Inventory grid, ItemInstance item, int count)
    {
        if (count == item.Quantity) grid.Remove(item);
        return HeldItems.Part(item, count);
    }

    void RefreshEquipment(PhysicalOwner owner, bool worn)
    {
        if (!worn || owner.FixtureId is not null || Cold(owner.Character) is not { } cold || Data is not { } data) return;
        (_assembly ??= new CharacterAssembly(data)).RefreshEquipment(cold);
    }

    /// <summary>
    /// Transfers exactly the requested quantity when the destination has room. Worn locks, fitted limbs and live death items stay attached.
    /// </summary>
    public bool TransferItem(PhysicalOwner from, PhysicalOwner to, ItemInstance item, int count)
    {
        RequireSerial();
        if (Grid(from) is not { } source || Grid(to) is not { } dest || source == dest || !Removable(source, item, count)) return false;
        var unit = count == item.Quantity ? item.Copy() : item.WithQuantity(count);
        if (!Put(to, dest.Copy(), unit)) return false;

        bool worn = InventoryCommands.IsEquipmentSection(item.Section);
        Put(to, dest, Take(source, item, count));
        RefreshEquipment(from, worn);
        return true;
    }

    /// <summary>
    /// Uses native container take and put rules for an admitted fixture in the serial simulation.
    /// </summary>
    public ContainerTransferResult TransferContainer(CharacterId actor, Fixture container, string record, int count, bool take, PlayerSeat? issuer) =>
        ProductionSystem.TransferContainer(_world, actor, container, record, count, take, issuer);

    /// <summary>
    /// Transfers a specific <see cref="ItemInstance"/> to or from a reachable container fixture without substituting another stack, preserving
    /// native distance, lock, theft and witness rules.
    /// </summary>
    public ContainerTransferResult TransferContainer(CharacterId actor, Fixture container, ItemInstance item, int count, bool take, PlayerSeat? issuer = null) =>
        ProductionSystem.TransferContainerItem(_world, actor, container, item, count, take, issuer);

    /// <summary>
    /// Transfers items to or from a machine storage grid (<paramref name="slot"/> = -1), output/crafted slot (-2) or recipe input slot (&gt;= 0),
    /// preserving native reach, storage filtering, theft and witness rules.
    /// </summary>
    public ContainerTransferResult TransferMachineSlot(CharacterId actor, string siteId, int slot, ItemInstance? item, int count, bool take, PlayerSeat? issuer = null) =>
        ProductionSystem.TransferMachineSlot(_world, actor, siteId, slot, item, count, take, issuer);

    /// <summary>
    /// Loots a specific <see cref="ItemInstance"/> from <paramref name="victim"/> by <paramref name="looter"/> (player or NPC), preserving native
    /// reach, lootability, <see cref="CrimeSystem.MarksTheft"/>, pickpocket/loot crime, prosthetic detachment and animal <see cref="ItemInstance.Death"/>
    /// butchery rules.
    /// </summary>
    public ContainerTransferResult LootItem(CharacterId looter, CharacterId victim, ItemInstance item, int count, bool bagFirst = false)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return _world.SystemOf<CarrySystem>() is { } carry
            ? carry.LootItem(_world, looter, victim, item, count, bagFirst)
            : new(0, "loot_unavailable");
    }

    /// <summary>
    /// Equips a carried grid item into a free equipment slot (or <paramref name="slot"/> when specified) without mutating on failure.
    /// </summary>
    public PhysicalActionResult EquipItem(CharacterId actor, ItemInstance item, string? slot = null)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.EquipItem(_world, Data, actor, item, slot);
    }

    /// <summary>
    /// Unequips a worn item into the actor's inventory without mutating on failure.
    /// </summary>
    public PhysicalActionResult UnequipItem(CharacterId actor, ItemInstance item)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.UnequipItem(_world, Data, actor, item);
    }

    /// <summary>
    /// Atomically equips <paramref name="item"/> in place of worn <paramref name="replaced"/>, counting grid cells freed by <paramref name="item"/>.
    /// </summary>
    public PhysicalActionResult ReplaceEquipment(CharacterId actor, ItemInstance item, ItemInstance replaced, string? slot = null)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(replaced);
        return PhysicalInventory.ReplaceEquipment(_world, Data, actor, item, replaced, slot);
    }

    /// <summary>
    /// Fits a carried prosthetic onto its matching stump, transferring limb wear once and refreshing equipment and body state.
    /// </summary>
    public PhysicalActionResult FitProsthetic(CharacterId actor, ItemInstance item)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.FitProsthetic(_world, Data, actor, item);
    }

    /// <summary>
    /// Removes a fitted prosthetic into the actor's inventory, transferring limb wear back once with zero side effects on failure.
    /// </summary>
    public PhysicalActionResult RemoveProsthetic(CharacterId actor, ItemInstance item)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.RemoveProsthetic(_world, Data, actor, item);
    }

    /// <summary>
    /// Atomically replaces a fitted prosthetic with a carried replacement for the same limb slot, transferring limb wear once.
    /// </summary>
    public PhysicalActionResult ReplaceProsthetic(CharacterId actor, ItemInstance item, ItemInstance replaced)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(replaced);
        return PhysicalInventory.ReplaceProsthetic(_world, Data, actor, item, replaced);
    }

    /// <summary>
    /// Atomically equips <paramref name="item"/> onto an unloaded stored character's <see cref="CharacterCold"/>, optionally replacing
    /// <paramref name="replaced"/>, and marks the character dirty so appearance and fighter state refresh on next spawn.
    /// </summary>
    public PhysicalActionResult EquipStored(CharacterCold cold, ItemInstance item, ItemInstance? replaced = null, string? slot = null)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(cold);
        ArgumentNullException.ThrowIfNull(item);

        var result = replaced is null
            ? PhysicalInventory.EquipOnCold(Data, cold, item, slot)
            : PhysicalInventory.ReplaceEquipmentOnCold(Data, cold, item, replaced, slot);
        if (result.Ok) cold.EquipmentDirty = true;
        return result;
    }

    /// <summary>
    /// Atomically fits <paramref name="item"/> onto an unloaded stored character's stump, optionally replacing <paramref name="replaced"/>,
    /// and marks the character dirty so appearance and fighter state refresh on next spawn.
    /// </summary>
    public PhysicalActionResult FitStoredProsthetic(CharacterCold cold, ItemInstance item, ItemInstance? replaced = null)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(cold);
        ArgumentNullException.ThrowIfNull(item);

        var result = replaced is null
            ? PhysicalInventory.FitProstheticOnCold(Data, cold, item)
            : PhysicalInventory.ReplaceProstheticOnCold(Data, cold, item, replaced);
        if (result.Ok) cold.EquipmentDirty = true;
        return result;
    }

    /// <summary>
    /// Drops <paramref name="count"/> units of a carried grid item ahead of <paramref name="actor"/> using native <see cref="HeldItems.DropAhead"/>
    /// rules. Equipped items must be unequipped first.
    /// </summary>
    public PhysicalActionResult DropItem(CharacterId actor, ItemInstance item, int count)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.DropItem(_world, actor, item, count);
    }

    /// <summary>
    /// Splits <paramref name="count"/> units off a grid stack into a free cell of the same grid section without merging back.
    /// </summary>
    public PhysicalActionResult SplitStack(PhysicalOwner owner, ItemInstance item, int count)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.SplitStack(_world, owner, Grid(owner), item, count);
    }

    /// <summary>
    /// Rotates a non-square grid item in place or into the nearest free cell of its grid section.
    /// </summary>
    public PhysicalActionResult RotateItem(PhysicalOwner owner, ItemInstance item)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        return PhysicalInventory.RotateItem(_world, owner, Grid(owner), item);
    }

    /// <summary>
    /// Arranges the grids of a character, container or machine using native <see cref="InventoryCommands.Arrange"/> rules.
    /// </summary>
    public PhysicalActionResult ArrangeInventory(PhysicalOwner owner, bool? bag = null)
    {
        RequireSerial();
        return PhysicalInventory.ArrangeInventory(_world, owner, Grid(owner), bag);
    }

    /// <summary>
    /// Uses a carried item for <paramref name="actor"/> (player character or NPC): mod-registered <see cref="SimulationExtensions.ItemUses"/>
    /// handlers without an <c>IsPlayer</c> gate, blueprints via <see cref="ProductionSystem.Learn"/>, and map items via <see cref="MapItems.Reveals"/>.
    /// </summary>
    public PhysicalActionResult UseItem(CharacterId actor, ItemInstance item, PlayerSeat? issuer = null)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        if (Cold(actor) is not { DiedTick: < 0, Inventory: { } root } cold || cold.Medical is { Dead: true })
            return new(false, "actor_unavailable");
        if (cold.IsPlayer && issuer is not null && !issuer.MayOrder(_world.Characters, actor))
            return new(false, "inventory_authority");
        if (item.LockedOn) return new(false, "item_locked");
        if (item.Death) return new(false, "item_death");
        if (!InventoryCommands.IsMovableSection(item.Section) || HeldItems.HolderOf(root, item) is null)
            return new(false, "item_unavailable");

        if (_world.SystemOf<PlayerSystem>()?.ItemUses.UseDirect(_world, actor, item, root) is { } modResult)
            return modResult;

        if (item.Type == FcsRecordType.Blueprint && cold.Faction >= 0)
        {
            if (!(_world.Players.Of(cold.Faction) is { } learnPf && _world.SystemOf<ProductionSystem>()?.Learn(_world, learnPf, item) == true))
                return new(false, "blueprint_refused");
            root.RemoveOne(item);
            ItemUseObservers.Report(_world, ItemUseKind.Blueprint, item.Record, actor, null, 1, true);
            return new(true, Item: item);
        }

        if (item.Type == FcsRecordType.MapItem && Data is { } data && data.Db.Find(item.Record) is { } record)
        {
            var pf = cold.IsPlayer ? _world.Players.Of(cold.Faction) : null;
            var known = pf is not null ? pf.Towns : [];
            var sites = MapItems.Reveals(data, record, known, _world.Seed);
            if (sites.Count == 0) return new(false, "no_new_locations");
            if (pf is not null)
                foreach (int site in sites) pf.Know(site, TownKnowledge.Discovered | TownKnowledge.Recent);
            root.RemoveOne(item);
            ItemUseObservers.Report(_world, ItemUseKind.Map, item.Record, actor, null, 1, true);
            return new(true, Item: item);
        }

        return new(false, "item_not_usable");
    }

    /// <summary>
    /// Initiates a native dialogue between an NPC and a player character in talk range without faking <c>IsPlayer</c>, respecting native talkability,
    /// sleep, range and multiplayer control checks. Returns true when a native conversation opens.
    /// </summary>
    public bool InitiateDialogue(CharacterId speaker, CharacterId target, int dialogueEvent = 1, bool quiet = true)
    {
        RequireSerial();
        if (speaker == target || _world.SystemOf<DialogueSystem>() is not { } dialogue) return false;
        if (!_world.Characters.TryResolveNext(speaker, out int s) || !_world.Characters.TryResolveNext(target, out int t)) return false;
        if (_world.Characters.Cold(s) is not { } sc || _world.Characters.Cold(t) is not { } tc) return false;
        if (sc.IsPlayer == tc.IsPlayer || !DialogueSystem.InTalkRange(_world, s, t)) return false;

        var (npc, npcSlot, player, playerSlot, playerStarted) = sc.IsPlayer
            ? (target, t, speaker, s, true)
            : (speaker, s, target, t, false);
        if (!DialogueSystem.Talkable(_world.Characters, npcSlot) || !DialogueSystem.Awake(_world.Characters, playerSlot)) return false;

        dialogue.Start(_world, npc, player, dialogueEvent, quiet, playerStarted: playerStarted);
        return dialogue.TalksWith(npc);
    }

    /// <summary>
    /// Removes the specified units. A nonempty bag must be unloaded before being consumed.
    /// </summary>
    public bool RemoveItem(PhysicalOwner owner, ItemInstance item, int count)
    {
        RequireSerial();
        if (Grid(owner) is not { } grid || !Removable(grid, item, count) || item.Contents is { Items.Count: > 0 }) return false;
        bool worn = InventoryCommands.IsEquipmentSection(item.Section);
        Take(grid, item, count);
        RefreshEquipment(owner, worn);
        return true;
    }

    /// <summary>
    /// Consumes one sheet and inserts one tagged document as a single operation, including when the sheet occupies the last free cell.
    /// The caller verifies the sheet template and writing implements.
    /// </summary>
    public bool WriteOnPaper(PhysicalOwner owner, ItemInstance paper, string template, string tag)
    {
        RequireSerial();
        if (string.IsNullOrEmpty(tag) || Grid(owner) is not { } grid || !Removable(grid, paper, 1) || paper.Contents is not null
            || InventoryCommands.IsEquipmentSection(paper.Section) || Factory?.Create(template) is not { } document) return false;
        var trial = grid.Copy();
        int index = Array.IndexOf(grid.All().ToArray(), paper);
        Take(trial, trial.All().ElementAt(index), 1);
        document.ModTag = tag;
        if (!Put(owner, trial, document.Copy())) return false;

        Take(grid, paper, 1);
        return Put(owner, grid, document);
    }

    #endregion

    #region Buildings and encounter injuries

    /// <summary>
    /// The current owner of a loaded building, or -1 when absent or unowned.
    /// </summary>
    public int GetOwner(string buildingId)
    {
        RequireSerial();
        return _world.Buildings.Find(buildingId)?.Owner ?? _world.Fixtures.TransferredOwner(buildingId);
    }

    /// <summary>
    /// Transfers a building, including its registered fixtures and production assets, preserving their contents.
    /// </summary>
    public bool SetOwner(string buildingId, int faction)
    {
        RequireSerial();
        return FactionExists(faction) && _world.Fixtures.TransferTitle(_world, buildingId, faction);
    }

    /// <summary>
    /// Changes the native door locks and refreshes navigation.
    /// </summary>
    public bool SetLocked(string buildingId, bool locked)
    {
        RequireSerial();
        return _world.Fixtures.SetDoorsLocked(buildingId, locked);
    }

    /// <summary>
    /// Strikes the first intact gate leaf in registration order using the native door damage and break rules.
    /// </summary>
    public bool DamageGate(string buildingId, float damage)
    {
        RequireSerial();
        if (!float.IsFinite(damage) || damage <= 0) return false;
        var door = _world.Fixtures.OfBuilding(buildingId).FirstOrDefault(f => f.Kind == FixtureKind.Door && f.IsGate && !f.DoorBroken);
        if (door is null) return false;
        LockSystem.Strike(_world, door, damage);
        return true;
    }

    /// <summary>
    /// Applies native cut damage to a limb (left arm, right arm, left leg, right leg).
    /// </summary>
    public bool ApplyLimbDamage(CharacterId id, int limb, float damage)
    {
        RequireSerial();
        return (uint)limb < 4 && float.IsFinite(damage) && damage > 0 && Cold(id) is { } cold
            && _world.SystemOf<CombatSystem>()?.DamageLimb(_world, id.Slot, cold, limb, damage) == true;
    }

    /// <summary>
    /// Wounds the indexed body part from the actor's native anatomy, with normal bleeding, knockout and death callbacks.
    /// </summary>
    public bool ApplyBodyDamage(CharacterId id, int part, float damage)
    {
        RequireSerial();
        return float.IsFinite(damage) && damage > 0 && Cold(id) is { } cold
            && _world.SystemOf<CombatSystem>()?.DamageBodyPart(_world, id.Slot, cold, part, damage) == true;
    }

    #endregion

    #region Money and trade

    /// <summary>
    /// Transfers positive cats between two distinct native faction treasuries without overdraft or overflow.
    /// </summary>
    public bool TransferCats(int fromFaction, int toFaction, int amount)
    {
        RequireSerial();
        if (amount <= 0 || fromFaction == toFaction || !FactionExists(fromFaction) || !FactionExists(toFaction)) return false;
        long fromBal = _world.FactionMoney(fromFaction);
        long toBal = _world.FactionMoney(toFaction);
        if (fromBal < amount || toBal < 0 || toBal > long.MaxValue - amount) return false;
        if (!_world.TryAddFactionMoney(fromFaction, -amount)) return false;
        _world.TryAddFactionMoney(toFaction, amount);
        return true;
    }

    /// <summary>
    /// Transfers a positive sum from the payer's funds to the payee. Player characters share their faction's treasury.
    /// </summary>
    public bool TransferCats(CharacterId from, CharacterId to, int amount)
    {
        RequireSerial();
        if (amount <= 0 || from == to || Cold(from) is not { } source || Cold(to) is not { } destination) return false;
        if (source.IsPlayer && destination.IsPlayer) return TransferCats(source.Faction, destination.Faction, amount);
        return PhysicalPayments.Transfer(Factory, PhysicalPayments.Purse.Of(_world, source), PhysicalPayments.Purse.Of(_world, destination), amount);
    }

    /// <summary>
    /// Pays an individual from a faction treasury using native physical denominations for NPC payees.
    /// </summary>
    public bool TransferCats(int fromFaction, CharacterId to, int amount)
    {
        RequireSerial();
        if (amount <= 0 || Cold(to) is not { } destination) return false;
        if (destination.IsPlayer) return TransferCats(fromFaction, destination.Faction, amount);
        return PhysicalPayments.Transfer(Factory, new PhysicalPayments.Purse(_world, fromFaction), PhysicalPayments.Purse.Of(_world, destination), amount);
    }

    /// <summary>
    /// Pays a faction treasury from an individual.
    /// </summary>
    public bool TransferCats(CharacterId from, int toFaction, int amount)
    {
        RequireSerial();
        if (amount <= 0 || !FactionExists(toFaction) || Cold(from) is not { } source) return false;
        if (source.IsPlayer) return TransferCats(source.Faction, toFaction, amount);
        return PhysicalPayments.Transfer(Factory, PhysicalPayments.Purse.Of(_world, source), new PhysicalPayments.Purse(_world, toFaction), amount);
    }

    /// <summary>
    /// Exchanges goods for a positive price within five world metres. Both the item and all denominations, including any change, must fit.
    /// </summary>
    public bool Barter(CharacterId seller, CharacterId buyer, ItemInstance item, int quantity, int price)
    {
        RequireSerial();
        if (seller == buyer || price <= 0 || Cold(seller) is not { Inventory: { } stock } merchant
            || Cold(buyer) is not { Inventory: { } bag } customer || stock == bag
            || !Removable(stock, item, quantity) || !InventoryCommands.IsGridSection(item.Section)) return false;
        var units = _world.Characters.Next;
        float distance = System.Numerics.Vector3.DistanceSquared(units[seller.Slot].Position, units[buyer.Slot].Position);
        if (!float.IsFinite(distance) || distance > 50 * 50) return false;

        var previewStock = stock.Copy();
        var previewBag = bag.Copy();
        int index = Array.IndexOf(stock.All().ToArray(), item);
        var trialItem = Take(previewStock, previewStock.All().ElementAt(index), quantity);
        var debit = PhysicalPayments.Purse.Of(_world, customer, previewBag, preview: true);
        var credit = PhysicalPayments.Purse.Of(_world, merchant, previewStock, preview: true);
        if (!PhysicalPayments.Transfer(Factory, debit, credit, price) || !Put(buyer, previewBag, trialItem)) return false;

        var purchase = Take(stock, item, quantity);
        PhysicalPayments.Transfer(Factory, PhysicalPayments.Purse.Of(_world, customer), PhysicalPayments.Purse.Of(_world, merchant), price);
        return Put(buyer, bag, purchase);
    }

    /// <summary>
    /// Checks or commits a mutually agreed exchange with a nearby NPC. Money is positive from player to NPC.
    /// </summary>
    /// <summary>
    /// Checks or commits a mutually agreed exchange with a nearby NPC on a trusted serial boundary.
    /// </summary>
    public PhysicalExchangeResult Exchange(CharacterId player, CharacterId npc, PhysicalExchangeTerms terms, bool commit = true) =>
        Exchange(null, player, npc, terms, commit);

    public PhysicalExchangeResult Exchange(PlayerSeat? issuer, CharacterId player, CharacterId npc, PhysicalExchangeTerms terms, bool commit = true)
    {
        RequireSerial();
        if (Cold(player) is not { IsPlayer: true } actor || Cold(npc) is not { IsPlayer: false } partner)
            return new(PhysicalExchangeFailure.Unavailable);

        return PhysicalExchange.Run(_world, Factory, issuer, player, actor, npc, partner, terms, commit, () => RefreshEquipment(npc, true));
    }

    /// <summary>
    /// Returns the purse used when the NPC negotiates an exchange.
    /// </summary>
    public long ExchangeFunds(CharacterId npc)
    {
        if (Cold(npc) is not { } cold || _world.Squads.Find(cold.SquadId) is not { } squad) return 0;
        return squad.Shop is null || TradeSystem.ShopOf(_world, npc) is not null ? squad.Money : PhysicalPayments.Balance(Factory, cold.Inventory);
    }

    /// <summary>
    /// Opens the native merchant window for the nearby customer's controller without issuing any movement or stance order.
    /// </summary>
    public bool OpenLocalTrade(CharacterId customer, CharacterId trader)
    {
        RequireSerial();
        if (customer == trader || Cold(customer) is not { IsPlayer: true } || Cold(trader) is null) return false;
        var positions = _world.Characters.Next;
        float distance = System.Numerics.Vector3.DistanceSquared(positions[customer.Slot].Position, positions[trader.Slot].Position);
        return float.IsFinite(distance) && distance <= 50 * 50
            && _world.SystemOf<Trading.TradeSystem>()?.OpenAt(_world, customer, trader, trusted: true, stand: false) == true;
    }

    /// <summary>
    /// Stops the recruit's or NPC's current fight and order immediately. A protected player avatar cannot be stopped by this operation.
    /// </summary>
    public bool StopAgentCombat(CharacterId actor)
    {
        RequireSerial();
        if (Cold(actor) is not { DiedTick: < 0 } cold || cold.Medical is { Dead: true } || _world.StartProvenance.IsProtected(actor)) return false;
        _world.SystemOf<CombatSystem>()?.Disengage(_world, actor);
        PlayerOrders.Stop(_world, actor.Slot, cold);
        return true;
    }

    #endregion

    #region Factions, crime and recruitment

    /// <summary>
    /// Appends an independent NPC faction on the serial world thread. The stable identity must be unique and should be scoped to the mod.
    /// The template supplies content and initial diplomacy; neither its live state nor player authority is copied.
    /// </summary>
    public int RegisterNpcFaction(string identity, string name, int template)
    {
        RequireSerial();
        var population = _world.SystemOf<PopulationSystem>() ?? throw new InvalidOperationException("Faction registration requires population.");
        population.FenceFactionBuilds();
        int oldCount = population.Data.Relations.Count;
        bool hasClans = population.Data.Relations.ClanCount > 0;
        int added = population.Data.RegisterFaction(identity, name, template);
        if (hasClans && added == oldCount)
        {
            _world.ShiftNpcAccountsFrom(oldCount);
            population.Data.ShiftSiteOwnersFrom(oldCount);
            population.ShiftProsperityFrom(oldCount);
            population.ShiftPendingSiteOwnersFrom(oldCount);
            foreach (var pf in _world.Players.Factions)
            {
                if (pf.Index >= oldCount) pf.Index++;
            }
            for (int i = 0; i < _world.Characters.HighWater; i++)
            {
                if (_world.Characters.Cold(i) is not { } c) continue;
                if (c.Faction >= oldCount) c.Faction++;
                if (c.SlaveOwner >= oldCount) c.SlaveOwner++;
            }
            foreach (var sq in _world.Squads.All)
            {
                if (sq.Faction >= oldCount) sq.SetFaction(sq.Faction + 1);
            }
            foreach (var pl in _world.Platoons.All)
            {
                if (pl.Faction >= oldCount) pl.SetFaction(pl.Faction + 1);
            }
            foreach (var site in _world.Buildings.All)
            {
                if (site.Owner >= oldCount) site.Owner++;
            }
            foreach (var town in _world.Buildings.Towns)
            {
                if (town.Owner >= oldCount) town.GiveTo(town.Owner + 1);
            }

            _world.Players.Coalitions.ShiftFactionsFrom(oldCount, population.Data.Relations);
            _world.Players.Wars.ShiftFactionsFrom(oldCount);
            _world.Players.CarryOffers.ShiftFactionsFrom(oldCount);
            _world.Players.BossClaims.ShiftFactionsFrom(oldCount);
        }
        return added;
    }

    /// <summary>
    /// Adjusts a faction's native bounty entry. Reductions down to zero remove the entry.
    /// </summary>
    public bool AddOrClearBounty(CharacterId id, int faction, int delta)
    {
        RequireSerial();
        if (delta == 0 || Cold(id) is not { } cold || !FactionExists(faction)) return false;
        if (Data is { } data && CrimeFactions.BookingKey(data.Relations, faction) is >= 0 and var legal) faction = legal;
        var prior = cold.Bounties?.Of(faction);
        long value = (long)(prior?.Amount ?? 0) + delta;
        if (value > int.MaxValue || (prior is null && value <= 0)
            || delta > 0 && (cold.Bounties?.Entries.Sum(e => (long)e.Amount) ?? 0) + delta > int.MaxValue) return false;
        var ledger = cold.Bounties ??= new BountyLedger();
        if (value <= 0)
        {
            ledger.Remove(prior!);
            if (ledger.Count == 0) cold.Bounties = null;
        }
        else
        {
            var entry = prior ?? ledger.Get(faction, _world.DescribeFaction(faction)?.Name ?? "");
            entry.Amount = (int)value;
            if (delta > 0) { entry.Claimed = false; entry.RaisedTick = _world.Tick; }
        }
        return true;
    }

    /// <summary>
    /// Changes a directed relation through the native threshold notification and observer path.
    /// </summary>
    public bool AdjustRelation(int from, int to, float delta)
    {
        RequireSerial();
        var relations = Data?.Relations ?? EventLog.Relations(_world);
        if (from == to || !float.IsFinite(delta) || relations is null || !relations.Contains(from) || !relations.Contains(to)) return false;
        PlayerRelations.Add(_world, relations, from, to, delta, new(RelationCauseType.Mod, CharacterId.None));
        return true;
    }

    /// <summary>
    /// Sets the faction catalogue's live display name.
    /// </summary>
    public bool SetDisplayName(int faction, string name)
    {
        RequireSerial();
        if (!FactionExists(faction) || string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl)) return false;
        _world.SetFactionDisplayName(faction, name);
        return true;
    }

    /// <summary>
    /// Recruits through native dialogue eligibility, the payer's control grant, faction permissions and treasury.
    /// </summary>
    public bool Recruit(CharacterId recruit, CharacterId payer, int fee, bool contextualRecruit = false)
    {
        RequireSerial();
        return fee >= 0 && _world.SystemOf<DialogueSystem>()?.RecruitForPayment(_world, recruit, payer, fee, contextualRecruit) == true;
    }

    /// <summary>
    /// Transfers a free living NPC to a loaded NPC platoon, carrying its body, equipment and lasting identity into the destination squad.
    /// </summary>
    public bool JoinNpcPlatoon(CharacterId actor, int platoon, bool asLeader = false)
    {
        RequireSerial();
        if (!TryResolveJoinTarget(actor, platoon, out var destination, out var squad, out var cold, out var data)) return false;

        if (cold.SquadId != squad.Id)
        {
            if (squad.Members.Count >= data.Bodies.MaxSquadSize) return false;
            MoveIntoNpcSquad(actor, cold, destination, squad, data);
        }

        if (asLeader || squad.Leader.IsNone) PromoteSquadLeader(actor, cold, squad);
        return true;
    }

    /// <summary>
    /// Validates destination platoon, squad and free living NPC actor for <see cref="JoinNpcPlatoon"/>.
    /// </summary>
    bool TryResolveJoinTarget(CharacterId actor, int platoon, out Platoon destination, out Squad squad, out CharacterCold cold,
        out PopulationData data)
    {
        destination = null!;
        squad = null!;
        cold = null!;
        data = Data!;
        if (data is null || _world.Platoons.Find(platoon) is not { State: PlatoonState.Loaded, Dead: false } dest) return false;
        if (_world.Squads.Find(dest.SquadId) is not { } target || target.PlatoonId != platoon) return false;
        if (_world.IsPlayerFaction(target.Faction)) return false;
        if (Cold(actor) is not { IsPlayer: false, DiedTick: < 0, IsImprisoned: false } actorCold) return false;
        if (actorCold.Medical?.Dead == true || !actorCold.CarriedBy.IsNone || _world.StartProvenance.IsProtected(actor)) return false;

        (destination, squad, cold) = (dest, target, actorCold);
        return true;
    }

    /// <summary>
    /// Detaches <paramref name="actor"/> from its former squad (removing membership, updating leader/roles and former platoon size) and adds it to
    /// <paramref name="squad"/>.
    /// </summary>
    void MoveIntoNpcSquad(CharacterId actor, CharacterCold cold, Platoon destination, Squad squad, PopulationData data)
    {
        destination.KeepCurrentRoster(squad);
        var old = _world.Squads.Find(cold.SquadId);
        _world.ReleaseDuties(actor.Slot);
        PlayerOrders.Interrupt(cold);
        DialogueSystem.Leave(_world, actor, cold);
        _world.Saved?.Leave(cold);
        cold.Save = null;
        DetachFormerSquad(actor, old);

        cold.Faction = squad.Faction;
        cold.RoadPreference = data.RoadPreferenceOf(squad.Faction);
        cold.SquadId = squad.Id;
        cold.Ai = null;
        cold.Role = (int)SquadRole.Squad1;
        squad.Members.Add(actor);
        destination.Size = squad.Members.Count;
    }

    /// <summary>
    /// Ensures <paramref name="actor"/> is removed from <paramref name="old"/>, cleans up leadership and role, and updates the former platoon's size.
    /// </summary>
    void DetachFormerSquad(CharacterId actor, Squad? old)
    {
        if (old is null) return;

        old.Members.Remove(actor);
        if (old.Leader == actor)
        {
            old.Leader = SquadRegistry.Successor(old.Members, _world.Characters);
            if (Cold(old.Leader) is { } nextLeader) nextLeader.Role = (int)SquadRole.Leader;
        }

        if (_world.Platoons.Find(old.PlatoonId) is { } former) former.Size = old.Members.Count;
    }

    /// <summary>
    /// Sets <paramref name="actor"/> as the leader of <paramref name="squad"/> and demotes any previous leader's role.
    /// </summary>
    void PromoteSquadLeader(CharacterId actor, CharacterCold cold, Squad squad)
    {
        if (Cold(squad.Leader) is { } previous) previous.Role = (int)SquadRole.Squad1;
        squad.Leader = actor;
        cold.Role = (int)SquadRole.Leader;
    }

    #endregion

    #region Construction, machines and research

    /// <summary>
    /// Authorizes delegated player-faction asset management under <see cref="PlayerRegistry.RequiresExplicitControl"/> and allows valid NPC factions.
    /// </summary>
    bool CanManageFactionAsset(int faction, PlayerSeat? issuer)
    {
        if (!FactionExists(faction)) return false;
        if (_world.Players.Of(faction) is not { } pf || issuer is null) return true;
        return issuer.Faction == pf && (issuer.Id == 0 || pf.Roles.Leads(issuer.MemberKey));
    }

    /// <summary>
    /// Resolves a construction site and verifies asset management authority over its owning faction.
    /// </summary>
    BuildSite? ResolveManagedSite(string siteId, PlayerSeat? issuer) =>
        !string.IsNullOrEmpty(siteId) && _world.Buildings.Find(siteId) is { Owner: >= 0 } site && CanManageFactionAsset(site.Owner, issuer)
            ? site : null;

    /// <summary>
    /// Resolves a complete machine and its owning site after verifying asset management authority.
    /// </summary>
    bool ResolveManagedMachine(string siteId, PlayerSeat? issuer, out ProductionSystem prod, out BuildSite site, out Machine machine)
    {
        prod = null!;
        site = null!;
        machine = null!;
        if (string.IsNullOrEmpty(siteId) || _world.SystemOf<ProductionSystem>() is not { } production) return false;
        if (production.MachineSite(_world, siteId) is not { Complete: true, Owner: >= 0 } found || !CanManageFactionAsset(found.Owner, issuer))
            return false;
        if (_world.Machines.Find(siteId) is not { } live) return false;

        prod = production;
        site = found;
        machine = live;
        return true;
    }

    /// <summary>
    /// Places construction sites for an authorized player faction or an NPC faction using native geometry, parent-ownership and town-block rules.
    /// </summary>
    public BuildSite?[] PlaceSites(int faction, IReadOnlyList<PlannedBuilding> plans, bool complete = false, PlayerSeat? issuer = null)
    {
        RequireSerial();
        ArgumentNullException.ThrowIfNull(plans);
        if (!CanManageFactionAsset(faction, issuer) || _world.SystemOf<ConstructionSystem>() is not { } construction)
            return new BuildSite?[plans.Count];

        return construction.PlaceSitesForFaction(_world, plans, complete, faction);
    }

    /// <summary>
    /// Relocates a non-level site belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool MoveBuilding(string siteId, Vector3 position, Quaternion rotation, int floor = 0, string? parent = null, bool outside = false,
        PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedSite(siteId, issuer) is { } site && _world.SystemOf<ConstructionSystem>() is { } construction
            && construction.RelocateSiteTrusted(_world, site, position, rotation, floor, parent, outside, issuer);
    }

    /// <summary>
    /// Sets a custom name on a non-level site belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool RenameSite(string siteId, string? name, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedSite(siteId, issuer) is { } site && ConstructionSystem.RenameSiteTrusted(_world, site, name);
    }

    /// <summary>
    /// Pauses or resumes construction on a site belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool SetSitePaused(string siteId, bool paused, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedSite(siteId, issuer) is { } site && ConstructionSystem.SetSitePausedTrusted(_world, site, paused);
    }

    /// <summary>
    /// Sets power and battery-draw switches on a complete machine belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool SetMachinePower(string siteId, bool? powerOn = null, bool? getsBattery = null, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedMachine(siteId, issuer, out _, out _, out var machine)
            && ProductionSystem.SetMachinePowerTrusted(_world, machine, powerOn, getsBattery);
    }

    /// <summary>
    /// Sets storage priority on a complete storage machine belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool SetStoragePriority(string siteId, StorageUse use, StoragePriority level, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedMachine(siteId, issuer, out _, out _, out var machine)
            && ProductionSystem.SetStoragePriorityTrusted(_world, machine, use, level);
    }

    /// <summary>
    /// Fires a complete item furnace belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool IncinerateFurnace(string siteId, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedMachine(siteId, issuer, out _, out _, out var machine)
            && ProductionSystem.IncinerateFurnaceTrusted(_world, machine);
    }

    /// <summary>
    /// Queues a crafting recipe on a complete bench belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool QueueCraft(string siteId, string optionKey, int count = 1, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return !string.IsNullOrEmpty(optionKey) && ResolveManagedMachine(siteId, issuer, out var prod, out var site, out var machine)
            && prod.QueueCraftTrusted(_world, site, machine, optionKey, count);
    }

    /// <summary>
    /// Cancels a queued crafting job at <paramref name="index"/> on a complete bench belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool CancelCraft(string siteId, int index, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedMachine(siteId, issuer, out var prod, out _, out var machine)
            && prod.CancelCraftTrusted(_world, machine, index);
    }

    /// <summary>
    /// Toggles craft-queue repeat on a complete bench belonging to an authorized player faction or NPC faction.
    /// </summary>
    public bool SetCraftRepeat(string siteId, bool repeat, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return ResolveManagedMachine(siteId, issuer, out _, out _, out var machine)
            && ProductionSystem.SetCraftRepeatTrusted(_world, machine, repeat);
    }

    /// <summary>
    /// Queues a research entry for an authorized player faction or NPC faction, checking bench level, materials and prerequisites.
    /// </summary>
    public bool QueueResearch(int faction, string researchId, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return !string.IsNullOrEmpty(researchId) && CanManageFactionAsset(faction, issuer)
            && _world.SystemOf<ProductionSystem>() is { } prod
            && prod.QueueResearchTrusted(_world, researchId, faction, issuer);
    }

    /// <summary>
    /// Cancels a queued research entry for an authorized player faction or NPC faction and prunes dependent queued entries.
    /// </summary>
    public bool CancelResearch(int faction, string researchId, PlayerSeat? issuer = null)
    {
        RequireSerial();
        return !string.IsNullOrEmpty(researchId) && CanManageFactionAsset(faction, issuer)
            && _world.SystemOf<ProductionSystem>() is { } prod
            && prod.CancelResearchTrusted(_world, faction, researchId);
    }

    #endregion
}
