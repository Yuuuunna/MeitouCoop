using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Production;
using Meitou.Tests.Bodies;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Engine;

/// <summary>
/// The upstream interface additions must retain recipient privacy, authority and reliable replica withdrawal.
/// </summary>
public sealed class UpstreamInteractionNetworkTests(ITestOutputHelper output)
{
    /// <summary>
    /// Two independently controlled characters of one faction, each wearing an unlocked pair of shackles.
    /// </summary>
    sealed class Scene : IDisposable
    {
        public readonly SimWorld World = new(new WorldSettings { PublishSnapshots = false },
            new OpenGroundWalkability((_, _) => 0), [new LockSystem(BodyFixtures.BaseGame, BodyOptions.Default)]);
        public readonly WorldPlayer A;
        public readonly WorldPlayer B;
        public readonly CharacterId First;
        public readonly CharacterId Second;
        public readonly AuthorityConnection Connection;
        public readonly AuthoritativeCommandChannel Channel;

        public Scene()
        {
            A = World.Players.Register(new(2));
            B = World.Players.Register(new(3));
            World.Players.SetMembership(A.Id, 7, FactionPermission.All);
            World.Players.SetMembership(B.Id, 7, FactionPermission.All);
            First = Spawn(A);
            Second = Spawn(B);
            A.State.Selection.Add(First);
            B.State.Selection.Add(Second);
            Connection = World.Authority.Open(A.Id);
            Assert.True(World.Authority.BeginSynchronization(Connection));
            Assert.True(World.Authority.Activate(Connection));
            var hello = new CompatibilityHello(CompatibilityHandshake.Protocol, "test-build", new('A', 64), new('B', 64));
            Channel = new(hello, World.Authority);
            Channel.ReceiveHello(new(WireMessage.Hello, CompatibilityHandshake.Encode(hello)));
            Channel.BindAuthenticated(Connection);
        }

        CharacterId Spawn(WorldPlayer player)
        {
            var inventory = new Inventory();
            inventory.Items.Add(new ItemInstance { Record = "shackles", Name = "Shackles", Type = FcsRecordType.Armour,
                IsLocked = true, EquipmentSection = "boots", Section = "boots", Lock = new LockState { Level = 20, Locked = false } });
            var id = World.Characters.Spawn(new CharacterHot(), new CharacterCold
                { Faction = 7, IsPlayer = true, Inventory = inventory }, 0);
            World.Players.AssignInitial(player.Id, id);
            return id;
        }

        public PlayerWorldView View() => World.Authority.CaptureView(Connection, new(), new(100))!;
        public ItemInstance Cuffs(CharacterId id) => Assert.Single(World.Characters.Cold(id.Slot)!.Inventory!.Items);
        public WireFrame Command(ulong request = 1)
        {
            var view = View();
            var bound = ClientCommandBinding.Bind(view, new TakeOffShacklesOrder(First) { Tick = long.MaxValue }, [Second], 7);
            Assert.Equal(World.Players.ControlOf(First)!.Value.Entity, Assert.Single(bound.Expected.Roles).Entity);
            return CommandProtocol.Encode(view.World, request, bound.Command, bound.Expected);
        }

        public void Dispose()
        {
            Channel.Dispose();
            World.Dispose();
        }
    }

