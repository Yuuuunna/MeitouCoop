using Meitou.Data.World;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Saving;
using System.Numerics;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Host.Input;
using Meitou.Simulation;
using Meitou.Runtime;
using Meitou.Simulation.Session;

namespace Meitou.Game.Host;

/// <summary>
/// A running world: what is loaded (the region around <see cref = "Focus"/>), the two clocks, the game clock, the input and the
/// camera. The host feeds <see cref = "Input"/> from its window and calls <see cref = "Advance"/> once per displayed frame.
/// <list type="bullet">
/// <item>The <b>control tick</b> (<see cref = "Ticks"/>, 30 Hz of real time, whatever the speed) consumes the input, handles pause and
/// speed and moves the camera, so the camera moves while the game is paused. The renderer draws <see cref = "Camera"/> at <see cref = "Alpha"/>.</item>
/// <item>The <b>simulation tick</b> (<see cref = "Simulation"/>, 1/30 s of game time, 30/60/150 per real second at 1x/2x/5x, none while
/// paused) advances <see cref = "Clock"/>. Within a frame all control ticks run first (they may change the speed), then the
/// simulation ticks the speed they left allows (docs/simulation.md "Time model").</item>
/// </list>
/// </summary>
public sealed partial class WorldSession : IDisposable, IClientSession
{
    /// <summary>
    /// Whether the shown snapshot pair and its tick are held while ticks run ahead (docs/simulation.md "Tick ahead").
    /// </summary>
    bool _held;
    /// <summary>
    /// The world tick of the held pair.
    /// </summary>
    long _heldTick;
    /// <summary>
    /// The ticks run ahead and not yet due.
    /// </summary>
    int _aheadTicks;
    /// <summary>
    /// The ticks a frame owes, smoothed (how many the next batch runs ahead), and the speed they were owed at.
    /// </summary>
    double _owedPerFrame = 1, _owedSpeed;
    /// <summary>
    /// The snapshot pair shown while ticks run ahead.
    /// </summary>
    WorldSnapshot? _heldCurrent, _heldPrevious;
    /// <summary>
    /// The thread ticks run ahead on, made on first use.
    /// </summary>
    TickRunner? _runner;
    /// <summary>
    /// Whether ticks run ahead now (between <see cref = "BeginTickAhead"/> and <see cref = "EndTickAhead"/>); nothing may touch the world then.
    /// </summary>
    bool _running;
    /// <summary>
    /// The wall time (ms) of the last ticks run ahead, until <see cref = "TakeAheadMs"/> takes it.
    /// </summary>
    double _aheadMs;
    readonly WorldRuntime _runtime;

    /// <summary>
    /// Smoothed drawn-frame duration for strategy-camera turn and tilt averaging.
    /// </summary>
    double _frameSeconds;
    /// <summary>
    /// Makes the session: the clocks (the world's tick must be the simulation clock's), the game clock, the bindings, the camera rig over the ground
    /// or the sea, and the world with its systems and walkability.
    /// </summary>
    public WorldSession(Vector3 focus, (double X0, double Z0, double X1, double Z1) region, Func<float, float, float> ground, double startHour = GameClock.DefaultStartHour, double tickRate = FixedStepClock.DefaultTickRate, InputBindings? bindings = null, GameClock? clock = null, WorldSettings? simulation = null, IEnumerable<ITickSystem>? systems = null, IWalkability? walkability = null)
    {
        // The game clock advances by the simulation clock's tick and the world by its own: they must be the same length.
        var settings = simulation ?? new WorldSettings();
        if (Math.Abs(settings.TickSeconds - Simulation.TickSeconds) > 1e-6)
            throw new ArgumentException($"the world ticks {settings.TickSeconds} s but the simulation clock {Simulation.TickSeconds} s", nameof(simulation));
        Focus = focus;
        Region = region;
        Ticks = new FixedStepClock(tickRate);
        Clock = clock ?? new GameClock(startHour);
        Bindings = bindings ?? new InputBindings();
        // The game keeps its cameras above the water surface too (docs/formats/camera.md): the lowest ground is the sea.
        Camera = new CameraRig((x, z) => MathF.Max(ground(x, z), Meitou.Data.World.WorldWater.Height));
        _runtime = new WorldRuntime(settings with { StartHours = Clock.TotalHours }, walkability ?? new OpenGroundWalkability(ground), systems);
        World.Terrain.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
        World.Maps.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
    }

