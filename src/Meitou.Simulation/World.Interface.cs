using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Meitou.Simulation;

/// <summary>
/// The world's interface steps between ticks: the paused commands, the system lookup and the held item.
/// </summary>
public sealed partial class World
{
    /// <summary>
    /// The first system of each type (see <see cref="SystemOf"/>).
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<Type, object?> _systemsByType = new();

    /// <summary>
    /// The local pointer at the last publication; remote pointers use attributed commands.
    /// </summary>
    CharacterId _publishedPointed;

    /// <summary>
    /// <see cref="PlayerState.AllSelectedGrids"/> when the last snapshot was published.
    /// </summary>
    bool _publishedAllGrids;

    /// <summary>
    /// The shown machines the last machine views were made for (<see cref="PlayerState.ShownMachines"/>; null: none made yet).
    /// </summary>
    IReadOnlyList<string>? _publishedShownMachines;

    /// <summary>
    /// What marks the shown storages' items stolen for their owner (made at the first machine views).
    /// </summary>
    Production.StorageHolders? _storageHolders;

    /// <summary>
    /// Applies the interface's commands between ticks while paused, without advancing time or running simulation phases:
    /// selection, order toggles, job lists, crafting and research queues, squads, inventory, open-shop transactions, building settings,
    /// the terrain and map patches (<see cref="Ground.SetTerrainPatch"/>, <see cref="Ground.SetMapPatch"/>), the Stop order and every order (<see cref="OrderCommand"/>: each goes into
    /// its characters' queues through the one order path, <see cref="PlayerOrders.Give"/>, and sets their tasks; nobody moves or fights until
    /// the next tick), and the commands marked <see cref="IPausedCommand"/> while a system takes them (<see cref="IPausedCommandHandler"/>).
    /// </summary>
    public void ApplyPausedInterfaceCommands()
    {
        using var tickThread = Physical.EnterTick();
        RequireNoDurableMutation();
        if (Characters.Phase != TablePhase.Outside)
            throw new InvalidOperationException("interface commands require a tick boundary");

        int authorityCount = Authority.ProcessPending();
        bool modCommands = SystemOf<IPausedCommandHandler>() is not null;
        var due = Commands.TakeDue(Tick, c => (modCommands && c.Issuer is null && c is IPausedCommand) || IsInterfaceCommand(c));
        due = Simulation.Player.OrderGiver.SkipGettingUp(this, due);
        if (due.Count == 0 && authorityCount == 0)
        {
            RuntimeBoundary?.Invoke(this);
            // The pointer moved onto another character, the selection's grids are wanted or no longer, or a machine window opened or closed:
            // publish again, as what its menu offers with a chance (stealth KO, kidnap) is published only for the character pointed at, selected or
            // inspected (#878), and a storage's items only for a shown machine.
            StateObservers.Loaded?.TellPending(this);
            bool shownChanged = !ReferenceEquals(Player.ShownMachines, _publishedShownMachines);
            bool gridsChanged = Player.AllSelectedGrids != _publishedAllGrids;
            if (Player.Pointed != _publishedPointed || gridsChanged || shownChanged) PublishPaused();
            return;
        }
        Characters.BeginTick();
        Characters.Phase = TablePhase.Inputs;
        try
        {
            bool hadCommands = due.Count > 0;
            if (hadCommands)
            {
                due = TakenOrders(due);
                if (due.Count > 0)
                {
                    TakeTerrain(due);
                    RunPausedInputs(due);
                }
            }
            ModFaults.Settle();
            PlayerOrders.ValidateAuthority(this);
            Decisions.Run(this, paused: true);   // addOrder replans at once: the order queues' fronts
            RuntimeBoundary?.Invoke(this);
            if (hadCommands) StateRevision = checked(StateRevision + 1);
        }
        finally
        {
            Characters.Phase = TablePhase.Outside;
            Characters.EndTick();
        }

        StateObservers.Loaded?.TellPending(this);
        Events.EndTick(this);
        ActionLog?.Observe(this);
        foreach (var trade in _systems.OfType<Trading.TradeSystem>()) trade.RefreshView(this);
        foreach (var talk in _systems.OfType<Dialogue.DialogueSystem>()) talk.RefreshView(this);
        PublishPaused();
    }

