using System.Numerics;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Movement.Formations;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;
using Meitou.Tests.Bodies;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Engine;

/// <summary>
/// Regression and bandwidth verification tests for the upstream <c>dd5cf1cdb</c> synchronization.
/// </summary>
public sealed class UpstreamDd5cf1cdSyncTests(ITestOutputHelper output)
{
    sealed class ManualClock : TimeProvider
    {
        long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    [Fact]
    public void GameplayRulesCaptureAndEngineBuildReflectUpstreamDd5cf1cd()
    {
        Assert.Equal("meitou-upstream-d6c910840-authority-1", ServerCompatibility.EngineBuild);

        using var world = new SimWorld(new WorldSettings { PublishSnapshots = false }, new OpenGroundWalkability((_, _) => 0), []);
        world.FormationDrag = true;
        world.SquadFormations = true;
        world.AnimalStayCloseFix = false;
        world.TalkOverStarterFix = false;
        world.HungerFloorFix = false;

        var captured = GameplayRules.Capture(world);
        Assert.True(captured.FormationDrag);
        Assert.True(captured.SquadFormations);
        Assert.False(captured.AnimalStayCloseFix);
        Assert.False(captured.TalkOverStarterFix);
        Assert.False(captured.HungerFloorFix);
    }

    [Fact]
    public void FormationMoveOrderSquadShapeAndRobotTreatRoundTripOverWire()
    {
        var worldId = Guid.NewGuid();
        var c0 = new CharacterId(0, 1);
        var c1 = new CharacterId(1, 2);
        var expectedActors = new ExpectedCommandAuthority(
            [new(new EntityId(100), 7, 1), new(new EntityId(101), 7, 1)],
            -1,
            0);

        var move = new MoveOrder([c0, c1], new Vector3(120, 15, -40))
        {
            Tick = 0,
            Queued = true,
            Points = new Dictionary<CharacterId, Vector3>
            {
                [c0] = new(118, 15, -42),
                [c1] = new(122, 15, -38),
            },
            Facings = new Dictionary<CharacterId, float>
            {
                [c0] = 0.5f,
                [c1] = -0.25f,
            },
        };

        var decodedMove = Assert.IsType<MoveOrder>(CommandProtocol.Decode(CommandProtocol.Encode(worldId, 1, move, expectedActors)).Command);
        Assert.True(decodedMove.Queued);
        Assert.Equal(new Vector3(118, 15, -42), decodedMove.Points![c0]);
        Assert.Equal(new Vector3(122, 15, -38), decodedMove.Points[c1]);
        Assert.Equal(0.5f, decodedMove.Facings![c0]);
        Assert.Equal(-0.25f, decodedMove.Facings[c1]);

        // Points referencing an unlisted character must be rejected at wire validation.
        var unlistedMove = move with
        {
            Points = new Dictionary<CharacterId, Vector3> { [new CharacterId(9, 1)] = Vector3.Zero },
        };
        Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(worldId, 2, unlistedMove, expectedActors));

        // TreatOrder preserves Robot = true for robotics repair orders.
        var repair = new TreatOrder([c0], c1) { Tick = 0, Robot = true };
        var expectedSingle = new ExpectedCommandAuthority([new(new EntityId(100), 7, 1)], -1, 0);
        var decodedRepair = Assert.IsType<TreatOrder>(CommandProtocol.Decode(CommandProtocol.Encode(worldId, 3, repair, expectedSingle)).Command);
        Assert.True(decodedRepair.Robot);
        Assert.Equal(c1, decodedRepair.Patient);

        // SquadShapeCommand wire round-trip and ClientCommandBinding faction lookup.
        var database = WorldViewCodecTests.Database();
        var view = WorldViewCodecTests.View(database);
        var factionView = new PlayerFactionView(
            12,
            "Nomads",
            FactionPermission.ManageSquads,
            5,
            1000,
            ResearchSnapshot.Empty,
            [new SquadView(42, "Alpha", [c0, c1]) { Shape = FormationShape.Wedge, LeaderAhead = true }]);
        view = view with { Factions = [.. view.Factions, factionView] };

