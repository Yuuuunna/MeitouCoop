using System.Numerics;
using Meitou.Data.World;

namespace Meitou.Simulation.Navigation;

/// <summary>
/// Precomputed per-zone closure topology (connected components under <see cref="SeedPruner"/> passability, unloaded-border ground components,
/// border seeds per component, and border-side masks). Immutable once built.
/// </summary>
internal sealed class ZoneClosureData
{
    /// <summary>
    /// The four neighbours of a zone: -X, +X, -Z, +Z (opposite of <c>dir</c> is <c>dir ^ 1</c>).
    /// </summary>
    public static readonly (int Dx, int Dz)[] Sides = [(-1, 0), (1, 0), (0, -1), (0, 1)];

    /// <summary>
    /// The seed reach this closure data's border seeds were built for.
    /// </summary>
    public readonly float SeedDistance;

    /// <summary>
    /// Connected component index per polygon.
    /// </summary>
    public readonly int[] ComponentOf;

    /// <summary>
    /// Total number of connected components in the zone mesh.
    /// </summary>
    public readonly int ComponentCount;

    /// <summary>
    /// For each component, the polygon indices that are not kept by the zone's own base seeds (<c>!mesh.Kept[p]</c>).
    /// </summary>
    public readonly int[][] UnkeptPolygons;

    /// <summary>
    /// Per side (0..3), distinct components that have an unkept open border edge at ground level.
    /// </summary>
    public readonly int[][] UnloadedBorderComponents;

    /// <summary>
    /// Per side (0..3), border seeds emitted by base-kept polygons (<c>mesh.Kept[p]</c>).
    /// </summary>
    public readonly Vector3[][] BaseBorderSeeds;

    /// <summary>
    /// Per side (0..3), border seeds emitted by each component's unkept polygons when that component becomes active.
    /// </summary>
    public readonly Dictionary<int, Vector3[]>[] ComponentBorderSeeds;

    /// <summary>
    /// Per component, 4-bit mask of sides (bit <c>1 &lt;&lt; dir</c>) where an unkept polygon in that component has any open border edge.
    /// </summary>
    public readonly byte[] UnkeptBorderSideMask;

    /// <summary>
    /// Stores precomputed closure topology arrays.
    /// </summary>
    ZoneClosureData(
        float seedDistance,
        int[] componentOf,
        int componentCount,
        int[][] unkeptPolygons,
        int[][] unloadedBorderComponents,
        Vector3[][] baseBorderSeeds,
        Dictionary<int, Vector3[]>[] componentBorderSeeds,
        byte[] unkeptBorderSideMask)
    {
        SeedDistance = seedDistance;
        ComponentOf = componentOf;
        ComponentCount = componentCount;
        UnkeptPolygons = unkeptPolygons;
        UnloadedBorderComponents = unloadedBorderComponents;
        BaseBorderSeeds = baseBorderSeeds;
        ComponentBorderSeeds = componentBorderSeeds;
        UnkeptBorderSideMask = unkeptBorderSideMask;
    }

    /// <summary>
    /// Builds the immutable closure topology of <paramref name="mesh"/> for <paramref name="seedDistance"/>.
    /// </summary>
    public static ZoneClosureData Build(ZoneNavMesh mesh, float seedDistance)
    {
        var componentOf = BuildComponents(mesh, out int componentCount);
        var unkeptPolygons = GroupUnkeptPolygons(mesh, componentOf, componentCount);
        var unloadedBorder = new int[4][];
        var baseSeeds = new Vector3[4][];
        var compSeeds = new Dictionary<int, Vector3[]>[4];
        var borderMask = new byte[componentCount];

        for (int dir = 0; dir < 4; dir++)
        {
            BuildSide(
                mesh,
                componentOf,
                dir,
                seedDistance,
                out unloadedBorder[dir],
                out baseSeeds[dir],
                out compSeeds[dir],
                borderMask);
        }

        return new ZoneClosureData(
            seedDistance,
            componentOf,
            componentCount,
            unkeptPolygons,
            unloadedBorder,
            baseSeeds,
            compSeeds,
            borderMask);
    }

    /// <summary>
    /// Finds all components of <paramref name="mesh"/> with an unkept polygon within <paramref name="reach"/> of <paramref name="seed"/>.
    /// </summary>
    public void MatchComponents(ZoneNavMesh mesh, Vector3 seed, float reach, HashSet<int> into)
    {
        if (mesh.PolygonCount == 0) return;

        var ix = mesh.Index;
        int cx0 = ix.Col(seed.X - reach - mesh.BoundsMin.X);
        int cx1 = ix.Col(seed.X + reach - mesh.BoundsMin.X);
        int cz0 = ix.Row(seed.Z - reach - mesh.BoundsMin.Y);
        int cz1 = ix.Row(seed.Z + reach - mesh.BoundsMin.Y);
        for (int z = cz0; z <= cz1; z++)
        {
            for (int x = cx0; x <= cx1; x++)
                MatchCell(mesh, ix, ix.Cells[z * ix.Columns + x], seed, reach, into);
        }
    }

    /// <summary>
    /// Tests all polygons in one spatial cell against <paramref name="seed"/> and records matched unkept components.
    /// </summary>
    void MatchCell(ZoneNavMesh mesh, ZoneNavMesh.PointIndex ix, int[] cell, Vector3 seed, float reach, HashSet<int> into)
    {
        foreach (int p in cell)
        {
            if (mesh.Kept[p]) continue;
            if (seed.X < ix.Min[p].X - reach || seed.X > ix.Max[p].X + reach || seed.Z < ix.Min[p].Y - reach || seed.Z > ix.Max[p].Y + reach)
                continue;
            if (mesh.DistanceXz(p, seed.X, seed.Z) > reach) continue;

            float y = mesh.HeightAt(p, Math.Clamp(seed.X, ix.Min[p].X, ix.Max[p].X), Math.Clamp(seed.Z, ix.Min[p].Y, ix.Max[p].Y));
            if (MathF.Abs(y - seed.Y) > reach) continue;

            into.Add(ComponentOf[p]);
        }
    }

