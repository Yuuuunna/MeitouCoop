using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;
using Meitou.Simulation.Ragdolls;
using CellMap = System.Collections.Generic.Dictionary<(int, int), System.Collections.Generic.List<System.Numerics.Vector3>>;

namespace Meitou.Simulation.Navigation;

/// <summary>
/// Terrain and per-zone building collision for ragdolls and sight. Workers read immutable runtime snapshots; a loaded zone keeps its previous
/// triangles until a current replacement is ready. Zone loading waits for the first gather, and held zones are not evicted.
/// </summary>
public sealed class RagdollGeometry : IRagdollEnvironment, IDisposable
{
    #region State

    /// <summary>
    /// Entries kept besides held zones; least recently used entries go first.
    /// </summary>
    const int MaxZones = 24;
    /// <summary>
    /// How far a building's collision may reach from its placement.
    /// </summary>
    const float Reach = 600;

    /// <summary>
    /// What a zone's gather holds: the buildings' and map features' triangles, the roof groups', or the foliage collision's (asked for by a mod's
    /// bodies only, <see cref="Foliage"/>).
    /// </summary>
    enum Kind
    {
        /// <summary>
        /// <see cref="ZoneGeometryGatherer.RagdollTriangles"/>.
        /// </summary>
        Buildings,
        /// <summary>
        /// <see cref="ZoneGeometryGatherer.RoofTriangles"/>.
        /// </summary>
        Roofs,
        /// <summary>
        /// <see cref="ZoneGeometryGatherer.FoliageTriangles"/>.
        /// </summary>
        Foliage,
    }

    /// <summary>
    /// The gatherer, used only under the gather lock.
    /// </summary>
    readonly ZoneGeometryGatherer _gatherer;
    /// <summary>
    /// Serializes gathers because their heightmap reader is not thread-safe.
    /// </summary>
    readonly object _gatherLock = new();
    /// <summary>
    /// Serializes snapshot capture, cache publication and disposal.
    /// </summary>
    readonly object _cacheLock = new();
    /// <summary>
    /// Published or initially pending collision, plus at most one replacement per entry.
    /// </summary>
    readonly Dictionary<(ZoneCoordinate Zone, Kind Kind), ZoneEntry> _zones = [];
    /// <summary>
    /// Last use of each entry, for eviction.
    /// </summary>
    readonly Dictionary<(ZoneCoordinate Zone, Kind Kind), long> _used = [];
    /// <summary>
    /// All unfinished jobs, including entries evicted while a replacement was running.
    /// </summary>
    readonly List<Task> _pending = [];
    /// <summary>
    /// The runtime placements whose snapshots each gather reads.
    /// </summary>
    readonly NavRuntimeBuildings? _runtime;
    /// <summary>
    /// The full-resolution terrain used by ragdolls.
    /// </summary>
    readonly RagdollGround _ground;
    /// <summary>
    /// Requested and loaded zones retained regardless of cache pressure.
    /// </summary>
    HashSet<ZoneCoordinate> _held = [];
    /// <summary>
    /// The cache grew, its held set changed, or unfinished gathers still prevent eviction; read and changed under the cache lock.
    /// </summary>
    bool _evictDue = true;
    /// <summary>
    /// The latest runtime snapshot captured at a reader boundary.
    /// </summary>
    NavRuntimeBuildings? _runtimeSnapshot;
    /// <summary>
    /// Revision of the captured runtime snapshot.
    /// </summary>
    long _cachedRevision = long.MinValue;
    /// <summary>
    /// Increments when replacement geometry is published, invalidating cached collision tiles.
    /// </summary>
    long _generation;
    /// <summary>
    /// Completion notifications make unchanged collision queries skip scanning the zone cache.
    /// </summary>
    long _completionRevision;
    /// <summary>
    /// The completion counter last observed at a reader boundary.
    /// </summary>
    long _observedCompletionRevision = -1;
    /// <summary>
    /// Monotonic use counter for eviction.
    /// </summary>
    long _clock;
    /// <summary>
    /// No new work can start once disposal begins.
    /// </summary>
    bool _disposed;

