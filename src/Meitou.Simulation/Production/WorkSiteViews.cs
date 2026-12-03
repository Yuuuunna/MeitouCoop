using System.Numerics;
using Meitou.Simulation.Construction;

namespace Meitou.Simulation.Production;

/// <summary>
/// What a work site is (<see cref="WorkSiteSnapshot.Kind"/>); room for more kinds.
/// </summary>
public enum WorkSiteKind : byte
{
    /// <summary>
    /// A player-built building or machine (also in <see cref="WorldSnapshot.Buildings"/>).
    /// </summary>
    Building,
    /// <summary>
    /// A natural resource node: a rock of the terrain mined in place.
    /// </summary>
    ResourceNode,
    /// <summary>
    /// A town building's machine the player's characters work (a town work site).
    /// </summary>
    TownMachine,
    /// <summary>
    /// A town's training dummy.
    /// </summary>
    TrainingDummy,
    /// <summary>
    /// A town's seat or workstation.
    /// </summary>
    Seat,
}

/// <summary>
/// A site a job of the player's characters names (<see cref="WorldSnapshot.WorkSites"/>): its id as the jobs and commands name it, its BUILDING
/// record, its name, its kind, its owning faction (-1 none) and its position.
/// </summary>
public sealed record WorkSiteSnapshot(string Id, string Record, string Name, WorkSiteKind Kind, int Owner, Vector3 Position)
{
    public ulong SiteRevision { get; init; }
}

/// <summary>
/// The work sites of the player's jobs (<see cref="ProductionSystem.WorkSitesView"/>): the last list is handed out again while the sites are the
/// same, so a reader keyed on its reference does not lay it out again every frame.
/// </summary>
sealed class WorkSiteViews
{
    /// <summary>
    /// The list last handed out; never changed once published.
    /// </summary>
    WorkSiteSnapshot[] _published = [];

    /// <summary>
    /// Last local authority projection and the public snapshot it was built from.
    /// </summary>
    (WorkSiteSnapshot[]? Source, WorkSiteView[] View) _local = (null, []);

    /// <summary>
    /// Distinct targets named during the current publication.
    /// </summary>
    readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    /// <summary>
    /// Projected sites in first-job order.
    /// </summary>
    readonly List<WorkSiteSnapshot> _next = [];

    /// <summary>
    /// Projects the sites named by living player characters' jobs, in slot and job order.
    /// </summary>
    public IReadOnlyList<WorkSiteSnapshot> Of(World world, ProductionSystem production)
    {
        _seen.Clear();
        _next.Clear();
        var table = world.Characters;
        var state = table.Previous;
        foreach (int slot in table.PlayerSlots)
        {
            if (!state[slot].Alive || table.Cold(slot) is not { Jobs.Count: > 0 } cold) continue;
            if (world.Players.RequiresExplicitControl && world.Players.ControlOf(table.IdOf(slot)) is null) continue;

            foreach (var job in cold.Jobs)
                if (job.Site is { } id && _seen.Add(id)) Add(world, production, id);
        }

        if (!System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_next).SequenceEqual(_published))
            _published = _next.ToArray();
        return _published;
    }

    /// <summary>
    /// Adds the resolved site, reusing the snapshot if the projected details agree.
    /// </summary>
    void Add(World world, ProductionSystem production, string id)
    {
        var previous = _next.Count < _published.Length ? _published[_next.Count] : null;
        if (production.WorkSiteOf(world, id, previous) is { } site) _next.Add(site);
    }

    /// <summary>
    /// Maps the worksite snapshots to the local command view only when they change.
    /// </summary>
    public IReadOnlyList<WorkSiteView> Local(World world, ProductionSystem production)
    {
        Of(world, production);
        if (ReferenceEquals(_local.Source, _published)) return _local.View;

        var local = new WorkSiteView[_published.Length];
        for (int i = 0; i < local.Length; i++)
        {
            var site = _published[i];
            local[i] = new(site.Id, site.Position, site.Owner, site.SiteRevision) { Record = site.Record, Name = site.Name, Kind = site.Kind };
        }

        _local = (_published, local);
        return local;
    }

    /// <summary>
    /// What kind of site <paramref name="id"/> is.
    /// </summary>
    public static WorkSiteKind KindOf(World world, string id, BuildSite? source = null)
    {
        if (source is { LevelMachine: true }) return WorkSiteKind.TownMachine;
        if (world.Buildings.Find(id) is { } built) return built.LevelMachine ? WorkSiteKind.TownMachine : WorkSiteKind.Building;
        if (ProductionSystem.IsNatural(id)) return WorkSiteKind.ResourceNode;
        return Locks.FixtureRegistry.IsDummy(id) ? WorkSiteKind.TrainingDummy : WorkSiteKind.Seat;
    }
}
