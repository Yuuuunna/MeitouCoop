using Meitou.Data.Fcs;
using Meitou.Simulation.Population;
using Meitou.Data;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation.Navigation;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Meitou.Runtime;
public interface IRuntimeBuildingSink
{
    void Add(BuildingPlacement placement);
    void Remove(string identity);
}

public sealed class NavigationBuildingSink(NavSystem navigation) : IRuntimeBuildingSink
{
    public void Add(BuildingPlacement placement) => navigation.AddRuntimeBuilding(placement);
    public void Remove(string identity) => navigation.RemoveRuntimeBuilding(identity);
}

/// <summary>
/// Authority-owned navigation overlay, independent of publication, camera and renderer frames.
/// </summary>
public sealed class WorldBuildings(GameDatabase db, IRuntimeBuildingSink sink) : IRuntimeWorldService
{
    readonly Dictionary<string, BuildingBuildData?> _data = new(StringComparer.Ordinal);
    readonly Dictionary<string, BuildingPlacement> _published = new(StringComparer.Ordinal);

    /// <summary>
    /// Working placements and removals for a changed building overlay.
    /// </summary>
    readonly Dictionary<string, BuildingPlacement> _current = new(StringComparer.Ordinal);

    /// <summary>
    /// Published identities to remove at this boundary.
    /// </summary>
    readonly List<string> _removed = [];

    World? _active;

    /// <summary>
    /// Sources included in the last published navigation overlay.
    /// </summary>
    (long Buildings, long Nests, long Ruins, long Emptied, long Ownership, int Faction) _applied;

    bool _force = true;

    public void Synchronize(World world)
    {
        var state = (world.Buildings.Revision, world.NestBuildings.Revision, world.Fixtures.RuinsRevision,
            world.Fixtures.EmptiedRevision, world.Factions.OwnershipRevision, world.Player.Faction);
        if (!_force && ReferenceEquals(_active, world) && _applied == state) return;

        if (_active is not null && !ReferenceEquals(_active, world))
            throw new InvalidOperationException("Suspend the previous world before reusing its building service.");

        _active = world;
        CollectPlacements(world);
        PublishPlacements();
        _applied = state;
        _force = false;
    }

    /// <summary>
    /// Collects the changed world's placed structures in their original overlay order.
    /// </summary>
    void CollectPlacements(World world)
    {
        _current.Clear();
        foreach (var ruin in world.Fixtures.PublishedRuins())
            if (ruin.Building.Resolved is { } resolved && Navigable(resolved.Record.StringId))
                _current[ruin.Building.Key] = resolved.Placement with
                {
                    DestroyedOverride = ruin.Destroyed
                };
        foreach (var building in world.Fixtures.PublishedEmptied())
            if (building.Resolved is { } resolved && Navigable(resolved.Record.StringId))
                _current[building.Key] = resolved.Placement with
                {
                    DestroyedOverride = false,
                    WithoutInterior = true
                };
        foreach (var nest in world.NestBuildings.Published())
            if (Navigable(nest.Record))
                _current[nest.Id] = new(WorldLayout.ZoneOf(nest.Position.X, nest.Position.Z), nest.Id, nest.Record, nest.Position, nest.Rotation, null, nest.Position.Y)
                {
                    Key = nest.Id
                };
        foreach (var site in world.Buildings.All)
        {
            if (site.LevelMachine || site.Stowed)
                continue;
            if (!_data.TryGetValue(site.Record, out var build))
                _data[site.Record] = build = db.Find(site.Record)is { Type: Meitou.Data.Fcs.FcsRecordType.Building } r ? BuildingBuildData.From(r) : null;
            if (build is null || build.PathMode == 0 || site.LevelPlacement is null && !site.Complete && !site.Destroyed && build.BuildThreshold != 0)
                continue;
            _current[site.Id] = Placement(site, world.IsPlayerFaction(site.Owner));
        }
    }

    /// <summary>
    /// Applies removals and changed placements before the navigation service runs at the same boundary.
    /// </summary>
    void PublishPlacements()
    {
        _removed.Clear();
        foreach (string id in _published.Keys)
            if (!_current.ContainsKey(id)) _removed.Add(id);

        foreach (string id in _removed)
        {
            sink.Remove(id);
            _published.Remove(id);
        }

        foreach (var (id, placement) in _current)
        {
            if (!_force && _published.TryGetValue(id, out var before) && before == placement)
                continue;
            // Remember attempted writes too: a sink may fail after making its change.
            _published[id] = placement;
            sink.Add(placement);
        }

    }

    bool Navigable(string record)
    {
        if (!_data.TryGetValue(record, out var build))
            _data[record] = build = db.Find(record)is { Type: Meitou.Data.Fcs.FcsRecordType.Building } r ? BuildingBuildData.From(r) : null;
        return build is { PathMode: not 0 };
    }

    public void Suspend(World world)
    {
        if (!ReferenceEquals(_active, world))
            return;
        _force = true;
        List<Exception>? failures = null;
        foreach (string id in _published.Keys.ToArray())
            try
            {
                sink.Remove(id);
                _published.Remove(id);
            }
            catch (Exception e)
            {
                (failures ??= []).Add(e);
            }

        if (failures is not null)
            throw new AggregateException("Could not remove the world's navigation overlay.", failures);
        _active = null;
    }

    static BuildingPlacement Placement(BuildSite site, bool playerOwned) => site.LevelPlacement is { } level ? level with
    {
        Key = site.Id,
        WorldY = site.Position.Y,
        DestroyedOverride = site.Destroyed,
        PlayerOwned = playerOwned
    }

    : new(WorldLayout.ZoneOf(site.Position.X, site.Position.Z), site.Id, site.Record, site.Position, site.Rotation, null, site.Position.Y)
    {
        Key = site.Id,
        Contained = site.Parent is not null,
        ContainerId = site.Parent,
        DestroyedOverride = site.Destroyed,
        PlayerOwned = playerOwned
    };
}