        var shapeIntent = new SquadShapeCommand(42, Shape: FormationShape.Wedge, LeaderAhead: true, Gap: 18.5f) { Tick = 0 };
        var bound = ClientCommandBinding.Bind(view, shapeIntent, [], activeFaction: 12);
        Assert.Equal(12, bound.Expected.Faction);
        Assert.Equal(5UL, bound.Expected.MembershipRevision);

        var decodedShape = Assert.IsType<SquadShapeCommand>(
            CommandProtocol.Decode(CommandProtocol.Encode(worldId, 4, bound.Command, bound.Expected)).Command);
        Assert.Equal(42, decodedShape.Squad);
        Assert.Equal(FormationShape.Wedge, decodedShape.Shape);
        Assert.True(decodedShape.LeaderAhead);
        Assert.Equal(18.5f, decodedShape.Gap);
    }

    [Fact]
    public async Task SquadShapePermissionsAllowControlledDragGapWithoutManageSquads()
    {
        using var world = new SimWorld(
            new WorldSettings { PublishSnapshots = false },
            new OpenGroundWalkability((_, _) => 0),
            [new PlayerSystem()]);
        var manager = world.Players.Register(new(10));
        var member = world.Players.Register(new(11));
        world.Players.SetMembership(manager.Id, 7, FactionPermission.ManageSquads);
        world.Players.SetMembership(member.Id, 7, FactionPermission.None);

        var squad = SquadManagement.NewSquad(world, WorldViewCodecTests.Database(), Vector3.Zero, "Nomads", faction: 7);
        var a = world.Characters.Spawn(new CharacterHot(), new CharacterCold { Faction = 7, IsPlayer = true, SquadId = squad.Id }, 0);
        var b = world.Characters.Spawn(new CharacterHot(), new CharacterCold { Faction = 7, IsPlayer = true, SquadId = squad.Id }, 0);
        squad.Members.Add(a);
        squad.Members.Add(b);

        var m = world.Characters.Spawn(new CharacterHot(), new CharacterCold { Faction = 7, IsPlayer = true, SquadId = squad.Id }, 0);
        squad.Members.Add(m);
        world.Players.AssignInitial(manager.Id, m);
        world.Players.AssignInitial(member.Id, a);
        world.Players.AssignInitial(member.Id, b);

        var managerConn = world.Authority.Open(manager.Id);
        Assert.True(world.Authority.BeginSynchronization(managerConn));
        Assert.True(world.Authority.Activate(managerConn));
        // Manager also needs at least one active role to submit authority commands; test via CommandQueue.Enqueue + AuthorityGateway for member!
        var memberConn = world.Authority.Open(member.Id);
        Assert.True(world.Authority.BeginSynchronization(memberConn));
        Assert.True(world.Authority.Activate(memberConn));

        // Member has >= 2 controlled members in squad, no ManageSquads: Shape/LeaderAhead is rejected, Gap is accepted!
        var illegalShape = world.Authority.Submit(
            memberConn,
            1,
            new SquadShapeCommand(squad.Id, Shape: FormationShape.Box, LeaderAhead: true) { Tick = 0, Faction = 7 },
            new([], 7, member.MembershipRevision(7)));
        world.Authority.ProcessPending();
        Assert.Equal(AuthorityStatus.Evaluated, (await illegalShape).Status);
        Assert.Equal(FormationShape.Line, squad.Shape);
        Assert.False(squad.LeaderAhead);

        var dragGap = world.Authority.Submit(
            memberConn,
            2,
            new SquadShapeCommand(squad.Id, Gap: 22f) { Tick = 0, Faction = 7 },
            new([], 7, member.MembershipRevision(7)));
        world.Authority.ProcessPending();
        Assert.Equal(AuthorityStatus.Evaluated, (await dragGap).Status);
        Assert.Equal(22f, squad.FormationGap);

        // Manager with ManageSquads can set Shape and LeaderAhead.
        world.Commands.Enqueue(manager.Id, new SquadShapeCommand(squad.Id, Shape: FormationShape.Column, LeaderAhead: true) { Tick = 0, Faction = 7 });
        world.RunTick();
        Assert.Equal(FormationShape.Column, squad.Shape);
        Assert.True(squad.LeaderAhead);
    }

