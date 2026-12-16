using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;
using Meitou.Tests.Bodies;
using static Meitou.Tests.Gameplay.EconomyTests;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

/// <summary>
/// Authoritative host primitives G1–G9 for NPC and delegated character interaction without faking <c>IsPlayer</c>.
/// </summary>
public class InteractionPrimitivesTests
{
    sealed class Serial(Action<SimWorld> act) : ITickSystem
    {
        bool _ran;
        public void Inputs(SimWorld world, IReadOnlyList<SimCommand> commands)
        {
            if (_ran) return;
            _ran = true;
            act(world);
        }
    }

    static SimWorld MakeWorld(PopulationData data, Action<SimWorld> act, params ITickSystem[] systems)
    {
        var walk = new OpenGroundWalkability((_, _) => 0);
        return new SimWorld(
            new WorldSettings { Seed = 77, Threads = 1, PublishSnapshots = false },
            walk, [new PlayerSystem(data), new MovementSystem(new PathService(walk, true)), .. systems, new Serial(act)]);
    }

    static CharacterCold HumanNpc(int faction, int w = 6, int h = 6, bool player = false)
    {
        var race = BodyFixtures.Human;
        return new CharacterCold
        {
            Name = player ? "Player" : "Npc",
            Faction = faction,
            IsPlayer = player,
            Orders = player ? Orders.PlayerDefaults : Orders.NpcDefaults,
            Inventory = new Inventory(w, h),
            Medical = MedicalState.Create(race, 1f),
            Stats = new CharacterStats(),
            Race = race,
        };
    }

    static PopulationData LimbData(params FcsRecord[] extra)
    {
        var rightLeg = Rec("rleg-prosthetic", FcsRecordType.LimbReplacement, r =>
        {
            r.Ints["slot"] = LimbReplacement.FirstSlot + 3;
            r.Ints["value"] = 1000;
            r.Ints["inventory footprint width"] = 2;
            r.Ints["inventory footprint height"] = 4;
            r.Floats["part health"] = 120;
        });
        var leftLeg = Rec("lleg-prosthetic", FcsRecordType.LimbReplacement, r =>
        {
            r.Ints["slot"] = LimbReplacement.FirstSlot + 2;
            r.Ints["value"] = 1000;
            r.Ints["inventory footprint width"] = 2;
            r.Ints["inventory footprint height"] = 4;
            r.Floats["part health"] = 120;
        });
        var hat = Rec("iron-hat", FcsRecordType.Armour, r =>
        {
            r.Ints["slot"] = (int)AttachSlot.Hat;
            r.Ints["value"] = 400;
            r.Ints["inventory footprint width"] = 2;
            r.Ints["inventory footprint height"] = 2;
        });
        var sword = Rec("katana-t", FcsRecordType.Weapon, r =>
        {
            r.Ints["slot"] = (int)AttachSlot.Weapon;
            r.Ints["value"] = 500;
            r.Ints["inventory footprint width"] = 1;
            r.Ints["inventory footprint height"] = 4;
        });
        var shackles = Rec("shackles-t", FcsRecordType.Armour, r =>
        {
            r.Ints["slot"] = (int)AttachSlot.Boots;
            r.Bools["is locked"] = true;
            r.Ints["lock level"] = 10;
            r.Ints["inventory footprint width"] = 1;
            r.Ints["inventory footprint height"] = 1;
        });
        return TradeTests.Data([rightLeg, leftLeg, hat, sword, shackles, .. extra]);
    }

    static Fixture ContainerFixture(string id, Vector3 at, int owner) => new()
    {
        Id = id,
        Building = id,
        Kind = FixtureKind.Container,
        RecordId = "chest-b",
        Position = at,
        Owner = owner,
        Contents = new Inventory(6, 6),
    };

    // ------------------------------------------------------------------ G1

    [Fact]
    public void G1_Npc_picks_up_or_steals_specific_ground_item_by_id()
    {
        var data = LimbData();
        int npcFaction = data.FactionIndex("f-t");
        int otherFaction = data.PlayerFaction;
        var walk = new OpenGroundWalkability((_, _) => 0);
        using var world = new SimWorld(
            new WorldSettings { Seed = 11, Threads = 1, PublishSnapshots = false },
            walk, [new PlayerSystem(data), new MovementSystem(new PathService(walk, true))]);

        var npcCold = HumanNpc(npcFaction);
        npcCold.SquadId = 1;
        var npc = world.Characters.Spawn(new CharacterHot { Position = new(0, 0, 0), Health = 100 }, npcCold, 0);
        var freeItem = data.Items.Create("cloth-t", 1)!;
        var ownedItem = data.Items.Create("junk-t", 1)!;
        ownedItem.Mark = StolenMark.OfFaction(otherFaction);
        world.GroundItems.Drop(freeItem, new(5, 0, 0), 0);
        world.GroundItems.Drop(ownedItem, new(5, 0, 5), 0);
        int freeId = world.GroundItems.All[0].Id;
        int ownedId = world.GroundItems.All[1].Id;

        Assert.Equal(OrderVerdict.Run, world.PickUpGroundItem(npc, freeId, alt: false).Verdict);
        world.RunTicks(5);
        Assert.Null(world.GroundItems.Find(freeId));
        Assert.Contains(world.Characters.Cold(npc.Slot)!.Inventory!.All(), i => ReferenceEquals(i, freeItem));

        Assert.Equal(OrderVerdict.Run, world.PickUpGroundItem(npc, ownedId, alt: false).Verdict);
        world.RunTicks(5);
        Assert.NotNull(world.GroundItems.Find(ownedId));

        Assert.Equal(OrderVerdict.Run, world.GiveOrder(npc, TaskType.Pickup, new OrderOptions { GroundItemId = ownedId, Alt = true }).Verdict);
        world.RunTicks(5);
        Assert.Null(world.GroundItems.Find(ownedId));
        var stolen = Assert.Single(world.Characters.Cold(npc.Slot)!.Inventory!.All(), i => ReferenceEquals(i, ownedItem));
        Assert.Equal(otherFaction, stolen.StolenFrom);
    }