    /// <summary>
    /// The game's own interface commands the paused step applies (<see cref="ApplyPausedInterfaceCommands"/>).
    /// </summary>
    static bool IsInterfaceCommand(SimCommand c) =>
        c is OrderCommand or StopCommand or SelectCommand or OrdersCommand or RunSpeedCommand
            or StandUpCommand or ManoeuvreCommand or SquadCommand or SquadAiCommand
            or SquadFormationCommand or RenameFactionCommand or SeenDiscoveriesCommand
            or Production.AddJob or Production.AddOrderJob or Production.RemoveJob or Production.MoveJob
            or Production.QueueCraft or Production.CancelCraft or Production.MoveCraft or Production.RepeatCrafts or Production.QueueResearch or Production.CancelResearch
            or Production.MoveResearch or Production.SetStoragePriority or Production.SetMachinePower or Production.IncinerateFurnace
            or Items.CloseContainer or Locks.BuyBuilding or Construction.UpgradeSite or Construction.DowngradeSite or Construction.SetBuildingPublic
            or InspectCommand or PointedCommand or InspectBuildingCommand or ShowInventoryCommand or ShowMachinesCommand
            or Items.HeldCommand or Items.QuickMoveItem or Items.ReadMapItem
            or Items.ArrangeInventory or Items.RotateItem or Items.TransferInventoryItem or Items.ShowContainers
            or Carrying.TakeLootItem or Carrying.PutLootItem or Production.PutInMachine or Production.TakeFromMachine or Production.ArrangeMachine
            or Trading.BuyItem or Trading.SellItem or Trading.ArrangeStock or Trading.CloseTrade or Dialogue.DialogueChoice
            or Dialogue.EndConversation or Dialogue.ConfirmCharacterTrade or Dialogue.CloseCharacterTrade
            or Construction.PlaceBuildings or Construction.CancelSite or Construction.ConfirmDismantle or Construction.PauseSite
            or Construction.RenameSite or Construction.RenameTown or Construction.SetTownPublic or Construction.MoveBuilding
            or Construction.DebugPlacePlayerBuildings or Construction.DebugRemovePlayerBuilding
            or Editing.EditCharacter or Editing.FinishCreation or Editing.InPlayEditorOpened
            or Locks.ToggleDoorsOrder or Locks.ToggleDoorLocksOrder or DebugGiveItem or DebugPlaceItem or DebugAnimalAge
            or Ai.SetSquadAutonomy or Ai.SetSquadHome or Trading.OpenPlayerTrade or Trading.PlayerTradeCommand or Carrying.CloseLoot
            or Ground.SetTerrainPatch or Ground.RemoveTerrainPatch or Ground.SetMapPatch or Ground.RemoveMapPatch or PartyCommand;

    /// <summary>
    /// The paused step's inputs: the systems that take its commands, in system order (a mod's through its fault isolation).
    /// </summary>
    void RunPausedInputs(IReadOnlyList<SimCommand> due)
    {
        PlayerTrades.Inputs(this, due);
        Parties.Inputs(this, due);
        // The systems that take these commands: every order's owner, and the others' handlers.
        for (int k = 0; k < _systems.Count; k++)
        {
            var system = _systems[k];
            bool takesCommands = system is IOrderOwner or PlayerSystem or Carrying.CarrySystem or Production.ProductionSystem
                or Trading.TradeSystem or Construction.ConstructionSystem or Dialogue.DialogueSystem or Ai.AiSystem
                or FirstAid.FirstAidSystem or Locks.LockSystem or Locks.BedSystem or Crime.ArrestSystem or MovementSystem or Combat.CombatSystem
                or IPausedCommandHandler;
            if (!takesCommands) continue;

            if (GuardSerial(k))
                ModFaults.Run(k, "inputs", system, this, due, static (s, w, d) => s.Inputs(w, d));
            else
                system.Inputs(this, due);
        }
    }

    /// <summary>
    /// The machines' views for a publish, the shown machines' storages with their items (<see cref="PlayerState.ShownMachines"/>, remembered for
    /// the paused publish), their items stolen marked for the storage's owner.
    /// </summary>
    IReadOnlyList<Production.MachineSnapshot> MachineViews()
    {
        var shown = _publishedShownMachines = Player.ShownMachines;
        return _production is null ? [] : Machines.Published(_production.Items, Players.RequiresExplicitControl ? null : shown, _storageHolders ??= new(this));
    }