    [Fact]
    public void TerrainPatchesSquadFormationsAndBladeVisualsReplicateWithinBandwidthBudget()
    {
        var database = WorldViewCodecTests.Database();
        var codec = new WorldViewCodec(database);
        var source = WorldViewCodecTests.View(database);
        var character = source.Snapshot.Characters[0] with { Animations = [] };

        // 1. Build a realistic 257x257 levelled outpost pad (132,098 raw bytes) + partial road mask patch (65x65).
        int padSide = 257;
        ushort[] padSamples = new ushort[padSide * padSide];
        for (int r = 0; r < padSide; r++)
            for (int c = 0; c < padSide; c++)
                padSamples[r * padSide + c] = (ushort)(18400 + r / 4 + c / 8);
        var padPatch = new TerrainPatch("modA/outpost-pad", 1000, 1200, padSide, padSide, padSamples);

        int roadSide = 65;
        ushort[] roadSamples = new ushort[roadSide * roadSide];
        bool[] roadOwned = new bool[roadSide * roadSide];
        for (int r = 0; r < roadSide; r++)
        {
            for (int c = 0; c < roadSide; c++)
            {
                int idx = r * roadSide + c;
                roadSamples[idx] = (ushort)(18600 + r * 2);
                roadOwned[idx] = Math.Abs(c - roadSide / 2) <= 6;
            }
        }
        var roadPatch = new TerrainPatch("modB/cut-road", 1020, 1220, roadSide, roadSide, roadSamples, roadOwned);
        var patches0 = TerrainPatches.Of([padPatch, roadPatch]);

        // 2. EffectAnchor.Weapon(...).OnBlade(2) + SquadView.Shape & LeaderAhead.
        var bladeAnchor = EffectAnchor.Weapon(character.Id).OnBlade(2).Lit();
        var bladeEffect = new ModEffectView(10, "dual.mod", "spark", "spark_sys", bladeAnchor, null, 1.0, 5.0, Kept: true);
        var defaultSquad = new SquadView(1, "DefaultLine", [character.Id]);
        var shapedSquad = new SquadView(2, "Spearhead", [character.Id]) { Shape = FormationShape.Wedge, LeaderAhead = true };

        var defaultOnlyView = source with { Snapshot = source.Snapshot with { PlayerSquads = [defaultSquad], IndependentSquads = [] }, Factions = source.Factions.Select(f => f with { Squads = [defaultSquad], IndependentSquads = [] }).ToArray() };
        string defaultJson = System.Text.Encoding.UTF8.GetString(codec.Encode(defaultOnlyView));
        Assert.DoesNotContain("\"LeaderAhead\"", defaultJson, StringComparison.Ordinal);

        var clock = new ManualClock();
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22, clock);

        source = source with
        {
            AuthorityRules = (source.AuthorityRules ?? new GameplayRules()) with { FormationDrag = true, SquadFormations = true },
            Snapshot = source.Snapshot with
            {
                Characters = [character],
                PlayerSquads = [defaultSquad, shapedSquad],
                ModVisuals = new ModVisualSnapshot([bladeEffect], []),
                TerrainPatches = patches0,
            },
        };

        var baseline = publisher.Capture(source);
        long terrainBaselineBytes = baseline.ComponentBytes[(ushort)1078];
        int rawTerrainBytes = padSide * padSide * 2 + roadSide * roadSide * 2;
        output.WriteLine($"[BANDWIDTH] TerrainPatches baseline: raw={rawTerrainBytes} B ({rawTerrainBytes / 1024.0:F1} KiB) -> wire={terrainBaselineBytes} B ({terrainBaselineBytes / 1024.0:F2} KiB)");
        Assert.True(terrainBaselineBytes < 4096, $"Expected planar-delta Brotli compression < 4 KiB, got {terrainBaselineBytes} B.");

