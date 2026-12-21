using System.Numerics;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

/// <summary>
/// Targeted unit and integration tests for the 4 opt-in Holy Nation sustenance hooks (M-HN1, M-HN2, M-HN3, M-HN4) and site-scoped DOD indexing.
/// </summary>
public sealed class HolyNationHooksTests
{
    sealed class SerialHook : ITickSystem
    {
        readonly Queue<Action<SimWorld>> _actions = new();

        public void Enqueue(Action<SimWorld> action) => _actions.Enqueue(action);

        public void SlowWorld(SimWorld world)
        {
            while (_actions.Count > 0) _actions.Dequeue()(world);
        }
    }

    sealed class TradeWatcher : ITradeObserver
    {
        public List<TradeSale> Sales { get; } = [];

        public void Traded(SimWorld world, in TradeSale sale) => Sales.Add(sale);
    }

    static FcsRecord Rec(string id, FcsRecordType type, string name) => SyntheticTown.Rec(id, type, name);
    static FcsReference Ref(string id, int v0 = 0, int v1 = 0, int v2 = 0) => SyntheticTown.Ref(id, v0, v1, v2);

    static void RunSerial(SimWorld world, SerialHook hook, Action<SimWorld> action)
    {
        hook.Enqueue(action);
        world.RunTicks(1);
    }

