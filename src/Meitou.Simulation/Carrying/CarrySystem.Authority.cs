using Meitou.Simulation.Ai;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Carrying;

public sealed partial class CarrySystem
{
    readonly Dictionary<CharacterId, (SimCommand Command, CharacterId Target, CharacterTask Task)> _issuedTasks = [];
    readonly Dictionary<PlayerId, CharacterControl> _lootGrants = [];

    void Remember(World world, int slot, SimCommand command)
    {
        if (command.Issuer is null) return;
        var table = world.Characters;
        _issuedTasks[table.IdOf(slot)] = (command, table.Cold(slot)!.CarryTarget, (CharacterTask)table.Next[slot].Task);
        if (command is OpenLootOrder && world.Players.ControlOf(table.IdOf(slot)) is { } grant)
            _lootGrants[command.Issuer.Value] = grant;
    }

    void RememberJob(World world, int slot)
    {
        if (!world.Players.RequiresExplicitControl || world.Players.ControlOf(world.Characters.IdOf(slot)) is not { } grant) return;
        Remember(world, slot, new RescueJobCommand([world.Characters.IdOf(slot)])
        { Tick = world.Tick, Issuer = grant.Player, ControlGrants = [grant] });
    }

    void ValidateTasks(World world)
    {
        foreach (var (actor, issued) in _issuedTasks.ToArray())
        {
            if (!world.Characters.TryResolveNext(actor, out int slot)) { _issuedTasks.Remove(actor); continue; }
            var cold = world.Characters.Cold(slot)!;
            if ((CharacterTask)world.Characters.Next[slot].Task != issued.Task || cold.CarryTarget != issued.Target)
            { _issuedTasks.Remove(actor); continue; }
            if (world.MayOrder(issued.Command, actor)) continue;
            // End the instruction, preserving any body already attached to the carrier.
            End(world, slot);
            _issuedTasks.Remove(actor);
        }
    }

    PlayerState? OpeningPlayer(World world, int slot)
    {
        var actor = world.Characters.IdOf(slot);
        var player = world.PlayerOf(actor);
        if (player is null || player.LootWalker != actor || player.OpeningLoot != world.Characters.Cold(slot)!.CarryTarget) return null;
        if (world.Players.RequiresExplicitControl && (world.Players.ControlOf(actor) is not { } current
            || !_lootGrants.TryGetValue(current.Player, out var original) || original != current || !world.Players.Validate(original))) return null;
        return player;
    }

    /// <summary>
    /// Checks the loot session and partner's authority before resolving a right click's source stack.
    /// </summary>
    bool ValidTransfer(World world, LootTransferCommand command, int target, CharacterCold partner, InventoryItemToken token,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ItemInstance? item)
    {
        var table = world.Characters;
        var partnerId = partner.Id;
        if (command.Issuer is { } issuer && (!LiveLootPartner(world, issuer, partner) || !world.MayOrder(command, partnerId)
            || command.Actor != partnerId || command.Target != table.IdOf(target)
            || world.CommandPlayer(command) is not { } player || player.LootSessionId != command.SessionId || command.SessionId <= 0))
        {
            item = null;
            command.Report(ItemOutcome.Denied);
            return false;
        }

        var source = command is TakeLootItem ? table.Cold(target)!.Inventory! : partner.Inventory!;
        var destination = command is TakeLootItem ? partner.Inventory! : table.Cold(target)!.Inventory!;
        ulong sourceRevision = command.Issuer is null ? 0 : command.InventoryRevision;
        ulong destinationRevision = command.Issuer is null ? 0 : command.DestinationRevision;
        return world.ResolveClick(command, source, sourceRevision, token, destination, destinationRevision, out _, out item);
    }

    public bool ValidateHeldSession(World world, PlayerId player, long session, CharacterId actor, CharacterId body) =>
        world.Players.Find(player)?.State.LootSessionId == session && session > 0
        && OpenLoot(world, player) is { } pair && pair.Looter == actor && pair.Body == body;

