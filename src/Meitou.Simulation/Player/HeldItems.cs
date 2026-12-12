using System.Numerics;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using static Meitou.Simulation.Items.ContainerAccess;
using static Meitou.Simulation.Player.HeldItemTheft;

namespace Meitou.Simulation.Player;

/// <summary>
/// The item on the mouse (docs/game/ui-screens.md section 6 "Holding an item"; the original's <c>MouseInventory</c>, <b>Observed</b> by decompile):
/// one item at a time is lifted out of a window (<see cref="LiftItem"/>), then placed in a window's section (<see cref="PlaceHeld"/>: moved, merged
/// onto the one stack under it, or swapped with the one item under it, which takes its place on the mouse), given to a character in the world
/// (<see cref="GiveHeld"/>), dropped on the ground (<see cref="DropHeld"/>) or put back (<see cref="ReturnHeld"/>). Lifting from the trader's stock
/// buys nothing: the purchase happens when it is placed in the customer's window, priced then; a sale when the customer's item is placed on the
/// stock. The item is world state (<see cref="PlayerState.Held"/>); it goes back when its window closes or its holder goes down
/// (<see cref="KeepHeld"/>) and before a save (<see cref="World.ReturnHeldItem"/>). The <see cref="PlayerSystem"/> owns it; the crime side of a
/// move is <see cref="HeldItemTheft"/>.
/// </summary>
sealed class HeldItems(PopulationData? data)
{
    /// <summary>
    /// How far a held item reaches another owner (<c>FUN_14070d290</c>, <b>Observed</b>): within 1000 units normally, 60 when it is being stolen (a
    /// non-player window's).
    /// </summary>
    public const float GiveRange = 1000, StealRange = 60;

    /// <summary>
    /// The message for an item locked on its wearer, lifted or right-clicked.
    /// </summary>
    internal const string LockedText =
        "This item is locked in place and cannot be removed. You can try to pick the lock, find a saw, or use brute strength.";

    /// <summary>
    /// Re-dresses a character whose worn items changed (null without game data).
    /// </summary>
    readonly CharacterAssembly? _assembly = data is null ? null : new(data);

    /// <summary>
    /// Applies a held-item command (<see cref="HeldCommand"/>), noting its serial.
    /// </summary>
    internal void Input(World world, HeldCommand command)
    {
        if (world.CommandPlayer(command) is not { } state) return;
        var previousPlayer = _heldPlayerId;
        var previousRequest = _heldRequest;
        _heldPlayerId = command.Issuer ?? PlayerId.Local;
        _heldRequest = command;
        try
        {
            if (command is DebugHoldItem or DebugDestroyHeld)
            {
                if (command.Issuer is null) HeldInputCore(world, command);
                return;
            }
            if (command.Issuer is null) HeldInputCore(world, command);
            else ApplyRemote(world, state, command);
        }
        finally
        {
            world.SystemOf<Trading.TradeSystem>()?.SettleOpenStock(world, _heldPlayerId);
            _heldPlayerId = previousPlayer;
            _heldRequest = previousRequest;
        }
    }

    /// <summary>
    /// Rechecks the remote actor, cursor serial, source custody and destination before mutating an inventory.
    /// </summary>
    void ApplyRemote(World world, PlayerState state, HeldCommand command)
    {
        var held = state.Held;
        var actor = command is LiftItem lift ? lift.Actor : held?.Actor ?? CharacterId.None;
        if (command.Serial <= state.HeldSerial || command.ExpectedHeldSerial != state.HeldSerial || command is LiftItem && held is not null
            || command is not LiftItem && (held is null || command.HolderActor != actor))
        {
            command.Report(ItemOutcome.Changed);
            return;
        }
        if (held?.ControlGrant is { } grant && !world.Players.Validate(grant))
        {
            ReturnHeldItem(world);
            command.Report(ItemOutcome.Denied);
            return;
        }
        if (!world.MayOrder(command, actor) || !world.Characters.TryResolveNext(actor, out int slot)
            || world.Characters.Cold(slot) is not { Medical.Dead: false } acting || !acting.CarriedBy.IsNone
            || acting.Medical.Incapacitated && !DownedWindowAction(world, command, actor, state))
        {
            command.Report(ItemOutcome.Denied);
            return;
        }
        if (held is not null && command is not ReturnHeld && !HeldSourceValid(world, held))
        {
            ReturnHeldItem(world);
            command.Report(ItemOutcome.Denied);
            return;
        }
        if (command is LiftItem take)
        {
            ApplyRemoteLift(world, state, take);
            return;
        }
        if (command is PlaceHeld put && !CheckPlace(world, put, actor, slot)) return;
        if (command is GiveHeld give && !CheckWindow(world, ItemOwner.Of(give.Target), actor, give.DestinationRevision, give, out _)) return;

        HeldInputCore(world, command);
    }

    /// <summary>
    /// Captures the exact change caused by a successful lift before any following command can modify the backing inventory.
    /// </summary>
    void ApplyRemoteLift(World world, PlayerState state, LiftItem take)
    {
        if (!LiftActorMatches(world, take))
        {
            take.Report(ItemOutcome.Denied);
            return;
        }
        if (!CheckWindow(world, take.From, take.Actor, take.InventoryRevision, take, out var source)) return;

        HeldInputCore(world, take);
        if (state.Held is { } held && take.From.Holder != ItemHolder.Stock)
            held.LiftRevisions = (source!, take.InventoryRevision, RevisionOf(world, source!));
    }

    /// <summary>
    /// A character destination must be in trading range, or be the body in the actor's authorized open loot pair.
    /// </summary>
    bool CheckPlace(World world, PlaceHeld put, CharacterId actor, int slot)
    {
        if (!CheckWindow(world, put.Into, actor, put.DestinationRevision, put, out _)) return false;
        if (put.Into.Holder != ItemHolder.Character || OtherLootOpener(world, put, actor) is not null) return true;

        if (world.Characters.TryResolveNext(put.Into.Character, out int targetSlot)
            && Vector3.DistanceSquared(world.Characters.Next[slot].Position, world.Characters.Next[targetSlot].Position) <= GiveRange * GiveRange)
            return true;

        put.Report(ItemOutcome.Denied);
        return false;
    }

    /// <summary>
    /// A character lifts from their own inventory, or acts as the opener of a still-valid loot window (including internal trade).
    /// </summary>
    bool LiftActorMatches(World world, LiftItem lift) => lift.From.Holder != ItemHolder.Character || lift.Actor == lift.From.Character
        || LootOpener(world, lift.SessionId, lift.Actor, lift.From.Character) is not null;

    /// <summary>
    /// Resolves the original opener of the requested loot window after checking the displayed partner's current authority.
    /// </summary>
    CharacterId? LootOpener(World world, ulong session, CharacterId actor, CharacterId target) => session is > 0 and <= long.MaxValue
        ? world.SystemOf<Carrying.CarrySystem>()?.HeldLootOpener(world, _heldPlayerId, (long)session, actor, target) : null;

    /// <summary>
    /// The distant partner case uses the original opener's loot reach, leaving ordinary character drops on their existing range checks.
    /// </summary>
    CharacterId? OtherLootOpener(World world, PlaceHeld place, CharacterId actor) =>
        place is { Issuer: not null, Into.Holder: ItemHolder.Character }
        && LootOpener(world, place.SessionId, actor, place.Into.Character) is { } opener && opener != actor ? opener : null;

    /// <summary>
    /// A living downed character may keep using its own inventory or its already-authorized trade window, without reaching another owner.
    /// </summary>
    bool DownedWindowAction(World world, HeldCommand command, CharacterId actor, PlayerState state)
    {
        bool Window(ItemOwner owner) => owner == ItemOwner.Of(actor) || owner.Holder == ItemHolder.Stock
            && world.SystemOf<Trading.TradeSystem>()?.OpenStock(world, out var buyer, _heldPlayerId) is not null && buyer == actor;
        if (command is LiftItem lift) return Window(lift.From);
        if (state.Held is not { } held || !Window(held.From)) return false;
        return command switch
        {
            PlaceHeld place => Window(place.Into),
            ReturnHeld or RotateHeld => true,
            DropHeld => held.From == ItemOwner.Of(actor),
            _ => false,
        };
    }

    #region Windows and items

    /// <summary>
    /// The inventory of a character window a held item may come out of or go into: one of the player's characters, or the open loot's body when
    /// <paramref name="actor"/> is its looter; with <paramref name="putting"/> also when the actor is another character that may work the loot
    /// (<see cref="Carrying.CarrySystem.MayWorkLoot"/>: the original's window pair keeps the loot open when the selection changes, and the newly
    /// shown character's items go into it, <b>Observed</b>).
    /// </summary>
    Inventory? CharacterWindow(World world, CharacterId who, CharacterId actor, out CharacterCold? cold, bool putting = false)
    {
        cold = null;
        if (!world.Characters.TryResolveNext(who, out int slot) || world.Characters.Cold(slot) is not { Inventory: { } inventory } c)
            return null;
        bool own = _heldRequest is { } request
            ? (request.Issuer is null ? c.IsPlayer : world.MayOrder(request, who))
            : (!world.Players.RequiresExplicitControl && c.IsPlayer
                || world.Players.ControlOf(who) is { } control && control.Player == _heldPlayerId && world.Players.Validate(control));
        if (!own && !MayUseLootWindow(world, who, actor, putting)) return null;

        cold = c;
        return inventory;
    }

    /// <summary>
    /// Remote moves must match the issued loot session. Local moves use the active window directly.
    /// </summary>
    bool MayUseLootWindow(World world, CharacterId who, CharacterId actor, bool putting) => _heldRequest is { Issuer: not null } request
        ? LootOpener(world, request.SessionId, actor, who) is not null
        : world.SystemOf<Carrying.CarrySystem>()?.OpenLoot(world, _heldPlayerId) is { } open && open.Body == who
            && (open.Looter == actor || putting && Carrying.CarrySystem.MayWorkLoot(world, actor, open.Looter, open.Body));

    /// <summary>
    /// The inventory directly holding <paramref name="item"/>: the root, or the worn bag's contents.
    /// </summary>
    internal static Inventory? HolderOf(Inventory root, ItemInstance item) =>
        root.Items.Contains(item) ? root : root.Backpack?.Contents is { } bag && bag.Items.Contains(item) ? bag : null;