    /// <summary>
    /// Computes connected components under the same passable-neighbour rule as <see cref="SeedPruner"/>.
    /// </summary>
    static int[] BuildComponents(ZoneNavMesh mesh, out int count)
    {
        int n = mesh.PolygonCount;
        var id = new int[n];
        Array.Fill(id, -1);
        count = 0;
        var stack = new Stack<int>();
        int portalsBelow = mesh.InteriorStart;
        for (int p = 0; p < n; p++)
        {
            if (id[p] >= 0) continue;

            id[p] = count;
            stack.Push(p);
            FloodComponent(mesh, id, stack, count, portalsBelow);
            count++;
        }

        return id;
    }

    /// <summary>
    /// Floods one connected component from <paramref name="stack"/>.
    /// </summary>
    static void FloodComponent(ZoneNavMesh mesh, int[] id, Stack<int> stack, int label, int portalsBelow)
    {
        while (stack.Count > 0)
        {
            int c = stack.Pop();
            var nb = mesh.Neighbours[c];
            for (int k = 0; k < nb.Length; k++)
            {
                int q = nb[k];
                if (q < 0 || id[q] >= 0) continue;
                if (c < portalsBelow && SeedPruner.Narrow(mesh.Vertices, mesh.Polygons, mesh.Neighbours, c, k)) continue;

                id[q] = label;
                stack.Push(q);
            }

            var links = mesh.LinksOf(c);
            for (int i = 1; i < links.Length; i += 2)
            {
                int q = links[i];
                if (id[q] >= 0) continue;

                id[q] = label;
                stack.Push(q);
            }
        }
    }

    /// <summary>
    /// Groups unkept polygon indices by component for fast kept-mask materialisation.
    /// </summary>
    static int[][] GroupUnkeptPolygons(ZoneNavMesh mesh, int[] componentOf, int componentCount)
    {
        var counts = new int[componentCount];
        for (int p = 0; p < mesh.PolygonCount; p++)
            if (!mesh.Kept[p]) counts[componentOf[p]]++;

        var result = new int[componentCount][];
        for (int c = 0; c < componentCount; c++)
            result[c] = counts[c] == 0 ? [] : new int[counts[c]];

        Array.Clear(counts);
        for (int p = 0; p < mesh.PolygonCount; p++)
        {
            if (mesh.Kept[p]) continue;

            int c = componentOf[p];
            result[c][counts[c]++] = p;
        }

        return result;
    }

    /// <summary>
    /// Scans all border edges on side <paramref name="dir"/> in a single pass to populate ground-border components, border seeds and masks.
    /// </summary>
    static void BuildSide(
        ZoneNavMesh mesh,
        int[] componentOf,
        int dir,
        float reach,
        out int[] unloadedComps,
        out Vector3[] baseSeeds,
        out Dictionary<int, Vector3[]> compSeeds,
        byte[] borderMask)
    {
        var (dx, dz) = Sides[dir];
        float line = dx > 0 ? mesh.BoundsMax.X : dx < 0 ? mesh.BoundsMin.X : dz > 0 ? mesh.BoundsMax.Y : mesh.BoundsMin.Y;
        var terrain = mesh.Terrain;
        var unloadedSet = new HashSet<int>();
        var baseList = new List<Vector3>();
        var compLists = new Dictionary<int, List<Vector3>>();
        byte bit = (byte)(1 << dir);

        for (int p = 0; p < mesh.PolygonCount; p++)
        {
            var poly = mesh.Polygons[p];
            var nb = mesh.Neighbours[p];
            bool baseKept = mesh.Kept[p];
            int comp = componentOf[p];
            for (int k = 0; k < poly.Length; k++)
            {
                if (nb[k] >= 0) continue;

                var va = mesh.Vertices[poly[k]];
                var vb = mesh.Vertices[poly[(k + 1) % poly.Length]];
                float ca = dx != 0 ? va.X : va.Z;
                float cb = dx != 0 ? vb.X : vb.Z;
                if (!NavGeometry.OnLine(ca, cb, line)) continue;

                if (!baseKept)
                {
                    borderMask[comp] |= bit;
                    if (terrain is not null && IsGroundBorder(terrain, va, vb)) unloadedSet.Add(comp);
                }

                if (mesh.HasLink(p, k)) continue;

                var target = baseKept ? baseList : GetOrCreate(compLists, comp);
                AddEdgeSeeds(va, vb, reach, target);
            }
        }

        unloadedComps = unloadedSet.Count == 0 ? [] : [.. unloadedSet];
        baseSeeds = baseList.Count == 0 ? [] : [.. baseList];
        compSeeds = new Dictionary<int, Vector3[]>(compLists.Count);
        foreach (var (comp, list) in compLists)
            if (list.Count > 0) compSeeds[comp] = [.. list];
    }

    /// <summary>
    /// Returns whether the midpoint of edge (<paramref name="va"/>, <paramref name="vb"/>) is within <see cref="SeedPruner.BorderGroundSlack"/>
    /// of the terrain or water surface.
    /// </summary>
    static bool IsGroundBorder(HeightWindow terrain, Vector3 va, Vector3 vb)
    {
        var mid = (va + vb) * 0.5f;
        if (!terrain.TryHeightAt(mid.X, mid.Z, out float ground)) return false;

        return MathF.Abs(mid.Y - MathF.Max(ground, WorldWater.Height)) <= SeedPruner.BorderGroundSlack;
    }

