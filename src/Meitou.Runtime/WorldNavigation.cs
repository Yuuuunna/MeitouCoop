using Meitou.Simulation.Navigation;
using Meitou.Simulation;
using Meitou.Data.World;

namespace Meitou.Runtime;

/// <summary>
/// Publishes generated navigation only while bound to the active runtime's serialized boundary.
/// </summary>
public sealed class WorldNavigation : IRuntimeWorldService
{
    readonly NavSystem _navigation;
    World? _active;
    NavWorld? _lastPublished;
    long _lastIncarnation;
    readonly HashSet<ZoneCoordinate> _seenZones = [];

    /// <summary>
    /// Scratch sets for one navigation publication.
    /// </summary>
    readonly HashSet<ZoneCoordinate> _changed = [], _added = [], _hard = [];
    public WorldNavigation(NavSystem navigation)
    {
        if (!navigation.DeferredPublication)
            throw new ArgumentException("Runtime navigation requires deferred publication.", nameof(navigation));
        this._navigation = navigation;
    }

    public void Synchronize(World world)
    {
        if (_active is not null && !ReferenceEquals(_active, world))
            throw new InvalidOperationException("Navigation is still bound to another world.");
        _active = world;
        _navigation.FollowTerrain();
        var before = _navigation.Walkability.World;
        long incarnation = _navigation.Incarnation;
        // Only an observed publication within one incarnation can prove that a zone is newly added.
        bool continuous = _lastPublished is not null && _lastIncarnation == incarnation && ReferenceEquals(_lastPublished, before);
        _changed.Clear();
        if (_navigation.HasPrepared) _changed.UnionWith(_navigation.CommitPrepared());
        if (KeepStandingPlayers(world)) _changed.UnionWith(_navigation.CommitPrepared());

        var after = _navigation.Walkability.World;
        if (continuous && ReferenceEquals(before, after) && _changed.Count == 0) return;

        // Include geometry changes even if they came from an earlier owner-boundary service or removed a mesh before this commit.
        CollectChangedZones(before, after);
        if (_lastPublished is not null && _lastIncarnation != incarnation) _changed.UnionWith(_lastPublished.Zones);

        InvalidateRoutes(world, before, after, continuous);
        _seenZones.UnionWith(before.Zones);
        _seenZones.UnionWith(after.Zones);
        _lastPublished = after;
        _lastIncarnation = _navigation.Incarnation;
    }

    /// <summary>
    /// Preserves pruned ground currently occupied by a living player character.
    /// </summary>
    bool KeepStandingPlayers(World world)
    {
        if (_navigation.Walkability.World.ZoneCount == 0) return false;

        bool keep = false;
        var table = world.Characters;
        var state = table.Current;
        foreach (int slot in table.PlayerSlots)
        {
            if (!state[slot].Alive || table.Cold(slot) is not { DiedTick: < 0 }) continue;

            var at = state[slot].Position;
            if (!_navigation.Walkability.IsWalkable(at.X, at.Z, at.Y)) keep |= _navigation.KeepAt(at);
        }

        return keep;
    }

    /// <summary>
    /// Compares geometry across this commit and any publication since the service last ran.
    /// </summary>
    void CollectChangedZones(NavWorld before, NavWorld after)
    {
        AddDifferences(before, after);
        if (_lastPublished is { } published) AddDifferences(published, before);
    }

    /// <summary>
    /// Adds zones whose mesh was removed, added or replaced.
    /// </summary>
    void AddDifferences(NavWorld before, NavWorld after)
    {
        if (ReferenceEquals(before, after)) return;

        foreach (var zone in before.Zones)
            if (!ReferenceEquals(before.Find(zone), after.Find(zone))) _changed.Add(zone);
        foreach (var zone in after.Zones)
            if (!before.Contains(zone)) _changed.Add(zone);
    }

    /// <summary>
    /// Drops hard-invalidated routes before requesting continuations into newly added zones.
    /// </summary>
    void InvalidateRoutes(World world, NavWorld before, NavWorld after, bool continuous)
    {
        _added.Clear();
        _hard.Clear();
        foreach (var zone in _changed)
        {
            var target = continuous && IsFirstPublication(zone, before, after) ? _added : _hard;
            target.Add(zone);
        }

        if (_hard.Count > 0) world.InvalidateNavigation(_hard);
        if (_added.Count > 0) world.InvalidateNavigation(_added, onlyAddedZones: true);
    }

    /// <summary>
    /// A genuinely new, ready zone lets a route extend rather than restart.
    /// </summary>
    bool IsFirstPublication(ZoneCoordinate zone, NavWorld before, NavWorld after) =>
        !_seenZones.Contains(zone) && !before.Contains(zone) && after.Contains(zone) && _navigation.IsReady(zone);

    public void Suspend(World world)
    {
        if (!ReferenceEquals(_active, world))
            return;
        _navigation.NewIncarnation(requeuePending: false);
        _active = null;
        _lastPublished = null;
        _seenZones.Clear();
    }
}
