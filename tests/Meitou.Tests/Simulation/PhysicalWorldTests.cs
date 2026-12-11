using Meitou.Data.Fcs;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Items;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using Meitou.Simulation.Trading;
using Meitou.Tests.Combat;
using static Meitou.Tests.Gameplay.EconomyTests;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

public class PhysicalWorldTests
{
    sealed class Serial(Action<SimWorld> act) : ITickSystem
    {
        public void Inputs(SimWorld world, IReadOnlyList<SimCommand> commands) => act(world);
    }

    static SimWorld Scene(PopulationData data, int threads, Action<SimWorld> act, params ITickSystem[] systems) => new(
        new WorldSettings { Seed = 42, Threads = threads, MinPartitionSize = 1, PublishSnapshots = false },
        new OpenGroundWalkability((_, _) => 0), [new PlayerSystem(data), .. systems, new Serial(act)]);

    static CharacterId Spawn(SimWorld world, int faction, int width, bool player = false) =>
        world.Characters.Spawn(new CharacterHot(), new CharacterCold { Faction = faction, Inventory = new Inventory(width, 1), IsPlayer = player }, 0);

    [Fact]
    public void Stack_transfers_document_replacement_and_failures_have_the_same_hash_at_one_and_four_threads()
    {
        Assert.Equal(Run(1), Run(4));

        static ulong Run(int threads)
        {
            var data = TradeTests.Data();
            CharacterId author = default, reader = default;
            using var world = Scene(data, threads, w =>
            {
                var items = w.Physical;
                Assert.True(items.SpawnItem(author, "cloth-t", "", 1));
                var sheet = Assert.Single(items.QueryItems(author));
                Assert.False(items.SpawnItem(author, "junk-t", "", 1));
                Assert.True(items.WriteOnPaper(author, sheet, "junk-t", "letter:one"));
                Assert.False(items.RemoveItem(author, sheet, 1));
                var letter = Assert.Single(items.QueryItems(author));
                Assert.Equal("letter:one", letter.ModTag);
                Assert.False(items.TransferItem(author, reader, letter, 2));
                Assert.True(items.TransferItem(author, reader, letter, 1));
                Assert.Empty(items.QueryItems(author));
                Assert.Same(letter, Assert.Single(items.QueryItems(reader)));
                var token = new InventoryItemToken(0, letter.Record, letter.Section, letter.X, letter.Y, 1, letter.Quality)
                    { ModTagDigest = ItemTagIdentity.Digest(letter.ModTag) };
                Assert.Same(letter, items.ResolveItem(reader, token));
                Assert.True(items.SetModTag(reader, letter, "letter:two"));
                Assert.Null(items.ResolveItem(reader, token));
                Assert.Equal(ItemTagIdentity.Digest("letter:two"), ItemTagIdentity.Digest(letter.ModTag));
                Assert.False(items.SetModTag(author, letter, ""));
                Assert.False(items.SpawnItem(reader, "missing-template", "", 1));
                Exception? rejected = null;
                var worker = new Thread(() => rejected = Record.Exception(items.RequireSerial));
                worker.Start();
                worker.Join();
                Assert.IsType<InvalidOperationException>(rejected);
            });
            author = Spawn(world, data.PlayerFaction, 1);
            reader = Spawn(world, data.PlayerFaction, 1);
            Assert.Throws<InvalidOperationException>(world.Physical.RequireSerial);
            world.RunTick();
            return world.StateHash();
        }
    }