    // ------------------------------------------------------------------ G2

    [Fact]
    public void G2_TradeItem_buys_exact_prosthetic_instance_preserving_wear_and_leaving_worn_twin_in_shop()
    {
        var data = LimbData();
        int shopFaction = data.FactionIndex("f-t");
        int npcFaction = data.RegisterFaction("buyer-f", "Buyer Faction", shopFaction);
        var trade = new TradeSystem(data);
        CharacterId customer = default, trader = default;
        Shop? shop = null;
        ItemInstance? heavyWear = null, slightWear = null;
        ShopTradeResult buyResult = default;

        using var world = MakeWorld(data, w =>
        {
            buyResult = trade.TradeItem(w, customer, trader, shop!, slightWear!, 1, sell: false, issuer: null);
        }, trade);

        var buyerSquad = new Squad { Id = world.Squads.NextId(), TemplateId = "buyer-sq", Faction = npcFaction, Money = 5000 };
        var shopSquad = new Squad { Id = world.Squads.NextId(), TemplateId = "shop-sq", Faction = shopFaction, Money = 2000 };
        world.Squads.Add(buyerSquad);
        world.Squads.Add(shopSquad);

        var cCold = HumanNpc(npcFaction);
        cCold.SquadId = buyerSquad.Id;
        var tCold = HumanNpc(shopFaction);
        tCold.SquadId = shopSquad.Id;
        customer = world.Characters.Spawn(new CharacterHot { Position = Vector3.Zero, Health = 100 }, cCold, 0);
        trader = world.Characters.Spawn(new CharacterHot { Position = new(2, 0, 0), Health = 100 }, tCold, 0);
        buyerSquad.Members.Add(customer);
        shopSquad.Members.Add(trader);

        shop = shopSquad.Shop = new Shop { Terms = new Trader(0, shopFaction) };
        heavyWear = data.Items.Create("rleg-prosthetic", 1)!;
        heavyWear.LimbWear = 45f;
        heavyWear.LimbDamage = 12f;
        slightWear = data.Items.Create("rleg-prosthetic", 1)!;
        slightWear.LimbWear = 5f;
        slightWear.LimbDamage = 1f;
        Assert.True(shop.Stock.Add(heavyWear));
        Assert.True(shop.Stock.Add(slightWear));

        world.RunTick();

        Assert.Null(buyResult.Error);
        Assert.Equal(1, buyResult.Units);
        Assert.True(buyResult.Price > 0);
        var remaining = Assert.Single(shop.Stock.Items);
        Assert.Same(heavyWear, remaining);
        Assert.Equal(45f, remaining.LimbWear);
        var bought = Assert.Single(cCold.Inventory!.Items);
        Assert.Equal("rleg-prosthetic", bought.Record);
        Assert.Equal(5f, bought.LimbWear);
        Assert.Equal(1f, bought.LimbDamage);
        Assert.Equal(5000 - buyResult.Price, buyerSquad.Money);
        Assert.Equal(2000 + buyResult.Price, shopSquad.Money);
    }

    // ------------------------------------------------------------------ G3

