using System.Diagnostics;
using System.Numerics;
using System.Runtime.ExceptionServices;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;

namespace Meitou.Simulation.Navigation;

/// <summary>
/// Where a zone's mesh came from.
/// </summary>
public enum NavMeshOrigin
{
    Cache,
    Built
}

/// <summary>
/// What a worker reports for one finished zone.
/// </summary>
public sealed record NavZoneReady(ZoneCoordinate Zone, NavMeshOrigin Origin, double Milliseconds, int Polygons);

/// <summary>
/// Builds zone meshes on a worker from immutable building and foliage inputs. Deferred mode keeps prepared results private until
/// CommitPrepared publishes them at the serialized world boundary; immediate mode commits on worker completion. Publication atomically replaces
/// the walkability world. Request generations and world incarnations fence stale completions, unloads and replacement worlds.
/// </summary>
internal sealed class NavMeshService : IDisposable
{
    /// <summary>
    /// The game install the gatherer reads the terrain and collision files from.
    /// </summary>
    readonly GameInstall? _install;
    /// <summary>
    /// The game data the gatherer reads the records from.
    /// </summary>
    readonly GameDatabase? _db;
    /// <summary>
    /// The level data whose placed buildings the zones are gathered with.
    /// </summary>
    readonly WorldLevelData? _levels;
    /// <summary>
    /// The collision files read so far, shared by every gather.
    /// </summary>
    readonly CollisionCache? _collisions;
    /// <summary>
    /// The player's buildings to gather with the level data's; null: none.
    /// </summary>
    readonly NavRuntimeBuildings? _runtime;
    /// <summary>
    /// The zones waiting for the worker; a zone is added once while it is pending.
    /// </summary>
    readonly NavBuildQueue<Attempt> _queue = new(attempt => attempt.Request.Zone);
    /// <summary>
    /// The task of each requested zone until it is published, unloaded or fails; a zone not in it is not wanted any more.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, RequestState> _pending = [];
    /// <summary>
    /// The worker thread that loads and builds the queued zones (<see cref="Work"/>), at normal priority (not below: see NavBuildScheduler).
    /// </summary>
    readonly Thread _worker;
    /// <summary>
    /// The committed incremental closure state (full meshes, live kept masks, pair links and standing points), replaced atomically at commit.
    /// </summary>
    ClosureSnapshot _closure = ClosureSnapshot.Empty;
    /// <summary>
    /// Zones whose next build skips loading from disk cache (<see cref="RebuildFresh"/>).
    /// </summary>
    readonly HashSet<ZoneCoordinate> _fresh = [];
    /// <summary>
    /// Set by <see cref="Dispose"/>: the worker stops at its next zone.
    /// </summary>
    bool _disposed;
    /// <summary>
    /// Optional test builder delegate replacing disk/Recast zone builds.
    /// </summary>
    readonly Func<ZoneCoordinate, NavRuntimeBuildings?, NavBuildResult>? _build;
    /// <summary>
    /// Optional test barrier before background closure work, outside the service lock.
    /// </summary>
    readonly Action? _beforeSnapshotBuild;
    /// <summary>
    /// When true, prepared snapshots publish only on <see cref="CommitPrepared"/>.
    /// </summary>
    readonly bool _deferred;
    /// <summary>
    /// Serialises service state mutations and snapshot publication.
    /// </summary>
    readonly object _gate = new();
    /// <summary>
    /// Whether the single background publisher's builder is queued or running, under <see cref="_gate"/>.
    /// </summary>
    bool _preparingSnapshot;
    /// <summary>
    /// Failed zone requests retained until explicitly retried.
    /// </summary>
    readonly Dictionary<ZoneCoordinate, RequestState> _failed = [];
    /// <summary>
    /// Zones marked dirty for rebuild or pending removal.
    /// </summary>
    readonly HashSet<ZoneCoordinate> _dirty = [], _removed = [];
    /// <summary>
    /// Loaded meshes to withdraw at the next deferred commit and completed builds ready to publish.
    /// </summary>
    readonly HashSet<ZoneCoordinate> _withdrawals = [], _prepared = [];
    /// <summary>
    /// Standing points queued for kept-region expansion on the next commit.
    /// </summary>
    readonly HashSet<Vector3> _keepRequests = [];
    /// <summary>
    /// Standing points already checked at the current publication number.
    /// </summary>
    readonly Dictionary<Vector3, long> _keepChecked = [];
    /// <summary>
    /// Monotonic request generation, world incarnation, publication counter and state version.
    /// </summary>
    long _generation, _incarnation, _publication, _stateVersion;
    /// <summary>
    /// Whether closure state needs recomputation or standing points must be cleared on the next commit.
    /// </summary>
    bool _keptDirty, _clearStanding;
    /// <summary>
    /// Pre-built immutable navigation snapshot ready for O(1) publication by <see cref="CommitPrepared"/>.
    /// </summary>
    PreparedSnapshot? _readySnapshot;
    /// <summary>
    /// Background snapshot-preparation exception latched to rethrow loudly on <see cref="CommitPrepared"/>.
    /// </summary>
    ExceptionDispatchInfo? _snapshotFault;
    /// <summary>
    /// Fatal worker startup exception propagated to pending and future requests.
    /// </summary>
    Exception? _failedStartup;