    [Fact]
    public void Native_treasuries_coins_bounties_and_faction_names_follow_the_committed_transaction()
    {
        var data = TradeTests.Data();
        int local = data.PlayerFaction, other = data.FactionIndex("f-t");
        CharacterId payer = default, trader = default;
        using var world = Scene(data, 4, w =>
        {
            Assert.False(w.Physical.TransferCats(local, other, 101));
            Assert.True(w.Physical.TransferCats(local, other, 40));
            Assert.True(w.Physical.TransferCats(payer, trader, 25));
            Assert.True(w.Physical.TransferCats(trader, payer, 7));
            Assert.False(w.Physical.TransferCats(trader, payer, 19));
            Assert.Equal(18, Assert.Single(w.Physical.QueryItems(trader)).Quantity);
            Assert.Equal(42, w.Player.Money);
            Assert.Equal(40, w.Factions.Find(other)!.Money);
            Assert.True(w.Physical.SetDisplayName(other, "North Guild"));
            Assert.True(w.Physical.AdjustRelation(other, local, 7));
            Assert.Equal(7, data.Relations.Get(other, local));
            Assert.True(w.Physical.AddOrClearBounty(trader, other, 125));
            Assert.Equal(125, w.Characters.Cold(trader.Slot)!.Bounties!.AmountFor(other));
            Assert.False(w.Physical.AddOrClearBounty(trader, other, int.MaxValue));
            Assert.True(w.Physical.AddOrClearBounty(trader, other, -125));
            Assert.Null(w.Characters.Cold(trader.Slot)!.Bounties);
        });
        world.Player.Faction = local;
        world.Player.Money = 100;
        payer = Spawn(world, local, 1, player: true);
        trader = Spawn(world, other, 1);
        world.RunTick();
        Assert.Equal("North Guild", world.DescribeFaction(other)!.Name);
        var state = SyntheticTown.Rec("camera", FcsRecordType.Camera, "");
        FactionResourceSave.WriteAccounts(world, data, state);
        using var restored = Scene(data, 1, _ => { });
        FactionResourceSave.ReadAccounts(restored, data, state);
        Assert.Equal(40, restored.Factions.Find(other)!.Money);
        Assert.Equal("North Guild", restored.DescribeFaction(other)!.Name);
    }

    [Fact]
    public void A_transferred_town_house_reloads_with_the_same_fixtures_and_without_emptying_its_interior()
    {
        var (data, house) = HousePurchaseTests.Setup();
        int player = data.PlayerFaction;
        using var world = Scene(data, 1, w =>
        {
            var fixtures = w.Fixtures.OfBuilding(house.Key).ToArray();
            Assert.NotEmpty(fixtures);
            Assert.True(w.Physical.SetOwner(house.Key, player));
            Assert.Equal(player, w.Physical.GetOwner(house.Key));
            Assert.False(w.Fixtures.IsEmptied(house.Key));
            Assert.Equal(fixtures, w.Fixtures.OfBuilding(house.Key));
            Assert.All(fixtures, f => Assert.Equal(player, f.Owner));
            Assert.True(w.Physical.SetLocked(house.Key, true));
        });
        world.Fixtures.RegisterSite(world, data, 0);
        world.RunTick();
        var state = SyntheticTown.Rec("home", FcsRecordType.GamestateBuilding, "");
        world.Fixtures.WriteBuilding(house.Key, state);
        var records = new Dictionary<string, FcsRecord> { [house.Key] = state };
        world.Fixtures.WriteOwners(data, records);
        using var restored = Scene(data, 4, w => Assert.Equal(player, w.Physical.GetOwner(house.Key)));
        restored.Fixtures.Saved = records;
        restored.Fixtures.ReadTitles(data, records);
        restored.Fixtures.RegisterSite(restored, data, 0);
        restored.RunTick();
        Assert.True(restored.Fixtures.AllDoorsLocked(house.Key));
        Assert.False(restored.Fixtures.IsEmptied(house.Key));
    }

    [Fact]
    public void Single_player_construction_transferred_to_an_NPC_faction_remains_a_live_site_after_reload()
    {
        var data = TradeTests.Data(Rec("depot", FcsRecordType.Building));
        var owner = data.FactionIndex("f-t");
        var zone = WorldLayout.ZoneOf(100, 100);
        string id = BuildingRegistry.IdOf(42, zone);
        using var world = Scene(data, 1, w => Assert.True(w.Physical.SetOwner(id, owner)));
        world.Player.Faction = data.PlayerFaction;
        world.Buildings.Add(new BuildSite { Id = id, Record = "depot", Position = new(100, 0, 100), Owner = data.PlayerFaction, Materials = [], Complete = true });
        world.RunTick();
        var saved = new SaveBuilder(1).Game;
        string original = data.Factions[data.PlayerFaction].Id;
        BuildingSave.Write(saved, world, original, population: data);
        using var loaded = Scene(data, 1, _ => { });
        Assert.Equal(1, BuildingSave.Read(saved, loaded, data.Db, original, data.PlayerFaction, data));
        Assert.Equal(owner, loaded.Buildings.Find(id)!.Owner);
    }