    [Fact]
    public void G3_TransferContainer_and_TransferMachineSlot_transfer_exact_instances_and_enforce_reach()
    {
        var boxRec = Rec("chest-b", FcsRecordType.Building, r => { r.Bools["has inventory"] = true; });
        var benchRec = Rec("bench-b", FcsRecordType.Building, r => { r.Bools["has inventory"] = true; });
        var data = LimbData(boxRec, benchRec);
        int npcFaction = data.FactionIndex("f-t");
        var prod = new ProductionSystem(data);
        CharacterId actor = default;
        Fixture? chest = null;
        ItemInstance? first = null, second = null, craftedA = null, craftedB = null;
        ContainerTransferResult farRes = default, exactChestRes = default, putInRes = default, takeInRes = default, craftRes = default;

        using var world = MakeWorld(data, w =>
        {
            var farChest = ContainerFixture("far-chest", new(200, 0, 0), npcFaction);
            var farItem = data.Items.Create("cloth-t", 1)!;
            farChest.Contents!.Add(farItem);
            farRes = w.Physical.TransferContainer(actor, farChest, farItem, 1, take: true);

            exactChestRes = w.Physical.TransferContainer(actor, chest!, second!, 1, take: true);

            var cloth = data.Items.Create("cloth-t", 3)!;
            w.Characters.Cold(actor.Slot)!.Inventory!.Add(cloth);
            putInRes = w.Physical.TransferMachineSlot(actor, "bench-site", 0, cloth, 2, take: false);
            takeInRes = w.Physical.TransferMachineSlot(actor, "bench-site", 0, null, 1, take: true);
            craftRes = w.Physical.TransferMachineSlot(actor, "bench-site", -2, craftedB, 1, take: true);
        }, prod);

        actor = world.Characters.Spawn(new CharacterHot { Position = Vector3.Zero, Health = 100 }, HumanNpc(npcFaction, 10, 10), 0);
        chest = ContainerFixture("near-chest", new(4, 0, 0), npcFaction);
        first = data.Items.Create("iron-hat", 1)!;
        first.ModTag = "hat:first";
        second = data.Items.Create("iron-hat", 1)!;
        second.ModTag = "hat:second";
        chest.Contents!.Add(first);
        chest.Contents.Add(second);

        var site = new BuildSite { Id = "bench-site", Record = "bench-b", Position = new(3, 0, 0), Owner = npcFaction, Materials = [], Complete = true };
        world.Buildings.Add(site);
        var inputRecipe = new RecipeInput("cloth-t", 5, 1);
        var machine = new Machine
        {
            Site = "bench-site",
            Position = site.Position,
            Data = new MachineData { Id = "bench-b", Name = "Bench", Function = MachineData.RefineryFunction, HasInventory = true, Inputs = [inputRecipe] },
            Inputs = [new InputSlot(inputRecipe)],
            Craft = new CraftState(),
        };
        craftedA = data.Items.Create("iron-hat", 1)!;
        craftedA.ModTag = "craft:a";
        craftedB = data.Items.Create("iron-hat", 1)!;
        craftedB.ModTag = "craft:b";
        machine.Craft!.Done.Add(craftedA);
        machine.Craft.Done.Add(craftedB);
        world.Machines.Add(machine);

        world.RunTick();

        Assert.Equal("out_of_range", farRes.Error);
        Assert.Equal(1, exactChestRes.Units);
        Assert.Same(first, Assert.Single(chest.Contents.Items));
        Assert.Equal(2, putInRes.Units);
        Assert.Equal(1, takeInRes.Units);
        Assert.Equal(1, machine.Inputs[0].Count);
        Assert.Equal(1, craftRes.Units);
        Assert.Same(craftedA, Assert.Single(machine.Craft.Done));
        Assert.Contains(world.Characters.Cold(actor.Slot)!.Inventory!.All(), i => i.ModTag == "craft:b");
    }

    // ------------------------------------------------------------------ G4 & G5

