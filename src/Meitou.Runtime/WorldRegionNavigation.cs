using Meitou.Simulation.Population;
using System.Diagnostics;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Navigation;
using Meitou.Simulation;

namespace Meitou.Runtime;

public interface IRegionNavigation
{
    IReadOnlyCollection<ZoneCoordinate> Tracked { get; }

    IEnumerable<ZoneCoordinate> RouteHints { get; }

    /// <summary>
    /// Identity of published readiness, for retrying pending saved roles after a mesh commit.
    /// </summary>
    object? ReadyState => null;

    /// <summary>
    /// Ranks pending requests from the authority's current characters before requesting more zones.
    /// </summary>
    void Prioritize(World world) { }

    bool Ready(ZoneCoordinate zone);
    void Request(ZoneCoordinate zone);
    void Unload(ZoneCoordinate zone);

    /// <summary>
    /// Drops a batch of zones discovered at one boundary.
    /// </summary>
    void Unload(IReadOnlyCollection<ZoneCoordinate> zones)
    {
        foreach (var zone in zones) Unload(zone);
    }

    /// <summary>
    /// Adds tracked zones to the caller's scratch set.
    /// </summary>
    void AddTrackedZones(HashSet<ZoneCoordinate> zones) => zones.UnionWith(Tracked);
}

public sealed class NavigationRegions(NavSystem navigation) : IRegionNavigation
{
    public IReadOnlyCollection<ZoneCoordinate> Tracked => navigation.TrackedZones;
    public IEnumerable<ZoneCoordinate> RouteHints => navigation.Walkability.RouteZones(TimeSpan.FromSeconds(30));

    /// <inheritdoc/>
    public object ReadyState => navigation.Walkability.World;

    /// <inheritdoc/>
    public void Prioritize(World world)
    {
        navigation.Favour(world);
        navigation.Walkability.GameSpeed = world.PhysicsSpeed;
    }

    public bool Ready(ZoneCoordinate zone) => navigation.IsReady(zone);
    public void Request(ZoneCoordinate zone) => _ = navigation.LoadZone(zone);
    public void Unload(ZoneCoordinate zone) => navigation.UnloadZone(zone);

    /// <inheritdoc/>
    public void Unload(IReadOnlyCollection<ZoneCoordinate> zones) => navigation.UnloadZones(zones);

    /// <inheritdoc/>
    public void AddTrackedZones(HashSet<ZoneCoordinate> zones) => navigation.AddTrackedZones(zones);
}

/// <summary>
/// Retains navigation for population, player roles, preparation and routes at serialized world boundaries.
/// </summary>
public sealed class WorldRegionNavigation : IRuntimeWorldService
{
    /// <summary>
    /// Time between ordinary running polls, in real seconds.
    /// </summary>
    const double PollSeconds = 1.0 / 30;

    /// <summary>
    /// Navigation owned by the shared world content.
    /// </summary>
    readonly IRegionNavigation _navigation;

    /// <summary>
    /// Real-time source independent of simulation speed.
    /// </summary>
    readonly Func<double> _clock;

    /// <summary>
    /// Real seconds a region can remain unused.
    /// </summary>
    readonly double _idleSeconds;

    /// <summary>
    /// Last observed use of each tracked region.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, double> _lastWanted = [];

    /// <summary>
    /// Reused demand and navigation tracking sets.
    /// </summary>
    readonly HashSet<ZoneCoordinate> _wanted = [], _tracked = [];

    /// <summary>
    /// Reused ordering and removal buffers.
    /// </summary>
    readonly List<ZoneCoordinate> _ordered = [], _stale = [];

    /// <summary>
    /// Stable callback used to restore checkpoint roles when their regions are ready.
    /// </summary>
    readonly Func<Vector3, bool> _roleReady;

    /// <summary>
    /// The currently bound world, if any.
    /// </summary>
    World? _active;

    /// <summary>
    /// Population service supplying the requested zones before their collision and navigation load.
    /// </summary>
    PopulationSystem? _population;

    /// <summary>
    /// System count used to resolve population, including additions during setup.
    /// </summary>
    int _systemCount = -1;

    /// <summary>
    /// Fast demand sources observed at the last poll.
    /// </summary>
    (long Leases, long Active, long Requested, long Stored, bool Multiplayer, float Speed) _lastDemand;

    /// <summary>
    /// Clock value of the last completed poll.
    /// </summary>
    double _lastPoll;

    /// <summary>
    /// Earliest expiry from the last poll, including a newly idle tracked zone.
    /// </summary>
    double _nextExpiry;

    /// <summary>
    /// Readiness observed when saved roles were last checked.
    /// </summary>
    object? _roleReadyState;

    /// <summary>
    /// A demand poll before movement can only restore roles at the settled boundary.
    /// </summary>
    bool _restorePending;

