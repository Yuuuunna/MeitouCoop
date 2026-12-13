using System.Numerics;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Tests.Engine;

namespace Meitou.Tests.NetworkingNext;

public sealed class RecipientBandwidthTests(ITestOutputHelper output)
{
    readonly Meitou.Data.GameDatabase _db = WorldViewCodecTests.Database();

    static void Apply(GameStateReplica replica, GameStatePublication publication)
    {
        foreach (var frame in publication.Frames) replica.Apply(frame);
    }

    PlayerWorldView Scene()
    {
        var view = WorldViewCodecTests.View(_db);
        var actor = view.Snapshot.Characters.Single() with { Animations = [], Ragdoll = null };
        return view with { Snapshot = view.Snapshot with { Characters = [actor] } };
    }

    [Fact]
    public void PassiveMotionUsesNearestObserverAndInteractionOverridesDistance()
    {
        var view = Scene() with { ObservationAnchors = [Vector3.Zero, new(10000, 0, 0)] };
        var publisher = new GameStatePublisher(new(_db), _ => 42, 11, 22);
        var actor = view.Snapshot.Characters.Single() with { Position = new(10000 + Meitou.Simulation.World.PlayerNearRadius, 100, 0) };
        PlayerWorldView At(CharacterSnapshot c) => view with { Snapshot = view.Snapshot with { Characters = [c] } };
        MotionRelevance Tier(CharacterSnapshot c) => Assert.Single(publisher.CaptureMotionOnly(At(c)).Motion).Relevance;

        Assert.Equal(MotionRelevance.Near, Assert.Single(publisher.Capture(At(actor)).Motion).Relevance);
        var far = actor with { Position = actor.Position + Vector3.UnitX };
        Assert.Equal(MotionRelevance.Far, Tier(far));
        Assert.Equal(MotionRelevance.Far, Assert.Single(publisher.Capture(At(far)).Motion).Relevance);
        Assert.Equal(MotionRelevance.Interactive, Tier(far with { InCombat = true }));
        Assert.Equal(MotionRelevance.Interactive, Tier(far with { Selected = true }));
        Assert.Equal(MotionRelevance.Interactive, Tier(far with { Inspected = true }));
        Assert.Equal(MotionRelevance.Controlled, Tier(far with { Controller = view.Player }));
        Assert.Equal(MotionRelevance.Near, Tier(actor));
    }

    [Fact]
    public void OnlyConfirmedRootsSleepAndAChangedRevisionWakesImmediately()
    {
        var now = TimeSpan.Zero;
        var scheduler = new BandwidthScheduler(() => now);
        scheduler.RegisterPeer(1);
        var producer = new MotionReplicationProducer(scheduler, 1, 1, 11, 22, () => now);
        var receiver = new MotionReceiver(11, 22);
        var root = new MotionRecord(42, 1, 1, Vector3.Zero, Vector3.Zero, 0, MotionFlags.None);
        producer.SeedReliableBaseline(11, 22, 1, [(root, MotionRelevance.Controlled)]);
        now += TimeSpan.FromSeconds(2);
        Assert.Equal(MotionPumpOutcome.Idle, producer.Pump(1, 1));

        var turn = root with { Revision = 2, Yaw = 1 };
        producer.Capture(11, 22, 2, turn, MotionRelevance.Controlled, 2);
        producer.Pump(2, 2);
        Assert.True(scheduler.TryAdmit(out var send));
        var replica = new GameStateReplica(new(_db), 11, 22);
        Assert.False(receiver.Apply(replica, send!.Payload));
        receiver.Flush(_ => throw new InvalidOperationException("A pre-spawn root was acknowledged."));
        scheduler.CompleteSend(send);

        var publisher = new GameStatePublisher(new(_db), _ => 42, 11, 22);
        Apply(replica, publisher.Capture(Scene()));
        now += TimeSpan.FromSeconds(1);
        producer.Capture(11, 22, 5, turn, MotionRelevance.Controlled, 5);
        producer.Pump(5, 5);
        Assert.True(scheduler.TryAdmit(out send));
        Assert.True(receiver.Apply(replica, send!.Payload));
        receiver.Flush(ack => { producer.AcknowledgeMotion(ack); return true; });
        scheduler.CompleteSend(send);
        now += TimeSpan.FromSeconds(2);
        Assert.Equal(MotionPumpOutcome.Idle, producer.Pump(5, 5));
        producer.Capture(11, 22, 6, turn with { Revision = 3, Yaw = 2 }, MotionRelevance.Controlled, 6);
        producer.Pump(6, 6);
        Assert.True(scheduler.TryAdmit(out send));
        Assert.True(receiver.Apply(replica, send!.Payload));
        scheduler.CompleteSend(send);
    }

    static PlayerWorldView Details(PlayerWorldView view, int step)
    {
        var actor = view.Snapshot.Characters.Single();
        var item = actor.ItemGrid!.Items.Single();
        var items = Enumerable.Range(0, 100).Select(i => item with
        {
            Index = i, X = i % 10, Y = i / 10, Quantity = i == 7 ? 5 + step : 5,
            Name = $"item-{i}", ReferenceStamp = (ulong)(1 + i)
        }).ToArray();
        var stats = Enumerable.Range(0, 32).Select(i => new HudStatLine($"skill-{i}", i == 17 ? i + step : i, i)).ToArray();
        var parts = Enumerable.Range(0, 7).Select(i => new HealthPartView($"part-{i}", $"arm-{i}", i == 1 ? 90 - step : 90, 0, 0, 0, 100, false)).ToArray();
        actor = actor with
        {
            Hud = new(100 - step, 125, 0, .1f, stats),
            HealthParts = parts,
            ItemGrid = actor.ItemGrid with { Items = items, Revision = (ulong)(step + 9) }
        };
        return view with { Publication = (ulong)(step + 1), Snapshot = view.Snapshot with { Characters = [actor] } };
    }

