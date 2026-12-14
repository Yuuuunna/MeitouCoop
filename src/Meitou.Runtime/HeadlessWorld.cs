using Meitou.Data.Gameplay.Dialogue;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using System.Numerics;
using Meitou.Modding;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Data.Particles;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Saving;
using Meitou.Networking;

namespace Meitou.Runtime;

/// <summary>
/// Real-content CPU host. Calls that touch Runtime/World are serialized by the server's world loop.
/// </summary>
public sealed class HeadlessWorld : IDisposable
{
    bool _disposed;
    readonly GameInstall _install;
    StandardSystemOptions _systemOptions;
    GameplayRules? _gameplay;
    HeadlessWorld(TerrainSource terrain, WorldContent content, WorldRuntime runtime, StandardSystemOptions systemOptions, ModHost? mods,
        GameInstall install, GameplayRules? gameplay)
    {
        Terrain = terrain;
        Content = content;
        Runtime = runtime;
        this._systemOptions = systemOptions;
        Mods = mods;
        this._install = install;
        this._gameplay = gameplay;
    }

    public ModHost? Mods { get; }
    public TerrainSource Terrain { get; }
    public WorldContent Content { get; }
    public SimulationWeather Weather => World.Systems.OfType<SimulationWeather>().Single();
    public WorldRuntime Runtime { get; }
    public World World => Runtime.World;
    public PopulationData Population => World.Systems.OfType<PopulationSystem>().SingleOrDefault()?.Data ?? Content.Population;

    /// <summary>
    /// The host supplies its release identity, authoritative settings and complete gameplay asset dependency list.
    /// </summary>
    public CompatibilityHello CreateCompatibilityHello(string engineBuild, IReadOnlyDictionary<string, string> rules, IEnumerable<ContentFile> gameplayAssets)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var effective = rules.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (_gameplay is not null)
        {
            foreach (string key in effective.Keys.Where(k => k.StartsWith("gameplay/", StringComparison.Ordinal)).ToArray())
                effective.Remove(key);
            foreach (var setting in System.Text.Json.JsonSerializer.SerializeToElement(GameplayRules.Capture(World)).EnumerateObject())
                effective.Add("gameplay/" + setting.Name, setting.Value.GetRawText());
        }

