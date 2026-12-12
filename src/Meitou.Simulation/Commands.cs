using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;

namespace Meitou.Simulation;

/// <summary>
/// Something the player (or a test) tells the world, applied at the start of simulation tick <see cref="Tick"/>
/// (docs/simulation.md, "Threading": inputs are step 1 of a tick). Commands never touch the world directly, so the same commands
/// at the same ticks give the same world.
/// </summary>
public abstract record SimCommand
{
    /// <summary>
    /// The simulation tick the command applies at; a command for a tick already run applies at the next one.
    /// </summary>
    public required long Tick { get; init; }
    /// <summary>
    /// Assigned by trusted host dispatch, never taken from a client's serialized payload. Null denotes a local/internal command.
    /// </summary>
    public PlayerId? Issuer { get; internal init; }

    /// <summary>
    /// Set by the host for native player interface input or authenticated client dispatch.
    /// World-internal commands and deferred AI actions keep their default provenance.
    /// </summary>
    internal bool ManualInput { get; init; }

    /// <summary>
    /// Command copies made while resolving a displayed token share the result of this serial dispatch.
    /// </summary>
    internal ItemOperation? Operation { get; set; }

    /// <summary>
    /// Records the committed quantity or the refusal reason.
    /// </summary>
    internal void Report(ItemOutcome outcome, int units = 0) => Operation?.Report(outcome, units);

    internal IReadOnlyList<CharacterControl> ControlGrants { get; init; } = [];

    internal ulong FactionGrantRevision { get; init; }

    /// <summary>
    /// The displayed party grant for a delegated site operation. Zero uses only ordinary authority.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ulong AccessRevision { get; init; }

    /// <summary>
    /// Additional validated memberships for a single command with actors from different factions.
    /// </summary>
    internal IReadOnlyList<ActorMembership> ActorMemberships { get; init; } = [];
}

/// <summary>
/// The expected membership revision for the actors of one faction in a mixed-faction command.
/// </summary>
public readonly record struct ActorMembership(int Faction, ulong Revision);

/// <summary>
/// An opaque, bounded player input for an installed code mod. The authority verifies the
/// acting character's grant and supplies <see cref="SimCommand.Issuer"/>. The receiving mod
/// owns action decoding and must validate world, target and action-specific permissions.
/// </summary>
public sealed record ModClientInput(string ModId, string Action, CharacterId Actor, string Payload) : SimCommand
{
    public const int MaximumPayloadBytes = 1024;

    public bool IsValid() => Identifier(ModId) && Identifier(Action) && !Actor.IsNone
        && Payload is not null && Payload.Length <= MaximumPayloadBytes
        && System.Text.Encoding.UTF8.GetByteCount(Payload) <= MaximumPayloadBytes;

    /// <summary>Checks that the actor still belongs to the stamped player, or the local player in standalone games.</summary>
    public bool IsAuthorized(World world)
    {
        if (!IsValid()) return false;
        if (Issuer is not null) return world.MayOrder(this, Actor);
        if (world.Players.RequiresExplicitControl) return world.Players.CanControl(PlayerId.Local, Actor);
        return world.Characters.TryResolveNext(Actor, out int slot) && world.Characters.Cold(slot) is { IsPlayer: true, DiedTick: < 0 } body
            && body.Faction == world.Player.Faction && body.Medical?.Dead != true;
    }

    static bool Identifier(string? value) => value is { Length: > 0 and <= 48 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>Copies the authority's tick, issuer and actor grant onto a decoded mod command.</summary>
    public T Bind<T>(T command) where T : SimCommand =>
        (T)((SimCommand)command with { Tick = Tick, Issuer = Issuer, ControlGrants = ControlGrants });
}

/// <summary>
/// Move order: the characters walk to <see cref="Target"/> (world units; the height is taken from the ground).
/// </summary>
public sealed record MoveOrder(IReadOnlyList<CharacterId> Characters, Vector3 Target) : OrderCommand
{
    /// <summary>
    /// Points of their own for some of the characters (a formation): each listed character walks to its point and draws no scatter; the others
    /// scatter around <see cref="Target"/> as without it. One order keeps them in one speed group. <b>Engine</b>, not in the original.
    /// </summary>
    public IReadOnlyDictionary<CharacterId, Vector3>? Points { get; init; }

