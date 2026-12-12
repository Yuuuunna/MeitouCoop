using System.Numerics;
using Meitou.Game.Host;
using Meitou.Simulation.Session;
using Meitou.Game;
using Meitou.Networking;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;

namespace Meitou.Tests.Engine;

public partial class SecureServerTests
{
    [Fact]
    public async Task EarlyRemotePublicationDoesNotAdvanceThePresentationTimelineWithoutElapsedTime()
    {
        await using var scene = new Scene(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token; var actor = scene.Actors[0];
        await using var connection = await ConnectRemote(scene, actor.Credential, token);
        await using var session = new RemotePlayerSession(connection, (_, _) => 300);
        connection.RequestEntry(actor.Grant.Entity);
        await PumpPlayer(session, () => session.CanControl, token);
        async Task PublishPosition(float x)
        {
            long tick = await scene.Loop.InvokeAsync(() =>
            {
                var table = scene.Runtime.World.Characters;
                table.BeginTick(); table.Next[actor.Role.Slot].Position = new(x, 300, 0); table.EndTick();
                scene.Runtime.Step();
                return scene.Runtime.World.Tick;
            }, token);
            // Domain ticks and motion arrive on independent lanes; wait for this position as well as its tick.
            await WaitRemote(connection, s => s.View is { } view && view.Snapshot.Tick >= tick
                && view.Snapshot.Characters.Any(c => c.Id == actor.Role && c.Position.X == x), token);
        }
        await PublishPosition(10); session.Advance(0);
        // Both publications arrive without presentation time advancing: the first endpoint has
        // not been drawn yet, so a second publication must not move the displayed actor to x=10.
        var shown = Vector3.Lerp(session.PreviousSnapshot.Characters.Single(c => c.Id == actor.Role).Position,
            session.CurrentSnapshot.Characters.Single(c => c.Id == actor.Role).Position, session.SimulationAlpha);
        double shownTick = session.PresentationTick;
        await PublishPosition(20); session.Advance(0);
        Assert.Equal(shown, session.CurrentSnapshot.Characters.Single(c => c.Id == actor.Role).Position);
        Assert.Equal(shownTick, session.PresentationTick);
        Assert.Equal(20, connection.State.View!.Snapshot.Characters.Single(c => c.Id == actor.Role).Position.X);
    }

    [Fact, Bench]
    public async Task ReadingDisplayedStateDoesNotWaitForLargeSnapshotDecoding()
    {
        await using var scene = new Scene(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token; var actor = scene.Actors[0];
        await scene.Loop.InvokeAsync(() =>
        {
            for (int i = 0; i < 400; i++)
                scene.Runtime.World.Characters.Spawn(new CharacterHot { Position = new(1, 300, 0) },
                    new CharacterCold { Faction = actor.Grant.Faction, Name = "Nearby NPC " + i }, 0);
        }, token);
        await using var connection = await ConnectRemote(scene, actor.Credential, token);
        connection.RequestEntry(actor.Grant.Entity);
        await WaitRemote(connection, s => s.CanControl, token);
        Assert.True(connection.State.View!.Snapshot.Characters.Count >= 400);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double longest = 0;
        int samples = 0;
        while (clock.Elapsed.TotalSeconds < 3)
        {
            long before = System.Diagnostics.Stopwatch.GetTimestamp();
            var state = connection.State;
            longest = Math.Max(longest, System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMilliseconds);
            Assert.Null(state.Disconnection); Assert.NotNull(state.View);
            samples++;
            await Task.Delay(1, token);
        }
        Assert.True(samples > 100);
        Assert.True(longest < 50, $"Reading displayed state blocked for {longest:F1} ms while decoding snapshots.");
    }

    [Fact]
    public async Task CommonRemoteLoopUsesServerClockWithoutResettingAnimationTimeOrAcceptingLocalPause()
    {
        await using var scene = new Scene(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token; var actor = scene.Actors[0];
        await using var connection = await ConnectRemote(scene, actor.Credential, token);
        await using var remote = new RemotePlayerSession(connection, (_, _) => 300, tickRate: 60);
        IClientSession client = remote;
        connection.RequestEntry(actor.Grant.Entity);
        await PumpPlayer(remote, () => remote.CanControl, token);
        Assert.Equal(60, client.Ticks.TickRate); Assert.True(client.IsPaused);
        await scene.Loop.InvokeAsync(() => scene.Runtime.Speed = 1, token);
        await PumpPlayer(remote, () => remote.CurrentSnapshot.Tick > 0 && remote.TimeScale == 1 && remote.Clock.GameSeconds > 0, token);
        double animationTime = client.Clock.GameSeconds;
        client.Bindings.Set(Meitou.Game.Host.Input.InputAction.Pause, Meitou.Game.Host.Input.Key.Space);
        client.Input.SetKey(Meitou.Game.Host.Input.Key.Space, true);
        Assert.True(client.Tick().Pressed(Meitou.Game.Host.Input.InputAction.Pause));
        Assert.Equal(1, await scene.Loop.InvokeAsync(() => scene.Runtime.Speed, token));
        client.SetModalPause(true);
        Assert.False(client.IsPaused);
        await scene.Loop.InvokeAsync(() => scene.Runtime.Speed = 0, token);
        await PumpPlayer(remote, () => client.IsPaused, token);
        Assert.True(client.Clock.GameSeconds >= animationTime);
        double stopped = client.Clock.GameSeconds;
        ulong publication = connection.State.View!.Publication;
        await PumpPlayer(remote, () => connection.State.View?.Publication > publication, token);
        Assert.Equal(stopped, client.Clock.GameSeconds, 8);
        client.Advance(10);
        Assert.Equal(stopped, client.Clock.GameSeconds, 8);
        Assert.InRange(client.PresentationTick, 0, connection.State.View!.Snapshot.Tick);
        Assert.Equal(Math.Max(0, stopped - Math.Max(0, client.CurrentSnapshot.Tick - client.PresentationTick) / SimulationClock.TickRate), client.PresentationSeconds, 8);
    }

    static async Task RefreshBaseline(RemotePlayerSession session, CancellationToken token)
    {
        ulong epoch = session.Connection.ViewEpoch;
        session.Connection.RequestBaseline();
        await PumpPlayer(session, () => session.Connection.ViewEpoch > epoch && session.Connection.State.CanControl, token);
    }

    static async Task PumpPlayer(RemotePlayerSession session, Func<bool> done, CancellationToken token)
    {
        while (true)
        {
            session.Advance(.01);
            if (done()) { session.Advance(0); return; }
            Assert.Null(session.Connection.State.Disconnection);
            await Task.Delay(10, token);
        }
    }

    /// <summary>
    /// A queued action makes no success sound before its result, a stale item never sounds, and disconnect returns the lifted stack.
    /// </summary>
    [Fact]
    public async Task CursorFeedbackAndReconnectRespectTheAuthoritativeItem()
    {
        await using var scene = new Scene(healthy: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var actor = scene.Actors[0];
        await using var session = new RemotePlayerSession(await ConnectRemote(scene, actor.Credential, token), (_, _) => 300);
        session.Connection.RequestEntry(actor.Grant.Entity);
        await PumpPlayer(session, () => session.CanControl, token);
        var ui = new PlayerInterface(session, (_, _) => 300, c => c.Position) { FaithfulScreens = new(new()) };
        ui.Select([actor.Role], false);
        InventoryView? Grid(RemotePlayerSession current) => current.CurrentSnapshot.Characters.Single(c => c.Id == actor.Role).ItemGrid;
        await PumpPlayer(session, () => session.PendingCommands == 0 && Grid(session) is { Revision: > 0 }, token);
        var grid = Grid(session)!;
        var original = Assert.Single(grid.Items);
        long serial = session.CurrentSnapshot.HeldSerial;
        var lift = new LiftItem(actor.Role, ItemOwner.Of(actor.Role), InventoryItemToken.Of(original), 1)
        {
            Tick = session.CommandTick, Serial = serial + 1, ExpectedHeldSerial = serial, InventoryRevision = grid.Revision,
        };
        int sounds = 0;
        ui.Say(lift with { InventoryRevision = 0 }, () => sounds++);
        await PumpPlayer(session, () => session.PendingCommands == 0, token);
        Assert.Equal(ItemOutcome.Changed, session.LastCompletion!.Receipt!.Item!.Outcome);
        Assert.Equal(0, sounds);

        ui.Say(lift, () => sounds++);
        Assert.Equal(0, sounds);
        await PumpPlayer(session, () => session.PendingCommands == 0 && session.CurrentSnapshot.Held is not null, token);
        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), session.LastCompletion!.Receipt!.Item);
        Assert.Equal(1, sounds);
        await session.Connection.DisposeAsync();

        await using var back = new RemotePlayerSession(await ConnectRemote(scene, actor.Credential, token), (_, _) => 300);
        back.Connection.RequestEntry(actor.Grant.Entity);
        await PumpPlayer(back, () => back.CanControl, token);
        back.Submit(new SelectCommand([actor.Role]) { Tick = back.CommandTick });
        await PumpPlayer(back, () => back.PendingCommands == 0 && Grid(back) is { Revision: > 0 }, token);
        Assert.Null(back.CurrentSnapshot.Held);
        Assert.Equal(original.Quantity, Grid(back)!.Items.Where(i => i.Record == original.Record).Sum(i => i.Quantity));
    }

    [Fact]
    public async Task GraphicalSessionAdapterUsesRealRemoteViewsLocalSelectionAndRevisionBoundCommands()
    {
        await using var scene = new Scene(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token; var actor = scene.Actors[0]; var other = scene.Actors[1];
        await scene.Loop.InvokeAsync(() => scene.Runtime.World.Players.SetMembership(actor.Player, other.Grant.Faction, FactionPermission.ReadFunds), token);
        await using var connection = await ConnectRemote(scene, actor.Credential, token);
        await using var session = new RemotePlayerSession(connection, (_, _) => 300);
        var ui = new PlayerInterface(session, (_, _) => 300, c => c.Position);
        Assert.False(session.CanControl); Assert.Empty(session.CurrentSnapshot.Characters);
        connection.RequestEntry(actor.Grant.Entity);
        await PumpPlayer(session, () => session.CanControl, token);
        Assert.Equal(100, session.Money); Assert.Equal(0, session.TimeScale);
        Assert.False(session.CanChangeSpeed); Assert.False(session.CanSaveWorld);
        session.SelectFaction(other.Grant.Faction); Assert.Equal(200, session.Money);
        ui.Select([actor.Role], false);
        Assert.Equal(actor.Role, Assert.Single(session.CurrentSnapshot.Characters, c => c.Selected).Id);
        Assert.Equal(actor.Grant.Faction, session.ActiveFaction); Assert.Equal(100, session.Money);
        await PumpPlayer(session, () => session.PendingCommands == 0, token);
        Assert.Equal(AuthorityStatus.Evaluated, session.LastCompletion!.Receipt!.Status);
        ulong selectionRequest = session.LastCompletion.Request;
        await scene.Loop.InvokeAsync(() => scene.Runtime.World.Players.Find(actor.Player)!.State.Selection.Clear(), token);
        var before = session.CurrentSnapshot.Characters.Single(c => c.Id == actor.Role).Position;
        ui.Move(before + new Vector3(50, 0, 0), false);
        await PumpPlayer(session, () => session.PendingCommands == 0, token);
        Assert.True(session.LastCompletion!.Request > selectionRequest);
        Assert.Equal(AuthorityStatus.Evaluated, session.LastCompletion.Receipt!.Status);
        session.Advance(10); // no local world or movement prediction
        Assert.Equal(before, session.CurrentSnapshot.Characters.Single(c => c.Id == actor.Role).Position);
        Assert.Equal(0, await scene.Loop.InvokeAsync(() => scene.Runtime.World.Tick, token));
        ui.Select([other.Role], false);
        Assert.NotNull(session.LastCompletion.Error); Assert.Equal(0, session.PendingCommands);
        Assert.Equal(actor.Role, Assert.Single(session.CurrentSnapshot.Characters, c => c.Selected).Id);
        session.SetModalPause(true);
        Assert.Equal(0, await scene.Loop.InvokeAsync(() => scene.Runtime.Speed, token));
        await connection.DisposeAsync(); session.Advance(0);
        Assert.False(session.CanControl); Assert.Null(session.Money);
        Assert.Empty(session.CurrentSnapshot.Characters); Assert.Empty(session.PreviousSnapshot.Characters);
    }

    [Fact]
    public async Task RemotePresentationClearsRevokedPrivateDetailsFromBothRenderingSnapshots()
    {
        await using var scene = new Scene(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token; var actor = scene.Actors[0];
        await using var connection = await ConnectRemote(scene, actor.Credential, token);
        await using var session = new RemotePlayerSession(connection, (_, _) => 300);
        connection.RequestEntry(actor.Grant.Entity);
        await PumpPlayer(session, () => session.CanControl, token);
        Assert.NotNull(session.CurrentSnapshot.Characters.Single(c => c.Id == actor.Role).ItemGrid);
        await scene.Loop.InvokeAsync(() => scene.Runtime.World.Players.RemoveMembership(actor.Player, actor.Grant.Faction), token);
        await PumpPlayer(session, () => session.CurrentSnapshot.Characters.Count == 0, token);
        Assert.Empty(session.PreviousSnapshot.Characters); Assert.Null(session.Money);
        Assert.False(session.CanControl);
    }
}