    /// <summary>
    /// Appends the three seed points of a border edge (matching <see cref="ZoneKeptClosure"/>'s reach rule).
    /// </summary>
    static void AddEdgeSeeds(Vector3 va, Vector3 vb, float reach, List<Vector3> seeds)
    {
        float length = Vector3.Distance(va, vb);
        if (length < 1e-3f) return;

        float t = Math.Min(0.5f, reach / length);
        seeds.Add(Vector3.Lerp(va, vb, t));
        seeds.Add(Vector3.Lerp(va, vb, 0.5f));
        seeds.Add(Vector3.Lerp(va, vb, 1 - t));
    }

    /// <summary>
    /// Returns the seed list for <paramref name="comp"/>, creating one if absent.
    /// </summary>
    static List<Vector3> GetOrCreate(Dictionary<int, List<Vector3>> map, int comp)
    {
        if (!map.TryGetValue(comp, out var list)) map[comp] = list = [];
        return list;
    }
}

/// <summary>
/// Precomputed directed component-to-component reachability links from one zone across side <c>dir</c> into its loaded neighbour.
/// Immutable once built and shared across closure snapshots while neither zone changes.
/// </summary>
internal sealed class ZonePairLinks
{
    /// <summary>
    /// Empty link table when no border seed reaches any unkept component of the neighbour.
    /// </summary>
    public static readonly ZonePairLinks Empty = new([], [], []);

    /// <summary>
    /// Neighbour components reached by the source zone's base-kept border seeds.
    /// </summary>
    public readonly int[] BaseTargets;

    /// <summary>
    /// For each source component that reaches neighbour components, the distinct target component indices.
    /// </summary>
    public readonly Dictionary<int, int[]> Forward;

    /// <summary>
    /// Reverse index: for each target component in the neighbour, the distinct source components that reach it.
    /// </summary>
    public readonly Dictionary<int, int[]> Reverse;

    /// <summary>
    /// Stores precomputed directed component reachability links.
    /// </summary>
    ZonePairLinks(int[] baseTargets, Dictionary<int, int[]> forward, Dictionary<int, int[]> reverse)
    {
        BaseTargets = baseTargets;
        Forward = forward;
        Reverse = reverse;
    }

    /// <summary>
    /// Computes the component reachability links from <paramref name="from"/> in direction <paramref name="dir"/> into <paramref name="toMesh"/>.
    /// </summary>
    public static ZonePairLinks Build(ZoneClosureData from, int dir, ZoneNavMesh toMesh, ZoneClosureData toData, float reach)
    {
        var hit = new HashSet<int>();
        foreach (var seed in from.BaseBorderSeeds[dir])
            toData.MatchComponents(toMesh, seed, reach, hit);
        var baseTargets = hit.Count == 0 ? [] : hit.ToArray();

        var forward = new Dictionary<int, int[]>();
        var reverseLists = new Dictionary<int, List<int>>();
        foreach (var (srcComp, seeds) in from.ComponentBorderSeeds[dir])
        {
            hit.Clear();
            foreach (var seed in seeds)
                toData.MatchComponents(toMesh, seed, reach, hit);
            if (hit.Count == 0) continue;

            var targets = hit.ToArray();
            forward[srcComp] = targets;
            foreach (int dstComp in targets)
            {
                if (!reverseLists.TryGetValue(dstComp, out var rev)) reverseLists[dstComp] = rev = [];
                rev.Add(srcComp);
            }
        }

        if (baseTargets.Length == 0 && forward.Count == 0) return Empty;

        var reverse = new Dictionary<int, int[]>(reverseLists.Count);
        foreach (var (dstComp, rev) in reverseLists)
            reverse[dstComp] = [.. rev];

        return new ZonePairLinks(baseTargets, forward, reverse);
    }
}

/// <summary>
/// Immutable incremental closure state over the loaded zones. Updates use delete-and-rederive (DRed) propagation on the component graph,
/// structurally sharing unchanged zones' <see cref="ZonePairLinks"/>, activation masks and kept arrays.
/// </summary>
internal sealed class ClosureSnapshot
{
    /// <summary>
    /// The empty closure state (no loaded zones).
    /// </summary>
    public static readonly ClosureSnapshot Empty = new([], [], [], [], [], []);

    /// <summary>
    /// Loaded full zone meshes (with pruned polygons intact).
    /// </summary>
    public readonly Dictionary<ZoneCoordinate, ZoneNavMesh> Full;

    /// <summary>
    /// Resolved kept polygon mask per loaded zone.
    /// </summary>
    public readonly Dictionary<ZoneCoordinate, bool[]> LiveKept;

    /// <summary>
    /// Active component flags per loaded zone.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, bool[]> _activated;

    /// <summary>
    /// Precomputed cross-border component links keyed by (source zone, side direction).
    /// </summary>
    readonly Dictionary<(ZoneCoordinate Zone, int Dir), ZonePairLinks> _links;

    /// <summary>
    /// Standing points kept per zone via <see cref="NavMeshService.KeepAt"/>.
    /// </summary>
    public readonly Dictionary<ZoneCoordinate, List<Vector3>> Standing;

    /// <summary>
    /// Component indices matched by <see cref="Standing"/> points per zone.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, HashSet<int>> _standingComps;