    /// <summary>
    /// Whether <paramref name="item"/> is the one the window's token names (its record, cell, quantity and quality, and with
    /// <paramref name="section"/> its section).
    /// </summary>
    internal static bool Matches(ItemInstance? item, InventoryItemToken t, bool section = true) => item is not null && item.Record == t.Record
        && (!section || item.Section == t.Section)
        && item.X == t.X && item.Y == t.Y && item.Quantity == t.Quantity && item.Quality == t.Quality && t.MarksOf(item);

    /// <summary>
    /// <paramref name="units"/> of <paramref name="item"/>: the item itself when that is all of it, else a split-off copy of full units (the stack
    /// keeps its partly used one).
    /// </summary>
    internal static ItemInstance Part(ItemInstance item, int units)
    {
        if (units >= item.Quantity) return item;
        var part = item.WithQuantity(units);   // the first units, with their receipt's first coins
        item.Quantity -= units;
        return part;
    }

    /// <summary>
    /// A machine window's input slot section (<c>in1</c>, <c>in2</c>, the layout's names) as an input index; -1 for any other.
    /// </summary>
    static int InputIndex(string section) => section is ['i', 'n', var d] && d is >= '1' and <= '9' ? d - '1' : -1;

    #endregion

    #region Lift

    /// <summary>
    /// What a lift takes out of <paramref name="holder"/> (<c>FUN_1407139a0</c>): the whole stack when <paramref name="count"/> reaches its
    /// quantity, else <paramref name="count"/> units (at least one).
    /// </summary>
    static ItemInstance Split(Inventory holder, ItemInstance item, int count)
    {
        count = Math.Max(1, count);
        if (count >= item.Quantity)
        {
            holder.Items.Remove(item);
            return item;
        }
        return Part(item, count);
    }

    /// <summary>
    /// Puts <paramref name="unit"/> on the mouse, remembering where it came from.
    /// </summary>
    void Hold(World world, LiftItem lift, ItemInstance unit, Inventory? grid, string section, int x, int y,
        Locks.Fixture? container = null, Production.Machine? machine = null)
    {
        HeldPlayer(world).Held = NewHeld(world, unit, lift.From, grid, section, x, y, lift.Actor,
            lift.Issuer is null ? null : world.Players.ControlOf(lift.Actor), lift.SessionId, lift.ContainerSessionId, container, machine);
        lift.Report(ItemOutcome.Moved, unit.Quantity);
    }

    /// <summary>
    /// Puts a new item on the mouse (<see cref="DebugHoldItem"/>), from <see cref="ItemOwner.Nowhere"/>; nothing while one is held or when the item
    /// cannot be made.
    /// </summary>
    void HoldMade(World world, DebugHoldItem hold)
    {
        var player = HeldPlayer(world);
        if (player.Held is not null || data is null) return;
        if (DebugGiveItem.Make(data, hold.Record, Math.Max(1, hold.Quantity), hold.Quality, hold.Exact) is not { } made) return;

        player.Held = new HeldItem { Item = made, From = ItemOwner.Nowhere, Section = "", Actor = hold.Actor };
    }

    /// <summary>
    /// Turns the held item a quarter (<see cref="RotateHeld"/>); nothing for a square one.
    /// </summary>
    void Rotate(World world)
    {
        if (HeldPlayer(world).Held is not { Item: var item } || item.Width == item.Height) return;

        item.Rotated = !item.Rotated;
        _heldRequest?.Report(ItemOutcome.Moved, item.Quantity);
    }

    /// <summary>
    /// Lifts an item out of a character window, the trader's stock or a site; nothing while one is held.
    /// </summary>
    void Lift(World world, LiftItem lift)
    {
        if (HeldPlayer(world).Held is not null) return;
        switch (lift.From.Holder)
        {
            case ItemHolder.Character:
                LiftFromCharacter(world, lift);
                return;
            case ItemHolder.Stock:
                LiftFromStock(world, lift);
                return;
            case ItemHolder.Site:
                LiftFromSite(world, lift);
                return;
        }
    }

    /// <summary>
    /// A lift out of a character window: a movable or limb section's item that is not locked on; a fitted prosthetic leaves a stump.
    /// </summary>
    void LiftFromCharacter(World world, LiftItem lift)
    {
        var t = lift.Item;
        if (CharacterWindow(world, lift.From.Character, lift.Actor, out var cold) is not { } root) return;
        var item = root.All().ElementAtOrDefault(t.Index);
        if (!Matches(item, t) || !(InventoryCommands.IsMovableSection(item!.Section) || InventoryCommands.IsLimbSection(item.Section))
                || HolderOf(root, item) is not { } holder)
            return;
        if (item.LockedOn)
        {
            world.Post(_heldPlayerId, LockedText);
            return;
        }
        if (InventoryCommands.LimbSlotOf(item.Section) is >= 0 and var limb)
        {
            // A fitted prosthetic comes off: the limb is a stump while it is held.
            if (cold!.Medical?.LimbPart(limb) is not { Limb: Bodies.LimbState.Replaced } part || part.ReplacementItem != item)
                return;
            cold.Medical.RemoveReplacement(limb);
        }
        var (section, x, y) = (item.Section, item.X, item.Y);
        Hold(world, lift, Split(holder, item, lift.Count), root, section, x, y);
        if (InventoryCommands.IsEquipmentSection(section) || InventoryCommands.IsLimbSection(section))
            _assembly?.RefreshEquipment(cold!);
    }

    /// <summary>
    /// A lift out of the open trade's stock, by its customer only.
    /// </summary>
    void LiftFromStock(World world, LiftItem lift)
    {
        var t = lift.Item;
        if (world.SystemOf<Trading.TradeSystem>()?.OpenStock(world, out var buyer, _heldPlayerId) is not { } stock || buyer != lift.Actor)
            return;
        var item = stock.All().ElementAtOrDefault(t.Index);
        if (!Matches(item, t) || HolderOf(stock, item!) is not { } holder) return;
        if (Trading.LoadedBagTrade.ContainsGoods(item!) && item!.Quantity != 1) return;
        Hold(world, lift, Split(holder, item!, lift.Count), stock, item!.Section, item.X, item.Y);
    }

    /// <summary>
    /// A lift out of an open container, a storage or bench grid (<c>main</c>), a machine's input (<c>in1</c>, <c>in2</c>) or its output or crafted
    /// items (<c>out</c>).
    /// </summary>
    void LiftFromSite(World world, LiftItem lift)
    {
        var t = lift.Item;
        string site = lift.From.Site;
        if (ContainerSections.Find(world, site, t.Section) is { } spot)
        {
            LiftFromSection(world, lift, spot);
            return;
        }
        if (ContainerCandidate(world, site, lift.ContainerSessionId)
            && ContainerFor(world, site, lift.Actor, out var opener, lift, lift.ContainerSessionId) is { } container)
        {
            if (opener is null || HeldPlayer(world).OpenContainer != site) return;
            var grid = container.Contents!;
            var item = grid.Items.ElementAtOrDefault(t.Index);
            if (!Matches(item, t, section: false) || ContainerSections.Find(world, site, item!.Section) is not null) return;
            Hold(world, lift, Split(grid, item!, lift.Count), grid, GroundBags.GridSection(site), item!.X, item.Y, container);
            world.Machines.Touch();
            return;
        }
        if (GroundBags.IsKey(site)) return;
        if (world.SystemOf<Production.ProductionSystem>()?.Reach(world, lift.Actor, site, fromSite: true, out _) is not { } m) return;
        LiftFromMachine(world, lift, m);
    }

    /// <summary>
    /// A lift out of a section of a mod's container (<see cref="ContainerSections"/>), by a character in its reach, when its mods let the item
    /// out (<see cref="IContainerSource.Refuses"/>).
    /// </summary>
    void LiftFromSection(World world, LiftItem lift, ContainerSectionSpot spot)
    {
        var t = lift.Item;
        var item = spot.Grid.Items.ElementAtOrDefault(t.Index);
        if (!Matches(item, t) || !ContainerSections.Reached(world, spot, lift.Actor, _heldPlayerId)) return;
        if (ContainerSections.TakeRefusal(world, spot, item!, lift.Actor) is { } refusal)
        {
            if (refusal.Length > 0) world.Post(_heldPlayerId, refusal);
            return;
        }

        Hold(world, lift, Split(spot.Grid, item!, lift.Count), spot.Grid, t.Section, item!.X, item.Y);
        world.Machines.Touch();
    }

    /// <summary>
    /// The machine section a lift names that holds leftovers of the lifted record; null for any other.
    /// </summary>
    static Production.InputSlot? StrayInput(Production.Machine m, InventoryItemToken t)
    {
        int k = InputIndex(t.Section);
        if (k < 0 || k >= m.Inputs.Length) return null;

        return m.Inputs[k].Strays.Exists(s => s.Item == t.Record) ? m.Inputs[k] : null;
    }

    /// <summary>
    /// A lift out of a machine in reach: its storage grid, its crafted items or its input or output counts (a new item of the slot's record); its
    /// window is redrawn after a lift.
    /// </summary>
    void LiftFromMachine(World world, LiftItem lift, Production.Machine m)
    {
        var t = lift.Item;
        if (t.Section == "main")
        {
            if (m.Storage is not { } storage || m.Closed || storage.Items.ElementAtOrDefault(t.Index) is not { } item
                    || !Matches(item, t, section: false))
                return;
            Hold(world, lift, Split(storage, item, lift.Count), storage, "main", item.X, item.Y, machine: m);
        }
        else if (t.Section == "out" && m.Craft is { } craft)
        {
            if (craft.Done.ElementAtOrDefault(t.Index) is not { } item || !Matches(item, t with { X = item.X, Y = item.Y }, section: false)) return;
            int count = Math.Max(1, lift.Count);
            bool whole = count >= item.Quantity;
            if (whole) craft.Done.Remove(item);
            Hold(world, lift, whole ? item : Part(item, count), null, "out", t.Index, 0, machine: m);
        }
        else if (StrayInput(m, t) is { } input)
        {
            // A bench section's leftover (Production.InputSlot.Strays), shown as its first item.
            int n = Math.Min(Math.Max(1, lift.Count), input.Strays.Find(s => s.Item == t.Record)!.Count);
            if (data?.Items.Create(t.Record, n) is not { } made) return;

            input.TakeStray(t.Record, n);
            Hold(world, lift, made, null, t.Section, 0, 0, machine: m);
        }
        else
        {
            int k = InputIndex(t.Section);
            (string Item, int Count) slot = t.Section == "out" ? (m.Output?.Recipe.Item ?? "",
                    m.Output?.Count ?? 0) : k >= 0 && k < m.Inputs.Length ? (m.Inputs[k].Item, m.Inputs[k].Count) : ("", 0);
            if (slot.Count <= 0 || slot.Item != t.Record || lift.Issuer is not null && slot.Count != t.Quantity) return;
            int n = Math.Clamp(lift.Count, 1, slot.Count);
            if (data?.Items.Create(slot.Item, n) is not { } made) return;
            if (t.Section == "out") m.Output!.Count -= n;
            else
                m.Inputs[k].Count -= n;
            Hold(world, lift, made, null, t.Section, 0, 0, machine: m);
        }
        world.Machines.Touch();
    }