    [Fact]
    public void ChangingDetailsRoundTripThroughTheRecipientCodec()
    {
        var view = Scene();
        var codec = new WorldViewCodec(_db);
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var replica = new GameStateReplica(codec, 11, 22);
        var baseline = publisher.Capture(Details(view, 0));
        Apply(replica, baseline);
        long bytes = 0;
        for (int step = 1; step <= 10; step++)
        {
            var current = Details(view, step);
            var update = publisher.Capture(current);
            Apply(replica, update);
            Assert.Equal(codec.Encode(current), codec.Encode(replica.View!));
            bytes += update.ImmediateInventory ? update.Frames.Single().Length : GameViewProtocol.Pack(update.Frames).Length;
            if (step == 1) output.WriteLine($"Health={update.ComponentBytes[2040]}, HUD={update.ComponentBytes[2070]}, grid={update.ComponentBytes[2071]}");
        }
        output.WriteLine($"Ten detail updates: {bytes} application bytes");
        Assert.True(bytes < baseline.ComponentBytes[2071] / 4);
    }

    [Fact]
    public void LatestDetailPatchCanPrecedeItsBaselineAndSkipIntermediateUpdates()
    {
        var view = Scene();
        var codec = new WorldViewCodec(_db);
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var replica = new GameStateReplica(codec, 11, 22);
        var baseline = publisher.Capture(Details(view, 0));
        var older = publisher.Capture(Details(view, 1));
        var latest = Details(view, 2);
        var newer = publisher.Capture(latest);
        Assert.True(newer.ImmediateInventory);
        Apply(replica, newer);
        Apply(replica, baseline);
        Apply(replica, older);
        Apply(replica, newer);
        Assert.Equal(codec.Encode(latest), codec.Encode(replica.View!));

        var closed = view with { Publication = 4 };
        Apply(replica, publisher.Capture(closed));
        Apply(replica, newer);
        Assert.Equal(codec.Encode(closed), codec.Encode(replica.View!));
    }

    [Fact]
    public void BulkDoesNotDependOnAnUnacknowledgedInventoryFrame()
    {
        var view = Scene();
        var codec = new WorldViewCodec(_db);
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var replica = new GameStateReplica(codec, 11, 22);
        Apply(replica, publisher.Capture(view));
        var opened = Details(view, 1);
        var inventory = publisher.Capture(opened);
        Assert.True(inventory.ImmediateInventory);
        var updated = Details(view, 2);
        var actor = updated.Snapshot.Characters[0] with { ItemGrid = opened.Snapshot.Characters[0].ItemGrid };
        var next = updated with { Snapshot = updated.Snapshot with { Characters = [actor] } };
        var bulk = publisher.Capture(next);
        Assert.False(bulk.ImmediateInventory);
        Apply(replica, bulk);
        Apply(replica, inventory);
        Assert.Equal(codec.Encode(next), codec.Encode(replica.View!));
    }

    [Fact]
    public void ShorterAndReorderedListsRestoreAgainstTheSameFullPanel()
    {
        var view = Scene();
        var codec = new WorldViewCodec(_db);
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var replica = new GameStateReplica(codec, 11, 22);
        var initial = Details(view, 0);
        Apply(replica, publisher.Capture(initial));
        var actor = initial.Snapshot.Characters[0];
        var grid = actor.ItemGrid!;
        var moved = grid.Items.ToArray();
        (moved[0], moved[99]) = (moved[99], moved[0]);
        var steps = new[] { grid.Items.Take(99).ToArray(), moved, grid.Items.ToArray() };
        for (int step = 0; step < steps.Length; step++)
        {
            var next = actor with { ItemGrid = grid with { Items = steps[step], Revision = (ulong)step + 10 } };
            var current = initial with { Publication = (ulong)step + 2, Snapshot = initial.Snapshot with { Characters = [next] } };
            Apply(replica, publisher.Capture(current));
            Assert.Equal(codec.Encode(current), codec.Encode(replica.View!));
        }
    }

    [Fact]
    public void WrongPanelBasisFailsClosed()
    {
        var view = Scene();
        var codec = new WorldViewCodec(_db);
        var publisher = new GameStatePublisher(codec, _ => 42, 11, 22);
        var replica = new GameStateReplica(codec, 11, 22);
        var other = new GameStatePublisher(codec, _ => 42, 11, 22);
        var wrong = Details(view, 0);
        var actor = wrong.Snapshot.Characters[0];
        var changed = actor with { Hud = actor.Hud! with { BloodCapacity = 175 } };
        Apply(replica, other.Capture(wrong with { Snapshot = wrong.Snapshot with { Characters = [changed] } }));
        publisher.Capture(Details(view, 0));
        var delta = publisher.Capture(Details(view, 1));
        Assert.Throws<InvalidDataException>(() => Apply(replica, delta));
        Assert.Null(replica.View);
    }
}