    /// <summary>
    /// Constructs a closure snapshot from its immutable tables.
    /// </summary>
    ClosureSnapshot(
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> liveKept,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate Zone, int Dir), ZonePairLinks> links,
        Dictionary<ZoneCoordinate, List<Vector3>> standing,
        Dictionary<ZoneCoordinate, HashSet<int>> standingComps)
    {
        Full = full;
        LiveKept = liveKept;
        _activated = activated;
        _links = links;
        Standing = standing;
        _standingComps = standingComps;
    }

    /// <summary>
    /// Returns a new snapshot with <see cref="Standing"/> cleared (e.g. on incarnation change), recomputing affected components incrementally.
    /// </summary>
    public ClosureSnapshot ClearStanding(float seedDistance, out HashSet<ZoneCoordinate> changed)
    {
        if (Standing.Count == 0)
        {
            changed = [];
            return this;
        }

        var activated = new Dictionary<ZoneCoordinate, bool[]>(_activated);
        var deleteSeeds = new List<(ZoneCoordinate Zone, int Comp)>();
        foreach (var (zone, comps) in _standingComps)
        {
            if (!activated.TryGetValue(zone, out var active)) continue;

            foreach (int c in comps)
                if (active[c]) deleteSeeds.Add((zone, c));
        }

        var emptyStanding = new Dictionary<ZoneCoordinate, List<Vector3>>();
        var emptyStandingComps = new Dictionary<ZoneCoordinate, HashSet<int>>();
        var touched = RunDRed(Full, activated, _links, emptyStandingComps, deleteSeeds, [], seedDistance);
        var liveKept = MaterializeChanged(Full, LiveKept, _activated, activated, touched, [], seedDistance, out changed);
        return new ClosureSnapshot(Full, liveKept, activated, _links, emptyStanding, emptyStandingComps);
    }

    /// <summary>
    /// Applies zone removals and additions/replacements incrementally, returning the new snapshot and the set of zones whose kept mask changed.
    /// </summary>
    public ClosureSnapshot ApplyZones(
        IReadOnlySet<ZoneCoordinate> removed,
        IReadOnlyDictionary<ZoneCoordinate, ZoneNavMesh> added,
        float seedDistance,
        out HashSet<ZoneCoordinate> changed)
    {
        var full = new Dictionary<ZoneCoordinate, ZoneNavMesh>(Full);
        var liveKept = new Dictionary<ZoneCoordinate, bool[]>(LiveKept);
        var activated = new Dictionary<ZoneCoordinate, bool[]>(_activated);
        var links = new Dictionary<(ZoneCoordinate, int), ZonePairLinks>(_links);
        var standing = new Dictionary<ZoneCoordinate, List<Vector3>>(Standing);
        var standingComps = new Dictionary<ZoneCoordinate, HashSet<int>>(_standingComps);

        var deleteSeeds = new List<(ZoneCoordinate Zone, int Comp)>();
        var addSeeds = new List<(ZoneCoordinate Zone, int Comp)>();
        var forceChanged = new HashSet<ZoneCoordinate>();

        ProcessRemovals(removed, added, full, liveKept, activated, links, standing, standingComps, deleteSeeds, addSeeds, forceChanged, seedDistance);
        ProcessAdditions(added, full, activated, links, deleteSeeds, addSeeds, forceChanged, seedDistance);

        var touched = RunDRed(full, activated, links, standingComps, deleteSeeds, addSeeds, seedDistance, added.Keys);
        var nextLive = MaterializeChanged(full, liveKept, _activated, activated, touched, forceChanged, seedDistance, out changed);
        return new ClosureSnapshot(full, nextLive, activated, links, standing, standingComps);
    }

    /// <summary>
    /// Tests whether adding standing point <paramref name="at"/> in <paramref name="zone"/> expands into an unloaded border (when
    /// <paramref name="requireUnloadedBorder"/> is true), and if so returns the updated snapshot and the set of zones whose kept mask grew.
    /// </summary>
    public bool TryAddStanding(
        ZoneCoordinate zone,
        Vector3 at,
        float seedDistance,
        out ClosureSnapshot next,
        out HashSet<ZoneCoordinate> changed,
        bool requireUnloadedBorder = true)
    {
        next = this;
        changed = [];
        if (!Full.TryGetValue(zone, out var mesh)) return false;

        var data = mesh.ClosureData(seedDistance);
        var hit = new HashSet<int>();
        data.MatchComponents(mesh, at, seedDistance, hit);
        // Keep every match as support once the standing point is accepted, including components that currently have another root.
        if (hit.Count == 0) return false;

        var reached = TrialPropagate(zone, hit, seedDistance, out bool reachesUnloaded);
        if (reached.Count == 0 || (requireUnloadedBorder && !reachesUnloaded)) return false;

        var activated = new Dictionary<ZoneCoordinate, bool[]>(_activated);
        var standing = new Dictionary<ZoneCoordinate, List<Vector3>>(Standing);
        var standingComps = new Dictionary<ZoneCoordinate, HashSet<int>>(_standingComps);

        standing[zone] = standing.TryGetValue(zone, out var pts) ? [.. pts, at] : [at];
        var nextComps = standingComps.TryGetValue(zone, out var existing) ? new HashSet<int>(existing) : [];
        nextComps.UnionWith(hit);
        standingComps[zone] = nextComps;

        var touched = new HashSet<ZoneCoordinate>();
        var owned = new HashSet<ZoneCoordinate>();
        foreach (var (z, c) in reached)
        {
            if (owned.Add(z)) activated[z] = (bool[])activated[z].Clone();
            activated[z][c] = true;
            touched.Add(z);
        }

        var nextLive = MaterializeChanged(Full, LiveKept, _activated, activated, touched, [], seedDistance, out changed);
        next = new ClosureSnapshot(Full, nextLive, activated, _links, standing, standingComps);
        return true;
    }

    /// <summary>
    /// Runs a read-only forward BFS from newly matched components to determine the exact newly activated set and whether it reaches an unloaded border.
    /// </summary>
    HashSet<(ZoneCoordinate Zone, int Comp)> TrialPropagate(
        ZoneCoordinate startZone,
        HashSet<int> startComps,
        float seedDistance,
        out bool reachesUnloaded)
    {
        var visited = new HashSet<(ZoneCoordinate, int)>();
        var queue = new Queue<(ZoneCoordinate Zone, int Comp)>();
        reachesUnloaded = false;
        foreach (int c in startComps)
        {
            if (_activated[startZone][c]) continue;

            var node = (startZone, c);
            visited.Add(node);
            queue.Enqueue(node);
        }

        while (queue.TryDequeue(out var cur))
        {
            if (!reachesUnloaded) reachesUnloaded = ComponentTouchesUnloadedBorder(cur.Zone, cur.Comp, seedDistance);

            for (int dir = 0; dir < 4; dir++)
            {
                if (!_links.TryGetValue((cur.Zone, dir), out var pair) || !pair.Forward.TryGetValue(cur.Comp, out var targets))
                    continue;

                var (dx, dz) = ZoneClosureData.Sides[dir];
                var nextZone = new ZoneCoordinate(cur.Zone.X + dx, cur.Zone.Y + dz);
                var nextActive = _activated[nextZone];
                foreach (int target in targets)
                {
                    if (nextActive[target] || !visited.Add((nextZone, target))) continue;

                    queue.Enqueue((nextZone, target));
                }
            }
        }

        return visited;
    }

    /// <summary>
    /// Returns whether unkept component <paramref name="comp"/> of <paramref name="zone"/> has a border edge facing an unloaded in-grid neighbour.
    /// </summary>
    bool ComponentTouchesUnloadedBorder(ZoneCoordinate zone, int comp, float seedDistance)
    {
        byte mask = Full[zone].ClosureData(seedDistance).UnkeptBorderSideMask[comp];
        if (mask == 0) return false;

        for (int dir = 0; dir < 4; dir++)
        {
            if ((mask & (1 << dir)) == 0) continue;

            var (dx, dz) = ZoneClosureData.Sides[dir];
            var neighbour = new ZoneCoordinate(zone.X + dx, zone.Y + dz);
            if (neighbour.IsInsideGrid && !Full.ContainsKey(neighbour)) return true;
        }

        return false;
    }

    /// <summary>
    /// Retires the whole batch before detaching its links. Only surviving neighbours can receive seeds in the old component numbering.
    /// </summary>
    static void ProcessRemovals(
        IReadOnlySet<ZoneCoordinate> removed,
        IReadOnlyDictionary<ZoneCoordinate, ZoneNavMesh> added,
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> liveKept,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        Dictionary<ZoneCoordinate, List<Vector3>> standing,
        Dictionary<ZoneCoordinate, HashSet<int>> standingComps,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds,
        List<(ZoneCoordinate Zone, int Comp)> addSeeds,
        HashSet<ZoneCoordinate> forceChanged,
        float seedDistance)
    {
        foreach (var zone in removed.Concat(added.Keys))
        {
            if (!full.Remove(zone)) continue;

            liveKept.Remove(zone);
            activated.Remove(zone);
            standing.Remove(zone);
            standingComps.Remove(zone);
            forceChanged.Add(zone);
        }

        foreach (var zone in forceChanged)
            DetachZoneLinks(zone, full, activated, links, deleteSeeds, addSeeds, gainUnloadedBorder: !added.ContainsKey(zone), seedDistance);
    }

    /// <summary>
    /// Adds or replaces zones in the working tables, builds only adjacent pair links, and seeds propagation.
    /// </summary>
    static void ProcessAdditions(
        IReadOnlyDictionary<ZoneCoordinate, ZoneNavMesh> added,
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds,
        List<(ZoneCoordinate Zone, int Comp)> addSeeds,
        HashSet<ZoneCoordinate> forceChanged,
        float seedDistance)
    {
        foreach (var (zone, mesh) in added)
        {
            var data = mesh.ClosureData(seedDistance);
            full[zone] = mesh;
            activated[zone] = new bool[data.ComponentCount];
            forceChanged.Add(zone);
        }

        foreach (var (zone, mesh) in added)
            AttachZoneLinks(zone, mesh, full, activated, links, deleteSeeds, addSeeds, seedDistance);
    }

    /// <summary>
    /// Detaches links between <paramref name="zone"/> and its loaded neighbours, seeding deletes on lost targets and optionally unloaded-border roots.
    /// </summary>
    static void DetachZoneLinks(
        ZoneCoordinate zone,
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds,
        List<(ZoneCoordinate Zone, int Comp)> addSeeds,
        bool gainUnloadedBorder,
        float seedDistance)
    {
        for (int dir = 0; dir < 4; dir++)
        {
            var (dx, dz) = ZoneClosureData.Sides[dir];
            var neighbour = new ZoneCoordinate(zone.X + dx, zone.Y + dz);
            int opp = dir ^ 1;
            if (links.Remove((zone, dir), out var outgoing) && full.ContainsKey(neighbour) && activated.TryGetValue(neighbour, out var nActive))
                SeedDeletedTargets(neighbour, outgoing, nActive, deleteSeeds);

            links.Remove((neighbour, opp));
            if (!gainUnloadedBorder || !full.TryGetValue(neighbour, out var nMesh)) continue;

            foreach (int c in nMesh.ClosureData(seedDistance).UnloadedBorderComponents[opp])
                addSeeds.Add((neighbour, c));
        }
    }

    /// <summary>
    /// Attaches links for a newly added or replaced zone to its loaded neighbours and seeds unloaded-border or cross-border roots.
    /// </summary>
    static void AttachZoneLinks(
        ZoneCoordinate zone,
        ZoneNavMesh mesh,
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds,
        List<(ZoneCoordinate Zone, int Comp)> addSeeds,
        float seedDistance)
    {
        var data = mesh.ClosureData(seedDistance);
        for (int dir = 0; dir < 4; dir++)
        {
            var (dx, dz) = ZoneClosureData.Sides[dir];
            var neighbour = new ZoneCoordinate(zone.X + dx, zone.Y + dz);
            if (!full.TryGetValue(neighbour, out var nMesh))
            {
                foreach (int c in data.UnloadedBorderComponents[dir])
                    addSeeds.Add((zone, c));
                continue;
            }

            int opp = dir ^ 1;
            var nData = nMesh.ClosureData(seedDistance);
            if (activated.TryGetValue(neighbour, out var nActive))
            {
                foreach (int c in nData.UnloadedBorderComponents[opp])
                    if (nActive[c]) deleteSeeds.Add((neighbour, c));
            }

            if (!links.ContainsKey((zone, dir)))
            {
                var fwd = ZonePairLinks.Build(data, dir, nMesh, nData, seedDistance);
                links[(zone, dir)] = fwd;
                foreach (int target in fwd.BaseTargets)
                    addSeeds.Add((neighbour, target));
            }

            if (!links.ContainsKey((neighbour, opp)))
            {
                var rev = ZonePairLinks.Build(nData, opp, mesh, data, seedDistance);
                links[(neighbour, opp)] = rev;
                foreach (int target in rev.BaseTargets)
                    addSeeds.Add((zone, target));
            }
        }
    }

    /// <summary>
    /// Enqueues active components of <paramref name="neighbour"/> that were targeted by a removed <see cref="ZonePairLinks"/>.
    /// </summary>
    static void SeedDeletedTargets(
        ZoneCoordinate neighbour,
        ZonePairLinks outgoing,
        bool[] nActive,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds)
    {
        foreach (int target in outgoing.BaseTargets)
            if (nActive[target]) deleteSeeds.Add((neighbour, target));

        foreach (var targets in outgoing.Forward.Values)
            foreach (int target in targets)
                if (nActive[target]) deleteSeeds.Add((neighbour, target));
    }

    /// <summary>
    /// Seeds new edges only from sources that survived deletion. A neighbour previously kept by this very border
    /// must not seed a rootless cycle when the border closes. Rederived sources propagate through the regular work queue.
    /// </summary>
    static void SeedSurvivingNeighbours(
        ZoneCoordinate zone,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        List<(ZoneCoordinate Zone, int Comp)> addSeeds)
    {
        for (int dir = 0; dir < 4; dir++)
        {
            var (dx, dz) = ZoneClosureData.Sides[dir];
            var neighbour = new ZoneCoordinate(zone.X + dx, zone.Y + dz);
            if (!links.TryGetValue((neighbour, dir ^ 1), out var incoming)) continue;

            var active = activated[neighbour];
            foreach (var (source, targets) in incoming.Forward)
            {
                if (!active[source]) continue;

                foreach (int target in targets)
                    addSeeds.Add((zone, target));
            }
        }
    }

    /// <summary>
    /// Executes Delete-and-Rederive (DRed) on the component graph, returning all zones whose activation array was modified.
    /// </summary>
    static HashSet<ZoneCoordinate> RunDRed(
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        Dictionary<ZoneCoordinate, HashSet<int>> standingComps,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds,
        List<(ZoneCoordinate Zone, int Comp)> addSeeds,
        float seedDistance,
        IEnumerable<ZoneCoordinate>? additions = null)
    {
        var touched = new HashSet<ZoneCoordinate>();
        var owned = new HashSet<ZoneCoordinate>();
        var dirty = CollectDirtyDeletes(full, activated, links, deleteSeeds, touched, owned);

        if (additions is not null)
            foreach (var zone in additions)
                SeedSurvivingNeighbours(zone, activated, links, addSeeds);

        var queue = new Queue<(ZoneCoordinate Zone, int Comp)>();
        RederiveDirty(full, activated, links, standingComps, dirty, queue, seedDistance);
        foreach (var seed in addSeeds)
        {
            if (!full.ContainsKey(seed.Zone)) continue;
            if (activated[seed.Zone][seed.Comp]) continue;

            MarkActive(seed.Zone, seed.Comp, activated, touched, owned);
            queue.Enqueue(seed);
        }

        PropagateActive(full, activated, links, queue, touched, owned);
        return touched;
    }

    /// <summary>
    /// Delete phase: marks all active components reachable from <paramref name="deleteSeeds"/> as inactive and returns them.
    /// </summary>
    static HashSet<(ZoneCoordinate Zone, int Comp)> CollectDirtyDeletes(
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        List<(ZoneCoordinate Zone, int Comp)> deleteSeeds,
        HashSet<ZoneCoordinate> touched,
        HashSet<ZoneCoordinate> owned)
    {
        var dirty = new HashSet<(ZoneCoordinate, int)>();
        if (deleteSeeds.Count == 0) return dirty;

        var queue = new Queue<(ZoneCoordinate Zone, int Comp)>();
        foreach (var seed in deleteSeeds)
        {
            if (!full.ContainsKey(seed.Zone) || !activated[seed.Zone][seed.Comp]) continue;
            if (!dirty.Add(seed)) continue;

            ClearActive(seed.Zone, seed.Comp, activated, touched, owned);
            queue.Enqueue(seed);
        }

        while (queue.TryDequeue(out var cur))
        {
            for (int dir = 0; dir < 4; dir++)
            {
                if (!links.TryGetValue((cur.Zone, dir), out var pair) || !pair.Forward.TryGetValue(cur.Comp, out var targets))
                    continue;

                var (dx, dz) = ZoneClosureData.Sides[dir];
                var nextZone = new ZoneCoordinate(cur.Zone.X + dx, cur.Zone.Y + dz);
                if (!activated.TryGetValue(nextZone, out var nextActive)) continue;

                foreach (int target in targets)
                {
                    if (!nextActive[target] || !dirty.Add((nextZone, target))) continue;

                    ClearActive(nextZone, target, activated, touched, owned);
                    queue.Enqueue((nextZone, target));
                }
            }
        }

        return dirty;
    }

    /// <summary>
    /// Rederive phase: re-activates any dirty component that still has a valid root or an incoming edge from a surviving active component.
    /// </summary>
    static void RederiveDirty(
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        Dictionary<ZoneCoordinate, HashSet<int>> standingComps,
        HashSet<(ZoneCoordinate Zone, int Comp)> dirty,
        Queue<(ZoneCoordinate Zone, int Comp)> queue,
        float seedDistance)
    {
        foreach (var (zone, comp) in dirty)
        {
            if (!HasSurvivingSupport(zone, comp, full, activated, links, standingComps, seedDistance)) continue;

            activated[zone][comp] = true;
            queue.Enqueue((zone, comp));
        }
    }

    /// <summary>
    /// Returns whether (<paramref name="zone"/>, <paramref name="comp"/>) has a direct root or an active incoming neighbour component.
    /// </summary>
    static bool HasSurvivingSupport(
        ZoneCoordinate zone,
        int comp,
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        Dictionary<ZoneCoordinate, HashSet<int>> standingComps,
        float seedDistance)
    {
        if (standingComps.TryGetValue(zone, out var sc) && sc.Contains(comp)) return true;

        var data = full[zone].ClosureData(seedDistance);
        for (int dir = 0; dir < 4; dir++)
        {
            var (dx, dz) = ZoneClosureData.Sides[dir];
            var neighbour = new ZoneCoordinate(zone.X + dx, zone.Y + dz);
            if (!full.ContainsKey(neighbour))
            {
                if (Array.IndexOf(data.UnloadedBorderComponents[dir], comp) >= 0) return true;
                continue;
            }

            int opp = dir ^ 1;
            if (!links.TryGetValue((neighbour, opp), out var incoming)) continue;
            if (Array.IndexOf(incoming.BaseTargets, comp) >= 0) return true;
            if (!incoming.Reverse.TryGetValue(comp, out var sources)) continue;

            var nActive = activated[neighbour];
            foreach (int src in sources)
                if (nActive[src]) return true;
        }

        return false;
    }

    /// <summary>
    /// Forward BFS activating all components reachable from <paramref name="queue"/>.
    /// </summary>
    static void PropagateActive(
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> activated,
        Dictionary<(ZoneCoordinate, int), ZonePairLinks> links,
        Queue<(ZoneCoordinate Zone, int Comp)> queue,
        HashSet<ZoneCoordinate> touched,
        HashSet<ZoneCoordinate> owned)
    {
        while (queue.TryDequeue(out var cur))
        {
            for (int dir = 0; dir < 4; dir++)
            {
                if (!links.TryGetValue((cur.Zone, dir), out var pair) || !pair.Forward.TryGetValue(cur.Comp, out var targets))
                    continue;

                var (dx, dz) = ZoneClosureData.Sides[dir];
                var nextZone = new ZoneCoordinate(cur.Zone.X + dx, cur.Zone.Y + dz);
                if (!full.ContainsKey(nextZone)) continue;

                var nextActive = activated[nextZone];
                foreach (int target in targets)
                {
                    if (nextActive[target]) continue;

                    MarkActive(nextZone, target, activated, touched, owned);
                    nextActive = activated[nextZone];
                    queue.Enqueue((nextZone, target));
                }
            }
        }
    }

    /// <summary>
    /// Copy-on-write sets component <paramref name="comp"/> active in <paramref name="activated"/>.
    /// </summary>
    static void MarkActive(
        ZoneCoordinate zone,
        int comp,
        Dictionary<ZoneCoordinate, bool[]> activated,
        HashSet<ZoneCoordinate> touched,
        HashSet<ZoneCoordinate> owned)
    {
        if (owned.Add(zone)) activated[zone] = (bool[])activated[zone].Clone();
        activated[zone][comp] = true;
        touched.Add(zone);
    }

    /// <summary>
    /// Copy-on-write clears component <paramref name="comp"/> in <paramref name="activated"/>.
    /// </summary>
    static void ClearActive(
        ZoneCoordinate zone,
        int comp,
        Dictionary<ZoneCoordinate, bool[]> activated,
        HashSet<ZoneCoordinate> touched,
        HashSet<ZoneCoordinate> owned)
    {
        if (owned.Add(zone)) activated[zone] = (bool[])activated[zone].Clone();
        activated[zone][comp] = false;
        touched.Add(zone);
    }

    /// <summary>
    /// Materializes polygon-level <c>bool[]</c> kept masks only for zones whose activation flags actually changed or that were added/replaced.
    /// </summary>
    static Dictionary<ZoneCoordinate, bool[]> MaterializeChanged(
        Dictionary<ZoneCoordinate, ZoneNavMesh> full,
        Dictionary<ZoneCoordinate, bool[]> liveKept,
        Dictionary<ZoneCoordinate, bool[]> prevActivated,
        Dictionary<ZoneCoordinate, bool[]> nextActivated,
        HashSet<ZoneCoordinate> touched,
        HashSet<ZoneCoordinate> forceChanged,
        float seedDistance,
        out HashSet<ZoneCoordinate> changed)
    {
        var result = new Dictionary<ZoneCoordinate, bool[]>(liveKept);
        changed = [];
        foreach (var zone in forceChanged)
        {
            if (!full.ContainsKey(zone))
            {
                changed.Add(zone);
                continue;
            }

            touched.Add(zone);
        }

        foreach (var zone in touched)
        {
            if (!full.TryGetValue(zone, out var mesh)) continue;

            var active = nextActivated[zone];
            if (!forceChanged.Contains(zone)
                && prevActivated.TryGetValue(zone, out var prev)
                && prev.AsSpan().SequenceEqual(active)
                && result.ContainsKey(zone))
            {
                nextActivated[zone] = prev;
                continue;
            }

            var keep = MaterializeMask(mesh, active, seedDistance);
            if (!forceChanged.Contains(zone)
                && result.TryGetValue(zone, out var prevKeep)
                && prevKeep.AsSpan().SequenceEqual(keep))
                continue;

            result[zone] = keep;
            changed.Add(zone);
        }

        return result;
    }

    /// <summary>
    /// Expands a zone's active component flags onto its base kept mask.
    /// </summary>
    static bool[] MaterializeMask(ZoneNavMesh mesh, bool[] active, float seedDistance)
    {
        var keep = (bool[])mesh.Kept.Clone();
        var data = mesh.ClosureData(seedDistance);
        for (int c = 0; c < active.Length; c++)
        {
            if (!active[c]) continue;

            foreach (int p in data.UnkeptPolygons[c])
                keep[p] = true;
        }

        return keep;
    }
}

