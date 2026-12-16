using System.Collections.ObjectModel;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Meitou.Simulation;

/// <summary>
/// Independent reasons why a zone is demanded for simulation or navigation.
/// </summary>
[Flags]
public enum RegionReason { PlayerRole = 1, Combat = 2, Work = 4, BaseActivity = 8, Preparation = 16, LoadedEntity = 32, Production = 64 }

/// <summary>
/// Demand source count and reason mask accumulated for one zone.
/// </summary>
public readonly record struct RegionDemand(int Sources, RegionReason Reasons);

/// <summary>
/// Zero-allocation snapshot of per-source zone demand and active simulated entity counts.
/// </summary>
public readonly record struct RegionDemandTelemetry(
    int ActiveZones,
    int ReadyZones,
    int Player,
    int FastHopPreload,
    int Combat,
    int Work,
    int Production,
    int Base,
    int Town,
    int Preparation,
    int TotalEntities,
    int ActiveEntities)
{
    /// <summary>Extra zones requested for full simulation by a living role's fast-hop ring.</summary>
    public int FastHopSimulated { get; init; }
}

/// <summary>
/// World-owned simulation demand. Cameras/subscriptions do not grant simulation regions in explicit multiplayer mode.
/// </summary>
public sealed class WorldRegions
{
    /// <summary>
    /// World whose entities supply the demand.
    /// </summary>
    readonly World _world;

    /// <summary>
    /// Protects preparation leases released by asynchronous loaders.
    /// </summary>
    readonly object _gate = new();

    /// <summary>
    /// Independent preparation leases, by lease identity.
    /// </summary>
    readonly Dictionary<ulong, (ZoneCoordinate[] Zones, bool Simulation)> _holds = [];

    /// <summary>
    /// The last lease identity issued.
    /// </summary>
    ulong _nextHold;

    /// <summary>
    /// Changes when a preparation lease is acquired or released.
    /// </summary>
    long _leaseRevision;

    /// <summary>
    /// Reused work area for serial demand capture.
    /// </summary>
    readonly HashSet<ZoneCoordinate> _area = [];

    /// <summary>
    /// Work targets of one character, counted once each.
    /// </summary>
    readonly HashSet<string> _work = new(StringComparer.Ordinal);

    /// <summary>
    /// Faction and town pairs with an active machine.
    /// </summary>
    readonly HashSet<(int Owner, int Town)> _activeBases = [];

    /// <summary>
    /// Building identifiers of active producing machines in the current demand capture.
    /// </summary>
    readonly HashSet<string> _activeMachineSites = new(StringComparer.Ordinal);

    /// <summary>
    /// Dense working demand for consumers that only need zone keys.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, RegionDemand> _demand = [];

    /// <summary>
    /// Fast-zone-hopping preload zones around players, retained for navigation and collision only.
    /// </summary>
    readonly HashSet<ZoneCoordinate> _preload = [];

    /// <summary>
    /// Latest per-source region demand breakdown and active simulated entity counts.
    /// </summary>
    RegionDemandTelemetry _telemetry;

    /// <summary>
    /// Creates a region owner for one world.
    /// </summary>
    internal WorldRegions(World world) => _world = world;

    /// <summary>
    /// Preparation lease version readable without enumerating leases.
    /// </summary>
    internal long LeaseRevision => Interlocked.Read(ref _leaseRevision);

    /// <summary>
    /// Latest per-source region demand breakdown and active simulated entity counts.
    /// </summary>
    public RegionDemandTelemetry Telemetry => _telemetry;

    /// <summary>
    /// Trusted host preparation lease, not a remote request. May be released from an asynchronous loader.
    /// </summary>
    public IDisposable Retain(IEnumerable<ZoneCoordinate> zones, bool simulation = true)
    {
        var owned = zones.Distinct().OrderBy(z => z.X).ThenBy(z => z.Y).ToArray();
        if (owned.Length > 4096 || owned.Any(z => !z.IsInsideGrid)) throw new ArgumentOutOfRangeException(nameof(zones));

        lock (_gate)
        {
            ulong id = checked(++_nextHold);
            _holds.Add(id, (owned, simulation));
            Interlocked.Increment(ref _leaseRevision);
            return new Lease(this, id);
        }
    }