    [Fact]
    public void G4_and_G5_Equipment_prosthetics_drop_split_rotate_arrange_and_cross_owner_references()
    {
        var db = Db(
            Rec("204-gamedata.base", FcsRecordType.Faction),
            Rec("f-t", FcsRecordType.Faction),
            Rec("town-t", FcsRecordType.Town, r => r.References["faction"] = [SyntheticTown.Ref("f-t")]),
            Rec("box-b", FcsRecordType.Building, r => { r.Bools["has inventory"] = true; }),
            Rec("cloth-t", FcsRecordType.Item, r => { r.Ints["value"] = 20; r.Ints["stackable"] = 10; }),
            Rec("filler-t", FcsRecordType.Item, r => { r.Ints["value"] = 1; r.Ints["stackable"] = 1; }),
            Rec("rleg-prosthetic", FcsRecordType.LimbReplacement, r =>
            {
                r.Ints["slot"] = LimbReplacement.FirstSlot + 3;
                r.Ints["value"] = 1000;
                r.Ints["inventory footprint width"] = 2;
                r.Ints["inventory footprint height"] = 4;
                r.Floats["part health"] = 120;
            }),
            Rec("iron-hat", FcsRecordType.Armour, r =>
            {
                r.Ints["slot"] = (int)AttachSlot.Hat;
                r.Ints["value"] = 400;
                r.Ints["inventory footprint width"] = 2;
                r.Ints["inventory footprint height"] = 2;
            }),
            Rec("katana-t", FcsRecordType.Weapon, r =>
            {
                r.Ints["slot"] = (int)AttachSlot.Weapon;
                r.Ints["value"] = 500;
                r.Ints["inventory footprint width"] = 1;
                r.Ints["inventory footprint height"] = 4;
            }));
        var building = new TownBuilding("b-1", "box-b", "House", Vector3.Zero, 0, false, false, [])
        {
            Fixtures = [new TownFixture("box-1", "box-b", false, Vector3.Zero, 0) { StorageWidth = 4, StorageHeight = 4 }],
        };
        var data = PopulationData.Create(db, [new TownPlacement("t", "town-t", Vector3.Zero, null)],
            buildings: new Dictionary<string, List<TownBuilding>> { ["t"] = [building] });
        int faction = data.FactionIndex("f-t");

        CharacterId actor = default;
        ItemInstance? hat1 = null, hat2 = null, legA = null, legB = null, stack = null, sword = null;
        PhysicalActionResult healthyFail = default, equipOk = default, replaceEquipOk = default, fitOk = default, replaceLimbOk = default;
        PhysicalActionResult fullRemoveFail = default, dropEquipFail = default, dropGridOk = default, splitOk = default, rotateOk = default;
        PhysicalActionResult arrangeOk = default;
        ulong hatRefBefore = 0, hatRefAfterEquip = 0, groundRef = 0, shopRef = 0, boxRef = 0, craftRef = 0;
        ItemInstance? resolvedHat = null, resolvedBox = null, resolvedCraft = null, resolvedShop = null, resolvedContainerShop = null, staleAfterChange = null;
        GroundItem? resolvedGround = null;

        var shop = new Shop { Terms = new Trader(0, faction) };
        var shopItem = data.Items.Create("rleg-prosthetic", 1)!;
        shopItem.LimbWear = 10f;
        shop.Stock.Add(shopItem);
        var containerShop = new Shop { Terms = new Trader(0, faction), Containers = ["box-1"] };

        using var world = MakeWorld(data, w =>
        {
            var cold = w.Characters.Cold(actor.Slot)!;
            var p = w.Physical;

            hatRefBefore = p.ItemReference(hat1!);
            shopRef = p.ItemReference(shopItem);
            var box = w.Fixtures.Find("box-1")!;
            var boxItem = box.Contents!.Items[0];
            boxRef = p.ItemReference(boxItem);
            var craftItem = w.Machines.Find("craft-1")!.Craft!.Done[0];
            craftRef = p.ItemReference(craftItem);

            Assert.Same(boxItem, resolvedBox = p.ResolveReference("box-1", boxRef));
            Assert.Same(craftItem, resolvedCraft = p.ResolveMachineReference("craft-1", -2, craftRef));
            Assert.Same(shopItem, resolvedShop = p.ResolveShopReference(shop, shopRef));
            Assert.Same(boxItem, resolvedContainerShop = p.ResolveShopReference(containerShop, boxRef));

            equipOk = p.EquipItem(actor, hat1!);
            hatRefAfterEquip = p.ItemReference(hat1!);
            resolvedHat = p.ResolveReference(actor, hatRefBefore);
            dropEquipFail = p.DropItem(actor, hat1!, 1);
            replaceEquipOk = p.ReplaceEquipment(actor, hat2!, hat1!);

            healthyFail = p.FitProsthetic(actor, legA!);

            var rightLegPart = cold.Medical!.LimbPart(3)!;
            rightLegPart.Limb = LimbState.Stump;
            rightLegPart.Flesh = 5;
            fitOk = p.FitProsthetic(actor, legA!);
            Assert.Equal(0f, legA!.LimbWear);
            Assert.Equal(15f, rightLegPart.Wear);
            Assert.Equal(2f, rightLegPart.Stun);

            rightLegPart.Wear = 22f;
            replaceLimbOk = p.ReplaceProsthetic(actor, legB!, legA);
            Assert.Equal(22f, legA.LimbWear);
            Assert.Equal(0f, legB!.LimbWear);
            Assert.Equal(3f, rightLegPart.Wear);

            while (cold.Inventory!.AddTo("main", data.Items.Create("filler-t", 1)!)) { }
            fullRemoveFail = p.RemoveProsthetic(actor, legB);
            Assert.Equal(LimbState.Replaced, rightLegPart.Limb);
            Assert.Same(legB, rightLegPart.ReplacementItem);

            cold.Inventory.Items.RemoveAll(i => i.Record == "filler-t");
            ulong stackRef = p.ItemReference(stack!);
            splitOk = p.SplitStack(actor, stack!, 2);
            Assert.Equal(3, stack!.Quantity);
            staleAfterChange = p.ResolveReference(actor, stackRef);
            rotateOk = p.RotateItem(actor, sword!);
            dropGridOk = p.DropItem(actor, splitOk.Item!, 1);
            groundRef = p.ItemReference(dropGridOk.Item!);
            resolvedGround = p.ResolveGroundReference(dropGridOk.GroundItemId, groundRef);
            arrangeOk = p.ArrangeInventory(actor);
        });

        world.Fixtures.RegisterSite(world, data, 0);
        world.Fixtures.Find("box-1")!.Contents!.Add(data.Items.Create("cloth-t", 1)!);

        var c = HumanNpc(faction, 6, 6);
        actor = world.Characters.Spawn(new CharacterHot { Position = Vector3.Zero, Health = 100 }, c, 0);
        hat1 = data.Items.Create("iron-hat", 1)!;
        hat2 = data.Items.Create("iron-hat", 1)!;
        legA = data.Items.Create("rleg-prosthetic", 1)!;
        legA.LimbWear = 15f;
        legA.LimbStun = 2f;
        legB = data.Items.Create("rleg-prosthetic", 1)!;
        legB.LimbWear = 3f;
        stack = data.Items.Create("cloth-t", 5)!;
        sword = data.Items.Create("katana-t", 1)!;
        foreach (var item in new[] { hat1, hat2, legA, legB, stack, sword }) Assert.True(c.Inventory!.Add(item));

        var craftMachine = new Machine
        {
            Site = "craft-1",
            Position = Vector3.Zero,
            Data = new MachineData { Id = "craft", Name = "Craft" },
            Craft = new CraftState(),
        };
        craftMachine.Craft!.Done.Add(data.Items.Create("iron-hat", 1)!);
        world.Machines.Add(craftMachine);

        world.RunTick();

        Assert.True(equipOk.Ok);
        Assert.Equal(hatRefBefore, hatRefAfterEquip);
        Assert.Same(hat1, resolvedHat);
        Assert.False(dropEquipFail.Ok);
        Assert.Equal("item_equipped", dropEquipFail.Error);
        Assert.True(replaceEquipOk.Ok);
        Assert.Equal("head", hat2.Section);
        Assert.Equal("main", hat1.Section);
        Assert.False(healthyFail.Ok);
        Assert.Equal("limb_not_stump", healthyFail.Error);
        Assert.True(fitOk.Ok);
        Assert.True(replaceLimbOk.Ok);
        Assert.False(fullRemoveFail.Ok);
        Assert.Equal("no_inventory_space", fullRemoveFail.Error);
        Assert.True(splitOk.Ok);
        Assert.Equal(4, stack.Quantity);
        Assert.Null(staleAfterChange);
        Assert.True(rotateOk.Ok);
        Assert.True(sword.Rotated);
        Assert.True(dropGridOk.Ok);
        Assert.True(dropGridOk.GroundItemId > 0);
        Assert.NotNull(resolvedGround);
        Assert.True(arrangeOk.Ok);
        Assert.NotNull(resolvedBox);
        Assert.NotNull(resolvedCraft);
        Assert.NotNull(resolvedShop);
        Assert.NotNull(resolvedContainerShop);
    }