    /// <summary>
    /// The yaw (radians, <c>atan2(x, z)</c>) some of the characters turn to when their walk reaches its point (a formation's front); the others
    /// keep the way they walked. Not saved. <b>Engine</b>, not in the original.
    /// </summary>
    public IReadOnlyDictionary<CharacterId, float>? Facings { get; init; }
}

/// <summary>
/// The context menu's Follow (order 31, <c>Task_Follow</c>; docs/game/ui-input.md "Context menu verbs"): the characters (the selection when empty)
/// keep a formation place behind <see cref="Target"/> until another order replaces it or the target is gone
/// (<see cref="CharacterCold.FollowOrder"/>). <b>Engine</b>: the squad follower's slot rule, not saved.
/// </summary>
public sealed record FollowOrder(IReadOnlyList<CharacterId> Characters, CharacterId Target) : OrderCommand
{
    /// <summary>
    /// Bodyguard (order 45) rather than Follow (31): both plan a fight on an attacker of the target while it is threatened within 40 (state 16), a
    /// bodyguard also while it is itself (state 39; <see cref="CharacterCold.Guarding"/>, <see cref="Ai.FollowDefence"/>, docs/game/ai-tasks.md
    /// "Precedence"); the Bodyguard job's follow is the same row. The game's verb always gives the job, so only tools give this order.
    /// </summary>
    public bool Guard { get; init; }
}

/// <summary>
/// A mod's formation for a squad's followers (<see cref="Factions.Squad.ModFormationSlots"/>): each listed member keeps station at its slot instead
/// of the faction formation's, in the slot frame of <see cref="Movement.Formation.Layout"/> (X behind the head, Y across; world units); the head
/// and members not listed keep the faction formation's. Null or empty slots give the squad back the faction formation. Not saved: a mod sends it
/// again after a load. <b>Engine</b>, not in the original.
/// </summary>
public sealed record SquadFormationSlots(int Squad, IReadOnlyDictionary<CharacterId, Vector2>? Slots) : SimCommand;

/// <summary>
/// Sandbox only: fixes a character's speed mode (null: leave) and/or its walking speed in units per second (null: leave; 0: the speed chain's again).
/// The animation sandbox sends it, the game never does.
/// </summary>
public sealed record SandboxMovement(CharacterId Character, byte? Mode, float? Speed) : SimCommand;

/// <summary>
/// Commands waiting for their tick. Any thread may <see cref="Enqueue"/> (the UI runs on the host's thread); the simulation takes
/// the due ones with <see cref="TakeDue"/> in a fixed order: by tick, then in the order they were queued.
/// </summary>
public sealed class CommandQueue
{
    /// <summary>
    /// Guards <see cref="_pending"/> and <see cref="_sequence"/>.
    /// </summary>
    readonly Lock _gate = new();
    /// <summary>
    /// The commands waiting, each with its place in the queue.
    /// </summary>
    readonly List<(SimCommand Command, long Sequence)> _pending = [];
    /// <summary>
    /// The place the next command gets.
    /// </summary>
    long _sequence;

    /// <summary>
    /// The number of commands waiting.
    /// </summary>
    public int Count
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>
    /// Queues a command for its tick (any thread).
    /// </summary>
    public void Enqueue(SimCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Issuer is not null && !PlayerCommandRouting.Supports(command))
            throw new NotSupportedException($"Attributed {command.GetType().Name} has not been migrated to player-scoped execution.");
        lock (_gate) _pending.Add((command, _sequence++));
    }