    #endregion

    #region Place

    /// <summary>
    /// Where a held item is placed: the window's root inventory, the inventory holding the section (the worn bag's for
    /// <c>backpack_content</c>), the section's size in cells
    /// (0: one item whatever its footprint), and the window's character, container or machine.
    /// </summary>
    readonly record struct Target(Inventory Root, Inventory Grid, string Section, int Columns, int Rows, CharacterCold? Owner,
            Locks.Fixture? Container, Production.Machine? Machine)
    {
        /// <summary>
        /// The section of a mod's container it is (<see cref="ContainerSections"/>); null for the game's own.
        /// </summary>
        public ContainerSectionSpot? Mod { get; init; }
    }

    /// <summary>
    /// A placement past its checks: the held item, its target and cell, the units the target's stack takes (<see cref="Inventory.LimitOf"/>), the
    /// trade it is part of (<see cref="Buy"/> / <see cref="Sell"/>, else none), whether it leaves its window and the item's death and stolen marks
    /// from before, which a refusal and the units staying on the mouse keep.
    /// </summary>
    readonly record struct Placing(World World, HeldItem Held, ItemOwner Into, Target Target, int X, int Y, int Limit, bool Buy, bool Sell,
            Trading.TradeSystem? Trade, bool Changes, bool Death, StolenMark Mark);

    /// <summary>
    /// Places the held item (<c>FUN_140715560</c>, <b>Observed</b>): the section must take it
    /// (<see cref="InventoryCommands.SlotRefusal(string, ItemInstance, bool)"/>, a worn slot only what the owner's
    /// race may wear, a limited storage its items, a prosthetic slot a stump of its side); the cell is the drop's, moved inside the section (a
    /// footprint larger than the section is refused); two or more items under it refuse it; one locked on refuses it ("Item is locked in place.");
    /// one of the same kind in a grid is joined with it (<see cref="Combine"/>, even one that does not stack); in a trade a stack of its kind
    /// takes what it has room for (<see cref="Merge"/>). Two active receipts from different trades keep their stacks separate.
    /// Between the stock and the customer the units are capped to what the payer can afford and paid; a stolen item put on a stock that is no fence
    /// may get the seller caught. A refusal puts the item back.
    /// </summary>
    void Place(World world, PlaceHeld place)
    {
        var player = HeldPlayer(world);
        if (player.Held is not { } held) return;
        bool machineSlot = place.Into.Holder == ItemHolder.Site && !SiteGridSection(place.Into.Site, place.Section);
        if (machineSlot && ContainerSections.Find(world, place.Into.Site, place.Section) is null)
        {
            if (ContainerCandidate(world, place.Into.Site, place.ContainerSessionId) && GroundBags.Find(world, place.Into.Site) is not null)
            {
                ReturnHeldItem(world);
                return;
            }
            PlaceInSlot(world, held, place);
            return;
        }
        var into = place.Into;
        var item = held.Item;
        bool buy = held.From.Holder == ItemHolder.Stock && into.Holder != ItemHolder.Stock;
        bool sell = held.From.Holder != ItemHolder.Stock && into.Holder == ItemHolder.Stock;
        var trade = world.SystemOf<Trading.TradeSystem>();
        if (Reached(world, held, place, buy, sell, trade) is not { } target)
        {
            ReturnHeldItem(world);
            return;
        }
        if ((buy || sell) && Trading.LoadedBagTrade.ContainsGoods(item))
        {
            PlaceTradedBag(world, place, held, trade!, target, sell);
            return;
        }
        if (held.From.Holder == ItemHolder.Stock && Trading.LoadedBagTrade.ContainsGoods(item))
        {
            ReturnHeldItem(world);
            return;
        }
        if (ReferenceEquals(item.Contents, target.Grid)) { ReturnHeldItem(world); return; }
        if (Refusal(world, held, target) is { } refusal)
        {
            if (refusal.Length > 0) world.Post(_heldPlayerId, refusal);
            ReturnHeldItem(world);
            return;
        }

        // Outside the grids an item lies as its record has it; a refusal below puts it back as it lay (ReturnHeldItem).
        if (!InventoryCommands.IsGridSection(target.Section)) item.Rotated = false;

        // Money moved out of another's window into the player's own becomes cats.
        if (item.ItemFunction == PlayerSystem.MoneyFunction && target.Owner is { IsPlayer: true } && !HeldItemTheft.FromPlayerWindow(world, held)
                && !buy)
        {
            if (HeldItemTheft.Caught(world, held, Crime.CrimeSystem.TakeKind.Drag) || !Cash(world, item, item.Quantity, target.Owner!.Faction)) { ReturnHeldItem(world); return; }
            player.Held = null;
            HeldItemTheft.LeftLoot(world, held, item.Death);
            place.Report(ItemOutcome.Moved, item.Quantity);
            return;
        }

        if (Under(target, item, place, out int x, out int y) is not { } under)
        {
            ReturnHeldItem(world);
            return;
        }
        if (under.Count > 1 || under.Count == 0 && InventoryCommands.SectionFull(target.Grid, target.Section))
        {
            place.Report(ItemOutcome.Full);
            ReturnHeldItem(world);
            return;
        }
        // A swap or charge merge may put the old stack on the cursor, even on a deposit.
        if (under.Count != 0 && into.Holder == ItemHolder.Site && place.AccessRevision != 0
            && !world.Parties.Assets.Allows(place, into.Site, SiteRight.Withdraw | SiteRight.View))
        {
            place.Report(ItemOutcome.Denied);
            ReturnHeldItem(world);
            return;
        }
        if (under is [var kept] && target.Mod is { } spot && ContainerSections.TakeRefusal(world, spot, kept, held.Actor) is { } keeps)
        {
            // The item under it would come out in a swap: its section's mods keep it in.
            if (keeps.Length > 0) world.Post(_heldPlayerId, keeps);
            ReturnHeldItem(world);
            return;
        }
        if (under is [{ LockedOn: true }])
        {
            world.Post(_heldPlayerId, "Item is locked in place.");
            ReturnHeldItem(world);
            return;
        }
        if (into.Holder == ItemHolder.Stock && under is [var stockBag] && Trading.LoadedBagTrade.ContainsGoods(stockBag))
        {
            place.Report(ItemOutcome.Full);
            ReturnHeldItem(world);
            return;
        }
        if (into != held.From && HeldItemTheft.Caught(world, held, Crime.CrimeSystem.TakeKind.Drag))
        {
            ReturnHeldItem(world);
            return;
        }

        // A slot (one item, or a mod slot of several) takes one unit.
        bool slot = target.Columns == 0 || ModSlots.IsMultiItem(target.Section);
        int limit = slot ? 1 : target.Grid.LimitOf(item);
        // Leaving its window for another owner's: no longer a death item, maybe stolen. Put back on a refusal; the units that stay on the mouse keep
        // the old marks.
        bool changes = into != held.From, death = item.Death;
        var mark = item.Mark;
        string? site = into.Holder == ItemHolder.Site ? into.Site : null;
        if (changes)
        {
            item.Death = false;
            if (site is null || !world.Parties.Assets.Allows(place, site, SiteRight.Deposit) || !HeldItemTheft.FromPlayerWindow(world, held))
                item.Mark = HeldItemTheft.MarkFor(world, held, target.Owner, overwrite: false, site);
        }
        var p = new Placing(world, held, into, target, x, y, limit, buy, sell, trade, changes, death, mark);
        if (under is [var other])
        {
            bool kind = !slot && InventoryCommands.Stackable(item, other);
            if (kind && !buy && !sell) Combine(in p, other);
            else if (kind && limit > 1) Merge(in p, other);
            else
                Swap(in p, other);
            return;
        }
        PutUnits(in p);
    }

    /// <summary>
    /// Sends a packed backpack's chosen cell through the same trade settlement as a right click.
    /// </summary>
    void PlaceTradedBag(World world, PlaceHeld place, HeldItem held, Trading.TradeSystem trade, Target target, bool sell)
    {
        if (Under(target, held.Item, place, out int x, out int y) is null)
        {
            place.Report(ItemOutcome.Full);
            ReturnHeldItem(world);
            return;
        }

        var result = trade.TradeHeldBag(world, _heldPlayerId, held, target.Section, x, y, sell);
        if (result.Units > 0)
        {
            place.Report(ItemOutcome.Moved, result.Units);
            return;
        }

        place.Report(result.Error == "no_inventory_space" ? ItemOutcome.Full : ItemOutcome.Denied);
        ReturnHeldItem(world);
    }

    /// <summary>
    /// The target of a placement the trade and the item move's reach allow; null (the item goes back) when one refuses. The stock trades with its
    /// customer only: stock goes into the customer's windows, the customer's own items onto the stock; a player's other character window takes the
    /// trade over in reach. Between two player characters' windows the two must be in reach (<see cref="CharactersNear"/>).
    /// </summary>
    Target? Reached(World world, HeldItem held, PlaceHeld place, bool buy, bool sell, Trading.TradeSystem? trade)
    {
        var into = place.Into;
        CharacterId customer = CharacterId.None;
        if ((buy || sell) && trade?.OpenStock(world, out customer, _heldPlayerId) is null) return null;
        if ((buy || sell) && !PassTrade(world, trade!, buy ? into : held.From, ref customer, place)) return null;
        if (buy && into != ItemOwner.Of(customer) || sell && held.From != ItemOwner.Of(customer) || Resolve(world, held, place) is not { } target)
            return null;
        bool loot = held.LootOpener is { } opener && opener != held.Actor || OtherLootOpener(world, place, held.Actor) is not null;
        if (!loot && !CharactersNear(world, held.From, into)) return null;

        return target;
    }