    /// <summary>
    /// The opener whose reach and theft rules govern the displayed partner's drag, while the original window is valid.
    /// </summary>
    internal CharacterId? HeldLootOpener(World world, PlayerId player, long session, CharacterId actor, CharacterId body)
    {
        if (session <= 0 || world.Players.Find(player)?.State.LootSessionId != session || OpenLootPair(world, player) is not var (looter, target)
            || world.Characters.IdOf(target) != body || actor.IsNone || LootPartner(world, actor, looter, target) is not { } partner
            || !LiveLootPartner(world, player, partner)) return null;

        var opener = world.Characters.IdOf(looter);
        return actor == opener || CanBeLooted(world.Characters.Cold(target)!) ? opener : null;
    }

    /// <summary>
    /// The selected partner must still be able to handle items and belong to the player who opened the loot window.
    /// </summary>
    static bool LiveLootPartner(World world, PlayerId player, CharacterCold partner) =>
        partner.Medical is { Dead: false, Incapacitated: false } && partner.CarriedBy.IsNone && world.Players.CanControl(player, partner.Id);

    /// <summary>
    /// A standing player character is lifted only by its controller; unconscious bodies, open cages and friendly NPCs keep the lift rules.
    /// </summary>
    static bool CanLiftFor(World world, int carrier, int body)
    {
        var table = world.Characters;
        var target = table.Cold(body)!;
        var actor = table.Cold(carrier)!;
        if (CanBeLifted(target) || actor.Snatching && Snatchable(target) || CanLiftFromCage(world, target, actor.Faction)) return true;
        if (!actor.IsPlayer) return false;
        if (AwakeFriend(world, carrier, body)) return true;

        return AwakeMate(target) && (!world.Players.RequiresExplicitControl || world.Players.ControlOf(table.IdOf(carrier)) is { } grant
            && world.Players.CanControl(grant.Player, table.IdOf(body)));
    }

    static bool OpenableFor(World world, int actor, int target)
    {
        var table = world.Characters;
        var body = table.Cold(target)!;
        if (CanBeLooted(body)) return true;
        if (body.Inventory is null) return false;
        if (!world.Players.RequiresExplicitControl) return Openable(table, target);
        return world.Players.ControlOf(table.IdOf(actor)) is { } grant && world.Players.CanControl(grant.Player, table.IdOf(target))
            || body.CarriedBy.IsNone && (body.IsImprisoned || Asleep(table, target));
    }

    internal void CancelInstruction(World world, int slot) => End(world, slot);

    public void ClosePlayerSession(World world, PlayerId player)
    {
        if (world.Players.Find(player)?.State is { } state)
        {
            state.OpenLoot = state.OpeningLoot = CharacterId.None;
            state.LootOpener = state.LootWalker = CharacterId.None;
            state.LootSessionId++;
        }
        _lootGrants.Remove(player);
        _seenLoot.Remove(player);
        foreach (var (actor, issued) in _issuedTasks.ToArray())
        {
            if (issued.Command.Issuer != player) continue;
            if (world.Characters.TryResolveNext(actor, out int slot) && world.Characters.Cold(slot)!.CarryTarget == issued.Target
                && (CharacterTask)world.Characters.Next[slot].Task == issued.Task) End(world, slot);
            _issuedTasks.Remove(actor);
        }
    }

    static void PostActor(World world, int slot, string message)
    {
        if (world.Players.ControlOf(world.Characters.IdOf(slot)) is { } grant) world.Post(grant.Player, message);
        else if (!world.Players.RequiresExplicitControl) world.Post(message);
    }

    void Cash(World world, ItemInstance item, int units, int actor)
    {
        long cats = (long)(Data?.Items.Info(item.Record)?.Value ?? 0) * units;
        world.Factions.GetOrCreate(world.Characters.Cold(actor)!.Faction).Money += cats;
        PostActor(world, actor, $"{cats} cats added.");
    }
}