    /// <summary>
    /// Removes and returns the commands whose tick is at or before <paramref name="tick"/>, oldest tick first, then queue order.
    /// </summary>
    public IReadOnlyList<SimCommand> TakeDue(long tick, Func<SimCommand, bool>? include = null)
    {
        List<(SimCommand Command, long Sequence)>? due = null;
        lock (_gate)
        {
            if (_pending.Count == 0) return [];
            int kept = 0;
            for (int k = 0; k < _pending.Count; k++)
            {
                var p = _pending[k];
                if (p.Command.Tick <= tick && (include is null || include(p.Command))) (due ??= []).Add(p);
                else _pending[kept++] = p;
            }

            if (due is null) return [];
            _pending.RemoveRange(kept, _pending.Count - kept);
        }

        due.Sort(static (a, b) => a.Command.Tick != b.Command.Tick ? a.Command.Tick.CompareTo(b.Command.Tick) : a.Sequence.CompareTo(b.Sequence));
        var commands = new SimCommand[due.Count];
        for (int k = 0; k < commands.Length; k++) commands[k] = due[k].Command;
        return commands;
    }

    /// <summary>
    /// The last of the <typeparamref name="T"/> commands due at or before <paramref name="tick"/> in <see cref="TakeDue"/>'s order (latest tick, then
    /// latest queued), left in the queue; null when none.
    /// </summary>
    public T? LastDue<T>(long tick) where T : SimCommand
    {
        // The pending list is in queue order, so a later one of the same tick replaces the one before.
        lock (_gate)
        {
            T? last = null;
            foreach (var (command, _) in _pending)
                if (command is T due && due.Tick <= tick && (last is null || due.Tick >= last.Tick)) last = due;
            return last;
        }
    }

    /// <summary>
    /// Trusted host dispatch after authentication. Gameplay systems still check permissions at execution.
    /// </summary>
    public void Enqueue(PlayerId issuer, SimCommand command)
    {
        if (issuer.IsNone) throw new ArgumentException("A player identity is required.", nameof(issuer));
        ArgumentNullException.ThrowIfNull(command);
        if (_world is null) throw new InvalidOperationException("Attributed commands require a world-owned queue.");
        var grants = new List<CharacterControl>();
        foreach (var id in PlayerCommandRouting.Characters(command))
            if (_world.Players.ControlOf(id) is { } grant && grant.Player == issuer) grants.Add(grant);
        int faction = PlayerCommandRouting.Faction(_world, command);
        ulong factionRevision = faction >= 0 ? _world.Players.Find(issuer)?.MembershipRevision(faction) ?? 0 : 0;
        var memberships = PlayerCommandRouting.ActorFactions(command, grants)
            .Select(f => new ActorMembership(f, _world.Players.Find(issuer)!.MembershipRevision(f))).ToArray();
        Enqueue(command with { Issuer = issuer, ManualInput = true, ControlGrants = grants.ToArray(),
            FactionGrantRevision = factionRevision, ActorMemberships = memberships });
    }

    internal CommandQueue(World world) => this._world = world;

    public CommandQueue() { }

    readonly World? _world;

}

/// <summary>
/// Tells the world where the player is looking (the camera focus), which zones to keep active and whose town residents to load
/// (docs/game/game-loop.md "Zones": the game activates zones around the player's characters; until there is a player, the camera).
/// </summary>
public sealed record FocusCommand(Vector3 Position) : SimCommand;

/// <summary>
/// Selects the player's own characters. No valid targets retains the selection; otherwise non-additive replaces it and additive (shift) adds to it.
/// <paramref name="Toggle"/> (shift on a single character's click, portrait or number key, <c>FUN_1407f9000</c> / <c>FUN_1407f8f60</c>): a character
/// already selected leaves the selection unless it is the only one; one not selected joins it.
/// </summary>
public sealed record SelectCommand(IReadOnlyList<CharacterId> Characters, bool Additive = false, bool Toggle = false) : SimCommand
{
    /// <summary>
    /// With no characters and not additive: empty the selection (agent-playtest control channel, <c>select --none</c>); the game's own empty selects
    /// change nothing.
    /// </summary>
    public bool Clear { get; init; }
}

/// <summary>
/// Clears order selection and shows another faction's character in the HUD panels. <see cref="CharacterId.None"/> clears inspection only.
/// </summary>
public sealed record InspectCommand(CharacterId Target) : SimCommand;