    [Fact]
    public void A_transferred_gate_keeps_its_chest_and_the_damaged_leaf_and_tag_survive_the_building_save()
    {
        var db = Db(Rec("204-gamedata.base", FcsRecordType.Faction), Rec("owner", FcsRecordType.Faction),
            Rec("town", FcsRecordType.Town, r => r.References["faction"] = [SyntheticTown.Ref("owner")]),
            Rec("gate", FcsRecordType.Building, r =>
            {
                r.Bools["is wall gate"] = true;
                r.References["doors"] = [SyntheticTown.Ref("leaf")];
            }), Rec("leaf", FcsRecordType.Building), Rec("box", FcsRecordType.Building), Rec("letter", FcsRecordType.Item));
        var gate = new TownBuilding("gate-1", "gate", "Gate", SyntheticTown.Centre, 0, false, false, []);
        string box = gate.Key + "/0";
        gate = gate with { Fixtures = [new TownFixture(box, "box", false, gate.Position, 0) { StorageWidth = 1, StorageHeight = 1 }] };
        var data = PopulationData.Create(db, [new TownPlacement("t", "town", gate.Position, null)],
            buildings: new Dictionary<string, List<TownBuilding>> { ["t"] = [gate] });
        int archive = data.RegisterFaction("archive", "Archives", data.FactionIndex("owner"));
        using var world = Scene(data, 4, w =>
        {
            Assert.True(w.Physical.SpawnItem(box, "letter", "wc.doc:gate", 1));
            Assert.True(w.Physical.SetOwner(gate.Key, archive));
            w.Fixtures.TownReplaced(w, data, 0);
            Assert.Equal("wc.doc:gate", Assert.Single(w.Physical.QueryItems(box)).ModTag);
            Assert.False(w.Physical.DamageGate(gate.Key, float.NaN));
            Assert.True(w.Physical.SetLocked(gate.Key, true));
            Assert.True(w.Physical.DamageGate(gate.Key, 100000));
            Assert.False(w.Physical.DamageGate(gate.Key, 1));
        });
        world.Fixtures.RegisterSite(world, data, 0);
        world.RunTick();
        var state = Rec("gate-save", FcsRecordType.GamestateBuilding);
        var records = new Dictionary<string, FcsRecord> { [gate.Key] = state };
        world.Fixtures.WriteBuilding(gate.Key, state);
        world.Fixtures.WriteOwners(data, records);
        using var restored = Scene(data, 1, w =>
        {
            Assert.Equal(archive, w.Physical.GetOwner(gate.Key));
            Assert.Equal("wc.doc:gate", Assert.Single(w.Physical.QueryItems(box)).ModTag);
            Assert.Equal(archive, w.Fixtures.Find(box)!.Owner);
            Assert.True(w.Fixtures.Find(gate.Key + "#0")!.DoorBroken);
        });
        restored.Fixtures.Saved = records;
        restored.Fixtures.Items = data.Items;
        restored.Fixtures.ReadTitles(data, records);
        restored.Fixtures.RegisterSite(restored, data, 0);
        restored.RunTick();
    }

    [Fact]
    public void Barter_can_exchange_the_last_two_occupied_cells_and_rolls_back_an_inexact_cash_payment()
    {
        var data = TradeTests.Data();
        CharacterId seller = default, buyer = default;
        using var world = Scene(data, 4, w =>
        {
            Assert.True(w.Physical.SpawnItem(seller, "junk-t", "seal", 1));
            Assert.True(w.Physical.SpawnItem(buyer, "cats-t", "", 10));
            var goods = Assert.Single(w.Physical.QueryItems(seller));
            Assert.False(w.Physical.Barter(seller, buyer, goods, 1, 5));
            Assert.Same(goods, Assert.Single(w.Physical.QueryItems(seller)));
            Assert.Equal(10, Assert.Single(w.Physical.QueryItems(buyer)).Quantity);
            Assert.True(w.Physical.Barter(seller, buyer, goods, 1, 10));
            Assert.Equal("seal", Assert.Single(w.Physical.QueryItems(buyer)).ModTag);
            var coins = Assert.Single(w.Physical.QueryItems(seller));
            Assert.Equal("cats-t", coins.Record);
            Assert.Equal(10, coins.Quantity);
        });
        seller = Spawn(world, data.FactionIndex("f-t"), 1);
        buyer = Spawn(world, data.PlayerFaction, 1);
        world.RunTick();
    }