    /// <summary>
    /// Publishes the snapshot between ticks while paused, keeping the previous one the renderer interpolates from.
    /// </summary>
    void PublishPaused()
    {
        if (!Settings.PublishSnapshots) return;

        var (previous, buffer) = (PreviousSnapshot, _previousBuffer);
        Publish();
        KeepPrevious(previous, buffer);
    }

    /// <summary>
    /// The first system of type <typeparamref name="T"/> this world runs, or null. Remembered per type (the finders ask once per candidate pair; any
    /// thread).
    /// </summary>
    public T? SystemOf<T>() where T : class =>
        (T?)_systemsByType.GetOrAdd(typeof(T), static (_, list) => list.OfType<T>().FirstOrDefault(), _systems);

    /// <summary>
    /// Every system of type <typeparamref name="T"/> this world runs, in the systems' order (empty: none). Remembered per type; any thread.
    /// </summary>
    public T[] SystemsOf<T>() where T : class =>
        (T[])_systemsByType.GetOrAdd(typeof(T[]), static (_, list) => list.OfType<T>().ToArray(), _systems)!;

    /// <summary>
    /// Closes every inventory window, as the original's close-all (<c>FUN_1406e5740</c>, after a town alarm against the player's or an item move
    /// caught stealing, selling stolen goods or smuggling; docs/game/economy.md "Trading range"): the open container, loot and trade now, the
    /// interface's windows when it sees <see cref="PlayerState.InventoriesClosed"/> change. A walk to open one goes on. Serial phases only.
    /// </summary>
    internal void CloseInventories()
    {
        if (!Players.RequiresExplicitControl) CloseInventories(PlayerId.Local);
    }

    /// <summary>
    /// Closes only the windows belonging to the actor's controller; an NPC never closes the local host's windows.
    /// </summary>
    internal void CloseInventories(CharacterId actor)
    {
        if (Players.ControlOf(actor) is { } control) CloseInventories(control.Player);
        else if (!Players.RequiresExplicitControl && Characters.TryResolveNext(actor, out int slot)
            && Characters.Cold(slot) is { IsPlayer: true }) CloseInventories(PlayerId.Local);
    }

    /// <summary>
    /// A town alarm closes the affected faction's players' windows without touching other connected factions.
    /// </summary>
    internal void CloseFactionInventories(int faction)
    {
        foreach (var player in Players.All)
            if (player.IsMember(faction) || !Players.RequiresExplicitControl && player.State.Faction == faction)
                CloseInventories(player.Id);
    }

    /// <summary>
    /// Invalidates the open interaction sessions while preserving orders already walking towards another window.
    /// </summary>
    void CloseInventories(PlayerId owner)
    {
        if (Players.Find(owner)?.State is not { } state) return;

        state.OpenContainer = null;
        state.ContainerOpener = CharacterId.None;
        if (state.OpeningContainer is null)
        {
            state.ContainerAccess = null;
            state.MachineWindow = null;
        }
        state.OpenLoot = CharacterId.None;
        state.LootOpener = CharacterId.None;
        state.LootSessionId = checked(state.LootSessionId + 1);
        state.InventoryShown.Clear();
        state.ShownMachines = [];
        SystemOf<Trading.TradeSystem>()?.EndTrade(this, owner);
        PlayerTrades.Disconnect(owner);
        state.InventoriesClosed = checked(state.InventoriesClosed + 1);
    }

    /// <summary>
    /// Puts the item on the mouse back where it came from (<see cref="PlayerState.Held"/>, <see cref="PlayerSystem.ReturnHeldItem"/>):
    /// a save does this first, so the item is saved in its window. Only at a tick boundary; nothing when none is held.
    /// </summary>
    public void ReturnHeldItem()
    {
        if (Player.Held is null || Characters.Phase != TablePhase.Outside || SystemOf<PlayerSystem>() is not { } players) return;

        Characters.BeginTick();
        Characters.Phase = TablePhase.Inputs;
        try
        {
            players.ReturnHeldItem(this); StateRevision = checked(StateRevision + 1);
        }
        finally
        {
            Characters.Phase = TablePhase.Outside;
            Characters.EndTick();
        }
    }