    // ------------------------------------------------------------------ G6

    [Fact]
    public void G6_Npc_orders_ranged_toggle_run_speed_manoeuvre_and_stand_up_sync_world_state()
    {
        var data = LimbData();
        int faction = data.FactionIndex("f-t");
        using var world = MakeWorld(data, _ => { });
        var cold = HumanNpc(faction);
        cold.SquadId = 1;
        var npc = world.Characters.Spawn(new CharacterHot { Position = new(10, 0, 20), Health = 100, Mode = SpeedMode.Run }, cold, 0);
        cold.RunSpeed = SpeedMode.Run;

        Assert.True(Orders.RangedMode(cold));
        world.GiveOrder(npc, TaskType.MoveCusOrdered, point: new(50, 0, 20));
        cold.Replan = false;
        Assert.True(world.SetCharacterOrder(npc, CharacterOrders.Ranged, false));
        Assert.False(Orders.RangedMode(cold));
        Assert.True(cold.Replan);

        Assert.True(world.SetCharacterOrder(npc, CharacterOrders.Hold, true));
        Assert.Equal(new Vector3(10, 0, 20), cold.HoldPoint);
        Assert.True(world.SetCharacterOrder(npc, CharacterOrders.Hold, false));
        Assert.Null(cold.HoldPoint);

        Assert.True(world.SetRunSpeed(npc, SpeedMode.Walk));
        Assert.Equal(SpeedMode.Walk, cold.RunSpeed);
        Assert.Equal(SpeedMode.Walk, world.Characters.Current[npc.Slot].Mode);

        Assert.True(world.SetManoeuvre(npc, ManoeuvreMode.StayClose));
        Assert.Equal(ManoeuvreMode.StayClose, cold.Manoeuvre);
        Assert.Equal(new Vector3(10, 0, 20), cold.CentreOfMovement);
        Assert.True(world.SetManoeuvre(npc, ManoeuvreMode.RoamFar));
        Assert.Null(cold.CentreOfMovement);

        Assert.False(world.StandUp(npc));
        cold.Medical!.StayingLow = true;
        Assert.True(world.StandUp(npc));
        Assert.True(cold.StandingUp);
    }

    // ------------------------------------------------------------------ G7

    [Fact]
    public void G7_GivePutShackles_GiveTakeOffShackles_and_LootItem_apply_native_crime_and_butchery_rules()
    {
        var data = LimbData();
        int guardFaction = data.FactionIndex("f-t");
        int victimFaction = data.RegisterFaction("villager-f", "Villagers", data.PlayerFaction);
        var locks = new LockSystem(BodyFixtures.BaseGame, BodyOptions.Default);
        var crime = new CrimeSystem(data.Relations);
        var carry = new CarrySystem(BodyFixtures.BaseGame, BodyOptions.Default, 1) { Relations = data.Relations, Crimes = crime };

        CharacterId guard = default, victim = default, animal = default;
        ItemInstance? lootTarget = null, meat = null;
        ContainerTransferResult lootHuman = default, lootAnimal = default;
        bool tookOff = false;

        using var world = MakeWorld(data, w =>
        {
            lootHuman = w.Physical.LootItem(guard, victim, lootTarget!, 1);
            lootAnimal = w.Physical.LootItem(guard, animal, meat!, 1);
            var worn = LockSystem.WornShackles(w.Characters.Cold(victim.Slot));
            if (worn?.Lock is not null) worn.Lock.Locked = false;
            tookOff = locks.GiveTakeOffShackles(w, victim);
        }, locks, crime, carry);

        var guardCold = HumanNpc(guardFaction);
        guardCold.Inventory!.Add(data.Items.Create("shackles-t", 1)!);
        var victimCold = HumanNpc(victimFaction);
        victimCold.Medical!.KnockOut(60);
        lootTarget = data.Items.Create("cloth-t", 1)!;
        victimCold.Inventory!.Add(lootTarget);
        var wornCuffs = data.Items.Create("shackles-t", 1)!;
        wornCuffs.Section = "boots";
        victimCold.Inventory.Items.Add(wornCuffs);

        var animalCold = HumanNpc(victimFaction);
        animalCold.Medical!.KnockOut(60);
        meat = data.Items.Create("cloth-t", 1)!;
        meat.Death = true;
        animalCold.Inventory!.Add(meat);

        guard = world.Characters.Spawn(new CharacterHot { Position = Vector3.Zero, Health = 100 }, guardCold, 0);
        victim = world.Characters.Spawn(new CharacterHot { Position = new(2, 0, 0), Health = 100 }, victimCold, 0);
        animal = world.Characters.Spawn(new CharacterHot { Position = new(2, 0, 2), Health = 100 }, animalCold, 0);

        var unshackledCold = HumanNpc(victimFaction);
        unshackledCold.Medical!.KnockOut(60);
        var unshackled = world.Characters.Spawn(new CharacterHot { Position = new(3, 0, 0), Health = 100 }, unshackledCold, 0);
        Assert.Equal(OrderVerdict.Run, locks.GivePutShackles(world, guard, unshackled).Verdict);

        world.RunTick();

        Assert.Equal(1, lootHuman.Units);
        Assert.Equal(victimFaction, lootTarget.StolenFrom);
        Assert.Equal(CrimeCode.Looting, guardCold.Pending?.Code);
        Assert.Equal(1, lootAnimal.Units);
        Assert.True(animalCold.Medical!.Dead);
        Assert.True(tookOff);
        Assert.Null(LockSystem.OpenShackles(victimCold));
    }