    /// <summary>
    /// The point the world was loaded around.
    /// </summary>
    public Vector3 Focus { get; }
    /// <summary>
    /// The loaded region in world X/Z (the detail streams with the camera beyond it).
    /// </summary>
    public (double X0, double Z0, double X1, double Z1) Region { get; }
    /// <summary>
    /// The real-time control tick (input actions, camera, UI).
    /// </summary>
    public FixedStepClock Ticks { get; }
    /// <summary>
    /// The game-time simulation tick.
    /// </summary>
    public SimulationClock Simulation { get; } = new();
    /// <summary>
    /// The game's clock: the hour, the day and the date.
    /// </summary>
    public GameClock Clock { get; }
    /// <summary>
    /// The simulated world; it ticks with the simulation clock. Replaced as a whole by <see cref = "ReplaceWorld"/> (a loaded save); read it again
    /// after a frame, do not keep it.
    /// </summary>
    public World World => _runtime.World;
    /// <summary>
    /// The snapshot the last simulation tick published and the one before it, for interpolating by <see cref = "SimulationAlpha"/>. While ticks run
    /// ahead (<see cref = "BeginTickAhead"/>) or wait to fall due, the pair from before them: the picture moves on only when the clock reaches the last
    /// of them.
    /// </summary>
    public WorldSnapshot CurrentSnapshot => _held ? _heldCurrent! : World.Snapshot;
    /// <summary>
    /// The snapshot before <see cref = "CurrentSnapshot"/> (held while ticks run ahead).
    /// </summary>
    public WorldSnapshot PreviousSnapshot => _held ? _heldPrevious! : World.PreviousSnapshot;
    /// <summary>
    /// The world tick the shown snapshot is of (<see cref = "World.Tick"/> less the ticks run ahead).
    /// </summary>
    public long ShownTick => _held ? _heldTick : World.Tick;
    /// <summary>
    /// Where the frame is between the previous and the current simulation tick (the snapshots' alpha, not the camera's).
    /// </summary>
    public float SimulationAlpha => Simulation.Alpha;
    /// <summary>
    /// The input the host feeds from its window; each control tick consumes it.
    /// </summary>
    public InputState Input { get; } = new();
    /// <summary>
    /// The key and button bindings of the actions.
    /// </summary>
    public InputBindings Bindings { get; }
    /// <summary>
    /// The strategy and free cameras, moved by the control ticks.
    /// </summary>
    public CameraRig Camera { get; }
    /// <summary>
    /// The eye the simulation takes as the camera's (<see cref = "World.ViewPosition"/>) instead of the rig's, while the host holds the view elsewhere
    /// (a character flight, a cinema take); null: the rig's.
    /// </summary>
    public Vector3? ViewEye { get; set; }

    /// <summary>
    /// Local rendered interiors; a remote client never changes the authority's simulation gate.
    /// </summary>
    public IReadOnlySet<string>? ShownInteriors { get; set; }
    /// <summary>
    /// Whether the storages' own put and take levels count (<see cref="World.StorageLevelsApply"/>, taken at each tick's start).
    /// </summary>
    public bool StorageLevelsApply { get; set; } = true;
    public Func<(float Near, float Gigantic)?>? NearReach { get; set; }
    /// <summary>
    /// Where the frame is between the previous and the current control tick (camera interpolation).
    /// </summary>
    public float Alpha => (float)Ticks.Alpha;
    /// <summary>
    /// The speed: 0 while paused by the player, else 1, 2 or 5.
    /// </summary>
    public double TimeScale => Simulation.Speed;

