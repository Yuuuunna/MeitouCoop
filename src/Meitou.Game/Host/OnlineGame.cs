using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Game.Rendering.Display;
using Meitou.Networking;
using Meitou.Simulation;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Population;

namespace Meitou.Game.Host;

/// <summary>
/// Online admission and presentation lifecycle; remote play never creates a local world.
/// </summary>
sealed class OnlineGame(GameHost host) : IDisposable
{
    /// <summary>
    /// The level placements used for picking, including scenes loaded without the object renderer.
    /// </summary>
    WorldLevelData _levels = null!;

    /// <summary>
    /// Client-owned mesh and placement data, never a local production system.
    /// </summary>
    FoliageResourceNodes? _rocks;

    /// <summary>
    /// Level town ownership last applied to the scene.
    /// </summary>
    IReadOnlyList<FoliageTownOwnership>? _ownedTowns;

    /// <summary>
    /// The same outposts drive visible foliage and pickable resource meshes.
    /// </summary>
    IReadOnlyList<FoliageTown>? _outposts;

    /// <summary>
    /// A connection-loss notice was already shown.
    /// </summary>
    bool _disconnectShown;

    /// <summary>
    /// Ends the loading cover and reports a lost connection once.
    /// </summary>
    internal void ReportOnlineDisconnection()
    {
        if (_disconnectShown || host.Session is not RemotePlayerSession remote || remote.Connection.State.Disconnection is null) return;
        _disconnectShown = true;
        host.Transitions.Warming = false;
        host.Transitions.SkyArrival = null;
        host.Transitions.PresentationHour = null;
        if (host.Gpu?.Characters is { } characters) characters.LoadingFocus = null;
        host.Loader.Screen?.Finish();
        host.Player.Notice("Connection lost. Return to the main menu and reconnect. See log.txt for details.", true);
    }

    /// <summary>
    /// Loads compatible presentation content and a remote session without a local world.
    /// </summary>
    internal void BootOnline(VulkanDisplay display, bool interactive, RemoteGameSession connection)
    {
        host.BootHost.CreateRenderer(display, interactive);
        var db = host.Scene.Database ?? throw new InvalidDataException("Online presentation requires compatible game content.");
        host.PopData = LoadPresentationData(new WorldBootOptions(host.Install, db, host.Gpu.Terrain.HeightAt, host.Assets));
        host.AnimationLibrary = AnimationLibrary.FromDatabase(db);
        var constants = GameConstants.FromDatabase(db);
        var clock = GameBoot.GameClockFor(constants, host.WorldOptions.Hour, host.WorldOptions.Day ?? 0);
        var remote = new RemotePlayerSession(connection, host.Gpu.Terrain.HeightAt, clock: clock, tickRate: host.Config.TickRate);
        host.Session = remote;
        host.Modding.StartMods(db, host.PopData);
        host.Modding.StartDeferredWarmup();
        remote.SyncBootView();
        if (!host.Session.HasWorldView) throw new IOException("The server withdrew the world while scene content loaded. Reconnect to prepare entry again.");
        UpdateFoliageOwnership(host.Session.CurrentSnapshot);
        host.BootHost.BootPlayer(display.Context, interactive);
    }

    /// <summary>
    /// Loads static tooltip, picking and build preview data without creating a World, navigation owner or simulation systems.
    /// </summary>
    PopulationData LoadPresentationData(WorldBootOptions options)
    {
        var db = options.Database;
        _levels = host.Scene.Objects?.Levels ?? WorldBoot.LoadLevels(options.Install, db);
        var layouts = host.Scene.Objects?.Layouts ?? WorldBoot.LevelLayouts(db, _levels);
        _levels.ConfigurePreparedLayouts(layouts);
        var buildings = TownBuildings.Build(db, _levels, layouts, (x, z) => options.HeightAt((float)x, (float)z));
        var data = PopulationData.Create(db, _levels.Towns(), new GeneratedAppearances(db, options.Install.Root),
            biomes: WorldBoot.Biomes(options), buildings: buildings);
        _rocks = WorldBoot.ResourceNodes(options, _levels);
        data.ResourceNodes = _rocks;
        return data;
    }

    /// <summary>
    /// Mirrors the server's placement inputs without a local navmesh. Unchanged snapshots keep the rendered and pickable zone caches.
    /// </summary>
    internal void UpdateFoliageOwnership(WorldSnapshot snapshot)
    {
        if (Changed(ref _ownedTowns, snapshot.FoliageOwnedTowns))
            _levels.SetFoliageOwnership(snapshot.FoliageOwnedTowns.Select(t => (t.X, t.Z)));

        var towns = snapshot.FoliageOutposts;
        if (!Changed(ref _outposts, towns)) return;

        _rocks!.SetPlayerTowns(towns);
        host.ActiveFoliage?.SetPlayerTowns(new PlayerFoliageTowns(towns, host.PopData!.LevelFoliageRange));
    }

    /// <summary>
    /// Check each replicated list once, even if a new publication repeats the same placements.
    /// </summary>
    static bool Changed<T>(ref IReadOnlyList<T>? previous, IReadOnlyList<T> current)
    {
        if (ReferenceEquals(previous, current)) return false;

        var before = previous;
        previous = current;
        return before is null || !before.SequenceEqual(current);
    }

    /// <summary>
    /// Releases the remote scene's resource world on disconnect or failed admission.
    /// </summary>
    public void Dispose() => _rocks?.Dispose();
}