    /// <summary>
    /// Creates the retention policy for a runtime.
    /// </summary>
    public WorldRegionNavigation(IRegionNavigation navigation, double idleSeconds = 30, Func<double>? clock = null)
    {
        if (!double.IsFinite(idleSeconds) || idleSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(idleSeconds));

        _navigation = navigation;
        _idleSeconds = idleSeconds;
        _clock = clock ?? (static () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        _roleReady = position => _navigation.Ready(WorldLayout.ZoneOf(position.X, position.Z));
    }

    /// <summary>
    /// Applies changed demand promptly and throttles ordinary running polls.
    /// </summary>
    public void Synchronize(World world)
    {
        if (_active is null) Bind(world);
        if (!ReferenceEquals(_active, world)) throw new InvalidOperationException("Region retention is bound to another world.");
        if (_systemCount != world.Systems.Count)
        {
            _population = world.SystemOf<PopulationSystem>();
            _systemCount = world.Systems.Count;
        }

        double now = _clock();
        var demand = (world.Regions.LeaseRevision, world.ActiveZoneRevision, _population?.ActiveZoneRevision ?? 0,
            world.StoredPlayerRoles?.PendingRevision ?? 0, world.Players.RequiresExplicitControl, world.PhysicsSpeed);
        bool poll = world.BoundaryPhase == RuntimeBoundaryPhase.Explicit || demand != _lastDemand || PollDue(now);
        if (poll)
        {
            Refresh(world, now);
            _lastDemand = demand;
            _lastPoll = now;
            _restorePending = true;
        }

        RestoreReady(world);
    }

    /// <summary>
    /// Registers the active world's population service.
    /// </summary>
    void Bind(World world)
    {
        _active = world;
        _lastPoll = double.NegativeInfinity;
        _nextExpiry = double.PositiveInfinity;
    }

    /// <summary>
    /// A clock change or elapsed expiry can require a poll independently of tick cadence.
    /// </summary>
    bool PollDue(double now) => now < _lastPoll || now - _lastPoll >= PollSeconds - 1e-9 || now >= _nextExpiry;

    /// <summary>
    /// Updates the wanted zone set and performs at most one unload per retention poll.
    /// </summary>
    void Refresh(World world, double now)
    {
        _navigation.Prioritize(world);
        CollectWanted(world);
        _tracked.Clear();
        _navigation.AddTrackedZones(_tracked);
        foreach (var zone in _tracked)
            _lastWanted.TryAdd(zone, now);

        _ordered.Clear();
        _ordered.AddRange(_wanted);
        _ordered.Sort(static (a, b) => a.X == b.X ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        foreach (var zone in _ordered)
        {
            _lastWanted[zone] = now;
            if (!_navigation.Ready(zone)) _navigation.Request(zone);
        }

        Expire(now);
    }

    /// <summary>
    /// In single player the population loader already owns world-space entity demand.
    /// </summary>
    void CollectWanted(World world)
    {
        _wanted.Clear();
        world.Regions.AddNavigationDemand(_wanted);
        if (_population is { } population) _wanted.UnionWith(population.ActiveZones);
        foreach (var hint in _navigation.RouteHints)
            if (hint.IsInsideGrid) _wanted.Add(hint);
    }

    /// <summary>
    /// Expires the whole stale set as one navigation publication.
    /// </summary>
    void Expire(double now)
    {
        _stale.Clear();
        _nextExpiry = double.PositiveInfinity;
        foreach (var (zone, last) in _lastWanted)
        {
            if (_wanted.Contains(zone)) continue;

            double expires = last + _idleSeconds;
            if (now >= expires) _stale.Add(zone);
            else _nextExpiry = Math.Min(_nextExpiry, expires);
        }

        if (_stale.Count == 0) return;

        _navigation.Unload(_stale);
        foreach (var zone in _stale)
            _lastWanted.Remove(zone);
    }

    /// <summary>
    /// Restores stored roles at a settled boundary after their requested zones become ready.
    /// </summary>
    void RestoreReady(World world)
    {
        if (world.StoredPlayerRoles is not { PendingMembers: > 0 } stored) return;
        if (!world.AtTickBoundary || world.HasPendingDurableMutation) return;

        var ready = _navigation.ReadyState;
        if (!_restorePending && ReferenceEquals(ready, _roleReadyState)) return;

        _restorePending = false;
        _roleReadyState = ready;
        stored.RestoreReady(_roleReady);
    }

    /// <summary>
    /// Discards this world's leases while leaving content-owned static navigation available for the replacement.
    /// </summary>
    public void Suspend(World world)
    {
        if (!ReferenceEquals(_active, world)) return;

        _lastWanted.Clear();
        _roleReadyState = null;
        _restorePending = false;
        _population = null;
        _systemCount = -1;
        _active = null;
    }
}