    /// <summary>
    /// Attributed orders name every character; an invalid grant rejects the whole group. Legacy/internal orders may use local selection.
    /// </summary>
    internal IReadOnlyList<CharacterId> CommandCharacters(SimCommand command, IReadOnlyList<CharacterId> characters)
    {
        if (command.Issuer is null) return characters.Count > 0 ? characters : Player.Selection.ToArray();
        return characters.Count > 0 && characters.All(id => MayOrder(command, id)) ? characters : [];
    }


    /// <summary>
    /// Continuous player work uses the current controller's rights; disconnected players keep their grants.
    /// </summary>
    internal bool MayUseAssets(CharacterCold worker, int owner)
    {
        if (!Players.RequiresExplicitControl || !worker.IsPlayer) return true;
        return Players.KnownControl(worker.Entity) is { } grant && Players.Validate(grant)
            && (owner < 0 || Players.Find(grant.Player)?.HasPermission(owner, FactionPermission.ManageAssets) == true);
    }


    /// <summary>
    /// Invalidates affected routes; only additions that leave existing navigation unchanged may retain and splice their old route.
    /// </summary>
    public void InvalidateNavigation(IReadOnlySet<Meitou.Data.World.ZoneCoordinate> zones, bool onlyAddedZones = false)
    {
        if (Characters.Phase is not (TablePhase.Outside or TablePhase.Inputs)) throw new InvalidOperationException("Navigation changes require a serial world boundary.");
        bool copy = Characters.Phase == TablePhase.Outside;
        if (copy) Characters.BeginTick();
        try { foreach (var movement in _systems.OfType<MovementSystem>()) movement.InvalidatePaths(this, zones, onlyAddedZones); }
        finally { if (copy) Characters.EndTick(); }
    }


    /// <summary>
    /// Offline controllers keep their preferences; unassigned roles use ordinary defaults.
    /// </summary>
    internal SquadAi SquadOptions(CharacterCold character) => Squads.Find(character.SquadId)?.OwnOptions
        ?? (!Players.RequiresExplicitControl ? Player.SquadAi : PlayerOf(character)?.SquadAi ?? SquadAi.Defaults);


    /// <summary>
    /// Resolve an explicit faction operation without creating faction state or borrowing another player's permissions.
    /// </summary>
    internal FactionState? CommandFaction(FactionCommand command, FactionPermission permission)
    {
        int faction = command.Faction;
        if (command.Issuer is not { } issuer)
            return faction < 0 ? Player.FactionState : Factions.Find(faction);
        if (faction < 0 || Players.Find(issuer) is not { } player) return null;
        if (player.OwnerForPlay(faction) < 0) return Factions.Find(faction);
        if (command.FactionGrantRevision == 0 || player.DirectRevision(faction) != command.FactionGrantRevision) return null;
        return permission == FactionPermission.None || player.DirectPermission(faction, permission) ? Factions.Find(faction) : null;
    }


    /// <summary>
    /// Serialized input/tick boundaries for the active host's external services; unbound candidate worlds have no subscribers.
    /// </summary>
    public event Action<World>? RuntimeBoundary;

    /// <summary>
    /// Distinguishes ordinary tick notifications from paused or explicit synchronization.
    /// </summary>
    internal RuntimeBoundaryPhase BoundaryPhase { get; private set; }


    /// <summary>
    /// Trusted owner resets a newly authenticated player's transient windows before replacing its connection.
    /// </summary>
    public void ResetPlayerInteractions(PlayerId id)
    {
        if (!AtTickBoundary || HasPendingDurableMutation) throw new InvalidOperationException("Interaction cleanup requires an available world boundary.");
        if (Players.Find(id) is { } player)
        {
            Characters.BeginTick(); Characters.Phase = TablePhase.Inputs;
            try
            {
                foreach (var trade in _systems.OfType<Trading.TradeSystem>()) trade.CloseForPlayer(this, id);
                foreach (var dialogue in _systems.OfType<Dialogue.DialogueSystem>()) dialogue.CloseForPlayer(this, id);
                foreach (var carry in _systems.OfType<Carrying.CarrySystem>()) carry.ClosePlayerSession(this, id);
                foreach (var producer in _systems.OfType<Production.ProductionSystem>()) producer.CloseCorpseErrands(this, id);
                Editing.CharacterEditing.CloseForPlayer(this, id);
                foreach (var playerSystem in _systems.OfType<PlayerSystem>()) playerSystem.ReturnHeldItem(this, id);
                PlayerTrades.Disconnect(id);
                Parties.Disconnect(id);
                PlayerSystem.CloseContainer(player.State);
                player.State.OpenLoot = player.State.LootOpener = player.State.LootWalker = player.State.OpeningLoot = CharacterId.None;
                player.State.ShownMachines = [];
                StateRevision = checked(StateRevision + 1);
            }
            finally { Characters.Phase = TablePhase.Outside; Characters.EndTick(); }
        }
    }


