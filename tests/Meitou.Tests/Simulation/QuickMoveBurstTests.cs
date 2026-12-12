using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

/// <summary>
/// Authenticated right clicks from one displayed inventory, including moves that fill the target or close a loot session.
/// </summary>
public class QuickMoveBurstTests
{
    /// <summary>
    /// Queued moves resolve the same stack across a shifted index and earlier clicks by the same player.
    /// </summary>
    [Fact]
    public void BackpackMovesFollowTheDisplayedStackAfterItsIndexAndQuantityChange()
    {
        using var world = CreateWorld();
        var player = Register(world);
        var bag = new Inventory(2, 1);
        var source = new Inventory(2, 1);
        var first = new ItemInstance { Record = "stone", Type = FcsRecordType.Item };
        var stack = new ItemInstance { Record = "ore", Type = FcsRecordType.Item, X = 1, Quantity = 4, StackLimit = 5 };
        source.Items.AddRange([first, stack, new ItemInstance { Record = "bag", Section = "backpack_attach", Contents = bag }]);
        var actor = Spawn(world, player, source);
        ulong revision = world.InventoryRevision(source);
        var clickFirst = new QuickMoveItem(actor, DisplayToken(world, source, first), false, true) { Tick = world.Tick, InventoryRevision = revision };
        var clickStack = new QuickMoveItem(actor, DisplayToken(world, source, stack), false, true) { Tick = world.Tick, InventoryRevision = revision };

        var lift = Send(world, player, clickFirst);
        var one = Send(world, player, clickStack);
        var two = Send(world, player, clickStack);
        world.ApplyPausedInterfaceCommands();

        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(lift));
        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(one));
        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(two));
        Assert.Equal(2, stack.Quantity);
        Assert.Equal(2, Assert.Single(bag.Items, item => item.Record == stack.Record).Quantity);
    }

    /// <summary>
    /// An all-stack click reports only the committed units. A following click rechecks room, and a replacement with the same fields is refused.
    /// </summary>
    [Fact]
    public void CharacterTransferReportsPartialMovesAndNeverActsOnAReplacement()
    {
        using var world = CreateWorld();
        var player = Register(world);
        var source = new Inventory(1, 1);
        var target = new Inventory(1, 1);
        var ore = new ItemInstance { Record = "ore", Type = FcsRecordType.Item, Quantity = 3, StackLimit = 5 };
        source.Items.Add(ore);
        target.Items.Add(ore.WithQuantity(4));
        var actor = Spawn(world, player, source);
        var receiver = Spawn(world, player, target);
        var click = new QuickMoveItem(actor, DisplayToken(world, source, ore), true, false)
        {
            Tick = world.Tick, Into = receiver, InventoryRevision = world.InventoryRevision(source), TargetRevision = world.InventoryRevision(target)
        };

        var partial = Send(world, player, click);
        var full = Send(world, player, click);
        world.ApplyPausedInterfaceCommands();

        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(partial));
        Assert.Equal(new ItemResult(ItemOutcome.Full, 0), Result(full));
        Assert.Equal(5, Assert.Single(target.Items).Quantity);
        Assert.Equal(2, ore.Quantity);

        var after = click with { Item = DisplayToken(world, source, ore), InventoryRevision = world.InventoryRevision(source) };
        var replacement = ore.Copy();
        source.Items[0] = replacement;
        target.Items.Clear();
        var stale = Send(world, player, after);
        world.ApplyPausedInterfaceCommands();

        Assert.Equal(new ItemResult(ItemOutcome.Changed, 0), Result(stale));
        Assert.Same(replacement, Assert.Single(source.Items));
        Assert.Empty(target.Items);
    }

    /// <summary>
    /// Taking and putting units rapid-fire retains the open loot session and rechecks it before using a queued click.
    /// </summary>
    [Fact]
    public void LootTransferRepeatsInBothDirectionsAndStopsWhenTheSessionCloses()
    {
        using var rig = new TaskStartTests.Rig(carrying: false);
        var world = rig.World;
        world.RunTicks(3);
        var player = Register(world);
        world.Players.AssignInitial(player.Id, rig.Fighter);
        world.Commands.Enqueue(player.Id, new StopCommand([rig.Fighter]) { Tick = world.Tick });
        world.RunTick();
        rig.Cold(rig.Fighter).Orders &= ~CharacterOrders.Sneak;
        var looter = rig.Cold(rig.Fighter).Inventory!;
        var loot = rig.Cold(rig.Downed).Inventory!;
        var ore = new ItemInstance { Record = "ore", Type = FcsRecordType.Item, Quantity = 4, StackLimit = 5 };
        Assert.True(loot.Add(ore));
        world.Commands.Enqueue(player.Id, new OpenLootOrder([rig.Fighter], rig.Downed) { Tick = world.Tick });
        for (int i = 0; i < 600 && player.State.OpenLoot != rig.Downed; i++) world.RunTick();
        Assert.Equal(rig.Downed, player.State.OpenLoot);

        long session = player.State.LootSessionId;
        var take = new TakeLootItem(DisplayToken(world, loot, ore))
        {
            Tick = world.Tick, Actor = rig.Fighter, Target = rig.Downed, Count = 1, SessionId = session,
            InventoryRevision = world.InventoryRevision(loot), DestinationRevision = world.InventoryRevision(looter)
        };
        var tookFirst = Send(world, player, take);
        var tookSecond = Send(world, player, take);
        world.ApplyPausedInterfaceCommands();

        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(tookFirst));
        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(tookSecond));
        var returning = Assert.Single(looter.Items, item => item.Record == ore.Record);
        Assert.Equal(2, returning.Quantity);

        var put = new PutLootItem(rig.Fighter, DisplayToken(world, looter, returning))
        {
            Tick = world.Tick, Actor = rig.Fighter, Target = rig.Downed, Count = 1, SessionId = session,
            InventoryRevision = world.InventoryRevision(looter), DestinationRevision = world.InventoryRevision(loot)
        };
        var putFirst = Send(world, player, put);
        var putSecond = Send(world, player, put);
        world.Commands.Enqueue(player.Id, new CloseLoot { Tick = world.Tick, Actor = rig.Fighter, Target = rig.Downed, SessionId = session });
        var afterClose = Send(world, player, take);
        world.ApplyPausedInterfaceCommands();

        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(putFirst));
        Assert.Equal(new ItemResult(ItemOutcome.Moved, 1), Result(putSecond));
        Assert.Equal(new ItemResult(ItemOutcome.Denied, 0), Result(afterClose));
        Assert.DoesNotContain(looter.Items, item => item.Record == ore.Record);
        Assert.Equal(4, loot.Items.Where(item => item.Record == ore.Record).Sum(item => item.Quantity));
    }

    /// <summary>
    /// Minimal paused player input world for testing character and bag moves.
    /// </summary>
    static SimWorld CreateWorld() => new(new WorldSettings { PublishSnapshots = false }, new OpenGroundWalkability(SyntheticTown.Ground),
        [new PlayerSystem()]);

    /// <summary>
    /// A remote player with control of the faction used by the fixtures.
    /// </summary>
    static WorldPlayer Register(SimWorld world)
    {
        var player = world.Players.Register(new PlayerId(2));
        world.Players.SetMembership(player.Id, 1, FactionPermission.All);
        return player;
    }

    /// <summary>
    /// Spawns one of the remote player's characters within trading reach of the others.
    /// </summary>
    static CharacterId Spawn(SimWorld world, WorldPlayer player, Inventory inventory)
    {
        var id = world.Characters.Spawn(new CharacterHot { Position = new Vector3(1000, 300, 2000) },
            new CharacterCold { IsPlayer = true, Faction = 1, Inventory = inventory }, 0);
        world.Players.AssignInitial(player.Id, id);
        return id;
    }

    /// <summary>
    /// The address and reference stamp published for an item in the window.
    /// </summary>
    static InventoryItemToken DisplayToken(SimWorld world, Inventory root, ItemInstance item) =>
        new(root.All().ToList().IndexOf(item), item.Record, item.Section, item.X, item.Y, item.Quantity, item.Quality)
        { ReferenceStamp = world.ReferenceOf(item) };

    /// <summary>
    /// Captures the result from the command that runs on the normal authenticated queue.
    /// </summary>
    static ItemOperation Send(SimWorld world, WorldPlayer player, SimCommand command)
    {
        var operation = new ItemOperation();
        world.Commands.Enqueue(player.Id, command with { Operation = operation });
        return operation;
    }

    /// <summary>
    /// The gameplay outcome for a command that reached its handler.
    /// </summary>
    static ItemResult Result(ItemOperation operation) => operation.ResultFor(AuthorityStatus.Evaluated);
}
