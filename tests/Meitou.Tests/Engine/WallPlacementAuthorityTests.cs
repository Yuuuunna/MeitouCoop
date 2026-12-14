using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Building;
using Meitou.Game.Host;
using Meitou.Runtime.Placement;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Navigation;
using Meitou.Simulation.Player;
using Meitou.Tests.Simulation;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Engine;

/// <summary>
/// Wall-line preview/authority agreement, including the trust boundary around submitted line intent and queued collision exemptions.
/// </summary>
public class WallPlacementAuthorityTests
{
    /// <summary>
    /// A small authority with deterministic synthetic wall records and real placement/command processing.
    /// </summary>
    sealed class Scene : IDisposable
    {
        public static readonly Vector3 At = new(1000, 300, 2000);
        public readonly SimWorld World;
        public readonly WorldPlacement Placement;
        public readonly WorldPlayer Actor;
        public readonly Dictionary<string, BuildingBuildData> Data;
        public readonly List<(string Key, string Record, Vector3 Position, Quaternion Rotation)> Level = [];
        public Func<float, float, float> Terrain = Ground;
        readonly WorldSession _client = new(At, (0, 0, 5000, 5000), Ground, systems: []);
        public readonly BuildMode Build;

        public Scene()
        {
            var wall = Record("wall", 0, 255);
            wall.References["wall subsections"] = [SyntheticTown.Ref("short"), SyntheticTown.Ref("connector"), SyntheticTown.Ref("wedge")];
            var box = Record("box", 0, 10);
            box.Bools["links together"] = false;
            var records = new[] { wall, Record("short", 4, 40), Record("connector", 1, 0), Record("wedge", 2, 0), box };
            var tech = SyntheticTown.Rec("wall-tech", FcsRecordType.Research, "Wall tech");
            tech.References["enable buildings"] = [SyntheticTown.Ref("wall"), SyntheticTown.Ref("box")];
            var db = SyntheticTown.Database(extra: [.. records, tech]);
            Data = records.Select(record => BuildingBuildData.From(db.Find(record.StringId)!)).ToDictionary(data => data.Id);
            var constants = GameConstants.FromDatabase(db);
            var services = new PlacementServices
            {
                Ground = (x, z) => Terrain(x, z),
                Footprint = Footprint,
                StaticAround = (_, _) => Level.Select(item => new PlacedFootprint(item.Key,
                    Footprint(item.Record).Place(item.Position, item.Rotation), item.Record, item.Position, item.Rotation)),
                LinkedAround = (_, _) => Level,
            };
            _client.World.Research.Set(db, ["wall-tech"]);
            _client.World.RunTick();
            var ui = new PlayerInterface(_client, Ground, c => c.Position) { FaithfulScreens = new(new()) };
            ui.FaithfulScreens.Register("build", MyGuiReader.ParseLayout("<MyGUI type='Layout'><Widget name='Root' position='0 0 1 1'/></MyGUI>"));
            Build = ui.Build;
            Build.Active = true;
            Build.BuildHost = new BuildServices
            {
                Menu = new BuildMenu([.. Data.Values]), ItemName = id => id, Description = _ => "", Parts = _ => [],
                Placement = services, Towns = () => [], PlayerFactionId = () => "2", DrawGhosts = _ => { },
            };

            Placement = new WorldPlacement(db, _ => services, (_, _, _) => null, _ => true, faction => faction.ToString(), () => []);
            World = new SimWorld(new WorldSettings { PublishSnapshots = false }, new OpenGroundWalkability(Ground),
                [new PlayerSystem(), new ConstructionSystem(db, constants, BodyOptions.Default, new ItemFactory(db, constants), [], "",
                    new ConstructionSettings { Placement = Placement })]);
            Actor = World.Players.Register(new PlayerId(2));
            World.Players.SetMembership(Actor.Id, 2, FactionPermission.All);
            Actor.State.FactionState.Research.Set(db, ["wall-tech"]);
            var role = World.Characters.Spawn(new CharacterHot { Position = At + new Vector3(-200, 0, -200) },
                new CharacterCold { IsPlayer = true, Faction = 2 }, World.Tick);
            World.Players.AssignInitial(Actor.Id, role);
        }

        static FcsRecord Record(string id, int type, float length)
        {
            var record = SyntheticTown.Rec(id, FcsRecordType.Building, id);
            record.Bools["links together"] = true;
            record.Ints["link type"] = type;
            record.Floats["link length"] = length;
            record.Floats["max slope"] = 90;
            record.Ints["build materials"] = 1;
            return record;
        }

        public static float Ground(float x, float z) => 300;

        BuildingFootprint Footprint(string record)
        {
            float half = record == "box" ? 5 : 60;
            float length = MathF.Max(10, Data[record].LinkLength);
            return new BuildingFootprint([new(-half, 0), new(half, 0), new(half, length), new(-half, length)], 0, 20);
        }