    [Fact]
    public void Exchange_uses_building_stock_rules_then_any_box_then_the_personal_bag_and_refreshes_the_live_view()
    {
        var data = TradeTests.Data(
            Rec("weapons-box", FcsRecordType.Building, r =>
            {
                r.Bools["has inventory"] = true;
                r.Ints["itemtype limit"] = (int)FcsRecordType.Weapon;
            }),
            Rec("cloth-box", FcsRecordType.Building, r =>
            {
                r.Bools["has inventory"] = true;
                r.References["functionality"] = [new("storage-fn", 0, 0, 0)];
                r.References["limit inventory"] = [new("cloth-t", 0, 0, 0)];
            }),
            Rec("storage-fn", FcsRecordType.BuildingFunctionality, r => r.Ints["function"] = TownBuildings.ResourceStorageFunction));
        var home = new TownBuilding("shop", "shop", "Shop", default, 0, true, false, [])
        {
            Fixtures =
            [
                new("weapons", "weapons-box", false, default, 0) { Function = TownBuildings.ShopFunction, StorageWidth = 1, StorageHeight = 1 },
                new("cloth", "cloth-box", false, default, 0) { Function = TownBuildings.ShopFunction, StorageWidth = 2, StorageHeight = 1 },
            ],
        };
        var trade = new TradeSystem(data);
        using var world = ExchangeScene(data, (w, player, npc, squad) =>
        {
            var shop = squad.Shop = Shop.ForBuilding(home, new(0, squad.Faction))!;
            var boxes = trade.BoxesOf(w, shop, out bool loaded);
            Assert.True(loaded);
            var weapons = boxes[0].Grid;
            var cloth = boxes[1].Grid;
            var stock = data.Items.Create("cloth-t", 6)!;
            Assert.True(cloth.Add(stock));

            var bag = new Inventory();
            var personal = w.Characters.Cold(npc.Slot)!.Inventory = new Inventory(1, 1);
            Assert.True(personal.Add(new ItemInstance { Record = "blocker" }));
            personal.Items.Add(new ItemInstance { Record = "bag", Section = "backpack_attach", Contents = bag });

            var goods = w.Characters.Cold(player.Slot)!.Inventory!;
            var matching = data.Items.Create("cloth-t")!;
            matching.ModTag = "sale";
            var unmatched = data.Items.Create("junk-t")!;
            var overflow = data.Items.Create("ration-t")!;
            foreach (var item in new[] { matching, unmatched, overflow }) Assert.True(goods.Add(item));
            Assert.True(w.Physical.OpenLocalTrade(player, npc));
            Assert.True(shop.View.Live);
            Assert.Equal(6, Assert.Single(shop.Stock.Items).Quantity);
            ulong stockRevision = w.InventoryRevision(cloth);

            var terms = new PhysicalExchangeTerms([Offer(matching, 0), Offer(unmatched, 1), Offer(overflow, 2)],
                [Offer(stock, -1, 2, w.Physical.ItemReference(stock))], w.InventoryRevision(goods), 0, 17);
            Assert.Equal(PhysicalExchangeFailure.None, w.Physical.Exchange(PlayerId.Local, player, npc, terms, commit: true).Failure);

            Assert.Equal(("cloth-t", 2), (Assert.Single(goods.Items).Record, goods.Items[0].Quantity));
            Assert.Same(stock, cloth.Items[0]);
            Assert.Equal(4, stock.Quantity);
            Assert.Same(matching, cloth.Items[1]);
            Assert.Same(unmatched, Assert.Single(weapons.Items));
            Assert.Same(overflow, Assert.Single(bag.Items));
            Assert.NotEqual(stockRevision, w.InventoryRevision(cloth));
            Assert.Equal((83L, 57L), (w.Player.Money, squad.Money));
            Assert.True(shop.View.Live);
            Assert.Equal(5, shop.Stock.Items.Where(i => i.Record == "cloth-t").Sum(i => i.Quantity));
            Assert.Contains(shop.Stock.Items, i => i.Record == "junk-t");
            Assert.DoesNotContain(shop.Stock.Items, i => i.Record == "ration-t");
        });
        world.AddSystem(trade);
        world.Fixtures.RegisterSite(world, data, 0);
        world.Fixtures.RegisterAdded(world, data, 0, home);
        world.RunTick();
    }

