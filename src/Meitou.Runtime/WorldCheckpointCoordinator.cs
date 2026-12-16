using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace Meitou.Runtime;
public readonly record struct CheckpointPoint(long Tick, ulong Revision, double GameHours, bool Daytime);
/// <summary>
/// Opaque detached payload. Only its originating coordinator may commit it.
/// </summary>
public sealed class CapturedCheckpoint
{
    internal CapturedCheckpoint(WorldCheckpointCoordinator producer, long sequence, CheckpointPoint point, SaveGame world, byte[]? metadata, SimulationWeatherState? weather) => (Producer, Sequence, Point, World, Metadata, Weather) = (producer, sequence, point, world, metadata, weather);
    internal WorldCheckpointCoordinator Producer { get; }
    internal SaveGame World { get; }
    internal byte[]? Metadata { get; set; }
    internal SimulationWeatherState? Weather { get; }
    /// <summary>
    /// Detached save finalizer (terrain/map patches and variable records), released after materialization.
    /// </summary>
    internal Action? FinalizeSave { get; set; }
    /// <summary>
    /// Detached player-registry JSON encoder, released after materialization into <see cref="Metadata"/>.
    /// </summary>
    internal Func<byte[]>? EncodeMetadata { get; set; }
    /// <summary>Detached encoders, released after successful materialization even if the store later needs a retry.</summary>
    internal Action? EncodeMods { get; set; }
    public long Sequence { get; }
    public CheckpointPoint Point { get; }
}

/// <summary>
/// CleanupFailure is reported separately when the new world loaded/activated successfully but old-world disposal failed.
/// </summary>
public sealed record CheckpointRestoreResult(WorldCheckpointCoordinator Coordinator, Exception? CleanupFailure);
/// <summary>
/// Capture/Restore run on the serialized world owner. Commit may run on a worker: its payload is detached and world stepping can
/// continue. Replacement/disposal and producer handoff wait for a committing checkpoint; stale captures cannot overwrite newer ones.
/// </summary>
public sealed class WorldCheckpointCoordinator
{
    const string FormatKey = "meitou runtime checkpoint", HoursKey = "meitou precise game hours", TickKey = "meitou checkpoint tick", RevisionKey = "meitou checkpoint revision", DaytimeKey = "meitou checkpoint daytime";
    readonly WorldRuntime _runtime;
    readonly World _source;
    readonly PopulationData _data;
    readonly CheckpointStore _store;
    readonly SaveCaptureOptions _options;
    readonly long _owner;
    readonly ModHost? _mods;
    /// <summary>
    /// Serializes access to the single in-flight background commit task and its latched failure.
    /// </summary>
    readonly Lock _backgroundGate = new();
    /// <summary>
    /// Currently running or unacknowledged background checkpoint commit task, if any.
    /// </summary>
    Task<Guid>? _pendingCommit;
    /// <summary>
    /// Latched failure from a background commit, rethrown loudly on the next flush or check.
    /// </summary>
    ExceptionDispatchInfo? _backgroundFailure;
    long _nextCapture, _committed;
    Guid _committedId;
    public WorldCheckpointCoordinator(WorldRuntime runtime, PopulationData data, CheckpointStore store, SaveCaptureOptions options, LoadedSave? loaded = null, ModHost? mods = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        this._runtime = runtime;
        this._data = data;
        this._store = store;
        this._options = options;
        _source = runtime.World;
        if (_source.Systems.OfType<PopulationSystem>().Any(p => !ReferenceEquals(p.Data, data)))
            throw new ArgumentException("The checkpoint catalogue must belong to the active world.", nameof(data));
        Loaded = loaded;
        this._mods = mods;
        _owner = runtime.ClaimCheckpointOwner(_source);
    }

    public LoadedSave? Loaded { get; }
    internal World Source => _source;
    internal PopulationData Population => _data;
    internal WorldRuntime Runtime => _runtime;

    internal void VerifyActive() => _runtime.VerifyCheckpointOwner(_source, _owner);
    /// <summary>
    /// Validates the active runtime before a server service uses this coordinator for critical persistence.
    /// </summary>
    public void VerifyOwner(WorldRuntime candidate)
    {
        if (!ReferenceEquals(_runtime, candidate))
            throw new ArgumentException("Checkpoint coordinator belongs to another runtime.", nameof(candidate));
        VerifyActive();
    }

    internal World.DurableMutation BeginDurableMutation() => _runtime.WithCheckpointOwner(_source, _owner, _source.BeginDurableMutation);
    public CapturedCheckpoint Capture() => CaptureCore(null);
    internal CapturedCheckpoint CaptureDurable(World.DurableMutation token) => CaptureCore(token);
    /// <summary>
    /// Clone the immutable loaded base on the writer. Fresh faction relations are live and stay on the owner.
    /// Only the returned one-shot capture touches the world.
    /// </summary>
    internal Func<CapturedCheckpoint> PrepareCapture() => PrepareCapture(visitedZones: null);