    // ------------------------------------------------------------------ G8

    [Fact]
    public void G8_PhysicalWorld_manages_npc_faction_assets_and_enforces_explicit_control_for_player_faction()
    {
        var shack = Rec("shack-b", FcsRecordType.Building, r => { r.Floats["construction time"] = 10; });
        var storageFn = Rec("st-fn", FcsRecordType.BuildingFunctionality, r => { r.Ints["function"] = TownBuildings.ResourceStorageFunction; });
        var storageRec = Rec("st-b", FcsRecordType.Building, r =>
        {
            r.Bools["has inventory"] = true;
            r.References["functionality"] = [SyntheticTown.Ref("st-fn")];
        });
        var data = LimbData(shack, storageFn, storageRec);
        int playerFaction = data.PlayerFaction;
        int npcFaction = data.FactionIndex("f-t");
        var construction = new ConstructionSystem(data);
        var prod = new ProductionSystem(data);
        BuildSite? npcPlaced = null;
        BuildSite?[] deniedPlayer = [];
        BuildSite?[] allowedPlayer = [];
        bool renamed = false, paused = false, moved = false, powered = false, prioritized = false;

        using var world = MakeWorld(data, w =>
        {
            npcPlaced = w.Physical.PlaceSites(npcFaction, [new PlannedBuilding("shack-b", new(5000, 0, 5000), Quaternion.Identity)], complete: true)[0];
            renamed = npcPlaced is not null && w.Physical.RenameSite(npcPlaced.Id, "Outpost Hall");
            paused = npcPlaced is not null && w.Physical.SetSitePaused(npcPlaced.Id, true);
            moved = npcPlaced is not null && w.Physical.MoveBuilding(npcPlaced.Id, new(5060, 0, 5000), Quaternion.Identity);

            powered = w.Physical.SetMachinePower("npc-store", powerOn: false);
            prioritized = w.Physical.SetStoragePriority("npc-store", StorageUse.Put, StoragePriority.High);

            var authorized = new PlayerId(7);
            w.Players.Register(authorized);
            w.Players.SetMembership(authorized, playerFaction, FactionPermission.ManageAssets);
            deniedPlayer = w.Physical.PlaceSites(playerFaction, [new PlannedBuilding("shack-b", new(5200, 0, 5200), Quaternion.Identity)], complete: true, issuer: null);
            allowedPlayer = w.Physical.PlaceSites(playerFaction, [new PlannedBuilding("shack-b", new(5200, 0, 5200), Quaternion.Identity)], complete: true, issuer: authorized);
        }, construction, prod);

        world.Player.Faction = playerFaction;
        var storeSite = new BuildSite { Id = "npc-store", Record = "st-b", Position = new(20, 0, 20), Owner = npcFaction, Materials = [], Complete = true };
        world.Buildings.Add(storeSite);
        world.Machines.Add(new Machine
        {
            Site = "npc-store",
            Position = storeSite.Position,
            Data = new MachineData
            {
                Id = "st-b", Name = "Store", Function = TownBuildings.ResourceStorageFunction, HasInventory = true,
                StorageWidth = 4, StorageHeight = 4,
            },
            Storage = new Inventory(4, 4),
        });

        world.RunTick();

        Assert.NotNull(npcPlaced);
        Assert.Equal(npcFaction, npcPlaced!.Owner);
        Assert.True(renamed);
        Assert.Equal("Outpost Hall", npcPlaced.CustomName);
        Assert.True(paused);
        Assert.True(npcPlaced.Paused);
        Assert.True(moved);
        Assert.Equal(new Vector3(5060, 0, 5000), npcPlaced.Position);
        Assert.True(powered);
        Assert.False(world.Machines.Find("npc-store")!.PowerOn);
        Assert.True(prioritized);
        Assert.Equal(StoragePriority.High, world.Machines.Find("npc-store")!.PutPriority);
        Assert.Null(Assert.Single(deniedPlayer));
        Assert.NotNull(Assert.Single(allowedPlayer));
    }

    // ------------------------------------------------------------------ G9