    /// <summary>
    /// Called for each control tick's actions after the session's own handling (pause, speed, camera); the host's actions (quit, screenshot...).
    /// </summary>
    public event Action<ActionState>? Ticked;
    /// <summary>
    /// Swaps in a new world made from <paramref name = "systems"/> (same settings and walkability) at a tick boundary, for a loaded save. <paramref
    ///name = "setup"/> fills the new world (before its first tick, as <c>SaveLoader.Load</c> needs); when it throws the old world stays and the new
    /// one and its systems are disposed. The old world and its systems are disposed after the swap. The control tick, the camera, the input and the
    /// simulation clock carry on; the game clock is the caller's to set. Call it between frames or from a control tick's handler, never from inside a
    /// world tick.
    /// </summary>
    public World ReplaceWorld(IEnumerable<ITickSystem> systems, Action<World>? setup = null)
    {
        EnsureNotRunning();
        var floaters = World.Floaters;
        float nearRadius = World.NearRadius;
        bool benchFacing = World.BenchFacingFix;
        bool prisonPose = World.PrisonPoseFix;
        bool seatBed = World.SeatBedFix;
        bool pickUpTheft = World.PickUpTheftFix;
        bool cagedAnimal = World.CagedAnimalFix;
        bool fixGround = World.GroundRepair;
        bool bagSearch = World.BagSearchFix;
        bool wokenCarry = World.WokenCarryFix;
        bool missingMaterials = World.MissingMaterialsFix;
        bool fetchAll = World.FetchAllFix;
        bool keepMaterials = World.KeepMaterialsFix;
        bool coveredUpgrade = World.CoveredUpgradeFix;
        bool freedSlave = World.FreedSlaveFix;
        bool sleepersStay = World.SleepersStayFix;
        bool formationDrag = World.FormationDrag;
        bool squadFormations = World.SquadFormations;
        bool researchOrder = World.ResearchOrderFix;
        bool animalStayClose = World.AnimalStayCloseFix;
        bool talkOverStarter = World.TalkOverStarterFix;
        bool hungerFloor = World.HungerFloorFix;
        bool counterTalk = World.CounterTalk;
        bool animalsEatLimbs = World.AnimalsEatLimbs;
        bool takeIntoBackpack = World.TakeIntoBackpack;
        bool dropFromLoot = World.DropFromLoot;
        var ground = World.Terrain.Ground;
        World.Terrain.PublishTo(null);
        World.Maps.PublishTo(null);
        World next;
        try
        {
            next = _runtime.ReplaceWorld(systems, candidate =>
            {
                candidate.Floaters = floaters;
                candidate.NearRadius = nearRadius;
                candidate.BenchFacingFix = benchFacing;
                candidate.PrisonPoseFix = prisonPose;
                candidate.SeatBedFix = seatBed;
                candidate.PickUpTheftFix = pickUpTheft;
                candidate.CagedAnimalFix = cagedAnimal;
                candidate.FormationDrag = formationDrag;
                candidate.SquadFormations = squadFormations;
                candidate.GroundRepair = fixGround;
                candidate.BagSearchFix = bagSearch;
                candidate.WokenCarryFix = wokenCarry;
                candidate.MissingMaterialsFix = missingMaterials;
                candidate.FetchAllFix = fetchAll;
                candidate.KeepMaterialsFix = keepMaterials;
                candidate.CoveredUpgradeFix = coveredUpgrade;
                candidate.FreedSlaveFix = freedSlave;
                candidate.SleepersStayFix = sleepersStay;
                candidate.ResearchOrderFix = researchOrder;
                candidate.AnimalStayCloseFix = animalStayClose;
                candidate.TalkOverStarterFix = talkOverStarter;
                candidate.HungerFloorFix = hungerFloor;
                candidate.CounterTalk = counterTalk;
                candidate.AnimalsEatLimbs = animalsEatLimbs;
                candidate.TakeIntoBackpack = takeIntoBackpack;
                candidate.DropFromLoot = dropFromLoot;
                candidate.Terrain.Ground = ground;
                setup?.Invoke(candidate);
            });
        }
        catch
        {
            World.Terrain.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
            World.Maps.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
        World.Maps.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
            throw;
        }

        next.Terrain.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
        next.Maps.PublishTo(Meitou.Data.World.TerrainEditLayer.Shared);
        Camera.Bounds = null;
        // A tick the old world ran ahead goes with it.
        _presentationIdentity = new();
        (_aheadTicks, _held, _heldPrevious, _heldCurrent) = (0, false, null, null);
        (Simulation.LoadingHold, ZonesLoading) = (false, false);
        return next;
    }

    /// <summary>
    /// Called when the session is disposed, for the systems that own threads.
    /// </summary>
    public void Dispose()
    {
        if (_running)
        {
            _running = false;
            try
            {
                _runner!.Wait();
            }
            catch (Exception)
            {
            }
        }

        _runner?.Dispose();
        _runtime.Dispose();
    }

    /// <summary>
    /// The camera to draw this frame.
    /// </summary>
    public CameraState CameraAt() => Camera.At(Alpha);
    /// <summary>
    /// A world tick's wall time (ms), smoothed over the last ten or so ticks, whether run in the frame or ahead (the host's dynamic tick ahead reads
    /// it).
    /// </summary>
    public double TickMs { get; private set; }

