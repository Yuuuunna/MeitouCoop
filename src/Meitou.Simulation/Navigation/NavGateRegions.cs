using System.Numerics;
using Meitou.Simulation.Locks;

namespace Meitou.Simulation.Navigation;

/// <summary>
/// The gate codes of a <see cref="NavWorld"/>: the original's gate-code pass run over Meitou's navmesh (docs/game/pathfinding.md "Gate codes";
/// <c>FUN_1402ef4a0</c>). The gates are the loaded GatewayBuildings with a first door, by their side points (<see cref="GateSide"/>); each gets a
/// first and a second code, and the faces of the regions flooded from them get theirs. Immutable once made; safe from any thread.
/// </summary>
public sealed class NavGateRegions : IGateRegions
{
    /// <summary>
    /// No gates and no navmesh: every point is off the navmesh (-1).
    /// </summary>
    public static readonly NavGateRegions Empty = new(NavWorld.Empty, [], [], new Dictionary<string, GateSide>(StringComparer.Ordinal), [], []);

    /// <summary>
    /// The navmesh the codes label; points are looked up on it.
    /// </summary>
    readonly NavWorld _world;
    /// <summary>
    /// The code written into each labelled face, by polygon key; a face not in it has none.
    /// </summary>
    readonly Dictionary<long, int> _codes;
    /// <summary>
    /// The interior polygons' codes, their buildings' (<see cref="GateInteriorCodes"/>).
    /// </summary>
    readonly Dictionary<long, int> _inside;
    /// <summary>
    /// The gates' side points, by building.
    /// </summary>
    readonly Dictionary<string, GateSide> _sides;

    /// <summary>
    /// Wraps a pass's or carried-over result.
    /// </summary>
    NavGateRegions(NavWorld world, Dictionary<long, int> codes, Dictionary<long, int> inside, Dictionary<string, GateSide> sides,
            IReadOnlyList<GateLink> gates, IReadOnlyList<string> log)
    {
        _world = world;
        _codes = codes;
        _inside = inside;
        _sides = sides;
        Gates = gates;
        Log = log;
    }

    /// <inheritdoc/>
    public IReadOnlyList<GateLink> Gates { get; }

    /// <summary>
    /// What the pass reported, in the original's words where it logs (a flood without a start face, a flood that failed, several code 0 regions).
    /// </summary>
    public IReadOnlyList<string> Log { get; }

    /// <inheritdoc/>
    public GateSide? SidesOf(string building) => _sides.TryGetValue(building, out var sides) ? sides : null;

    /// <summary>
    /// The code of an object at <paramref name="at"/>: <c>NavMesh::getGateCode</c> there, except that in an interior it is its building's
    /// (<see cref="GateInteriorCodes"/>; the original keeps each object's code on the object, and what is inside a building takes the building's).
    /// </summary>
    public int CodeAt(Vector3 at)
    {
        if (!GateFaces.TryFace(_world, at, out var face)) return -1;

        return _inside.TryGetValue(face.Key, out int code) ? code : GateFaces.CodeOf(_world, _codes, face);
    }

    /// <summary>
    /// Runs the gate-code pass over <paramref name="world"/>: the gates are the side points its zone meshes hold
    /// (<see cref="ZoneNavMesh.GateSides"/>), by zone (X, then Z) and then as gathered, each building once. The connection tests keep
    /// <paramref name="footprint"/> clear: the default race's <c>pathfind footprint radius</c> (<c>FUN_1402ef4a0</c>).
    /// </summary>
    public static NavGateRegions Label(NavWorld world, float footprint = GateCodeFlood.DefaultFootprint, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var gates = GatesOf(world, cancellation);
        if (gates.Count == 0)
            return new NavGateRegions(world, [], GateInteriorCodes.Of(world, [], cancellation), new Dictionary<string, GateSide>(StringComparer.Ordinal), [], []);

        var pass = new GateCodePass(world, gates, footprint, cancellation);
        pass.Run();
        var links = gates.Select((g, i) => new GateLink(g.Building, [pass.First[i], pass.Second[i]])).ToList();
        return new NavGateRegions(world, pass.Codes, GateInteriorCodes.Of(world, pass.Codes, cancellation),
            gates.ToDictionary(g => g.Building, StringComparer.Ordinal), links, pass.Log);
    }