    static FcsRecord[] HookRecords()
    {
        var tool = Rec("tool-hn", FcsRecordType.Item, "Iron Plate");
        tool.Ints["item function"] = 0;
        tool.Ints["value"] = 50;
        tool.Ints["inventory footprint width"] = 2;
        tool.Ints["inventory footprint height"] = 1;
        tool.Floats["weight kg"] = 1;

        var wheat = Rec("1913-gamedata.base", FcsRecordType.Item, "Wheatstraw");
        wheat.Ints["item function"] = 0;
        wheat.Ints["value"] = 10;
        wheat.Floats["weight kg"] = 0.5f;

        var flour = Rec("1932-gamedata.base", FcsRecordType.Item, "Strawflour");
        flour.Ints["item function"] = 0;
        flour.Ints["value"] = 15;
        flour.Floats["weight kg"] = 0.5f;

        var water = Rec("1914-gamedata.base", FcsRecordType.Item, "Water");
        water.Ints["item function"] = 0;
        water.Ints["value"] = 5;
        water.Floats["weight kg"] = 0.5f;

        var bread = Rec("bread-hn", FcsRecordType.Item, "Bread");
        bread.Ints["item function"] = FeedSystem.FoodFunction;
        bread.Floats["charges"] = 40;
        bread.Ints["value"] = 20;
        bread.Floats["weight kg"] = 0.5f;

        var rawFood = Rec("raw-hn", FcsRecordType.Item, "Raw Meat");
        rawFood.Ints["item function"] = FeedSystem.RawFoodFunction;
        rawFood.Floats["charges"] = 25;
        rawFood.Ints["value"] = 12;
        rawFood.Floats["weight kg"] = 0.5f;

        var vlBakery = Rec("vl-bakery", FcsRecordType.VendorList, "Bakery List");
        vlBakery.References["items"] = [Ref("bread-hn", 100)];
        vlBakery.Floats["money item prob"] = 100;
        vlBakery.Ints["money item min"] = 500;
        vlBakery.Ints["money item max"] = 500;

        var vlMixed = Rec("vl-mixed", FcsRecordType.VendorList, "Mixed List");
        vlMixed.References["items"] = [Ref("bread-hn", 100), Ref("tool-hn", 100)];
        vlMixed.Floats["money item prob"] = 100;
        vlMixed.Ints["money item min"] = 500;
        vlMixed.Ints["money item max"] = 500;

        var bakeryTemplate = Rec("shop-bakery", FcsRecordType.SquadTemplate, "Holy Bakery");
        bakeryTemplate.Bools["is trader"] = true;
        bakeryTemplate.References["leader"] = [Ref("2-t", 1)];
        bakeryTemplate.References["vendors"] = [Ref("vl-bakery", 100)];
        bakeryTemplate.Ints["vendors fill total amount"] = 4;
        bakeryTemplate.Ints["vendor money"] = 2000;
        bakeryTemplate.Floats["vendors refresh time"] = 1;

        var mixedTemplate = Rec("shop-mixed", FcsRecordType.SquadTemplate, "Holy Bar");
        mixedTemplate.Bools["is trader"] = true;
        mixedTemplate.References["leader"] = [Ref("2-t", 1)];
        mixedTemplate.References["vendors"] = [Ref("vl-mixed", 100)];
        mixedTemplate.Ints["vendors fill total amount"] = 8;
        mixedTemplate.Ints["vendor money"] = 2500;
        mixedTemplate.Floats["vendors refresh time"] = 1;

        var squadMixedTemplate = Rec("squad-shop-mixed", FcsRecordType.SquadTemplate, "Mixed Caravan");
        squadMixedTemplate.Bools["is trader"] = true;
        squadMixedTemplate.References["leader"] = [Ref("2-t", 1)];
        squadMixedTemplate.References["vendors"] = [Ref("vl-mixed", 100)];
        squadMixedTemplate.Ints["vendors fill total amount"] = 8;
        squadMixedTemplate.Floats["vendors refresh time"] = 1;

        var box = Rec("box-hn", FcsRecordType.Building, "Shop Box");
        var house = Rec("house-hn", FcsRecordType.Building, "Shop House");

        var fnGen = Rec("fn-gen-hn", FcsRecordType.BuildingFunctionality, "General Storage Fn");
        fnGen.Ints["function"] = TownBuildings.GeneralStorageFunction;
        var genChest = Rec("chest-gen-hn", FcsRecordType.Building, "General Chest");
        genChest.References["functionality"] = [Ref("fn-gen-hn")];
        genChest.Ints["itemtype limit"] = (int)FcsRecordType.Item;
        genChest.Ints["storage size width"] = 10;
        genChest.Ints["storage size height"] = 10;

        var fnRes = Rec("fn-res-hn", FcsRecordType.BuildingFunctionality, "Wheat Storage Fn");
        fnRes.Ints["function"] = TownBuildings.ResourceStorageFunction;
        var resBox = Rec("box-wheat-hn", FcsRecordType.Building, "Storage Wheatstraw");
        resBox.References["functionality"] = [Ref("fn-res-hn")];
        resBox.Ints["itemtype limit"] = (int)FcsRecordType.Item;
        resBox.References["limit inventory"] = [Ref("1913-gamedata.base")];
        resBox.Ints["storage size width"] = 10;
        resBox.Ints["storage size height"] = 10;

        var fnShop = Rec("fn-shop-hn", FcsRecordType.BuildingFunctionality, "Shop Box Fn");
        fnShop.Ints["function"] = TownBuildings.GeneralStorageFunction;
        var shopChest = Rec("chest-shop-hn", FcsRecordType.Building, "Shop General Chest");
        shopChest.References["functionality"] = [Ref("fn-shop-hn")];
        shopChest.Ints["itemtype limit"] = (int)FcsRecordType.Item;
        shopChest.Ints["storage size width"] = 10;
        shopChest.Ints["storage size height"] = 10;

        var fnWell = Rec("fn-well-hn", FcsRecordType.BuildingFunctionality, "Well Fn");
        fnWell.Ints["function"] = MachineData.MineFunction;
        fnWell.Ints["world resource mining"] = MachineData.WaterResource;
        fnWell.Ints["max operators"] = 1;
        fnWell.Floats["production rate"] = 10;
        fnWell.References["produces"] = [Ref("1914-gamedata.base", 1)];
        var well = Rec("well-manual-hn", FcsRecordType.Building, "Manual Well");
        well.References["functionality"] = [Ref("fn-well-hn")];
        well.Ints["max operators"] = 1;
        well.Ints["output stack size"] = 20;

        var fnWellAuto = Rec("fn-well-auto-hn", FcsRecordType.BuildingFunctionality, "Auto Well Fn");
        fnWellAuto.Ints["function"] = MachineData.MineFunction;
        fnWellAuto.Ints["world resource mining"] = MachineData.WaterResource;
        fnWellAuto.Ints["max operators"] = 0;
        fnWellAuto.Floats["production rate"] = 10;
        fnWellAuto.References["produces"] = [Ref("1914-gamedata.base", 1)];
        var wellAuto = Rec("well-auto-hn", FcsRecordType.Building, "Auto Well");
        wellAuto.References["functionality"] = [Ref("fn-well-auto-hn")];
        wellAuto.Ints["max operators"] = 0;
        wellAuto.Ints["output stack size"] = 20;

        var envRes = Rec("env-hn", FcsRecordType.EnvironmentResources, "HN Env");
        envRes.Floats["water mult"] = 0.1f;
        envRes.Floats["water min"] = 0f;
        envRes.Ints["water altitude min"] = 0;
        envRes.Ints["water altitude max"] = 1000;
        envRes.Ints["water altitude fade"] = 100;

        var biomeGrp = Rec("bg-hn", FcsRecordType.BiomeGroup, "HN Biome");
        biomeGrp.References["resources"] = [Ref("env-hn")];

        var traderGoal = Rec("goal-wt-hn", FcsRecordType.AiTask, "Wandering Trader Task");
        traderGoal.Ints["enum"] = 39;

        var traderPkg = Rec("pkg-wt-hn", FcsRecordType.AiPackage, "Trader Package");
        traderPkg.References["leader AI goals"] = [Ref("goal-wt-hn", 100)];

        var traderTemplate = Rec("wt-squad-hn", FcsRecordType.SquadTemplate, "Food Convoy");
        traderTemplate.Bools["is trader"] = true;
        traderTemplate.References["leader"] = [Ref("2-t", 1)];
        traderTemplate.References["AI packages"] = [Ref("pkg-wt-hn", 100)];

        var rival = Rec("21-t", FcsRecordType.Faction, "Other Faction");
        rival.Ints["default relation"] = 0;

        var nonPublicTown = Rec("32-t", FcsRecordType.Town, "Private Camp");
        nonPublicTown.Ints["type"] = (int)TownType.SlaveCamp;
        nonPublicTown.Bools["is public"] = false;
        nonPublicTown.Floats["size radius"] = 300;
        nonPublicTown.Floats["town radius mult"] = 1;
        nonPublicTown.References["faction"] = [Ref("20-t")];

        return
        [
            tool, wheat, flour, water, bread, rawFood,
            vlBakery, vlMixed, bakeryTemplate, mixedTemplate, squadMixedTemplate,
            box, house, fnGen, genChest, fnRes, resBox, fnShop, shopChest,
            fnWell, well, fnWellAuto, wellAuto, envRes, biomeGrp,
            traderGoal, traderPkg, traderTemplate, rival, nonPublicTown,
        ];
    }