        public void Add(string id, string record, Vector3 position, Quaternion rotation, bool level = false)
        {
            if (level) Level.Add((id, record, position, rotation));
            else World.Buildings.Add(new BuildSite
            {
                Id = id, Record = record, Position = position, Rotation = rotation, Owner = 3, Complete = true, Materials = [],
            });
        }

        /// <summary>
        /// Start at a chosen node, then use the client's actual preview, click and confirm paths.
        /// </summary>
        public void Drag(Vector3 start, Vector3 end, WallSnap? snap = null)
        {
            Build.WallLine = (Data["wall"], start, snap, snap?.Reverses ?? false);
            Extend(end);
        }

        /// <summary>
        /// Continue from the current preview and verify every piece was green before clicking.
        /// </summary>
        public void Extend(Vector3 end)
        {
            Build.LayWall(Build.BuildHost!, Build.WallLine!.Value, end);
            Assert.NotEmpty(Build.WallPieces);
            Assert.All(Build.WallPieces, piece => Assert.Equal(PlacementFailure.None, piece.Failure));
            Assert.True(Build.BuildClick());
        }

        /// <summary>
        /// Read the actual placement command, including all queue edits and line ranges.
        /// </summary>
        public PlaceBuildings Confirm()
        {
            Build.BuildConfirm();
            return Assert.Single(_client.World.Commands.TakeDue(long.MaxValue).OfType<PlaceBuildings>());
        }

        /// <summary>
        /// A single confirmed drag for the server validation cases.
        /// </summary>
        public PlaceBuildings Line(Vector3 start, Vector3 end, WallSnap? snap = null)
        {
            Drag(start, end, snap);
            var command = Confirm();
            Assert.Equal(command.Plans.Count, Assert.Single(command.WallLines).PieceCount);
            return command;
        }

        public void Send(PlaceBuildings command)
        {
            World.Commands.Enqueue(Actor.Id, command with { Tick = World.Tick, Faction = 2 });
            World.ApplyPausedInterfaceCommands();
        }