    public NavMeshService(GameInstall install, GameDatabase db, WorldLevelData levels, NavmeshWalkability walkability, NavBuildSettings? settings = null, NavMeshCache? cache = null, NavRuntimeBuildings? runtime = null, bool deferPublication = false)
    {
        this._install = install;
        this._db = db;
        this._levels = levels;
        this._runtime = runtime;
        _collisions = new(install);
        Walkability = walkability;
        Settings = settings ?? new();
        Cache = cache ?? new();
        _deferred = deferPublication;
        _worker = Start();
    }

    internal NavMeshService(NavmeshWalkability walkability, Func<ZoneCoordinate, NavRuntimeBuildings?, NavBuildResult> build,
        bool deferPublication = true, NavRuntimeBuildings? runtime = null, Action? beforeSnapshotBuild = null)
    {
        Walkability = walkability;
        this._build = build;
        _beforeSnapshotBuild = beforeSnapshotBuild;
        this._runtime = runtime;
        Settings = new();
        Cache = new();
        _deferred = deferPublication;
        _worker = Start();
    }

    /// <summary>
    /// The walkability the finished zones are published to.
    /// </summary>
    public NavmeshWalkability Walkability { get; }
    /// <summary>
    /// The build settings the zones are built and cached with (thread count aside, <see cref="BuildSettings"/>).
    /// </summary>
    public NavBuildSettings Settings { get; }
    /// <summary>
    /// A loading screen covers the game (the host sets it): a zone's tiles are built on every core but one. Uncovered, on a quarter of them: the tile
    /// builds run on the shared pool at normal priority and allocate gigabytes a zone, and on every core they starved the simulation and the render
    /// thread for 100-200 ms frames.
    /// </summary>
    public bool Covered { get; set; } = true;

    /// <summary>
    /// <see cref="Settings"/> with a quarter of the cores while not <see cref="Covered"/> and the settings leave the thread count to the build.
    /// </summary>
    NavBuildSettings BuildSettings
    {
        get
        {
            if (Covered || Settings.Threads > 0)
                return Settings;
            return Settings with
            {
                Threads = Math.Max(1, Environment.ProcessorCount / 4)
            };
        }
    }

    /// <summary>
    /// The cache the worker loads zones from and saves built ones to.
    /// </summary>
    public NavMeshCache Cache { get; }

    /// <summary>
    /// Raised by the committer after publication; the worker only in immediate mode.
    /// </summary>
    public event Action<NavZoneReady>? ZoneReady;
    /// <summary>
    /// Queues a zone (once); the task completes when its mesh is published.
    /// </summary>
    public Task<NavZoneReady> Request(ZoneCoordinate zone) => Request(zone, prepared: false);
    /// <summary>
    /// Ranks the queued zones by where <paramref name="world"/>'s player characters stand and walk (<c>NavBuildQueue.Favour</c>).
    /// </summary>
    public void Favour(World world) => _queue.Favour(world);