    /// <summary>
    /// Whether a placement from one player character's window into another's is within the item move's reach (<c>FUN_140715560</c>,
    /// <see cref="ItemMoveReach.CharactersNear"/>, "Out of trading range."); true for any other placement, which keeps its own rules (the loot,
    /// containers, machines and the stock).
    /// </summary>
    bool CharactersNear(World world, ItemOwner from, ItemOwner into)
    {
        if (from.Holder != ItemHolder.Character || into.Holder != ItemHolder.Character || from.Character == into.Character) return true;

        var table = world.Characters;
        if (!table.TryResolveNext(from.Character, out int s) || !table.TryResolveNext(into.Character, out int t)) return true;
        if (table.Cold(s) is not { IsPlayer: true } || table.Cold(t) is not { IsPlayer: true }) return true;

        return ItemMoveReach.CharactersNear(data, world, s, t, _heldPlayerId);
    }

    /// <summary>
    /// The window section a placement goes into: a character window's grid, bag or slot, the stock, a container's or a storage machine's grid; null
    /// for any other.
    /// </summary>
    Target? Resolve(World world, HeldItem held, PlaceHeld place)
    {
        var into = place.Into;
        switch (into.Holder)
        {
            case ItemHolder.Character:
                {
                    if (CharacterWindow(world, into.Character, held.Actor, out var cold, putting: true) is not { } root) return null;
                    if (place.Section == "backpack_content")
                        return root.Backpack?.Contents is { } bag ? new(root, bag, place.Section, bag.Width, bag.Height, cold, null, null) : null;
                    if (place.Section == "main")
                        return new(root, root, place.Section, root.Width, root.Height, cold, null, null);
                    if (!InventoryCommands.IsEquipmentSection(place.Section) && !InventoryCommands.IsLimbSection(place.Section))
                        return null;
                    var (w, h) = InventoryCommands.IsSingleSlot(place.Section) ? (0, 0) : InventoryCommands.SectionSize(place.Section);
                    return new(root, root, place.Section, w, h, cold, null, null);
                }
            case ItemHolder.Stock:
                return place.Section == "main" && world.SystemOf<Trading.TradeSystem>()?.OpenStock(world,
                        out var buyer, _heldPlayerId) is { } stock && buyer == held.Actor
                    ? new(stock, stock, "main", stock.Width, stock.Height, null, null, null) : null;
            default:
                if (!SiteGridSection(into.Site, place.Section)) return SectionTarget(world, held, place);
                if (ContainerCandidate(world, into.Site, place.ContainerSessionId)
                    && ContainerFor(world, into.Site, held.Actor, out var opener, place, place.ContainerSessionId) is { } container)
                {
                    var grid = container.Contents!;
                    bool open = opener is not null && HeldPlayer(world).OpenContainer == into.Site;
                    string section = GroundBags.GridSection(into.Site);
                    return open ? new(grid, grid, section, grid.Width, grid.Height, null, container, null) : null;
                }
                if (GroundBags.IsKey(into.Site)) return null;

                return world.SystemOf<Production.ProductionSystem>()?.Reach(world, held.Actor, into.Site, fromSite: false, out _) is { Storage: { } storage,
                        Closed: false } m
                    ? new(storage, storage, "main", storage.Width, storage.Height, null, null, m) : null;
        }
    }

    /// <summary>
    /// Site windows traditionally use the main grid address. A loose bag also exposes the address of its contents.
    /// </summary>
    static bool SiteGridSection(string site, string section) => section == "main" || GroundBags.IsKey(site) && section == "backpack_content";

    /// <summary>
    /// Explicit container openings and loose bags resolve through container access. An unqualified machine key uses its machine window.
    /// </summary>
    static bool ContainerCandidate(World world, string site, ulong session) =>
        session != 0 || GroundBags.IsKey(site) || world.Machines.Find(site) is null;

    /// <summary>
    /// A placement into a section of a mod's container (<see cref="ContainerSections"/>) by a character in its reach, as into a slot (0 x 0).
    /// Null for any other section, or out of reach.
    /// </summary>
    Target? SectionTarget(World world, HeldItem held, PlaceHeld place)
    {
        if (ContainerSections.Find(world, place.Into.Site, place.Section) is not { } spot
            || !ContainerSections.Reached(world, spot, held.Actor, _heldPlayerId))
            return null;

        return new(spot.Grid, spot.Grid, place.Section, 0, 0, null, spot.Fixture, null) { Mod = spot };
    }

    /// <summary>
    /// A player's character window trades when in reach of the trader, one other than the customer's taking the trade over; false (after "Out of
    /// trading range.") when it is too far.
    /// </summary>
    bool PassTrade(World world, Trading.TradeSystem trade, ItemOwner window, ref CharacterId customer, SimCommand command)
    {
        if (window.Holder != ItemHolder.Character) return true;
        if (!world.Characters.TryResolveNext(window.Character, out int w) || world.Characters.Cold(w) is not { IsPlayer: true })
            return true;
        if (!trade.TradeWith(world, window.Character, _heldPlayerId, command)) return false;
        customer = window.Character;
        return true;
    }

    /// <summary>
    /// Why the target's section refuses the held item (posted unless empty), or null when it takes it. A section of a mod's container asks its
    /// mods instead of the game's slot rules (<see cref="ContainerSections.PutRefusal"/>).
    /// </summary>
    string? Refusal(World world, HeldItem held, Target target)
    {
        var item = held.Item;
        if (target.Mod is { } spot) return ContainerSections.PutRefusal(world, spot, item, held.Actor);

        string? refusal = InventoryCommands.SlotRefusal(target.Section, item,
                item.WearableBy(WearAsks.Of(target.Owner, item.Record, target.Section)));
        if (refusal is null && InventoryCommands.SectionClosedFor(target.Owner, target.Section, item))
            refusal = "Can't wear that item.";
        if (refusal is null && target.Section == "main"
                && InventoryCommands.MainClosed(target.Owner)) refusal = "";   // a live animal's grid (the original leaves it out of the window)
        if (refusal is null && target.Machine is { Data.IsStorage: true } storage && !storage.Data.TakesByHand(item.Record, item.Type))
            refusal = "Invalid container type.";
        if (refusal is null && InventoryCommands.LimbSlotOf(target.Section) is >= 0 and var limbSlot)
            refusal = LimbRefusal(target, item, limbSlot);
        return refusal;
    }

    /// <summary>
    /// Why prosthetic slot <paramref name="limbSlot"/> refuses the item, or null when it takes it: another side's (or no) prosthetic gets "Invalid
    /// container type." (the section's type 50 + slot against the item's <c>slot</c>, <c>FUN_14074bc30</c>); a slot without a stump or a fitted
    /// prosthetic is disabled in the original and takes no drop, so it refuses silently.
    /// </summary>
    string? LimbRefusal(Target target, ItemInstance item, int limbSlot)
    {
        if (data?.Items.Limb(item.Record)?.LimbSlot != limbSlot) return "Invalid container type.";
        if (target.Owner?.Medical?.LimbPart(limbSlot) is not { Limb: Bodies.LimbState.Stump or Bodies.LimbState.Replaced }) return "";
        return null;
    }

    /// <summary>
    /// The items under the held item in the target's section (a slot: whatever is in it) at the cell it lands at; null (the item goes back) when
    /// its footprint is larger than the section.
    /// </summary>
    static List<ItemInstance>? Under(Target target, ItemInstance item, PlaceHeld place, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (target.Columns == 0) return target.Grid.Items.Where(i => i.Section == target.Section).ToList();
        if (item.Width > target.Columns || item.Height > target.Rows) return null;
        x = Math.Clamp(place.X, 0, target.Columns - item.Width);
        y = Math.Clamp(place.Y, 0, target.Rows - item.Height);
        int cx = x, cy = y;
        return target.Grid.Items.Where(i => i.Section == target.Section && cx < i.X + i.Width && i.X < cx + item.Width && cy < i.Y + i.Height
                && i.Y < cy + item.Height).ToList();
    }

    /// <summary>
    /// Puts the placement's old marks back on <paramref name="i"/>.
    /// </summary>
    static void Undo(in Placing p, ItemInstance i) => (i.Death, i.Mark) = (p.Death, p.Mark);

    /// <summary>
    /// A refused placement: the old marks back on the held item, and it goes back.
    /// </summary>
    void Refuse(in Placing p)
    {
        Undo(in p, p.Held.Item);
        ReturnHeldItem(p.World);
    }

    /// <summary>
    /// The units the trade lets through (all of them outside a trade); 0: refused, put back.
    /// </summary>
    int Exchange(in Placing p, int units, bool all)
    {
        var world = p.World;
        var item = p.Held.Item;
        if (!p.Buy && !p.Sell) return units;
        if (p.Sell && p.Trade!.CaughtSelling(world, item, _heldPlayerId)) return 0;
        int k = p.Trade!.AffordHeld(world, item, units, p.Sell, _heldPlayerId);
        if (all && k is > 0 && k < units)
        {
            world.Post(_heldPlayerId, p.Sell ? "The shopkeeper can't afford that." : "You can't afford that.");
            return 0;
        }
        return k;
    }

    /// <summary>
    /// The held item onto the one stack of its kind under it: what the stack has room for (a full stack takes nothing and the item stays on the
    /// mouse), paid in a trade; the merged stack lies at the drop's cell.
    /// </summary>
    void Merge(in Placing p, ItemInstance other)
    {
        var (world, held, target) = (p.World, p.Held, p.Target);
        var item = held.Item;
        bool buy = p.Buy, sell = p.Sell;
        int room = Math.Min(p.Limit - other.Quantity, item.Quantity);
        if (room <= 0)
        {
            Undo(in p, item);   // a full stack: the item stays on the mouse
            _heldRequest?.Report(ItemOutcome.Full);
            return;
        }
        int n = Exchange(in p, room, all: false);
        if (n <= 0)
        {
            Refuse(in p);
            return;
        }
        if (!p.Trade!.TryPayHeld(world, item, n, sell, _heldPlayerId, out var receipt, other.Buyback))
        {
            Refuse(in p);
            return;
        }

        InventoryCommands.Merge(other, item, n, receipt);
        // The merged stack lies at the drop's cell.
        (other.X, other.Y) = (p.X, p.Y);
        if (item.Quantity <= 0) HeldPlayer(world).Held = null;
        else
            Undo(in p, item);
        if (buy || sell) p.Trade!.ReportHeld(world, _heldPlayerId);
        if (p.Changes) HeldItemTheft.LeftLoot(world, held, p.Death);
        if (p.Changes) HeldItemTheft.ReportTake(world, held, n, caught: false);
        Touched(world, held, target);
        _heldRequest?.Report(ItemOutcome.Moved, n);
    }