        // Unchanged steady-state capture must emit 0 bytes for TerrainPatches (1078).
        var steady = publisher.Capture(source with { Publication = 2 });
        Assert.DoesNotContain((ushort)1078, steady.ComponentBytes.Keys);

        var replica = new GameStateReplica(codec, 11, 22);
        foreach (var frame in baseline.Frames) replica.Apply(frame);

        var view = replica.View!;
        Assert.True(view.AuthorityRules!.FormationDrag);
        Assert.True(view.AuthorityRules.SquadFormations);
        Assert.Equal(2, view.Snapshot.PlayerSquads.Count);
        Assert.Equal(FormationShape.Wedge, view.Snapshot.PlayerSquads[1].Shape);
        Assert.True(view.Snapshot.PlayerSquads[1].LeaderAhead);
        Assert.Equal(2, Assert.Single(view.Snapshot.ModVisuals.Effects).Anchor.Blade);

        // Verify bit-exact TerrainPatches & exact patch override ordering (roadPatch overrides padPatch where roadOwned == true).
        Assert.Equal(patches0.Hash, view.Snapshot.TerrainPatches.Hash);
        Assert.True(view.Snapshot.TerrainPatches.TryGet(1020 + roadSide / 2, 1225, out ushort roadHeight));
        Assert.Equal((ushort)(18600 + 5 * 2), roadHeight);
        Assert.True(view.Snapshot.TerrainPatches.TryGet(1020, 1225, out ushort unownedFallsBackToPad));
        Assert.Equal(padSamples[25 * padSide + 20], unownedFallsBackToPad);

        // 3. Stress 30 Hz rapid sculpting of a large uncompressible white-noise patch (>16 KiB compressed):
        // verify 2 Hz monotonic coalescing keeps average per-player bandwidth well below 500 KiB/s and delivers final state!
        int noisySide = 160; // 25,600 samples = 51,200 B raw (~45 KiB compressed white noise > 16 KiB threshold)
        var rng = new Random(12345);
        long totalSculptBytesInOneSecond = 0;
        TerrainPatch lastNoisyPatch = null!;
        for (int step = 0; step < 30; step++)
        {
            ushort[] noisy = new ushort[noisySide * noisySide];
            for (int i = 0; i < noisy.Length; i++) noisy[i] = (ushort)rng.Next(0, 65536);
            lastNoisyPatch = new TerrainPatch("modC/sculpt-brush", 500, 500, noisySide, noisySide, noisy);
            var stepView = source with
            {
                Publication = (ulong)(10 + step),
                Snapshot = source.Snapshot with { TerrainPatches = TerrainPatches.Of([padPatch, roadPatch, lastNoisyPatch]) },
            };
            var pub = publisher.Capture(stepView);
            foreach (var frame in pub.Frames) replica.Apply(frame);
            if (pub.ComponentBytes.TryGetValue((ushort)1078, out long b))
                totalSculptBytesInOneSecond += b;
            clock.Advance(TimeSpan.FromMilliseconds(33));
        }

        // Flush final coalesced update once 500 ms window elapses.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var finalPub = publisher.Capture(source with
        {
            Publication = 50,
            Snapshot = source.Snapshot with { TerrainPatches = TerrainPatches.Of([padPatch, roadPatch, lastNoisyPatch]) },
        });
        foreach (var frame in finalPub.Frames) replica.Apply(frame);

        double sculptKiBPerSec = totalSculptBytesInOneSecond / 1024.0;
        output.WriteLine($"[BANDWIDTH] 30 Hz worst-case noisy terrain brush: {sculptKiBPerSec:F2} KiB/s (budget <= 500 KiB/s)");
        Assert.True(sculptKiBPerSec < 200.0, $"Expected 2 Hz coalesced bandwidth << 500 KiB/s, got {sculptKiBPerSec:F2} KiB/s.");
        Assert.Equal(lastNoisyPatch.Hash, replica.View!.Snapshot.TerrainPatches.Find("modC/sculpt-brush")!.Hash);
    }
}