    /// <summary>
    /// One entry's published gather and the revision last attempted. Failed replacements retain the previous usable collision.
    /// </summary>
    sealed class ZoneEntry(Task<CellMap> current, long revision)
    {
        /// <summary>
        /// Current triangles, or the first gather still pending.
        /// </summary>
        public Task<CellMap> Current = current;
        /// <summary>
        /// The latest completed attempt's revision.
        /// </summary>
        public long Revision = revision;
        /// <summary>
        /// One pending replacement, coalescing further changes until it finishes.
        /// </summary>
        public Refresh? Replacement;
    }

    /// <summary>
    /// A gather's captured revision and result.
    /// </summary>
    sealed record Refresh(long Revision, Task<CellMap> Result);

    /// <summary>
    /// Gathers collision on the calling thread, including replacements, for deterministic headless runs.
    /// </summary>
    public bool Synchronous { get; }

    /// <summary>
    /// Gathers collision from the install and captured runtime placements; the supplied terrain height is the missing-heightmap fallback.
    /// </summary>
    public RagdollGeometry(GameInstall install, GameDatabase db, WorldLevelData levels, Func<float, float, float> terrainHeight,
        NavRuntimeBuildings? runtime = null, bool synchronous = false, TerrainEditLayer? terrainLayer = null)
    {
        Synchronous = synchronous;
        _gatherer = new ZoneGeometryGatherer(install, db, levels, new CollisionCache(install)) { IncludeFoliage = false };
        _runtime = runtime;
        _ground = new RagdollGround(install, terrainHeight, terrainLayer);
    }

    #endregion

    #region Queries

    /// <inheritdoc/>
    public int GroundGeneration => _ground.Generation;

    /// <inheritdoc/>
    public long Generation
    {
        get
        {
            lock (_cacheLock)
            {
                if (!_disposed) RefreshRuntime();
                return _generation;
            }
        }
    }

    /// <summary>
    /// The terrain at full resolution, called from the simulation thread.
    /// </summary>
    public float GroundHeight(float x, float z, float nearY) => _ground.HeightAt(x, z);

    /// <summary>
    /// Whether a point lies inside an intact building whose interior mask cuts the terrain (wired from <c>SightMap.InsideCutRoom</c>).
    /// </summary>
    public Func<Vector3, bool>? InsideCutInterior { get; set; }

    /// <inheritdoc/>
    public bool IsInsideCutInterior(Vector3 point) => InsideCutInterior?.Invoke(point) == true;

    /// <inheritdoc/>
    public bool BuildingTriangles(string id, Vector3 near, List<Vector3> triangles)
    {
        lock (_gatherLock)
        {
            return !_disposed && _gatherer.OwnRagdollTriangles(id, near, triangles);
        }
    }

    /// <inheritdoc/>
    public bool Buildings(Vector3 min, Vector3 max, List<Vector3> triangles)
    {
        var add = new Appender(triangles);
        return Collect(min, max, Kind.Buildings, ref add);
    }

    /// <summary>
    /// Collision groups 23..26, kept independently of building collision.
    /// </summary>
    public bool Roofs(Vector3 min, Vector3 max, List<Vector3> triangles)
    {
        var add = new Appender(triangles);
        return Collect(min, max, Kind.Roofs, ref add);
    }

    /// <inheritdoc/>
    public bool Foliage(Vector3 min, Vector3 max, List<Vector3> triangles)
    {
        var add = new Appender(triangles);
        return Collect(min, max, Kind.Foliage, ref add);
    }