/// <summary>
/// The player's characters the pinned inventory windows show: the snapshot carries their item grids while they are not selected. Display only.
/// </summary>
public sealed record ShowInventoryCommand(IReadOnlyList<CharacterId> Targets) : SimCommand;

/// <summary>
/// The machine windows this player shows. An empty list closes both windows; the sites only request presentation and grant no stock access.
/// </summary>
public sealed record ShowMachinesCommand(IReadOnlyList<string> Sites) : SimCommand
{
    /// <summary>
    /// The interface has one inspected machine window and one pinned own-machine window.
    /// </summary>
    public const int MaximumSites = 2;
}

/// <summary>
/// The building the HUD panels show (docs/game/ui-screens.md "Selected building"): the snapshot then carries its doors' state. A null instance clears
/// it. Display only.
/// </summary>
public sealed record InspectBuildingCommand(string? Instance) : SimCommand;

/// <summary>
/// The map was closed: towns lose their recently-discovered mark (<see cref="TownKnowledge.Recent"/>).
/// </summary>
public sealed record SeenDiscoveriesCommand : SimCommand;

/// <summary>
/// Stop: the characters (the selection when the list is empty) drop their orders and stand.
/// </summary>
public sealed record StopCommand(IReadOnlyList<CharacterId> Characters) : SimCommand;

/// <summary>
/// The navmesh changed (a zone became ready, a door moved): characters on the way ask for their path again (those with a go-to in hand).
/// Paths made while a zone was still building came from the open-ground stand-in and may cross buildings.
/// With <see cref="Zones"/>, only those whose path still to walk crosses one of them, and those whose answer is on its way; null: all.
/// </summary>
public sealed record RepathCommand : SimCommand
{
    /// <summary>
    /// The zones whose crossers ask again (null: everyone on the way).
    /// </summary>
    public IReadOnlySet<ZoneCoordinate>? Zones { get; init; }
}

/// <summary>
/// An operation on a specific faction. An attributed command must name its faction explicitly.
/// </summary>
public abstract record FactionCommand : SimCommand
{
    public int Faction { get; init; } = -1;
}