    [Fact]
    public void G9_UseItem_runs_mod_handlers_and_blueprints_for_npcs_without_IsPlayer_gate()
    {
        var tech = Rec("tech-1", FcsRecordType.Research, r => { r.Bools["blueprint only"] = true; });
        var blueprint = Rec("bp-1", FcsRecordType.Blueprint, r =>
        {
            r.References["research"] = [SyntheticTown.Ref("tech-1")];
        });
        var data = LimbData(tech, blueprint);
        int npcFaction = data.FactionIndex("f-t");
        var prod = new ProductionSystem(data);
        int modHandlerCalls = 0;
        var extensions = new SimulationExtensions();
        extensions.ItemUses["cloth-t"] = use =>
        {
            modHandlerCalls++;
            use.Inventory.RemoveOne(use.Item);
            return true;
        };

        CharacterId npc = default;
        ItemInstance? modItem = null, bpItem = null, plainItem = null;
        PhysicalActionResult modRes = default, bpRes = default, plainRes = default;
        bool sameSideDialogue = true;

        var walk = new OpenGroundWalkability((_, _) => 0);
        var playerSys = new PlayerSystem(data) { Extensions = extensions };
        using var world = new SimWorld(
            new WorldSettings { Seed = 19, Threads = 1, PublishSnapshots = false },
            walk, [playerSys, prod, new Serial(w =>
            {
                modRes = w.Physical.UseItem(npc, modItem!);
                bpRes = w.Physical.UseItem(npc, bpItem!);
                plainRes = w.Physical.UseItem(npc, plainItem!);
                sameSideDialogue = w.Physical.InitiateDialogue(npc, npc);
            })]);

        var cold = HumanNpc(npcFaction);
        npc = world.Characters.Spawn(new CharacterHot { Position = Vector3.Zero, Health = 100 }, cold, 0);
        modItem = data.Items.Create("cloth-t", 2)!;
        bpItem = data.Items.Create("bp-1", 1)!;
        bpItem.CompanyId = "tech-1";
        plainItem = data.Items.Create("junk-t", 1)!;
        cold.Inventory!.Add(modItem);
        cold.Inventory.Add(bpItem);
        cold.Inventory.Add(plainItem);

        world.RunTick();

        Assert.False(cold.IsPlayer);
        Assert.True(modRes.Ok);
        Assert.Equal(1, modHandlerCalls);
        Assert.Equal(1, modItem.Quantity);
        Assert.True(bpRes.Ok);
        Assert.True(world.Factions.Find(npcFaction)!.Research.IsDone("tech-1"));
        Assert.False(plainRes.Ok);
        Assert.Equal("item_not_usable", plainRes.Error);
        Assert.False(sameSideDialogue);
    }

    // ------------------------------------------------------------------ Order lifecycle hook

    sealed class RecordingOrderLifecycleObserver : IOrderLifecycleObserver
    {
        public readonly List<(TablePhase Phase, OrderLifecycleEvent Change)> Events = [];

        public void OrderLifecycle(SimWorld world, in OrderLifecycleEvent change) =>
            Events.Add((world.Characters.Phase, change));
    }

