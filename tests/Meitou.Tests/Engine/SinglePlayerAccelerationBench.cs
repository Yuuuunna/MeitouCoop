using System.Diagnostics;
using System.Numerics;
using Meitou.Content;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Runtime;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Tests.Simulation;
using Meitou.Tests.World;
using SimWorld = Meitou.Simulation.World;
using static Meitou.Tests.Bodies.BodyFixtures;

namespace Meitou.Tests.Engine;

/// <summary>
/// Asset-free fixed-step workload with the graphical host's last-two-publishes cadence.
/// </summary>
[Bench]
public sealed class SinglePlayerAccelerationBench(ITestOutputHelper output)
{
    /// <summary>
    /// The number of ticks in each sample, at every speed.
    /// </summary>
    const int SampleTicks = 150;

    /// <summary>
    /// Measures the warmed world at each supported running speed. Boundary time includes its weather work.
    /// </summary>
    [Fact]
    public void AcceleratedSinglePlayer()
    {
        var directory = Directory.CreateTempSubdirectory("meitou-acceleration-");
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "data"));
            File.WriteAllBytes(Path.Combine(directory.FullName, "data", "gamedata.base"), []);
            var install = GameInstall.Open(directory.FullName);

            foreach (int speed in new[] { 1, 2, 5 })
                Measure(install, speed);

            VerifyWeatherBoundary();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Compares the measured tick's weather path to a full zero-time update after every calendar step.
    /// </summary>
    static void VerifyWeatherBoundary()
    {
        var weather = WeatherHazardCheckpointTests.Scene().Weather;
        var reference = weather.CreateSibling();
        using var runtime = new WorldRuntime(new WorldSettings { StartHours = 49.9995, PublishSnapshots = false },
            new OpenGroundWalkability(static (_, _) => 20), [weather]);
        var world = runtime.World;
        reference.Advance(WeatherTime.FromHours(world.GameHours), 0);

        for (int i = 0; i < 450; i++)
        {
            reference.Advance(WeatherTime.FromHours(world.GameHours), world.TickSeconds);
            runtime.Step(publish: false);
            reference.Advance(WeatherTime.FromHours(world.GameHours), 0);
            Assert.Equal(reference.Zones, weather.Zones);
            if (i % 17 == 0)
                Assert.Equal(ParticleCheckpointTests.Encoded(reference.CaptureState()), ParticleCheckpointTests.Encoded(weather.CaptureState()));
        }
    }

    /// <summary>
    /// Supplies a fresh scene and reports all samples so benchmark variance remains visible.
    /// </summary>
    void Measure(GameInstall install, int speed)
    {
        var (database, weather) = WeatherHazardCheckpointTests.Scene();
        var levels = new WorldLevelData();
        var population = SyntheticTown.Data(database);
        using var navigation = new NavSystem(install, database, levels, static (_, _) => 300, deferPublication: true);
        var regions = new ReadyRegions(navigation);
        var buildings = new WorldBuildings(database, new NavigationBuildingSink(navigation));
        var locks = new LockSystem(BaseGame, Meitou.Simulation.Bodies.BodyOptions.Default);
        using var runtime = new WorldRuntime(new WorldSettings(), new OpenGroundWalkability(static (_, _) => 300),
            [weather, locks, new ProductionSystem(population), new WorldFoliageOwnership(levels, population, navigation), buildings,
                new WorldRegionNavigation(regions, clock: () => regions.Now), new WorldNavigation(navigation), new WorldGateRegions(navigation)]);
        runtime.Speed = speed;
        runtime.World.PhysicsSpeed = speed;
        Populate(runtime.World);
        runtime.World.Profile.Enabled = true;
        Run(runtime, regions, speed, SampleTicks * 2);

        for (int sample = 0; sample < 5; sample++)
            Sample(runtime, regions, speed);
    }

    /// <summary>
    /// Measures process-wide managed allocations, including the publish workers.
    /// </summary>
    void Sample(WorldRuntime runtime, ReadyRegions regions, int speed)
    {
        var world = runtime.World;
        var profile = world.Profile;
        profile.Clear();
        long tick = world.Tick;
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1);
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        Run(runtime, regions, speed, SampleTicks);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;

        Assert.False(world.Players.RequiresExplicitControl);
        Assert.Equal(tick + SampleTicks, world.Tick);
        Assert.Equal(world.Tick, world.Snapshot.Tick);
        double boundary = profile.Parts.Find(static part => part.Name == "runtime boundary").Ms;
        double publish = profile.Parts.Find(static part => part.Name == "snapshot publication").Ms;
        double weather = profile.Ms(TickProfile.Inputs, 0) + profile.Parts.Find(static part => part.Name == "weather boundary").Ms;
        output.WriteLine(FormattableString.Invariant(
            $"{speed}x {elapsed:F3} ms {elapsed / SampleTicks:F4} ms/tick boundary={boundary:F3} publish={publish:F3} weather={weather:F3} bytes={bytes} Gen0={gen0} Gen1={gen1}"));
    }

    /// <summary>
    /// Advances a deterministic wall clock by one frame after its ticks have run.
    /// </summary>
    static void Run(WorldRuntime runtime, ReadyRegions regions, int speed, int ticks)
    {
        for (int frame = 0; frame < ticks / speed; frame++)
        {
            regions.Now += WorldRuntime.TickSeconds;
            for (int tick = 0; tick < speed; tick++)
                runtime.Step(publish: tick >= speed - 2, views: tick == speed - 1);
        }
    }

    /// <summary>
    /// Adds 500 living characters with 16 items and four jobs each, and 120 sites with machines.
    /// </summary>
    static void Populate(SimWorld world)
    {
        var random = new Random(419);
        for (int i = 0; i < 500; i++)
        {
            bool player = i < 5;
            var cold = new CharacterCold { IsPlayer = player, Inventory = new(), Faction = player ? 1 : 2 };
            Stock(cold.Inventory);
            for (int job = 0; job < 4; job++)
                cold.Jobs.Add(new PermaJob(TaskType.OperateMachinery, "machine-" + job));
            var pos = new Vector3(1000 + random.Next(10000), 300, 2000 + random.Next(10000));
            var id = world.Characters.Spawn(new CharacterHot { Position = pos }, cold, world.Tick);
            if (i == 0) world.Player.Selection.Add(id);
        }

        world.Player.AllSelectedGrids = true;
        var data = new MachineData { Id = "machine", Name = "Machine", Output = new("ore", 20) };
        var town = world.Buildings.AddTown(new Vector3(1000, 300, 2000), 1);
        for (int i = 0; i < 120; i++)
        {
            string id = "machine-" + i;
            var pos = new Vector3(1000 + i * 20, 300, 2000);
            world.Buildings.Add(new BuildSite { Id = id, Record = data.Id, Position = pos, Owner = 1, Town = town.Number, Complete = true, Materials = [] });
            var storage = new Inventory();
            Stock(storage);
            world.Machines.Add(new Machine { Site = id, Position = pos, Data = data, Storage = storage, Output = new(data.Output!.Value) });
        }
    }

    /// <summary>
    /// Adds a varied stack to each inventory cell.
    /// </summary>
    static void Stock(Inventory inventory)
    {
        for (int i = 0; i < 16; i++)
            inventory.Items.Add(new ItemInstance { Record = "ore", Quantity = i + 1, StackLimit = 20, X = i % 4, Y = i / 4 });
    }

    /// <summary>
    /// Keeps zone I/O out of the sample while retaining the navigation priority path.
    /// </summary>
    sealed class ReadyRegions(NavSystem navigation) : IRegionNavigation
    {
        /// <summary>
        /// Simulated wall-clock time, driven by the benchmark's frame cadence.
        /// </summary>
        public double Now { get; set; }

        /// <summary>
        /// Zones requested by the retention service.
        /// </summary>
        public HashSet<ZoneCoordinate> Loaded { get; } = [];

        /// <inheritdoc/>
        public IReadOnlyCollection<ZoneCoordinate> Tracked => Loaded;

        /// <inheritdoc/>
        public IEnumerable<ZoneCoordinate> RouteHints => [];

        /// <inheritdoc/>
        public void Prioritize(SimWorld world) => navigation.Favour(world);

        /// <inheritdoc/>
        public bool Ready(ZoneCoordinate zone) => Loaded.Contains(zone);

        /// <inheritdoc/>
        public void Request(ZoneCoordinate zone) => Loaded.Add(zone);

        /// <inheritdoc/>
        public void Unload(ZoneCoordinate zone) => Loaded.Remove(zone);
    }
}