    /// <summary>
    /// A swap: the held item takes the other's place, the other goes onto the mouse.
    /// </summary>
    void Swap(in Placing p, ItemInstance other)
    {
        var (world, held, target) = (p.World, p.Held, p.Target);
        var item = held.Item;
        bool buy = p.Buy, sell = p.Sell;
        if (item.Quantity > p.Limit || Exchange(in p, item.Quantity, all: true) <= 0)
        {
            if (item.Quantity > p.Limit) _heldRequest?.Report(ItemOutcome.Full);
            Refuse(in p);
            return;
        }
        if (buy || sell)
        {
            if (!p.Trade!.TryPayHeld(world, item, item.Quantity, sell, _heldPlayerId, out var paid)) { Refuse(in p); return; }
            item.Buyback = paid;
        }
        target.Grid.Items.Remove(other);
        if (InventoryCommands.LimbSlotOf(target.Section) is >= 0 and var fitted)
            target.Owner?.Medical?.RemoveReplacement(fitted);
        Put(target, item, p.X, p.Y);
        HoldOther(in p, other);
        if (buy || sell) p.Trade!.ReportHeld(world, _heldPlayerId);
        if (p.Changes) HeldItemTheft.LeftLoot(world, held, p.Death);
        if (p.Changes) HeldItemTheft.ReportTake(world, held, item.Quantity, caught: false);
        Touched(world, held, target);
        _heldRequest?.Report(ItemOutcome.Moved, item.Quantity);
    }

    /// <summary>
    /// The held item onto one of its kind outside a trade (<c>FUN_140715560</c> with the stack join <c>FUN_14075e220</c>, <b>Verified</b> by
    /// decompile): the held units past the stack limit are split off first (<c>FUN_14070f240</c>); the rest and the other pool their units and
    /// charges (<see cref="InventoryCommands.Join"/>), lying at the drop's cell with the units up to the limit, full ones when it is cut there; what
    /// is left of the other, with the partly used unit, goes onto the mouse, and the split-off units then go back where they came from
    /// (<c>FUN_14070d860</c>), else they stay on the mouse. So a full stack, or an item that does not stack, takes the held item's charges: two
    /// half-used first aid kits make one full kit.
    /// </summary>
    void Combine(in Placing p, ItemInstance other)
    {
        var (world, held, target) = (p.World, p.Held, p.Target);
        var item = held.Item;
        if (!TradeReceipt.Compatible(item.Buyback, other.Buyback))
        {
            Undo(in p, item);
            return;
        }

        int placed = Math.Min(p.Limit, item.Quantity);
        var unit = Part(item, placed);
        bool rest = !ReferenceEquals(unit, item);
        InventoryCommands.Join(unit, other, p.Limit);

        target.Grid.Items.Remove(other);
        Put(target, unit, p.X, p.Y);

        // The split-off units keep their old marks: they go back, or stay on the mouse.
        if (rest) Undo(in p, item);
        if (other.Quantity > 0)
        {
            if (rest) ReturnHeldItem(world);
            HoldOther(in p, other);
        }
        else if (!rest) HeldPlayer(world).Held = null;

        if (p.Changes) HeldItemTheft.LeftLoot(world, held, p.Death);
        if (p.Changes) HeldItemTheft.ReportTake(world, held, placed, caught: false);
        Touched(world, held, target);
        _heldRequest?.Report(ItemOutcome.Moved, placed);
    }

    /// <summary>
    /// Puts <paramref name="other"/>, taken out of the placement's window, onto the mouse.
    /// </summary>
    void HoldOther(in Placing p, ItemInstance other) => HeldPlayer(p.World).Held = NewHeld(p.World, other, p.Into,
        p.Target.Root, other.Section, other.X, other.Y, p.Held.Actor, p.Held.ControlGrant,
        _heldRequest?.SessionId ?? p.Held.SessionId, _heldRequest?.ContainerSessionId ?? p.Held.ContainerSessionId,
        p.Target.Mod is null ? p.Target.Container : null, p.Target.Machine);

    /// <summary>
    /// The held item onto free cells: the units the section's stack and the trade let through, the rest staying on the mouse.
    /// </summary>
    void PutUnits(in Placing p)
    {
        var (world, held, target) = (p.World, p.Held, p.Target);
        var item = held.Item;
        bool buy = p.Buy, sell = p.Sell;
        int n = Exchange(in p, Math.Min(p.Limit, item.Quantity), all: false);
        if (n <= 0)
        {
            Refuse(in p);
            return;
        }
        TradeReceipt? receipt = null;
        if ((buy || sell) && !p.Trade!.TryPayHeld(world, item, n, sell, _heldPlayerId, out receipt)) { Refuse(in p); return; }
        var unit = Part(item, n);
        if (buy || sell) unit.Buyback = receipt;
        Put(target, unit, p.X, p.Y);
        if (ReferenceEquals(unit, item)) HeldPlayer(world).Held = null;
        else
            Undo(in p, item);
        if (buy || sell) p.Trade!.ReportHeld(world, _heldPlayerId);
        if (p.Changes) HeldItemTheft.LeftLoot(world, held, p.Death);
        if (p.Changes) HeldItemTheft.ReportTake(world, held, n, caught: false);
        Touched(world, held, target);
        _heldRequest?.Report(ItemOutcome.Moved, n);
    }

    /// <summary>
    /// Puts an item into the target's section at (<paramref name="x"/>, <paramref name="y"/>); a prosthetic is fitted on its stump.
    /// </summary>
    void Put(Target target, ItemInstance item, int x, int y)
    {
        (item.Section, item.X, item.Y) = (target.Section, x, y);
        target.Grid.Items.Add(item);
        if (InventoryCommands.LimbSlotOf(target.Section) >= 0 && target.Owner?.Medical is { } medical && data?.Items.Limb(item.Record) is { } limb)
        {
            medical.FitReplacement(limb, item, item.LimbDamage, item.LimbWear, item.LimbStun);
            (item.LimbDamage, item.LimbWear, item.LimbStun) = (0, 0, 0);
        }
    }

    /// <summary>
    /// After a placement: a worn section re-dresses its character; a machine or container's window is redrawn.
    /// </summary>
    void Touched(World world, HeldItem held, Target target)
    {
        if (target.Owner is { } owner && (InventoryCommands.IsEquipmentSection(target.Section) || InventoryCommands.IsLimbSection(target.Section)))
            _assembly?.RefreshEquipment(owner);
        if (target.Container is not null || target.Machine is not null || held.From.Holder == ItemHolder.Site)
            world.Machines.Touch();
    }

    /// <summary>
    /// The held item onto a machine's input slot (<c>in1</c>, <c>in2</c>): the input of its record takes what it has room for, the rest stays on the
    /// mouse; the output (<c>out</c>) takes nothing (the original's section named "out" refuses every item). A refusal puts it back.
    /// </summary>
    void PlaceInSlot(World world, HeldItem held, PlaceHeld place)
    {
        var item = held.Item;
        int k = InputIndex(place.Section);
        if (held.From.Holder == ItemHolder.Stock
                || world.SystemOf<Production.ProductionSystem>()?.Reach(world, held.Actor, place.Into.Site,
                        fromSite: false, out _) is not { } m || k < 0 || k >= m.Inputs.Length)
        {
            ReturnHeldItem(world);
            return;
        }
        if (!m.Inputs[k].Takes(item.Record) || place.AccessRevision != 0 && item.Mark != StolenMark.None)
        {
            world.Post(_heldPlayerId, "Invalid container type.");
            ReturnHeldItem(world);
            return;
        }
        int n = Math.Min(m.Inputs[k].Recipe.Capacity - m.Inputs[k].Count, item.Quantity);
        if (n <= 0)
        {
            place.Report(ItemOutcome.Full);
            ReturnHeldItem(world);
            return;
        }
        bool death = item.Death;
        m.Inputs[k].Count += n;
        item.Quantity -= n;
        if (item.Quantity <= 0) HeldPlayer(world).Held = null;
        if (place.Into != held.From) HeldItemTheft.LeftLoot(world, held, death);
        world.Machines.Touch();
        place.Report(ItemOutcome.Moved, n);
    }

    #endregion

    #region Give and drop

    /// <summary>
    /// Gives the held item to a character in the world (<c>FUN_1407136a0</c>): someone other than its window's owner, within <see cref="GiveRange"/>
    /// (<see cref="StealRange"/> for a non-player window's item; "Out of trading range."), added where it fits in its inventory
    /// (<see cref="Inventory.Add"/>; a live animal's worn bag only, <see cref="InventoryCommands.MainClosed"/>), else in a free slot that takes it.
    /// Nothing fits: "No room for that item." and it goes back; what does not fit stays on the mouse. Stock is not given away.
    /// </summary>
    void Give(World world, GiveHeld give)
    {
        var player = HeldPlayer(world);
        if (player.Held is not { } held) return;
        var table = world.Characters;
        if (held.From.Holder == ItemHolder.Stock || held.From == ItemOwner.Of(give.Target) || !table.TryResolveNext(give.Target, out int s)
                || table.Cold(s) is not { Inventory: { } into } taker || !Reaches(world, held, s))
        {
            ReturnHeldItem(world);
            return;
        }

        if (HeldItemTheft.Caught(world, held, Crime.CrimeSystem.TakeKind.Give))
        {
            ReturnHeldItem(world);
            return;
        }
        var item = held.Item;
        bool death = item.Death;
        var mark = item.Mark;
        int before = item.Quantity;
        (item.Death, item.Mark) = (false, HeldItemTheft.MarkFor(world, held, taker, overwrite: true));
        // A whole stack that fits goes in as the item itself, its quantity unchanged: only the result tells it apart from nothing fitting. A live
        // animal's shut grid takes nothing (InventoryCommands.MainClosed), only its worn bag does: food given to a bagless dog is "No room for that
        // item." in the original.
        bool all = into.Add(item, mainShut: InventoryCommands.MainClosed(taker));

        // Engine choice, as a pick-up: what no grid takes goes into a free slot that takes it (a polearm fits no grid, only the back slot).
        bool worn = !all && item.Quantity == before
                && (InventoryCommands.TryEquip(into, item, taker) || InventoryCommands.TryWearBag(into, item, taker));
        all |= worn;
        if (!all && item.Quantity == before)
        {
            (item.Death, item.Mark) = (death, mark);
            world.Post(_heldPlayerId, "No room for that item.");
            give.Report(ItemOutcome.Full);
            ReturnHeldItem(world);
            return;
        }
        if (all) player.Held = null;
        else
            (item.Death, item.Mark) = (death, mark);
        if (worn) _assembly?.RefreshEquipment(taker);
        HeldItemTheft.LeftLoot(world, held, death);
        HeldItemTheft.ReportTake(world, held, all ? before : before - item.Quantity, caught: false);
        if (held.From.Holder == ItemHolder.Site) world.Machines.Touch();
        give.Report(ItemOutcome.Moved, all ? before : before - item.Quantity);
    }