/// <summary>
/// Fail closed until each command's handlers support explicit actors; this is not the network protocol allowlist.
/// </summary>
public static class PlayerCommandRouting
{
    public static IReadOnlyList<CharacterId> Characters(SimCommand command) => command switch
    {
        ModClientInput c => [c.Actor],
        MoveOrder c => c.Characters,
        FollowOrder c => c.Characters,
        StopCommand c => c.Characters,
        SelectCommand c => c.Characters,
        Combat.AttackOrder c => c.Attackers,
        Combat.ShootAtOrder c => c.Gunners,
        Trading.OpenTrade c => [c.Customer],
        Dialogue.TalkOrder c => [c.Talker],
        Dialogue.AreaArrival c => [c.Leader],
        FirstAid.TreatOrder c => c.Medics,
        FirstAid.SplintOrder c => c.Medics,
        FirstAid.RestOrder c => c.Characters,
        FirstAid.MedicJobCommand c => c.Characters,
        Editing.EditCharacter c => [c.Character],
        Editing.InPlayEditorOpened c => [c.Character],
        Carrying.PickUpOrder c => c.Carriers,
        Carrying.PutDownOrder c => c.Carriers,
        Carrying.LootOrder c => c.Looters,
        Carrying.OpenLootOrder c => c.Looters,
        Carrying.StealthKoOrder c => c.Attackers,
        Carrying.RescueJobCommand c => c.Characters,
        Carrying.LootTransferCommand c => [c.Actor],
        Carrying.CloseLoot c => [c.Actor],
        Crime.PutInCageOrder c => c.Carriers,
        Crime.PayBailOrder c => [c.Payer],
        Locks.PickLockOrder c => c.Characters,
        Locks.GetOutOrder c => c.Characters,
        Locks.DoorOrder c => c.Characters,
        Locks.DoorLockOrder c => c.Characters,
        Locks.SetFreeOrder c => c.Characters,
        Locks.GetInCageOrder c => c.Characters,
        Locks.CageClickOrder c => c.Characters,
        Locks.ForceLockOrder c => c.Characters,
        Locks.ShackleOrder c => c.Characters,
        Locks.PutShacklesOrder c => c.Characters,
        Locks.TakeOffShacklesOrder c => [c.Wearer],
        Locks.UseBedOrder c => c.Characters,
        Locks.PutInBedOrder c => c.Carriers,
        Items.HeldCommand c => [.. new[] { c is Items.LiftItem lift ? lift.Actor : c.HolderActor }.Concat(c.ControlledCharacters).Distinct()],
        Trading.OpenPlayerTrade c => [c.Actor],
        Trading.AcceptPlayerTrade c => [c.Actor],
        Locks.BuyBuilding c => [c.Buyer],
        MoveToSquadCommand c => c.SwapWith is { } other ? [c.Character, other] : [c.Character],
        DismissCommand c => [c.Character],
        Items.TransferInventoryItem c => [c.From, c.To],
        Items.PickUpItemOrder c => c.Characters,
        ShowInventoryCommand c => c.Targets,
        Items.OpenContainerOrder c => c.Characters,
        Production.PutInMachine c => [c.Character],
        Production.TakeFromMachine c => [c.Character],
        Production.RemoveJob c => [c.Character],
        Production.MoveJob c => [c.Character],
        Production.AddOrderJob c => c.Characters,
        Production.ProspectOrder c => [c.Character],
        Production.OperateOrder c => c.Characters,
        Production.UseTurretOrder c => c.Characters,
        Production.AddJob c => c.Characters,
        Production.DisposeCorpseOrder c => c.Characters,
        Construction.PlaceBuildings c => c.Builders,
        Construction.BuildOrder c => c.Characters,
        Construction.DismantleOrder c => c.Characters,
        Items.ArrangeInventory c => [c.Character],
        Items.RotateItem c => [c.Character],
        Items.QuickMoveItem c => c.Into.IsNone ? [c.Character] : [c.Character, c.Into],
        Items.ReadMapItem c => [c.Character],
        OrdersCommand c => c.Characters,
        RunSpeedCommand c => c.Characters,
        StandUpCommand c => c.Characters,
        ManoeuvreCommand c => c.Characters,
        _ => [],
    };
    /// <summary>
    /// Additional actor factions whose memberships a character-scoped command must fence.
    /// </summary>
    public static IReadOnlyList<int> ActorFactions(SimCommand command, IEnumerable<CharacterControl> grants) =>
        AdditionalActorFactions(command, grants.Select(g => g.Faction));

    /// <summary>
    /// Returns all actor factions for a mixed selection; single-faction commands use the existing primary scope.
    /// </summary>
    public static IReadOnlyList<int> AdditionalActorFactions(SimCommand command, IEnumerable<int> factions)
    {
        if (FactionScope(command).Source != CommandFactionSource.Character) return [];
        var distinct = factions.Distinct().Order().ToArray();
        return distinct.Length > 1 ? distinct : [];
    }