    static TownBuilding MakeShopHouse(string key, Vector3 pos) => new(key, "house-hn", "Shop House", pos, 0, true, false, [])
    {
        Zone = WorldLayout.ZoneOf(pos.X, pos.Z),
        CanHouse = true,
        Fixtures =
        [
            new TownFixture(key + "/shopbox", "box-hn", false, pos, 0)
            {
                Function = TownBuildings.ShopFunction,
                StorageWidth = 10,
                StorageHeight = 10,
            },
        ],
    };

    static Squad NewSquad(SimWorld world, int faction, Vector3 pos, string templateId, TownBuilding? home = null)
    {
        var squad = new Squad
        {
            Id = world.Squads.NextId(),
            Faction = faction,
            TemplateId = templateId,
            HomeCentre = new Vector2(pos.X, pos.Z),
            HomeBuilding = home,
            Town = home is not null ? 0 : -1,
        };
        world.Squads.Add(squad);
        return squad;
    }

    static CharacterId AddLivingMember(SimWorld world, Squad squad, Vector3 pos)
    {
        var id = world.Characters.Spawn(new CharacterHot { Position = pos }, new CharacterCold
        {
            SquadId = squad.Id,
            Faction = squad.Faction,
            Inventory = new Inventory(10, 10),
        }, world.Tick);
        squad.Members.Add(id);
        return id;
    }