    /// <summary>
    /// Whether a give of the held item reaches the character in slot <paramref name="s"/>: within <see cref="GiveRange"/> of its window's character
    /// or its holder (<see cref="StealRange"/> for a non-player window's item; "Out of trading range."), false when neither is about. An item made on
    /// the mouse (<see cref="ItemOwner.Nowhere"/>) is at no one's side, so it reaches anyone.
    /// </summary>
    bool Reaches(World world, HeldItem held, int s)
    {
        if (held.From.Holder == ItemHolder.Nowhere) return true;
        if (DropSpot(world, held) is not var (from, _)) return false;

        var at = world.Characters.Next[s].Position;
        float reach = HeldItemTheft.FromPlayerWindow(world, held) ? GiveRange : StealRange;
        if (Vector2.Distance(new(from.X, from.Z), new(at.X, at.Z)) <= reach) return true;

        world.Post(_heldPlayerId, "Out of trading range.");
        return false;
    }

    /// <summary>
    /// Drops the held item on the ground (<c>FUN_1407136a0</c>): out of the player's own windows (a character of the player's faction, a machine, a
    /// container of the player's faction), and with <see cref="World.DropFromLoot"/> (Meitou) out of an open character loot window too
    /// (<see cref="DropLoot"/>); otherwise it goes back, as the game sends back anything from a non-player window. It lands at the feet of its
    /// window's character (else of its holder), a little ahead (engine choice), turned at random.
    /// </summary>
    void DropHeldItem(World world)
    {
        if (HeldPlayer(world).Held is not { } held) return;

        bool own = HeldItemTheft.FromPlayerWindow(world, held);
        bool loot = !own && world.DropFromLoot && held.From.Holder == ItemHolder.Character;
        if (!own && !loot || DropSpot(world, held) is not var (at, slot))
        {
            ReturnHeldItem(world);
            return;
        }

        if (loot)
        {
            DropLoot(world, held, at, slot);
            return;
        }

        HeldPlayer(world).Held = null;
        Ground(world, held.Item, at, slot);
        _heldRequest?.Report(ItemOutcome.Moved, held.Item.Quantity);
    }

    /// <summary>
    /// Drops the held item out of a non-player character's loot window (<see cref="World.DropFromLoot"/>) as other loot takes go: the pickpocket
    /// roll (caught, it goes back), the theft mark, the death-item flag cleared and a downed body butchered for it, and the goods-taken report.
    /// </summary>
    void DropLoot(World world, HeldItem held, Vector3 at, int slot)
    {
        if (HeldItemTheft.Caught(world, held, Crime.CrimeSystem.TakeKind.Drag))
        {
            ReturnHeldItem(world);
            return;
        }

        var item = held.Item;
        bool death = item.Death;
        int units = item.Quantity;
        (item.Death, item.Mark) = (false, HeldItemTheft.MarkForDrop(world, held));
        HeldPlayer(world).Held = null;
        Ground(world, item, at, slot);

        HeldItemTheft.LeftLoot(world, held, death);
        HeldItemTheft.ReportTake(world, held, units, caught: false);
        _heldRequest?.Report(ItemOutcome.Moved, units);
    }

    /// <summary>
    /// Where a held item lands on the ground: ahead of its window's character, else of its holder (with that character's slot); null when neither is
    /// about.
    /// </summary>
    static (Vector3 At, int Slot)? DropSpot(World world, HeldItem held)
    {
        var table = world.Characters;
        int s = held.From.Holder == ItemHolder.Character && table.TryResolveNext(held.From.Character,
                out int o) ? o : table.TryResolveNext(held.Actor, out int a) ? a : -1;
        return s < 0 ? null : (AheadOf(world, s), s);
    }

    /// <summary>
    /// How far ahead of a character an item it drops lands, and the most its ground may differ in height from the character's there (engine
    /// choices).
    /// </summary>
    const float DropReach = 3, DropStep = 4;

    /// <summary>
    /// The ground ahead of a character where an item it drops lands: <see cref="DropReach"/> units ahead, nearer (to its feet) while the spot is
    /// not one it could stand on at about its own height. Past the edge of a walkway or against a wall the height there is the ground far below or
    /// the wall's top, and the item was out of sight and reach.
    /// </summary>
    static Vector3 AheadOf(World world, int slot)
    {
        ref var hot = ref world.Characters.Next[slot];
        var ahead = new Vector3(StrictMathF.Sin(hot.Yaw), 0, StrictMathF.Cos(hot.Yaw));
        for (float reach = DropReach; reach > 0; reach -= 0.5f)
        {
            var at = hot.Position + ahead * reach;
            if (!world.Walkability.TryStand(at.X, at.Z, hot.Position.Y, out float y) || MathF.Abs(y - hot.Position.Y) > DropStep) continue;

            at.Y = y;
            return at;
        }

        return hot.Position;
    }

    /// <summary>
    /// Drops an item the character wore in front of it (<c>FUN_1405ca740</c>, character vtable slot 53: the item is placed ahead of the character and
    /// leaves its inventory).
    /// </summary>
    internal static void DropAhead(World world, int slot, ItemInstance item) => Ground(world, item, AheadOf(world, slot), slot);

    /// <summary>
    /// An item on the ground, turned at random (the original's physics tumbles it) by a roll of the character and the tick.
    /// </summary>
    static void Ground(World world, ItemInstance item, Vector3 at, int slot)
    {
        item.Section = "main";
        world.GroundItems.Drop(item, at, Rng.Float(Rng.Hash(world.Seed, (ulong)slot, RngPurpose.Loot, (ulong)world.Tick)) * MathF.Tau);
    }

    #endregion

    #region Return

    /// <summary>
    /// Puts the held item back (<c>FUN_14070d860</c>, <b>Observed</b>): into its old place when that is still free (a prosthetic refitted on its
    /// stump), else wherever its window's inventory takes it (<see cref="Inventory.Add"/>; a live animal's worn bag only), else after arranging that
    /// inventory (<see cref="InventoryCommands.Arrange"/>), else onto the ground. A machine slot's units go back into the slot. An item from
    /// <see cref="ItemOwner.Nowhere"/> is deleted.
    /// </summary>
    internal void ReturnHeldItem(World world)
    {
        var player = HeldPlayer(world);
        if (player.Held is not { } held) return;
        Trading.Shop? stock = null;
        if (held.From.Holder == ItemHolder.Stock)
        {
            stock = world.Squads.Find(held.SourceMerchant)?.Shop;
            if (!ReferenceEquals(stock, held.SourceShop)) stock = null;
            if (stock is not null) world.SystemOf<Trading.TradeSystem>()?.SettleView(world, stock);
        }
        player.Held = null;
        try
        {
            if (held.From.Holder == ItemHolder.Stock && Trading.LoadedBagTrade.ContainsGoods(held.Item))
            {
                if (stock?.View.LoadedBags.Find(held.Item) is { } source && source.Current(world))
                    stock.View.LoadedBags.Show(world, stock.Window, source.Grid, source.Item, held.X, held.Y);
                return;
            }
            ReturnHeldCore(world, held, held.From.Holder == ItemHolder.Stock ? stock?.Window : held.Grid);
        }
        finally
        {
            if (stock is not null) world.SystemOf<Trading.TradeSystem>()?.SettleView(world, stock);
        }
    }

    /// <summary>
    /// Returns the held item to its still-current source; shop projections may have changed while another player used a physical container.
    /// </summary>
    void ReturnHeldCore(World world, HeldItem held, Inventory? source)
    {
        if (held.From.Holder == ItemHolder.Nowhere) return;   // made on the mouse: it has no place to go back to and is deleted

        var item = held.Item;
        item.Rotated = held.Rotated;   // as it lay, so its old cell takes it
        bool missingStock = held.From.Holder == ItemHolder.Stock && source is null;
        bool replacedCharacter = held.From.Holder == ItemHolder.Character
            && (!world.Characters.TryResolveNext(held.From.Character, out int originalSlot)
                || !ReferenceEquals(world.Characters.Cold(originalSlot)?.Inventory, held.Grid));
        bool replacedSite = held.From.Holder == ItemHolder.Site && !SameSourceSite(world, held);
        if (missingStock || replacedCharacter || replacedSite)
        {
            Ground(world, item, held.Origin, 0);
            return;
        }
        if (source is not { } root)
        {
            ReturnToMachine(world, held, item);
            return;
        }
        var table = world.Characters;
        var owner = held.From.Holder == ItemHolder.Character && table.TryResolveNext(held.From.Character, out int s) ? table.Cold(s) : null;
        if (held.From.Holder == ItemHolder.Site) world.Machines.Touch();
        var grid = held.From.Holder == ItemHolder.Character && held.Section == "backpack_content" ? root.Backpack?.Contents : root;
        if (grid is not null && BackInPlace(world, grid, held, item, owner))
        {
            if (owner is not null && (InventoryCommands.IsEquipmentSection(held.Section) || InventoryCommands.IsLimbSection(held.Section)))
                _assembly?.RefreshEquipment(owner);
            return;
        }

        if (held.From.Holder == ItemHolder.Site && ContainerSections.Find(world, held.From.Site, held.Section) is not null)
        {
            ReturnFromSection(world, held, item, root);
            return;
        }

        if (held.From.Holder == ItemHolder.Site && held.Section == "backpack_content")
        {
            if (root.AddTo("backpack_content", item)
                || InventoryCommands.ArrangeSection(world, root, "backpack_content", held.From, InventoryArrangeReason.MakeRoom)
                && root.AddTo("backpack_content", item))
                return;
            if (DropSpot(world, held) is var (spot, slot)) Ground(world, item, spot, slot);
            return;
        }

        // A live animal's shut grid takes nothing back (InventoryCommands.MainClosed): an item swapped out of its bag goes back into the bag, and
        // only the bag is arranged for room. A bag that is not empty never goes inside it (engine choice, the bag-in-bag rule): it drops.
        bool shut = InventoryCommands.MainClosed(owner);
        bool canAdd = !shut || item.Contents is not { Items.Count: > 0 };
        if (canAdd && root.Add(item, shut)) return;
        if (canAdd && MakeRoom(world, root, held.From, shut) && root.Add(item, shut)) return;
        if (DropSpot(world, held) is var (at, from)) Ground(world, item, at, from);
        else Ground(world, item, held.Origin, 0);
    }