    /// <summary>
    /// Folds a tick's wall time into <see cref = "TickMs"/> (a tenth of the change each tick).
    /// </summary>
    void Measure(double ms) => TickMs = TickMs == 0 ? ms : TickMs + (ms - TickMs) * 0.1;
    /// <summary>
    /// Runs one frame's worth of real time: the control ticks it holds, then the simulation ticks; returns the control ticks.
    /// </summary>
    public int Advance(double realSeconds)
    {
        _frameSeconds = _frameSeconds == 0 ? realSeconds : _frameSeconds + (realSeconds - _frameSeconds) * 0.1;
        Camera.Strategy.DrawnFrameSeconds = (float)_frameSeconds;

        int n = Ticks.Advance(realSeconds);
        for (int i = 0; i < n; i++)
            Tick();
        AdvanceSimulation(realSeconds);
        return n;
    }

    /// <summary>
    /// Feeds real time to the simulation clock only and runs the ticks it owes; returns how many ran.
    /// </summary>
    public int AdvanceSimulation(double realSeconds)
    {
        EnsureNotRunning();
        StepLoadingPause();
        int n = Simulation.Advance(realSeconds);
        if (!Simulation.IsPaused)
        {
            if (_owedSpeed > 0 && Simulation.Speed != _owedSpeed)
                _owedPerFrame *= Simulation.Speed / _owedSpeed;
            _owedSpeed = Simulation.Speed;
            _owedPerFrame += (n - _owedPerFrame) * 0.25;
        }

        int run = n;
        if (_aheadTicks > 0 && (n > 0 || Simulation.IsPaused))
        {
            int take = Simulation.IsPaused ? _aheadTicks : Math.Min(n, _aheadTicks);
            for (int i = 0; i < take; i++)
                Clock.Advance(Simulation.TickSeconds);
            _aheadTicks -= take;
            run -= Math.Min(run, take);
            if (_aheadTicks == 0)
                (_held, _heldPrevious, _heldCurrent) = (false, null, null);
        }

        for (int i = 0; i < run; i++)
            SimulationTick(publish: i >= run - 2, views: i == run - 1);
        if (Simulation.IsPaused)
            _runtime.ApplyPausedInterfaceCommands();
        return n;
    }

    /// <summary>
    /// Runs <paramref name = "ticks"/> simulation ticks now while the clock is paused (the agent control channel's <c>step</c>); only the last two
    /// publish a snapshot. Returns the world's tick afterwards.
    /// </summary>
    public long Step(int ticks)
    {
        EnsureNotRunning();
        if (!Simulation.IsPaused)
            throw new InvalidOperationException("step needs the simulation paused");
        SettleAhead();
        for (int i = 0; i < ticks; i++)
            SimulationTick(publish: i >= ticks - 2, views: i == ticks - 1);
        return World.Tick;
    }

    /// <summary>
    /// While the clock is paused: applies the interface commands queued so far now (<see cref = "World.ApplyPausedInterfaceCommands"/>) and publishes
    /// the snapshot, so the control channel's reply already shows their effect. Returns false (nothing done) while the game runs; its next tick takes
    /// them.
    /// </summary>
    public bool ApplyPausedCommandsNow()
    {
        EnsureNotRunning();
        if (!Simulation.IsPaused)
            return false;
        SettleAhead();
        World.ApplyPausedInterfaceCommands();
        return true;
    }

