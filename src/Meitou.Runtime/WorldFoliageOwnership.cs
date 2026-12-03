using Meitou.Simulation.Population;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;
using Meitou.Data.Gameplay.Construction;

namespace Meitou.Runtime;

/// <summary>
/// Publishes all player factions' town ownership to this world's CPU foliage consumers at the serialized boundary.
/// </summary>
public sealed class WorldFoliageOwnership(WorldLevelData levels, PopulationData population, NavSystem navigation) : IRuntimeWorldService
{
    World? _active;

    /// <summary>
    /// The layout, placed-town and player ownership revisions last applied to foliage.
    /// </summary>
    (long Towns, long Sites, long Ownership, int Faction) _applied;

    /// <summary>
    /// Reused town coordinates for comparing placed-town ownership.
    /// </summary>
    readonly HashSet<(int X, int Z)> _owned = [];

    public void Synchronize(World world)
    {
        var state = (Towns: world.Buildings.TownLayoutRevision, Sites: population.SiteFactionRevision,
            Ownership: world.Factions.OwnershipRevision, Faction: world.Player.Faction);
        if (ReferenceEquals(_active, world) && _applied == state) return;

        if (_active is not null && !ReferenceEquals(_active, world))
            throw new InvalidOperationException("Suspend the previous foliage owner before replacement.");

        bool newOwner = _active is null;
        _active = world;
        bool factionChanged = (_applied.Ownership, _applied.Faction) != (state.Ownership, state.Faction);
        if (newOwner || factionChanged || _applied.Towns != state.Towns)
            PublishOutposts(world);

        if (newOwner || factionChanged || _applied.Sites != state.Sites)
            PublishPlacedTowns(world);

        _applied = state;
    }

    /// <summary>
    /// Shares one immutable outpost layout with navigation and resource queries.
    /// </summary>
    void PublishOutposts(World world)
    {
        var outposts = world.OutpostFoliage(population);
        navigation.SetPlayerTowns(outposts);
        if (population.ResourceNodes is FoliageResourceNodes resources) resources.SetPlayerTowns(outposts);
    }

    /// <summary>
    /// Rebuilds navigation only when a placed town's foliage ownership actually changes.
    /// </summary>
    void PublishPlacedTowns(World world)
    {
        _owned.Clear();
        foreach (var site in population.Sites)
            if ((uint)site.Index < (uint)population.SiteFactions.Count && world.IsPlayerFaction(population.SiteFactions[site.Index]))
                _owned.Add(FoliageWorld.TownKey(site.Position.X, site.Position.Z));

        if (levels.FoliageOwnership.SetEquals(_owned)) return;

        var tracked = navigation.TrackedZones;
        levels.SetFoliageOwnership(_owned);
        navigation.NewIncarnation();
        foreach (var zone in tracked)
            navigation.RebuildZone(zone);
    }

    public void Suspend(World world)
    {
        if (!ReferenceEquals(_active, world))
            return;
        // Content caches retain this snapshot until the replacement publishes its ownership or the content is disposed.
        _active = null;
    }
}
