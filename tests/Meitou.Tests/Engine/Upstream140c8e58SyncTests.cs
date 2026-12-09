using System.Numerics;
using Meitou.Data.World;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Production;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Engine;

/// <summary>
/// Authoritative network synchronization and bandwidth verification tests for upstream <c>140c8e58a</c>.
/// </summary>
public sealed class Upstream140c8e58SyncTests(ITestOutputHelper output)
{
    sealed class ManualClock : TimeProvider
    {
        long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    [Fact]
    public void GameplayRulesCaptureAllNewUpstream140c8e58Switches()
    {
        Assert.Equal("meitou-upstream-d6c910840-authority-1", ServerCompatibility.EngineBuild);

        using var world = new SimWorld(new WorldSettings { PublishSnapshots = false }, new OpenGroundWalkability((_, _) => 0), []);
        world.BedNodeFix = false;
        world.KidnapRescueFix = false;
        world.FollowerDefenceFix = false;
        world.AnimalBedFix = false;
        world.RelaxWithLeaderFix = false;
        world.FreedThanksFix = false;
        world.FullHaulLoads = false;
        world.TakeIntoBackpack = true;

        var rules = GameplayRules.Capture(world);
        Assert.False(rules.BedNodeFix);
        Assert.False(rules.KidnapRescueFix);
        Assert.False(rules.FollowerDefenceFix);
        Assert.False(rules.AnimalBedFix);
        Assert.False(rules.RelaxWithLeaderFix);
        Assert.False(rules.FreedThanksFix);
        Assert.False(rules.FullHaulLoads);
        Assert.True(rules.TakeIntoBackpack);
        Assert.True(rules.ArmOutKickFix);
    }

    [Fact]
    public void MoveBuildingMoveCraftAndShowContainersBindRevisionsAndRoundTripOverWire()
    {
        var worldId = Guid.NewGuid();
        var database = WorldViewCodecTests.Database();
        var view = WorldViewCodecTests.View(database);

        var factionView = new PlayerFactionView(
            14,
            "Builders",
            FactionPermission.All,
            9,
            5000,
            ResearchSnapshot.Empty,
            []);
        var site = new BuildingSnapshot(
            "site-42",
            "test-bench",
            new Vector3(100, 12, -50),
            Quaternion.Identity,
            0,
            null,
            14,
            100,
            100,
            [],
            true,
            false)
        {
            AuthorityFaction = 14,
            SiteRevision = 17,
            RootRevision = 3,
        };
        var machine = new MachineSnapshot("site-42", "test-bench", [], null, null, null, 0, 0, 1)
        {
            AuthorityFaction = 14,
            ControlRevision = 23,
        };
        var sectionView = new ContainerView("mod:chest-1", [new ContainerSectionView(new ContainerSection("slot-a", 4, 4), null, true)])
        {
            Revision = 31,
            Owner = 14,
        };

        view = view with
        {
            Factions = [.. view.Factions, factionView],
            Snapshot = view.Snapshot with
            {
                Buildings = [site],
                Machines = [machine],
                ContainerSections = [sectionView],
            },
        };

        // 1. MoveBuilding binds SiteRevision + RootRevision + faction authority and round-trips over wire.
        var rot = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.75f));
        var moveBuildingIntent = new MoveBuilding("site-42", new Vector3(104, 12, -48), rot, 1, "house-1", false) { Tick = 5 };
        var boundMoveBuilding = ClientCommandBinding.Bind(view, moveBuildingIntent, [], activeFaction: 14);
        Assert.Equal(14, boundMoveBuilding.Expected.Faction);
        var moveBuildingWire = CommandProtocol.Encode(worldId, 1, boundMoveBuilding.Command, boundMoveBuilding.Expected);
        var decodedMoveBuilding = Assert.IsType<MoveBuilding>(CommandProtocol.Decode(moveBuildingWire).Command);
        Assert.Equal("site-42", decodedMoveBuilding.Site);
        Assert.Equal(17UL, decodedMoveBuilding.SiteRevision);
        Assert.Equal(3UL, decodedMoveBuilding.RootRevision);
        Assert.Equal(1, decodedMoveBuilding.Floor);
        Assert.Equal("house-1", decodedMoveBuilding.Parent);