    [Fact]
    public void OrderLifecycle_observer_and_world_event_report_transitions_serially()
    {
        var data = LimbData();
        int faction = data.FactionIndex("f-t");
        var observer = new RecordingOrderLifecycleObserver();
        var direct = new List<OrderLifecycleEvent>();
        CharacterId actor = default;
        var walk = new OpenGroundWalkability((x, _) => x < 1000f ? 200f : 0f);

        using var world = new SimWorld(
            new WorldSettings { Seed = 23, Threads = 2, PublishSnapshots = false },
            walk, [new PlayerSystem(data), new MovementSystem(new PathService(walk, true)), observer]);
        world.OrderLifecycle += (w, e) =>
        {
            Assert.NotEqual(TablePhase.Parallel, w.Characters.Phase);
            direct.Add(e);
        };

        var cold = HumanNpc(faction);
        cold.SquadId = 1;
        actor = world.Characters.Spawn(new CharacterHot { Position = new Vector3(0, 200, 0), Health = 100, MaxSpeed = 60 }, cold, 0);

        // 1. Start a move, replace it with a second move, then stop it.
        Assert.Equal(OrderVerdict.Run, world.GiveOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(120, 200, 0) }).Verdict);
        Assert.Equal(OrderVerdict.Run, world.GiveOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(150, 200, 0) }).Verdict);
        PlayerOrders.Stop(world, actor.Slot, cold);

        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Started);
        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Replaced);
        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Cancelled && e.Change.Reason == "stopped");

        // 2. Short move completes via parallel movement phase and flushes serially at commit.
        observer.Events.Clear();
        direct.Clear();
        Assert.Equal(OrderVerdict.Run, world.GiveOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(2, 200, 0) }).Verdict);
        for (int t = 0; t < 40 && !observer.Events.Any(e => e.Change.Kind == OrderLifecycleKind.Completed); t++)
            world.RunTick();

        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Started);
        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Completed);
        Assert.All(observer.Events, e => Assert.NotEqual(TablePhase.Parallel, e.Phase));
        Assert.Equal(observer.Events.Select(e => e.Change), direct);

        // 3. Unwalkable destination reports Blocked (walk_failed).
        observer.Events.Clear();
        Assert.Equal(OrderVerdict.Run, world.GiveOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(1500, 0, 0) }).Verdict);
        for (int t = 0; t < 10 && !observer.Events.Any(e => e.Change.Kind == OrderLifecycleKind.Blocked); t++)
            world.RunTick();
        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Blocked && e.Change.Reason == "walk_failed");

        // 4. Removing a character with an active order reports Gone.
        observer.Events.Clear();
        Assert.Equal(OrderVerdict.Run, world.GiveOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(200, 200, 0) }).Verdict);
        world.Characters.Remove(actor);
        Assert.Contains(observer.Events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Gone && e.Change.Reason == "character_removed");
    }

    [Fact]
    public void OrderLifecycle_world_event_alone_flushes_parallel_move_completion_without_observer_system()
    {
        var data = LimbData();
        int faction = data.FactionIndex("f-t");
        var walk = new OpenGroundWalkability((_, _) => 200f);
        var events = new List<(TablePhase Phase, OrderLifecycleEvent Change)>();

        using var world = new SimWorld(
            new WorldSettings { Seed = 29, Threads = 2, TickSeconds = 0.25f, PublishSnapshots = false },
            walk, [new PlayerSystem(data), new MovementSystem(new PathService(walk, true))]);
        world.OrderLifecycle += (w, e) => events.Add((w.Characters.Phase, e));

        var cold = HumanNpc(faction);
        cold.SquadId = 1;
        cold.RunSpeed = SpeedMode.Free;
        cold.AgentSpeed = 60f;
        var actor = world.Characters.Spawn(new CharacterHot
        {
            Position = new Vector3(0, 200, 0), Velocity = new Vector3(60, 0, 0), Health = 100, MaxSpeed = 120, WalkSpeed = 15, Mode = SpeedMode.Free,
        }, cold, 0);

        // Point.Y = 0 on Y = 200 ground (as in MovementTests): MovementSystem snaps the walk to the terrain and reaches FinishPath ->
        // PlayerOrders.Arrived inside the parallel Move phase, which must flush (Completed, "arrived") at Commit with no observer system registered.
        Assert.Equal(OrderVerdict.Run, world.GiveOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(15, 0, 0) }).Verdict);
        for (int t = 0; t < 20 && !events.Any(e => e.Change.Kind == OrderLifecycleKind.Completed); t++)
            world.RunTick();

        Assert.Contains(events, e => e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Started);
        Assert.Contains(events, e => e.Phase == TablePhase.Commit && e.Change.Actor == actor && e.Change.Kind == OrderLifecycleKind.Completed && e.Change.Reason == "arrived");
        Assert.All(events, e => Assert.NotEqual(TablePhase.Parallel, e.Phase));
    }

    sealed class WrappedOrderOwner(IOrderOwner inner) : IOrderOwner
    {
        public bool RestoredCalled { get; private set; }
        public OrderCheck CanRun(SimWorld world, int slot, OrderEntry order) => inner.CanRun(world, slot, order);
        public void Start(SimWorld world, int slot, OrderEntry order) => inner.Start(world, slot, order);
        public void Restored(SimWorld world, OrderEntry order)
        {
            RestoredCalled = true;
            inner.Restored(world, order);
        }
    }

    [Fact]
    public void CreateOrder_and_AuthorizeOrder_preserve_custom_detail_owner_and_facility_grants()
    {
        var data = LimbData();
        int playerFaction = data.PlayerFaction;
        int npcFaction = data.FactionIndex("f-t");
        var walk = new OpenGroundWalkability((_, _) => 200f);
        using var world = new SimWorld(
            new WorldSettings { Seed = 31, Threads = 1, PublishSnapshots = false },
            walk, [new PlayerSystem(data), new MovementSystem(new PathService(walk, true)), new ProductionSystem(data)]);

        var playerChar = world.Characters.Spawn(new CharacterHot { Position = new Vector3(0, 200, 0), Health = 100 }, HumanNpc(playerFaction, player: true), 0);
        var npc = world.Characters.Spawn(new CharacterHot { Position = new Vector3(10, 200, 0), Health = 100 }, HumanNpc(npcFaction), 0);
        world.Machines.Add(new Machine { Site = "m-1", Position = new Vector3(2, 200, 0), Data = new MachineData { Id = "m", Name = "Bench" } });

        var p1 = new PlayerId(11);
        var p2 = new PlayerId(12);
        world.Players.Register(p1);
        world.Players.Register(p2);
        world.Players.SetMembership(p1, playerFaction, FactionPermission.All);
        world.Players.SetMembership(p2, playerFaction, FactionPermission.All);
        var grantP1 = world.Players.AssignInitial(p1, playerChar);
        Assert.True(world.Players.RequiresExplicitControl);

        // 1. Custom BindOwner + Detail preserved; Restored called on AuthorizeOrder for NPC without IsPlayer.
        WrappedOrderOwner? wrapped = null;
        var custom = world.CreateOrder(npc, TaskType.MoveCusOrdered, new OrderOptions
        {
            Point = new Vector3(50, 200, 0),
            Detail = "custom-payload",
            BindOwner = inner => wrapped = new WrappedOrderOwner(inner),
        });
        Assert.NotNull(custom);
        Assert.Equal("custom-payload", custom!.Detail);
        Assert.Same(wrapped, custom.Owner);
        Assert.True(world.AuthorizeOrder(npc, custom));
        Assert.True(wrapped!.RestoredCalled);
        Assert.True(world.ValidOrder(npc.Slot, custom));

        // 2. Delegated player facility order under RequiresExplicitControl fails without valid grant and succeeds with owner's grant.
        var facility = world.CreateOrder(playerChar, TaskType.OperateMachinery, new OrderOptions { Site = "m-1" });
        Assert.NotNull(facility);
        Assert.False(world.AuthorizeOrder(playerChar, facility!));
        Assert.False(world.ValidOrder(playerChar.Slot, facility));

        var wrongGrant = grantP1 with { Player = p2 };
        Assert.False(world.AuthorizeOrder(playerChar, facility, grant: wrongGrant));
        Assert.True(world.AuthorizeOrder(playerChar, facility, grant: grantP1));
        Assert.True(world.ValidOrder(playerChar.Slot, facility));
        Assert.NotNull(facility.SourceCommand);
    }
}
