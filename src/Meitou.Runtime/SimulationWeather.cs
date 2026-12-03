using System.Numerics;
using Meitou.Data;
using Meitou.Data.Particles;
using Meitou.Data.World;
using Meitou.Simulation;
using WeatherEffectEntry = Meitou.Data.Particles.WeatherEffectEntry;
using Meitou.Content;

namespace Meitou.Runtime;

/// <summary>
/// World-wide weather and affecting effect nodes, advanced on simulation ticks without renderer callbacks.
/// </summary>
public sealed partial class SimulationWeather : IRuntimeWorldService, IWeatherSource, IWeatherPresentationSource
{
    readonly GameDatabase _database;
    readonly ParticleLibrary _particles;
    readonly Func<float, float, float> _ground;
    readonly List<WeatherAffectZone> _zones = [];
    readonly List<EffectGroup> _placed;
    readonly MapEffectPlacement[] _placements;
    WeakReference<World>? _owner;
    bool _initialized;
    WeatherEffectFrame? _capturedEffects;
    /// <summary>
    /// Regional effect slots indexed in weather schedule order.
    /// </summary>
    readonly RegionalEffects?[] _regional;

    /// <summary>
    /// Fixed map groups with the camera and weather region resolved at placement time.
    /// </summary>
    PlacedEffect[] _placedEffects;

    /// <summary>
    /// Unshared input passed to one effect group at a time.
    /// </summary>
    readonly WeatherEffectInput _input = new();

    /// <summary>
    /// Whether a stationary step invalidated the previously collected hazard zones.
    /// </summary>
    bool _zonesDirty;

    /// <summary>
    /// Calendar step expected after the most recent tick inputs.
    /// </summary>
    (long Tick, double Hours) _expectedEnd = (-1, 0);

    readonly Dictionary<string, IReadOnlyList<WeatherEffectEntry>> _entries = new(StringComparer.Ordinal);
    readonly int _seed;
    public SimulationWeather(WeatherSchedule schedule, GameDatabase database, ParticleLibrary particles, Func<float, float, float> ground, IEnumerable<MapEffectPlacement> placements, int seed = 1)
    {
        Schedule = schedule;
        this._database = database;
        this._particles = particles;
        this._ground = ground;
        this._seed = seed;
        this._placements = placements.ToArray();
        _regional = MapRegions(schedule.World);
        _placed = CreatePlaced();
        _placedEffects = MapPlaced();
    }

    /// <summary>
    /// Maps each populated weather region to its placement area and fixed camera.
    /// </summary>
    static RegionalEffects?[] MapRegions(WeatherWorld weather)
    {
        var cells = new Dictionary<int, List<(float, float, float, float)>>();
        for (int z = 0; z < WeatherAreas.Cells; z++)
            for (int x = 0; x < WeatherAreas.Cells; x++)
            {
                int index = weather.RegionOf(weather.Areas.RegionOf(weather.Data, x, z)).Index;
                if (!cells.TryGetValue(index, out var list)) cells.Add(index, list = []);
                list.Add(WeatherAreas.CellRect(x, z));
            }

        var regions = new RegionalEffects?[weather.Regions.Count];
        foreach (var (index, rects) in cells)
        {
            var first = rects[0];
            var centre = new Vector3((first.Item1 + first.Item3) / 2, 0, (first.Item2 + first.Item4) / 2);
            regions[index] = new(new RegionArea(rects), new EffectCamera(centre, -Vector3.UnitZ));
        }

        return regions;
    }

    public static SimulationWeather Load(GameInstall install, GameDatabase db, Func<float, float, float> ground, int seed = 1) => new(new WeatherSchedule(WeatherWorld.Create(db, install, seed, WeatherTime.At(0))), db, ParticleLibrary.Load(install), ground, MapEffectPlacers.Find(db, MapFeatureFile.Open(install)), seed);
    /// <summary>
    /// Regional group generation, with the subset that can change on a zero-time step.
    /// </summary>
    sealed class RegionalEffects(RegionArea area, EffectCamera camera)
    {
        /// <summary>
        /// Area in which the group's units may be placed.
        /// </summary>
        public readonly RegionArea Area = area;

        /// <summary>
        /// Fixed centre used by the regional simulation.
        /// </summary>
        public readonly EffectCamera Camera = camera;

        /// <summary>
        /// Generation of the groups currently installed.
        /// </summary>
        public int Serial = -1;

        /// <summary>
        /// Groups in catalogue order.
        /// </summary>
        public List<EffectGroup> Groups = [];