    /// <summary>
    /// Reuses this labelling on <paramref name="nextWorld"/> when only distant gate-free, interior-free zones changed and no existing gate
    /// connectivity or flood can be affected; returns null when a full relabel is required.
    /// </summary>
    internal NavGateRegions? TryCarryOver(NavWorld nextWorld)
    {
        if (ReferenceEquals(_world, nextWorld)) return this;
        if (Gates.Count > 0 && Log.Count > 0) return null;

        bool slotsShifted = false;
        var slotRemap = new int[_world.ZoneCount];
        for (int oldSlot = 0; oldSlot < _world.ZoneCount; oldSlot++)
        {
            var oldMesh = _world.Mesh(oldSlot);
            var zone = new Meitou.Data.World.ZoneCoordinate(oldMesh.ZoneX, oldMesh.ZoneZ);
            if (!nextWorld.TryGetSlot(zone, out int newSlot))
            {
                if (Gates.Count > 1 || ZoneAffectsGates(oldMesh)) return null;

                slotRemap[oldSlot] = -1;
                slotsShifted = true;
                continue;
            }

            if (!ReferenceEquals(oldMesh, nextWorld.Mesh(newSlot)))
                return null;

            slotRemap[oldSlot] = newSlot;
            if (newSlot != oldSlot) slotsShifted = true;
        }

        for (int newSlot = 0; newSlot < nextWorld.ZoneCount; newSlot++)
        {
            var nextMesh = nextWorld.Mesh(newSlot);
            var zone = new Meitou.Data.World.ZoneCoordinate(nextMesh.ZoneX, nextMesh.ZoneZ);
            if (_world.Contains(zone)) continue;
            if (ZoneAffectsGates(nextMesh)) return null;
        }

        if (!slotsShifted)
            return new NavGateRegions(nextWorld, _codes, _inside, _sides, Gates, Log);

        var remappedCodes = RemapKeys(_codes, slotRemap);
        var remappedInside = RemapKeys(_inside, slotRemap);
        if (remappedCodes is null || remappedInside is null) return null;

        return new NavGateRegions(nextWorld, remappedCodes, remappedInside, _sides, Gates, Log);
    }

    /// <summary>
    /// Returns whether <paramref name="mesh"/> contains gates, building interiors/code points, or lies within <see cref="GateCodeFlood.FloodRadius"/>
    /// of any existing gate side point.
    /// </summary>
    bool ZoneAffectsGates(ZoneNavMesh mesh)
    {
        if (mesh.GateSides is { Length: > 0 } || mesh.BuildingIds is { Length: > 0 } || mesh.CodePoints is { Length: > 0 })
            return true;

        float reach = GateCodeFlood.FloodRadius;
        float reachSq = reach * reach;
        foreach (var side in _sides.Values)
        {
            if (BoxDistanceSq(mesh.BoundsMin, mesh.BoundsMax, side.First) <= reachSq) return true;
            if (BoxDistanceSq(mesh.BoundsMin, mesh.BoundsMax, side.Second) <= reachSq) return true;
        }

        return false;
    }

    /// <summary>
    /// Squared XZ distance from <paramref name="point"/> to the axis-aligned box [<paramref name="min"/>, <paramref name="max"/>].
    /// </summary>
    static float BoxDistanceSq(Vector2 min, Vector2 max, Vector3 point)
    {
        float dx = MathF.Max(MathF.Max(min.X - point.X, point.X - max.X), 0);
        float dz = MathF.Max(MathF.Max(min.Y - point.Z, point.Z - max.Y), 0);
        return dx * dx + dz * dz;
    }

    /// <summary>
    /// Remaps polygon keys across shifted <see cref="NavWorld"/> slots; returns null if any labelled polygon belonged to a removed slot.
    /// </summary>
    static Dictionary<long, int>? RemapKeys(Dictionary<long, int> source, int[] slotRemap)
    {
        if (source.Count == 0) return source;

        var result = new Dictionary<long, int>(source.Count);
        foreach (var (key, code) in source)
        {
            int newSlot = slotRemap[(int)(key >> 32)];
            if (newSlot < 0) return null;

            result[new NavRef(newSlot, unchecked((int)key)).Key] = code;
        }

        return result;
    }

    /// <summary>
    /// The gate list (<c>FUN_1402eab70</c>) of the loaded meshes.
    /// </summary>
    static List<GateSide> GatesOf(NavWorld world, CancellationToken cancellation)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gates = new List<GateSide>();
        var slots = Enumerable.Range(0, world.ZoneCount)
            .OrderBy(s => world.Mesh(s).ZoneX)
            .ThenBy(s => world.Mesh(s).ZoneZ);
        foreach (int s in slots)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var side in world.Mesh(s).GateSides ?? [])
                if (seen.Add(side.Building)) gates.Add(side);
        }

        return gates;
    }
}