        return ServerCompatibility.CreateBaseContentHello(_install, engineBuild, effective, gameplayAssets);
    }

    public WorldCheckpointCoordinator CreateCheckpointCoordinator(CheckpointStore store, LoadedSave? loaded = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new WorldCheckpointCoordinator(Runtime, Population, store, new SaveCaptureOptions { DataFiles = Population.Db.Files, Levels = Content.Levels, Placements = Content.Levels?.Towns().ToArray(), Seed = World.Seed, }, loaded, Mods);
    }

    /// <summary>
    /// Serialized startup/maintenance restore; connection and policy services must bind to the returned coordinator/new world.
    /// </summary>
    public CheckpointRestoreResult RestoreCheckpoint(WorldCheckpointCoordinator coordinator, StoredCheckpoint checkpoint, bool deferPlayerRoles = true)
    {
        coordinator.VerifyOwner(Runtime);
        var previous = World;
        var candidate = Content.CreatePopulationData().WithBodyOptions(Population.BodyOptions with { });
        var candidateWeather = Weather.CreateSibling();
        var result = coordinator.Restore(checkpoint, candidate, data => WithModFeeds(Content.BuildSystems(_systemOptions with { Environment = candidateWeather }, data, Mods).Systems, Mods), new SaveCaptureOptions { DataFiles = candidate.Db.Files, Levels = Content.Levels, Placements = Content.Levels?.Towns().ToArray() }, candidate.Appearances, deferPlayerRoles, world =>
        {
            world.Terrain.Ground = Terrain.HeightAt;
            if (_gameplay is not null) ApplyWorldRules(world, _gameplay);
        });
        if (!ReferenceEquals(previous, World))
        {
            previous.Terrain.PublishTo(null);
        previous.Maps.PublishTo(null);
            World.Terrain.PublishTo(Terrain.Layer);
        World.Maps.PublishTo(Terrain.Layer);
        }
        return result;
    }

    /// <summary>
    /// Opens the dedicated simulation. The server's trust set may contain <c>*</c> to allow every enabled code mod.
    /// </summary>
    public static HeadlessWorld Open(GameInstall install, WorldSettings? settings = null, StandardSystemOptions? options = null,
        IReadOnlySet<string>? trustedCodeMods = null, IReadOnlyDictionary<string, Dictionary<string, string>>? modSettings = null,
        GameplayRules? gameplay = null, bool notifyReady = true)
    {
        HeightmapRepair.Configure(install, gameplay?.GroundRepair ?? true);
        var allowed = trustedCodeMods?.Contains("*") == true
            ? ModList.ReadEnabled(install).ToHashSet(StringComparer.Ordinal)
            : trustedCodeMods ?? new HashSet<string>(StringComparer.Ordinal);
        var dataPhase = new ModDataPhase(install, allowed, ModHost.RunningVersion());
        var db = dataPhase.LoadData();
        var levels = WorldLevelData.Load(install, includeInteriors: true);
        var terrain = TerrainSource.Open(install);
        WorldContent? content = null;
        WorldRuntime? runtime = null;
        try
        {
            var assets = new GameAssets(install);
            var particles = new Lazy<Meitou.Data.Particles.ParticleLibrary>(() => Meitou.Data.Particles.ParticleLibrary.Load(assets.Configured, assets.Materials));
            string? ResolveEffect(string id)
            {
                string system = db.Find(id) is { Type: Meitou.Data.Fcs.FcsRecordType.Effect } record
                    ? Meitou.Data.Particles.EffectRecord.From(record).ParticleSystem : id;
                return particles.Value.FindSystem(system) is not null ? system : null;
            }

            content = WorldContent.Load(install, db, assets, terrain.HeightAt, levels,
                gameplay is null ? null : new Meitou.Simulation.Bodies.BodyOptions
                {
                    Dismemberment = gameplay.Dismemberment,
                    Decapitation = gameplay.Decapitation,
                    AdvancedRagdolls = gameplay.AdvancedRagdolls,
                    GlobalDamageMultiplier = gameplay.GlobalDamageMultiplier,
                    HungerTime = gameplay.HungerTime,
                    ChanceOfDeath = gameplay.ChanceOfDeath,
                    SquadXp = gameplay.SquadXp,
                    SquadSkillXp = [.. gameplay.SquadSkillXp],
                    OthersXp = gameplay.OthersXp,
                    MaxFactionSize = gameplay.MaxFactionSize,
                    MaxSquadSize = gameplay.MaxSquadSize,
                    MaxSquads = gameplay.MaxSquads,
                }, terrainLayer: terrain.Layer);
            // Dedicated worlds never have a loading screen covering all connected players.
            if (content.Navigation is { } navigation) navigation.Covered = false;
            var (enabled, disabled) = dataPhase.CodeMods();
            BuiltInMods.SkipCovered(enabled, disabled);
            var modOptions = new ModHostOptions(enabled, allowed, db, content.Population, () => runtime?.World,
                id => modSettings?.GetValueOrDefault(id), GameVersion: ModHost.RunningVersion(), Disabled: disabled, StrictSystems: true, SharedVisuals: true, ResolveEffect: ResolveEffect);
            var mods = dataPhase.Mods;
            if (mods is null) mods = ModHost.Load(modOptions);
            else mods.Start(modOptions);
            if (mods.Refused.Keys.Any(allowed.Contains))
                throw new InvalidDataException("A trusted authoritative code mod failed to initialize.");
            mods.ConfigureTerrain(install, terrain.Layer);
            var weather = SimulationWeather.Load(install, db, terrain.HeightAt);
            var ruleOptions = gameplay is null ? options : ConfigureGameplay(options, gameplay, content);
            var configured = (ruleOptions ?? new StandardSystemOptions())with
            {
                Environment = weather,
                Extensions = MergeExtensions(ruleOptions?.Extensions, mods.Simulation),
                Construction = ruleOptions?.Construction ?? new Meitou.Simulation.Construction.ConstructionSettings
                {
                    EdgeGap = content.SiteEdgeGap
                },
                Production = ruleOptions?.Production ?? new Meitou.Simulation.Production.ProductionSettings
                {
                    EdgeGap = content.SiteEdgeGap
                },
            };
            var systems = content.BuildSystems(configured, mods: mods);
            var constants = content.Population.Bodies.Constants;
            var worldSettings = settings ?? new WorldSettings
            {
                Threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8),
                Sunrise = constants.Sunrise,
                Sunset = constants.Sunset,
            };
            runtime = new WorldRuntime(worldSettings, content.Walkability, WithModFeeds(systems.Systems, mods));
            runtime.World.Terrain.Ground = terrain.HeightAt;
            runtime.World.Terrain.PublishTo(terrain.Layer);
                    runtime.World.Maps.PublishTo(terrain.Layer);
            if (gameplay is not null)
                ApplyWorldRules(runtime.World, gameplay);
            if (notifyReady) mods.TellReady(runtime.World, new WorldStart(WorldStartKind.NewGame));
            return new HeadlessWorld(terrain, content, runtime, configured, mods, install, gameplay);
        }
        catch
        {
            try
            {
                runtime?.Dispose();
            }
            finally
            {
                try
                {
                    content?.Dispose();
                }
                finally
                {
                    terrain.Dispose();
                }
            }

            throw;
        }
    }

    static StandardSystemOptions ConfigureGameplay(StandardSystemOptions? options, GameplayRules rules, WorldContent content) => ConfigureGameplay(options, rules, content.SiteEdgeGap);
    internal static StandardSystemOptions ConfigureGameplay(StandardSystemOptions? options, GameplayRules rules, Func<Meitou.Simulation.Construction.BuildSite, System.Numerics.Vector2, float?>? siteEdgeGap = null) => (options ?? new StandardSystemOptions())with
    {
        Combat = new Meitou.Simulation.Combat.CombatOptions
        {
            SelfApproach = false,
            TickMedical = false,
            AttackSlots = rules.AttackSlots,
            StuckLimit = rules.HarpoonLimit,
            LateDefences = rules.LateDefences,
            GunnerFacesBarrel = rules.GunnerFacesBarrel,
            PunchReachFix = rules.PunchReachFix,
            ArmOutKickFix = rules.ArmOutKickFix,
            AnimalMovesFix = rules.AnimalMovesFix,
            TurretAssault = rules.TurretAssault,
            IndoorTargetsNeedSight = rules.IndoorTargetsNeedSight,
        },
        Population = new PopulationSettings
        {
            SquadSizeMultiplier = rules.SquadSize,
            PopulationMultiplier = rules.Population,
            RaidSizeMult = rules.RaidSize,
            RaidFrequencyMult = rules.RaidFrequency,
            NestsMultiplier = rules.NestsMultiplier,
            FastZoneHopping = rules.FastZoneHopping,
            KeepRoamers = rules.KeepRoamers,
            OffscreenFights = rules.OffscreenFights,
            OffscreenHealing = rules.OffscreenHealing,
            CampaignAncestorsOnce = rules.CampaignAncestorsOnce,
            KeepWild = rules.KeepWild,
            KeepDowned = rules.KeepDowned,
            ResidentSchedule = rules.ResidentSchedule,
            OffscreenOverrides = rules.OffscreenOverrides,
            KeepCampaignClocks = rules.KeepCampaignClocks,
        },
        Ai = new Meitou.Simulation.Ai.AiSettings
        {
            TownAttacks = rules.TownAttacks
        },
        Dialogue = options?.Dialogue ?? new Meitou.Simulation.Dialogue.DialogueSettings
        {
            AmbientEvents = true
        },
        Construction = new Meitou.Simulation.Construction.ConstructionSettings
        {
            BuildingSpeed = rules.BuildingSpeed,
            EdgeGap = siteEdgeGap
        },
        Production = new Meitou.Simulation.Production.ProductionSettings
        {
            ProductionOption = rules.ProductionSpeed,
            ResearchOption = rules.ResearchSpeed,
            UnloadedProduction = rules.UnloadedProduction,
            EdgeGap = siteEdgeGap,
        },
        Captives = new Meitou.Simulation.Kidnap.CaptiveSettings { SpareOwnFaction = rules.CagesSpareOwn },
        Arrest = new Meitou.Simulation.Crime.ArrestSettings { LiftFix = rules.ArrestLiftFix, LostFix = rules.ArrestLostFix },
        AnimalsPickUp = rules.AnimalsPickUp,
    };
    /// <summary>
    /// Applies a committed update on the world owner. Terrain and navigation retain their startup map until the next restart.
    /// </summary>
    internal void UpdateGameplay(GameplayRules rules)
    {
        _gameplay = rules with { GroundRepair = World.GroundRepair };
        _systemOptions = ConfigureGameplay(_systemOptions, _gameplay, Content);
        bool fast = Runtime.Speed == World.AuthorityFastSpeed;
        bool fastest = Runtime.Speed == World.AuthorityFastestSpeed;
        ApplyWorldRules(World, _gameplay);
        if (fast) Runtime.Speed = rules.FastSpeed;
        if (fastest) Runtime.Speed = rules.FastestSpeed;
        ApplyPopulation(rules);
        ApplyCombat(rules);

        var bodies = Population.BodyOptions;
        (bodies.Dismemberment, bodies.Decapitation, bodies.AdvancedRagdolls) = (rules.Dismemberment, rules.Decapitation, rules.AdvancedRagdolls);
        (bodies.SquadXp, bodies.SquadSkillXp, bodies.OthersXp) = (rules.SquadXp, rules.SquadSkillXp, rules.OthersXp);
        (bodies.MaxFactionSize, bodies.MaxSquadSize, bodies.MaxSquads) = (rules.MaxFactionSize, rules.MaxSquadSize, rules.MaxSquads);
        World.SystemOf<Simulation.Ai.AiSystem>()!.Settings.TownAttacks = rules.TownAttacks;
        World.SystemOf<Simulation.Kidnap.CaptiveSystem>()!.Settings.SpareOwnFaction = rules.CagesSpareOwn;
        World.SystemOf<Simulation.Production.ProductionSystem>()!.UnloadedProduction = rules.UnloadedProduction;
        World.SystemOf<Simulation.Player.PlayerSystem>()!.AnimalsPickUp = rules.AnimalsPickUp;
        var arrest = World.SystemOf<Simulation.Crime.ArrestSystem>()!.Settings;
        (arrest.LiftFix, arrest.LostFix) = (rules.ArrestLiftFix, rules.ArrestLostFix);
    }

    /// <summary>
    /// Population multipliers and campaign policy are read from settings; offscreen switches are held by the running system.
    /// </summary>
    void ApplyPopulation(GameplayRules rules)
    {
        var population = World.SystemOf<PopulationSystem>()!;
        var settings = population.Settings;
        (settings.SquadSizeMultiplier, settings.PopulationMultiplier) = (rules.SquadSize, rules.Population);
        (settings.RaidSizeMult, settings.RaidFrequencyMult) = (rules.RaidSize, rules.RaidFrequency);
        settings.FastZoneHopping = rules.FastZoneHopping;
        settings.KeepCampaignClocks = rules.KeepCampaignClocks;
        population.KeepRoamers = rules.KeepRoamers;
        population.OffscreenFights = rules.OffscreenFights;
        population.OffscreenHealing = rules.OffscreenHealing;
        population.CampaignAncestorsOnce = rules.CampaignAncestorsOnce;
        population.KeepWild = rules.KeepWild;
        population.KeepDowned = rules.KeepDowned;
        population.ResidentSchedule = rules.ResidentSchedule;
        population.OffscreenOverrides = rules.OffscreenOverrides;
    }

    /// <summary>
    /// The live combat system owns its tuning after construction.
    /// </summary>
    void ApplyCombat(GameplayRules rules)
    {
        var combat = World.SystemOf<Simulation.Combat.CombatSystem>()!;
        combat.UseAttackSlots(rules.AttackSlots);
        combat.StuckLimit = rules.HarpoonLimit;
        combat.LateDefences = rules.LateDefences;
        combat.GunnerFacesBarrel = rules.GunnerFacesBarrel;
        combat.PunchReachFix = rules.PunchReachFix;
        combat.ArmOutKickFix = rules.ArmOutKickFix;
        combat.AnimalMovesFix = rules.AnimalMovesFix;
        combat.TurretAssault = rules.TurretAssault;
        combat.IndoorTargetsNeedSight = rules.IndoorTargetsNeedSight;
    }

    static void ApplyWorldRules(World world, GameplayRules rules)
    {
        world.BenchFacingFix = rules.BenchFacingFix;
        world.SeatBedFix = rules.SeatBedFix;
        world.BedNodeFix = rules.BedNodeFix;
        world.KidnapRescueFix = rules.KidnapRescueFix;
        world.FollowerDefenceFix = rules.FollowerDefenceFix;
        world.AnimalBedFix = rules.AnimalBedFix;
        world.RelaxWithLeaderFix = rules.RelaxWithLeaderFix;
        world.FreedThanksFix = rules.FreedThanksFix;
        world.FullHaulLoads = rules.FullHaulLoads;
        world.TakeIntoBackpack = rules.TakeIntoBackpack;
        world.WokenCarryFix = rules.WokenCarryFix;
        world.PickUpTheftFix = rules.PickUpTheftFix;
        world.PrisonPoseFix = rules.PrisonPoseFix;
        world.CagedAnimalFix = rules.CagedAnimalFix;
        world.GroundRepair = rules.GroundRepair;
        world.BagSearchFix = rules.BagSearchFix;
        world.MissingMaterialsFix = rules.MissingMaterialsFix;
        world.FetchAllFix = rules.FetchAllFix;
        world.KeepMaterialsFix = rules.KeepMaterialsFix;
        world.CoveredUpgradeFix = rules.CoveredUpgradeFix;
        world.FreedSlaveFix = rules.FreedSlaveFix;
        world.SleepersStayFix = rules.SleepersStayFix;
        world.ResearchOrderFix = rules.ResearchOrderFix;
        world.CounterTalk = rules.CounterTalk;
        world.AnimalsEatLimbs = rules.AnimalsEatLimbs;
        world.DropFromLoot = rules.DropFromLoot;
        world.Luckyren = rules.Luckyren;
        world.GroundItems.Limit = rules.GroundItemLimit;
        world.Sight.InteriorLampsAllDay = rules.InteriorLampsAllDay;
        world.AuthorityAutoSaveSeconds = rules.AutoSaveSeconds;
        world.AuthorityFastSpeed = rules.FastSpeed;
        world.AuthorityFastestSpeed = rules.FastestSpeed;
        world.FormationDrag = rules.FormationDrag;
        world.SquadFormations = rules.SquadFormations;
        world.AnimalStayCloseFix = rules.AnimalStayCloseFix;
        world.TalkOverStarterFix = rules.TalkOverStarterFix;
        world.HungerFloorFix = rules.HungerFloorFix;
    }

    static IEnumerable<ITickSystem> WithModFeeds(IEnumerable<ITickSystem> systems, ModHost? mods) =>
        mods is not null && (mods.WantsCombatHits || mods.WantsProjectiles) ? systems.Append(new ModHitFeedService(mods)) : systems;
    static SimulationExtensions? MergeExtensions(SimulationExtensions? configured, SimulationExtensions? mods)
    {
        if (configured is null)
            return mods;
        if (mods is null)
            return configured;
        var result = new SimulationExtensions();
        result.Systems.AddRange(configured.Systems);
        result.Systems.AddRange(mods.Systems);
        result.CombatMoves.AddRange(configured.CombatMoves);
        result.CombatMoves.AddRange(mods.CombatMoves);
        foreach (var(code, handler)in configured.DialogueConditions.Concat(mods.DialogueConditions))
            result.DialogueConditions.Add(code, handler);
        foreach (var(code, handler)in configured.DialogueEffects.Concat(mods.DialogueEffects))
            result.DialogueEffects.Add(code, handler);
        foreach (var (record, handler) in configured.ItemUses.Concat(mods.ItemUses))
            result.ItemUses.Add(record, handler);
        foreach (var (row, name) in configured.JobTypes.Concat(mods.JobTypes)) result.JobTypes.Add(row, name);
        result.JobOffers.AddRange(configured.JobOffers);
        result.JobOffers.AddRange(mods.JobOffers);
        foreach (var (row, goal) in configured.GoalTypes.Concat(mods.GoalTypes)) result.GoalTypes.Add(row, goal);
        foreach (var (row, owner) in configured.TaskOwners.Concat(mods.TaskOwners)) result.TaskOwners.Add(row, owner);
        return result;
    }

    /// <summary>
    /// Prepare navigation and the first observation's rocks together. Observation alone never activates a simulation zone.
    /// </summary>
    public Task PrepareArrivalAsync(IReadOnlyList<ZoneCoordinate> zones, IReadOnlyList<Vector3> observers, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var navigation = Task.WhenAll(zones.Select(Content.Navigation!.PrepareZone)).WaitAsync(cancellation);
        if (Content.Population.ResourceNodes is not Meitou.Data.Gameplay.Construction.FoliageResourceNodes rocks) return navigation;

        var nearby = new HashSet<ZoneCoordinate>();
        foreach (var at in observers) ZoneActivation.AddZonesInBox(at, WorldLayout.ZoneSize, 0, nearby);
        return Task.WhenAll(navigation, Task.Run(PrepareRocks, cancellation));

        void PrepareRocks()
        {
            foreach (var zone in nearby)
            {
                cancellation.ThrowIfCancellationRequested();
                if (zone.IsInsideGrid) rocks.PrepareZone(zone);
            }
        }
    }

    /// <summary>
    /// Prepare authoritative navigation before spawning or accepting movement in an arrival region.
    /// </summary>
    public async Task PrepareRegionAsync(Vector3 focus, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var centre = WorldLayout.ZoneOf(focus.X, focus.Z);
        if (!centre.IsInsideGrid)
            throw new ArgumentOutOfRangeException(nameof(focus));
        var zones = new List<ZoneCoordinate>();
        for (int z = -1; z <= 1; z++)
            for (int x = -1; x <= 1; x++)
            {
                var zone = new ZoneCoordinate(centre.X + x, centre.Y + z);
                if (zone.IsInsideGrid)
                    zones.Add(zone);
            }

        using var preparation = World.Regions.Retain(zones, simulation: false);
        Runtime.Synchronize();
        await PrepareArrivalAsync(zones, [focus], cancellationToken).ConfigureAwait(false);
        while (true)
        {
            Runtime.Synchronize();
            if (zones.All(Content.Navigation!.IsReady)) return;

            // Geometry can be built while the background closure is still preparing the publishable snapshot.
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(zones.Select(Content.Navigation!.PrepareZone)).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public int Advance(double seconds, int maxTicks = 8)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Runtime.Advance(seconds, maxTicks);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            Runtime.Dispose();
        }
        finally
        {
            try
            {
                Content.Dispose();
            }
            finally
            {
                try
                {
                    Mods?.DisposeTerrain();
                }
                finally
                {
                    Terrain.Dispose();
                }
            }
        }
    }
}