    [Fact]
    public async Task TakingOffOpenShacklesUsesTheWearerGrantAndReplaysDoNotRepeatTheMutation()
    {
        using var s = new Scene();
        var view = s.View();
        Assert.True(view.Snapshot.Characters.Single(c => c.Id == s.First).ShacklesOpen);
        Assert.False(view.Snapshot.Characters.Single(c => c.Id == s.Second).ShacklesOpen);
        Assert.Throws<InvalidOperationException>(() => ClientCommandBinding.Bind(view,
            new TakeOffShacklesOrder(s.Second) { Tick = 0 }, [s.First], 7));

        var command = s.Command();
        var decoded = Assert.IsType<TakeOffShacklesOrder>(CommandProtocol.Decode(command).Command);
        Assert.Equal(0, decoded.Tick);
        var pending = s.Channel.ReceiveCommand(command);
        s.World.ApplyPausedInterfaceCommands();
        Assert.Equal(AuthorityStatus.Evaluated, (await pending).Status);
        Assert.Equal("main", s.Cuffs(s.First).Section);
        Assert.Equal("boots", s.Cuffs(s.Second).Section);
        Assert.False(s.View().Snapshot.Characters.Single(c => c.Id == s.First).ShacklesOpen);
        Assert.Equal("shackles", Assert.Single(s.View().Events.Sounds, e => e.Value.Kind == SoundKind.ShacklesOff).Value.Item);

        var otherConnection = s.World.Authority.Open(s.B.Id);
        Assert.True(s.World.Authority.BeginSynchronization(otherConnection));
        Assert.Empty(s.World.Authority.CaptureView(otherConnection, new(), new(100))!.Events.Sounds);

        var replay = await s.Channel.ReceiveCommand(command);
        Assert.Equal(await pending, replay);
        Assert.Single(s.View().Events.Sounds, e => e.Value.Kind == SoundKind.ShacklesOff);
        Assert.Empty(s.World.GroundItems.Published());
    }

    [Fact]
    public async Task RelockingOrRevokingTheDisplayedGrantPreventsTakingOffShackles()
    {
        using var s = new Scene();
        var frame = s.Command();
        s.Cuffs(s.First).Lock!.Locked = true;
        Assert.True(s.Cuffs(s.First).Lock!.EffectivelyLocked);
        var pending = s.Channel.ReceiveCommand(frame);
        s.World.ApplyPausedInterfaceCommands();
        Assert.Equal(AuthorityStatus.Evaluated, (await pending).Status);
        Assert.Equal("boots", s.Cuffs(s.First).Section);
        Assert.Empty(s.View().Events.Sounds);

        s.Cuffs(s.First).Lock!.Locked = false;
        var stale = s.Channel.ReceiveCommand(s.Command(2));
        s.World.Players.SetMembership(s.A.Id, 7, FactionPermission.ReadFunds);
        s.World.ApplyPausedInterfaceCommands();
        Assert.Equal(AuthorityStatus.StaleAuthority, (await stale).Status);
        Assert.Equal("boots", s.Cuffs(s.First).Section);
    }