    /// <summary>
    /// Builds a zone again although its mesh is loaded (the buildings round it changed, <see cref="NavRuntimeBuildings"/>): the new mesh replaces the
    /// old one when it is published, which is when the task completes. A zone not loaded is not built (it is built with the overlay when it is asked
    /// for).
    /// </summary>
    public Task<NavZoneReady> Rebuild(ZoneCoordinate zone)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_removed.Contains(zone))
                return Task.FromCanceled<NavZoneReady>(new CancellationToken(true));
            bool retry = _failed.Remove(zone);
            if (_pending.TryGetValue(zone, out var request))
            {
                request.Generation = checked(++_generation);
                request.Result = null;
                _prepared.Remove(zone);
                if (request.Prepared.Task.IsCompleted)
                    request.Prepared = Completion();
                Queue(request);
            }
            else if (retry || Walkability.World.Contains(zone))
                request = Issue(zone);
            else
                return Task.FromCanceled<NavZoneReady>(new CancellationToken(true));
            _dirty.Add(zone);
            if (_deferred && Walkability.World.Contains(zone)) _withdrawals.Add(zone);
            BumpStateLocked();
            return request.Published.Task;
        }
    }

    /// <summary>
    /// <see cref="Rebuild"/> that gathers and builds the zone from scratch, not from its cache file (the debug menu's "Rebuild navmesh zone"); the
    /// task is cancelled when the zone is neither loaded nor pending.
    /// </summary>
    public Task<NavZoneReady> RebuildFresh(ZoneCoordinate zone)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_removed.Contains(zone) || Walkability.World.Find(zone) is null && !_pending.ContainsKey(zone) && !_failed.ContainsKey(zone))
                return Task.FromCanceled<NavZoneReady>(new CancellationToken(true));
            _fresh.Add(zone);
            return Rebuild(zone);
        }
    }

    /// <summary>
    /// Keeps the region of a loaded zone's pruned polygons that <paramref name="at"/> stands on, and what it reaches across the loaded borders, and
    /// publishes it: a walker on ground its zone's own seeds do not reach, whose way to a seed leads through a zone that is not loaded (a save loaded
    /// in the middle of a zone, docs/game/pathfinding.md "Zone borders"). A closed island that reaches no unloaded border (a roof parapet, wall top or
    /// rock) stays pruned so the walker snaps back onto the connected mesh instead of being trapped on it (#1891). Not cached: the cache holds the
    /// zone's own pruning. True when the kept set grew.
    /// </summary>
    public bool KeepAt(Vector3 at) => KeepAt(at, Incarnation);

    /// <summary>
    /// Drops a zone's mesh from the loaded world (the cache file stays). A queued build of it is skipped and a running one is cached but not
    /// published; their task is cancelled.
    /// </summary>
    public void Unload(ZoneCoordinate zone) => Unload([zone]);
    /// <summary>
    /// Drops several zones at once: the world is published again once (the combined mesh is rebuilt on each publish, tens of milliseconds), not
    /// per zone.
    /// </summary>
    public void Unload(IReadOnlyCollection<ZoneCoordinate> zones)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var zone in zones)
            {
                if (_pending.Remove(zone, out var request))
                    Cancel(request);
                _prepared.Remove(zone);
                _failed.Remove(zone);
                _fresh.Remove(zone);
                _removed.Add(zone);
                _dirty.Remove(zone);
                _withdrawals.Remove(zone);
            }

            BumpStateLocked();
        }

        if (!_deferred)
            CommitPrepared();
    }

    /// <summary>
    /// The worker loop: for each queued zone still pending, the cached mesh (not for a <see cref="RebuildFresh"/>) or a gathered and built one
    /// (saved to the cache), published under <see cref="_gate"/> with its neighbours' kept regions resolved again; queued again when a
    /// <see cref="Rebuild"/> came while it was built.
    /// </summary>
    void Work()
    {
        try
        {
            using var gatherer = _build is null ? new ZoneGeometryGatherer(_install!, _db!, _levels!, _collisions!) : null;
            uint settingsHash = _build is null ? NavMeshCache.SettingsHash(Settings) * 16777619 ^ NavMeshCache.ContentHash(_install!, _db!, _levels!) : 0;
            while (_queue.Take() is { } attempt)
            {
                NavRuntimeBuildings? snapshot;
                bool fresh;
                lock (_gate)
                {
                    if (!Current(attempt))
                        continue;
                    snapshot = _runtime?.Snapshot();
                    fresh = _fresh.Remove(attempt.Request.Zone);
                }

                try
                {
                    var watch = Stopwatch.StartNew();
                    NavBuildResult result;
                    if (_build is not null)
                        result = _build(attempt.Request.Zone, snapshot);
                    else
                    {
                        gatherer!.UseRuntimeSnapshot(snapshot);
                        var zone = attempt.Request.Zone;
                        uint hash = gatherer.BuildingHash(zone);
                        var mesh = fresh ? null : Cache.TryLoad(zone.X, zone.Y, hash, settingsHash);
                        var origin = NavMeshOrigin.Cache;
                        if (mesh is null)
                        {
                            var settings = BuildSettings;
                            var geometry = gatherer.Gather(zone, buildingHash: hash, workers: settings.Threads);
                            mesh = NavMeshPipeline.BuildZone(gatherer, geometry, settings, out _);
                            if (_deferred && watch.ElapsedMilliseconds >= 100)
                                Console.WriteLine($"nav       {DateTime.UtcNow:O} zone={zone.X}.{zone.Y} buildMs={watch.ElapsedMilliseconds} workers={settings.Threads}");
                            origin = NavMeshOrigin.Built;
                            try
                            {
                                Cache.Save(mesh, hash, settingsHash);
                            }
                            catch (IOException)
                            {
                            }
                        }

                        mesh.Terrain = gatherer.ZoneHeights(zone);
                        result = new(mesh, origin, watch.Elapsed.TotalMilliseconds);
                    }

                    // Precompute closure topology off the main thread while still on the worker.
                    _ = result.Mesh.ClosureData(Settings.SeedDistance);

                    lock (_gate)
                    {
                        if (!Current(attempt)) continue;

                        var request = attempt.Request;
                        request.Result = result;
                        _prepared.Add(request.Zone);
                        BumpStateLocked();
                    }

                    if (!_deferred)
                        CommitPrepared();
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"nav       zone {attempt.Request.Zone.X}.{attempt.Request.Zone.Y} failed to build: {error.GetBaseException()}");
                    lock (_gate)
                    {
                        if (!Current(attempt))
                            continue;
                        _pending.Remove(attempt.Request.Zone);
                        if (_prepared.Remove(attempt.Request.Zone)) BumpStateLocked();
                        _failed[attempt.Request.Zone] = attempt.Request;
                        attempt.Request.Prepared.TrySetException(error);
                        attempt.Request.Published.TrySetException(error);
                    }
                }

            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                _failedStartup = error;
                foreach (var request in _pending.Values)
                {
                    request.Prepared.TrySetException(error);
                    request.Published.TrySetException(error);
                }

                _pending.Clear();
                _prepared.Clear();
                BumpStateLocked();
            }
        }
    }

    /// <summary>
    /// Stops the worker (waiting up to 30 s for its zone) and cancels the zones still pending.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var request in _pending.Values)
                Cancel(request);
            _pending.Clear();
            _queue.Close();
        }

        if (Thread.CurrentThread != _worker)
            _worker.Join();
        _queue.Dispose();
    }

    sealed class RequestState(ZoneCoordinate zone, long generation, long incarnation)
    {
        public readonly ZoneCoordinate Zone = zone;
        public long Generation = generation;
        public readonly long Incarnation = incarnation;
        public readonly TaskCompletionSource<NavZoneReady> Published = Completion();
        public TaskCompletionSource<NavZoneReady> Prepared = Completion();
        public NavBuildResult? Result;
    }

    readonly record struct Attempt(RequestState Request, long Generation, long Incarnation);
    Thread Start()
    {
        var thread = new Thread(Work)
        {
            Name = "NavMeshBuilder",
            IsBackground = true,
            Priority = ThreadPriority.Normal
        };
        thread.Start();
        return thread;
    }

    static TaskCompletionSource<NavZoneReady> Completion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public long Incarnation
    {
        get
        {
            lock (_gate)
                return _incarnation;
        }
    }

    public IReadOnlyCollection<ZoneCoordinate> TrackedZones
    {
        get
        {
            lock (_gate)
                return _closure.Full.Keys.Concat(_pending.Keys).Concat(_failed.Keys).Distinct().ToArray();
        }
    }

    /// <summary>
    /// Adds the zones owned by this builder without allocating a tracking snapshot.
    /// </summary>
    internal void AddTrackedZones(HashSet<ZoneCoordinate> zones)
    {
        lock (_gate)
        {
            zones.UnionWith(_closure.Full.Keys);
            zones.UnionWith(_pending.Keys);
            zones.UnionWith(_failed.Keys);
        }
    }

    public bool IsReady(ZoneCoordinate zone)
    {
        lock (_gate)
            return !_dirty.Contains(zone) && !_removed.Contains(zone) && Walkability.World.Contains(zone);
    }

    public Task<NavZoneReady> Prepare(ZoneCoordinate zone) => Request(zone, prepared: true);
    Task<NavZoneReady> Request(ZoneCoordinate zone, bool prepared)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failedStartup is { } failure)
                return Task.FromException<NavZoneReady>(failure);
            if (_snapshotFault is { } snapshotFault)
                return Task.FromException<NavZoneReady>(snapshotFault.SourceException);
            if (_failed.TryGetValue(zone, out var stopped))
                return prepared ? stopped.Prepared.Task : stopped.Published.Task;
            if (!_dirty.Contains(zone) && !_removed.Contains(zone) && Walkability.World.Find(zone) is { } loaded)
                return Task.FromResult(new NavZoneReady(zone, NavMeshOrigin.Cache, 0, loaded.PolygonCount));
            if (_removed.Remove(zone)) BumpStateLocked();
            if (!_pending.TryGetValue(zone, out var request))
                request = Issue(zone);
            return prepared ? request.Prepared.Task : request.Published.Task;
        }
    }

    RequestState Issue(ZoneCoordinate zone)
    {
        var request = new RequestState(zone, checked(++_generation), _incarnation);
        _pending.Add(zone, request);
        Queue(request);
        return request;
    }

    void Queue(RequestState request) => _queue.Add(new(request, request.Generation, request.Incarnation));
    bool Current(Attempt attempt) => !_disposed && _incarnation == attempt.Incarnation && _pending.TryGetValue(attempt.Request.Zone, out var current) && ReferenceEquals(current, attempt.Request) && current.Generation == attempt.Generation;

    /// <summary>
    /// Invalidate old-world tickets while retaining unchanged published static meshes.
    /// </summary>
    public void NewIncarnation(bool requeuePending = true)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _incarnation = checked(_incarnation + 1);
            var wanted = requeuePending ? _pending.Keys.Concat(_failed.Keys).Distinct().ToArray() : [];
            foreach (var request in _pending.Values)
                Cancel(request);
            _pending.Clear();
            _prepared.Clear();
            _failed.Clear();
            _fresh.Clear();
            _keepRequests.Clear();
            _keepChecked.Clear();
            _clearStanding = true;
            _keptDirty = true;
            BumpStateLocked();
            foreach (var zone in wanted)
                Issue(zone);
        }
    }

    static void Cancel(RequestState request)
    {
        request.Prepared.TrySetCanceled();
        request.Published.TrySetCanceled();
    }

    public bool KeepAt(Vector3 at, long expectedIncarnation)
    {
        lock (_gate)
        {
            if (_disposed || expectedIncarnation != _incarnation || !IsReady(WorldLayout.ZoneOf(at.X, at.Z)))
                return false;
            if (_keepChecked.GetValueOrDefault(at, -1) == _publication || !_keepRequests.Add(at))
                return false;

            // Additional standing points can join the next batch without invalidating an otherwise current snapshot.
            if (!_deferred) BumpStateLocked();
            else if (_readySnapshot is null && _snapshotFault is null) SchedulePrepareSnapshotLocked();
        }

        return _deferred || CommitPrepared().Count > 0;
    }

    /// <summary>
    /// True when a boundary can publish geometry changes or resolve new standing positions.
    /// </summary>
    internal bool HasPrepared
    {
        get
        {
            lock (_gate)
                return _snapshotFault is not null || (_deferred ? _readySnapshot is not null : HasPendingChangesLocked());
        }
    }

    /// <summary>
    /// Inspects the ready queues while their lock is held.
    /// </summary>
    bool HasPendingChangesLocked() => _keptDirty || _clearStanding || _keepRequests.Count != 0
        || _prepared.Count != 0 || _removed.Count != 0 || _withdrawals.Count != 0;

    /// <summary>
    /// Advances the state version and invalidates any previously prepared snapshot.
    /// </summary>
    void BumpStateLocked()
    {
        _stateVersion = checked(_stateVersion + 1);
        _readySnapshot = null;
        _snapshotFault = null;
        if (_deferred && HasPendingChangesLocked()) SchedulePrepareSnapshotLocked();
    }

    /// <summary>
    /// Immutable inputs captured under <see cref="_gate"/> for off-thread snapshot construction.
    /// </summary>
    sealed record SnapshotInput(
        long StateVersion,
        long Incarnation,
        NavWorld BaseWorld,
        ClosureSnapshot BaseClosure,
        bool ClearStanding,
        HashSet<ZoneCoordinate> Withdrawals,
        List<(RequestState Request, NavBuildResult Result)> Prepared,
        Vector3[] KeepRequests);

    /// <summary>
    /// Pre-built immutable navigation snapshot ready for atomic main-thread publication.
    /// </summary>
    sealed record PreparedSnapshot(
        long StateVersion,
        long Incarnation,
        NavWorld BaseWorld,
        ClosureSnapshot NextClosure,
        NavWorld NextWorld,
        HashSet<ZoneCoordinate> Changed,
        List<(RequestState Request, NavBuildResult Result)> Completed,
        Vector3[] CheckedKeepRequests);

    /// <summary>
    /// Captures the pending state under <see cref="_gate"/> for snapshot construction; returns null when nothing is pending.
    /// </summary>
    SnapshotInput? CaptureSnapshotInputLocked()
    {
        if (!HasPendingChangesLocked()) return null;

        var withdrawals = new HashSet<ZoneCoordinate>(_withdrawals);
        withdrawals.UnionWith(_removed);

        var prepared = new List<(RequestState, NavBuildResult)>(_prepared.Count);
        foreach (var zone in _prepared.OrderBy(static z => z.X).ThenBy(static z => z.Y))
        {
            var request = _pending[zone];
            prepared.Add((request, request.Result!));
        }

        var keepRequests = _keepRequests.Count == 0 ? [] : _keepRequests.ToArray();
        return new SnapshotInput(
            _stateVersion,
            _incarnation,
            Walkability.World,
            _closure,
            _clearStanding,
            withdrawals,
            prepared,
            keepRequests);
    }

    /// <summary>
    /// Schedules a single background builder. If inputs change during a build, it picks up the latest state instead of queuing another task.
    /// </summary>
    void SchedulePrepareSnapshotLocked()
    {
        if (_disposed || _preparingSnapshot) return;

        _preparingSnapshot = true;
        _ = Task.Run(PreparePendingSnapshotBackground);
    }

    /// <summary>
    /// Builds immutable snapshots outside <see cref="_gate"/>; stale results and stale faults are discarded before publication.
    /// </summary>
    void PreparePendingSnapshotBackground()
    {
        while (true)
        {
            SnapshotInput? input = null;
            try
            {
                lock (_gate)
                {
                    if (!_disposed) input = CaptureSnapshotInputLocked();
                    if (input is null)
                    {
                        _preparingSnapshot = false;
                        return;
                    }
                }

                _beforeSnapshotBuild?.Invoke();
                var snapshot = BuildSnapshot(input);
                lock (_gate)
                {
                    if (!SnapshotMatchesLocked(snapshot)) continue;

                    // Signal preparation under the same lock that makes the snapshot visible to the committer.
                    SignalPrepared(snapshot);
                    _readySnapshot = snapshot;
                    _preparingSnapshot = false;
                    return;
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (!_disposed && input is not null
                        && (input.StateVersion != _stateVersion || input.Incarnation != _incarnation
                            || !ReferenceEquals(input.BaseWorld, Walkability.World)))
                        continue;

                    if (!_disposed) FailPreparedLocked(error);

                    _preparingSnapshot = false;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Retires requests whose geometry could not enter a snapshot, completing both kinds of waiter. Rebuild can explicitly retry them.
    /// </summary>
    void FailPreparedLocked(Exception error)
    {
        _snapshotFault = ExceptionDispatchInfo.Capture(error);
        foreach (var zone in _prepared)
        {
            if (!_pending.Remove(zone, out var request)) continue;

            _failed[zone] = request;
            request.Prepared.TrySetException(error);
            request.Published.TrySetException(error);
        }

        _prepared.Clear();
    }

    /// <summary>
    /// Returns whether <paramref name="snapshot"/> matches the current pending state version, incarnation and live world.
    /// </summary>
    bool SnapshotMatchesLocked(PreparedSnapshot snapshot) =>
        !_disposed && snapshot.StateVersion == _stateVersion
        && snapshot.Incarnation == _incarnation
        && ReferenceEquals(snapshot.BaseWorld, Walkability.World);

    /// <summary>
    /// Runs incremental closure, structural-sharing pruning and single-pass <see cref="NavWorld"/> assembly for <paramref name="input"/>.
    /// </summary>
    PreparedSnapshot BuildSnapshot(SnapshotInput input)
    {
        float reach = Settings.SeedDistance;
        var closure = input.BaseClosure;
        var world = input.BaseWorld;
        var changed = new HashSet<ZoneCoordinate>();
        var removed = new HashSet<ZoneCoordinate>();

        if (input.ClearStanding)
        {
            closure = closure.ClearStanding(reach, out var standingChanged);
            changed.UnionWith(standingChanged);
        }

        var addedFull = new Dictionary<ZoneCoordinate, ZoneNavMesh>(input.Prepared.Count);
        foreach (var (request, result) in input.Prepared)
            addedFull[request.Zone] = result.Mesh;

        var withdrawOnly = new HashSet<ZoneCoordinate>();
        foreach (var zone in input.Withdrawals)
        {
            if (addedFull.ContainsKey(zone)) continue;

            withdrawOnly.Add(zone);
            if (world.Contains(zone))
            {
                removed.Add(zone);
                changed.Add(zone);
            }
        }

        if (withdrawOnly.Count > 0 || addedFull.Count > 0)
        {
            closure = closure.ApplyZones(withdrawOnly, addedFull, reach, out var zoneChanged);
            changed.UnionWith(zoneChanged);
        }

        foreach (var at in input.KeepRequests)
        {
            var zone = WorldLayout.ZoneOf(at.X, at.Z);
            if (!closure.Full.ContainsKey(zone)) continue;
            if (!closure.TryAddStanding(zone, at, reach, out var nextClosure, out var keepChanged)) continue;

            closure = nextClosure;
            changed.UnionWith(keepChanged);
        }

        var updatedMeshes = new Dictionary<ZoneCoordinate, ZoneNavMesh>();
        foreach (var zone in changed)
        {
            if (!closure.Full.TryGetValue(zone, out var fullMesh)) continue;

            updatedMeshes[zone] = fullMesh.WithKept(closure.LiveKept[zone]).WithoutPruned();
        }

        var nextWorld = removed.Count > 0 || updatedMeshes.Count > 0
            ? world.Apply(removed, updatedMeshes)
            : world;

        return new PreparedSnapshot(
            input.StateVersion,
            input.Incarnation,
            input.BaseWorld,
            closure,
            nextWorld,
            changed,
            input.Prepared,
            input.KeepRequests);
    }

    /// <summary>
    /// Publishes prepared meshes at the world boundary, without waiting for or rebuilding a snapshot in deferred mode.
    /// </summary>
    public IReadOnlySet<ZoneCoordinate> CommitPrepared()
    {
        if (!_deferred) return CommitImmediate();

        PreparedSnapshot ready;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _snapshotFault?.Throw();
            if (_readySnapshot is not { } snapshot || !SnapshotMatchesLocked(snapshot))
                return System.Collections.Frozen.FrozenSet<ZoneCoordinate>.Empty;

            ready = snapshot;
            CommitSnapshotLocked(ready);
        }

        return NotifyPublished(ready);
    }

    /// <summary>
    /// Non-deferred navigation builds and publishes synchronously on its caller, retrying if its inputs were superseded.
    /// </summary>
    IReadOnlySet<ZoneCoordinate> CommitImmediate()
    {
        while (true)
        {
            SnapshotInput? input;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                input = CaptureSnapshotInputLocked();
            }

            if (input is null) return System.Collections.Frozen.FrozenSet<ZoneCoordinate>.Empty;

            var snapshot = BuildSnapshot(input);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!SnapshotMatchesLocked(snapshot)) continue;

                SignalPrepared(snapshot);
                CommitSnapshotLocked(snapshot);
            }

            return NotifyPublished(snapshot);
        }
    }

    /// <summary>
    /// Signals all built requests while the lock still prevents publication from retiring them.
    /// </summary>
    static void SignalPrepared(PreparedSnapshot snapshot)
    {
        foreach (var (request, result) in snapshot.Completed)
            request.Prepared.TrySetResult(new(request.Zone, result.Origin, result.Milliseconds, result.Mesh.PolygonCount));
    }

    /// <summary>
    /// Signals publication outside the service lock, on the thread that committed the snapshot.
    /// </summary>
    IReadOnlySet<ZoneCoordinate> NotifyPublished(PreparedSnapshot snapshot)
    {
        foreach (var (request, result) in snapshot.Completed)
        {
            var ready = new NavZoneReady(
                request.Zone,
                result.Origin,
                result.Milliseconds,
                snapshot.NextWorld.Find(request.Zone)?.PolygonCount ?? result.Mesh.PolygonCount);
            request.Published.TrySetResult(ready);
            ZoneReady?.Invoke(ready);
        }

        return snapshot.Changed;
    }

    /// <summary>
    /// Atomically publishes <paramref name="snapshot"/> under <see cref="_gate"/>.
    /// </summary>
    void CommitSnapshotLocked(PreparedSnapshot snapshot)
    {
        _closure = snapshot.NextClosure;
        _withdrawals.Clear();
        _removed.Clear();
        _clearStanding = false;
        _keptDirty = false;
        foreach (var (request, _) in snapshot.Completed)
        {
            _dirty.Remove(request.Zone);
            _pending.Remove(request.Zone);
        }

        _prepared.Clear();

        if (snapshot.Changed.Count > 0)
        {
            Walkability.SetWorld(snapshot.NextWorld);
            _publication = checked(_publication + 1);
            _keepChecked.Clear();
        }

        foreach (var at in snapshot.CheckedKeepRequests)
        {
            _keepChecked[at] = _publication;
            _keepRequests.Remove(at);
        }

        BumpStateLocked();
    }
}

internal sealed record NavBuildResult(ZoneNavMesh Mesh, NavMeshOrigin Origin, double Milliseconds = 0);