    internal IReadOnlyList<int> PlayerFactionIndices() => [.. Factions.All.Where(f => f.PlayerOwned).Select(f => f.Index)
        .Concat(Player.Faction >= 0 ? [Player.Faction] : Array.Empty<int>()).Distinct().Order()];


    internal PlayerId? NoticeOwner(CharacterCold? cold) =>
        cold is not null && !cold.Entity.IsNone && Players.KnownControl(cold.Entity) is { } grant
            && grant.Faction == cold.Faction && Players.Find(grant.Player)?.IsMember(grant.Faction) == true
            ? grant.Player : null;


    internal PlayerState? CommandPlayer(SimCommand command) => command.Issuer is { } issuer ? Players.Find(issuer)?.State : Player;


    internal PlayerState? PlayerOf(CharacterCold character)
    {
        if (Players.KnownControl(character.Entity) is { } grant && Players.Validate(grant)
            && Entities.TryResolve(character.Entity, out var id) && ReferenceEquals(Characters.Cold(id.Slot), character))
            return Players.Find(grant.Player)?.State;
        return !Players.RequiresExplicitControl && character.IsPlayer && character.Faction == Player.Faction ? Player : null;
    }


    internal PlayerState? PlayerOf(CharacterId character)
    {
        if (Players.ControlOf(character) is { } grant) return Players.Find(grant.Player)?.State;
        return !Players.RequiresExplicitControl && Characters.TryResolveNext(character, out int slot) &&
            Characters.Cold(slot) is { IsPlayer: true } cold && cold.Faction == Player.Faction ? Player : null;
    }


    /// <summary>
    /// The source stack must match, even when other entries have moved. Only native automatic placement can reconsider a destination.
    /// </summary>
    internal bool ResolveClick(SimCommand command, Items.Inventory source, ulong sourceRevision, Items.InventoryItemToken token,
        Items.Inventory? destination, ulong destinationRevision, out Items.InventoryItemToken current, out Items.ItemInstance item, bool site = false)
    {
        if (_inventoryVersions.Resolve(command, source, sourceRevision, token, destination, destinationRevision, out current, out item, site)) return true;
        command.Report(ItemOutcome.Changed);
        return false;
    }

    internal bool InventoryMatches(Items.InventoryCommand command, Items.Inventory inventory) =>
        command.Issuer is null && command.InventoryRevision == 0 || command.InventoryRevision != 0 && InventoryRevision(inventory) == command.InventoryRevision;


    internal bool MayManage(SimCommand command, int faction, FactionPermission permission)
    {
        if (command.Issuer is not { } issuer) return true;
        if (faction < 0 || Players.Find(issuer) is not { } player) return false;
        return player.OwnerForPlay(faction) < 0 || player.DirectPermission(faction, permission);
    }


    internal bool MayOrder(SimCommand command, CharacterId character) =>
        command.Issuer is not { } issuer || Players.CanControl(issuer, character)
            && command.ControlGrants.Any(grant => grant.Player == issuer && Players.Validate(grant)
                && Entities.TryResolve(grant.Entity, out var current) && current == character);


    internal void ApplyAuthorityCommand(SimCommand command)
    {
        if (Characters.Phase != TablePhase.Outside) throw new InvalidOperationException("Authority requires a tick boundary.");
        using var tickThread = Physical.EnterTick();
        Characters.BeginTick();
        Characters.Phase = TablePhase.Inputs;
        try
        {
            var due = TakenOrders([command]);
            if (due.Count != 0) DispatchInputs(due, null);
            ModFaults.Settle();
            StateRevision = checked(StateRevision + 1);
        }
        finally
        {
            Characters.Phase = TablePhase.Outside;
            Characters.EndTick();
        }
    }


