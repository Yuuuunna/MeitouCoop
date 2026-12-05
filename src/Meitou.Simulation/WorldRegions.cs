using System.Collections.ObjectModel;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;

namespace Meitou.Simulation;

[Flags]
public enum RegionReason { PlayerRole = 1, Combat = 2, Work = 4, BaseActivity = 8, Preparation = 16, LoadedEntity = 32 }
public readonly record struct RegionDemand(int Sources, RegionReason Reasons);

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
    /// Dense working demand for consumers that only need zone keys.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, RegionDemand> _demand = [];

    /// <summary>
    /// Creates a region owner for one world.
    /// </summary>
    internal WorldRegions(World world) => _world = world;

    /// <summary>
    /// Preparation lease version readable without enumerating leases.
    /// </summary>
    internal long LeaseRevision => Interlocked.Read(ref _leaseRevision);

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
    internal void AddPlayerZones(HashSet<ZoneCoordinate> into)
    {
        var table = _world.Characters;
        var state = table.Current;
        foreach (int slot in table.PlayerSlots)
        {
            var cold = table.Cold(slot)!;
            if (!state[slot].Alive || cold.DiedTick >= 0 || cold.Medical?.Dead == true) continue;
            AddPlayerArea(into, RolePosition(cold, state[slot].Position));
        }

        if (_world.StoredPlayerRoles is { PendingMembers: > 0 } stored)
            foreach (var position in stored.PendingPositions)
                AddPlayerArea(into, position);
    }

    /// <summary>
    /// Adds the same navigation box used for a player role in demand captures.
    /// </summary>
    void AddPlayerArea(HashSet<ZoneCoordinate> into, Vector3 position)
    {
        if (!FillArea(position, ring: 0)) return;

        foreach (var zone in _area)
            if (zone.IsInsideGrid) into.Add(zone);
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

        AddBaseDemand(demand, ring);

        lock (_gate)
            foreach (var hold in _holds.Values)
                if (!simulation || hold.Simulation)
                    foreach (var zone in hold.Zones) Add(demand, zone, RegionReason.Preparation);
    }

    /// <summary>
    /// Collects a character's own demand and any work destinations it keeps active.
    /// </summary>
    void AddCharacterDemand(Dictionary<ZoneCoordinate, RegionDemand> demand, CharacterHot hot, CharacterCold cold, bool simulation, int ring)
    {
        var at = cold.IsPlayer ? RolePosition(cold, hot.Position) : hot.Position;
        if (cold.IsPlayer) Around(demand, at, RegionReason.PlayerRole, ring);
        if (!simulation) Around(demand, at, RegionReason.LoadedEntity, ring);
        if (cold.InCombat) Around(demand, at, RegionReason.Combat, ring);
        if ((CharacterTask)hot.Task is not (CharacterTask.Build or CharacterTask.Dismantle or CharacterTask.DeliverMaterials
            or CharacterTask.FetchMaterials or CharacterTask.Operate or CharacterTask.Haul)) return;

        _work.Clear();
        AddWork(demand, cold.BuildSite, at, ring);
        AddWork(demand, cold.OperateSite, at, ring);
        AddWork(demand, cold.HaulSite, at, ring);
        AddWork(demand, cold.HaulTo, at, ring);
        AddWork(demand, cold.FetchSite, at, ring);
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
    /// An active worker retains both its own zone and a player-owned work site.
    /// </summary>
    void AddWork(Dictionary<ZoneCoordinate, RegionDemand> demand, string? id, Vector3 at, int ring)
    {
        if (id is null || !_work.Add(id) || _world.Buildings.Find(id) is not { } site) return;
        if (!_world.IsPlayerFaction(site.Owner)) return;

        Around(demand, at, RegionReason.Work, ring);
        Around(demand, site.Position, RegionReason.Work, ring);
    }

    /// <summary>
    /// Activity at a machine retains support buildings in the same faction and town.
    /// </summary>
    void AddBaseDemand(Dictionary<ZoneCoordinate, RegionDemand> demand, int ring)
    {
        _activeBases.Clear();
        foreach (var machine in _world.Machines.All)
        {
            if (machine.Broken || _world.Buildings.Find(machine.Site) is not { Complete: true } site) continue;
            if (_world.IsPlayerFaction(site.Owner) && ActiveMachine(machine)) _activeBases.Add((site.Owner, site.Town));
        }

        if (_activeBases.Count == 0) return;

        foreach (var site in _world.Buildings.All)
            if (_activeBases.Contains((site.Owner, site.Town))) Around(demand, site.Position, RegionReason.BaseActivity, ring);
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