    [Fact]
    public void Exchange_buys_and_sells_squad_stock_and_pays_from_the_squad_wallet()
    {
        var data = TradeTests.Data();
        using var world = ExchangeScene(data, (w, player, npc, squad) =>
        {
            var shop = squad.Shop = new Shop { Terms = new(0, squad.Faction) };
            var goods = w.Characters.Cold(player.Slot)!.Inventory!;
            var sale = data.Items.Create("junk-t")!;
            var purchase = data.Items.Create("cloth-t")!;
            Assert.True(goods.Add(sale));
            Assert.True(shop.Stock.Add(purchase));
            var buy = Offer(purchase, 0, stamp: w.Physical.ItemReference(purchase));
            var terms = new PhysicalExchangeTerms([Offer(sale, 0)], [buy], w.InventoryRevision(goods), 0, -25);

            Assert.Equal(PhysicalExchangeFailure.StaleGoods, w.Physical.Exchange(PlayerId.Local, player, npc,
                terms with { Receive = [buy, buy] }, commit: true).Failure);
            Assert.Equal(PhysicalExchangeFailure.None, w.Physical.Exchange(PlayerId.Local, player, npc, terms, commit: false).Failure);
            Assert.Same(sale, Assert.Single(goods.Items));
            Assert.Same(purchase, Assert.Single(shop.Stock.Items));
            Assert.Equal((100L, 40L), (w.Player.Money, squad.Money));

            Assert.Equal(PhysicalExchangeFailure.None, w.Physical.Exchange(PlayerId.Local, player, npc, terms, commit: true).Failure);
            Assert.Same(purchase, Assert.Single(goods.Items));
            Assert.Same(sale, Assert.Single(shop.Stock.Items));
            Assert.Empty(w.Characters.Cold(npc.Slot)!.Inventory!.Items);
            Assert.Equal((125L, 15L), (w.Player.Money, squad.Money));
        });
        world.RunTick();
    }