    internal void PostCharacter(CharacterCold? cold, string message)
    {
        if (NoticeOwner(cold) is { } owner) Post(owner, message);
        else if (!Players.RequiresExplicitControl) Post(message);
    }

    internal void PostCharacter(CharacterCold? cold, LocText message)
    {
        if (NoticeOwner(cold) is { } owner) Post(owner, message);
        else if (!Players.RequiresExplicitControl) Post(message);
    }


    internal void PostCharacter(CharacterId character, string message) =>
        PostCharacter(Characters.TryResolveNext(character, out int slot) ? Characters.Cold(slot) : null, message);

    internal void PostCharacter(CharacterId character, LocText message) =>
        PostCharacter(Characters.TryResolveNext(character, out int slot) ? Characters.Cold(slot) : null, message);


    internal void PostCharacter(int slot, string message) => PostCharacter(Characters.Cold(slot), message);

    internal void PostCharacter(int slot, LocText message) => PostCharacter(Characters.Cold(slot), message);


    public bool IsPlayerFaction(int faction) => faction >= 0 &&
        (Player.Faction == faction || Factions.Find(faction)?.PlayerOwned == true);


    public void ReturnAllHeldItems()
    {
        if (!AtTickBoundary) throw new InvalidOperationException("Held item cleanup requires the world boundary.");
        if (!Players.All.Any(p => p.State.Held is not null) || SystemOf<PlayerSystem>() is not { } players) return;
        Characters.BeginTick(); Characters.Phase = TablePhase.Inputs;
        try { players.ReturnAllHeldItems(this); StateRevision = checked(StateRevision + 1); }
        finally { Characters.Phase = TablePhase.Outside; Characters.EndTick(); }
    }

    /// <summary>
    /// Serialized host teardown; a replaced connection cannot close its replacement's interaction windows or stop its roles.
    /// </summary>
    public void ReleasePlayerConnection(AuthorityConnection connection)
    {
        if (!AtTickBoundary) throw new InvalidOperationException("Connection cleanup requires the world boundary.");
        if (Authority.GetPhase(connection) is null) return;
        try
        {
            if (!HasPendingDurableMutation) ResetPlayerInteractions(connection.Player);
            else Parties.Disconnect(connection.Player);
        }
        finally { Authority.Close(connection); }
    }

    public ulong BuildingRevision(Construction.BuildSite site) => _siteVersions.Read(site);

    /// <summary>
    /// Checks an existing building binding without modifying its stamp.
    /// </summary>
    internal bool MatchesBuildingRevision(Construction.BuildSite site, ulong revision) => _siteVersions.Matches(site, revision);

    internal void TouchSiteRevision(Construction.BuildSite site) => _siteVersions.Touch(site);

    public ulong InventoryRevision(Items.Inventory inventory) => _inventoryVersions.Read(inventory);

    /// <summary>
    /// Gets the intrinsic item reference at the serialized world boundary.
    /// </summary>
    internal ulong ReferenceOf(Items.ItemInstance item) => _inventoryVersions.ReferenceOf(item);

    /// <summary>
    /// Rechecks the intrinsic reference issued for one candidate item.
    /// </summary>
    internal bool MatchesReference(Items.ItemInstance item, ulong reference) => _inventoryVersions.MatchesReference(item, reference);

    public ulong JobsRevision(CharacterId character) => Characters.TryResolveNext(character, out int slot) ? _jobVersions.Read(Characters.Cold(slot)!) : 0;

    public ulong MachineControlRevision(Production.Machine machine) => _machineVersions.ReadControl(machine);

    public ulong MachineRevision(Production.Machine machine) => _machineVersions.Read(_inventoryVersions, machine);

    /// <summary>
    /// Grid version shown by a machine window at a particular revision.
    /// </summary>
    internal ulong StorageRevision(Production.Machine machine, ulong revision) =>
        _machineVersions.StorageRevision(_inventoryVersions, machine, revision);

    public ulong TownRevision(Construction.PlayerTown town) => _townVersions.Read(town);

    readonly Construction.SiteVersions _siteVersions = new();

    readonly Construction.TownVersions _townVersions = new();

    readonly Items.InventoryVersions _inventoryVersions = new();

    readonly Production.JobVersions _jobVersions = new();

    readonly Production.MachineVersions _machineVersions = new();

}
