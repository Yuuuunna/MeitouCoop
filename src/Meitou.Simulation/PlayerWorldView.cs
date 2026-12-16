using System.Collections.Frozen;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Weather;

namespace Meitou.Simulation;

/// <summary>
/// Server-owned observation policy, independent of simulation activation and client camera distance.
/// </summary>
public sealed record PlayerObservationRules(float Radius = WorldLayout.ZoneSize)
{
    /// <summary>Maximum public character presentation range when the host activates the fast-hop simulation ring.</summary>
    internal const float FastHopCharacterRadius = 8000;

    internal void Validate()
    {
        if (!float.IsFinite(Radius) || Radius <= 0 || Radius > WorldLayout.ZoneSize * 2)
            throw new ArgumentOutOfRangeException(nameof(Radius));
    }
}

/// <summary>
/// Optional bandwidth filter. Requested zones can reduce authorized observation, never enlarge it.
/// </summary>
public sealed record PlayerViewRequest(IReadOnlyList<ZoneCoordinate>? Zones = null);
public sealed record PlayerRoleView(EntityId Entity, CharacterId Character, int Faction, ulong Revision, bool Available, bool Dead)
{
    public PlayerRoleAvailability Availability { get; init; } = Available ? PlayerRoleAvailability.Available : Dead ? PlayerRoleAvailability.Dead : PlayerRoleAvailability.Unknown;
}
public sealed record PlayerFactionView(int Faction, string Name, FactionPermission Permissions, ulong MembershipRevision,
    long? Money, ResearchSnapshot Research, IReadOnlyList<SquadView> Squads)
{
    /// <summary>
    /// Observable autonomous squads that retain this faction but accept no player orders.
    /// </summary>
    public IReadOnlyList<SquadView> IndependentSquads { get; init; } = [];
    /// <summary>
    /// All living faction members, including stored roles; the dismiss rule uses this count.
    /// </summary>
    public int FactionHeads { get; init; }
    /// <summary>
    /// Living members counted by the faction capacity rule, excluding explicitly uncounted squads.
    /// </summary>
    public int CappedHeads { get; init; }
    public int Formation { get; init; } = (int)SquadFormation.Random;
    public IReadOnlySet<string> UnlockedBuildings { get; init; } = new HashSet<string>();
    public IReadOnlyList<FactionStandingView> Standings { get; init; } = [];
    public IReadOnlyList<FactionInfoView> Contracts { get; init; } = [];
    public IReadOnlyList<FactionInfoView> UpcomingEvents { get; init; } = [];
}

/// <summary>
/// A detached recipient-specific projection. It must not be broadcast to another connection.
/// </summary>
public sealed record PlayerWorldView(Guid World, PlayerId Player, ulong ConnectionGeneration, ulong Publication, double GameHours,
    WorldSnapshot Snapshot, IReadOnlyList<PlayerRoleView> Roles, IReadOnlyList<PlayerFactionView> Factions)
{
    /// <summary>
    /// Recipient-owned positions for server-side motion scheduling. Excluded from the wire view.
    /// </summary>
    internal IReadOnlyList<Vector3> ObservationAnchors { get; init; } = [];
    /// <summary>Remote visual rows admitted by the extended range; no additional UI observation authority.</summary>
    internal IReadOnlySet<CharacterId>? FarPresentation { get; init; }

    public GameplayRules? AuthorityRules { get; init; }
    public int ActiveFaction { get; init; } = -1;
    /// <summary>
    /// The host's authoritative clock speed; supplied at publication by the runtime owner.
    /// </summary>
    public double TimeScale { get; init; } = 1;
    public float SimulationStepSeconds { get; init; } = 1f / 30;
    public ProspectReport? Prospected { get; init; }
    public PresentationEventBatch Events { get; init; } = PresentationEventBatch.Empty;
    public PlayerMessageBatch Messages { get; init; } = PlayerMessageBatch.Empty;
    public IReadOnlyList<FactionIdentityView> FactionCatalogue { get; init; } = [];
    public WeatherFrame? Weather { get; init; }
    public Meitou.Data.Particles.WeatherEffectFrame? WeatherEffects { get; init; }
}

public sealed partial class World
{
    ObservationIndex? _characterObservation;
    (ulong Revision, long TableTicks) _characterObservationState;

    /// <summary>Index the published positions once for all observers of this authority state.</summary>
    List<int> CharacterObservationCandidates(IReadOnlyList<Vector3> anchors, float radius, IReadOnlySet<CharacterId> owned, bool hasParty)
    {
        var version = (StateRevision, Characters.Ticks);
        if (_characterObservation is null || _characterObservationState != version)
        {
            var index = new ObservationIndex();
            var committed = Characters.Previous;
            var authoritative = Characters.Current;
            // Match the publication's exact committed liveness and authoritative position tests.
            for (int i = 0; i < committed.Length; ++i)
                if (committed[i].Alive) index.Add(authoritative[i].Position, i);
            _characterObservation = index;
            _characterObservationState = version;
        }

        var slots = _characterObservation.Candidates(anchors, radius);
        foreach (var id in owned)
            if (Characters.IsAlive(id)) slots.Add(id.Slot);
        if (hasParty)
            foreach (int slot in Characters.PlayerSlots) slots.Add(slot); // Teammates may be admitted by a carrier's position.
        slots.Sort();
        int count = 0;
        foreach (var slot in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(slots))
            if (count == 0 || slots[count - 1] != slot) slots[count++] = slot;
        if (count < slots.Count) slots.RemoveRange(count, slots.Count - count);
        return slots;
    }

