using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Host;
using Meitou.Game.Ui;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Items;
using Meitou.Simulation.Trading;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Engine;

public partial class SecureServerTests
{
    /// <summary>
    /// An animals-only selection can open barter, the recipient can choose a pack animal, and a fresh shared quote settles once.
    /// </summary>
    [Fact]
    public async Task PlayerTradeFromContextMenuExchangesTaggedGoodsThroughPackAnimals()
    {
        await using var scene = new Scene(healthy: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var (seller, buyer, observer) = (scene.Actors[0], scene.Actors[1], scene.Actors[2]);
        var (animal, tag) = await scene.Loop.InvokeAsync(() =>
        {
            var world = scene.Runtime.World;
            var source = world.Characters.Cold(seller.Role.Slot)!;
            source.Fighter = new Fighter(null) { IsAnimal = true };
            source.Inventory!.Items.Clear();
            var stock = Pack(source.Inventory, 2);
            var goods = new ItemInstance
            {
                Record = "70-t", Name = "Ration", Type = FcsRecordType.Item, Section = "backpack_content",
                Width = 1, Height = 1, Quantity = 2, StackLimit = 1, MaxCharges = 100, Charges = 25,
            };
            goods.SetTag("barter-test", "sealed");
            stock.Items.Add(goods);

            var target = SpawnTradeAnimal(world, buyer, "Pack animal", new(23, 300, 0));
            Pack(world.Characters.Cold(target.Slot)!.Inventory!, 2);
            return (target, goods.Tags);
        }, token);

        await using var a = new RemotePlayerSession(await ConnectRemote(scene, seller.Credential, token), (_, _) => 300);
        await using var b = new RemotePlayerSession(await ConnectRemote(scene, buyer.Credential, token), (_, _) => 300);
        await using var c = new RemotePlayerSession(await ConnectRemote(scene, observer.Credential, token), (_, _) => 300);
        foreach (var (client, role) in new[] { (a, seller), (b, buyer), (c, observer) })
        {
            client.Connection.RequestEntry(role.Grant.Entity);
            await PumpPlayer(client, () => client.CanControl, token);
        }

        var sender = new PlayerInterface(a, (_, _) => 300, character => character.Position) { FaithfulScreens = new(new()) };
        var receiver = new PlayerInterface(b, (_, _) => 300, character => character.Position) { FaithfulScreens = new(new()) };
        sender.Select([seller.Role], false);
        await PumpPlayer(a, () => a.PendingCommands == 0, token);

        Invite(sender, buyer.Role);
        await PumpPlayer(b, () => Trade(b) is not null, token);
        ulong openedAt = b.CurrentSnapshot.StateRevision;
        await PumpPlayer(c, () => c.CurrentSnapshot.StateRevision >= openedAt, token);
        Assert.Null(Trade(c));
        Assert.False(Trade(b)!.Own.Accepted);
        Assert.Equal(buyer.Role, Trade(b)!.Own.Actor);
        Assert.Equal("Role 1", BarterControl(receiver, "role").Caption);
        Press(receiver, "next-role");
        Assert.Equal("Pack animal", BarterControl(receiver, "role").Caption);
        Press(receiver, "accept");
        await PumpPlayer(a, () => Trade(a)?.Other.Accepted == true, token);
        Assert.Equal(animal, Trade(a)!.Other.Actor);

        var offered = Assert.Single(Trade(a)!.Available);
        Assert.Equal(tag, offered.Item.Tags);
        Assert.NotEmpty(offered.Item.ModTagDigest);
        Press(sender, "item-0");
        await PumpPlayer(a, () => Trade(a)?.Own.Items.Count == 1, token);
        Assert.Equal(2, Assert.Single(Trade(a)!.Own.Items).Count);
        ulong revision = Trade(a)!.Revision;
        await PumpPlayer(b, () => Trade(b)?.Revision == revision, token);
        Press(sender, "confirm");
        await PumpPlayer(a, () => Trade(a)?.Own.Confirmed == true, token);
        var before = await scene.Loop.InvokeAsync(() => TradeContents(scene.Runtime.World, seller.Role, animal), token);
        Assert.Equal((2, 0), before);

        var oldConfirm = BarterControl(receiver, "confirm");
        Press(receiver, "plus-10");
        await PumpPlayer(b, () => Trade(b)?.Own.Money == 10 && b.PendingCommands == 0, token);
        Assert.False(Trade(b)!.Other.Confirmed);
        receiver.PlayerBarter.Click(oldConfirm);
        Assert.Equal(0, b.PendingCommands);

        Press(receiver, "confirm");
        await PumpPlayer(a, () => Trade(a)?.Other.Confirmed == true, token);
        Press(sender, "confirm");
        await PumpPlayer(a, () => Trade(a) is null, token);
        await PumpPlayer(b, () => Trade(b) is null, token);
        Assert.Equal(110, a.Money);
        Assert.Equal(190, b.Money);
        await scene.Loop.InvokeAsync(() =>
        {
            var world = scene.Runtime.World;
            Assert.Equal((0, 2), TradeContents(world, seller.Role, animal));
            var inventory = world.Characters.Cold(animal.Slot)!.Inventory!;
            Assert.DoesNotContain(inventory.Items, item => item.Section == "main");
            var stacks = inventory.Backpack!.Contents!.Items;
            Assert.All(stacks, item => Assert.Equal(tag, item.Tags));
            Assert.Equal(new float[] { 25, 100 }, stacks.Select(i => i.Charges).Order().ToArray());
        }, token);

        // The remote pack animal is also a valid direct menu target. Disconnect withdraws the live invitation.
        Invite(sender, animal);
        await PumpPlayer(b, () => Trade(b)?.Own.Actor == animal, token);
        await b.Connection.DisposeAsync();
        await PumpPlayer(a, () => Trade(a) is null, token);
    }

    /// <summary>
    /// Creates a controlled animal beside its owner's other roles.
    /// </summary>
    static CharacterId SpawnTradeAnimal(SimWorld world, Actor owner, string name, Vector3 position)
    {
        var leader = world.Characters.Cold(owner.Role.Slot)!;
        var id = world.Characters.Spawn(new CharacterHot { Position = position, Health = 100 }, new CharacterCold
        {
            Name = name, RecordId = leader.RecordId, Faction = owner.Grant.Faction, SquadId = leader.SquadId, IsPlayer = true,
            Inventory = new(), Medical = Bodies.BodyFixtures.Healthy(), Fighter = new Fighter(null) { IsAnimal = true },
        }, 0);
        world.Squads.Find(leader.SquadId)!.Members.Add(id);
        world.Players.AssignInitial(owner.Player, id);
        return id;
    }

    /// <summary>
    /// Wears a pack with a single row of cells for the capacity checks.
    /// </summary>
    static Inventory Pack(Inventory root, int cells)
    {
        var contents = new Inventory(cells, 1);
        root.Items.Add(new ItemInstance { Record = "70-t", Section = "backpack_attach", Contents = contents });
        return contents;
    }

    /// <summary>
    /// Counts goods in the two live packs independently of their private UI views.
    /// </summary>
    static (int, int) TradeContents(SimWorld world, CharacterId sender, CharacterId recipient)
    {
        int Count(CharacterId actor) => world.Characters.Cold(actor.Slot)!.Inventory!.Backpack!.Contents!.Items.Sum(i => i.Quantity);
        return (Count(sender), Count(recipient));
    }

    /// <summary>
    /// Uses the visible character's regular context menu to send the invitation.
    /// </summary>
    static void Invite(PlayerInterface ui, CharacterId character)
    {
        var target = ui.Session.CurrentSnapshot.Characters.Single(actor => actor.Id == character);
        var menu = ui.ContextMenuWindow.CharacterMenu(target, Vector2.Zero);
        Assert.NotNull(menu);
        Assert.Single(menu.Verbs, verb => verb.Caption == PlayerBarter.MenuCaption).Give();
    }

    /// <summary>
    /// The latest recipient-scoped barter published by the remote player adapter.
    /// </summary>
    static PlayerTradeView? Trade(RemotePlayerSession client) => client.CurrentSnapshot.PlayerTrade;

    /// <summary>
    /// Finds the displayed control after arranging the shared barter panel.
    /// </summary>
    static UiControl BarterControl(PlayerInterface ui, string action)
    {
        List<UiControl> controls = [];
        ui.PlayerBarter.AddControls(controls);
        return Assert.Single(controls, c => c.Name == "player-trade-" + action);
    }

    /// <summary>
    /// Uses only enabled controls to submit the next barter action.
    /// </summary>
    static void Press(PlayerInterface ui, string action)
    {
        var control = BarterControl(ui, action);
        Assert.True(control.Enabled);
        Assert.True(ui.PlayerBarter.Click(control));
    }
}
