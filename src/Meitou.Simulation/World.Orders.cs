using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Meitou.Simulation;

/// <summary>
/// The world's orders: whether an order could start, giving one (<see cref="GiveOrder(CharacterId, TaskType, OrderOptions)"/>), and the system that
/// owns its row.
/// </summary>
public sealed partial class World
{
    /// <summary>
    /// Whether the order <paramref name="order"/> could start for <paramref name="actor"/> now, and the text its failure shows:
    /// <see cref="PlayerOrders.CanRun"/> (the row's repertoire, its owner's check, the <c>!158</c> threat rule), the same read the queue
    /// starts and barks through. A pure read, asked between ticks; false without a reason when the actor or the order's target or site
    /// is gone or no longer fits the verb (the order would leave the queue). Not a menu filter: the original offers most verbs whatever
    /// this says and lets the order fail with its text (docs/simulation.md "Order queue").
    /// </summary>
    public (bool Can, string? Why) CanOrder(OrderEntry order, CharacterId actor)
    {
        if (Characters.Phase != TablePhase.Outside || !Characters.TryResolveNext(actor, out int slot) || Characters.Cold(slot) is null)
            return (false, null);

        var check = PlayerOrders.CanRun(this, slot, order);
        return (check.CanRun, check.Why);
    }

    /// <summary>
    /// <see cref="CanOrder(OrderEntry, CharacterId)"/> for an order row given by its parts (a target character, a site or fixture id,
    /// a point) as the menu's verbs give them; false without a reason for a row no system owns as an order. The variants an owner tells apart by its
    /// detail (loot against open inventory, a lock order in place or on a walk) are read as their common case.
    /// </summary>
    public (bool Can, string? Why) CanOrder(TaskType row, CharacterId actor, CharacterId target = default, string? site = null, Vector3 point = default)
    {
        var entry = CreateOrder(actor, row, new OrderOptions { Target = target, Site = site, Point = point });
        return entry is null ? (false, null) : CanOrder(entry, actor);
    }

    /// <summary>
    /// Gives <paramref name="actor"/> (a player character or an NPC) the order <paramref name="row"/> with its parts as the row's <c>CanOrder</c>
    /// takes them (no <paramref name="target"/>: none), through the one order queue the player's orders use (<see cref="PlayerOrders.Give"/>): without
    /// <paramref name="queued"/> it replaces the queue. A move (<see cref="TaskType.MoveCusOrdered"/>) is the player's move command for the one
    /// character (<see cref="MovementSystem.GiveMove(World, int, Vector3, bool)"/>); any other row gets the detail a saved order of that row is loaded
    /// with and its owner's readying (<see cref="IOrderOwner.LoadDetail"/>, <see cref="IOrderOwner.Restored"/>). Serial phases only (between ticks, or
    /// a system's serial step). Returns the check of the order's start when it is alone in the queue and the character takes orders now, else
    /// <see cref="OrderCheck.Run"/> (it waits queued); <see cref="OrderCheck.Gone"/> for an actor not in the world or a row no system owns as an
    /// order (nothing is queued then).
    /// </summary>
    public OrderCheck GiveOrder(CharacterId actor, TaskType row, CharacterId? target = null, string? site = null, Vector3 point = default,
        bool queued = false) =>
        GiveOrder(actor, row, new OrderOptions { Target = target, Site = site, Point = point, Queued = queued });

    /// <summary>
    /// <see cref="GiveOrder(CharacterId, TaskType, CharacterId?, string?, Vector3, bool)"/> with the order's parts and options in
    /// <paramref name="options"/>: its <see cref="OrderOptions.Reach"/> goes with the order (<see cref="OrderEntry.Reach"/>). Throws for a reach
    /// that is not a finite number of 0 or more.
    /// </summary>
    public OrderCheck GiveOrder(CharacterId actor, TaskType row, OrderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Reach is { } reach && !(float.IsFinite(reach) && reach >= 0))
            throw new ArgumentOutOfRangeException(nameof(options), "An order's reach must be a finite number of 0 or more.");
        if (Characters.Phase == TablePhase.Parallel) throw new InvalidOperationException("Orders are given in the serial phases only.");
        if (Characters.Phase != TablePhase.Outside) return Give(actor, row, options);

