using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Trading;
using static Meitou.Tests.Gameplay.EconomyTests;
using static Meitou.Tests.Simulation.TradeTests;

namespace Meitou.Tests.Simulation;

public sealed class LoadedBagTradeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sells_and_buys_back_the_same_pack_and_its_priced_contents(bool drag)
    {
        using var scenario = new Scenario();
        var (b, customer, trader, shop) = scenario;
        var bag = Pack(b, out var ration);
        Assert.True(b.Bag(customer).Add(bag));
        scenario.Open();

        long player = b.World.Player.Money, merchant = b.SquadOf(trader).Money;
        var offer = Assert.Single(b.View.Goods);
        var market = b.Trade.Market(b.World);
        long total = market.StackPrice(bag, true, shop.Terms, b.Data.PlayerFaction)
            + market.StackPrice(ration, true, shop.Terms, b.Data.PlayerFaction);
        Assert.Equal(total, offer.Price);
        Assert.True(total > market.StackPrice(bag, true, shop.Terms, b.Data.PlayerFaction));

        scenario.Sell(offer, drag);

        Assert.Empty(b.Bag(customer).Items);
        Assert.Same(bag, Assert.Single(shop.Stock.Items));
        Assert.Same(ration, Assert.Single(bag.Contents!.Items));
        Assert.Equal(player + total, b.World.Player.Money);
        Assert.Equal(merchant - total, b.SquadOf(trader).Money);
        var stock = Assert.Single(b.View.Stock);
        Assert.True(stock.Buyback);
        Assert.Equal(total, stock.Price);

        scenario.Buy(stock, drag);

        Assert.Empty(shop.Stock.Items);
        Assert.Same(bag, Assert.Single(b.Bag(customer).Items));
        Assert.Same(ration, Assert.Single(bag.Contents.Items));
        Assert.Equal(41f, ration.Charges);
        Assert.Equal(3, ration.Quantity);
        Assert.Equal(player, b.World.Player.Money);
        Assert.Equal(merchant, b.SquadOf(trader).Money);
        Assert.False(Assert.Single(b.View.Goods).Buyback);
    }

    [Theory]
    [InlineData("death", false)]
    [InlineData("locked", true)]
    [InlineData("nested", false)]
    [InlineData("overstacked", true)]
    [InlineData("unaffordable", false)]
    [InlineData("unaffordable", true)]
    [InlineData("no_capacity", false)]
    [InlineData("no_capacity", true)]
    public void Refuses_the_whole_pack_when_any_check_fails(string refusal, bool drag)
    {
        using var scenario = new Scenario();
        var (b, customer, trader, shop) = scenario;
        var bag = Pack(b, out var ration);
        Assert.True(b.Bag(customer).Add(bag));
        if (refusal == "death") ration.Death = true;
        if (refusal == "locked") ration.Lock = new LockState { Locked = true, Level = 10 };
        if (refusal == "nested") bag.Contents!.Items.Add(b.Data.Items.Create("bag-t")!);
        if (refusal == "overstacked") ration.Quantity = 500;
        if (refusal == "unaffordable") b.SquadOf(trader).Money = 0;
        if (refusal == "no_capacity")
            shop.Stock.Items.Add(new ItemInstance { Record = "blocked", Section = "main", Width = shop.Stock.Width, Height = shop.Stock.Height });
        scenario.Open();
        long player = b.World.Player.Money, merchant = b.SquadOf(trader).Money;

        scenario.Sell(Assert.Single(b.View.Goods), drag);

        Assert.Same(bag, Assert.Single(b.Bag(customer).Items));
        Assert.Contains(ration, bag.Contents!.Items);
        Assert.DoesNotContain(shop.Stock.Items, item => item.Record == bag.Record);
        Assert.Equal(player, b.World.Player.Money);
        Assert.Equal(merchant, b.SquadOf(trader).Money);
        Assert.Null(b.World.Player.Held);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refuses_contraband_in_the_pack_at_a_non_smuggling_shop(bool drag)
    {
        var culture = Rec("cf-t", FcsRecordType.ItemsCulture, r => r.References["illegal goods"] = [new FcsReference("ration-t", 0, 0, 0)]);
        using var scenario = new Scenario(culture);
        var (b, customer, trader, shop) = scenario;
        var bag = Pack(b, out var ration);
        Assert.True(b.Bag(customer).Add(bag));
        scenario.Open();
        long player = b.World.Player.Money, merchant = b.SquadOf(trader).Money;
        var offer = Assert.Single(b.View.Goods);
        Assert.True(offer.Illegal);

        scenario.Sell(offer, drag);

        Assert.Same(bag, Assert.Single(b.Bag(customer).Items));
        Assert.Same(ration, Assert.Single(bag.Contents!.Items));
        Assert.Empty(shop.Stock.Items);
        Assert.Equal(player, b.World.Player.Money);
        Assert.Equal(merchant, b.SquadOf(trader).Money);
    }

    [Fact]
    public void Changing_the_contents_reprices_the_backpack_and_cannot_refund_the_old_bundle_price()
    {
        using var scenario = new Scenario();
        var (b, customer, _, shop) = scenario;
        var bag = Pack(b, out var ration);
        Assert.True(shop.Stock.Add(bag));
        scenario.Open();
        var offer = Assert.Single(b.View.Stock);
        scenario.Buy(offer, drag: false);
        Assert.True(Assert.Single(b.View.Goods).Buyback);

        ration.Charges = 1;
        b.World.RunTick();
        var changed = Assert.Single(b.View.Goods);
        Assert.False(changed.Buyback);
        Assert.True(changed.Price < offer.Price);
        long before = b.World.Player.Money;
        scenario.Sell(changed, drag: false);

        Assert.Equal(before + changed.Price, b.World.Player.Money);
        Assert.Same(bag, Assert.Single(shop.Stock.Items));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_purchase_with_insufficient_funds_or_no_destination_leaves_the_pack_in_physical_stock(bool full)
    {
        using var scenario = new Scenario();
        var (b, customer, trader, shop) = scenario;
        var bag = Pack(b, out var ration);
        Assert.True(shop.Stock.Add(bag));
        var wallet = b.World.Player;
        var inventory = b.Bag(customer);
        if (full) inventory.Items.Add(new ItemInstance { Record = "blocked", Section = "main", Width = inventory.Width, Height = inventory.Height });
        else wallet.Money = 0;
        scenario.Open();
        long player = wallet.Money, merchant = b.SquadOf(trader).Money;

        scenario.Buy(Assert.Single(b.View.Stock), drag: full);

        Assert.DoesNotContain(bag, inventory.Items);
        Assert.Same(bag, Assert.Single(shop.Stock.Items));
        Assert.Same(ration, Assert.Single(bag.Contents!.Items));
        Assert.Single(b.View.Stock);
        Assert.Equal(player, wallet.Money);
        Assert.Equal(merchant, b.SquadOf(trader).Money);
    }

    [Fact]
    public void Cancelling_a_lift_after_a_physical_stock_refresh_preserves_the_original_backpacks()
    {
        using var scenario = new Scenario();
        var (b, customer, _, shop) = scenario;
        var first = Pack(b, out _);
        var second = Pack(b, out _);
        Assert.True(shop.Stock.Add(first));
        Assert.True(shop.Stock.Add(second));
        scenario.Open();

        scenario.Lift(ItemOwner.Stock, b.View.Stock[0]);
        Assert.Equal(2, shop.Stock.Items.Count);
        Assert.Single(b.View.Stock);
        Assert.True(shop.Stock.Add(b.Data.Items.Create("junk-t")!));
        b.World.RunTick();
        Assert.Single(b.View.Stock, item => item.Container);

        scenario.Command(new ReturnHeld { Tick = 0 });

        Assert.Empty(b.Bag(customer).Items);
        Assert.Equal(2, b.View.Stock.Count(item => item.Container));
        Assert.Contains(first, shop.Stock.Items);
        Assert.Contains(second, shop.Stock.Items);
        Assert.Null(b.World.Player.Held);
    }

    static ItemInstance Pack(Bazaar b, out ItemInstance ration)
    {
        var bag = b.Data.Items.Create("bag-t")!;
        ration = b.Data.Items.Create("ration-t", 3)!;
        ration.Charges = 41;
        Assert.True(bag.Contents!.AddTo("backpack_content", ration));
        return bag;
    }

    sealed class Scenario : IDisposable
    {
        readonly Bazaar _bazaar;
        readonly CharacterId _customer, _trader;
        readonly Shop _shop;

        public Scenario(params FcsRecord[] extra)
        {
            _bazaar = new(true, [BackpackRecord(), .. extra]);
            _customer = _bazaar.Spawn("customer", Vector2.Zero, _bazaar.Data.PlayerFaction, true);
            _trader = _bazaar.Spawn("trader", new(10, 0), _bazaar.Data.FactionIndex("f-t"), false, "shop-t");
            _bazaar.World.RunTick();
            _shop = _bazaar.SquadOf(_trader).Shop!;
            _shop.Stock.Items.Clear();
        }

        public void Deconstruct(out Bazaar bazaar, out CharacterId customer, out CharacterId trader, out Shop shop) =>
            (bazaar, customer, trader, shop) = (_bazaar, _customer, _trader, _shop);

        public void Open()
        {
            _bazaar.Say(new OpenTrade(_customer, _trader) { Tick = 0 });
            _bazaar.World.RunTicks(2);
        }

        public void Sell(TradeItemView offer, bool drag)
        {
            if (!drag) { Command(new SellItem(offer.Token, 1) { Tick = 0 }); return; }

            Lift(ItemOwner.Of(_customer), offer);
            Command(new PlaceHeld(ItemOwner.Stock, "main", 0, 0) { Tick = 0 });
        }

        public void Buy(TradeItemView offer, bool drag)
        {
            if (!drag) { Command(new BuyItem(offer.Token, 1) { Tick = 0 }); return; }

            Lift(ItemOwner.Stock, offer);
            Command(new PlaceHeld(ItemOwner.Of(_customer), "main", 0, 0) { Tick = 0 });
        }

        public void Lift(ItemOwner owner, TradeItemView offer)
        {
            Command(new LiftItem(_customer, owner, offer.Token, 1) { Tick = 0 });
            Assert.NotNull(_bazaar.World.Player.Held);
        }

        public void Command(SimCommand command)
        {
            _bazaar.Say(command);
            _bazaar.World.RunTick();
        }

        public void Dispose() => _bazaar.Dispose();
    }
}