    /// <summary>
    /// One simulation tick: the world runs its phases (publishing its snapshot when <paramref name = "publish"/>), the game clock moves by one tick of
    /// game time.
    /// </summary>
    void SimulationTick(bool publish, bool views)
    {
        World.PhysicsSpeed = (float)(Simulation.Speed > 0 ? Simulation.Speed : Simulation.LastNonZeroSpeed);
        World.ViewPosition = ViewEye ?? Camera.Current.Eye;
        World.ShownInteriors = World.Players.RequiresExplicitControl ? null : ShownInteriors;
        World.StorageLevelsApply = StorageLevelsApply;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        double endHours = Clock.TotalHoursAt(Clock.GameSeconds + Simulation.TickSeconds);
        _runtime.Step(publish, Clock.TotalHours, endHours, Clock.IsDaytime, views);
        Measure(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        Clock.Advance(Simulation.TickSeconds);
    }

    /// <summary>
    /// The wall time (ms) of the last ticks run ahead, 0 once taken (for the profiler).
    /// </summary>
    public double TakeAheadMs()
    {
        double ms = _aheadMs;
        _aheadMs = 0;
        return ms;
    }

    /// <summary>
    /// The last ticks run ahead's ms, left for <see cref = "TakeAheadMs"/>.
    /// </summary>
    public double AheadMs => _aheadMs;

    /// <summary>
    /// Starts the next simulation ticks on a thread of their own, ahead of the clock (docs/simulation.md "Tick ahead"), while the host draws the
    /// world from the shown snapshots; <see cref = "EndTickAhead"/> waits for them. As many run as a frame has owed lately (at least one, at most the
    /// frame budget), so at 2x and 5x a frame's ticks overlap the draw too. Nothing may touch <see cref = "World"/> in between. Does nothing while
    /// paused or with ticks already ahead.
    /// </summary>
    public void BeginTickAhead()
    {
        EnsureNotRunning();
        if (_aheadTicks > 0 || Simulation.IsPaused) return;
        // Rounded down (a tick short runs in the next frame; one too many holds the picture a frame), plus a hair: the average nears a steady count
        // from below. The limit at least 1: under half speed (photo mode's slow motion) it fell below the least.
        int count = (int)Math.Clamp(Math.Floor(_owedPerFrame + 0.1), 1, Math.Max(1, Simulation.MaxTicksPerFrame * Simulation.Speed));
        (_heldPrevious, _heldCurrent, _heldTick, _held) = (World.PreviousSnapshot, World.Snapshot, World.Tick, true);
        World.PhysicsSpeed = (float)Simulation.Speed;
        World.ViewPosition = ViewEye ?? Camera.Current.Eye;
        World.ShownInteriors = World.Players.RequiresExplicitControl ? null : ShownInteriors;
        World.StorageLevelsApply = StorageLevelsApply;
        _runner ??= new TickRunner();
        _runner.Start(_runtime, Clock, Simulation.TickSeconds, count);
        _running = true;
        _aheadTicks = count;
    }

    /// <summary>
    /// Waits for the ticks <see cref = "BeginTickAhead"/> started (rethrowing what they threw); returns whether a running batch was waited on.
    /// </summary>
    public bool EndTickAhead()
    {
        if (!_running)
            return false;
        _running = false;
        _aheadMs = _runner!.Wait(); // one batch a frame at most: the last one, whether or not the profiler took the one before
        Measure(_aheadMs / _aheadTicks);
        return true;
    }

    /// <summary>
    /// Takes the ticks run ahead as run now: the game clock moves by them and the snapshots shown are the world's again (before a save, say).
    /// </summary>
    public void SettleAhead()
    {
        EnsureNotRunning();
        if (_aheadTicks == 0)
            return;
        for (; _aheadTicks > 0; _aheadTicks--)
            Clock.Advance(Simulation.TickSeconds);
        (_held, _heldPrevious, _heldCurrent) = (false, null, null);
    }

    /// <summary>
    /// Throws while ticks run ahead: nothing may touch the world then.
    /// </summary>
    void EnsureNotRunning()
    {
        if (_running)
            throw new InvalidOperationException("a simulation tick is running ahead: call EndTickAhead first");
    }

    /// <summary>
    /// The thread ticks run ahead on (one per session, idle between batches).
    /// </summary>
    sealed class TickRunner : IDisposable
    {
        /// <summary>
        /// The runner's thread.
        /// </summary>
        readonly Thread _thread;
        /// <summary>
        /// Released to start a batch, and when the batch is done.
        /// </summary>
        readonly SemaphoreSlim _start = new(0), _done = new(0);
        /// <summary>
        /// Each tick's calendar boundaries and daylight, filled before releasing the worker.
        /// </summary>
        (double Hours, double EndHours, bool Daytime)[] _starts = [];
        /// <summary>
        /// The number of populated entries for the current batch.
        /// </summary>
        int _count;
        /// <summary>
        /// The batch's wall time in ms.
        /// </summary>
        double _ms;
        /// <summary>
        /// What the batch threw, rethrown by <see cref = "Wait"/>.
        /// </summary>
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;
        /// <summary>
        /// Set by <see cref = "Dispose"/> to end the thread.
        /// </summary>
        volatile bool _stopping;
        WorldRuntime? _runtime;
        /// <summary>
        /// Starts the runner's background thread, above normal like the render thread: it takes simulation items itself, so it
        /// must not sit below its own WorkerPool helpers and get preempted mid-phase.
        /// </summary>
        public TickRunner()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Meitou.Tick", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        /// <summary>
        /// Waits for the batch; rethrows what it threw, else returns its wall time in ms.
        /// </summary>
        public double Wait()
        {
            _done.Wait();
            _runtime = null;
            _failure?.Throw();
            return _ms;
        }

        /// <summary>
        /// The thread's loop: waits for a batch, runs its ticks (only the last two publish), keeps a failure and the time.
        /// </summary>
        void Run()
        {
            while (true)
            {
                _start.Wait();
                if (_stopping)
                    return;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    for (int i = 0; i < _count; i++)
                    {
                        var (hours, endHours, daytime) = _starts[i];
                        _runtime!.Step(publish: i >= _count - 2, hours, endHours, daytime, views: i == _count - 1);
                    }
                }
                catch (Exception e)
                {
                    _failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
                }

                _ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                _done.Release();
            }
        }

        /// <summary>
        /// Ends the thread after any batch running.
        /// </summary>
        public void Dispose()
        {
            if (_stopping)
                return;
            _stopping = true;
            _start.Release();
            _thread.Join();
            _start.Dispose();
            _done.Dispose();
        }

        /// <summary>
        /// Prepares the same clock increments as the foreground tick, reusing the previous batch's storage.
        /// </summary>
        public void Start(WorldRuntime runtime, GameClock clock, double tickSeconds, int count)
        {
            if (_starts.Length < count) Array.Resize(ref _starts, count);

            double seconds = clock.GameSeconds;
            double hours = clock.TotalHours;
            for (int i = 0; i < count; i++)
            {
                double next = seconds + tickSeconds;
                double end = clock.TotalHoursAt(next);
                _starts[i] = (hours, end, clock.IsDaytimeAt(seconds));
                (seconds, hours) = (next, end);
            }

            (_runtime, _count, _failure) = (runtime, count, null);
            _start.Release();
        }
    }