    /// <summary>
    /// Rollback can restore the item to its original source once the grant expires, as long as the physical source still exists.
    /// </summary>
    static bool SameSourceSite(World world, HeldItem held)
    {
        if (held.SourceContainer is { } container && held.Grid is { } grid)
            return GroundBags.SameContainer(container, GroundBags.Find(world, held.From.Site), grid);
        if (held.SourceMachine is { } machine) return ReferenceEquals(world.Machines.Find(held.From.Site), machine);

        return ContainerSections.Find(world, held.From.Site, held.Section) is { } spot && ReferenceEquals(spot.Grid, held.Grid);
    }

    /// <summary>
    /// A held item out of a section of a mod's container whose place there is taken (the item a swap took out, engine choice): into the
    /// inventory of the character that holds it, else the container's main grid, else onto the ground.
    /// </summary>
    static void ReturnFromSection(World world, HeldItem held, ItemInstance item, Inventory root)
    {
        var table = world.Characters;
        if (table.TryResolveNext(held.Actor, out int a) && table.Cold(a) is { Inventory: { } own } actor
            && own.Add(item, InventoryCommands.MainClosed(actor)))
        {
            return;
        }

        if (root.Add(item)) return;
        if (DropSpot(world, held) is var (at, slot)) Ground(world, item, at, slot);
    }

    /// <summary>
    /// Arranges the held item's inventory for room (only its worn bag when the main grid is <paramref name="shut"/>).
    /// </summary>
    static bool MakeRoom(World world, Inventory root, ItemOwner from, bool shut) =>
        InventoryCommands.Arrange(world, root, from, InventoryArrangeReason.MakeRoom, shut ? true : null);

    /// <summary>
    /// The held item into its old place: a free slot (a prosthetic on its stump), or its old cell when it is free and its stack fits there.
    /// </summary>
    bool BackInPlace(World world, Inventory grid, HeldItem held, ItemInstance item, CharacterCold? owner)
    {
        string section = held.Section;
        bool modSection = held.From.Holder == ItemHolder.Site && ContainerSections.Find(world, held.From.Site, section) is not null;
        if (InventoryCommands.LimbSlotOf(section) is >= 0 and var limbSlot)
        {
            if (owner?.Medical is not { } medical || data?.Items.Limb(item.Record) is not { } limb
                    || medical.LimbPart(limbSlot) is not { Limb: Bodies.LimbState.Stump }
                || grid.Items.Exists(i => i.Section == section)) return false;
            medical.FitReplacement(limb, item, item.LimbDamage, item.LimbWear, item.LimbStun);
            (item.LimbDamage, item.LimbWear, item.LimbStun) = (0, 0, 0);
        }
        else if (modSection || InventoryCommands.IsSingleSlot(section))
        {
            if (grid.Items.Exists(i => i.Section == section)) return false;
        }
        else
        {
            var (w, h) = InventoryCommands.IsEquipmentSection(section) ? InventoryCommands.SectionSize(section) : (grid.Width, grid.Height);
            if (held.X < 0 || held.Y < 0 || held.X + item.Width > w || held.Y + item.Height > h || item.Quantity > grid.LimitOf(item)
                || !grid.IsFree(section, held.X, held.Y, item.Width, item.Height)) return false;
        }
        (item.Section, item.X, item.Y) = (section, held.X, held.Y);
        grid.Items.Add(item);
        return true;
    }

    /// <summary>
    /// Each tick: the held item goes back when its window is gone (the loot, trade or container closed, its character gone) or its holder is gone, or
    /// down while working another's window. A downed player character's own items still move (<b>Observed</b> in the original by a player, #329),
    /// and so does stock lifted by a knocked-out (not dead) customer while the trade stays open with them (<c>TradeSystem.OpenStock</c>). An item
    /// from <see cref="ItemOwner.Nowhere"/> has no window here: the interface deletes it when the window that made it closes.
    /// </summary>
    internal void KeepHeld(World world)
    {
        var previous = _heldPlayerId;
        try
        {
            foreach (var player in world.Players.All)
            {
                _heldPlayerId = player.Id;
                KeepPlayerHeld(world);
            }
        }
        finally { _heldPlayerId = previous; }
    }

    #endregion


    PlayerId _heldPlayerId = PlayerId.Local;

    HeldCommand? _heldRequest;

    PlayerState HeldPlayer(World world) => world.Players.Find(_heldPlayerId)!.State;

    /// <summary>
    /// Validates the requested window and the displayed version before it can take part in the operation.
    /// </summary>
    bool CheckWindow(World world, ItemOwner owner, CharacterId actor, ulong revision, HeldCommand command, out object? source)
    {
        source = WindowRevisionSource(world, owner, actor, command);
        if (source is null)
        {
            command.Report(ItemOutcome.Denied);
            return false;
        }
        if (source is Production.Machine machine && (command.SiteRevision == 0
            || world.SystemOf<Production.ProductionSystem>()?.SaveWorkSite(world, machine.Site) is not { } site
            || world.BuildingRevision(site) != command.SiteRevision))
        {
            command.Report(ItemOutcome.Changed);
            return false;
        }
        ulong current = RevisionOf(world, source);
        if (revision != 0 && (current == revision || LiftRevisionMatches(world, owner, source, revision, current, command))) return true;

        command.Report(ItemOutcome.Changed);
        return false;
    }

    /// <summary>
    /// The versioned inventory or machine behind an authorized window.
    /// </summary>
    object? WindowRevisionSource(World world, ItemOwner owner, CharacterId actor, HeldCommand command) => owner.Holder switch
    {
        ItemHolder.Character when command is not GiveHeld || world.MayOrder(command, owner.Character) =>
            CharacterWindow(world, owner.Character, actor, out _, putting: command is PlaceHeld),
        ItemHolder.Stock when world.SystemOf<Trading.TradeSystem>() is { } trade && trade.HeldSessionMatches(world, _heldPlayerId, command.SessionId) =>
            trade.OpenStock(world, out _, _heldPlayerId),
        ItemHolder.Site => SiteRevisionSource(world, owner.Site, actor, command),
        _ => null
    };

    /// <summary>
    /// The site backing a move through its current container session, a reachable mod grid, or its authorized machine.
    /// </summary>
    object? SiteRevisionSource(World world, string site, CharacterId actor, HeldCommand command)
    {
        string? section = command is LiftItem lift ? lift.Item.Section : (command as PlaceHeld)?.Section;
        if (section is not null && ContainerSections.Find(world, site, section) is { } spot)
            return ContainerSections.Reached(world, spot, actor, _heldPlayerId, post: false) ? spot.Grid : null;
        if (ContainerCandidate(world, site, command.ContainerSessionId)
            && ContainerFor(world, site, actor, out var opener, command, command.ContainerSessionId) is { } container)
            return opener is not null && section is not null && SiteGridSection(site, section) ? container.Contents : null;
        if (GroundBags.IsKey(site) || world.Machines.Find(site) is not { Closed: false } machine
            || world.SystemOf<Production.ProductionSystem>() is not { } production || production.SaveWorkSite(world, site) is not { } building
            || !MayMoveMachine(world, production, building, actor, command)) return null;

        return machine;
    }

    /// <summary>
    /// Machine operations retain their site and faction rights, including the withdrawal right for shared sources.
    /// </summary>
    bool MayMoveMachine(World world, Production.ProductionSystem production, Construction.BuildSite site, CharacterId actor, HeldCommand command)
    {
        if (command.AccessRevision != 0)
        {
            var right = command is LiftItem ? SiteRight.Withdraw | SiteRight.View : SiteRight.Deposit;
            return production.SharedTransfer(world, command, site, actor, right);
        }
        return production.MayAccessMachine(world, _heldPlayerId, site.Id) && (site.Owner < 0
            || Production.ProductionSystem.PublicTownWork(world, site)
            || world.Players.Find(_heldPlayerId) is { } player && player.HasPermission(site.Owner, FactionPermission.ManageAssets)
            && command.FactionGrantRevision != 0 && player.MembershipRevision(site.Owner) == command.FactionGrantRevision);
    }

    /// <summary>
    /// Reads the same revision domain as the published window, including all sections of a machine.
    /// </summary>
    static ulong RevisionOf(World world, object source) =>
        source is Inventory grid ? world.InventoryRevision(grid) : world.MachineRevision((Production.Machine)source);

    /// <summary>
    /// A drop sent before the lift was published can name its preceding revision only for the identical source and opening.
    /// </summary>
    bool LiftRevisionMatches(World world, ItemOwner owner, object source, ulong before, ulong current, HeldCommand command)
    {
        var state = HeldPlayer(world);
        if (command is not PlaceHeld || state.Held is not { } held || held.From != owner || held.Actor != command.HolderActor
            || held.LiftRevisions is not { } lift || !ReferenceEquals(lift.Source, source) || lift.Before != before || lift.After != current)
            return false;
        if (held.LootOpener is not null && command.SessionId != held.SessionId) return false;
        if (held.SourceContainerSession is { } session && command.ContainerSessionId != session.Id) return false;
        if (owner.Holder == ItemHolder.Site && held.SourceMachine is null && command.ContainerSessionId != held.ContainerSessionId) return false;

        var opening = state.OpenContainer == owner.Site ? state.MachineWindow : null;
        return held.SourceMachine is null || ReferenceEquals(held.SourceMachineSession, opening);
    }