    internal PlayerWorldView CapturePlayerView(AuthorityConnection connection, PlayerViewRequest request, PlayerObservationRules rules)
    {
        FlushPostedSounds();
        rules.Validate();
        if (request.Zones is { Count: > 256 } || request.Zones?.Any(z => !z.IsInsideGrid) == true)
            throw new ArgumentException("Invalid observation zone filter.", nameof(request));
        var zones = request.Zones?.ToHashSet();
        var populationSystem = SystemOf<PopulationSystem>();
        var population = populationSystem?.Data;
        var player = Players.Find(connection.Player)!;
        var state = player.State;
        var owned = new HashSet<CharacterId>();
        var roles = new List<PlayerRoleView>();
        var anchors = new List<Vector3>();
        var partyAnchors = Parties.Members(connection.Player).Length == 0 ? null : new List<Vector3>();
        foreach (var grant in Players.KnownRoles(connection.Player))
        {
            var role = Players.DescribeRole(grant);
            roles.Add(role);
            if (!role.Character.IsNone && Characters.Cold(role.Character.Slot)?.Faction == role.Faction) owned.Add(role.Character);
            if (ObservationAnchor(grant) is not { } anchor) continue;
            partyAnchors?.Add(anchor);
            // Captivity/unconsciousness does not create a new spawn or disable the owner's observation.
            if (role.Available) anchors.Add(anchor);
        }
        var partyZones = partyAnchors is null ? null : WorldParties.NeighborZones(partyAnchors);
        float radiusSquared = rules.Radius * rules.Radius;
        bool Nearby(Vector3 position) => InsideObservation(position, zones, anchors, radiusSquared);
        bool VisibleEffect(Meitou.Data.Particles.EffectNodeSnapshot node)
        {
            double reach = rules.Radius + (double)Math.Max(node.AffectRadius, node.Radius ?? 0);
            return InsideObservation(node.Position, zones, anchors, (float)Math.Min(float.MaxValue, reach * reach));
        }
        bool VisibleCarrierFloor(Carriers.CarrierFloor floor)
        {
            double reach = rules.Radius + (double)Math.Max(0, floor.Radius);
            return InsideObservation(floor.Position, zones, anchors, (float)Math.Min(float.MaxValue, reach * reach));
        }
        bool Manage(int faction) => player.HasPermission(faction, FactionPermission.ManageAssets);
        bool TeammateNearby(int slot)
        {
            var cold = Characters.Cold(slot);
            if (partyZones is null || cold is null || !Parties.IsTeammateOf(connection.Player, cold)) return false;

            int anchor = Characters.TryResolveNext(cold.CarriedBy, out int carrier) ? carrier : slot;
            var position = Characters.Current[anchor].Position;
            var zone = WorldLayout.ZoneOf(position.X, position.Z);
            if (zones is not null && !zones.Contains(zone)) return false;
            return partyZones.Contains(zone) || InsideObservation(position, null, partyAnchors!, WorldParties.TagRangeSquared);
        }
        bool fastHop = populationSystem?.Settings.FastZoneHopping == true && Players.RequiresExplicitControl;
        float characterRadius = fastHop ? Math.Max(rules.Radius, PlayerObservationRules.FastHopCharacterRadius) : rules.Radius;
        float characterRadiusSquared = characterRadius * characterRadius;
        HashSet<CharacterId>? farPresentation = fastHop ? [] : null;
        bool Include(int slot)
        {
            var id = Characters.IdOf(slot);
            var at = Characters.Current[slot].Position;
            if (owned.Contains(id) || Nearby(at) || TeammateNearby(slot)) return true;
            if (farPresentation is null || ActiveZones is null || !ActiveZones.Contains(WorldLayout.ZoneOf(at.X, at.Z))
                || !InsideObservation(at, zones, anchors, characterRadiusSquared)) return false;
            farPresentation.Add(id);
            return true;
        }
        var loot = SystemOf<Carrying.CarrySystem>()?.OpenLoot(this, connection.Player);
        var trade = _trades?.PublishTrade(this, connection.Player);
        // A cached interaction view may predate a grant revocation. Never publish it using identity alone.
        if (trade is not null && !Players.CanControl(connection.Player, trade.Customer)) trade = null;
        var candidates = fastHop ? CharacterObservationCandidates(anchors, characterRadius, owned, partyZones is not null) : null;
        var characters = PublishCharacters(state, Include, owned, loot?.Body, fullDetails: true, recipient: connection.Player, trade: trade,
            candidates: candidates, farPresentation: farPresentation);

        // Recipient publications own fresh slots. Redact once, before any snapshot leaves this method.
        var visible = new HashSet<CharacterId>(characters.Length);
        foreach (var character in characters) visible.Add(character.Id);
        foreach (var c in characters)
        {
            c.LookAt = ProjectLookTarget(c, Nearby);
            if (!visible.Contains(c.CarriedBy)) c.CarriedBy = CharacterId.None;
            if (!visible.Contains(c.Carrying)) c.Carrying = CharacterId.None;
            if (c.Anchor is { } anchor && !visible.Contains(anchor.Carrier)) c.Anchor = null;

            if (owned.Contains(c.Id)) c.Controller = connection.Player;
            c.Threatened &= player.IsMember(c.Faction);
        }

        var playable = player.PlayableFactions.ToArray();
        var factions = playable.Select(member =>
        {
            var resource = Factions.Find(member.Key);
            bool allContracts = player.HasPermission(member.Key, FactionPermission.ManageFaction | FactionPermission.ManageSquads);
            bool events = player.HasPermission(member.Key, FactionPermission.ManageFaction) || Manage(member.Key);
            string? FactionName(int index) => DescribeFaction(index)?.Name;
            var squads = SquadManagement.LedSquads(this, member.Key)
                .Where(s => player.HasPermission(member.Key, FactionPermission.ManageSquads) || s.Members.Any(owned.Contains))
                .Select(s => new SquadView(s.Id, s.Name,
                    s.Members.Where(id => owned.Contains(id) || player.HasPermission(member.Key, FactionPermission.ManageSquads)).ToArray())
                    { TemplateId = s.TemplateId, Shape = s.Shape, LeaderAhead = s.LeaderAhead }).ToArray();
            return new PlayerFactionView(member.Key, DescribeFaction(member.Key)?.Name ?? "", member.Value, player.MembershipRevision(member.Key),
                player.HasPermission(member.Key, FactionPermission.ReadFunds) ? resource?.Money ?? 0 : null,
                _production?.ResearchView(this, member.Key, connection.Player) ?? ResearchSnapshot.Empty, squads)
            {
                IndependentSquads = !player.IsMember(member.Key) ? [] : SquadManagement.PlayerSquads(this, member.Key).Where(s => s.Independent)
                    .Select(s => new SquadView(s.Id, s.Name, s.Members.Where(visible.Contains).ToArray()) { TemplateId = s.TemplateId })
                    .Where(s => s.Members.Count > 0).ToArray(),
                FactionHeads = SquadManagement.FactionHeads(this, member.Key),
                CappedHeads = SquadManagement.CappedHeads(this, member.Key),
                Formation = SquadAiKeys.FormationOf(this, member.Key, null),
                UnlockedBuildings = resource?.Research.Unlocked.ToHashSet(StringComparer.Ordinal) ?? [],
                Contracts = ActiveContracts(FactionName, member.Key, id => allContracts || owned.Contains(id), _ => allContracts).Select(FactionInfoView.From).ToArray(),
                UpcomingEvents = events ? (SystemOf<PopulationSystem>()?.UpcomingEvents(this, FactionName, member.Key) ?? []).Select(FactionInfoView.From).ToArray() : []
            };
        }).ToArray();
        var buildings = CaptureBuildings(Nearby, Manage);
        var workSites = _production?.WorkSites(this, anchors, rules.Radius, Nearby) ?? [];
        var managedMachines = _production is null ? null : CollectManagedMachines(Manage);
        var opener = state.ContainerOpener;
        bool canOpen = state.OpenContainer is not null && visible.Contains(opener) && Players.CanControl(connection.Player, opener);
        var openContainer = canOpen ? PublishContainer(connection.Player) : null;
        var openMachine = canOpen && state.MachineWindow is { Request.Issuer: { } issuer } session && issuer == connection.Player
            && session.Machine.Site == state.OpenContainer && Items.ContainerAccess.WindowCurrent(this, state) ? session : null;
        var machines = CaptureMachines(connection.Player, state, managedMachines, openContainer, openMachine, Nearby);

        var doors = FilterToArray(Fixtures.DoorPicks, d => Nearby(d.Position) || Manage(d.Owner));
        var (doorStates, doorGroupRevisions) = CaptureDoors(doors);
        var activeFaction = factions.FirstOrDefault(f => f.Faction == state.Faction);
        var conversation = _dialogues?.PublishConversation(this, connection.Player);
        if (conversation is not null && !Players.CanControl(connection.Player, conversation.Player)) conversation = null;
        var characterTrade = _dialogues?.PublishCharacterTrade(this, connection.Player);
        if (characterTrade is not null && !Players.CanControl(connection.Player, characterTrade.Player)) characterTrade = null;
        var dialogueRequest = _dialogues?.PublishRequest(this, connection.Player);
        if (dialogueRequest is not null && !Players.CanControl(connection.Player, dialogueRequest.Player)) dialogueRequest = null;
        var lead = state.Selection.LastOrDefault(id => owned.Contains(id) && visible.Contains(id), CharacterId.None);
        var verbs = CaptureVerbs(lead, characters, state.Faction);
        var arrival = _dialogues?.ArrivalResultFor(connection.Player) ?? default;
        var foliageOutposts = CaptureFoliageOutposts(population, anchors, rules.Radius, zones, Manage);
        var containers = FilterToArray(Fixtures.ContainerSpots, c => Nearby(c.Position) || Manage(c.Owner));
        var snapshot = new WorldSnapshot(Tick, characters)
        {
            TutorialFacts = PublishTutorialFacts(population, owned),
            MaxFactionSize = population?.Bodies.MaxFactionSize ?? 30,
            MaxSquadSize = population?.Bodies.MaxSquadSize ?? 20,
            MaxSquads = population?.Bodies.MaxSquads ?? 10,
            FoliageOwnedTowns = population?.Sites.Where(s =>
                (uint)s.Index < (uint)population!.SiteFactions.Count
                && IsPlayerFaction(population!.SiteFactions[s.Index]) && (Nearby(s.Position) || Manage(population!.SiteFactions[s.Index])))
                .Select(s => FoliageWorld.TownKey(s.Position.X, s.Position.Z)).Distinct().Select(k => new FoliageTownOwnership(k.Item1, k.Item2)).ToArray() ?? [],
            FoliageOutposts = foliageOutposts,
            VerbLead = lead,
            Verbs = verbs,
            ArrivalSerial = arrival.Serial,
            ArrivalForget = arrival.Forget,
            StateRevision = StateRevision,
            Trade = trade,
            Conversation = conversation,
            CharacterTrade = characterTrade,
            DialogueRequest = dialogueRequest,
            OpenLoot = loot?.Body ?? CharacterId.None,
            LootOpener = loot?.Looter ?? CharacterId.None,
            LootSessionId = state.LootSessionId,
            ContainerOpener = openContainer?.ContainerOpener ?? openMachine?.Actor ?? CharacterId.None,
            Held = state.Held is { ControlGrant: { } heldGrant } held && heldGrant.Player == connection.Player && Players.Validate(heldGrant)
                && (held.SourceControl is not { } sourceGrant || Players.Validate(sourceGrant))
                ? Items.HeldItemView.Of(held) : null,
            HeldSerial = state.HeldSerial,
            PlayerTrade = PlayerTrades.Publish(this, connection.Player),
            Party = Parties.Publish(this, connection.Player, visible),
            Projectiles = CaptureProjectiles(visible, Nearby),
            Speech = FilterToArray(PublishSpeech(connection.Player), s => visible.Contains(s.Speaker)),
            Towns = state.Towns.Length == 0 ? [] : [.. state.Towns],
            Camps = state.Camps.Count == 0 ? [] : [.. state.Camps],
            KnownFactions = state.KnownFactions.Count == 0 ? FrozenSet<int>.Empty : state.KnownFactions.ToHashSet(),
            MapSquads = _mapSquads.ForPlayer(this, connection.Player, Nearby),
            SquadAi = state.SquadAi,
            PlayerSquads = activeFaction?.Squads ?? [],
            IndependentSquads = activeFaction?.IndependentSquads ?? [],
            FactionHeads = activeFaction?.FactionHeads ?? 0,
            CappedHeads = activeFaction?.CappedHeads ?? 0,
            InventoriesClosed = state.InventoriesClosed,
            ModViews = ModViews.Capture(connection.Player),
            ModJobNames = PublishModJobNames(),
            ModJobOffers = PublishModJobOffers(),
            ModVisuals = CaptureModVisuals(visible, Nearby),
            ActiveSquad = activeFaction?.Squads.Any(s => s.Id == state.Squad) == true ? state.Squad : -1,
            Buildings = buildings,
            BuildingsRevision = Buildings.Revision,
            CarrierFloors = CarrierSpaces.Floors.Count == 0 ? [] : FilterToArray(CarrierSpaces.Floors, VisibleCarrierFloor),
            TerrainPatches = Terrain.Patches,
            MapPatches = Maps.Patches,
            ContainerSections = Items.ContainerSections.Published(this, state,
                (siteKey, fixture) => Nearby(fixture.Position) || Manage(fixture.Owner)
                    || owned.Any(c => Characters.TryResolveNext(c, out int s) && Items.ContainerSources.Reaches(this, s, siteKey))),
            OpenContainer = openContainer?.Site ?? openMachine?.Machine.Site,
            ContainerOpenings = state.ContainerOpenings,
            NestBuildings = CaptureNestBuildings(Nearby),
            NestMeshes = FilterToArray(NestBuildings.Meshes(), m => Nearby(m.Position)),
            NestBuildingsRevision = NestBuildings.Revision,
            Ruins = FilterToArray(Fixtures.PublishedRuins(), r => Nearby(r.Building.Position)),
            RuinsRevision = Fixtures.RuinsRevision,
            EmptiedHouses = FilterToArray(Fixtures.PublishedEmptied(), b => Nearby(b.Position)),
            EmptiedHousesRevision = Fixtures.EmptiedRevision,
            Dummies = CaptureDummies(Nearby, Manage),
            Seats = CaptureSeats(Nearby, Manage),
            GroundItems = GroundItems.Visible(anchors, rules.Radius, Nearby),
            GroundItemsRevision = GroundItems.Revision,
            Doors = doorStates,
            DoorPicks = doors,
            DoorGroupRevisions = doorGroupRevisions,
            Beds = FilterToArray(Fixtures.BedSpots, b => Nearby(b.Position) || Manage(b.Owner)),
            Containers = containers,
            TheftContainers = activeFaction is null || containers.Length == 0
                ? FrozenSet<string>.Empty
                : Crime.CrimeSystem.TheftContainers(this, activeFaction.Faction, containers, player),
            Cages = CaptureCages(visible, Nearby, Manage),
            OwnedTownBuildings = playable.Where(m => Manage(m.Key)).SelectMany(m => Fixtures.OwnedProperties(m.Key)).ToHashSet(StringComparer.Ordinal),
            Machines = machines,
            CraftStations = CaptureCraftStations(machines, managedMachines, player, state.Faction),
            WorkSites = workSites,
            MachinesVersion = Machines.Version,
            Research = activeFaction?.Research ?? ResearchSnapshot.Empty,
            UnlockedBuildings = activeFaction is not null ? Factions.Find(activeFaction.Faction)!.Research.Unlocked.ToHashSet(StringComparer.Ordinal) : FrozenSet<string>.Empty,
            Outposts = _production is null ? [] : FilterToArray(_production.OutpostView(this), o => Manage(o.Owner)),
            OwnedTowns = _production is null || activeFaction is null ? [] : player.OpenFactions.Keys.Append(activeFaction.Faction)
                .SelectMany(owner => _production.OwnedTownsView(this, owner)).DistinctBy(t => t.Number).ToArray(),
            Smiths = CaptureSmiths(managedMachines),
            Crafts = CaptureCrafts(managedMachines),
        };
        if (state.InspectedBuilding is { } inspected && (buildings.Any(b => b.Id == inspected) || doors.Any(d => d.Building == inspected)
            || workSites.Any(s => s.Id == inspected) || machines.Any(m => m.Site == inspected)
            || snapshot.Beds.Any(b => b.Id == inspected) || snapshot.Cages.Any(c => c.Id == inspected) || snapshot.Containers.Any(c => c.Id == inspected)
            || snapshot.Seats.Any(s => s.Id == inspected) || snapshot.Dummies.Any(d => d.Id == inspected)
            || _production?.LevelBuildingPosition(this, inspected) is { } levelPosition && Nearby(levelPosition)))
        {
            int owner = Buildings.Find(inspected)?.Owner ?? Fixtures.Find(inspected)?.Owner ?? Fixtures.PropertyOwner(inspected)
                ?? Fixtures.OfBuilding(inspected).FirstOrDefault()?.Owner ?? -1;
            int viewer = player.OpenFactions.ContainsKey(owner) ? owner : state.Faction;
            snapshot = snapshot with
            {
                InspectedRichness = _production?.RichnessOf(this, inspected),
                InspectedLevelPower = _production?.LevelPowerOf(this, inspected),
                InspectedTownMachine = InspectedTownMachineFor(inspected, machines),
                InspectedOwnMachine = _production?.OwnTownMachineOf(this, inspected, viewer) is { } ownSite
                    && machines.FirstOrDefault(machine => machine.Site == ownSite) is { ControlRevision: not 0 } ? ownSite : null,
                InspectedTurret = SystemOf<Meitou.Simulation.Combat.CombatSystem>()?.TurretPanelOf(this, inspected),
            };
            var detail = SystemOf<Locks.BedSystem>()?.DetailOf(this, inspected, viewer) ?? Fixtures.DetailOf(inspected, viewer);
            if (detail is not null) snapshot = snapshot with
            {
                InspectedBuilding = detail with
                { Owned = Manage(owner) }
            };
        }
        var catalogue = CaptureFactionCatalogue(state, playable.Select(m => m.Key), snapshot);
        for (int i = 0; i < factions.Length; i++)
        {
            var standings = new List<FactionStandingView>(catalogue.Count);
            for (int j = 0; j < catalogue.Count; j++)
                if (DescribeStanding(factions[i].Faction, catalogue[j].Faction) is { } standing) standings.Add(standing);
            factions[i] = factions[i] with { Standings = standings.Count == 0 ? [] : standings.ToArray() };
        }
        return new(connection.World, connection.Player, connection.Generation, 0, GameHours, snapshot, roles.ToArray(), factions)
        {
            ObservationAnchors = anchors,
            FarPresentation = farPresentation,
            AuthorityRules = GameplayRules.Capture(this),
            ActiveFaction = activeFaction?.Faction ?? -1,
            Prospected = state.Prospected,
            SimulationStepSeconds = TickSeconds,
            Events = _presentationEvents.Capture(connection.Player,
                farPresentation is { Count: > 0 } ? visible.Except(farPresentation).ToHashSet() : visible, Nearby),
            Messages = state.Messages.Capture(),
            FactionCatalogue = catalogue,
            WeatherEffects = Weather is IWeatherPresentationSource effects ? new(effects.CaptureEffects().Nodes.Where(VisibleEffect).ToArray())
                    : Weather is null ? Meitou.Data.Particles.WeatherEffectFrame.Empty : null,
            Weather = Weather is IWeatherPresentationSource source ? source.CaptureWeather() : Weather is null
                    ? new WeatherFrame(WeatherTime.FromHours(GameHours), []) { Enabled = false } : null
        };
    }