        // Non-unit quaternion is rejected on the wire.
        Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(
            worldId,
            2,
            moveBuildingIntent with { Rotation = new Quaternion(2, 0, 0, 2) },
            boundMoveBuilding.Expected));

        // 2. MoveCraft binds ControlRevision and preserves ExpectedRevision + recipe list.
        var moveCraftIntent = new MoveCraft("site-42", 1, 0, ["r1", "r2"]) { Tick = 6, ExpectedRevision = 11 };
        var boundMoveCraft = ClientCommandBinding.Bind(view, moveCraftIntent, [], activeFaction: 14);
        Assert.Equal(14, boundMoveCraft.Expected.Faction);
        var moveCraftWire = CommandProtocol.Encode(worldId, 3, boundMoveCraft.Command, boundMoveCraft.Expected);
        var decodedMoveCraft = Assert.IsType<MoveCraft>(CommandProtocol.Decode(moveCraftWire).Command);
        Assert.Equal(23UL, decodedMoveCraft.ControlRevision);
        Assert.Equal(11L, decodedMoveCraft.ExpectedRevision);
        Assert.Equal(["r1", "r2"], decodedMoveCraft.Expected);

        // 3. ShowContainers validates unique bounded ids and binds held-item revisions from ContainerSections.
        var showIntent = new ShowContainers(["mod:chest-1", "mod:chest-2"]) { Tick = 7 };
        var showWire = CommandProtocol.Encode(worldId, 4, showIntent, new ExpectedCommandAuthority([], -1, 0));
        var decodedShow = Assert.IsType<ShowContainers>(CommandProtocol.Decode(showWire).Command);
        Assert.Equal(["mod:chest-1", "mod:chest-2"], decodedShow.Sites);

        Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(
            worldId,
            5,
            new ShowContainers(["dup", "dup"]) { Tick = 5 },
            new ExpectedCommandAuthority([], -1, 0)));

        var placeHeld = new PlaceHeld(ItemOwner.AtSite("mod:chest-1"), "slot-a", 1, 2)
        {
            Tick = 8,
            HolderActor = view.Roles[0].Character,
        };
        var boundPlace = ClientCommandBinding.Bind(view, placeHeld, [], activeFaction: 14);
        var decodedPlace = Assert.IsType<PlaceHeld>(
            CommandProtocol.Decode(CommandProtocol.Encode(worldId, 6, boundPlace.Command, boundPlace.Expected)).Command);
        Assert.Equal(31UL, decodedPlace.DestinationRevision);

        output.WriteLine($"[BANDWIDTH] Command wire payload sizes: MoveBuilding={moveBuildingWire.Payload.Length} B, MoveCraft={moveCraftWire.Payload.Length} B, ShowContainers={showWire.Payload.Length} B");
    }

    [Fact]
    public void MapPatchesContainerSectionsAndMultiModItemTagsReplicateWithin500KiBpsBudget()
    {
        var clock = new ManualClock();
        var database = WorldViewCodecTests.Database();
        var codec = new WorldViewCodec(database);

        // Build smooth 4-channel splat Paint patch (32x16x4 = 2,048 B raw) + partial Owns mask,
        // Biome patch (32x16 = 512 B raw), and Area patch (64x64x3 = 12,288 B raw).
        var paintSamples = new uint[32 * 16];
        var paintMask = new bool[32 * 16];
        for (int r = 0; r < 16; r++)
        {
            for (int c = 0; c < 32; c++)
            {
                int idx = r * 32 + c;
                uint ch0 = (uint)Math.Clamp(120 + c * 2 - r, 0, 255);
                uint ch1 = (uint)Math.Clamp(80 + r * 3, 0, 255);
                uint ch2 = (uint)Math.Clamp(40 + c, 0, 255);
                uint ch3 = 16u;
                paintSamples[idx] = ch0 | (ch1 << 8) | (ch2 << 16) | (ch3 << 24);
                paintMask[idx] = (r + c) % 7 != 0;
            }
        }
        var paintPatch = new MapPatch(MapKind.Paint, "road-splat", 64, 128, 32, 16, paintSamples, paintMask);

        var biomeSamples = new uint[32 * 16];
        for (int r = 0; r < 16; r++)
            for (int c = 0; c < 32; c++)
                biomeSamples[r * 32 + c] = (uint)Math.Clamp(200 - Math.Abs(c - 16) * 8 - Math.Abs(r - 8) * 10, 0, 255);
        var biomePatch = new MapPatch(MapKind.Biome, "swamp-pocket", 96, 144, 32, 16, biomeSamples, biome: "swamp");

        var areaSamples = new uint[64 * 64];
        for (int r = 0; r < 64; r++)
            for (int c = 0; c < 64; c++)
                areaSamples[r * 64 + c] = (uint)(((c / 16) * 0x330000) | ((r / 16) * 0x004400) | 0x22);
        var areaPatch = new MapPatch(MapKind.Area, "border-zone", 0, 0, 64, 64, areaSamples);

        var maps0 = GroundMaps.Empty
            .With(MapPatches.Empty(MapKind.Paint).With(paintPatch))
            .With(MapPatches.Empty(MapKind.Biome).With(biomePatch))
            .With(MapPatches.Empty(MapKind.Area).With(areaPatch));

        var baseView = WorldViewCodecTests.View(database);
        baseView = baseView with
        {
            Snapshot = baseView.Snapshot with
            {
                Characters = [baseView.Snapshot.Characters[0] with { Animations = [] }],
            },
        };
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22, clock);
        var replica = new GameStateReplica(codec, 11, 22);

        var baseline = publisher.Capture(baseView);
        foreach (var frame in baseline.Frames) replica.Apply(frame);

        // Apply all 3 map patches + ContainerSections + TheftContainers + OpenContainer + multi-mod ItemTags in one delta tick.
        string multiTags = "modA\u001ftemper=masterwork\u001emodB\u001finscription=dawn";
        string itemRecord = baseView.Snapshot.Characters[0].ItemGrid?.Items.FirstOrDefault()?.Record
            ?? database.Records.Values.First().StringId;
        var taggedGround = new GroundItemSnapshot(
            77,
            itemRecord,
            "Tagged Item",
            new Vector3(10, 0, 10),
            Quaternion.Identity,
            true)
        {
            Tags = multiTags,
        };
        var sectionItem = new InventoryItemView(0, itemRecord, "Tagged Item", "slot-a", 0, 0, 1, 1, 1, 1f, 10f)
        {
            Tags = multiTags,
        };
        var sectionView = new ContainerView(
            "mod:stash",
            [new ContainerSectionView(new ContainerSection("slot-a", 4, 4), sectionItem, true)])
        {
            Revision = 9,
            Owner = 0,
        };

        var updatedView = baseView with
        {
            Publication = 2,
            Snapshot = baseView.Snapshot with
            {
                Tick = baseView.Snapshot.Tick + 1,
                MapPatches = maps0,
                ContainerSections = [sectionView],
                OpenContainer = "site-storage-1",
                ContainerOpenings = 2,
                TheftContainers = new HashSet<string>(StringComparer.Ordinal) { "site-npc-chest" },
                GroundItems = [taggedGround],
            },
        };

        var deltaPub = publisher.Capture(updatedView);
        foreach (var frame in deltaPub.Frames) replica.Apply(frame);
        long mapDeltaBytes = deltaPub.ComponentBytes[(ushort)1079];
        long containerDeltaBytes = deltaPub.ComponentBytes[(ushort)1080];
        int rawMapBytes = 32 * 16 * 4 + 32 * 16 + 64 * 64 * 3;

        var replicated = replica.View!;
        var repPaint = replicated.Snapshot.MapPatches.Paint.Find("road-splat")!;
        var repBiome = replicated.Snapshot.MapPatches.Biome.Find("swamp-pocket")!;
        var repArea = replicated.Snapshot.MapPatches.Area.Find("border-zone")!;
        Assert.True(repPaint.Samples.SequenceEqual(paintPatch.Samples));
        Assert.Equal(paintPatch.Owns(3, 4), repPaint.Owns(3, 4));
        Assert.Equal(paintPatch.Owns(5, 5), repPaint.Owns(5, 5));
        Assert.Equal("swamp", repBiome.Biome);
        Assert.True(repBiome.Samples.SequenceEqual(biomePatch.Samples));
        Assert.True(repArea.Samples.SequenceEqual(areaPatch.Samples));
        Assert.Equal(maps0.Paint.Hash, replicated.Snapshot.MapPatches.Paint.Hash);
        Assert.Equal(maps0.Biome.Hash, replicated.Snapshot.MapPatches.Biome.Hash);
        Assert.Equal(maps0.Area.Hash, replicated.Snapshot.MapPatches.Area.Hash);

        Assert.Single(replicated.Snapshot.ContainerSections);
        Assert.Equal(multiTags, replicated.Snapshot.ContainerSections[0].Sections[0].Item!.Tags);
        Assert.Equal(multiTags, replicated.Snapshot.GroundItems.Single(g => g.Id == 77).Tags);
        Assert.Equal("site-storage-1", replicated.Snapshot.OpenContainer);
        Assert.Equal(2, replicated.Snapshot.ContainerOpenings);
        Assert.Contains("site-npc-chest", replicated.Snapshot.TheftContainers);

        // Also verify full JSON WorldViewCodec snapshot round-trip preserves GroundMaps, ContainerSections, OpenContainer, and TheftContainers.
        var codecRoundTrip = codec.Decode(codec.Encode(updatedView));
        Assert.Equal(maps0.Paint.Hash, codecRoundTrip.Snapshot.MapPatches.Paint.Hash);
        Assert.Equal(maps0.Biome.Hash, codecRoundTrip.Snapshot.MapPatches.Biome.Hash);
        Assert.Equal(maps0.Area.Hash, codecRoundTrip.Snapshot.MapPatches.Area.Hash);
        Assert.Single(codecRoundTrip.Snapshot.ContainerSections);
        Assert.Contains("site-npc-chest", codecRoundTrip.Snapshot.TheftContainers);

        // Steady-state tick (unchanged patches & containers) must emit 0 bytes for MapPatches (1079) and ContainerSections (1080).
        var steadyPub = publisher.Capture(updatedView with
        {
            Publication = 3,
            Snapshot = updatedView.Snapshot with { Tick = updatedView.Snapshot.Tick + 1 },
        });
        foreach (var frame in steadyPub.Frames) replica.Apply(frame);
        Assert.DoesNotContain((ushort)1079, steadyPub.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)1080, steadyPub.ComponentBytes.Keys);

        // Stress test: 30 Hz uncompressible noisy 128x128 4-channel Paint brush (65,536 B raw per tick = 1,920 KiB/s raw)
        // must be coalesced by MapPatchPublication's 500 ms (2 Hz) monotonic window to well under the 500 KiB/s (512,000 B/s) budget,
        // while converging bit-exactly to the final tick's samples.
        var rng = new Random(140858);
        long totalNoisyMapBytes = 0;
        MapPatch finalNoisyPatch = null!;
        for (int step = 0; step < 30; step++)
        {
            var noisy = new uint[128 * 128];
            for (int i = 0; i < noisy.Length; i++) noisy[i] = (uint)rng.NextInt64(0, 1L << 32);
            finalNoisyPatch = new MapPatch(MapKind.Paint, "noisy-brush", 0, 0, 128, 128, noisy);
            var stepMaps = maps0.With(MapPatches.Empty(MapKind.Paint).With(paintPatch).With(finalNoisyPatch));
            var stepPub = publisher.Capture(updatedView with
            {
                Publication = (ulong)(10 + step),
                Snapshot = updatedView.Snapshot with
                {
                    Tick = updatedView.Snapshot.Tick + 2 + step,
                    MapPatches = stepMaps,
                },
            });
            foreach (var frame in stepPub.Frames) replica.Apply(frame);
            if (stepPub.ComponentBytes.TryGetValue((ushort)1079, out long b))
                totalNoisyMapBytes += b;
            clock.Advance(TimeSpan.FromMilliseconds(33));
        }

        // Flush final coalesced update once 500 ms window elapses.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var finalMaps = maps0.With(MapPatches.Empty(MapKind.Paint).With(paintPatch).With(finalNoisyPatch));
        var finalPub = publisher.Capture(updatedView with
        {
            Publication = 50,
            Snapshot = updatedView.Snapshot with
            {
                Tick = updatedView.Snapshot.Tick + 40,
                MapPatches = finalMaps,
            },
        });
        foreach (var frame in finalPub.Frames) replica.Apply(frame);
        if (finalPub.ComponentBytes.TryGetValue((ushort)1079, out long trailingBytes))
            totalNoisyMapBytes += trailingBytes;

        Assert.Equal(finalNoisyPatch.Hash, replica.View!.Snapshot.MapPatches.Paint.Find("noisy-brush")!.Hash);

        double noisyKiBps = totalNoisyMapBytes / 1024.0;
        output.WriteLine($"[BANDWIDTH] MapPatches(1079) 3-layer delta: raw={rawMapBytes} B ({rawMapBytes / 1024.0:F2} KiB) -> wire={mapDeltaBytes} B ({mapDeltaBytes / 1024.0:F2} KiB)");
        output.WriteLine($"[BANDWIDTH] ContainerSections(1080) delta={containerDeltaBytes} B, steadyState=0 B");
        output.WriteLine($"[BANDWIDTH] 30 Hz worst-case noisy 64 KiB Paint brush (1920 KiB/s raw): {noisyKiBps:F2} KiB/s (budget <= 500.00 KiB/s)");
        Assert.True(mapDeltaBytes < 2048, $"Expected 2D ClampedGrad + Brotli compression < 2 KiB for 14.5 KiB smooth maps, got {mapDeltaBytes} B.");
        Assert.True(noisyKiBps < 250.0, $"Expected 2 Hz coalesced bandwidth << 500 KiB/s, got {noisyKiBps:F2} KiB/s.");
    }
}
