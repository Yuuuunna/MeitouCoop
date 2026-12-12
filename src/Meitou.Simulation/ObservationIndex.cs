using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation.Population;

namespace Meitou.Simulation;

/// <summary>
/// Source slots by position for one published list or town catalogue. Callers apply exact sight and permission checks.
/// </summary>
sealed class ObservationIndex
{
    /// <summary>
    /// Each slot belongs to one zone even when several observers can see it.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, List<int>> _zones = [];

    /// <summary>
    /// Index one slot at its own ground position.
    /// </summary>
    public void Add(Vector3 at, int slot)
    {
        var zone = WorldLayout.ZoneOf(at.X, at.Z);
        if (!_zones.TryGetValue(zone, out var slots)) _zones.Add(zone, slots = []);
        slots.Add(slot);
    }

    /// <summary>
    /// Visit overlapping observation zones once and preserve source order for site revisions and oldest-first drops.
    /// </summary>
    public List<int> Candidates(IReadOnlyList<Vector3> anchors, float radius)
    {
        var zones = new HashSet<ZoneCoordinate>();
        foreach (var anchor in anchors) ZoneActivation.AddZonesInBox(anchor, radius, 0, zones);

        var slots = new List<int>();
        foreach (var zone in zones)
            if (_zones.TryGetValue(zone, out var bucket)) slots.AddRange(bucket);

        slots.Sort();
        return slots;
    }
}