        // Between ticks the order's start writes the state the next tick computes from, as the paused step's commands do.
        Characters.BeginTick();
        Characters.Phase = TablePhase.Inputs;
        try
        {
            return Give(actor, row, options);
        }
        finally
        {
            Characters.Phase = TablePhase.Outside;
            Characters.EndTick();
        }
    }

    /// <summary>
    /// Gives <paramref name="actor"/> (a player character or an NPC) an asynchronous pick-up order for the ground item
    /// <paramref name="groundItemId"/>, using native reach, ownership and theft rules. Another faction's item without <paramref name="alt"/>
    /// walks to it without taking it. Serial phases only.
    /// </summary>
    public OrderCheck PickUpGroundItem(CharacterId actor, int groundItemId, bool alt = false, bool queued = false) =>
        GiveOrder(actor, TaskType.Pickup, new OrderOptions { GroundItemId = groundItemId, Alt = alt, Queued = queued });

    /// <summary>
    /// Sets a stance toggle (<see cref="CharacterOrders"/>) on <paramref name="actor"/> (player character or NPC), synchronizing
    /// <see cref="CharacterCold.HoldPoint"/>, <see cref="Bodies.MedicalState.StayingLow"/> and AI replanning. Serial phases only.
    /// </summary>
    public bool SetCharacterOrder(CharacterId actor, CharacterOrders order, bool on) => RunSerialOrder(() =>
        Characters.TryResolveNext(actor, out int slot) && Characters.Cold(slot) is { } cold && Orders.SetOrder(Characters, slot, cold, order, on));

    /// <summary>
    /// Sets the run-speed mode (<see cref="SpeedMode"/>) of <paramref name="actor"/> (player character or NPC), synchronizing an active walk in
    /// the previous mode and standing a non-crippled character that is staying low. Serial phases only.
    /// </summary>
    public bool SetRunSpeed(CharacterId actor, byte mode) => RunSerialOrder(() =>
    {
        if (!Characters.TryResolveNext(actor, out int slot) || Characters.Cold(slot) is not { } cold) return false;
        int group = -1;
        return Orders.SetSpeed(this, Characters, slot, cold, mode, ref group);
    });

    /// <summary>
    /// Sets the AI manoeuvre mode (<see cref="ManoeuvreMode"/>) of <paramref name="actor"/> (player character or NPC) and updates
    /// <see cref="CharacterCold.CentreOfMovement"/>. Serial phases only.
    /// </summary>
    public bool SetManoeuvre(CharacterId actor, ManoeuvreMode mode) => RunSerialOrder(() =>
        Characters.TryResolveNext(actor, out int slot) && Characters.Cold(slot) is { } cold && Orders.SetManoeuvre(Characters, slot, cold, mode));

    /// <summary>
    /// Stands up <paramref name="actor"/> (player character or NPC) when staying low by choice. Serial phases only.
    /// </summary>
    public bool StandUp(CharacterId actor) => RunSerialOrder(() =>
        Characters.TryResolveNext(actor, out int slot) && Characters.Cold(slot) is { } cold && Orders.StandUp(cold));

    /// <summary>
    /// Executes a serial order or stance mutation, opening a brief inputs phase when called between ticks.
    /// </summary>
    T RunSerialOrder<T>(Func<T> action)
    {
        if (Characters.Phase == TablePhase.Parallel) throw new InvalidOperationException("Orders are given in the serial phases only.");
                if (Characters.Phase != TablePhase.Outside) return action();

        Characters.BeginTick();
        Characters.Phase = TablePhase.Inputs;
        try
        {
            return action();
        }
        finally
        {
            Characters.Phase = TablePhase.Outside;
            Characters.EndTick();
        }
    }

    /// <summary>
    /// Creates an unbound <see cref="OrderEntry"/> for <paramref name="row"/> on <paramref name="actor"/> using the row's native
    /// <see cref="IOrderOwner"/> (<see cref="OrderOwnerOf"/>), applying <see cref="OrderOptions.BindOwner"/>,
    /// <see cref="OrderOptions.DetailKind"/>, <see cref="OrderOptions.Detail"/> and <see cref="OrderOptions.Reach"/>.
    /// Returns null when no system owns <paramref name="row"/> as an order. Call <see cref="AuthorizeOrder"/> before checking or queueing.
    /// </summary>
    public OrderEntry? CreateOrder(CharacterId actor, TaskType row, OrderOptions? options = null)
    {
        var o = options ?? new OrderOptions();
        if (o.Reach is { } reach && !(float.IsFinite(reach) && reach >= 0))
            throw new ArgumentOutOfRangeException(nameof(options), "An order's reach must be a finite number of 0 or more.");
        if (OrderOwnerOf(row, o.Site is not null) is not { } owner) return null;

        var target = o.Target ?? CharacterId.None;
        var detail = o.Detail ?? owner.LoadDetail(this, actor, row, o.DetailKind, target);
        var effectiveOwner = o.BindOwner is { } bind ? bind(owner) : owner;
        return new OrderEntry(row, effectiveOwner) { Target = target, Site = o.Site, Point = o.Point, Detail = detail, Reach = o.Reach };
    }

    /// <summary>
    /// Authorizes and readies <paramref name="entry"/> for <paramref name="actor"/>: binds <paramref name="source"/> when provided, requires
    /// <see cref="BindFacilityOrder"/> with <paramref name="grant"/> for delegated player facility orders under
    /// <see cref="PlayerRegistry.RequiresExplicitControl"/>, otherwise marks the entry trusted and invokes <see cref="IOrderOwner.Restored"/>.
    /// Returns false without trusting when <paramref name="actor"/> does not resolve or facility control authorization fails.
    /// </summary>
    public bool AuthorizeOrder(CharacterId actor, OrderEntry entry, SimCommand? source = null, PlayerSeat? issuer = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Characters.TryResolveNext(actor, out int slot) || Characters.Cold(slot) is not { } cold) return false;
        if (source is not null && Players.SeatOf(source) is { } sourceSeat && cold.IsPlayer && !sourceSeat.MayOrder(Characters, actor))
            return false;
        if (issuer is not null && cold.IsPlayer && !issuer.MayOrder(Characters, actor))
            return false;

        entry.Owner.Restored(this, entry);
        return true;
    }

    static bool RequiresFacilityGrant(TaskType row) => row is TaskType.UseBed or TaskType.PutSomeoneInBed
        or TaskType.OperateStorage or TaskType.OperateMachinery or TaskType.OperateAutomaticMachinery;

    /// <summary>
    /// <see cref="GiveOrder(CharacterId, TaskType, OrderOptions)"/> in a serial phase.
    /// </summary>
    OrderCheck Give(CharacterId actor, TaskType row, OrderOptions o)
    {
        if (!Characters.TryResolveNext(actor, out int slot) || Characters.Cold(slot) is null) return OrderCheck.Gone;
        if (row == TaskType.MoveCusOrdered && SystemOf<MovementSystem>() is { } movement)
            return movement.GiveMove(this, slot, o.Point, o.Queued);
        if (row == TaskType.Pickup && o.GroundItemId is { } groundId && SystemOf<PlayerSystem>()?.PickUps is { } pickUps)
            return pickUps.GivePickUp(this, slot, groundId, o.Alt, o.Queued, o.Reach);
        if (CreateOrder(actor, row, o) is not { } entry)
            return OrderCheck.Gone;
        if (!AuthorizeOrder(actor, entry, o.SourceCommand, o.IssuerSeat))
            return OrderCheck.Blocked("actor_control_required");

        entry.Owner.Restored(this, entry);
        return PlayerOrders.Give(this, slot, entry, o.Queued);
    }

    /// <summary>
    /// The system whose <see cref="IOrderOwner"/> checks and starts the order row (the one each owner gives its orders with), or null when none does;
    /// <paramref name="onSite"/>: the order names a site (26 Loot on a container is the pick-ups', on a character the carry system's).
    /// </summary>
    internal IOrderOwner? OrderOwnerOf(TaskType row, bool onSite = false) => row switch
    {
        TaskType.LootTarget when onSite => SystemOf<PlayerSystem>()?.PickUps,
        TaskType.MoveCusOrdered or TaskType.StayCloseToTarget or TaskType.Bodyguard => SystemOf<MovementSystem>(),
        TaskType.LiftPersonPlayerOrder or TaskType.KidnapOrder or TaskType.LootTarget or TaskType.StealthKnockout or TaskType.PutDownObject
            or TaskType.LootAnimalsJob or TaskType.FindWeapon => SystemOf<Carrying.CarrySystem>(),
        TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack or TaskType.MeleeAttack or TaskType.AttackEnemies
            => SystemOf<Combat.CombatSystem>(),
        TaskType.ShootAtTarget => Combat.ShootAt.Instance,
        TaskType.FeedCorpseIntoMachine => SystemOf<Production.ProductionSystem>()?.CorpseOrders,
        TaskType.Build or TaskType.Repair or TaskType.Dismantle or TaskType.JobBuilder => SystemOf<Construction.ConstructionSystem>(),
        TaskType.OperateMachinery or TaskType.OperateAutomaticMachinery or TaskType.OperateStorage or TaskType.UseTrainingDummy
            or TaskType.UseTurret or TaskType.Prospecting => SystemOf<Production.ProductionSystem>(),
        TaskType.FirstAidOrder or TaskType.FirstAidRobot or TaskType.SplintOrder or TaskType.Rest or TaskType.JobMedic
            or TaskType.JobRepairRobot or TaskType.SplintJob
            => SystemOf<FirstAid.FirstAidSystem>(),
        TaskType.Pickup => SystemOf<PlayerSystem>()?.PickUps,
        TaskType.UseBed or TaskType.PutSomeoneInBed => SystemOf<Locks.BedSystem>(),
        TaskType.PutInCage or TaskType.LiftPersonSnatchingAllowed or TaskType.LiftPersonSnatchingAllowedInTownOnly or TaskType.FindCageAndPutIn
            => SystemOf<Crime.ArrestSystem>(),
        TaskType.GetOutOfCageLegit => Locks.FreedPrisoner.Instance,
        TaskType.GetOutOfCageEscape => Locks.CageEscape.Instance,
        TaskType.RunAway => SystemOf<Aggro.FleeSystem>(),
        TaskType.EatTargetAlive => SystemOf<Kidnap.CaptiveSystem>()?.OrderOwner,
        TaskType.GetUp or TaskType.Aoeu or TaskType.StumbleTaskForced or TaskType.GetOutOfBed => SystemOf<Combat.CombatSystem>()?.BodyOrders,
        TaskType.PlayerTalkTo or TaskType.SeekAndTalkAndSendSignal or TaskType.FollowWhileTalking or TaskType.TownStalker
            => SystemOf<Dialogue.DialogueSystem>()?.TalkOrders,
        TaskType.GoHomebuilding or TaskType.Patrol or TaskType.MoveOnFreeWillFast or TaskType.RunAwayForced or TaskType.DefeatSquad
            or TaskType.DefeatSquadLimitChaseRange => SystemOf<Ai.AiSystem>()?.NpcOrders,
        _ => Locks.LockSystem.OwnsRow(row) ? SystemOf<Locks.LockSystem>() : null,
    };

    /// <summary>
    /// An order's task is about to start on the NPC in <paramref name="slot"/> (serial): every system holding it on an engine duty lets it go
    /// (<see cref="IDutyRelease.ReleaseForOrder"/>), in system order.
    /// </summary>
    internal void ReleaseDuties(int slot)
    {
        foreach (var system in _systems)
        {
            if (system is IDutyRelease holder) holder.ReleaseForOrder(this, slot);
        }
    }
}