    /// <summary>
    /// Clone the immutable loaded base, strip legacy variables, pre-complete known visited zones, and pre-index building states off-thread.
    /// Only the returned one-shot capture touches the world.
    /// </summary>
    internal Func<CapturedCheckpoint> PrepareCapture(IReadOnlyCollection<ZoneCoordinate>? visitedZones)
    {
        var prepared = Loaded is null ? null : SaveCapture.PrepareState(_data, Loaded, _options, visitedZones);
        int used = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("Checkpoint base already consumed.");
            return CaptureCore(null, prepared);
        };
    }

    CapturedCheckpoint CaptureCore(World.DurableMutation? token, SaveCapture.PreparedSave? prepared = null)
    {
        _runtime.VerifyCheckpointOwner(_source, _owner);
        if (!_source.AtTickBoundary)
            throw new InvalidOperationException("Checkpoint capture requires a world boundary.");
        if (token is null)
            _runtime.Synchronize();
        else
            _source.VerifyDurableMutation(token);
        _source.ReturnAllHeldItems();
        long started = Stopwatch.GetTimestamp();
        var point = Point(_source);
        var clock = Clock(point.GameHours);
        // CaptureStateDeferred owns its base and newly written records; the background writer finalizes patches and variables.
        var deferred = SaveCapture.CaptureStateDeferred(_source, _data, clock, Loaded, _options, prepared);
        var save = deferred.Game;
        long worldDone = Stopwatch.GetTimestamp();
        var encodeMods = _mods?.CaptureCheckpointData(_source, save.ModData);
        long modsDone = Stopwatch.GetTimestamp();
        var weather = WeatherCheckpoint.Capture(_source, _data, save);
        if (_options.Levels is null)
            foreach (var zone in _source.VisitedZones)
                if (!save.Zones.ContainsKey(zone))
                    throw new InvalidDataException("A visited region has no saved zone; provide its level data when capturing.");
        var metadata = PlayerRegistrySave.CaptureDeferred(_source, _data);
        _runtime.VerifyCheckpointOwner(_source, _owner);
        if (Point(_source) != point || !_source.AtTickBoundary)
            throw new InvalidOperationException("The world changed during checkpoint capture.");
        save.Camera.Record.Ints[FormatKey] = 1;
        save.Camera.Record.Strings[HoursKey] = point.GameHours.ToString("R", CultureInfo.InvariantCulture);
        save.Camera.Record.Strings[TickKey] = point.Tick.ToString(CultureInfo.InvariantCulture);
        save.Camera.Record.Strings[RevisionKey] = point.Revision.ToString(CultureInfo.InvariantCulture);
        save.Camera.Record.Bools[DaytimeKey] = point.Daytime;
        if (Stopwatch.GetElapsedTime(started).TotalSeconds >= WorldRuntime.TickSeconds)
            Console.WriteLine($"checkpoint tick={point.Tick} worldMs={Stopwatch.GetElapsedTime(started, worldDone).TotalMilliseconds:F1} " +
                $"modsMs={Stopwatch.GetElapsedTime(worldDone, modsDone).TotalMilliseconds:F1} otherMs={Stopwatch.GetElapsedTime(modsDone).TotalMilliseconds:F1}");
        return new CapturedCheckpoint(this, checked(++_nextCapture), point, save, metadata: null, weather)
        {
            FinalizeSave = deferred.FinalizeSave,
            EncodeMetadata = metadata.Encode,
            EncodeMods = encodeMods,
        };
    }

    /// <summary>
    /// Whether a background checkpoint commit is currently serializing, compressing, or flushing to disk.
    /// </summary>
    public bool IsCommitPending
    {
        get
        {
            lock (_backgroundGate)
                return _pendingCommit is { IsCompleted: false };
        }
    }

    /// <summary>
    /// Rethrows any unobserved failure from a background checkpoint commit and clears the latched error.
    /// </summary>
    public void ThrowIfBackgroundFaulted()
    {
        ExceptionDispatchInfo? failure;
        lock (_backgroundGate)
        {
            failure = _backgroundFailure;
            _backgroundFailure = null;
            if (_pendingCommit is { IsCompleted: true } completed)
            {
                _ = completed.Exception;
                _pendingCommit = null;
            }
        }

        failure?.Throw();
    }

    /// <summary>
    /// Starts committing a detached capture on a background worker if no previous commit is still flushing.
    /// Returns null when backpressure is active; rethrows any prior background failure before accepting new work.
    /// </summary>
    public Task<Guid>? TryStartBackgroundCommit(CapturedCheckpoint captured, Action<CheckpointStage>? observer = null)
    {
        ArgumentNullException.ThrowIfNull(captured);
        if (!ReferenceEquals(captured.Producer, this))
            throw new ArgumentException("Capture belongs to a different checkpoint producer.", nameof(captured));

        lock (_backgroundGate)
        {
            if (_backgroundFailure is { } failure)
            {
                _backgroundFailure = null;
                if (_pendingCommit is { IsCompleted: true } completed)
                {
                    _ = completed.Exception;
                    _pendingCommit = null;
                }

                failure.Throw();
            }

            if (_pendingCommit is { IsCompleted: false })
                return null;

            // Long CPU-bound compression must not occupy a pool worker needed by the server loop or network continuations.
            _pendingCommit = Task.Factory.StartNew(() => CommitBackground(captured, observer), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return _pendingCommit;
        }
    }

    /// <summary>
    /// Waits for any in-flight background checkpoint commit to finish and propagates any failure loudly.
    /// </summary>
    public async Task FlushPendingCommitAsync(CancellationToken cancellation = default)
    {
        Task<Guid>? pending;
        lock (_backgroundGate)
            pending = _pendingCommit;

        if (pending is not null)
        {
            try
            {
                await pending.WaitAsync(cancellation).ConfigureAwait(false);
            }
            finally
            {
                ClearCompletedBackground(pending);
            }
        }

        ThrowIfBackgroundFaulted();
    }

    public Guid Commit(CapturedCheckpoint captured, Action<CheckpointStage>? observer = null) =>
        CommitCore(captured, observer, allowSuperseded: false);

    /// <summary>
    /// Executes detached mod encoding, derived-field updates, weather compression, and atomic store commit.
    /// </summary>
    Guid CommitCore(CapturedCheckpoint captured, Action<CheckpointStage>? observer, bool allowSuperseded)
    {
        ArgumentNullException.ThrowIfNull(captured);
        if (!ReferenceEquals(captured.Producer, this))
            throw new ArgumentException("Capture belongs to a different checkpoint producer.", nameof(captured));
        return _runtime.WithCheckpointOwner(_source, _owner, () =>
        {
            if (captured.Sequence < _committed)
                return allowSuperseded ? _committedId : throw new InvalidOperationException("A newer capture has already committed.");
            if (captured.Sequence == _committed)
                return _committedId;
            captured.FinalizeSave?.Invoke();
            captured.FinalizeSave = null;
            captured.EncodeMods?.Invoke();
            captured.EncodeMods = null;
            captured.World.UpdateDerived();
            if (captured.Weather is { } weather)
                WeatherCheckpoint.Encode(weather, captured.World);
            if (captured.Metadata is null)
            {
                captured.Metadata = captured.EncodeMetadata!();
                captured.EncodeMetadata = null;
            }
            var id = _store.Commit(captured.World, captured.Metadata, observer);
            _committed = captured.Sequence;
            _committedId = id;
            return id;
        });
    }

    /// <summary>
    /// Runs a background commit and latches any exception for loud propagation without swallowing errors.
    /// </summary>
    Guid CommitBackground(CapturedCheckpoint captured, Action<CheckpointStage>? observer)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            return CommitCore(captured, observer, allowSuperseded: true);
        }
        catch (Exception error)
        {
            lock (_backgroundGate)
                _backgroundFailure = ExceptionDispatchInfo.Capture(error);
            throw;
        }
    }

    /// <summary>
    /// Clears a completed background commit task and its already-observed failure from coordinator state.
    /// </summary>
    void ClearCompletedBackground(Task<Guid> completed)
    {
        if (!completed.IsCompleted) return;

        lock (_backgroundGate)
        {
            if (!ReferenceEquals(_pendingCommit, completed)) return;

            _ = completed.Exception;
            _pendingCommit = null;
            _backgroundFailure = null;
        }
    }

    /// <summary>
    /// Candidate data must be independent of the live catalogue; factory runs after dynamic faction reconstruction.
    /// </summary>
    public CheckpointRestoreResult Restore(StoredCheckpoint checkpoint, PopulationData candidateData, Func<PopulationData, IEnumerable<ITickSystem>> systems, SaveCaptureOptions candidateOptions, IAppearanceSource? appearances = null, bool deferPlayerRoles = false, Action<World>? configureWorld = null)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(candidateData);
        ArgumentNullException.ThrowIfNull(systems);
        ArgumentNullException.ThrowIfNull(candidateOptions);
        if (ReferenceEquals(_data, candidateData) || ReferenceEquals(_data.Relations, candidateData.Relations))
            throw new ArgumentException("Restore needs an independent candidate catalogue.", nameof(candidateData));
        var save = checkpoint.World.Clone();
        var metadata = checkpoint.Metadata.ToArray();
        var point = ReadPoint(save);
        return _mods is null ? RestoreCandidate() : _mods.PrepareWorld(candidateData, RestoreCandidate);
        CheckpointRestoreResult RestoreCandidate() => _runtime.WithCheckpointOwner(_source, _owner, () =>
        {
            PlayerRegistrySave.PrepareCatalogue(candidateData, metadata);
            LoadedSave? loaded = null;
            World? prepared = null;
            Exception? cleanup = null;
            try
            {
                _runtime.ReplaceWorld(systems(candidateData), world =>
                {
                    prepared = world;
                    world.GameHours = point.GameHours;
                    world.Daytime = point.Daytime;
                    loaded = SaveLoader.Load(world, save, candidateData, new SaveLoadOptions { GameHoursOverride = point.GameHours, MultiplayerMetadata = metadata, Appearances = appearances, DeferPlayerRoles = deferPlayerRoles });
                    if (loaded.MissingMods.Count != 0)
                        Console.Error.WriteLine($"Checkpoint {checkpoint.Id} references unloaded data files: {string.Join(", ", loaded.MissingMods)}");
                    PlayerRegistrySave.Restore(world, candidateData, metadata);
                    WeatherCheckpoint.Restore(world, save, point.GameHours);
                    configureWorld?.Invoke(world);
                    _mods?.RestoreSaveData(world, save.ModData, strict: true);
                    var running = _mods?.Mods.Select(m => m.Manifest.Id).ToHashSet(StringComparer.Ordinal) ?? [];
                    Meitou.Simulation.Ai.SquadAutonomy.DropUnowned(world, running.Contains);
                    Meitou.Simulation.Factions.SquadManagement.DropUnownedUncounted(world, running.Contains);
                    Meitou.Simulation.Trading.TradeSystem.DropUnownedShops(world, running.Contains, out _);
                    Meitou.Simulation.Factions.SquadManagement.DropUnownedPurses(world, running.Contains);
                    Meitou.Simulation.Factions.SquadManagement.DropUnownedDormant(world, running.Contains);
                    Meitou.Simulation.Factions.SquadManagement.DropUnownedOptions(world, running.Contains);
                    Meitou.Simulation.Population.PopulationSystem.DropUnownedHolds(world, running.Contains);
                    var start = checkpoint.Start;
                    if (_mods is null) world.TellReady(start);
                    else _mods.TellReady(world, start);
                });
            }
            catch (Exception e)when (prepared is not null && ReferenceEquals(_runtime.World, prepared))
            {
                // Replacement already succeeded. Preserve access to the valid new world and report disposal failure to the host.
                cleanup = e;
            }

            return new CheckpointRestoreResult(new WorldCheckpointCoordinator(_runtime, candidateData, _store, candidateOptions, loaded, _mods), cleanup);
        });
    }

    static CheckpointPoint Point(World world) => new(world.Tick, world.StateRevision, world.GameHours, world.Daytime);
    static SaveClock Clock(double hours)
    {
        if (!double.IsFinite(hours) || hours < 0 || hours / 24 >= int.MaxValue)
            throw new InvalidDataException("Invalid checkpoint game time.");
        long minutes = (long)Math.Floor(hours * 60);
        return new SaveClock((int)(minutes / 1440), (int)(minutes / 60 % 24), (int)(minutes % 60));
    }

    static CheckpointPoint ReadPoint(SaveGame save)
    {
        var record = save.Camera.Record;
        if (record.Ints.GetValueOrDefault(FormatKey) != 1 || !double.TryParse(record.Strings.GetValueOrDefault(HoursKey), NumberStyles.Float, CultureInfo.InvariantCulture, out double hours) || !long.TryParse(record.Strings.GetValueOrDefault(TickKey), NumberStyles.None, CultureInfo.InvariantCulture, out long tick) || !ulong.TryParse(record.Strings.GetValueOrDefault(RevisionKey), NumberStyles.None, CultureInfo.InvariantCulture, out ulong revision) || !record.Bools.TryGetValue(DaytimeKey, out bool daytime))
            throw new InvalidDataException("Missing or invalid runtime checkpoint timing.");
        var clock = Clock(hours);
        if (clock.Day != save.Camera.Day || clock.Hour != save.Camera.Hour || clock.Minute != save.Camera.Minute)
            throw new InvalidDataException("Checkpoint timing does not match the world file.");
        return new CheckpointPoint(tick, revision, hours, daytime);
    }
}