    [Fact]
    public void Exchange_with_a_shop_guard_uses_only_personal_goods_and_coins()
    {
        var data = TradeTests.Data(Rec("keeper", FcsRecordType.Character, r => r.Bools["is trader"] = true));
        CharacterId player = default, keeper = default, guard = default;
        int faction = data.FactionIndex("f-t");
        var shop = new Shop { Terms = new(0, faction) };
        var squad = new Squad { Id = 1, TemplateId = "shop", Faction = faction, Shop = shop, Money = 5000 };
        using var world = Scene(data, 1, w =>
        {
            var physical = w.Physical;
            var goods = w.Characters.Cold(player.Slot)!.Inventory!;
            var bag = w.Characters.Cold(guard.Slot)!.Inventory!;
            var stock = data.Items.Create("cloth-t")!;
            var gift = data.Items.Create("junk-t")!;
            var sale = data.Items.Create("ration-t")!;
            var coins = data.Items.EnumerateMoney(12).Single();
            Assert.True(shop.Stock.Add(stock));
            Assert.True(goods.Add(gift));
            Assert.True(goods.Add(sale));
            Assert.True(bag.Add(coins));
            Assert.Equal(5000, physical.ExchangeFunds(keeper));
            Assert.Equal(12, physical.ExchangeFunds(guard));

            var terms = new PhysicalExchangeTerms([Offer(gift, 0)], [], w.InventoryRevision(goods), 0, 9);
            PhysicalExchangeFailure Exchange(PhysicalExchangeTerms offer, bool commit) =>
                physical.Exchange(PlayerId.Local, player, guard, offer, commit).Failure;
            var shelfOffer = Offer(stock, 0, stamp: physical.ItemReference(stock));
            Assert.Equal(PhysicalExchangeFailure.StaleGoods, Exchange(terms with { Receive = [shelfOffer] }, true));
            Assert.Equal(PhysicalExchangeFailure.None, Exchange(terms, false));
            Assert.Equal((100L, 5000L, 12L), (w.Player.Money, squad.Money, physical.ExchangeFunds(guard)));
            Assert.Same(coins, Assert.Single(bag.Items));
            Assert.Equal(PhysicalExchangeFailure.None, Exchange(terms, true));
            Assert.Equal((91L, 5000L, 21L), (w.Player.Money, squad.Money, physical.ExchangeFunds(guard)));
            Assert.Equal([coins, gift], bag.Items);
            Assert.Equal(21, coins.Quantity);

            terms = new([Offer(sale, 0)], [], w.InventoryRevision(goods), 0, -22);
            Assert.Equal(PhysicalExchangeFailure.Payment, Exchange(terms, false));
            Assert.Equal(PhysicalExchangeFailure.Payment, Exchange(terms, true));
            Assert.Equal((91L, 5000L, 21L), (w.Player.Money, squad.Money, physical.ExchangeFunds(guard)));
            Assert.Same(sale, Assert.Single(goods.Items));
            terms = terms with { Cats = -21 };
            Assert.Equal(PhysicalExchangeFailure.None, Exchange(terms, false));
            Assert.Equal((91L, 5000L, 21L), (w.Player.Money, squad.Money, physical.ExchangeFunds(guard)));
            Assert.Equal(PhysicalExchangeFailure.None, Exchange(terms, true));
            Assert.Equal((112L, 5000L, 0L), (w.Player.Money, squad.Money, physical.ExchangeFunds(guard)));
            Assert.Equal([gift, sale], bag.Items);
            Assert.Same(stock, Assert.Single(shop.Stock.Items));
            Assert.Equal(PhysicalExchangeFailure.Payment, Exchange(terms with { Give = [], Cats = 1 }, true));
            Assert.Equal((112L, 5000L), (w.Player.Money, squad.Money));
        }, new DialogueSystem(data));
        world.Player.Faction = data.PlayerFaction;
        world.Player.Money = 100;
        world.Squads.Add(squad);
        player = Spawn(world, data.PlayerFaction, 2, player: true);
        keeper = Spawn(world, faction, 2);
        guard = Spawn(world, faction, 2);
        world.Characters.Cold(keeper.Slot)!.RecordId = "keeper";
        world.Characters.Cold(keeper.Slot)!.SquadId = world.Characters.Cold(guard.Slot)!.SquadId = squad.Id;
        squad.Members.AddRange([keeper, guard]);
        squad.Leader = keeper;
        world.RunTick();
    }

    [Fact]
    public void Exchange_removes_a_worn_weapon_and_refreshes_equipment_but_refuses_protected_gear()
    {
        var data = TradeTests.Data();
        using var world = ExchangeScene(data, (w, player, npc, _) =>
        {
            var wearer = w.Characters.Cold(npc.Slot)!;
            var gear = wearer.Inventory!;
            var weapon = data.Items.Create("katana-t")!;
            weapon.Section = "hip";
            var locked = new ItemInstance { Record = "shackles", Section = "boots", Lock = new LockState { Locked = true, Level = 10 } };
            var bag = new ItemInstance { Record = "bag", Section = "backpack_attach", Contents = new Inventory() };
            Assert.True(bag.Contents.AddTo("backpack_content", data.Items.Create("ration-t")!));
            var limb = new ItemInstance { Record = "prosthetic", Section = "left_arm_replace" };
            gear.Items.AddRange([weapon, locked, bag, limb]);
            new CharacterAssembly(data).RefreshEquipment(wearer);
            Assert.NotNull(wearer.Fighter!.HipWeapon);
            Assert.True(locked.LockedOn);

            foreach (var item in new[] { locked, bag, limb })
            {
                var rejected = new PhysicalExchangeTerms([], [Offer(item, -1, stamp: w.Physical.ItemReference(item))], 0, 0, 0);
                Assert.Equal(PhysicalExchangeFailure.StaleGoods, w.Physical.Exchange(PlayerId.Local, player, npc, rejected, commit: true).Failure);
            }
            var terms = new PhysicalExchangeTerms([], [Offer(weapon, -1, stamp: w.Physical.ItemReference(weapon))], 0, 0, 0);
            Assert.Equal(PhysicalExchangeFailure.None, w.Physical.Exchange(PlayerId.Local, player, npc, terms, commit: true).Failure);
            Assert.Equal([locked, bag, limb], gear.Items);
            Assert.Null(wearer.Fighter!.HipWeapon);
            Assert.Same(weapon, Assert.Single(w.Characters.Cold(player.Slot)!.Inventory!.Items));
            Assert.Equal("main", weapon.Section);
        });
        world.RunTick();
    }

