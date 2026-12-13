using System.Diagnostics;
using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.World;
using Meitou.Game.Host;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Tests.Simulation;

namespace Meitou.Tests.Engine;

/// <summary>
/// Two production QUIC clients exercise a shared chest with synthetic content and measure the displayed grids.
/// </summary>
[Collection("LatencyTrace")]
public sealed class ContainerNetworkBench(ITestOutputHelper output)
{
    /// <summary>
    /// The unowned chest within reach of both authenticated roles.
    /// </summary>
    const string Chest = "network-bench-chest";

    /// <summary>
    /// A multi-unit stack and its starting quantity for continuous one-unit inputs.
    /// </summary>
    const string Stack = "network-bench-stack";

    /// <summary>
    /// Available units before the stack is depleted by the click burst.
    /// </summary>
    const int StackUnits = 4;

    /// <summary>
    /// A second profile starts with a filled 16 by 16 chest, exercising the large-publication path.
    /// </summary>
    const int LargeSide = 16;

    /// <summary>
    /// Distinct single-unit stacks for paired transfers, same-item contention, and the click burst.
    /// </summary>
    static readonly string[] Stock = Enumerable.Range(0, 9).Select(i => $"network-bench-item-{i}").ToArray();

    /// <summary>
    /// Repeats concurrent open, take, deposit, and close using fresh private window sessions.
    /// </summary>
    [Theory, Slow, Bench]
    [InlineData(0, 8)]
    [InlineData(100, 8)]
    [InlineData(250, 8)]
    [InlineData(0, LargeSide)]
    [InlineData(100, LargeSide)]
    [InlineData(250, LargeSide)]
    public async Task TwoQuicPlayersMeasureSharedContainerGrids(int rttMilliseconds, int side)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var scene = new SecureServerTests.Scene(production: true, data: CreateData(side), healthy: true);
        var stock = await scene.Loop.InvokeAsync(() => FillChest(scene, side), token);
        var options = NativeFixture.Options(scene.Certificate);