        /// <summary>
        /// Groups waiting on a possible spawn, turn or particle cleanup.
        /// </summary>
        public readonly List<EffectGroup> Pending = [];

        /// <summary>
        /// Wind consumed by the last update.
        /// </summary>
        public Vector2 Wind;
    }

    /// <summary>
    /// Cached position and last wind of a fixed map effect.
    /// </summary>
    struct PlacedEffect(EffectGroup group, EffectCamera camera, int region)
    {
        /// <summary>
        /// The fixed group and its live nodes.
        /// </summary>
        public readonly EffectGroup Group = group;

        /// <summary>
        /// Fixed effect position used for its range inputs.
        /// </summary>
        public readonly EffectCamera Camera = camera;

        /// <summary>
        /// Index into the current weather schedule.
        /// </summary>
        public readonly int Region = region;

        /// <summary>
        /// Wind consumed by the last update.
        /// </summary>
        public Vector2 Wind;
    }

    List<EffectGroup> CreatePlaced() => [.._placements.Where(p => Affects(p.Effect)).GroupBy(p => Schedule.World.RegionAt(p.Position.X, p.Position.Z).Index).OrderBy(g => g.Key).SelectMany(g => MapEffectPlacers.Groups(g, _particles, EffectWorld(null), unchecked(_seed + g.Key * 7919)))];
    public WeatherSchedule Schedule { get; private set; }
    /// <summary>
    /// The current hazard zones, refreshed lazily if the clock boundary changed their nodes.
    /// </summary>
    public IReadOnlyList<WeatherAffectZone> Zones
    {
        get
        {
            if (_zonesDirty) CollectZones();

            return _zones;
        }
    }
    public WeatherHere? Forced { get; set; }
    public bool HasWorldOwner => _owner is not null;

    public WeatherFrame CaptureWeather() => new(Schedule.Time, Schedule.World.Snapshot());
    public SimulationWeather CreateSibling() => new(new WeatherSchedule(new WeatherWorld(Schedule.World.Data, Schedule.World.Areas, Schedule.World.Seed, WeatherTime.At(0))), _database, _particles, _ground, _placements, _seed);
    void Claim(World world)
    {
        if (_owner is not null && (!_owner.TryGetTarget(out var existing) || !ReferenceEquals(existing, world)))
            throw new InvalidOperationException("A replacement world requires an independent weather instance.");
        if (!ReferenceEquals(world.Weather, this))
        {
            _owner ??= new(world);
            world.Weather = this;
        }
    }

    public void Synchronize(World world)
    {
        if (world.HasPendingDurableMutation)
            return;
        var profile = world.Profile.Enabled ? world.Profile : null;
        long start = profile is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        SynchronizeClock(world);
        profile?.Span("weather boundary", start);
    }

    /// <summary>
    /// Synchronizes a changed calendar while preserving the settled weather state at ordinary tick boundaries.
    /// </summary>
    void SynchronizeClock(World world)
    {
        Claim(world);
        var now = WeatherTime.FromHours(world.GameHours);
        if (now == Schedule.Time)
        {
            if (!_initialized) RefreshEffects(0);
            return;
        }

        bool normalTick = world.BoundaryPhase == RuntimeBoundaryPhase.TickEnd && world.Tick == _expectedEnd.Tick
            && Math.Abs(world.GameHours - _expectedEnd.Hours) < 1e-10;
        if (normalTick && _initialized && now.Minutes > Schedule.Time.Minutes) FinishTick(now);
        else Advance(now, 0);
    }

    public void Suspend(World world)
    {
        if (ReferenceEquals(world.Weather, this))
            world.Weather = null;
    }

    public void Reset()
    {
        var world = Schedule.World;
        Schedule = new WeatherSchedule(new WeatherWorld(world.Data, world.Areas, world.Seed, WeatherTime.At(0)));
        ClearRegional();
        _placed.Clear();
        _placed.AddRange(CreatePlaced());
        _placedEffects = MapPlaced();
        Forced = null;
    }

    public WeatherHere? At(float x, float z)
    {
        if (Forced is { } forced)
            return forced;
        var r = Schedule.World.RegionAt(x, z);
        return new WeatherHere(r.Weather.AffectType, r.Strength, r.Def.AcidicGround, r.Def.AcidicWater, r.WindSpeed, r.Weather.Wetness);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        Claim(world);
        Advance(WeatherTime.FromHours(world.GameHours), world.TickSeconds);
        _expectedEnd = (world.Tick + 1, world.GameHours + world.TickSeconds / World.SecondsPerGameHour);
    }

