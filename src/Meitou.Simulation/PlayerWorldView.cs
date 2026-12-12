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
    internal PlayerWorldView CapturePlayerView(AuthorityConnection connection, PlayerViewRequest request, PlayerObservationRules rules)
    {
        FlushPostedSounds();
        rules.Validate();
        if (request.Zones is { Count: > 256 } || request.Zones?.Any(z => !z.IsInsideGrid) == true)
            throw new ArgumentException("Invalid observation zone filter.", nameof(request));
        var zones = request.Zones?.ToHashSet();
        var population = SystemOf<PopulationSystem>()?.Data;
        var player = Players.Find(connection.Player)!;
        var state = player.State;
        var owned = new HashSet<CharacterId>();
        var roles = new List<PlayerRoleView>();
        var anchors = new List<Vector3>();
        var partyAnchors = Parties.Members(connection.Player).Length == 0 ? null : new List<Vector3>();
        foreach (var grant in Players.KnownRoles(connection.Player))
        {
            bool loaded = Entities.TryResolve(grant.Entity, out var id);
            var cold = loaded ? Characters.Cold(id.Slot) : null;
            bool available = Players.Validate(grant) && Players.CanControl(connection.Player, id);
            var location = Players.LocateRole(connection.Player, grant.Entity);
            roles.Add(new(grant.Entity, id, grant.Faction, grant.Revision, available, location?.Availability == PlayerRoleAvailability.Dead)
            { Availability = location?.Availability ?? PlayerRoleAvailability.Unavailable });
            if (cold is not null && cold.Faction == grant.Faction && player.IsMember(grant.Faction)) owned.Add(id);
            if (partyAnchors is not null && ObservationAnchor(grant) is { } partyAnchor) partyAnchors.Add(partyAnchor);
            if (!available) continue;
            // Captivity/unconsciousness does not create a new spawn or disable the owner's observation.
            if (ObservationAnchor(grant) is { } anchor) anchors.Add(anchor);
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
        bool Include(int slot) => owned.Contains(Characters.IdOf(slot)) || Nearby(Characters.Current[slot].Position) || TeammateNearby(slot);
        var loot = SystemOf<Carrying.CarrySystem>()?.OpenLoot(this, connection.Player);
        var trade = _trades?.PublishTrade(this, connection.Player);
        // A cached interaction view may predate a grant revocation. Never publish it using identity alone.
        if (trade is not null && !Players.CanControl(connection.Player, trade.Customer)) trade = null;
        var characters = PublishCharacters(state, Include, id => owned.Contains(id) || loot?.Body == id, fullDetails: true, recipient: connection.Player, trade: trade);
        var visible = characters.Select(c => c.Id).ToHashSet();
        for (int i = 0; i < characters.Length; i++)
        {
            var character = characters[i];
            if (!owned.Contains(character.Id)) character = PublicCharacter(character) with
            {
                ItemGrid = loot?.Body == character.Id ? character.ItemGrid : null,
                ClosedSlots = loot?.Body == character.Id ? character.ClosedSlots : [],
                Prison = character.Prison,
                NoLootGuilt = character.NoLootGuilt,
                StealthKoChance = character.StealthKoChance,
                KidnapChance = character.KidnapChance,
            };
            characters[i] = character with
            {
                LookAt = ProjectLookTarget(character, Nearby),
                CarriedBy = visible.Contains(character.CarriedBy) ? character.CarriedBy : CharacterId.None,
                Carrying = visible.Contains(character.Carrying) ? character.Carrying : CharacterId.None,
                Anchor = character.Anchor is { } anchor && visible.Contains(anchor.Carrier) ? anchor : null,
                Threatened = player.IsMember(character.Faction) && character.Threatened,
                WantsToTalk = Characters.Cold(character.Id.Slot) is { IsPlayer: false } && Players.ControlOf(character.Id) is null &&
                    _dialogues?.HasInterrupt(character.Id, connection.Player) == true,
                Controller = Players.ControlOf(character.Id)?.Player,
            };
        }
        var factions = player.Memberships.Select(member =>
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
                IndependentSquads = SquadManagement.PlayerSquads(this, member.Key).Where(s => s.Independent)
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
        var buildings = Buildings.Published(BuildingRevision).Where(b => Nearby(b.Position) || Manage(b.Owner))
            .Select(b => (Manage(b.Owner) || Parties.Assets.Find(connection.Player, b.Id) is { } grant
                && (grant.Rights & (SiteRight.Build | SiteRight.Repair)) != 0 ? b : b with { Materials = [] }) with
            {
                AuthorityFaction = Construction.ConstructionSystem.Root(Buildings, Buildings.Find(b.Id))?.Owner ?? -1,
                OutpostNumber = Manage(b.Owner) ? Buildings.Find(b.Id)!.Town : 0
            }).ToArray();
        var workSites = _production?.WorkSites(this, anchors, rules.Radius, Nearby) ?? [];
        var managedMachines = _production is null ? [] : Machines.All.Where(m => Manage(_production.StorageOwner(this, m.Site)))
            .Select(m => m.Site).ToHashSet(StringComparer.Ordinal);
        var machines = _production is null ? [] : Machines.All.Where(m => managedMachines.Contains(m.Site) || Nearby(m.Position))
            .Select(m => PublishMachineFor(connection.Player, m, managedMachines.Contains(m.Site), state.ShownMachines.Contains(m.Site))).ToArray();
        var openContainer = PublishContainer(connection.Player);
        if (openContainer is not null && (!visible.Contains(openContainer.ContainerOpener)
            || !Players.CanControl(connection.Player, openContainer.ContainerOpener))) openContainer = null;
        if (openContainer is not null)
        {
            if (!state.ShownMachines.Contains(openContainer.Site)) openContainer = openContainer with
            {
                StorageSize = openContainer.StorageSize,
                StorageEmpty = openContainer.StorageEmpty,
                Storage = null,
                StorageRevision = 0,
            };
            machines = [.. machines.Where(m => m.Site != openContainer.Site), openContainer];
        }
        machines = machines.Select(m => m with { AuthorityFaction = _production?.StorageOwner(this, m.Site) ?? -1 }).ToArray();
        var doors = Fixtures.DoorPicks.Where(d => Nearby(d.Position) || Manage(d.Owner)).ToArray();
        var doorKeys = doors.Select(d => (d.Building, d.Door)).ToHashSet();
        var activeFaction = factions.FirstOrDefault(f => f.Faction == state.Faction);
        var conversation = _dialogues?.PublishConversation(this, connection.Player);
        if (conversation is not null && !Players.CanControl(connection.Player, conversation.Player)) conversation = null;
        var characterTrade = _dialogues?.PublishCharacterTrade(this, connection.Player);
        if (characterTrade is not null && !Players.CanControl(connection.Player, characterTrade.Player)) characterTrade = null;
        var dialogueRequest = _dialogues?.PublishRequest(this, connection.Player);
        if (dialogueRequest is not null && !Players.CanControl(connection.Player, dialogueRequest.Player)) dialogueRequest = null;
        var lead = state.Selection.LastOrDefault(id => owned.Contains(id) && visible.Contains(id), CharacterId.None);
        var verbs = lead.IsNone ? [] : characters.Select(c => VerbFactsOf(lead, c.Id, state.Faction) is { } facts ? new CharacterVerbView(c.Id, facts) : null)
            .OfType<CharacterVerbView>().ToArray();
        var arrival = _dialogues?.ArrivalResultFor(connection.Player) ?? default;
        var foliageOutposts = CaptureFoliageOutposts(population, anchors, rules.Radius, zones, Manage);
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
            ContainerOpener = openContainer?.ContainerOpener ?? CharacterId.None,
            Held = state.Held is { ControlGrant: { } heldGrant } held && heldGrant.Player == connection.Player && Players.Validate(heldGrant)
                && (held.SourceControl is not { } sourceGrant || Players.Validate(sourceGrant))
                ? Items.HeldItemView.Of(held) : null,
            HeldSerial = state.HeldSerial,
            PlayerTrade = PlayerTrades.Publish(this, connection.Player),
            Party = Parties.Publish(this, connection.Player, visible),
            Projectiles = (_projectiles?.PublishProjectiles() ?? []).Where(p => Nearby(p.Position)).Select(p => p with { Shooter = visible.Contains(p.Shooter) ? p.Shooter : CharacterId.None }).ToArray(),
            Speech = PublishSpeech(connection.Player).Where(s => visible.Contains(s.Speaker)).ToArray(),
            Towns = state.Towns.ToArray(),
            Camps = state.Camps.ToArray(),
            KnownFactions = state.KnownFactions.ToHashSet(),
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
            CarrierFloors = CarrierSpaces.Floors.Count == 0 ? [] : CarrierSpaces.Floors.Where(VisibleCarrierFloor).ToArray(),
            TerrainPatches = Terrain.Patches,
            MapPatches = Maps.Patches,
            ContainerSections = Items.ContainerSections.Published(this, state,
                (siteKey, fixture) => Nearby(fixture.Position) || Manage(fixture.Owner)
                    || owned.Any(c => Characters.TryResolveNext(c, out int s) && Items.ContainerSources.Reaches(this, s, siteKey))),
            OpenContainer = openContainer?.Site ?? (state.OpenContainer is { } openSite && Items.ContainerAccess.WindowCurrent(this, state)
                && machines.Any(m => m.Site == openSite) ? openSite : null),
            ContainerOpenings = state.ContainerOpenings,
            NestBuildings = NestBuildings.Published().Where(b => Nearby(b.Position)).Select(b => b with { Materials = [] }).ToArray(),
            NestMeshes = NestBuildings.Meshes().Where(m => Nearby(m.Position)).ToArray(),
            NestBuildingsRevision = NestBuildings.Revision,
            Ruins = Fixtures.PublishedRuins().Where(r => Nearby(r.Building.Position)).ToArray(),
            RuinsRevision = Fixtures.RuinsRevision,
            EmptiedHouses = Fixtures.PublishedEmptied().Where(b => Nearby(b.Position)).ToArray(),
            EmptiedHousesRevision = Fixtures.EmptiedRevision,
            Dummies = Fixtures.TrainingSpots.Where(d => Nearby(d.Position) || Manage(d.Owner)).Select(d => d with { SiteRevision = _production?.WorkSiteRevision(this, d.Id) ?? 0 }).ToArray(),
            Seats = Fixtures.SeatSpots.Where(d => Nearby(d.Position) || Manage(d.Owner)).Select(d => d with { SiteRevision = _production?.WorkSiteRevision(this, d.Id) ?? 0 }).ToArray(),
            GroundItems = GroundItems.Published().Where(g => Nearby(g.Position)).ToArray(),
            GroundItemsRevision = GroundItems.Revision,
            Doors = Fixtures.PublishedDoors().Where(p => doorKeys.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value),
            DoorPicks = doors,
            DoorGroupRevisions = doors.Select(d => d.Building).Distinct().ToDictionary(b => b, Fixtures.DoorGroupRevision, StringComparer.Ordinal),
            Beds = Fixtures.BedSpots.Where(b => Nearby(b.Position) || Manage(b.Owner)).ToArray(),
            Containers = Fixtures.ContainerSpots.Where(c => Nearby(c.Position) || Manage(c.Owner)).ToArray(),
            TheftContainers = activeFaction is not null
                ? System.Collections.Frozen.FrozenSet.ToFrozenSet(
                    Crime.CrimeSystem.TheftContainers(this, activeFaction.Faction)
                        .Where(id => Fixtures.Find(id) is { } box && (Nearby(box.Position) || Manage(box.Owner))),
                    StringComparer.Ordinal)
                : System.Collections.Frozen.FrozenSet<string>.Empty,
            Cages = Fixtures.CageSpots(Characters).Where(c => Nearby(c.Position) || Manage(c.Owner))
                .Select(c => c with { Occupant = visible.Contains(c.Occupant) ? c.Occupant : CharacterId.None }).ToArray(),
            OwnedTownBuildings = player.Memberships.Where(m => Manage(m.Key)).SelectMany(m => Fixtures.OwnedProperties(m.Key)).ToHashSet(StringComparer.Ordinal),
            Machines = machines,
            CraftStations = (_production?.CraftStationsView(this, state.Faction) ?? [])
                .Where(station => managedMachines.Contains(station.Site))
                .Concat(machines.Where(m => m.Craft is not null && m.ControlRevision != 0 && !managedMachines.Contains(m.Site))
                    .Select(m => new CraftStationView(m.Site, Buildings.Find(m.Site)!.Name))).ToArray(),
            WorkSites = workSites,
            MachinesVersion = Machines.Version,
            Research = activeFaction?.Research ?? ResearchSnapshot.Empty,
            UnlockedBuildings = activeFaction is not null ? Factions.Find(activeFaction.Faction)!.Research.Unlocked.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(),
            Outposts = (_production?.OutpostView(this) ?? []).Where(o => Manage(o.Owner)).ToArray(),
            OwnedTowns = activeFaction is not null ? (_production?.OwnedTownsView(this, activeFaction.Faction) ?? []) : [],
            Smiths = (_production?.SmithsView(this) ?? new Dictionary<string, CraftSmithView>())
                .Where(p => managedMachines.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Crafts = (_production?.CraftsView(this) ?? new Dictionary<string, IReadOnlyList<CraftOptionView>>())
                .Where(p => managedMachines.Contains(p.Key)).ToDictionary(p => p.Key, p => (IReadOnlyList<CraftOptionView>)p.Value.ToArray(), StringComparer.Ordinal),
        };
        if (state.InspectedBuilding is { } inspected && (buildings.Any(b => b.Id == inspected) || doors.Any(d => d.Building == inspected)
            || workSites.Any(s => s.Id == inspected) || machines.Any(m => m.Site == inspected)
            || snapshot.Beds.Any(b => b.Id == inspected) || snapshot.Cages.Any(c => c.Id == inspected) || snapshot.Containers.Any(c => c.Id == inspected)
            || snapshot.Seats.Any(s => s.Id == inspected) || snapshot.Dummies.Any(d => d.Id == inspected)
            || _production?.LevelBuildingPosition(this, inspected) is { } levelPosition && Nearby(levelPosition)))
        {
            snapshot = snapshot with
            {
                InspectedRichness = _production?.RichnessOf(this, inspected),
                InspectedLevelPower = _production?.LevelPowerOf(this, inspected),
                InspectedTownMachine = InspectedTownMachineFor(inspected, machines),
                InspectedOwnMachine = _production?.OwnTownMachineOf(this, inspected, state.Faction) is { } ownSite
                    && machines.FirstOrDefault(machine => machine.Site == ownSite) is { ControlRevision: not 0 } ? ownSite : null,
                InspectedTurret = SystemOf<Meitou.Simulation.Combat.CombatSystem>()?.TurretPanelOf(this, inspected),
            };
            var detail = SystemOf<Locks.BedSystem>()?.DetailOf(this, inspected, state.Faction) ?? Fixtures.DetailOf(inspected, state.Faction);
            if (detail is not null) snapshot = snapshot with
            {
                InspectedBuilding = detail with
                { Owned = Manage(Fixtures.OfBuilding(inspected).FirstOrDefault()?.Owner ?? -1) }
            };
        }
        var catalogue = CaptureFactionCatalogue(state, player.Memberships.Select(m => m.Key), snapshot);
        factions = factions.Select(f => f with { Standings = catalogue.Select(c => DescribeStanding(f.Faction, c.Faction)).OfType<FactionStandingView>().ToArray() }).ToArray();
        return new(connection.World, connection.Player, connection.Generation, 0, GameHours, snapshot, roles.ToArray(), factions)
        {
            AuthorityRules = GameplayRules.Capture(this),
            ActiveFaction = activeFaction?.Faction ?? -1,
            Prospected = state.Prospected,
            SimulationStepSeconds = TickSeconds,
            Events = _presentationEvents.Capture(connection.Player, visible, Nearby),
            Messages = state.Messages.Capture(),
            FactionCatalogue = catalogue,
            WeatherEffects = Weather is IWeatherPresentationSource effects ? new(effects.CaptureEffects().Nodes.Where(VisibleEffect).ToArray())
                    : Weather is null ? Meitou.Data.Particles.WeatherEffectFrame.Empty : null,
            Weather = Weather is IWeatherPresentationSource source ? source.CaptureWeather() : Weather is null
                    ? new WeatherFrame(WeatherTime.FromHours(GameHours), []) { Enabled = false } : null
        };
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
    IReadOnlyList<FoliageTown> CaptureFoliageOutposts(PopulationData? population, IReadOnlyList<Vector3> anchors,
        float radius, IReadOnlySet<ZoneCoordinate>? zones, Func<int, bool> manage)
    {
        float range = population is null ? 2000 : FoliageWorld.OutpostRange(population.Db);
        float levelRange = population?.Sites.Where(s => s.Record.Type != Meitou.Data.Gameplay.TownType.NestMarker)
            .Select(s => population.Db.Find(s.Record.Id)?.GetFloat("no-foliage range", 2000) ?? 2000).DefaultIfEmpty(0).Max() ?? 0;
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
    static CharacterSnapshot PublicCharacter(CharacterSnapshot c) => new(c.Id, c.Appearance, c.Position, c.Yaw, c.Animations)
    {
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
        CanOpenInventory = c.CanOpenInventory,
        CanStealthKo = c.CanStealthKo,
        FightsPlayer = c.FightsPlayer,
        HostileToPlayer = c.HostileToPlayer,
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
        var grant = managed ? null : Parties.Assets.Find(recipient, machine.Site);
        var work = grant?.Rights ?? SiteRight.None;
        bool inspect = shown || !machine.Data.IsStorage || (work & SiteRight.Settings) != 0;
        var rights = work != 0 && inspect && production.InStockRange(this, recipient, machine.Site, true) ? work : SiteRight.None;
        bool stock = managed || (rights & SiteRight.View) != 0 || grant is null && production.CanInspectStock(this, recipient, machine.Site);
        bool controls = managed || (rights & (SiteRight.Arrange | SiteRight.Settings)) != 0 || stock && (rights & SiteRight.Queue) != 0;
        bool operate = (work & (SiteRight.Operate | SiteRight.Research)) != 0;
        bool haul = (work & (SiteRight.Deposit | SiteRight.Haul)) == (SiteRight.Deposit | SiteRight.Haul);
        var view = machine.View.ViewOf(machine, production.Items, shown: stock && shown);
        return (stock ? view : PublicMachine(view)) with
        {
            StorageRevision = shown && (stock || (rights & SiteRight.Deposit) != 0) ? MachineRevision(machine) : 0,
            ControlRevision = controls ? MachineControlRevision(machine) : 0,
            Operable = (stock || operate) && view.Operable,
            IsAutomatic = (stock || operate) && view.IsAutomatic,
            Function = stock || operate ? view.Function : -1,
            IsStorage = (stock || controls || haul || (work & (SiteRight.View | SiteRight.Deposit)) != 0) && view.IsStorage,
            IsStorageBuilding = (managed || haul || grant is null && stock) && view.IsStorageBuilding,
            PutPriority = stock || controls ? view.PutPriority : default,
            TakePriority = stock || controls ? view.TakePriority : default,
            SiteRevision = production.WorkSiteRevision(this, machine.Site),
        };
    }

    static MachineSnapshot PublicMachine(MachineSnapshot m) => new(m.Site, m.Record, [], null, null, m.Farm, m.Status, 0, 0)
    {
        Sound = m.Sound,
        Rotation = m.Rotation,
        Wind = m.Wind,
        Broken = m.Broken,
        StorageSize = m.StorageSize,
    };
}