        try
        {
            await using var firstPath = new DelayedUdpRelay(scene.Server.Endpoint, rttMilliseconds);
            await using var secondPath = new DelayedUdpRelay(scene.Server.Endpoint, rttMilliseconds);
            await using var first = await Connect(scene, firstPath, 0, options, token);
            await using var second = await Connect(scene, secondPath, 1, options, token);
            using var run = new Workload([new(first, firstPath), new(second, secondPath)], token, output, side);

            await run.Execute(rttMilliseconds);
            await scene.Loop.InvokeAsync(() => VerifyItems(scene, stock, side), token);
        }
        finally
        {
            File.Delete(options.CaFile);
        }
    }

    /// <summary>
    /// Loads a physical chest with deterministic grid cells and no original game assets.
    /// </summary>
    static PopulationData CreateData(int side)
    {
        var house = SyntheticTown.Rec("network-bench-house", FcsRecordType.Building, "Bench House");
        var chest = SyntheticTown.Rec("network-bench-storage", FcsRecordType.Building, "Bench Chest");
        chest.Bools["has inventory"] = true;
        var stack = SyntheticTown.Rec(Stack, FcsRecordType.Item, "Bench Stack");
        stack.Ints["stackable"] = StackUnits;
        var records = Stock.Select(id => SyntheticTown.Rec(id, FcsRecordType.Item, id));
        var db = SyntheticTown.Database(items: true, extra: [house, chest, stack, .. records]);
        var at = new Vector3(10, 300, 0);
        var building = new TownBuilding("network-bench-home", house.StringId, house.Name, at, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(at.X, at.Z),
            CanHouse = true,
            Furnished = true,
            Fixtures = [new TownFixture(Chest, chest.StringId, false, at, 0) { StorageWidth = side, StorageHeight = side }],
        };
        return PopulationData.Create(db, [new TownPlacement("network-bench-town", "30-t", at, null)],
            buildings: new Dictionary<string, List<TownBuilding>> { ["network-bench-town"] = [building] });
    }

    /// <summary>
    /// Seeds the server at an owner boundary and starts the world clock for the measured gameplay.
    /// </summary>
    static Inventory FillChest(SecureServerTests.Scene scene, int side)
    {
        var world = scene.Runtime.World;
        world.Fixtures.RegisterSite(world, scene.Data, 0);
        var chest = world.Fixtures.Find(Chest)!;
        chest.Owner = -1;
        var stock = chest.Contents!;
        foreach (string record in Stock)
            Assert.True(stock.Add(scene.Data.Items.Create(record)!));
        Assert.True(stock.Add(scene.Data.Items.Create(Stack, StackUnits)!));

        if (side == LargeSide)
        {
            for (int i = stock.Items.Count; i < side * side; i++)
                stock.Items.Add(new ItemInstance { Record = "70-t", Name = "Ration", X = i % side, Y = i / side, StackLimit = 1 });
        }

        scene.Runtime.Speed = 1;
        return stock;
    }

    /// <summary>
    /// Enters the existing role through the production client and explicitly selects QUIC.
    /// </summary>
    static async Task<RemotePlayerSession> Connect(SecureServerTests.Scene scene, DelayedUdpRelay path, int player,
        QuicGameTransportOptions options, CancellationToken token)
    {
        var actor = scene.Actors[player];
        var account = actor.Credential;
        var connection = await RemoteGameSession.ConnectAsync("127.0.0.1", path.Endpoint.Port, SecureServerTests.Hello(),
            new(account.Account, account.Token), new(scene.Data.Db), token, transportOptions: options, mode: GameTransportMode.Quic);
        connection.RequestEntry(actor.Grant.Entity);
        return new(connection, (_, _) => 300);
    }

    /// <summary>
    /// Accounts for every original unit once in authority storage and the two recipient inventories.
    /// </summary>
    static void VerifyItems(SecureServerTests.Scene scene, Inventory stock, int side)
    {
        var world = scene.Runtime.World;
        var first = world.Characters.Cold(scene.Actors[0].Role.Slot)!.Inventory!;
        var second = world.Characters.Cold(scene.Actors[1].Role.Slot)!.Inventory!;
        Assert.Equal(Stock[..3], Records(stock));
        Assert.Equal(side == LargeSide ? side * side - Stock.Length - 1 : 0, stock.Items.Count(i => i.Record == "70-t"));
        Assert.Equal(new[] { Stock[3], Stock[5], Stock[7] }, Records(first));
        Assert.Equal(new[] { Stock[4], Stock[6], Stock[8] }, Records(second));
        Assert.Equal(StackUnits, first.All().Where(item => item.Record == Stack).Sum(item => item.Quantity));
        Assert.DoesNotContain(stock.All(), item => item.Record == Stack);
        Assert.DoesNotContain(second.All(), item => item.Record == Stack);

        static string[] Records(Inventory inventory) => inventory.All()
            .Where(i => Stock.Contains(i.Record))
            .SelectMany(i => Enumerable.Repeat(i.Record, i.Quantity))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// Counts the selected record in a visible grid; an absent grid cannot satisfy an expected quantity.
    /// </summary>
    static int Units(InventoryView? grid, string record) => grid?.Items.Where(i => i.Record == record).Sum(i => i.Quantity) ?? -1;

    /// <summary>
    /// A click's server receipt and the first frame showing its expected result in both displayed grids.
    /// </summary>
    sealed class Click(string verb, bool transfer, Func<bool> visible)
    {
        /// <summary>
        /// Operation name for grouping latency and failure counts.
        /// </summary>
        public string Verb => verb;

        /// <summary>
        /// The monotonic time just before submitting the command.
        /// </summary>
        readonly long _started = Stopwatch.GetTimestamp();

        /// <summary>
        /// The response delivered by the client adapter, if it has arrived.
        /// </summary>
        public RemoteCommandCompletion? Completion { get; set; }

        /// <summary>
        /// First matching frame, which can arrive before the command receipt.
        /// </summary>
        public double? GridMilliseconds { get; private set; }

        /// <summary>
        /// The request or matching displayed grid exceeded the observation deadline.
        /// </summary>
        public bool TimedOut { get; set; }

        /// <summary>
        /// Verdict of an evaluated transfer command.
        /// </summary>
        public ItemOutcome? Outcome => Completion?.Receipt?.Item?.Outcome;

        /// <summary>
        /// Refusals settle on receipt; successful mutations must also reach the displayed grid.
        /// </summary>
        public bool Finished => Completion is not null && (!Accepted || GridMilliseconds.HasValue);

        /// <summary>
        /// Whether the command succeeded and must have a visible result.
        /// </summary>
        public bool Accepted => Completion?.Receipt?.Status == AuthorityStatus.Evaluated && (!transfer || Outcome == ItemOutcome.Moved);

        /// <summary>
        /// Examines the current frame once, independently of transport reply ordering.
        /// </summary>
        public void Observe()
        {
            if (!GridMilliseconds.HasValue && visible()) GridMilliseconds = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        }
    }

    /// <summary>
    /// A real client adapter with the pending command IDs and the grids it presents.
    /// </summary>
    sealed class Peer
    {
        /// <summary>
        /// Local adapter and its dedicated relay.
        /// </summary>
        public readonly RemotePlayerSession Session;

        /// <summary>
        /// Packet counters and failure state for this client.
        /// </summary>
        public readonly DelayedUdpRelay Path;

        /// <summary>
        /// Requests submitted by the adapter, indexed by their wire correlation ID.
        /// </summary>
        readonly Dictionary<ulong, Click> _pending = [];

        /// <summary>
        /// Last command issued by this single test driver.
        /// </summary>
        ulong _request;

        /// <summary>
        /// The adapter is the sole sender for this authenticated client.
        /// </summary>
        public Peer(RemotePlayerSession session, DelayedUdpRelay path)
        {
            Session = session;
            Path = path;
            _request = session.Connection.State.Admission.State.CommandHighWater;
            session.CommandCompleted += Complete;
        }

        /// <summary>
        /// The role ID as published to this recipient.
        /// </summary>
        public CharacterId Role => Session.Connection.State.View!.Roles.Single(r => r.Available && !r.Dead).Character;

        /// <summary>
        /// The chest's private window in the displayed frame.
        /// </summary>
        public MachineSnapshot? Window => Session.CurrentSnapshot.Machines.SingleOrDefault(m => m.IsContainer && m.Site == Chest);

        /// <summary>
        /// The controlled role's displayed inventory.
        /// </summary>
        public InventoryView? Bag => Session.CurrentSnapshot.Characters.SingleOrDefault(c => c.Id == Role)?.ItemGrid;

        /// <summary>
        /// Issues one UI intent and begins measuring its visible result.
        /// </summary>
        public Click Submit(string verb, SimCommand command, Func<bool> visible)
        {
            var click = new Click(verb, command is StorageTransferCommand or HeldCommand, visible);
            _pending.Add(checked(++_request), click);
            Session.Submit(command with { Tick = Session.CommandTick });
            return click;
        }

        /// <summary>
        /// Associates a receipt or transport failure with its original input.
        /// </summary>
        void Complete(RemoteCommandCompletion completion)
        {
            if (!_pending.Remove(completion.Request, out var click))
                throw new InvalidOperationException("Uncorrelated container benchmark command.", completion.Error);

            click.Completion = completion;
        }
    }

    /// <summary>
    /// Drives both adapters in one frame loop, sampling presentation as they receive server updates.
    /// </summary>
    sealed class Workload(Peer[] peers, CancellationToken token, ITestOutputHelper output, int side) : IDisposable
    {
        /// <summary>
        /// Simulated client frame cadence, applied equally to all link profiles.
        /// </summary>
        readonly PeriodicTimer _frames = new(TimeSpan.FromMilliseconds(10));

        /// <summary>
        /// All measured inputs for the current RTT profile.
        /// </summary>
        readonly List<Click> _all = [];

        /// <summary>
        /// Previous client presentation frame time.
        /// </summary>
        long _previousFrame = Stopwatch.GetTimestamp();

        /// <summary>
        /// Measures repeated use and concurrent clicks through the same two authenticated connections.
        /// </summary>
        public async Task Execute(int rttMilliseconds)
        {
            await PumpUntil(() => peers.All(p => p.Session.CanControl), token);
            await Settle(peers.Select(p => p.Submit("select", new SelectCommand([p.Role]) { Tick = 0 }, () => p.Bag is { Revision: > 0 })).ToArray());
            _all.Clear();

            var before = peers.Select(p => p.Path.Bytes).ToArray();
            double peakPlayerMean;
            var clock = Stopwatch.StartNew();
            try
            {
                for (int round = 0; round < 6; round++) await Round();

                await Open();
                await SingleItemRace();
                var freed = peers[0].Window!.Storage!.Items.Single(i => i.Record == Stock[3]);
                await RapidClicks();
                await RapidStackClicks();
                await DragInOneFrame(freed);
                await Close();
            }
            finally
            {
                peakPlayerMean = Report(rttMilliseconds, before, clock.Elapsed.TotalSeconds);
            }

            Assert.True(peakPlayerMean <= NativeFixture.TargetKilobytesPerSecond,
                $"Per-player container mean {peakPlayerMean:F2} KB/s exceeds {NativeFixture.TargetKilobytesPerSecond} KB/s.");
            foreach (var peer in peers)
            {
                double actualRtt = peer.Session.Connection.TransportStatistics.RttMicroseconds / 1000.0;
                Assert.True(actualRtt >= rttMilliseconds * 0.8, $"Observed QUIC RTT {actualRtt:F1} ms is below the injected {rttMilliseconds} ms profile.");
            }
        }

        /// <summary>
        /// Sends both cursor commands from one displayed frame. The final placement must be visible to both participants.
        /// </summary>
        async Task DragInOneFrame(InventoryItemView freed)
        {
            var peer = peers[0];
            var window = peer.Window!;
            var item = window.Storage!.Items.Single(i => i.Record == Stock[0]);
            long serial = peer.Session.CurrentSnapshot.HeldSerial;
            var owner = ItemOwner.AtSite(Chest);
            var lift = new LiftItem(peer.Role, owner, InventoryItemToken.Of(item), 1)
            {
                Tick = 0, Serial = serial + 1, ExpectedHeldSerial = serial, InventoryRevision = window.StorageRevision,
                ContainerSessionId = window.ContainerSessionId,
            };
            var drop = new PlaceHeld(owner, "main", freed.X, freed.Y)
            {
                Tick = 0, Serial = serial + 2, ExpectedHeldSerial = serial + 1, HolderActor = peer.Role,
                DestinationRevision = window.StorageRevision, ContainerSessionId = window.ContainerSessionId,
            };
            bool Placed(Peer p) => p.Window?.Storage?.Items.Any(i => i.Record == item.Record && i.X == freed.X && i.Y == freed.Y) == true;
            bool Settled() => peer.Session.CurrentSnapshot.HeldSerial == drop.Serial && peer.Session.CurrentSnapshot.Held is null && Placed(peer);
            await SettleMoved([peer.Submit("drag start", lift, Settled), peer.Submit("drag end", drop, Settled)]);
            await PumpUntil(() => peers.All(Placed), token);
        }

        /// <summary>
        /// Same-window activity on distinct items starts from the same shared storage revision.
        /// </summary>
        async Task Round()
        {
            await Open();
            Assert.Equal(peers[0].Window!.StorageRevision, peers[1].Window!.StorageRevision);
            await SettleMoved([Transfer(peers[0], Stock[0], true), Transfer(peers[1], Stock[1], true)]);
            await PumpUntil(() => peers.All(p => Units(p.Window?.Storage, Stock[0]) == 0 && Units(p.Window?.Storage, Stock[1]) == 0), token);
            Assert.Equal(peers[0].Window!.StorageRevision, peers[1].Window!.StorageRevision);
            await SettleMoved([Transfer(peers[0], Stock[0], false), Transfer(peers[1], Stock[1], false)]);
            await PumpUntil(() => peers.All(p => Units(p.Window?.Storage, Stock[0]) == 1 && Units(p.Window?.Storage, Stock[1]) == 1), token);
            await Close();
        }

        /// <summary>
        /// Two legitimate owners contend for the same physical unit; the losing request is explicitly refused.
        /// </summary>
        async Task SingleItemRace()
        {
            string record = Stock[2];
            Click[] clicks = peers.Select(p => Transfer(p, record, true, "same item")).ToArray();
            await Settle(clicks);
            var moved = Assert.Single(clicks, c => c.Outcome == ItemOutcome.Moved);
            Assert.Equal(1, moved.Completion!.Receipt!.Item!.Units);
            var changed = Assert.Single(clicks, c => c.Outcome == ItemOutcome.Changed);
            Assert.Equal(0, changed.Completion!.Receipt!.Item!.Units);
            var winner = peers[Array.IndexOf(clicks, moved)];
            var loser = peers[Array.IndexOf(clicks, changed)];
            await PumpUntil(() => Units(loser.Window?.Storage, record) == 0 && Units(loser.Bag, record) == 0, token);
            await SettleMoved([Transfer(winner, record, false)]);
        }

        /// <summary>
        /// Rapid inputs target both distinct items and duplicate observations, without advancing either UI between presses.
        /// </summary>
        async Task RapidClicks()
        {
            var unique = Stock[3..].Select((record, i) => Transfer(peers[i % 2], record, true, "rapid items")).ToArray();
            var repeated = Enumerable.Range(0, 6).Select(i => Transfer(peers[i % 2], Stock[7 + i % 2], true, "rapid repeats")).ToArray();
            await Settle([.. unique, .. repeated]);
            AssertMoved(unique);
            Assert.All(repeated, click =>
            {
                Assert.Equal(ItemOutcome.Changed, click.Outcome);
                Assert.Equal(0, click.Completion!.Receipt!.Item!.Units);
            });
        }

        /// <summary>
        /// Repeated presses on a displayed stack move one unit each until its authority inventory is empty.
        /// </summary>
        async Task RapidStackClicks()
        {
            var peer = peers[0];
            var clicks = Enumerable.Range(1, StackUnits + 2).Select(moved =>
                Transfer(peer, Stack, true, "rapid stack", () => StackPresented(peer, moved))).ToArray();
            await Settle(clicks);
            AssertMoved(clicks[..StackUnits]);
            Assert.All(clicks[StackUnits..], click =>
            {
                Assert.Equal(ItemOutcome.Changed, click.Outcome);
                Assert.Equal(0, click.Completion!.Receipt!.Item!.Units);
            });
        }

        /// <summary>
        /// Accepts cumulative presentation when multiple server transfers share a publication.
        /// </summary>
        static bool StackPresented(Peer peer, int moved)
        {
            int bag = Units(peer.Bag, Stack);
            int storage = Units(peer.Window?.Storage, Stack);
            return bag >= moved && storage >= 0 && bag + storage == StackUnits;
        }

        /// <summary>
        /// Matches the current opener, session, storage revision, and visible grids before timing an open as ready.
        /// </summary>
        async Task Open()
        {
            var clicks = peers.Select(p => p.Submit("open", new OpenContainerOrder([p.Role], Chest) { Tick = 0 }, () =>
                p.Session.CurrentSnapshot.ContainerOpener == p.Role && p.Bag is { Revision: > 0 }
                && p.Window is { Storage: { } grid, ContainerSessionId: > 0, StorageRevision: > 0 } window && grid.Width == side && grid.Height == side
                && window.ContainerOpener == p.Role)).ToArray();
            await Settle(clicks);
            Assert.All(clicks, click => Assert.True(click.Accepted));
            Assert.NotEqual(peers[0].Window!.ContainerSessionId, peers[1].Window!.ContainerSessionId);
        }

        /// <summary>
        /// Retires both private windows before the next round opens new sessions.
        /// </summary>
        async Task Close()
        {
            var clicks = peers.Select(p => p.Submit("close", new CloseContainer { Tick = 0, SessionId = p.Window!.ContainerSessionId },
                () => p.Window is null && p.Session.CurrentSnapshot.ContainerOpener.IsNone)).ToArray();
            await Settle(clicks);
            Assert.All(clicks, click => Assert.True(click.Accepted));
        }

        /// <summary>
        /// Uses only the information visible at click time to construct the quick transfer.
        /// </summary>
        static Click Transfer(Peer peer, string record, bool take, string? label = null, Func<bool>? visible = null)
        {
            var window = peer.Window!;
            var bag = peer.Bag!;
            var item = Assert.Single((take ? window.Storage! : bag).Items, item => item.Record == record);
            var itemToken = InventoryItemToken.Of(item);
            StorageTransferCommand command = take
                ? new TakeFromMachine(peer.Role, Chest, -1, item.Index, 1) { Tick = 0, Item = itemToken }
                : new PutInMachine(peer.Role, itemToken, Chest, -1, X: -1, Count: 1) { Tick = 0 };
            command = command with { InventoryRevision = bag.Revision, StorageRevision = window.StorageRevision, ContainerSessionId = window.ContainerSessionId };
            return peer.Submit(label ?? (take ? "take" : "deposit"), command, visible ??
                (() => Units(peer.Bag, record) == (take ? 1 : 0) && Units(peer.Window?.Storage, record) == (take ? 0 : 1)));
        }

        /// <summary>
        /// Waits for genuine successful mutations and their visible grid updates.
        /// </summary>
        async Task SettleMoved(Click[] clicks)
        {
            await Settle(clicks);
            AssertMoved(clicks);
        }

        /// <summary>
        /// Every successful non-contended click moves exactly the single unit it selected.
        /// </summary>
        static void AssertMoved(Click[] clicks) => Assert.All(clicks, click =>
        {
            Assert.Equal(ItemOutcome.Moved, click.Outcome);
            Assert.Equal(1, click.Completion!.Receipt!.Item!.Units);
            Assert.NotNull(click.GridMilliseconds);
        });

        /// <summary>
        /// Ends a phase when its requests and their observable results settle, or reports the requests still outstanding.
        /// </summary>
        async Task Settle(Click[] clicks)
        {
            _all.AddRange(clicks);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await PumpUntil(() =>
                {
                    foreach (var click in clicks) click.Observe();
                    return clicks.All(c => c.Finished);
                }, deadline.Token);
            }
            catch (OperationCanceledException)when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                var outstanding = clicks.Where(c => !c.Finished).ToArray();
                foreach (var click in outstanding) click.TimedOut = true;
                throw new TimeoutException($"Container benchmark did not settle {outstanding.Length} {clicks[0].Verb} click(s) within four seconds.");
            }

            Assert.All(clicks, click =>
            {
                Assert.Null(click.Completion!.Error);
                Assert.Equal(AuthorityStatus.Evaluated, click.Completion.Receipt?.Status);
            });
        }

        /// <summary>
        /// Runs presentation at a fixed sampling cadence and leaves each phase when its state actually changes.
        /// </summary>
        async Task PumpUntil(Func<bool> done, CancellationToken cancellation)
        {
            do
            {
                long frame = Stopwatch.GetTimestamp();
                double elapsed = Stopwatch.GetElapsedTime(_previousFrame, frame).TotalSeconds;
                _previousFrame = frame;
                foreach (var peer in peers)
                {
                    peer.Path.Check();
                    Assert.Null(peer.Session.Connection.State.Disconnection);
                    peer.Session.Advance(elapsed);
                }

                if (done()) return;
            } while (await _frames.WaitForNextTickAsync(cancellation));

            throw new InvalidOperationException("The benchmark frame clock stopped.");
        }

        /// <summary>
        /// Reports frame-observed latency, explicit conflicts and failures, and actual bidirectional IPv4 UDP traffic.
        /// </summary>
        double Report(int rtt, (long Uploaded, long Downloaded)[] before, double seconds)
        {
            output.WriteLine($"Added RTT {rtt} ms, chest {side}x{side}, active workload {seconds:F2} s, "
                + $"mean target <={NativeFixture.TargetKilobytesPerSecond} KB/s per player.");
            foreach (var group in _all.GroupBy(c => c.Verb))
            {
                var samples = group.Where(c => c.Accepted).Select(c => c.GridMilliseconds).OfType<double>().Order().ToArray();
                int conflicts = group.Count(c => c.Outcome == ItemOutcome.Changed);
                int timedOut = group.Count(c => c.TimedOut);
                int failed = group.Count(c => c.Finished && !c.Accepted && c.Outcome != ItemOutcome.Changed);
                string latency = samples.Length == 0 ? "no grid samples" :
                    $"grid p50={samples[(samples.Length - 1) / 2]:F1} ms p95={samples[(int)Math.Ceiling(samples.Length * .95) - 1]:F1} ms";
                output.WriteLine($"{group.Key}: inputs={group.Count()} samples={samples.Length} conflicts={conflicts} failures={failed} timeouts={timedOut}, {latency}");
            }

            double maxMean = 0;
            for (int i = 0; i < peers.Length; i++)
            {
                var after = peers[i].Path.Bytes;
                double upload = (after.Uploaded - before[i].Uploaded) / (1000 * seconds);
                double download = (after.Downloaded - before[i].Downloaded) / (1000 * seconds);
                maxMean = Math.Max(maxMean, upload + download);
                double measuredRtt = peers[i].Session.Connection.TransportStatistics.RttMicroseconds / 1000.0;
                output.WriteLine($"player {i + 1}: upload={upload:F2} download={download:F2} total={upload + download:F2} KB/s, QUIC RTT={measuredRtt:F1} ms");
            }
            return maxMean;
        }

        /// <summary>
        /// Stops the benchmark's frame timer.
        /// </summary>
        public void Dispose() => _frames.Dispose();
    }
}