    public void Advance(WeatherTime now, float seconds)
    {
        if (!float.IsFinite(seconds) || seconds < 0)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        if (now.Minutes < Schedule.Time.Minutes)
        {
            var forced = Forced;
            Reset();
            Forced = forced;
        }

        Schedule.Advance(now);
        RefreshEffects(seconds);
    }

    /// <summary>
    /// Advances elapsed effect time and gathers the hazards used by the simulation phases.
    /// </summary>
    void RefreshEffects(float seconds)
    {
        _capturedEffects = null;
        _initialized = true;
        _zones.Clear();
        var regions = Schedule.World.Regions;
        for (int i = 0; i < _regional.Length; i++)
            if (_regional[i] is { } effects) StepRegion(regions[i], effects, seconds);

        foreach (ref var placed in _placedEffects.AsSpan())
        {
            SetPlacedWind(ref placed, regions[placed.Region]);
            StepGroup(placed.Group, seconds, placed.Camera);
            CollectGroupZones(placed.Group);
        }

        _zonesDirty = false;
    }

    /// <summary>
    /// Advances the schedule to the committed tick time and settles only groups that can change without elapsed time.
    /// </summary>
    void FinishTick(WeatherTime now)
    {
        Schedule.Advance(now);
        var regions = Schedule.World.Regions;
        for (int i = 0; i < _regional.Length; i++)
            if (_regional[i] is { } effects) SettleRegion(regions[i], effects);

        foreach (ref var placed in _placedEffects.AsSpan())
        {
            var region = regions[placed.Region];
            if (SameWind(placed.Wind, WindOf(region))) continue;

            SetPlacedWind(ref placed, region);
            StepGroup(placed.Group, 0, placed.Camera);
        }
    }

    /// <summary>
    /// Steps a region in catalogue order and records any effects that can change again at the clock boundary.
    /// </summary>
    void StepRegion(WeatherRegion region, RegionalEffects effects, float seconds)
    {
        EnsureGeneration(region, effects);
        effects.Pending.Clear();
        if (effects.Groups.Count == 0) return;

        effects.Wind = WindOf(region);
        _input.SetConditions(region.Strength, effects.Wind);
        foreach (var group in effects.Groups)
        {
            StepGroup(group, seconds, effects.Camera);
            if (CollectGroupZones(group)) effects.Pending.Add(group);
        }
    }

    /// <summary>
    /// Handles generation changes, wind changes and pending zero-time work without stepping settled groups again.
    /// </summary>
    void SettleRegion(WeatherRegion region, RegionalEffects effects)
    {
        bool generation = EnsureGeneration(region, effects);
        var wind = WindOf(region);
        var pending = generation || !SameWind(effects.Wind, wind) ? effects.Groups : effects.Pending;
        if (pending.Count == 0) return;

        effects.Wind = wind;
        _input.SetConditions(region.Strength, wind);
        foreach (var group in pending) StepGroup(group, 0, effects.Camera);

        if (generation || effects.Pending.Count != 0) _zonesDirty = true;
    }

    /// <summary>
    /// Changes the effect catalogue only when a new weather begins.
    /// </summary>
    bool EnsureGeneration(WeatherRegion region, RegionalEffects effects)
    {
        if (effects.Serial == region.Serial) return false;

        _zonesDirty = true;
        _capturedEffects = null;
        effects.Serial = region.Serial;
        effects.Groups = CreateRegional(region, effects.Area);
        effects.Pending.Clear();
        return true;
    }

    /// <summary>
    /// Captures positions and regional indices once for fixed map effects.
    /// </summary>
    PlacedEffect[] MapPlaced()
    {
        var placed = new PlacedEffect[_placed.Count];
        for (int i = 0; i < placed.Length; i++)
        {
            var group = _placed[i];
            var position = group.Units.Count > 0 ? group.Units[0].Position : Vector3.Zero;
            int region = Schedule.World.RegionAt(position.X, position.Z).Index;
            placed[i] = new(group, new EffectCamera(position, -Vector3.UnitZ), region);
        }

        return placed;
    }

    /// <summary>
    /// Records the wind read by a fixed group and prepares its update input.
    /// </summary>
    void SetPlacedWind(ref PlacedEffect placed, WeatherRegion region)
    {
        placed.Wind = WindOf(region);
        _input.SetConditions(region.Strength, placed.Wind);
    }

    /// <summary>
    /// Returns wind velocity in the ground plane.
    /// </summary>
    static Vector2 WindOf(WeatherRegion region) => region.WindDirection * region.WindSpeed;