    public static CommandFactionScope FactionScope(SimCommand command) => command switch
    {
        PartyCommand { Asset: { } change } => new(CommandFactionSource.ConstructionRoot, Site: change.Site),
        FactionCommand c => new(CommandFactionSource.Explicit, Faction: c.Faction),
        Construction.ConstructionSiteCommand c => new(CommandFactionSource.ConstructionRoot, Site: c switch
        {
            Construction.BuildOrder q => q.Site,
            Construction.DismantleOrder q => q.Site,
            Construction.ConfirmDismantle q => q.Site,
            Construction.CancelSite q => q.Site,
            Construction.PauseSite q => q.Site,
            Construction.UpgradeSite q => q.Site,
            Construction.DowngradeSite q => q.Site,
            Construction.SetBuildingPublic q => q.Building,
            Construction.RenameSite q => q.Site,
            Construction.MoveBuilding q => q.Site,
            _ => "",
        }),
        Items.OpenContainerOrder c => new(CommandFactionSource.Container, Site: c.Fixture),
        Production.PutInMachine c => new(CommandFactionSource.WorkSite, Site: c.Site),
        Production.TakeFromMachine c => new(CommandFactionSource.WorkSite, Site: c.Site),
        Production.SiteWorkCommand c => new(CommandFactionSource.WorkSite, Site: c switch
        {
            Production.OperateOrder q => q.Site,
            Production.UseTurretOrder q => q.Site,
            Production.AddJob q => q.Site,
            Production.DisposeCorpseOrder q => q.Site,
            _ => "",
        }),
        Production.MachineControlCommand c => new(CommandFactionSource.WorkSite, Site: c switch
        {
            Production.QueueCraft q => q.Site,
            Production.CancelCraft q => q.Site,
            Production.MoveCraft q => q.Site,
            Production.RepeatCrafts q => q.Site,
            Production.SetMachinePower q => q.Site,
            Production.SetStoragePriority q => q.Site,
            Production.IncinerateFurnace q => q.Site,
            Production.ArrangeMachine q => q.Site,
            _ => "",
        }),
        Trading.OpenTrade c => new(CommandFactionSource.Character, Character: c.Customer),
        Dialogue.TalkOrder c => new(CommandFactionSource.Character, Character: c.Talker),
        Dialogue.AreaArrival c => new(CommandFactionSource.Character, Character: c.Leader),
        Items.LiftItem { From.Holder: Items.ItemHolder.Site } c => new(CommandFactionSource.WorkSite, Site: c.From.Site),
        Items.PlaceHeld { Into.Holder: Items.ItemHolder.Site } c => new(CommandFactionSource.WorkSite, Site: c.Into.Site),
        Trading.OpenPlayerTrade c => new(CommandFactionSource.Explicit, Faction: c.PaymentFaction),
        Trading.AcceptPlayerTrade c => new(CommandFactionSource.Explicit, Faction: c.PaymentFaction),
        Locks.PickLockOrder or Locks.GetOutOrder or Locks.DoorOrder or Locks.DoorLockOrder or Locks.SetFreeOrder or Locks.GetInCageOrder or Locks.CageClickOrder
            or Locks.ForceLockOrder or Locks.ShackleOrder or Locks.PutShacklesOrder or Locks.TakeOffShacklesOrder or Locks.UseBedOrder or Locks.PutInBedOrder
            or Crime.PutInCageOrder or Crime.PayBailOrder
            => new(CommandFactionSource.Character, Character: Characters(command).FirstOrDefault()),
        _ => new(CommandFactionSource.None),
    };
    internal static int Faction(World world, SimCommand command)
    {
        var scope = FactionScope(command);
        return scope.Source switch
        {
            CommandFactionSource.Explicit => scope.Faction,
            CommandFactionSource.Character when world.Characters.TryResolveNext(scope.Character, out int slot) => world.Characters.Cold(slot)!.Faction,
            CommandFactionSource.ConstructionRoot => ConstructionOwner(world, scope.Site!),
            CommandFactionSource.Container or CommandFactionSource.WorkSite => Items.GroundBags.Lying(world, scope.Site!)?.OwnedBy
                ?? world.SystemOf<Production.ProductionSystem>()?.StorageOwner(world, scope.Site!)
                ?? world.Fixtures.Find(scope.Site!)?.Owner ?? -1,
            _ => -1,
        };
    }
    /// <summary>
    /// A repair targets the specific door fixture, while an ordinary construction order targets its building or wall root.
    /// </summary>
    static int ConstructionOwner(World world, string site) => world.Fixtures.Find(site) is { Kind: Locks.FixtureKind.Door } door
        ? door.Owner
        : Construction.ConstructionSystem.Root(world.Buildings, world.Buildings.Find(site))?.Owner ?? world.Fixtures.DoorOwner(site);