    /// <summary>
    /// Revalidates the source captured when the authority lifted or swapped out the item.
    /// </summary>
    bool HeldSourceValid(World world, HeldItem held)
    {
        if (held.From.Holder == ItemHolder.Nowhere) return true;
        if (held.SourceControl is { } sourceControl && !world.Players.Validate(sourceControl)) return false;
        if (held.From.Holder == ItemHolder.Stock)
            return held.ControlGrant is null ? world.SystemOf<Trading.TradeSystem>()?.OpenStock(world, out _, _heldPlayerId) is not null
                : world.SystemOf<Trading.TradeSystem>()?.HeldSessionMatches(world, _heldPlayerId, held.SessionId) == true;
        if (held.From.Holder == ItemHolder.Character) return CharacterSourceValid(world, held);
        if (held.SourceContainer is not null) return ContainerSourceValid(world, held);
        if (held.SourceMachine is null)
            return ContainerSections.Find(world, held.From.Site, held.Section) is { } spot && ReferenceEquals(spot.Grid, held.Grid)
                && ContainerSections.Reached(world, spot, held.Actor, _heldPlayerId, post: false);

        return MachineSourceValid(world, held);
    }

    /// <summary>
    /// The original container must still be open and reachable through the opening captured on the cursor.
    /// </summary>
    bool ContainerSourceValid(World world, HeldItem held)
    {
        var state = HeldPlayer(world);
        if (state.OpenContainer != held.From.Site || !SameSourceSite(world, held)) return false;
        if (held.SourceContainerSession is { } session)
            return ReferenceEquals(session, state.ContainerAccess) && session.Valid(world) && session.InRange(world);

        return held.ControlGrant is null;
    }

    /// <summary>
    /// The original machine instance, work site and source rights must still authorize the withdrawal.
    /// </summary>
    bool MachineSourceValid(World world, HeldItem held)
    {
        if (held.SourceMachine is not { Closed: false } machine || !SameSourceSite(world, held)
            || world.SystemOf<Production.ProductionSystem>() is not { } production
            || production.SaveWorkSite(world, machine.Site) is not { } site) return false;
        var player = HeldPlayer(world);
        if (held.SourceMachineSession is { } session && (player.OpenContainer != machine.Site || !ReferenceEquals(session, player.MachineWindow)
            || !WindowCurrent(world, player))) return false;
        if (held.ControlGrant is not null && (world.BuildingRevision(site) != held.SourceSiteRevision || site.Owner != held.SourceFaction
            || world.Players.Find(_heldPlayerId)?.MembershipRevision(site.Owner) != held.SourceMembershipRevision)) return false;
        if (held.SourceAccessRevision != 0)
            return world.Parties.Assets.Find(_heldPlayerId, site.Id)?.Revision == held.SourceAccessRevision
                && production.SharedSourceValid(world, site.Id, held.Actor);

        return production.MayAccessMachine(world, _heldPlayerId, site.Id)
            && production.Reach(world, held.Actor, machine.Site, fromSite: true, out _) is not null;
    }

    /// <summary>
    /// A swapped item keeps its authoritative source grant, even when the next command names only the destination and the cursor's actor.
    /// </summary>
    bool CharacterSourceValid(World world, HeldItem held)
    {
        var table = world.Characters;
        var who = held.From.Character;
        if (!table.TryResolveNext(who, out int slot) || table.Cold(slot)?.Inventory is not { } root || !ReferenceEquals(root, held.Grid)) return false;

        if (held.ControlGrant is null) return CharacterWindow(world, who, held.Actor, out _) is not null;

        if (held.LootOpener is { } opener) return LootOpener(world, held.SessionId, held.Actor, who) == opener;

        return held.SourceControl?.Player == _heldPlayerId && world.Players.CanControl(_heldPlayerId, who);
    }

    void HeldInputCore(World world, HeldCommand command)
    {
        HeldPlayer(world).HeldSerial = command.Serial;
        switch (command)
        {
            case LiftItem lift: Lift(world, lift); break;
            case PlaceHeld place: Place(world, place); break;
            case GiveHeld give: Give(world, give); break;
            case DropHeld: DropHeldItem(world); break;
            case ReturnHeld:
                if (HeldPlayer(world).Held is not { } held) break;
                int units = held.Item.Quantity;
                ReturnHeldItem(world);
                command.Report(ItemOutcome.Moved, units);
                break;
            case RotateHeld: Rotate(world); break;
            case DebugHoldItem hold when command.Issuer is null: HoldMade(world, hold); break;
            case DebugDestroyHeld when command.Issuer is null:
                if (HeldPlayer(world).Held is { From.Holder: ItemHolder.Stock } stock && Trading.LoadedBagTrade.ContainsGoods(stock.Item))
                    ReturnHeldItem(world);
                else HeldPlayer(world).Held = null;
                break;
        }
    }

    HeldItem NewHeld(World world, ItemInstance item, ItemOwner from, Inventory? grid, string section, int x, int y,
            CharacterId actor, CharacterControl? control, ulong session, ulong containerSession, Locks.Fixture? container, Production.Machine? machine)
    {
        var player = HeldPlayer(world);
        var site = machine is not null ? world.SystemOf<Production.ProductionSystem>()?.SaveWorkSite(world, from.Site) : null;
        CharacterId? opener = null;
        if (from.Holder == ItemHolder.Character && from.Character != actor && _heldRequest is { Issuer: not null } request
            && (request is LiftItem || !world.MayOrder(request, from.Character)))
            opener = LootOpener(world, session, actor, from.Character);
        var merchant = from.Holder == ItemHolder.Stock ? world.SystemOf<Trading.TradeSystem>()!.Merchant(world, _heldPlayerId) : null;
        if (from.Holder == ItemHolder.Stock && (merchant?.Shop is null || !ReferenceEquals(merchant.Shop.Window, grid)))
            throw new InvalidOperationException("The lifted shop item must belong to the current merchant.");

        return new HeldItem
        {
            Item = item,
            From = from,
            Grid = grid,
            SourceShop = merchant?.Shop,
            SourceMerchant = merchant?.Id ?? -1,
            Section = section,
            X = x,
            Y = y,
            Rotated = item.Rotated,
            Actor = actor,
            ControlGrant = control,
            SourceControl = from.Holder == ItemHolder.Character ? world.Players.ControlOf(from.Character) : null,
            LootOpener = opener,
            SourceContainer = container,
            SourceContainerSession = container is not null && player.ContainerAccess is { } access && access.Fixture.Id == from.Site ? access : null,
            SourceMachine = machine,
            SourceMachineSession = machine is not null && player.OpenContainer == from.Site ? player.MachineWindow : null,
            Origin = world.Characters.TryResolveNext(actor, out int slot) ? world.Characters.Next[slot].Position : default,
            SourceSiteRevision = site is null ? 0 : world.BuildingRevision(site),
            SourceFaction = site?.Owner ?? -1,
            SourceAccessRevision = site is null ? 0 : _heldRequest?.AccessRevision ?? 0,
            SourceMembershipRevision = site is null ? 0 : world.Players.Find(_heldPlayerId)?.MembershipRevision(site.Owner) ?? 0,
            SessionId = session,
            ContainerSessionId = containerSession
        };
    }

    public void ReturnAllHeldItems(World world)
    {
        foreach (var player in world.Players.All) ReturnHeldItem(world, player.Id);
    }

    void KeepPlayerHeld(World world)
    {
        if (HeldPlayer(world).Held is not { } held || held.From.Holder == ItemHolder.Nowhere) return;
        if (held.ControlGrant is { } grant && !world.Players.Validate(grant)) { ReturnHeldItem(world); return; }
        var table = world.Characters;
        bool own = held.From == ItemOwner.Of(held.Actor);
        bool stock = held.From.Holder == ItemHolder.Stock;
        bool keep = HeldSourceValid(world, held) && table.TryResolveNext(held.Actor, out int a) && table.Cold(a) is { } actor && (own
                || actor.Medical is not { Incapacitated: true } || (stock && actor.Medical is not { Dead: true })) && held.From.Holder switch
        {
            ItemHolder.Character => true, // Already checked by HeldSourceValid.
            ItemHolder.Stock => world.SystemOf<Trading.TradeSystem>()?.OpenStock(world, out _, _heldPlayerId) is not null,
            _ => HeldPlayer(world).OpenContainer == held.From.Site || world.Machines.Find(held.From.Site) is not null
                || ContainerSections.Find(world, held.From.Site, held.Section) is not null,
        };
        if (!keep) ReturnHeldItem(world);
    }


    bool Cash(World world, ItemInstance item, int units, int faction)
    {
        if (faction < 0) return false;
        long cats = (long)(data?.Items.Info(item.Record)?.Value ?? 0) * units;
        if (cats < 0 || !world.Factions.GetOrCreate(faction).TryCredit(cats)) return false;
        world.Post(_heldPlayerId, $"{cats} cats added.");
        return true;
    }


    internal void ReturnHeldItem(World world, PlayerId player)
    {
        if (world.Players.Find(player) is null) return;
        var previous = _heldPlayerId;
        _heldPlayerId = player;
        try { ReturnHeldItem(world); }
        finally { _heldPlayerId = previous; }
    }


    static void ReturnToMachine(World world, HeldItem held, ItemInstance item)
    {
        if (world.SystemOf<Production.ProductionSystem>()?.SaveWorkSite(world, held.From.Site) is not { } site || world.BuildingRevision(site) != held.SourceSiteRevision)
        {
            Ground(world, item, held.Origin, 0);
            return;
        }
        if (held.SourceMachine is { } machine)
        {
            int input = InputIndex(held.Section);
            bool restored = true;
            if (held.Section == "out" && machine.Craft is { } craft)
                craft.Done.Insert(Math.Clamp(held.X, 0, craft.Done.Count), item);
            else if (held.Section == "out" && machine.Output is { } output && output.Recipe.Item == item.Record
                && output.Count <= int.MaxValue - item.Quantity) output.Count += item.Quantity;
            else if (input >= 0 && input < machine.Inputs.Length && machine.Inputs[input].Item == item.Record && !machine.Inputs[input].Idle
                && machine.Inputs[input].Count <= (long)machine.Inputs[input].Recipe.Capacity - item.Quantity)
                machine.Inputs[input].Count += item.Quantity;
            else if (input >= 0 && input < machine.Inputs.Length && machine.Craft is not null)
                machine.Inputs[input].AddStray(item.Record, item.Quantity);
            else restored = false;
            world.Machines.Touch();
            if (restored) return;
        }
        if (DropSpot(world, held) is var (spot, slot)) Ground(world, item, spot, slot);
        else Ground(world, item, held.Origin, 0);
    }
}