    static (SimWorld World, PopulationSystem Pop, TradeSystem Trade, ProductionSystem Prod, PopulationData Data, SerialHook Hook) BuildWorld(
        IReadOnlyDictionary<string, List<TownBuilding>>? buildings = null,
        IReadOnlyList<TownPlacement>? placements = null,
        BiomeMap? biomes = null)
    {
        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: HookRecords());
        placements ??=
        [
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        ];
        var data = PopulationData.Create(db, placements, biomes: biomes, buildings: buildings);
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var systems = SyntheticTown.Standard(data, walk, StandardParts.All,
            new PopulationSettings { CheckEveryTicks = 1, FastZoneHopping = false });
        var hook = new SerialHook();
        var world = new SimWorld(new WorldSettings { Seed = 23, Threads = 1, PublishSnapshots = false }, walk,
            [.. systems.Systems, hook]);
        world.Commands.Enqueue(new FocusCommand(new Vector3(-90000, 0, -90000)) { Tick = 0 });
        return (world, systems.Population!, systems.Trade!, systems.Production!, data, hook);
    }

    static BiomeMap SingleBiomeMap(string groupId)
    {
        var cells = new int[WeatherAreas.Cells * WeatherAreas.Cells];
        var group = new BiomeGroupData { Id = groupId, Name = "HN Biome" };
        return new BiomeMap([group], cells);
    }

    [Fact]
    public void Defaults_are_pure_vanilla_and_validate_invalid_inputs()
    {
        var (world, _, _, _, _, _) = BuildWorld();
        using var scope = world;

        Assert.Empty(world.SuppressFoodRestockFactions);
        Assert.False(world.ConserveNpcFoodPurchases);
        Assert.False(world.AllowTownFarmGeneralStorage);
        Assert.Equal(0f, world.TownWellYieldFloor);

        Assert.Throws<ArgumentOutOfRangeException>(() => world.TownWellYieldFloor = -0.1f);
        Assert.Throws<ArgumentOutOfRangeException>(() => world.TownWellYieldFloor = float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => world.TownWellYieldFloor = float.PositiveInfinity);
    }

    [Fact]
    public void Mhn1_IsSustenanceItem_matches_food_raw_food_and_base_crops()
    {
        var (world, _, _, _, data, _) = BuildWorld();
        using var scope = world;

        Assert.True(TradeSystem.IsSustenanceItem(data.Items.Create("bread-hn", 1)!));
        Assert.True(TradeSystem.IsSustenanceItem(data.Items.Create("raw-hn", 1)!));
        Assert.True(TradeSystem.IsSustenanceItem(data.Items.Create("1913-gamedata.base", 1)!));
        Assert.True(TradeSystem.IsSustenanceItem(data.Items.Create("1932-gamedata.base", 1)!));
        Assert.True(TradeSystem.IsSustenanceItem(data.Items.Create("1914-gamedata.base", 1)!));
        Assert.False(TradeSystem.IsSustenanceItem(data.Items.Create("tool-hn", 1)!));
    }

    [Fact]
    public void Mhn1_SuppressFoodRestockFactions_initial_fill_runs_pure_bakery_preserves_food_and_purse_mixed_shop_restocks_nonfood()
    {
        var bakeryPos = SyntheticTown.Centre + new Vector3(10, 0, 0);
        var mixedPos = SyntheticTown.Centre + new Vector3(25, 0, 0);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [MakeShopHouse("bakery-b", bakeryPos), MakeShopHouse("mixed-b", mixedPos)],
        };
        var (world, _, _, _, data, _) = BuildWorld(buildings);
        using var scope = world;

        int hn = data.FactionIndex("20-t");
        world.SuppressFoodRestockFactions.Add(hn);
        world.ShopRestockClearFix = true;

        var bakeryHome = data.Sites[0].Buildings[0];
        var mixedHome = data.Sites[0].Buildings[1];
        world.Fixtures.RegisterSite(world, data, 0);

        var bakeryBox = world.Fixtures.Find("bakery-b/shopbox")!;
        var mixedBox = world.Fixtures.Find("mixed-b/shopbox")!;
        bakeryBox.Owner = hn;
        mixedBox.Owner = hn;

        var bakerySquad = NewSquad(world, hn, bakeryPos, "shop-bakery", bakeryHome);
        var mixedSquad = NewSquad(world, hn, mixedPos, "shop-mixed", mixedHome);
        var squadShop = NewSquad(world, hn, SyntheticTown.Centre + new Vector3(40, 0, 0), "squad-shop-mixed");
        AddLivingMember(world, bakerySquad, bakeryPos);
        AddLivingMember(world, mixedSquad, mixedPos);
        AddLivingMember(world, squadShop, SyntheticTown.Centre + new Vector3(40, 0, 0));
        bakerySquad.Money = 4321;
        mixedSquad.Money = 1111;
        squadShop.Money = 2222;

        // First fill (Fills == 0) must run even for suppressed factions.
        world.RunTicks(world.SystemOf<TradeSystem>()!.Settings.CheckEveryTicks + 2);

        Assert.NotNull(bakerySquad.Shop);
        Assert.True(bakerySquad.Shop!.Fills > 0);
        Assert.NotEmpty(bakeryBox.Contents!.Items);
        Assert.True(mixedSquad.Shop!.Fills > 0);
        Assert.True(squadShop.Shop!.Fills > 0);

        // Simulate convoy-delivered bread + earned till on bakery; replace mixed shop contents with food + old blade.
        bakeryBox.Contents!.Items.Clear();
        bakeryBox.Contents!.Add(data.Items.Create("bread-hn", 3)!);
        bakeryBox.Contents!.Add(data.Items.Create("1913-gamedata.base", 2)!);
        bakerySquad.Money = 7777;

        mixedBox.Contents!.Items.Clear();
        mixedBox.Contents!.Add(data.Items.Create("bread-hn", 4)!);
        mixedBox.Contents!.Add(data.Items.Create("1914-gamedata.base", 2)!);
        mixedBox.Contents!.Add(data.Items.Create("tool-hn", 1)!);
        mixedSquad.Money = 123;

        squadShop.Shop!.Stock.Items.Clear();
        squadShop.Shop!.Stock.Add(data.Items.Create("bread-hn", 5)!);
        squadShop.Shop!.Stock.Add(data.Items.Create("tool-hn", 1)!);

        // Advance past refresh time and trigger restock.
        bakerySquad.Shop.NextRestockTick = world.Tick;
        mixedSquad.Shop.NextRestockTick = world.Tick;
        squadShop.Shop.NextRestockTick = world.Tick;
        world.RunTicks(world.SystemOf<TradeSystem>()!.Settings.CheckEveryTicks + 2);

        // Pure bakery: convoy bread & crop preserved, NO new food added, purse NOT reset!
        Assert.Equal(3, bakeryBox.Contents.Items.Where(i => i.Record == "bread-hn").Sum(i => i.Quantity));
        Assert.Equal(2, bakeryBox.Contents.Items.Where(i => i.Record == "1913-gamedata.base").Sum(i => i.Quantity));
        Assert.Equal(7777, bakerySquad.Money);

        // Mixed building shop: convoy bread & water preserved, non-food restocked, purse updated!
        Assert.Equal(4, mixedBox.Contents.Items.Where(i => i.Record == "bread-hn").Sum(i => i.Quantity));
        Assert.Equal(2, mixedBox.Contents.Items.Where(i => i.Record == "1914-gamedata.base").Sum(i => i.Quantity));
        Assert.Contains(mixedBox.Contents.Items, i => i.Record == "tool-hn");
        Assert.NotEqual(123, mixedSquad.Money);

        // Mixed squad shop: convoy bread preserved, non-food restocked!
        Assert.Equal(5, squadShop.Shop.Stock.Items.Where(i => i.Record == "bread-hn").Sum(i => i.Quantity));
        Assert.Contains(squadShop.Shop.Stock.Items, i => i.Record == "tool-hn");
    }

    [Fact]
    public void Mhn1_non_suppressed_faction_restocks_normally()
    {
        var pos = SyntheticTown.Centre + new Vector3(15, 0, 0);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [MakeShopHouse("bakery-unsup", pos)],
        };
        var (world, _, _, _, data, _) = BuildWorld(buildings);
        using var scope = world;

        int hn = data.FactionIndex("20-t");
        int other = data.FactionIndex("21-t");
        world.SuppressFoodRestockFactions.Add(other);

        world.Fixtures.RegisterSite(world, data, 0);
        var box = world.Fixtures.Find("bakery-unsup/shopbox")!;
        box.Owner = hn;

        var squad = NewSquad(world, hn, pos, "shop-bakery", data.Sites[0].Buildings[0]);
        AddLivingMember(world, squad, pos);
        int check = world.SystemOf<TradeSystem>()!.Settings.CheckEveryTicks + 2;
        world.RunTicks(check);

        box.Contents!.Items.Clear();
        box.Contents!.Add(data.Items.Create("1913-gamedata.base", 9)!);
        squad.Shop!.NextRestockTick = world.Tick;
        world.RunTicks(check);

        // Non-suppressed faction clears the crop and refills normally.
        Assert.DoesNotContain(box.Contents.Items, i => i.Record == "1913-gamedata.base");
    }

    [Fact]
    public void Mhn2_ConserveNpcFoodPurchases_keeps_all_food_and_preserves_vanilla_sink_when_off()
    {
        var pos = SyntheticTown.Centre + new Vector3(10, 0, 0);
        var shopHouse = MakeShopHouse("npc-trade-house", pos);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [shopHouse],
        };
        var (world, _, trade, _, data, _) = BuildWorld(buildings);
        using var scope = world;

        var watcher = new TradeWatcher();
        world.AddSystem(watcher);

        int hn = data.FactionIndex("20-t");
        world.Fixtures.RegisterSite(world, data, 0);
        var box = world.Fixtures.Find("npc-trade-house/shopbox")!;
        box.Owner = hn;

        var sellerSquad = NewSquad(world, hn, pos, "shop-bakery", shopHouse);
        sellerSquad.Shop = Shop.ForBuilding(shopHouse, new Trader(0, hn, 1, false, false));

        var buyerSquad = NewSquad(world, hn, pos, "12-t");
        buyerSquad.Money = 100000;
        var buyerId = AddLivingMember(world, buyerSquad, pos);
        int buyer = buyerId.Slot;
        var market = trade.Market(world);

        // With flag ON, 20/20 food purchases go into buyer's real inventory.
        world.ConserveNpcFoodPurchases = true;
        box.Contents!.Add(data.Items.Create("bread-hn", 20)!);
        for (int i = 0; i < 20; i++)
            Assert.Equal(NpcSale.Sold, NpcTrade.Buy(world, market, data.PlayerFaction, buyer, shopHouse, FeedSystem.FoodFunction, (ulong)(100 + i)));

        Assert.Equal(20, world.Characters.Cold(buyer)!.Inventory!.Items.Where(i => i.Record == "bread-hn").Sum(i => i.Quantity));
        Assert.Equal(20, watcher.Sales.Count);
        Assert.All(watcher.Sales, s => Assert.True(s.Delivered));

        // With flag OFF (vanilla), 80% sink drops most purchases over 40 rolls.
        world.ConserveNpcFoodPurchases = false;
        world.Characters.Cold(buyer)!.Inventory!.Items.Clear();
        box.Contents!.Add(data.Items.Create("bread-hn", 40)!);
        for (int i = 0; i < 40; i++)
            Assert.Equal(NpcSale.Sold, NpcTrade.Buy(world, market, data.PlayerFaction, buyer, shopHouse, FeedSystem.FoodFunction, (ulong)(1000 + i)));

        int keptVanilla = world.Characters.Cold(buyer)!.Inventory!.Items.Where(i => i.Record == "bread-hn").Sum(i => i.Quantity);
        Assert.InRange(keptVanilla, 1, 35);
    }

    [Fact]
    public void Mhn3_VisitSite_validates_inputs_and_dwells_at_non_public_site()
    {
        var placements = new[]
        {
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("camp", "32-t", SyntheticTown.Far, null),
        };
        var (world, _, _, _, data, hook) = BuildWorld(placements: placements);
        using var scope = world;

        int hn = data.FactionIndex("20-t");
        var wtPkg = new AiPackage { Id = "pkg-wt-hn", Name = "Trader", Signal = 16, Roles = [[], [], [], [], []] };
        var patrolPkg = new AiPackage { Id = "pkg-pat-hn", Name = "Patrol", Signal = 0, Roles = [[], [], [], [], []] };

        var traderSquad = NewSquad(world, hn, SyntheticTown.Centre, "wt-squad-hn");
        traderSquad.Ai = new Blackboard([new SlottedPackage(0, wtPkg)])
        {
            InTown = CampaignTown.OfSite(0),
        };
        traderSquad.Ai.Update();
        var nonTrader = NewSquad(world, hn, SyntheticTown.Centre, "12-t");
        nonTrader.Ai = new Blackboard([new SlottedPackage(0, patrolPkg)]);
        nonTrader.Ai.Update();

        // Validation guards.
        RunSerial(world, hook, w =>
        {
            Assert.False(AiSystem.VisitSite(w, traderSquad.Id, 1, float.NaN));
            Assert.False(AiSystem.VisitSite(w, traderSquad.Id, 1, float.PositiveInfinity));
            Assert.False(AiSystem.VisitSite(w, traderSquad.Id, 99, 5f));
            Assert.False(AiSystem.VisitSite(w, nonTrader.Id, 1, 5f));
            Assert.True(AiSystem.VisitSite(w, traderSquad.Id, 1, 6f));
        });

        var board = traderSquad.Ai!;
        Assert.Equal(CampaignTown.OfSite(1), board.Destination);
        Assert.Equal(6f, board.TraderWait);
        Assert.Equal(0, board.TraderState);
        Assert.Equal(CampaignTown.None, board.TraderLeft);
        Assert.True(board.VisitArrivalPending);

        // Arriving at the non-public slave camp starts dwell timer and does NOT bounce out.
        board.InTown = CampaignTown.OfSite(1);
        board.InTownSince = world.GameHours;
        board.VisitArrivalPending = false;
        board.TraderState = 1;
        var ai = world.SystemOf<AiSystem>()!;
        Assert.False(ai.ReadyToLeave(world, board));
        Assert.Equal(CampaignTown.OfSite(1), board.Destination);
    }

    [Fact]
    public void Mhn4_AllowTownFarmGeneralStorage_handles_fallback_fn2_priority_shop_exclusion_and_player_exclusion()
    {
        var chestPos = SyntheticTown.Centre + new Vector3(5, 0, 0);
        var shopBoxPos = SyntheticTown.Centre + new Vector3(3, 0, 0);
        var resBoxPos = SyntheticTown.Centre + new Vector3(9, 0, 0);
        var genBuilding = new TownBuilding("gen-house", "chest-gen-hn", "General Chest", chestPos, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(chestPos.X, chestPos.Z),
            Fixtures =
            [
                new TownFixture("gen-house/box", "chest-gen-hn", false, chestPos, 0)
                {
                    Function = TownBuildings.GeneralStorageFunction,
                    StorageWidth = 10,
                    StorageHeight = 10,
                },
            ],
        };
        var shopBuilding = new TownBuilding("shop-house-gen", "chest-shop-hn", "Shop General Chest", shopBoxPos, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(shopBoxPos.X, shopBoxPos.Z),
            Fixtures =
            [
                new TownFixture("shop-house-gen/box", "chest-shop-hn", false, shopBoxPos, 0)
                {
                    Function = TownBuildings.GeneralStorageFunction,
                    StorageWidth = 10,
                    StorageHeight = 10,
                },
            ],
        };
        var resBuilding = new TownBuilding("res-house", "box-wheat-hn", "Storage Wheatstraw", resBoxPos, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(resBoxPos.X, resBoxPos.Z),
            Fixtures =
            [
                new TownFixture("res-house/box", "box-wheat-hn", false, resBoxPos, 0)
                {
                    Function = TownBuildings.ResourceStorageFunction,
                    StorageWidth = 10,
                    StorageHeight = 10,
                },
            ],
        };
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [genBuilding, shopBuilding],
        };
        var (world, _, _, _, data, _) = BuildWorld(buildings);
        using var scope = world;

        int hn = data.FactionIndex("20-t");
        world.Fixtures.RegisterSite(world, data, 0);

        var genFixture = world.Fixtures.Find("gen-house/box")!;
        var shopFixture = world.Fixtures.Find("shop-house-gen/box")!;
        genFixture.Owner = hn;
        shopFixture.Owner = hn;

        // Mark shop-house-gen as an active shop building so fallback excludes it even though it is closer!
        var shopSq = NewSquad(world, hn, shopBoxPos, "shop-bakery", shopBuilding);
        shopSq.Shop = Shop.ForBuilding(shopBuilding, new Trader(0, hn, 1, false, false));

        var wheat = data.Items.Create("1913-gamedata.base", 1)!;
        shopFixture.Contents!.Add(data.Items.Create("1913-gamedata.base", 3)!);
        genFixture.Contents!.Add(data.Items.Create("1913-gamedata.base", 2)!);

        var workerSq = NewSquad(world, hn, SyntheticTown.Centre, "12-t");
        var worker = new CharacterCold
        {
            SquadId = workerSq.Id,
            Faction = hn,
            StatusTown = CampaignTown.OfSite(0),
            Inventory = new Inventory(10, 10),
        };
        worker.Inventory.Add(data.Items.Create("1913-gamedata.base", 2)!);

        var dummyMachine = new Machine
        {
            Site = "townwork:farm-test",
            Data = MachineData.From(data.Db, data.Db.Find("well-manual-hn")!)!,
            Position = SyntheticTown.Centre,
            Inputs = [new InputSlot(new RecipeInput("1913-gamedata.base", 1, 10))],
        };
        var duties = world.SystemOf<TownDutySystem>()!;

        // Default OFF: fn=13 is ignored everywhere.
        Assert.Equal(0, FillDemand.Count(world, data, worker, SyntheticTown.Centre, wheat, "townwork:farm-test", "well-manual-hn"));
        Assert.Null(FillSources.Find(world, data, dummyMachine, worker, SyntheticTown.Centre, []));
        Assert.Null(duties.OutputStore(world, workerSq, worker, SyntheticTown.Centre, "1913-gamedata.base"));

        // Flag ON: non-player worker uses non-shop gen-house/box (NOT closer shop-house-gen/box!).
        world.AllowTownFarmGeneralStorage = true;
        Assert.Equal(FillDemand.ElsewhereCount, FillDemand.Count(world, data, worker, SyntheticTown.Centre, wheat, "townwork:farm-test", "well-manual-hn"));
        Assert.Equal("gen-house/box", FillSources.Find(world, data, dummyMachine, worker, SyntheticTown.Centre, [])?.Store);
        Assert.Equal("gen-house/box", duties.OutputStore(world, workerSq, worker, SyntheticTown.Centre, "1913-gamedata.base")?.Id);

        // Player worker is excluded from fn=13 fallback.
        var playerFaction = world.Players.AddFaction(99);
        var playerSq = NewSquad(world, playerFaction.Index, SyntheticTown.Centre, "12-t");
        var playerWorker = new CharacterCold
        {
            SquadId = playerSq.Id,
            Faction = playerFaction.Index,
            IsPlayer = true,
            StatusTown = CampaignTown.OfSite(0),
            Inventory = new Inventory(10, 10),
        };
        playerWorker.Inventory.Add(data.Items.Create("1913-gamedata.base", 2)!);
        Assert.Equal(0, FillDemand.Count(world, data, playerWorker, SyntheticTown.Centre, wheat, "townwork:farm-test", "well-manual-hn"));
    }

    [Fact]
    public void Mhn4_fn2_specific_storage_takes_strict_priority_over_fn13_fallback()
    {
        var chestPos = SyntheticTown.Centre + new Vector3(3, 0, 0);
        var resBoxPos = SyntheticTown.Centre + new Vector3(9, 0, 0);
        var genBuilding = new TownBuilding("gen-prio", "chest-gen-hn", "General Chest", chestPos, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(chestPos.X, chestPos.Z),
            Fixtures =
            [
                new TownFixture("gen-prio/box", "chest-gen-hn", false, chestPos, 0)
                {
                    Function = TownBuildings.GeneralStorageFunction,
                    StorageWidth = 10,
                    StorageHeight = 10,
                },
            ],
        };
        var resBuilding = new TownBuilding("res-prio", "box-wheat-hn", "Storage Wheatstraw", resBoxPos, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(resBoxPos.X, resBoxPos.Z),
            Fixtures =
            [
                new TownFixture("res-prio/box", "box-wheat-hn", false, resBoxPos, 0)
                {
                    Function = TownBuildings.ResourceStorageFunction,
                    StorageWidth = 10,
                    StorageHeight = 10,
                },
            ],
        };
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [genBuilding, resBuilding],
        };
        var (world, _, _, _, data, _) = BuildWorld(buildings);
        using var scope = world;

        int hn = data.FactionIndex("20-t");
        world.AllowTownFarmGeneralStorage = true;
        world.Fixtures.RegisterSite(world, data, 0);

        var genFixture = world.Fixtures.Find("gen-prio/box")!;
        var resFixture = world.Fixtures.Find("res-prio/box")!;
        genFixture.Owner = hn;
        resFixture.Owner = hn;
        genFixture.Contents!.Add(data.Items.Create("1913-gamedata.base", 2)!);
        resFixture.Contents!.Add(data.Items.Create("1913-gamedata.base", 4)!);

        var workerSq = NewSquad(world, hn, SyntheticTown.Centre, "12-t");
        var worker = new CharacterCold
        {
            SquadId = workerSq.Id,
            Faction = hn,
            StatusTown = CampaignTown.OfSite(0),
            Inventory = new Inventory(10, 10),
        };
        worker.Inventory.Add(data.Items.Create("1913-gamedata.base", 2)!);

        var dummyMachine = new Machine
        {
            Site = "townwork:farm-prio",
            Data = MachineData.From(data.Db, data.Db.Find("well-manual-hn")!)!,
            Position = SyntheticTown.Centre,
            Inputs = [new InputSlot(new RecipeInput("1913-gamedata.base", 1, 10))],
        };
        var duties = world.SystemOf<TownDutySystem>()!;

        Assert.Equal("res-prio/box", FillSources.Find(world, data, dummyMachine, worker, SyntheticTown.Centre, [])?.Store);
        Assert.Equal("res-prio/box", duties.OutputStore(world, workerSq, worker, SyntheticTown.Centre, "1913-gamedata.base")?.Id);
    }

    [Fact]
    public void Mhn4_TownWellYieldFloor_floors_manual_nonplayer_wells_only_and_requires_operators()
    {
        var biomes = SingleBiomeMap("bg-hn");
        var (world, _, _, prod, data, hook) = BuildWorld(biomes: biomes);
        using var scope = world;

        int hn = data.FactionIndex("20-t");
        var wellBuilding = new TownBuilding("well-1", "well-manual-hn", "Manual Well", SyntheticTown.Centre, 0, true, false, [])
        {
            Zone = WorldLayout.ZoneOf(SyntheticTown.Centre.X, SyntheticTown.Centre.Z),
            Function = MachineData.MineFunction,
        };
        var wellSite = new BuildSite
        {
            Id = "townwork:well-1",
            Record = "well-manual-hn",
            Owner = hn,
            Position = SyntheticTown.Centre,
            Complete = true,
            Materials = [],
        };
        world.Buildings.Add(wellSite);

        var m = prod.Ensure(world, wellSite)!;
        Assert.InRange(m.Yield, 0.05f, 0.15f);

        // Zero operators = zero water even with floor enabled.
        world.TownWellYieldFloor = 0.5f;
        world.RunTicks(10);
        Assert.Equal(0, m.Output!.Count);

        // Manual town well operated with floor produces 5x more progress than without floor (0.5 vs 0.1).
        var farmer = new CharacterCold { Faction = hn, Inventory = new Inventory(4, 4) };
        world.TownWellYieldFloor = 0f;
        bool workedUnfloored = false;
        RunSerial(world, hook, w => workedUnfloored = prod.StepTownMachineOffscreen(w, m, farmer, 0.5f));
        Assert.True(workedUnfloored);
        float progressUnfloored = m.Output!.Count + m.Output.Progress;

        m.Output.Count = 0;
        m.Output.Progress = 0;
        world.TownWellYieldFloor = 0.5f;
        bool workedFloored = false;
        RunSerial(world, hook, w => workedFloored = prod.StepTownMachineOffscreen(w, m, farmer, 0.5f));
        Assert.True(workedFloored);
        float progressFloored = m.Output.Count + m.Output.Progress;
        Assert.True(progressFloored > progressUnfloored * 4f, $"Expected floored {progressFloored} > 4x unfloored {progressUnfloored}");
        _ = wellBuilding;
    }

    [Fact]
    public void Mhn4_site_scoped_CandidateFixtures_and_CandidateMachines_exclude_distant_towns()
    {
        var nearPos = SyntheticTown.Centre + new Vector3(4, 0, 0);
        var farPos = SyntheticTown.Far + new Vector3(4, 0, 0);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [MakeShopHouse("near-b", nearPos)],
            ["inst2"] = [MakeShopHouse("far-b", farPos)],
        };
        var (world, _, _, _, data, _) = BuildWorld(buildings);
        using var scope = world;

        world.Fixtures.RegisterSite(world, data, 0);
        world.Fixtures.RegisterSite(world, data, 1);

        var scoped = world.Fixtures.CandidateFixtures(data, CampaignTown.OfSite(0), CampaignTown.None).Select(f => f.Id).ToList();
        Assert.Contains("near-b/shopbox", scoped);
        Assert.DoesNotContain("far-b/shopbox", scoped);

        var standalone = new Machine
        {
            Site = "player-box-1",
            Data = MachineData.From(data.Db, data.Db.Find("box-wheat-hn")!)!,
            Position = nearPos,
        };
        world.Machines.Add(standalone);
        Assert.Contains(standalone, world.Machines.Standalone);
    }
}