    /// <summary>
    /// One control tick: the actions from the input (pause, speed), then the camera.
    /// </summary>
    public ActionState Tick()
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var actions = Bindings.Resolve(Input.Consume());
        if (actions.Pressed(InputAction.Pause))
            Simulation.PauseKey();
        if (actions.Pressed(InputAction.Speed1))
            Simulation.SetSpeed(1);
        if (actions.Pressed(InputAction.Speed2))
            Simulation.SetSpeed(Simulation.Speeds[1]);
        if (actions.Pressed(InputAction.Speed3))
            Simulation.SetSpeed(Simulation.Speeds[2]);
        if (actions.Pressed(InputAction.TimeFaster))
            Simulation.Faster();
        if (actions.Pressed(InputAction.TimeSlower))
            Simulation.Slower();
        Camera.Update((float)Ticks.TickSeconds, actions);
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        Ticked?.Invoke(actions);
        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        CameraMs += (t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        HandlersMs += (t2 - t1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return actions;
    }

    /// <summary>
    /// The control ticks' wall time since the host last cleared them: the input and camera, and the host's <see cref = "Ticked"/> handlers (for the
    /// play benchmark).
    /// </summary>
    public double CameraMs { get; set; }
    /// <summary>
    /// The host's <see cref = "Ticked"/> handlers' wall time (ms) since the host last cleared it.
    /// </summary>
    public double HandlersMs { get; set; }

    /// <summary>
    /// Loading/idle hosts commit prepared external state only after any tick-ahead worker is joined.
    /// </summary>
    public void SynchronizeWorld()
    {
        EndTickAhead();
        _runtime.Synchronize();
    }

    /// <summary>
    /// Holds only this local world's game clock while the camera's population zones load.
    /// </summary>
    public bool LoadingPause { get; set; }

    /// <summary>
    /// The local loading indicator; remote sessions never stop the shared authority's clock.
    /// </summary>
    public bool ZonesLoading { get; private set; }

    /// <summary>
    /// Advances zone preparation at a tick boundary, preserving the player's selected speed while held.
    /// </summary>
    void StepLoadingPause()
    {
        if (!LoadingPause)
        {
            (Simulation.LoadingHold, ZonesLoading) = (false, false);
            return;
        }

        bool held = Simulation.LoadingHold;
        (Simulation.LoadingHold, ZonesLoading) = World.StepLoadingPause(held, !held && Simulation.IsPaused);
    }

    public double PresentationTick => ShownTick + SimulationAlpha;
    public double PresentationSeconds => Clock.GameSeconds + SimulationAlpha * Simulation.TickSeconds;
    public bool IsPaused => Simulation.IsPaused;
}