    [Fact]
    public void Exchange_swaps_full_grids_without_coin_cells_and_rolls_back_insufficient_squad_funds()
    {
        var data = TradeTests.Data();
        using var world = ExchangeScene(data, (w, player, npc, squad) =>
        {
            var goods = w.Characters.Cold(player.Slot)!.Inventory!;
            var other = w.Characters.Cold(npc.Slot)!.Inventory!;
            var sale = data.Items.Create("junk-t")!;
            var purchase = data.Items.Create("ration-t")!;
            Assert.True(goods.Add(sale));
            Assert.True(other.Add(purchase));
            foreach (var grid in new[] { goods, other })
                for (int i = 1; i < 80; i++) Assert.True(grid.Add(new ItemInstance { Record = "filler" }));

            var terms = new PhysicalExchangeTerms([Offer(sale, 0)], [Offer(purchase, 0)], w.InventoryRevision(goods), w.InventoryRevision(other), -41);
            Assert.Equal(PhysicalExchangeFailure.StaleGoods, w.Physical.Exchange(PlayerId.Local, player, npc,
                terms with { NpcRevision = 0 }, commit: true).Failure);
            Assert.Equal(PhysicalExchangeFailure.Payment, w.Physical.Exchange(PlayerId.Local, player, npc, terms, commit: true).Failure);
            Assert.Equal((terms.PlayerRevision, terms.NpcRevision), (w.InventoryRevision(goods), w.InventoryRevision(other)));
            Assert.Same(sale, goods.Items[0]);
            Assert.Same(purchase, other.Items[0]);
            Assert.Equal((100L, 40L), (w.Player.Money, squad.Money));

            Assert.Equal(PhysicalExchangeFailure.None, w.Physical.Exchange(PlayerId.Local, player, npc, terms with { Cats = -40 }, commit: true).Failure);
            Assert.Equal((80, 80), (goods.Items.Count, other.Items.Count));
            Assert.Same(purchase, goods.Items[^1]);
            Assert.Same(sale, other.Items[^1]);
            Assert.DoesNotContain(goods.Items.Concat(other.Items), i => i.Record == "cats-t");
            Assert.Equal((140L, 0L), (w.Player.Money, squad.Money));
        });
        world.RunTick();
    }

    /// <summary>
    /// Creates nearby exchange parties with normal inventory grids and funded faction and squad accounts.
    /// </summary>
    static SimWorld ExchangeScene(PopulationData data, Action<SimWorld, CharacterId, CharacterId, Squad> exchange)
    {
        int faction = data.FactionIndex("f-t");
        CharacterId player = default, npc = default;
        var squad = new Squad { Id = 1, TemplateId = "exchange-npc", Faction = faction, Town = 0, Money = 40 };
        var world = Scene(data, 1, w => exchange(w, player, npc, squad));
        world.Player.Faction = data.PlayerFaction;
        world.Player.Money = 100;
        world.Squads.Add(squad);
        player = Spawn(world, data.PlayerFaction, Inventory.MainWidth, player: true);
        npc = Spawn(world, faction, Inventory.MainWidth);
        world.Characters.Cold(player.Slot)!.Inventory = new Inventory();
        var partner = world.Characters.Cold(npc.Slot)!;
        partner.Inventory = new Inventory();
        partner.SquadId = squad.Id;
        squad.Members.Add(npc);
        squad.Leader = npc;
        return world;
    }