    /// <summary>
    /// Checks wind bits, including signed zero, as they are written to effect checkpoints.
    /// </summary>
    static bool SameWind(Vector2 a, Vector2 b) => BitConverter.SingleToInt32Bits(a.X) == BitConverter.SingleToInt32Bits(b.X)
        && BitConverter.SingleToInt32Bits(a.Y) == BitConverter.SingleToInt32Bits(b.Y);

    public void Restore(IEnumerable<WeatherRegionSnapshot> regions, WeatherTime now)
    {
        Schedule.Restore(regions, now);
        ClearRegional();
    }

    internal void RestoreCandidate(WeatherFrame frame)
    {
        if (HasWorldOwner)
            throw new InvalidOperationException("Candidate weather must not belong to an existing world.");
        frame.Validate();
        if (!frame.Enabled)
            throw new InvalidDataException("A saved simulation weather frame must be enabled.");
        Schedule.AcceptPresentation(frame); // validate exact content before applying the save's random-source reset
        Schedule.Restore(frame.Regions, frame.Time);
        ClearRegional();
    }

    /// <summary>
    /// Clears regional generations while preserving static placement metadata for the next update.
    /// </summary>
    void ClearRegional()
    {
        foreach (var effects in _regional)
        {
            if (effects is null) continue;

            effects.Serial = -1;
            effects.Groups.Clear();
            effects.Pending.Clear();
        }

        _zones.Clear();
        _zonesDirty = false;
        _initialized = false;
        _capturedEffects = null;
        _expectedEnd = (-1, 0);
    }

    IReadOnlyList<WeatherEffectEntry> Effects(WeatherDef weather)
    {
        if (_entries.TryGetValue(weather.StringId, out var found))
            return found;
        var list = new List<WeatherEffectEntry>();
        foreach (var e in weather.Effects)
            if (_database.Find(e.Effect.StringId)is { } record)
                list.Add(new WeatherEffectEntry(EffectRecord.From(record, _database), e.MaxCount, (int)e.RespawnMin, (int)e.RespawnMax));
        return _entries[weather.StringId] = list;
    }

    static bool Affects(EffectRecord effect) => effect.AffectType != WeatherAffecting.None && effect.EffectRadius > 0;
    EffectWorld EffectWorld(IEffectArea? area) => new()
    {
        Persistent = true,
        GroundHeight = _ground,
        Area = area,
        ActiveRadius = float.PositiveInfinity
    };
    List<EffectGroup> CreateRegional(WeatherRegion region, IEffectArea area)
    {
        var groups = new List<EffectGroup>();
        int number = 0;
        foreach (var entry in Effects(region.Weather))
            if (Affects(entry.Effect) && !entry.Effect.IsCameraGroup && EffectGroups.Create(entry, _particles, unchecked(_seed + region.Index * 7919 + region.Serial * 31 + number++), EffectWorld(area))is { } group)
                groups.Add(group);
        return groups;
    }

    /// <summary>
    /// Steps independent particle units serially to avoid queue and array allocation on each group.
    /// </summary>
    void StepGroup(EffectGroup group, float seconds, in EffectCamera camera)
    {
        group.Update(seconds, camera, _input);
        group.SimulateSerial(CancellationToken.None);
        _capturedEffects = null;
    }

    /// <summary>
    /// Collects a group's hazards and detects remaining work that can affect its zero-time update.
    /// </summary>
    bool CollectGroupZones(EffectGroup group)
    {
        var respawning = group as RespawningEffectGroup;
        bool pending = group is GlobalEffectGroup or GlobalPointEffectGroup || respawning?.SpawnDue == true;
        var units = group.Units;
        for (int i = 0; i < units.Count; i++)
        {
            var unit = units[i];
            if (!unit.Stopped)
                _zones.Add(new WeatherAffectZone(unit.Position, group.Effect.EffectRadius, group.Effect.AffectType, group.Effect.EffectStrength));
            if (respawning is not null) pending |= unit.Done || respawning.TurnDue(unit);
        }

        return pending;
    }

    /// <summary>
    /// Rebuilds the hazard projection when a clock boundary changed its nodes.
    /// </summary>
    void CollectZones()
    {
        _zones.Clear();
        foreach (var effects in _regional)
        {
            if (effects is null) continue;
            foreach (var group in effects.Groups) CollectGroupZones(group);
        }

        foreach (var group in _placed) CollectGroupZones(group);
        _zonesDirty = false;
    }
}