/// <summary>
/// The live kept sets of the loaded zones. Each cached mesh is pruned by its own seeds only (so it does not depend on what else was loaded); when
/// the loaded set changes, every zone's kept set is resolved again: its own, the regions a walker stands on
/// (<see cref="NavMeshService.KeepAt"/>), the regions reaching its border at ground level toward a side whose neighbour is not loaded
/// (<see cref="SeedPruner.ExtendBorder"/>), and what the loaded neighbours' kept border edges reach (<see cref="SeedPruner.ExtendAcross"/>), until
/// nothing grows. The result is the same in any load order (docs/game/pathfinding.md, "Zone borders"; the original's generator takes the midpoints of already built neighbours' border
/// edges as seeds, order dependent, but ships prebuilt tiles).
/// </summary>
internal static class ZoneKeptClosure
{
    /// <summary>
    /// The kept polygons of a zone built alone, as the game publishes it with no neighbour loaded (its own seeds and the border rule on every side).
    /// </summary>
    public static ZoneNavMesh ResolveAlone(ZoneNavMesh mesh, NavBuildSettings s)
    {
        var zone = new ZoneCoordinate(mesh.ZoneX, mesh.ZoneZ);
        return mesh.WithKept(Resolve(new Dictionary<ZoneCoordinate, ZoneNavMesh> { [zone] = mesh }, s)[zone]).WithoutPruned();
    }

