using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Production;

/// <summary>
/// Town placements by key and machine-capable targets by zone. Built once per catalogue revision and shared by all observers.
/// </summary>
sealed class TownWorkIndex
{
    /// <summary>
    /// The building lists used to build both lookups and the spatial index.
    /// </summary>
    public int Revision { get; }

    /// <summary>
    /// Placements by run-time key with the owning town's faction and site index.
    /// </summary>
    public readonly Dictionary<string, (TownBuilding Building, int Owner, int Site)> Buildings = new(StringComparer.Ordinal);

    /// <summary>
    /// All layout objects by canonical id, including those that cannot be selected for work.
    /// </summary>
    public readonly Dictionary<string, (TownBuilding House, TownLayoutBuilding Piece, int Owner, int Site)> Pieces = new(StringComparer.Ordinal);

    /// <summary>
    /// A null piece names the building itself.
    /// </summary>
    readonly List<(TownBuilding Building, TownPiece? Piece)> _targets = [];

    /// <summary>
    /// Slots by the target's own zone, including pieces across a zone boundary from their house.
    /// </summary>
    readonly ObservationIndex _zones = new();

    /// <summary>
    /// Index only the final placement of each key for observation, in catalogue order.
    /// </summary>
    public TownWorkIndex(ProductionSystem production, PopulationData data)
    {
        Revision = data.BuildingsRevision;
        foreach (var town in data.Sites) IndexTown(town, data.FactionOfSite(town.Index));

        foreach (var (building, _, _) in Buildings.Values)
        {
            if (production.Data(building.BuildingId) is not null) Add(building, null);

            foreach (var piece in building.Pieces)
                if (production.Data(piece.RecordId) is not null) Add(building, piece);
        }
    }

    /// <summary>
    /// Index the town's buildings and their interior and exterior layouts for direct lookup.
    /// </summary>
    void IndexTown(TownSite town, int owner)
    {
        foreach (var building in town.Buildings)
        {
            Buildings[building.Key] = (building, owner, town.Index);
            foreach (var piece in building.LayoutBuildings) Pieces[piece.Id] = (building, piece, owner, town.Index);
        }
    }

    /// <summary>
    /// Files a placement once, independently of whether its parent currently stands.
    /// </summary>
    void Add(TownBuilding building, TownPiece? piece)
    {
        _zones.Add(piece?.Position ?? building.Position, _targets.Count);
        _targets.Add((building, piece));
    }

    /// <summary>
    /// Resolve visible candidates against live fixtures, checking each visible parent once per query.
    /// </summary>
    public IEnumerable<BuildSite> Visible(World world, IReadOnlyList<Vector3> anchors, float radius, Func<Vector3, bool> visible)
    {
        TownBuilding? last = null;
        bool destroyed = false;
        foreach (int slot in _zones.Candidates(anchors, radius))
        {
            var (building, piece) = _targets[slot];
            if (!visible(piece?.Position ?? building.Position)) continue;

            if (!ReferenceEquals(building, last)) destroyed = world.Fixtures.IsDestroyed(building);
            last = building;
            if (destroyed) continue;

            if (Resolve(world, building, piece) is { } site) yield return site;
        }
    }

    /// <summary>
    /// Use the indexed layout when present. A standalone selectable piece supplies its own placement metadata.
    /// </summary>
    BuildSite? Resolve(World world, TownBuilding building, TownPiece? piece)
    {
        if (piece is null) return world.Fixtures.GetTownMachineSite(world, building);
        if (Pieces.TryGetValue(piece.Id, out var layout) && ReferenceEquals(layout.House, building))
            return world.Fixtures.GetTownPieceMachineSite(world, building, layout.Piece);

        return world.Fixtures.GetTownPieceMachineSite(world, building, piece);
    }
}