    /// <summary>
    /// Filters a list into an array without LINQ enumerator or closure overhead, returning <c>[]</c> when empty.
    /// </summary>
    static T[] FilterToArray<T>(IReadOnlyList<T> source, Func<T, bool> predicate)
    {
        if (source.Count == 0) return [];
        List<T>? list = null;
        for (int i = 0; i < source.Count; i++)
        {
            var item = source[i];
            if (predicate(item)) (list ??= []).Add(item);
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Captures visible or managed buildings in a single pass with one lookup per matched building.
    /// </summary>
    Construction.BuildingSnapshot[] CaptureBuildings(Func<Vector3, bool> nearby, Func<int, bool> manage)
    {
        var published = Buildings.Published(BuildingRevision);
        if (published.Count == 0) return [];
        List<Construction.BuildingSnapshot>? result = null;
        for (int i = 0; i < published.Count; i++)
        {
            var b = published[i];
            bool managed = manage(b.Owner);
            if (!managed && !nearby(b.Position)) continue;
            var live = Buildings.Find(b.Id);
            var trimmed = managed ? b : b with { Materials = [] };
            (result ??= []).Add(trimmed with
            {
                AuthorityFaction = Construction.ConstructionSystem.Root(Buildings, live)?.Owner ?? -1,
                OutpostNumber = managed ? live!.Town : 0,
            });
        }

        return result is null ? [] : result.ToArray();
    }

    /// <summary>
    /// Collects machine site keys managed by the player; returns null when no machines are managed.
    /// </summary>
    HashSet<string>? CollectManagedMachines(Func<int, bool> manage)
    {
        HashSet<string>? managed = null;
        foreach (var machine in Machines.All)
            if (manage(_production!.StorageOwner(this, machine.Site)))
                (managed ??= new(StringComparer.Ordinal)).Add(machine.Site);
        return managed;
    }

    /// <summary>
    /// Captures visible, managed, and open machines in a single pass without intermediate arrays.
    /// </summary>
    MachineSnapshot[] CaptureMachines(PlayerId recipient, PlayerState state, HashSet<string>? managedMachines,
        MachineSnapshot? openContainer, Items.MachineContainerSession? openMachine, Func<Vector3, bool> nearby)
    {
        if (_production is null) return openContainer is null ? [] : [openContainer];

        List<MachineSnapshot>? list = null;
        foreach (var machine in Machines.All)
        {
            if (machine.Site == openContainer?.Site) continue;
            bool isOpen = machine == openMachine?.Machine;
            bool managed = managedMachines?.Contains(machine.Site) == true;
            if (!isOpen && !managed && !nearby(machine.Position)) continue;

            var ordered = isOpen ? openMachine : null;
            var view = PublishMachineFor(recipient, machine, managed, ordered is not null || state.ShownMachines.Contains(machine.Site));
            if (ordered is not null) view = view with { ContainerOpener = ordered.Actor, ContainerSessionId = ordered.Id };
            if (!view.IsContainer) view = view with { AuthorityFaction = _production.StorageOwner(this, view.Site) };
            (list ??= []).Add(view);
        }

        if (openContainer is not null)
        {
            var finalOpen = openContainer.IsContainer ? openContainer
                : openContainer with { AuthorityFaction = _production.StorageOwner(this, openContainer.Site) };
            (list ??= []).Add(finalOpen);
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Projects door states and group revisions directly from the visible door picks without scanning all world doors.
    /// </summary>
    (IReadOnlyDictionary<(string Building, int Door), Locks.DoorView> States, IReadOnlyDictionary<string, ulong> Revisions) CaptureDoors(Locks.DoorPick[] doors)
    {
        if (doors.Length == 0)
            return (FrozenDictionary<(string Building, int Door), Locks.DoorView>.Empty, FrozenDictionary<string, ulong>.Empty);

        var published = Fixtures.PublishedDoors();
        var states = new Dictionary<(string Building, int Door), Locks.DoorView>(doors.Length);
        var revisions = new Dictionary<string, ulong>(StringComparer.Ordinal);
        for (int i = 0; i < doors.Length; i++)
        {
            var door = doors[i];
            var key = (door.Building, door.Door);
            if (published.TryGetValue(key, out var view)) states[key] = view;
            if (!revisions.ContainsKey(door.Building)) revisions[door.Building] = Fixtures.DoorGroupRevision(door.Building);
        }

        return (states, revisions);
    }

    /// <summary>
    /// Builds character verb facts for the selected lead without LINQ allocations.
    /// </summary>
    CharacterVerbView[] CaptureVerbs(CharacterId lead, CharacterSnapshot[] characters, int faction)
    {
        if (lead.IsNone || characters.Length == 0) return [];
        List<CharacterVerbView>? result = null;
        for (int i = 0; i < characters.Length; i++)
            if (VerbFactsOf(lead, characters[i].Id, faction) is { } facts) (result ??= []).Add(new(characters[i].Id, facts));
        return result is null ? [] : result.ToArray();
    }

    /// <summary>
    /// Captures nearby projectiles and redacts non-visible shooter identities.
    /// </summary>
    ProjectileSnapshot[] CaptureProjectiles(HashSet<CharacterId> visible, Func<Vector3, bool> nearby)
    {
        var source = _projectiles?.PublishProjectiles();
        if (source is null || source.Count == 0) return [];
        List<ProjectileSnapshot>? list = null;
        for (int i = 0; i < source.Count; i++)
        {
            var p = source[i];
            if (!nearby(p.Position)) continue;
            (list ??= []).Add(visible.Contains(p.Shooter) ? p : p with { Shooter = CharacterId.None });
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Captures nearby nest buildings with private construction materials stripped.
    /// </summary>
    Construction.BuildingSnapshot[] CaptureNestBuildings(Func<Vector3, bool> nearby)
    {
        var source = NestBuildings.Published();
        if (source.Count == 0) return [];
        List<Construction.BuildingSnapshot>? list = null;
        for (int i = 0; i < source.Count; i++)
            if (nearby(source[i].Position)) (list ??= []).Add(source[i] with { Materials = [] });
        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Captures visible or managed training dummies with current site revisions.
    /// </summary>
    Locks.TrainingSpot[] CaptureDummies(Func<Vector3, bool> nearby, Func<int, bool> manage)
    {
        var source = Fixtures.TrainingSpots;
        if (source.Count == 0) return [];
        List<Locks.TrainingSpot>? list = null;
        for (int i = 0; i < source.Count; i++)
        {
            var d = source[i];
            if (!nearby(d.Position) && !manage(d.Owner)) continue;
            ulong rev = _production?.WorkSiteRevision(this, d.Id) ?? 0;
            (list ??= []).Add(d.SiteRevision == rev ? d : d with { SiteRevision = rev });
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Captures visible or managed seats with current site revisions.
    /// </summary>
    Locks.SeatSpot[] CaptureSeats(Func<Vector3, bool> nearby, Func<int, bool> manage)
    {
        var source = Fixtures.SeatSpots;
        if (source.Count == 0) return [];
        List<Locks.SeatSpot>? list = null;
        for (int i = 0; i < source.Count; i++)
        {
            var s = source[i];
            if (!nearby(s.Position) && !manage(s.Owner)) continue;
            ulong rev = _production?.WorkSiteRevision(this, s.Id) ?? 0;
            (list ??= []).Add(s.SiteRevision == rev ? s : s with { SiteRevision = rev });
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Captures visible or managed cages while redacting occupants outside the recipient's view.
    /// </summary>
    Locks.CageSpot[] CaptureCages(HashSet<CharacterId> visible, Func<Vector3, bool> nearby, Func<int, bool> manage)
    {
        var source = Fixtures.CageSpots(Characters);
        if (source.Count == 0) return [];
        List<Locks.CageSpot>? list = null;
        for (int i = 0; i < source.Count; i++)
        {
            var c = source[i];
            if (!nearby(c.Position) && !manage(c.Owner)) continue;
            (list ??= []).Add(c.Occupant.IsNone || visible.Contains(c.Occupant) ? c : c with { Occupant = CharacterId.None });
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Captures crafting station summaries for managed machines.
    /// </summary>
    CraftStationView[] CaptureCraftStations(MachineSnapshot[] machines, HashSet<string>? managedMachines, WorldPlayer player, int faction)
    {
        if (managedMachines is null || machines.Length == 0) return [];
        List<CraftStationView>? list = null;
        for (int i = 0; i < machines.Length; i++)
        {
            var m = machines[i];
            if (m.Craft is null || !managedMachines.Contains(m.Site)) continue;
            int owner = player.OpenFactions.ContainsKey(m.AuthorityFaction) ? m.AuthorityFaction : faction;
            if (_production!.CraftStationOf(this, Machines.Find(m.Site)!, owner) is { } station) (list ??= []).Add(station);
        }

        return list is null ? [] : list.ToArray();
    }

    /// <summary>
    /// Filters smith views to managed machines without scanning when none are managed.
    /// </summary>
    IReadOnlyDictionary<string, CraftSmithView> CaptureSmiths(HashSet<string>? managedMachines)
    {
        if (managedMachines is null || _production is null) return FrozenDictionary<string, CraftSmithView>.Empty;
        var all = _production.SmithsView(this);
        if (all.Count == 0) return FrozenDictionary<string, CraftSmithView>.Empty;
        var result = new Dictionary<string, CraftSmithView>(StringComparer.Ordinal);
        foreach (var pair in all)
            if (managedMachines.Contains(pair.Key)) result[pair.Key] = pair.Value;
        return result;
    }

    /// <summary>
    /// Filters craft option lists to managed machines without scanning when none are managed.
    /// </summary>
    IReadOnlyDictionary<string, IReadOnlyList<CraftOptionView>> CaptureCrafts(HashSet<string>? managedMachines)
    {
        if (managedMachines is null || _production is null) return FrozenDictionary<string, IReadOnlyList<CraftOptionView>>.Empty;
        var all = _production.CraftsView(this);
        if (all.Count == 0) return FrozenDictionary<string, IReadOnlyList<CraftOptionView>>.Empty;
        var result = new Dictionary<string, IReadOnlyList<CraftOptionView>>(StringComparer.Ordinal);
        foreach (var pair in all)
            if (managedMachines.Contains(pair.Key)) result[pair.Key] = pair.Value.ToArray();
        return result;
    }

    /// <summary>
    /// Shared visuals reveal only published characters, nearby points and buildings whose position is already observable.
    /// </summary>
    ModVisualSnapshot CaptureModVisuals(IReadOnlySet<CharacterId> visible, Func<Vector3, bool> nearby)
    {
        var visuals = ModVisuals.Capture(this);
        if (visuals.Effects.Length == 0 && visuals.Glows.Length == 0 && visuals.Trails.Length == 0) return visuals;
        var projectiles = (_projectiles?.PublishProjectiles() ?? []).Where(projectile => nearby(projectile.Position))
            .Select(projectile => projectile.Id).ToHashSet();
        return new(visuals.Effects.Where(effect => Visible(effect.Anchor)).ToArray(),
            visuals.Glows.Where(glow => visible.Contains(glow.Target.On)).ToArray())
        {
            Trails = visuals.Trails.Where(trail => Visible(trail.Anchor)).ToArray(),
            Audio = visuals.Audio,
        };

        bool Visible(Meitou.Modding.EffectAnchor anchor)
        {
            if (anchor.Kind is Meitou.Modding.EffectAnchorKind.Bone or Meitou.Modding.EffectAnchorKind.Weapon)
                return visible.Contains(anchor.Character);
            if (anchor.Kind is Meitou.Modding.EffectAnchorKind.Point or Meitou.Modding.EffectAnchorKind.Tracked) return nearby(anchor.Offset);
            if (anchor.Kind == Meitou.Modding.EffectAnchorKind.Projectile) return projectiles.Contains(anchor.ProjectileId);
            if (anchor.Kind != Meitou.Modding.EffectAnchorKind.Building || anchor.Name is not { } name) return false;
            Vector3? at = Buildings.Find(name)?.Position ?? Fixtures.Find(name)?.Position
                ?? NestBuildings.Published().FirstOrDefault(building => building.Id == name)?.Position
                ?? _production?.LevelBuildingPosition(this, name);
            return at is { } position && nearby(position);
        }
    }

    /// <summary>
    /// An outpost outside the observed circle can still change its foliage. Disclose its placement only while its influence reaches that circle
    /// and any requested zones, using the same level-town reach and mesh margin as navigation.
    /// </summary>
    IReadOnlyList<FoliageTown> CaptureFoliageOutposts(PopulationData? population, List<Vector3> anchors,
        float radius, IReadOnlySet<ZoneCoordinate>? zones, Func<int, bool> manage)
    {
        if (Buildings.Towns.Count == 0) return [];

        float range = population is null ? 2000 : FoliageWorld.OutpostRange(population.Db);
        float levelRange = population?.LevelFoliageRange ?? 0;
        var geometry = new Navigation.PlayerFoliageTowns([], levelRange);
        double reach = radius + (double)Math.Max(range, levelRange) + Navigation.PlayerFoliageTowns.MeshPad;
        float radiusSquared = (float)Math.Min(float.MaxValue, reach * reach);
        return PublishFoliageOutposts(population, Observed);

        bool Observed(Construction.PlayerTown outpost)
        {
            if (manage(outpost.Owner)) return true;
            if (!InsideObservation(outpost.Position, null, anchors, radiusSquared)) return false;
            var town = new FoliageTown(new(outpost.Position.X, outpost.Position.Z), range);
            return zones is null || zones.Any(Affects);

            bool Affects(ZoneCoordinate zone)
            {
                var (min, max) = Navigation.PlayerFoliageTowns.Box(zone);
                return geometry.Affects(town, min, max, Navigation.PlayerFoliageTowns.MeshPad);
            }
        }
    }

    /// <summary>
    /// Keeps disclosed head targets exact. A target outside the observation area supplies only the visible head bearing, with no true distance.
    /// </summary>
    static Vector3? ProjectLookTarget(CharacterSnapshot character, Func<Vector3, bool> nearby)
    {
        if (character.LookAt is not { } target || nearby(target)) return character.LookAt;
        var direction = new Vector2(target.X - character.Position.X, target.Z - character.Position.Z);
        if (direction.LengthSquared() <= 1e-6f) return character.Position;

        direction = Vector2.Normalize(direction) * 64;
        return character.Position + new Vector3(direction.X, 0, direction.Y);
    }

    // Public character fields are opt-in. Adding a private field to the local snapshot never exposes it here.
    static CharacterSnapshot PublicCharacter(CharacterSnapshot c, bool looting) => new(c.Id, c.Appearance, c.Position, c.Yaw, c.Animations)
    {
        ItemGrid = looting ? c.ItemGrid : null,
        ClosedSlots = looting ? c.ClosedSlots : [],
        Prison = c.Prison,
        NoLootGuilt = c.NoLootGuilt,
        DrawYaw = c.DrawYaw,
        UpperBodyTechniques = c.UpperBodyTechniques,
        RecordId = c.RecordId,
        LastingId = c.LastingId,
        TagHeight = c.TagHeight,
        DrawDistanceScale = c.DrawDistanceScale,
        Knockdown = c.Knockdown,
        IsDiplomat = c.IsDiplomat,
        Down = c.Down,
        Conscious = c.Conscious,
        Standing = c.Standing,
        Animal = c.Animal,
        CanBeShackled = c.CanBeShackled,
        ShacklesLocked = c.ShacklesLocked,
        Faction = c.Faction,
        Name = c.Name,
        IsTrader = c.IsTrader,
        Inspected = c.Inspected,
        Skills = c.Inspected ? c.Skills : null,
        AllSkills = c.Inspected ? c.AllSkills : [],
        SkillXpMultipliers = c.Inspected ? c.SkillXpMultipliers : [],
        Hud = c.Inspected ? c.Hud : null,
        Meters = c.Inspected ? c.Meters : [],
        Effects = c.Inspected ? c.Effects : [],
        HealthParts = c.Inspected ? c.HealthParts : [],
        Bounties = c.Inspected ? c.Bounties : [],
        Slave = c.Inspected ? c.Slave : null,
        Disguise = c.Inspected ? c.Disguise : null,
        Status = c.Inspected ? c.Status : null,
        KidnapVictim = c.Inspected && c.KidnapVictim,
        Activity = c.Inspected ? c.Activity : null,
        RangedLine = c.Inspected ? c.RangedLine : null,
        BedRecoveryRate = c.Inspected ? c.BedRecoveryRate : null,
        WeatherNotice = c.Inspected ? c.WeatherNotice : WeatherNotice.None,
        WeatherNoticeProtection = c.Inspected ? c.WeatherNoticeProtection : 0,
        Orders = c.Inspected ? c.Orders & CharacterOrders.Block : CharacterOrders.None,
        WeaponDrawn = c.WeaponDrawn,
        RangedDrawn = c.RangedDrawn,
        BackDrawn = c.BackDrawn,
        CrossbowShots = c.CrossbowShots,
        StuckBolts = c.StuckBolts,
        HasFlies = c.HasFlies,
        Build = c.Build,
        LimbBits = c.LimbBits,
        BloodAmounts = c.BloodAmounts,
        CarriedBy = c.CarriedBy,
        Carrying = c.Carrying,
        Carry = c.Carry,
        HeldBy = c.HeldBy,
        Lean = c.Lean,
        Anchor = c.Anchor,
        HeldTool = c.HeldTool,
        WorkEvents = c.WorkEvents,
        Bar = c.Bar,
        LookAt = c.LookAt,
        BoneMeshes = c.BoneMeshes,
        Scale = c.Scale,
        Task = c.Task,
        Body = c.Body is { } body ? body with { MedicJob = false, RescueJob = false } : null,
        InBed = c.InBed,
        Imprisoned = c.Imprisoned,
        StayingLow = c.StayingLow,
        InCombat = c.InCombat,
        Attacking = c.Attacking,
        Engineering = c.Engineering,
        CombatMode = c.CombatMode,
        Asleep = c.Asleep,
        Shackled = c.Shackled,
        PortraitSerial = c.PortraitSerial,
        Ragdoll = c.Ragdoll,
    };

    /// <summary>
    /// The selected town machine's recipient-scoped view. A turret also shows public stats before it has a machine.
    /// </summary>
    MachineSnapshot? InspectedTownMachineFor(string site, IReadOnlyList<MachineSnapshot> machines)
    {
        if (_production?.TownMachineOf(this, site) is not { } inspected) return null;

        var machine = machines.FirstOrDefault(m => m.Site == site);
        if (inspected.Panel != MachinePanel.Turret) return machine;

        return (machine ?? PublicMachine(inspected)) with
        {
            Panel = inspected.Panel,
            Function = inspected.Function,
            OutputValue = inspected.OutputValue,
            Research = inspected.Research,
            Efficiency = inspected.Efficiency,
        };
    }

    /// <summary>
    /// Work revisions identify visible machines. Storage items additionally require this recipient's shown window and current stock access;
    /// controls still require asset permission, independently of whether the window is shown.
    /// </summary>
    MachineSnapshot PublishMachineFor(PlayerId recipient, Machine machine, bool managed, bool shown)
    {
        var production = _production!;
        bool stock = managed || production.CanInspectStock(this, recipient, machine.Site);
        ulong storage = shown && stock ? MachineRevision(machine) : 0;
        var view = machine.View.ViewOf(machine, production.Items, shown: stock && shown, storageRevision: storage, world: this);
        return (stock ? view : PublicMachine(view)) with
        {
            StorageRevision = storage,
            ControlRevision = managed ? MachineControlRevision(machine) : 0,
            SiteRevision = production.WorkSiteRevision(this, machine.Site),
        };
    }

    /// <summary>
    /// A visible machine without its private stock or controls.
    /// </summary>
    internal static MachineSnapshot PublicMachine(MachineSnapshot m) => new(m.Site, m.Record, [], null, null, m.Farm, m.Status, 0, 0)
    {
        Sound = m.Sound,
        Rotation = m.Rotation,
        Wind = m.Wind,
        Broken = m.Broken,
        StorageSize = m.StorageSize,
        SiteRevision = m.SiteRevision,
        AuthorityFaction = m.AuthorityFaction,
    };
}