    /// <summary>
    /// Whether a zone's first building gather finished. A failed gather counts as loaded without collision, as in the upstream loader.
    /// </summary>
    public bool ZoneRead(ZoneCoordinate zone)
    {
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RefreshRuntime();
            return Ask(zone, Kind.Buildings).IsCompleted;
        }
    }

    /// <summary>
    /// Keeps loaded zones' entries from eviction.
    /// </summary>
    public void HoldZones(IReadOnlyCollection<ZoneCoordinate> zones)
    {
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_held.SetEquals(zones))
            {
                _held = [.. zones];
                _evictDue = true;
            }

            Evict();
        }
    }

    /// <summary>
    /// Hands the visitor the gathered cells' own triangle lists, uncopied (<see cref="IRagdollEnvironment.VisitBuildings"/>): a gathered cell is
    /// never changed, a gather again replaces the zone's cells whole.
    /// </summary>
    public bool VisitBuildings<TVisitor>(Vector3 min, Vector3 max, bool roofs, ref TVisitor visitor) where TVisitor : struct, ITriangleVisitor =>
        Collect(min, max, roofs ? Kind.Roofs : Kind.Buildings, ref visitor);

    /// <summary>
    /// Adds each run of triangles to a list (<see cref="Buildings"/>, <see cref="Roofs"/>, <see cref="Foliage"/>).
    /// </summary>
    readonly struct Appender(List<Vector3> triangles) : ITriangleVisitor
    {
        /// <summary>
        /// Adds the run to the list.
        /// </summary>
        public void Visit(ReadOnlySpan<Vector3> run) => triangles.AddRange(run);
    }

    /// <summary>
    /// Hands the visitor the gathered triangles of the cells between the corners, from every zone within <see cref="Reach"/> of them, starting a
    /// gather for a zone not asked for yet; false while one of those zones is still being gathered.
    /// </summary>
    bool Collect<TVisitor>(Vector3 min, Vector3 max, Kind kind, ref TVisitor visitor) where TVisitor : struct, ITriangleVisitor
    {
        lock (_cacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RefreshRuntime();
            return CollectZones(min, max, kind, ref visitor);
        }
    }

    /// <summary>
    /// Adds the requested cells from the current entries, starting first gathers as needed.
    /// </summary>
    bool CollectZones<TVisitor>(Vector3 min, Vector3 max, Kind kind, ref TVisitor visitor) where TVisitor : struct, ITriangleVisitor
    {
        bool ready = true;
        int cx0 = Cell(min.X), cx1 = Cell(max.X - 1e-3f), cz0 = Cell(min.Z), cz1 = Cell(max.Z - 1e-3f);
        var first = WorldLayout.ZoneOf(min.X - Reach, min.Z - Reach);
        var last = WorldLayout.ZoneOf(max.X + Reach, max.Z + Reach);
        for (int zy = first.Y; zy <= last.Y; zy++)
        {
            for (int zx = first.X; zx <= last.X; zx++)
            {
                var zone = new ZoneCoordinate(zx, zy);
                if (!zone.IsInsideGrid) continue;

                var task = Ask(zone, kind);
                if (!task.IsCompletedSuccessfully)
                {
                    ready &= !task.IsFaulted && task.IsCompleted;
                    continue;
                }

                VisitCells(task.Result, cx0, cx1, cz0, cz1, ref visitor);
            }
        }

        return ready;
    }

    /// <summary>
    /// Adds cells in the requested rectangle from one gathered zone.
    /// </summary>
    static void VisitCells<TVisitor>(CellMap cells, int cx0, int cx1, int cz0, int cz1, ref TVisitor visitor)
        where TVisitor : struct, ITriangleVisitor
    {
        for (int x = cx0; x <= cx1; x++)
            for (int z = cz0; z <= cz1; z++)
                if (cells.TryGetValue((x, z), out var cell)) visitor.Visit(CollectionsMarshal.AsSpan(cell));
    }

    /// <summary>
    /// 32-unit collision cell coordinate.
    /// </summary>
    static int Cell(float w) => (int)MathF.Floor(w / 32);

    #endregion

    #region Cache lifecycle

    /// <summary>
    /// Captures new placements and publishes only replacements for that snapshot. One job per entry coalesces intervening revisions.
    /// </summary>
    void RefreshRuntime()
    {
        long completed = Volatile.Read(ref _completionRevision);
        if (_cachedRevision == (_runtime?.Revision ?? 0) && _observedCompletionRevision == completed) return;

        _observedCompletionRevision = completed;
        _pending.RemoveAll(ObserveFinished);
        if (_cachedRevision != (_runtime?.Revision ?? 0))
        {
            _runtimeSnapshot = _runtime?.Snapshot();
            _cachedRevision = _runtimeSnapshot?.Revision ?? 0;
        }

        foreach (var (key, entry) in _zones)
            RefreshEntry(key, entry);
    }

    /// <summary>
    /// Completes one replacement and starts the newest one when its old snapshot became obsolete.
    /// </summary>
    void RefreshEntry((ZoneCoordinate Zone, Kind Kind) key, ZoneEntry entry)
    {
        if (entry.Replacement is { } replacement)
        {
            if (!replacement.Result.IsCompleted) return;

            entry.Replacement = null;
            if (replacement.Revision == _cachedRevision)
            {
                entry.Revision = replacement.Revision;
                if (replacement.Result.IsCompletedSuccessfully)
                {
                    entry.Current = replacement.Result;
                    _generation++;
                }
            }
        }

        if (entry.Revision == _cachedRevision) return;

        var next = StartGather(key.Zone, key.Kind);
        if (Synchronous)
        {
            entry.Current = next;
            entry.Revision = _cachedRevision;
            _generation++;
        }
        else entry.Replacement = new Refresh(_cachedRevision, next);
    }

    /// <summary>
    /// Observes failures before a finished task leaves the disposal list.
    /// </summary>
    static bool ObserveFinished(Task task)
    {
        if (!task.IsCompleted) return false;

        _ = task.Exception;
        return true;
    }

    /// <summary>
    /// The current gather for one entry, starting it once when absent.
    /// </summary>
    Task<CellMap> Ask(ZoneCoordinate zone, Kind kind)
    {
        var key = (zone, kind);
        _used[key] = ++_clock;
        if (!_zones.TryGetValue(key, out var entry))
        {
            entry = new ZoneEntry(StartGather(zone, kind), _cachedRevision);
            _zones.Add(key, entry);
            _evictDue = true;
        }

        return entry.Current;
    }

    /// <summary>
    /// Starts a gather with the immutable captured placements and tracks it until completion or disposal.
    /// </summary>
    Task<CellMap> StartGather(ZoneCoordinate zone, Kind kind)
    {
        var snapshot = _runtimeSnapshot;
        if (Synchronous) return Task.FromResult(Gather(zone, kind, snapshot));

        var task = Task.Run(() => Gather(zone, kind, snapshot));
        _pending.Add(task);
        _ = task.ContinueWith(_ => Interlocked.Increment(ref _completionRevision), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// Drops the least recently used completed entries beyond the spare budget, leaving every held zone.
    /// </summary>
    void Evict()
    {
        if (!_evictDue) return;

        _evictDue = false;
        int spare = _zones.Keys.Count(k => !_held.Contains(k.Zone)) - MaxZones;
        if (spare <= 0) return;

        foreach (var (key, _) in _used.Where(u => !_held.Contains(u.Key.Zone)).OrderBy(u => u.Value).Take(spare).ToArray())
        {
            if (!_zones.TryGetValue(key, out var entry) || !entry.Current.IsCompleted) continue;

            _zones.Remove(key);
            _used.Remove(key);
            spare--;
        }

        _evictDue = spare > 0;
    }

    /// <summary>
    /// Waits for all workers before disposing the shared readers, including obsolete or evicted jobs.
    /// </summary>
    public void Dispose()
    {
        Task[] tasks;
        lock (_cacheLock)
        {
            if (_disposed) return;

            _disposed = true;
            tasks = _pending.ToArray();
        }

        foreach (var task in tasks)
        {
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        _ground.Dispose();
        lock (_gatherLock)
            _gatherer.Dispose();
    }

    #endregion

    #region Gathering

    /// <summary>
    /// Gathers one snapshot's triangles and files each under the cells its plan bounds cover.
    /// </summary>
    CellMap Gather(ZoneCoordinate zone, Kind kind, NavRuntimeBuildings? snapshot)
    {
        var all = new List<Vector3>();
        lock (_gatherLock)
        {
            _gatherer.UseRuntimeSnapshot(snapshot);
            if (kind == Kind.Roofs) _gatherer.RoofTriangles(zone, all);
            else if (kind == Kind.Foliage) _gatherer.FoliageTriangles(zone, all);
            else _gatherer.RagdollTriangles(zone, all);
        }

        var cells = new CellMap();
        for (int t = 0; t + 2 < all.Count; t += 3)
        {
            Vector3 a = all[t], b = all[t + 1], c = all[t + 2];
            int x0 = Cell(MathF.Min(a.X, MathF.Min(b.X, c.X))), x1 = Cell(MathF.Max(a.X, MathF.Max(b.X, c.X)));
            int z0 = Cell(MathF.Min(a.Z, MathF.Min(b.Z, c.Z))), z1 = Cell(MathF.Max(a.Z, MathF.Max(b.Z, c.Z)));
            for (int x = x0; x <= x1; x++)
            {
                for (int z = z0; z <= z1; z++)
                {
                    if (!cells.TryGetValue((x, z), out var cell)) cells[(x, z)] = cell = [];
                    cell.Add(a);
                    cell.Add(b);
                    cell.Add(c);
                }
            }
        }

        return cells;
    }

    #endregion
}