    /// <summary>
    /// The kept set of every zone in <paramref name = "full"/> (meshes with their pruned polygons); <paramref name = "standing"/>: points whose region is
    /// kept too.
    /// </summary>
    public static Dictionary<ZoneCoordinate, bool[]> Resolve(
        IReadOnlyDictionary<ZoneCoordinate, ZoneNavMesh> full,
        NavBuildSettings s,
        IReadOnlyDictionary<ZoneCoordinate, List<Vector3>>? standing = null)
    {
        var snapshot = ClosureSnapshot.Empty.ApplyZones(
            System.Collections.Frozen.FrozenSet<ZoneCoordinate>.Empty,
            full,
            s.SeedDistance,
            out _);

        if (standing is not null)
        {
            foreach (var (zone, points) in standing)
            {
                if (!full.ContainsKey(zone)) continue;

                foreach (var pt in points)
                    snapshot = AddStandingUnconditional(snapshot, zone, pt, s.SeedDistance);
            }
        }

        return new Dictionary<ZoneCoordinate, bool[]>(snapshot.LiveKept);
    }

    /// <summary>
    /// Whether any polygon kept in <paramref name="after"/> and not in <paramref name="before"/> has an open edge on a zone border whose neighbour
    /// is inside the world grid and not in <paramref name="full"/>: a pruned region that reaches no unloaded border is a closed island (a parapet,
    /// wall top or rock), not ground waiting for an unloaded neighbour's seed (#1891).
    /// </summary>
    public static bool ReachesUnloadedBorder(
        IReadOnlyDictionary<ZoneCoordinate, ZoneNavMesh> full,
        IReadOnlyDictionary<ZoneCoordinate, bool[]> before,
        IReadOnlyDictionary<ZoneCoordinate, bool[]> after)
    {
        foreach (var (zone, mesh) in full)
        {
            var prev = before.GetValueOrDefault(zone);
            var next = after[zone];
            foreach (var (dx, dz) in ZoneClosureData.Sides)
            {
                var neighbour = new ZoneCoordinate(zone.X + dx, zone.Y + dz);
                if (!neighbour.IsInsideGrid || full.ContainsKey(neighbour)) continue;

                foreach (var (p, _) in mesh.BorderEdges(dx, dz, skipLinked: false, keep: next))
                {
                    if (prev is null || !prev[p]) return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Unconditionally activates components reached by <paramref name="at"/> in <paramref name="snapshot"/> for stateless <see cref="Resolve"/> callers.
    /// </summary>
    static ClosureSnapshot AddStandingUnconditional(ClosureSnapshot snapshot, ZoneCoordinate zone, Vector3 at, float seedDistance) =>
        snapshot.TryAddStanding(zone, at, seedDistance, out var updated, out _, requireUnloadedBorder: false) ? updated : snapshot;
}