    internal static bool Supports(SimCommand command) => command is
        Production.QueueResearch or Production.CancelResearch or Production.MoveResearch or MoveOrder or FollowOrder or StopCommand or SelectCommand
        or Combat.AttackOrder or Combat.ShootAtOrder or Trading.OpenTrade or Trading.BuyItem or Trading.SellItem or Trading.CloseTrade or Trading.ArrangeStock
        or Items.ArrangeInventory or Items.RotateItem or Items.QuickMoveItem or Items.ReadMapItem or Items.TransferInventoryItem or OrdersCommand or RunSpeedCommand or StandUpCommand or ManoeuvreCommand
        or Dialogue.AreaArrival or Dialogue.TalkOrder or Dialogue.DialogueChoice or Dialogue.EndConversation or Dialogue.ConfirmCharacterTrade or Dialogue.CloseCharacterTrade
        or NewSquadCommand or RenameSquadCommand or SquadShapeCommand or RemoveSquadCommand or MoveToSquadCommand or ReorderSquadCommand or ActiveSquadCommand or DismissCommand
        or Ai.SetSquadAutonomy or Ai.SetSquadHome
        or RenameFactionCommand or SquadFormationCommand or SquadAiCommand or Items.OpenContainerOrder or Items.CloseContainer
        or Production.PutInMachine or Production.TakeFromMachine or Production.QueueCraft or Production.CancelCraft or Production.MoveCraft
        or Production.RepeatCrafts or Production.SetMachinePower or Production.SetStoragePriority or Production.IncinerateFurnace or Production.ArrangeMachine
        or Production.RemoveJob or Production.MoveJob or Production.AddOrderJob or Production.ProspectOrder
        or Production.OperateOrder or Production.UseTurretOrder or Production.AddJob
        or Construction.BuildOrder or Construction.DismantleOrder or Construction.ConfirmDismantle or Construction.CancelSite
        or Construction.PauseSite or Construction.UpgradeSite or Construction.DowngradeSite or Construction.SetBuildingPublic
        or Construction.RenameTown or Construction.RenameSite or Construction.SetTownPublic or Construction.PlaceBuildings
        or Construction.MoveBuilding or Construction.BuildModeClosed or Locks.BuyBuilding or SeenDiscoveriesCommand
        or FirstAid.TreatOrder or FirstAid.SplintOrder or FirstAid.RestOrder or FirstAid.MedicJobCommand
        or Editing.EditCharacter or Editing.InPlayEditorOpened
        or Carrying.PickUpOrder or Carrying.PutDownOrder or Carrying.LootOrder or Carrying.OpenLootOrder
        or Carrying.StealthKoOrder or Carrying.RescueJobCommand or Carrying.TakeLootItem or Carrying.PutLootItem
        or Carrying.CloseLoot or Production.DisposeCorpseOrder or Crime.PutInCageOrder or Crime.PayBailOrder
        or Locks.PickLockOrder or Locks.GetOutOrder or Locks.DoorOrder or Locks.DoorLockOrder or Locks.SetFreeOrder or Locks.GetInCageOrder or Locks.CageClickOrder
        or Locks.ForceLockOrder or Locks.ShackleOrder or Locks.PutShacklesOrder or Locks.TakeOffShacklesOrder or Locks.UseBedOrder or Locks.PutInBedOrder
        or Locks.ToggleDoorsOrder or Locks.ToggleDoorLocksOrder
        or Items.LiftItem or Items.PlaceHeld or Items.GiveHeld or Items.DropHeld or Items.ReturnHeld or Items.RotateHeld
        or Items.PickUpItemOrder
        or PointedCommand or InspectCommand or InspectBuildingCommand or ShowInventoryCommand or ShowMachinesCommand or Items.ShowContainers
        or Trading.OpenPlayerTrade or Trading.AcceptPlayerTrade or Trading.RevisePlayerTrade or Trading.ConfirmPlayerTrade or Trading.CancelPlayerTrade
        or ModClientInput or PartyCommand;
}



/// <summary>
/// Recipient-scoped pointer hint; grants no control or observation rights.
/// </summary>
public sealed record PointedCommand(CharacterId Target) : SimCommand;