    /// <summary>
    /// Removes one owner's interest while preserving overlapping leases.
    /// </summary>
    sealed class Lease(WorldRegions regions, ulong id) : IDisposable
    {
        /// <summary>
        /// The world that still owns this lease.
        /// </summary>
        WorldRegions? _owner = regions;

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } current) return;

            lock (current._gate)
            {
                current._holds.Remove(id);
                Interlocked.Increment(ref current._leaseRevision);
            }
        }
    }

    /// <summary>
    /// Adds trusted simulation leases to the camera and role loading box.
    /// </summary>
    internal void AddSimulationLeases(HashSet<ZoneCoordinate> into) => AddLeases(into, simulation: true);

    /// <summary>
    /// Adds preparation leases for navigation, including leases with no simulation demand.
    /// </summary>
    internal void AddNavigationLeases(HashSet<ZoneCoordinate> into) => AddLeases(into, simulation: false);

    /// <summary>
    /// Adds the held zones for the consumer's type of demand.
    /// </summary>
    void AddLeases(HashSet<ZoneCoordinate> into, bool simulation)
    {
        lock (_gate)
            foreach (var hold in _holds.Values)
                if (!simulation || hold.Simulation) into.UnionWith(hold.Zones);
    }

    /// <summary>
    /// Adds the zones of local actors and pending saves without visiting the NPC table.
    /// </summary>
    internal void AddPlayerZones(HashSet<ZoneCoordinate> into, int ring = 0, bool skipDormant = false, bool includePending = true)
    {
        var table = _world.Characters;
        var state = table.Current;
        foreach (int slot in table.PlayerSlots)
        {
            var cold = table.Cold(slot)!;
            if (!state[slot].Alive || cold.DiedTick >= 0 || cold.Medical?.Dead == true) continue;
            if (skipDormant && _world.Squads.IsDormant(cold.SquadId)) continue;
            AddPlayerArea(into, RolePosition(cold, state[slot].Position), ring);
        }

        if (includePending && _world.StoredPlayerRoles is { PendingMembers: > 0 } stored)
            foreach (var position in stored.PendingPositions)
                AddPlayerArea(into, position, ring);
    }

    /// <summary>
    /// Adds the navigation box used for a player role, with an optional preload ring.
    /// </summary>
    void AddPlayerArea(HashSet<ZoneCoordinate> into, Vector3 position, int ring)
    {
        if (!FillArea(position, ring)) return;

        foreach (var zone in _area)
            if (zone.IsInsideGrid) into.Add(zone);
    }

    /// <summary>
    /// Replaces the fast-zone-hopping preload ring retained for navigation without activating simulation.
    /// </summary>
    internal void SetPreloadZones(HashSet<ZoneCoordinate> zones)
    {
        _preload.Clear();
        foreach (var zone in zones)
            if (zone.IsInsideGrid) _preload.Add(zone);
    }

    /// <summary>
    /// Adds the navigation interest shared between streaming and the startup wait.
    /// </summary>
    internal void AddNavigationDemand(HashSet<ZoneCoordinate> into)
    {
        if (_world.Players.RequiresExplicitControl)
            AddDemandZones(into, simulation: false);
        else
        {
            AddPlayerZones(into);
            AddNavigationLeases(into);
        }

        if (_preload.Count > 0) into.UnionWith(_preload);
        if (_world.ActiveZones is { } zones) into.UnionWith(zones);
    }

    /// <summary>
    /// Captures the independent sources at a serial boundary.
    /// </summary>
    public IReadOnlyDictionary<ZoneCoordinate, RegionDemand> Capture(bool simulation = true, int ring = 0)
    {
        if (ring is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(ring));

        var demand = new Dictionary<ZoneCoordinate, RegionDemand>();
        CaptureInto(demand, simulation, ring);
        return new ReadOnlyDictionary<ZoneCoordinate, RegionDemand>(demand);
    }

    /// <summary>
    /// Collects only the demanded zone keys into the caller's reusable set.
    /// </summary>
    internal void AddDemandZones(HashSet<ZoneCoordinate> into, bool simulation, int ring = 0)
    {
        _demand.Clear();
        CaptureInto(_demand, simulation, ring);
        into.UnionWith(_demand.Keys);
    }

    /// <summary>
    /// Records the latest zero-allocation demand breakdown from the active simulation capture.
    /// </summary>
    internal void RecordExplicitTelemetry(Dictionary<ZoneCoordinate, long> loadedUntil, int readyZones, HashSet<ZoneCoordinate> playerPlatoonZones, int townZones, int fastHopSimulated)
    {
        int player = 0, combat = 0, work = 0, production = 0, baseCount = 0, preparation = 0;
        foreach (var entry in _demand.Values)
        {
            var reasons = entry.Reasons;
            if ((reasons & RegionReason.PlayerRole) != 0) player++;
            if ((reasons & RegionReason.Combat) != 0) combat++;
            if ((reasons & RegionReason.Work) != 0) work++;
            if ((reasons & RegionReason.Production) != 0) production++;
            if ((reasons & RegionReason.BaseActivity) != 0) baseCount++;
            if ((reasons & RegionReason.Preparation) != 0) preparation++;
        }

        foreach (var zone in playerPlatoonZones)
            if (zone.IsInsideGrid && (!_demand.TryGetValue(zone, out var entry) || (entry.Reasons & RegionReason.PlayerRole) == 0)) player++;

        int preload = 0;
        foreach (var zone in _preload)
            if (!loadedUntil.ContainsKey(zone)) preload++;

        CountEntities(out int totalEntities, out int activeEntities);
        _telemetry = new(loadedUntil.Count, readyZones, player, preload, combat, work, production, baseCount, townZones, preparation, totalEntities, activeEntities)
        {
            FastHopSimulated = fastHopSimulated
        };
    }

    /// <summary>
    /// Records the latest zero-allocation demand breakdown for local single-player worlds.
    /// </summary>
    internal void RecordLocalTelemetry(int activeZones, int readyZones, int playerZones, int townZones)
    {
        CountEntities(out int totalEntities, out int activeEntities);
        _telemetry = new(activeZones, readyZones, playerZones, 0, 0, 0, 0, 0, townZones, 0, totalEntities, activeEntities);
    }

    /// <summary>
    /// Counts living allocated characters and those currently active (non-dormant) in loaded zones.
    /// </summary>
    void CountEntities(out int total, out int active)
    {
        var table = _world.Characters;
        var prev = table.Previous;
        total = table.Count;
        int count = 0;
        for (int i = 0; i < prev.Length; i++)
            if (prev[i].Alive && !prev[i].Dormant) count++;
        active = count;
    }

    /// <summary>
    /// Collects character, base and preparation demand in deterministic source order.
    /// </summary>
    void CaptureInto(Dictionary<ZoneCoordinate, RegionDemand> demand, bool simulation, int ring)
    {
        if (_world.StoredPlayerRoles is { PendingMembers: > 0 } stored)
            foreach (var position in stored.PendingPositions) Around(demand, position, RegionReason.PlayerRole, ring);

        var table = _world.Characters;
        var state = table.Current;
        for (int i = 0; i < state.Length; i++)
        {
            if (!state[i].Alive || table.Cold(i) is not { DiedTick: < 0 } cold || cold.Medical?.Dead == true) continue;
            if (simulation && cold.IsPlayer && _world.Squads.IsDormant(cold.SquadId)) continue;

            AddCharacterDemand(demand, state[i], cold, simulation, ring);
        }

        AddBaseDemand(demand);

        lock (_gate)
            foreach (var hold in _holds.Values)
                if (!simulation || hold.Simulation)
                    foreach (var zone in hold.Zones) Add(demand, zone, RegionReason.Preparation);
    }

    /// <summary>
    /// Collects a character's own demand and any work destinations it keeps active. Only player roles inherit an outer ring.
    /// </summary>
    void AddCharacterDemand(Dictionary<ZoneCoordinate, RegionDemand> demand, CharacterHot hot, CharacterCold cold, bool simulation, int ring)
    {
        var at = cold.IsPlayer ? RolePosition(cold, hot.Position) : hot.Position;
        if (cold.IsPlayer) Around(demand, at, RegionReason.PlayerRole, ring);
        if (!simulation) Around(demand, at, RegionReason.LoadedEntity, ring: 0);
        if (cold.InCombat) Around(demand, at, RegionReason.Combat, ring: 0);
        if ((CharacterTask)hot.Task is not (CharacterTask.Build or CharacterTask.Dismantle or CharacterTask.DeliverMaterials
            or CharacterTask.FetchMaterials or CharacterTask.Operate or CharacterTask.Haul)) return;

        _work.Clear();
        AddWork(demand, cold.BuildSite, at);
        AddWork(demand, cold.OperateSite, at);
        AddWork(demand, cold.HaulSite, at);
        AddWork(demand, cold.HaulTo, at);
        AddWork(demand, cold.FetchSite, at);
    }

    /// <summary>
    /// A carried role travels with its live or archived carrier.
    /// </summary>
    Vector3 RolePosition(CharacterCold cold, Vector3 at)
    {
        var table = _world.Characters;
        if (table.TryResolveNext(cold.CarriedBy, out int carrier)) return table.Current[carrier].Position;

        return _world.StoredPlayerRoles?.CarryPosition(cold, at) ?? at;
    }

    /// <summary>
    /// An active worker retains both its own zone and a player-owned work site without an outer ring.
    /// </summary>
    void AddWork(Dictionary<ZoneCoordinate, RegionDemand> demand, string? id, Vector3 at)
    {
        if (id is null || !_work.Add(id) || _world.Buildings.Find(id) is not { } site) return;
        if (!_world.IsPlayerFaction(site.Owner)) return;

        Around(demand, at, RegionReason.Work, ring: 0);
        Around(demand, site.Position, RegionReason.Work, ring: 0);
    }

    /// <summary>
    /// Activity at a machine retains support buildings in the same faction and town without an outer ring.
    /// </summary>
    void AddBaseDemand(Dictionary<ZoneCoordinate, RegionDemand> demand)
    {
        _activeBases.Clear();
        _activeMachineSites.Clear();
        foreach (var machine in _world.Machines.All)
        {
            if (machine.Broken || _world.Buildings.Find(machine.Site) is not { Complete: true } site) continue;
            if (!_world.IsPlayerFaction(site.Owner) || !ActiveMachine(machine)) continue;

            _activeBases.Add((site.Owner, site.Town));
            _activeMachineSites.Add(site.Id);
        }

        if (_activeBases.Count == 0) return;

        foreach (var site in _world.Buildings.All)
        {
            if (!_activeBases.Contains((site.Owner, site.Town))) continue;

            var reason = _activeMachineSites.Contains(site.Id)
                ? RegionReason.BaseActivity | RegionReason.Production
                : RegionReason.BaseActivity;
            Around(demand, site.Position, reason, ring: 0);
        }
    }

    /// <summary>
    /// The machine has current work or can automatically produce its next item.
    /// </summary>
    static bool ActiveMachine(Machine machine)
    {
        if (machine.Burning || machine.Operators > 0 || machine.Craft is { Queue.Count: > 0 }) return true;

        var data = machine.Data;
        if (!data.IsAutomatic || !data.IsProducer || data.IsFurnace) return false;
        if (!machine.Active || !machine.PowerOn || machine.Closed) return false;
        if (machine.Output is not { Full: false }) return false;

        foreach (var input in machine.Inputs)
            if (input.Count > 0 || input.Level > 0) return true;

        return machine.Inputs.Length == 0;
    }

    /// <summary>
    /// Adds a source to each zone in its activation area.
    /// </summary>
    void Around(Dictionary<ZoneCoordinate, RegionDemand> demand, Vector3 at, RegionReason reason, int ring)
    {
        if (!FillArea(at, ring)) return;

        foreach (var zone in _area) Add(demand, zone, reason);
    }

    /// <summary>
    /// Collects an activation box whose centre is inside the layout.
    /// </summary>
    bool FillArea(Vector3 at, int ring)
    {
        if (!float.IsFinite(at.X) || !float.IsFinite(at.Z)) return false;
        if (!WorldLayout.ZoneOf(at.X, at.Z).IsInsideGrid) return false;

        _area.Clear();
        ZoneActivation.AddZonesAround(at, ring, _area);
        return true;
    }

    /// <summary>
    /// Accumulates one demand source in a valid zone.
    /// </summary>
    static void Add(Dictionary<ZoneCoordinate, RegionDemand> demand, ZoneCoordinate zone, RegionReason reason)
    {
        if (!zone.IsInsideGrid) return;

        var previous = demand.GetValueOrDefault(zone);
        demand[zone] = new(previous.Sources + 1, previous.Reasons | reason);
    }
}
