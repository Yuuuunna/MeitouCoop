using System.Numerics;
using Meitou.Simulation;

namespace Meitou.Game.Rendering.Characters;

/// <summary>
/// Pose-frame broad phase for local scene queries, indexed by the cells touched by each character's bounds.
/// </summary>
sealed class CharacterSceneRays
{
    /// <summary>
    /// World width of a cell.
    /// </summary>
    const float CellSize = 160;

    /// <summary>
    /// Characters overlapping each occupied cell and the pool of cleared lists.
    /// </summary>
    readonly Dictionary<(int X, int Z), List<(CharacterId Id, long Key)>> _cells = [];

    /// <summary>
    /// Reused cell storage across pose frames.
    /// </summary>
    readonly Stack<List<(CharacterId Id, long Key)>> _lists = new();

    /// <summary>
    /// Characters whose posed boxes were visited by the current ray.
    /// </summary>
    readonly HashSet<long> _seen = [];

    /// <summary>
    /// The bounds of the occupied cells.
    /// </summary>
    int _minX, _minZ, _maxX, _maxZ;

    /// <summary>
    /// The renderer update that supplied the indexed bounds.
    /// </summary>
    internal long Stamp { get; private set; } = -1;

    /// <summary>
    /// Starts a fresh index for the latest poses.
    /// </summary>
    internal void Reset(long stamp)
    {
        Stamp = stamp;
        foreach (var list in _cells.Values)
        {
            list.Clear();
            _lists.Push(list);
        }

        _cells.Clear();
        (_minX, _minZ, _maxX, _maxZ) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
    }

    /// <summary>
    /// Indexes a posed character by its padded sphere's horizontal extent.
    /// </summary>
    internal void Add(CharacterId id, long key, Vector3 centre, float radius)
    {
        int x0 = Cell(centre.X - radius), x1 = Cell(centre.X + radius);
        int z0 = Cell(centre.Z - radius), z1 = Cell(centre.Z + radius);
        (_minX, _minZ) = (Math.Min(_minX, x0), Math.Min(_minZ, z0));
        (_maxX, _maxZ) = (Math.Max(_maxX, x1), Math.Max(_maxZ, z1));

        for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
                CellEntries((x, z)).Add((id, key));
    }

    /// <summary>
    /// Finds the nearest posed character by traversing only the cells along the ray.
    /// </summary>
    internal (CharacterId Character, float Distance)? Cast(CharacterRenderer renderer, Vector3 from, Vector3 dir, float limit, CharacterId ignore)
    {
        if (_cells.Count == 0) return null;

        double near = 0, far = limit;
        if (!ClipAxis(from.X, dir.X, _minX, _maxX, ref near, ref far)) return null;
        if (!ClipAxis(from.Z, dir.Z, _minZ, _maxZ, ref near, ref far)) return null;

        _seen.Clear();
        var x = new RayAxis(from.X, dir.X, near, _minX, _maxX);
        var z = new RayAxis(from.Z, dir.Z, near, _minZ, _maxZ);
        CharacterId? winner = null;
        float best = limit;
        while (near <= far && near <= best)
        {
            SearchCell((x.Cell, z.Cell), renderer, from, dir, ignore, ref best, ref winner);
            near = x.Next < z.Next ? x.Step() : z.Step();
            if (double.IsPositiveInfinity(near)) break;
        }

        return winner is { } hit ? (hit, best) : null;
    }

    /// <summary>
    /// Visits every untested character in a ray cell.
    /// </summary>
    void SearchCell((int X, int Z) cell, CharacterRenderer renderer, Vector3 from, Vector3 dir, CharacterId ignore,
        ref float best, ref CharacterId? winner)
    {
        if (!_cells.TryGetValue(cell, out var entries)) return;

        foreach (var (id, key) in entries)
        {
            if (id == ignore || !_seen.Add(key)) continue;
            if (renderer.RayHit(key, from, dir) is not { } distance || distance >= best) continue;

            (winner, best) = (id, distance);
        }
    }

    /// <summary>
    /// Gives the cell its persistent candidate list during index construction.
    /// </summary>
    List<(CharacterId Id, long Key)> CellEntries((int X, int Z) cell)
    {
        if (_cells.TryGetValue(cell, out var entries)) return entries;

        if (!_lists.TryPop(out entries)) entries = [];
        _cells.Add(cell, entries);
        return entries;
    }

    /// <summary>
    /// Maps a world coordinate to a ray cell.
    /// </summary>
    static int Cell(double value) => (int)Math.Floor(value / CellSize);

    /// <summary>
    /// Clips the ray's interval to the occupied extent along one axis.
    /// </summary>
    static bool ClipAxis(float from, float dir, int first, int last, ref double near, ref double far)
    {
        double min = (double)first * CellSize;
        double max = ((double)last + 1) * CellSize;
        if (dir == 0) return from >= min && from <= max;

        double a = (min - from) / dir, b = (max - from) / dir;
        near = Math.Max(near, Math.Min(a, b));
        far = Math.Min(far, Math.Max(a, b));
        return near <= far;
    }

    /// <summary>
    /// One horizontal DDA axis, including the distance to its next cell boundary.
    /// </summary>
    struct RayAxis
    {
        /// <summary>
        /// The cell the ray is currently in along this axis.
        /// </summary>
        internal int Cell;

        /// <summary>
        /// The next boundary distance on this axis.
        /// </summary>
        internal double Next;

        /// <summary>
        /// How far the ray travels between successive boundaries.
        /// </summary>
        readonly double _stride;

        /// <summary>
        /// Cell step along the axis.
        /// </summary>
        readonly int _step;

        /// <summary>
        /// Starts on the first occupied cell at the clipped entry distance.
        /// </summary>
        internal RayAxis(double from, double direction, double near, int min, int max)
        {
            Cell = Math.Clamp(CharacterSceneRays.Cell(from + direction * near), min, max);
            _step = Math.Sign(direction);
            _stride = direction == 0 ? double.PositiveInfinity : CellSize / Math.Abs(direction);
            double boundary = (Cell + (direction > 0 ? 1d : 0)) * CellSize;
            Next = direction == 0 ? double.PositiveInfinity : Math.Max(near, (boundary - from) / direction);
        }

        /// <summary>
        /// Enters the next cell and returns its entry distance.
        /// </summary>
        internal double Step()
        {
            double entry = Next;
            Next += _stride;
            Cell += _step;
            return entry;
        }
    }
}