    [Fact]
    public void NewStateAndSoundsRoundTripAndOldBaselinesCannotRestoreWithdrawnDetails()
    {
        var database = WorldViewCodecTests.Database();
        var codec = new WorldViewCodec(database);
        var source = WorldViewCodecTests.View(database);
        var character = source.Snapshot.Characters[0] with { Animations = [], ShacklesOpen = true };
        var sounds = new[]
        {
            new SoundEvent(SoundKind.ShacklesOff, character.Id, CharacterId.None, Vector3.One, Item: "shackles"),
            new SoundEvent(SoundKind.Victory, character.Id, CharacterId.None, Vector3.One),
        };
        source = source with
        {
            Snapshot = source.Snapshot with { Characters = [character], CraftStations = [new("bench", "Workshop 工坊")] },
            Events = new(2, []) { Sounds = [new(1, sounds[0]), new(2, sounds[1])] },
        };
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var baseline = publisher.Capture(source);
        var idle = publisher.Capture(source with { Publication = 2 });
        Assert.DoesNotContain((ushort)1073, idle.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)2111, idle.ComponentBytes.Keys);
        var changed = source with { Publication = 3, Snapshot = source.Snapshot with
            { Characters = [character with { ShacklesOpen = false }], CraftStations = [] } };
        var withdrawal = publisher.Capture(changed);
        var replica = new GameStateReplica(codec, 11, 22);
        foreach (var frame in withdrawal.Frames) replica.Apply(frame);
        foreach (var frame in baseline.Frames) replica.Apply(frame);
        Assert.False(Assert.Single(replica.View!.Snapshot.Characters).ShacklesOpen);
        Assert.Empty(replica.View.Snapshot.CraftStations);
        Assert.Equal(sounds, replica.View.Events.Sounds.Select(e => e.Value));
        Assert.Throws<InvalidDataException>(() => codec.Encode(source with { Snapshot = source.Snapshot with
            { CraftStations = [new("bench", "One"), new("bench", "Two")] } }));
        Assert.Throws<InvalidDataException>(() => codec.Encode(source with { Snapshot = source.Snapshot with
            { CraftStations = [new(new string('站', 342), "Too long in UTF-8")] } }));
    }

    [Fact]
    public void WallLineIntentRoundTripsButMalformedRangesAndGeometryAreRejected()
    {
        var intent = new WallLineIntent("wall", Vector3.Zero, new(20, 0, 0), true, false, true);
        var plans = new PlannedBuilding[] { new("wall", Vector3.Zero, Quaternion.Identity), new("wall", new(20, 0, 0), Quaternion.Identity) };
        var command = new PlaceBuildings(plans) { Tick = 0, Faction = 7, WallLines = [new(0, 2, intent)] };
        var expected = new ExpectedCommandAuthority([], 7, 1);
        var copy = Assert.IsType<PlaceBuildings>(CommandProtocol.Decode(CommandProtocol.Encode(Guid.NewGuid(), 1, command, expected)).Command);
        Assert.Equal(command.WallLines, copy.WallLines);
        PlannedWallLine[][] invalid = [[new(-1, 1, intent)], [new(1, 2, intent)], [new(0, 0, intent)],
            [new(0, 2, intent), new(1, 1, intent)], [new(0, 2, intent with { Start = new(float.NaN, 0, 0) })]];
        foreach (var lines in invalid)
            Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(Guid.NewGuid(), 1, command with { WallLines = lines }, expected));
    }

    [Fact]
    public void Upstream1f7d6769SyncRoundTripsWithDeltaBandwidthWithinBudget()
    {
        var database = WorldViewCodecTests.Database();
        var codec = new WorldViewCodec(database);
        var source = WorldViewCodecTests.View(database);
        var character = source.Snapshot.Characters[0] with { Animations = [], ShacklesLocked = true, ShackleLevel = 35 };
        var towns = Enumerable.Range(1, 16)
            .Select(i => new Meitou.Simulation.Production.OutpostSnapshot(-i, $"Town {i}", new(i * 100, 0, 0), 150, 2, true,
                new(100, 40, 10, 0, 50, 200)))
            .ToArray();
        var bag = new Meitou.Simulation.Items.GroundItemSnapshot(77, "bag", "Wooden Backpack", Vector3.One, Quaternion.Identity,
            true, Meitou.Data.Fcs.FcsRecordType.Container, 0, 1, -1, null, "") { HasInventory = true };
        var rules = (source.AuthorityRules ?? new Meitou.Simulation.GameplayRules()) with
        {
            IndoorTargetsNeedSight = false,
            MissingMaterialsFix = false,
            FetchAllFix = false,
            FreedSlaveFix = false,
        };
        source = source with
        {
            AuthorityRules = rules,
            Snapshot = source.Snapshot with
            {
                Characters = [character],
                OwnedTowns = towns,
                GroundItems = [bag],
                GroundItemsRevision = 1,
            },
        };

        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var baseline = publisher.Capture(source);

        // Idle publication must emit 0 bytes for all new fields.
        var idle = publisher.Capture(source with { Publication = 2 });
        Assert.DoesNotContain((ushort)1075, idle.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)2112, idle.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)1011, idle.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)2, idle.ComponentBytes.Keys);

        // Delta efficiency: changing 1 of 16 OwnedTowns updates only that town entry.
        var updatedTowns = towns.ToArray();
        updatedTowns[0] = updatedTowns[0] with { Power = new(120, 40, 20, 0, 60, 200) };
        var townDelta = publisher.Capture(source with { Publication = 3, Snapshot = source.Snapshot with { OwnedTowns = updatedTowns } });
        long townDeltaBytes = townDelta.ComponentBytes[(ushort)1075];
        long townBaselineBytes = baseline.ComponentBytes[(ushort)1075];
        Assert.True(townDeltaBytes < townBaselineBytes / 4, $"Expected delta ({townDeltaBytes} B) << baseline ({townBaselineBytes} B).");

        // ShackleLevel change delta bytes.
        var shackleDelta = publisher.Capture(source with
        {
            Publication = 4,
            Snapshot = source.Snapshot with { Characters = [character with { ShackleLevel = 50 }], OwnedTowns = updatedTowns },
        });
        long shackleDeltaBytes = shackleDelta.ComponentBytes[(ushort)2112];

        // Combined 1 Hz OwnedTowns delta + 10 Hz ShackleLevel delta must stay tiny vs 500 KiB/s/player budget.
        double addedKiBPerSec = (townDeltaBytes + shackleDeltaBytes * 10.0) / 1024.0;
        output.WriteLine($"[BANDWIDTH] OwnedTowns(16) baseline={townBaselineBytes}B, 1-town delta={townDeltaBytes}B | ShackleLevel delta={shackleDeltaBytes}B | combined(1Hz town + 10Hz shackle)={addedKiBPerSec:F4} KiB/s");
        Assert.True(addedKiBPerSec < 5.0, $"Unexpectedly high sync increment: {addedKiBPerSec:F4} KiB/s");

        // Withdrawal + late-baseline protection.
        var withdrawn = publisher.Capture(source with
        {
            Publication = 5,
            Snapshot = source.Snapshot with { Characters = [character with { ShacklesLocked = false, ShackleLevel = 0 }], OwnedTowns = [] },
        });
        var replica = new GameStateReplica(codec, 11, 22);
        foreach (var frame in withdrawn.Frames) replica.Apply(frame);
        foreach (var frame in baseline.Frames) replica.Apply(frame);
        Assert.Empty(replica.View!.Snapshot.OwnedTowns);
        Assert.Equal(0, Assert.Single(replica.View.Snapshot.Characters).ShackleLevel);
        Assert.True(Assert.Single(replica.View.Snapshot.GroundItems).HasInventory);
        Assert.False(replica.View.AuthorityRules!.IndoorTargetsNeedSight);
        Assert.False(replica.View.AuthorityRules.MissingMaterialsFix);
        Assert.False(replica.View.AuthorityRules.FetchAllFix);
        Assert.False(replica.View.AuthorityRules.FreedSlaveFix);

        // SquadAi.SkipCarried (Heal Carried AI option) round-trips through CommandProtocol.
        var aiCmd = new Meitou.Simulation.Player.SquadAiCommand(Meitou.Simulation.Player.SquadAi.SkipCarried, true) { Tick = 5 };
        var expected = new ExpectedCommandAuthority([], 7, 1);
        var decodedAi = Assert.IsType<Meitou.Simulation.Player.SquadAiCommand>(
            CommandProtocol.Decode(CommandProtocol.Encode(Guid.NewGuid(), 1, aiCmd, expected)).Command);
        Assert.Equal(aiCmd.Option, decodedAi.Option);
        Assert.Equal(aiCmd.On, decodedAi.On);
    }

    [Fact]
    public void Upstream05924da6SyncRoundTripsWithDeltaBandwidthWithinBudget()
    {
        var database = WorldViewCodecTests.Database();
        var codec = new WorldViewCodec(database);
        var source = WorldViewCodecTests.View(database);
        var character = source.Snapshot.Characters[0] with { Animations = [], ModOpensInventory = true };
        var cutDay1 = new Meitou.Simulation.Dialogue.CameraCut(character.Id, Day: 1);
        var rules = (source.AuthorityRules ?? new Meitou.Simulation.GameplayRules()) with
        {
            WokenCarryFix = false,
            KeepMaterialsFix = false,
            SleepersStayFix = false,
            ResearchOrderFix = false,
            AnimalsEatLimbs = false,
        };
        source = source with
        {
            AuthorityRules = rules,
            Snapshot = source.Snapshot with
            {
                Characters = [character],
                CameraCut = cutDay1,
            },
        };

        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var baseline = publisher.Capture(source);

        // Idle publication must emit 0 bytes for all new fields.
        var idle = publisher.Capture(source with { Publication = 2 });
        Assert.DoesNotContain((ushort)1076, idle.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)2113, idle.ComponentBytes.Keys);
        Assert.DoesNotContain((ushort)2, idle.ComponentBytes.Keys);

        // Same speaker announcing on a new day must emit a wire delta (Day differs).
        var cutDay2 = new Meitou.Simulation.Dialogue.CameraCut(character.Id, Day: 2);
        var cutDelta = publisher.Capture(source with
        {
            Publication = 3,
            Snapshot = source.Snapshot with { CameraCut = cutDay2 },
        });
        long cutDeltaBytes = cutDelta.ComponentBytes[(ushort)1076];

        // ModOpensInventory toggle delta bytes.
        var modOpenDelta = publisher.Capture(source with
        {
            Publication = 4,
            Snapshot = source.Snapshot with
            {
                Characters = [character with { ModOpensInventory = false }],
                CameraCut = cutDay2,
            },
        });
        long modOpenDeltaBytes = modOpenDelta.ComponentBytes[(ushort)2113];

        // Combined 1 Hz CameraCut + 10 Hz ModOpensInventory churn stays negligible vs 500 KiB/s/player target.
        double addedKiBPerSec = (cutDeltaBytes + modOpenDeltaBytes * 10.0) / 1024.0;
        output.WriteLine($"[BANDWIDTH] CameraCut delta={cutDeltaBytes}B | ModOpensInventory delta={modOpenDeltaBytes}B | combined(1Hz cut + 10Hz modOpen)={addedKiBPerSec:F4} KiB/s");
        Assert.True(addedKiBPerSec < 5.0, $"Unexpectedly high sync increment: {addedKiBPerSec:F4} KiB/s");

        // Withdrawal + late-baseline protection.
        var withdrawn = publisher.Capture(source with
        {
            Publication = 5,
            Snapshot = source.Snapshot with
            {
                Characters = [character with { ModOpensInventory = false }],
                CameraCut = null,
            },
        });
        var replica = new GameStateReplica(codec, 11, 22);
        foreach (var frame in modOpenDelta.Frames) replica.Apply(frame);
        foreach (var frame in withdrawn.Frames) replica.Apply(frame);
        foreach (var frame in baseline.Frames) replica.Apply(frame);
        Assert.Null(replica.View!.Snapshot.CameraCut);
        Assert.False(Assert.Single(replica.View.Snapshot.Characters).ModOpensInventory);
        Assert.False(replica.View.AuthorityRules!.WokenCarryFix);
        Assert.False(replica.View.AuthorityRules.KeepMaterialsFix);
        Assert.False(replica.View.AuthorityRules.SleepersStayFix);
        Assert.False(replica.View.AuthorityRules.ResearchOrderFix);
        Assert.False(replica.View.AuthorityRules.AnimalsEatLimbs);

        // BuildModeClosed round-trips through CommandProtocol.
        var closeCmd = new Meitou.Simulation.Construction.BuildModeClosed { Tick = 9 };
        var expected = new ExpectedCommandAuthority([], 7, 1);
        var decodedClose = Assert.IsType<Meitou.Simulation.Construction.BuildModeClosed>(
            CommandProtocol.Decode(CommandProtocol.Encode(Guid.NewGuid(), 1, closeCmd, expected)).Command);
        Assert.NotNull(decodedClose);
    }
}
