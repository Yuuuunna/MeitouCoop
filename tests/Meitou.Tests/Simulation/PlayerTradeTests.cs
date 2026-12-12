using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
using Meitou.Simulation.Trading;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

public sealed class PlayerTradeTests
{
    /// <summary>
    /// A refused payment or placement leaves both inventories and accounts intact, including animals' closed main grids.
    /// </summary>
    [Theory]
    [InlineData(0, 100)]
    [InlineData(1, 100)]
    [InlineData(2, 5)]
    public async Task InadequateAnimalCapacityOrFundsRefusesTheWholeTrade(int cells, int funds)
    {
        using var world = new SimWorld(new WorldSettings { PublishSnapshots = false }, new OpenGroundWalkability((_, _) => 0), []);
        var sender = new Trader(world, new(2), 7, animal: false);
        var receiver = new Trader(world, new(3), 8, animal: true);
        receiver.Account.Money = funds;
        var pack = new Inventory(cells, 1);
        if (cells > 0) receiver.Inventory.Items.Add(new ItemInstance { Record = "pack", Section = "backpack_attach", Contents = pack });

        var goods = new ItemInstance { Record = "trade-goods", Type = FcsRecordType.Item, Section = "main", Width = 1, Height = 1, Quantity = 2 };
        sender.Inventory.Items.Add(goods);
        await sender.Send(new OpenPlayerTrade(sender.Actor, receiver.Connection.Player, receiver.Actor, sender.Account.Index) { Tick = 0 });
        var invite = receiver.Quote();
        await receiver.Send(new AcceptPlayerTrade(invite.SessionId, invite.Revision, receiver.Actor, receiver.Account.Index) { Tick = 0 });
        var offer = sender.Quote();
        await sender.Send(new RevisePlayerTrade(offer.SessionId, offer.Revision, 0, offer.Own.InventoryRevision,
            [new(Assert.Single(offer.Available).Item, 2)]) { Tick = 0 });
        var payment = receiver.Quote();
        await receiver.Send(new RevisePlayerTrade(payment.SessionId, payment.Revision, 10, payment.Own.InventoryRevision, []) { Tick = 0 });

        var quote = sender.Quote();
        await sender.Send(new ConfirmPlayerTrade(quote.SessionId, quote.Revision) { Tick = 0 });
        Assert.True(sender.Quote().Own.Confirmed);
        await receiver.Send(new ConfirmPlayerTrade(quote.SessionId, quote.Revision) { Tick = 0 });

        Assert.Equal(quote.Revision + 1, sender.Quote().Revision);
        Assert.False(sender.Quote().Own.Confirmed);
        Assert.False(receiver.Quote().Own.Confirmed);
        Assert.Same(goods, Assert.Single(sender.Inventory.Items));
        Assert.Equal(2, goods.Quantity);
        Assert.Empty(pack.Items);
        Assert.DoesNotContain(receiver.Inventory.Items, item => item.Section == "main");
        Assert.Equal(100, sender.Account.Money);
        Assert.Equal(funds, receiver.Account.Money);
    }

    /// <summary>
    /// One live player, controlled role and faction account exercised through the serial authority boundary.
    /// </summary>
    sealed class Trader
    {
        readonly SimWorld _world;
        readonly WorldPlayer _player;
        readonly CharacterControl _grant;
        ulong _request;

        public readonly Inventory Inventory = new();
        public readonly CharacterId Actor;
        public readonly FactionState Account;
        public readonly AuthorityConnection Connection;

        public Trader(SimWorld world, PlayerId id, int faction, bool animal)
        {
            _world = world;
            _player = world.Players.Register(id);
            world.Players.SetMembership(id, faction, FactionPermission.All);
            Account = world.Factions.GetOrCreate(faction);
            Account.Money = 100;
            Actor = world.Characters.Spawn(new CharacterHot(), new CharacterCold
            {
                Faction = faction, IsPlayer = true, Inventory = Inventory, Fighter = animal ? new Fighter(null) { IsAnimal = true } : null,
            }, 0);
            _grant = world.Players.AssignInitial(id, Actor);
            Connection = world.Authority.Open(id);
            Assert.True(world.Authority.BeginSynchronization(Connection));
            Assert.True(world.Authority.Activate(Connection));
        }

        public PlayerTradeView Quote()
        {
            var view = _world.Authority.CaptureView(Connection, new(), new(100));
            return Assert.IsType<PlayerTradeView>(view!.Snapshot.PlayerTrade);
        }

        public async Task Send(SimCommand command)
        {
            AuthorityContext expected = command is OpenPlayerTrade or AcceptPlayerTrade
                ? new([_grant], Account.Index, _player.MembershipRevision(Account.Index)) : new([]);
            var completion = _world.Authority.Submit(Connection, ++_request, command, expected);
            _world.ApplyPausedInterfaceCommands();
            Assert.Equal(AuthorityStatus.Evaluated, (await completion).Status);
        }
    }
}