        public void Dispose()
        {
            _client.Dispose();
            World.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TurningLineUsesShortReachForLiveAndLevelWallsOfAnotherFaction(bool level)
    {
        using var scene = new Scene();
        var rotation = WallLine.LookRotation(Vector3.UnitX);
        scene.Add("penultimate", "short", Scene.At - new Vector3(80, 0, 0), rotation, level);
        scene.Add("last", "short", Scene.At - new Vector3(40, 0, 0), rotation, level);
        var end = Scene.At + new Vector3(0, 0, 800);
        scene.Add("far", "wall", end, Quaternion.Identity, level: true);
        var command = scene.Line(Scene.At, end - Vector3.UnitZ * 10, new WallSnap(Scene.At, Vector3.UnitX, 1));
        Assert.Equal(new WallLineIntent("wall", Scene.At, end, true, true, false), command.WallLines[0].Intent);
        Assert.Equal("short", command.Plans[0].Record);

        scene.Send(command);

        Assert.Equal(command.Plans.Count, scene.World.Buildings.All.Count(site => site.Owner == 2));
    }

    [Fact]
    public void ClaimedSnapWithoutAnActualNodeDoesNotAuthorizeAnyPiece()
    {
        using var scene = new Scene();
        var command = scene.Line(Scene.At, Scene.At + new Vector3(0, 0, 800), new WallSnap(Scene.At, Vector3.UnitX, 1));

        scene.Send(command);

        Assert.Empty(scene.World.Buildings.All);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedTransformOrReorderedPiecesCannotBorrowALinesPass(bool reordered)
    {
        using var scene = new Scene();
        var command = scene.Line(Scene.At, Scene.At + new Vector3(0, 0, 800));
        var plans = command.Plans.ToArray();
        if (reordered) (plans[0], plans[1]) = (plans[1], plans[0]);
        else plans[1] = plans[1] with { Position = plans[1].Position + new Vector3(10, 0, 0) };

        scene.Send(command with { Plans = plans });

        Assert.Empty(scene.World.Buildings.All);
    }

    [Fact]
    public void QueuedConnectorPassDoesNotExtendToAnAlreadyPlacedConnector()
    {
        using var placed = new Scene();
        var wall = new PlannedBuilding("wall", Scene.At, Quaternion.Identity);
        placed.Add("old-connector", "connector", Scene.At, Quaternion.Identity);
        placed.Send(new PlaceBuildings([wall]) { Tick = 0 });
        Assert.DoesNotContain(placed.World.Buildings.All, site => site.Owner == 2);

        using var queued = new Scene();
        queued.Send(new PlaceBuildings([new PlannedBuilding("connector", Scene.At, Quaternion.Identity), wall]) { Tick = 0 });
        Assert.Equal(2, queued.World.Buildings.All.Count());
    }

    /// <summary>
    /// An obstacle appearing after preview must reject exactly the affected drag, including its otherwise valid first and last pieces.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedBatchCommitsEachWallLineAsAUnit(bool blocked)
    {
        using var scene = new Scene();
        var secondStart = Scene.At + new Vector3(800, 0, 0);
        scene.Add("reverse-anchor", "wall", secondStart, Quaternion.Identity);
        scene.Build.BuildQueue.Add(new QueuedGhost(scene.Data["box"], Scene.At - new Vector3(500, 0, 0), Quaternion.Identity, 0, null));
        scene.Drag(Scene.At, Scene.At + new Vector3(0, 0, 800));
        int second = scene.Build.BuildQueue.Count;
        scene.Drag(secondStart, secondStart - new Vector3(0, 0, 800), new WallSnap(secondStart, Vector3.UnitZ, 2));
        var command = scene.Confirm();
        Assert.Equal(2, command.WallLines.Count);
        var forward = command.WallLines[0];
        var reverse = command.WallLines[1];
        Assert.Equal((1, second - 1, false), (forward.FirstPlan, forward.PieceCount, forward.Intent.Reversed));
        Assert.Equal((second, command.Plans.Count - second, true), (reverse.FirstPlan, reverse.PieceCount, reverse.Intent.Reversed));

        if (blocked) scene.Add("obstacle", "box", Scene.At + new Vector3(0, 0, 380), Quaternion.Identity);
        scene.Send(command);

        var expected = command.Plans.Where((_, i) => !blocked || i == 0 || i >= second);
        var actual = scene.World.Buildings.All.Where(s => s.Owner == 2);
        Assert.Equal(expected.Select(p => (p.Record, p.Position)), actual.Select(s => (s.Record, s.Position)));
        if (blocked)
            Assert.Equal(PlacementRules.Message(PlacementFailure.TooCloseToBuilding), Assert.Single(scene.Actor.State.Messages.Capture().Items).Text);
    }

    /// <summary>
    /// A turn can continue the previous drag only when its anchor actually became a site.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChainedLineRequiresThePreviousLineToSucceed(bool blocked)
    {
        using var scene = new Scene();
        scene.Add("anchor", "short", Scene.At - new Vector3(40, 0, 0), WallLine.LookRotation(Vector3.UnitX));
        scene.Drag(Scene.At, Scene.At + new Vector3(0, 0, 800), new WallSnap(Scene.At, Vector3.UnitX, 1));
        scene.Extend(scene.Build.WallLine!.Value.Start + new Vector3(800, 0, 0));
        var command = scene.Confirm();
        Assert.Equal(2, command.WallLines.Count);
        if (blocked) scene.Add("obstacle", "box", Scene.At, Quaternion.Identity);

        scene.Send(command);

        Assert.Equal(blocked ? 0 : command.Plans.Count, scene.World.Buildings.All.Count(site => site.Owner == 2));
    }

    /// <summary>
    /// Removing a piece and replaying that edit keeps only the original uninterrupted prefix eligible for joint passes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void EditingAQueuedLineKeepsOnlyItsVerifiedPrefix(int removed)
    {
        using var scene = new Scene();
        scene.Drag(Scene.At, Scene.At + new Vector3(0, 0, 800));
        scene.Build.WallCancel();
        var original = scene.Build.BuildQueue.ToArray();
        scene.Build.Gizmo.DeleteQueued(scene.Build, removed);
        scene.Build.BuildUndo();
        Assert.Equal(original, scene.Build.BuildQueue);
        scene.Build.BuildRedo();
        var command = scene.Confirm();
        Assert.Equal(removed, Assert.Single(command.WallLines).PieceCount);

        scene.Send(command);

        Assert.Equal(original.Where((_, i) => i != removed).Select(q => q.Position), scene.World.Buildings.All.Select(site => site.Position));
    }

    [Fact]
    public void ANonFiniteIntermediateGroundSampleRejectsTheLine()
    {
        using var scene = new Scene();
        var command = scene.Line(Scene.At, Scene.At + new Vector3(0, 0, 800));
        scene.Terrain = (x, z) => z > Scene.At.Z + 100 && z < Scene.At.Z + 150 ? float.NaN : Scene.Ground(x, z);
        var batch = scene.Placement.BeginBatch(scene.World, scene.Actor.Id, 2, command);

        Assert.Equal(PlacementFailure.NotAvailable, batch.Check(0));
        Assert.Equal(PlacementFailure.InvalidPlan, batch.Check(1));
        scene.Send(command);
        Assert.Empty(scene.World.Buildings.All);
    }
}