    /// <summary>
    /// Offers the current stack state by position or by an issued reference stamp.
    /// </summary>
    static PlayerTradeItemOffer Offer(ItemInstance item, int index, int count = 1, ulong stamp = 0) =>
        new(new InventoryItemToken(index, item.Record, item.Section, item.X, item.Y, item.Quantity, item.Quality)
            { ModTag = item.ModTag, ReferenceStamp = stamp }, count);

    [Fact]
    public void Encounter_wounds_reach_the_native_limb_and_are_independent_of_worker_count()
    {
        Assert.Equal(Run(1), Run(4));

        static ulong Run(int threads)
        {
            using var world = DuelFixture.NewWorld(1234, threads, out _);
            var id = DuelFixture.Spawn(world, new Combatant(), default);
            world.AddSystem(new Serial(w =>
            {
                var limb = w.Characters.Cold(id.Slot)!.Medical!.LimbPart(2)!;
                float before = limb.Flesh;
                Assert.False(w.Physical.ApplyLimbDamage(id, 4, 5));
                Assert.False(w.Physical.ApplyLimbDamage(id, 2, float.PositiveInfinity));
                Assert.True(w.Physical.ApplyLimbDamage(id, 2, 7));
                Assert.Equal(before - 7, limb.Flesh);
            }));
            world.RunTick();
            return world.StateHash();
        }
    }

    [Fact]
    public void Changing_an_NPC_platoon_keeps_the_character_and_tagged_inventory_in_its_new_saved_squad()
    {
        var data = TradeTests.Data(Rec("messenger", FcsRecordType.Character), Rec("guard", FcsRecordType.Character),
            Rec("patrol", FcsRecordType.SquadTemplate));
        int originalFaction = data.FactionIndex("f-t"), faction = data.RegisterFaction("new-guild", "New Guild", originalFaction);
        using var world = Scene(data, 4, _ => { });
        world.Player.Faction = data.PlayerFaction;
        Squad Make(int owner)
        {
            var platoon = new Platoon { Id = world.Platoons.NextId(), Origin = 0, Faction = owner, TemplateId = "patrol", Key = 1, State = PlatoonState.Loaded };
            var squad = new Squad { Id = world.Squads.NextId(), Faction = owner, Town = 0, TemplateId = "patrol", PlatoonId = platoon.Id };
            platoon.SquadId = squad.Id;
            world.Platoons.Add(platoon);
            world.Squads.Add(squad);
            return squad;
        }
        CharacterId Join(Squad squad, string record)
        {
            var cold = new CharacterCold { Faction = squad.Faction, Name = record, RecordId = record, SquadId = squad.Id, Inventory = new Inventory() };
            var id = world.Characters.Spawn(new CharacterHot { Health = 100 }, cold, 0);
            squad.Members.Add(id);
            squad.Leader = id;
            return id;
        }
        var old = Make(originalFaction);
        var destination = Make(faction);
        var person = Join(old, "messenger");
        var guard = Join(destination, "guard");
        var identity = world.LastingIds.GetOrGive(person);
        world.AddSystem(new Serial(w =>
        {
            Assert.True(w.Physical.SpawnItem(person, "cloth-t", "orders", 1));
            Assert.True(w.Physical.JoinNpcPlatoon(person, destination.PlatoonId, true));
            Assert.Equal(identity, w.Characters.Cold(person.Slot)!.LastingId);
            Assert.Empty(old.Members);
            Assert.Equal(person, destination.Leader);
            Assert.Equal((int)SquadRole.Squad1, w.Characters.Cold(guard.Slot)!.Role);
            Assert.Equal("orders", Assert.Single(w.Physical.QueryItems(person)).ModTag);
        }));
        world.RunTick();
        var save = SaveCapture.Capture(world, data, new SaveClock(1, 1, 0));
        var saved = Assert.Single(save.Platoons, p => p.Characters.Any(c => c.Name == "messenger"));
        Assert.Equal("new-guild", saved.FactionId);
        Assert.Contains(saved.Characters, c => c.Name == "guard");
    }
}
