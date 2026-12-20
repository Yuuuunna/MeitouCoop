using System.Numerics;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Saving;
using Meitou.Simulation.Trading;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

/// <summary>
/// Targeted simulation and save-roundtrip coverage for all 10 opt-in zero-ghost-island engine gaps
/// (M-P0, M-P1a, M-P1b, M-P1c, M-P1d, M-P1e, M-P1f, M-P2a, M-P2b, M-P2c).
/// </summary>
public sealed class EngineGapsTests
{
    /// <summary>
    /// Runs queued actions inside a real serial <see cref="ITickSystem.SlowWorld"/> phase so <c>RequireSerial</c> passes natively.
    /// </summary>
    sealed class SerialHook : ITickSystem
    {
        readonly Queue<Action<SimWorld>> _actions = new();

        public void Enqueue(Action<SimWorld> action) => _actions.Enqueue(action);

        public void SlowWorld(SimWorld world)
        {
            while (_actions.Count > 0) _actions.Dequeue()(world);
        }
    }

    /// <summary>
    /// Records trade notifications raised by <see cref="TradeSystem.TradeOffscreen"/>.
    /// </summary>
    sealed class TradeWatcher : ITradeObserver
    {
        public List<TradeSale> Sales { get; } = [];

        public void Traded(SimWorld world, in TradeSale sale) => Sales.Add(sale);
    }

    /// <summary>
    /// Minimal appearance source verifying deferred look materialization on <c>SpawnKeptMember</c>.
    /// </summary>
    sealed class StubAppearances(GameDatabase db) : IAppearanceSource
    {
        public int Created { get; private set; }

        public CharacterAppearance? Create(string recordId, string? factionId, int seed)
        {
            Created++;
            var race = db.Find("1-t")!;
            return new CharacterAppearance { Race = race };
        }

        public CharacterAppearance? Create(string recordId, Loadout loadout, bool? shaved)
        {
            Created++;
            return new CharacterAppearance { Race = db.Find("1-t")! };
        }
    }

    static FcsRecord Rec(string id, FcsRecordType type, string name) => SyntheticTown.Rec(id, type, name);
    static FcsReference Ref(string id, int v0 = 0, int v1 = 0, int v2 = 0) => SyntheticTown.Ref(id, v0, v1, v2);

    static void RunSerial(SimWorld world, SerialHook hook, Action<SimWorld> action)
    {
        hook.Enqueue(action);
        world.RunTicks(1);
    }

    static string TempDir(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), "meitou-engine-gaps", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    static FcsRecord[] GearAndTradeRecords()
    {
        var sword = Rec("sword-t", FcsRecordType.Weapon, "Test Katana");
        sword.Ints["value"] = 200;
        sword.Ints["slot"] = (int)AttachSlot.Weapon;
        sword.Ints["inventory footprint width"] = 4;
        sword.Ints["inventory footprint height"] = 1;
        sword.Floats["weight kg"] = 2;

        var sword2 = Rec("sword2-t", FcsRecordType.Weapon, "Edge Katana");
        sword2.Ints["value"] = 600;
        sword2.Ints["slot"] = (int)AttachSlot.Weapon;
        sword2.Ints["inventory footprint width"] = 4;
        sword2.Ints["inventory footprint height"] = 1;
        sword2.Floats["weight kg"] = 2;

        var leg = Rec("leg-t", FcsRecordType.LimbReplacement, "Scout Leg");
        leg.Ints["slot"] = 52;
        leg.Ints["HP"] = 120;
        leg.Ints["HP 1"] = 120;
        leg.Ints["inventory footprint width"] = 1;
        leg.Ints["inventory footprint height"] = 3;

        var leg2 = Rec("leg2-t", FcsRecordType.LimbReplacement, "Masterwork Leg");
        leg2.Ints["slot"] = 52;
        leg2.Ints["HP"] = 180;
        leg2.Ints["HP 1"] = 180;
        leg2.Ints["inventory footprint width"] = 1;
        leg2.Ints["inventory footprint height"] = 3;

        var pack = Rec("pack-t", FcsRecordType.Container, "Trader Pack");
        pack.Ints["slot"] = (int)AttachSlot.Backpack;
        pack.Ints["storage size width"] = 8;
        pack.Ints["storage size height"] = 8;
        pack.Ints["inventory footprint width"] = 3;
        pack.Ints["inventory footprint height"] = 3;

        var vendorList = Rec("vl-gap", FcsRecordType.VendorList, "Gap Vendor");
        vendorList.References["items"] = [Ref("70-t", 100)];
        vendorList.Floats["money item prob"] = 100;
        vendorList.Ints["money item min"] = 1000;
        vendorList.Ints["money item max"] = 1000;

        var shopTemplate = Rec("shop-gap", FcsRecordType.SquadTemplate, "Gap Shopkeeper");
        shopTemplate.Bools["is trader"] = true;
        shopTemplate.References["leader"] = [Ref("2-t", 1)];
        shopTemplate.References["vendors"] = [Ref("vl-gap", 100)];
        shopTemplate.Ints["vendors fill total amount"] = 6;
        shopTemplate.Ints["vendor money"] = 3000;
        shopTemplate.Floats["vendors refresh time"] = 24;

        var box = Rec("box-gap", FcsRecordType.Building, "Shop Box");
        var house = Rec("house-gap", FcsRecordType.Building, "Shop House");

        var bedFn = Rec("bed-fn", FcsRecordType.BuildingFunctionality, "Bed Fn");
        bedFn.Ints["function"] = TownBuildings.BedFunction;
        var bedBld = Rec("bed-bld", FcsRecordType.Building, "Private Bed");
        bedBld.References["functionality"] = [Ref("bed-fn")];

        var cageFn = Rec("cage-fn", FcsRecordType.BuildingFunctionality, "Cage Fn");
        cageFn.Ints["function"] = TownBuildings.CageFunction;
        var cageBld = Rec("cage-bld", FcsRecordType.Building, "Town Cage");
        cageBld.References["functionality"] = [Ref("cage-fn")];

        var rival = Rec("21-t", FcsRecordType.Faction, "Rivals");
        rival.Ints["default relation"] = 0;

        var overrideTown = Rec("32-t", FcsRecordType.Town, "Conquered Testville");
        overrideTown.Ints["type"] = 2;
        overrideTown.Floats["size radius"] = 300;
        overrideTown.Floats["town radius mult"] = 1;
        overrideTown.References["faction"] = [Ref("21-t")];
        overrideTown.References["residents"] = [Ref("12-t", 1, 0)];

        var uniqueChar = Rec("uniq-gap", FcsRecordType.Character, "Unique Hero");
        uniqueChar.Bools["unique"] = true;
        uniqueChar.References["race"] = [Ref("1-t", 100)];

        var pup = Rec("pup-t", FcsRecordType.AnimalCharacter, "Pup");
        pup.References["race"] = [Ref("1-t", 100)];
        pup.Floats["animal age random"] = 0.5f;

        var uniqueCaptive = Rec("uniq-captive", FcsRecordType.Character, "Unique Captive");
        uniqueCaptive.Bools["unique"] = true;
        uniqueCaptive.References["race"] = [Ref("1-t", 100)];

        var captiveSquad = Rec("captive-gap", FcsRecordType.SquadTemplate, "Captives");
        captiveSquad.References["squad"] = [Ref("uniq-captive", 1)];
        shopTemplate.References["prisoners"] = [Ref("captive-gap", 1)];

        return [sword, sword2, leg, leg2, pack, vendorList, shopTemplate, box, house, bedFn, bedBld, cageFn, cageBld, rival, overrideTown, uniqueChar, pup, uniqueCaptive, captiveSquad];
    }

    static TownBuilding ShopBuilding(string key, Vector3 pos) => new(key, "house-gap", "Shop House", pos, 0, true, false, [])
    {
        Zone = WorldLayout.ZoneOf(pos.X, pos.Z),
        CanHouse = true,
        Spots = [new HomeSpot(HomeSpotKind.Bed, pos, 0) { Record = "bed-bld" }],
        Fixtures =
        [
            new TownFixture(key + "/shopbox", "box-gap", false, pos, 0)
            {
                Function = TownBuildings.ShopFunction,
                StorageWidth = 10,
                StorageHeight = 10,
            },
            new TownFixture(key + "/cage", "cage-bld", false, pos, 0)
            {
                Function = TownBuildings.CageFunction,
            },
        ],
    };

    static (SimWorld World, PopulationSystem Pop, TradeSystem Trade, PopulationData Data, SerialHook Hook) BuildWorld(
        GameDatabase? db = null, IReadOnlyList<TownPlacement>? placements = null, IAppearanceSource? appearances = null, int threads = 1,
        IReadOnlyDictionary<string, List<TownBuilding>>? buildings = null)
    {
        db ??= SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords());
        placements ??=
        [
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        ];
        var data = PopulationData.Create(db, placements, appearances: appearances, buildings: buildings);
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var systems = SyntheticTown.Standard(data, walk, StandardParts.All,
            new PopulationSettings { CheckEveryTicks = 1, FastZoneHopping = false });
        var hook = new SerialHook();
        var world = new SimWorld(new WorldSettings { Seed = 19, Threads = threads, PublishSnapshots = false }, walk,
            [.. systems.Systems, hook]);
        world.Commands.Enqueue(new FocusCommand(new Vector3(-90000, 0, -90000)) { Tick = 0 });
        return (world, systems.Population!, systems.Trade!, data, hook);
    }

    [Fact]
    public void Mp0_JoinNpcPlatoon_removes_actor_from_old_squad_and_cleans_up_leader_size_and_roles()
    {
        var (world, pop, _, data, hook) = BuildWorld();
        using var scope = world;
        int faction = data.FactionIndex("20-t");

        int pA = pop.SpawnPlatoon(world, faction, "12-t", 0, new Vector2(1000, 2000), 0, 50);
        int pB = pop.SpawnPlatoon(world, faction, "12-t", 0, new Vector2(1010, 2000), 0, 50);
        Assert.True(pA >= 0 && pB >= 0);

        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world.Tick });
        world.RunTicks(170);

        var plA = world.Platoons.Find(pA)!;
        var plB = world.Platoons.Find(pB)!;
        Assert.Equal(PlatoonState.Loaded, plA.State);
        Assert.Equal(PlatoonState.Loaded, plB.State);

        var sqA = world.Squads.Find(plA.SquadId)!;
        var sqB = world.Squads.Find(plB.SquadId)!;
        var leaderA = sqA.Leader;
        var oldLeaderB = sqB.Leader;
        int countABefore = sqA.Members.Count;
        int countBBefore = sqB.Members.Count;

        bool joined = false;
        RunSerial(world, hook, w => joined = w.Physical.JoinNpcPlatoon(leaderA, pB, asLeader: true));

        Assert.True(joined);
        Assert.DoesNotContain(leaderA, sqA.Members);
        Assert.Contains(leaderA, sqB.Members);
        Assert.Equal(countABefore - 1, sqA.Members.Count);
        Assert.Equal(countABefore - 1, plA.Size);
        Assert.Equal(countBBefore + 1, sqB.Members.Count);
        Assert.Equal(countBBefore + 1, plB.Size);
        Assert.NotEqual(leaderA, sqA.Leader);
        Assert.False(sqA.Leader.IsNone);
        Assert.Equal((int)SquadRole.Leader, world.Characters.Cold(sqA.Leader.Slot)!.Role);
        Assert.Equal(leaderA, sqB.Leader);
        Assert.Equal((int)SquadRole.Leader, world.Characters.Cold(leaderA.Slot)!.Role);
        Assert.Equal((int)SquadRole.Squad1, world.Characters.Cold(oldLeaderB.Slot)!.Role);

        // Emptying sqA completely clears sqA.Leader to CharacterId.None and sets plA.Size to 0.
        foreach (var remaining in sqA.Members.ToList())
        {
            bool moved = false;
            RunSerial(world, hook, w => moved = w.Physical.JoinNpcPlatoon(remaining, pB, asLeader: false));
            Assert.True(moved);
        }

        Assert.Empty(sqA.Members);
        Assert.True(sqA.Leader.IsNone);
        Assert.Equal(0, plA.Size);
    }

    [Fact]
    public void Mp1a_EnsurePlatoonStored_deferred_look_equipment_refresh_and_save_roundtrip()
    {
        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords());
        var appearances = new StubAppearances(db);
        var placements = new[]
        {
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        };
        var (world, pop, _, data, hook) = BuildWorld(db, placements, appearances);
        using var scope = world;

        int faction = data.FactionIndex("20-t");
        int pId = pop.SpawnPlatoon(world, faction, "12-t", 0, new Vector2(1000, 2000), 0, 50, money: 777);
        Assert.True(pId >= 0);

        Assert.True(pop.EnsurePlatoonStored(world, pId, rollLook: false));
        Assert.Equal(0, world.Characters.Count);

        var p = world.Platoons.Find(pId)!;
        Assert.NotNull(p.Stored);
        Assert.True(p.Stored!.Members.Count > 0);
        Assert.All(p.Stored.Members, m => Assert.Null(m.Cold.Appearance));
        Assert.Equal(0, appearances.Created);

        // Idempotent second call keeps the same StoredSquad and member references.
        var firstCold = p.Stored.Members[0].Cold;
        Assert.True(pop.EnsurePlatoonStored(world, pId, rollLook: false));
        Assert.Same(firstCold, p.Stored.Members[0].Cold);

        // Assign ModTags, LastingId and equip a weapon offscreen.
        p.ModTags["wc"] = "wc_p:a1";
        var lid = world.LastingIds.GetOrGive(firstCold);
        Assert.False(lid.IsNone);

        var katana = data.Items.Create("sword-t", 1)!;
        Assert.True(firstCold.Inventory!.Add(katana));
        PhysicalActionResult equipRes = default;
        RunSerial(world, hook, w => equipRes = w.Physical.EquipStored(firstCold, katana));
        Assert.True(equipRes.Ok);
        Assert.NotNull(firstCold.Fighter?.BackWeapon ?? firstCold.Fighter?.HipWeapon);

        // Also test a ModSpawned platoon with Origin < 0 saves cleanly via FreshNpcWriter.Written.
        var townlessStored = new StoredSquad { Name = "Townless", Pinned = false, Anchor = new Vector2(5000, 5000) };
        int townlessId = world.Platoons.NextId();
        var townless = new Platoon
        {
            Id = townlessId,
            Origin = -1,
            TemplateId = "12-t",
            Faction = faction,
            Key = 12345,
            Size = 1,
            Position = new Vector2(5000, 5000),
            Money = 420,
            ModSpawned = true,
        };
        world.Platoons.Add(townless);
        Assert.True(pop.EnsurePlatoonStored(world, townlessId, rollLook: false));
        townless.ModTags["wc"] = "wc_p:townless";

        // Save -> load -> unpack via EnsurePlatoonStored -> save again (verifies WriteSavedNpcs skips Stored != null, no duplication).
        string folder = Path.Combine(TempDir("mp1a"), "slot");
        try
        {
            var capture = SaveCapture.Capture(world, data, new SaveClock(1, 8, 0), options: new SaveCaptureOptions { Placements = placements });
            capture.Write(folder);

            var (world2, pop2, _, data2, _) = BuildWorld(db, placements, appearances);
            using var scope2 = world2;
            SaveLoader.Load(world2, SaveGame.Load(folder), data2);

            var restored = world2.Platoons.All.Single(x => x.ModTags.GetValueOrDefault("wc") == "wc_p:a1");
            Assert.Equal(777, restored.Money);
            Assert.True(pop2.EnsurePlatoonStored(world2, restored.Id, rollLook: false));
            Assert.Equal(lid, restored.Stored!.Members[0].Cold.LastingId);

            var restoredTownless = world2.Platoons.All.Single(x => x.ModTags.GetValueOrDefault("wc") == "wc_p:townless");
            Assert.Equal(-1, restoredTownless.Origin);
            Assert.Equal(420, restoredTownless.Money);

            // Faction change on an unpacked Saved+Stored platoon must persist through FreshNpcWriter.PlatoonRecord.
            int rivalFaction = data2.FactionIndex("21-t");
            restored.SetFaction(rivalFaction);
            foreach (var m in restored.Stored!.Members) m.Cold.Faction = rivalFaction;

            // Second save must not duplicate the unpacked Saved+Stored platoon and must keep its updated faction.
            var capture2 = SaveCapture.Capture(world2, data2, new SaveClock(1, 9, 0), options: new SaveCaptureOptions { Placements = placements });
            var savedPlatoon2 = Assert.Single(capture2.Platoons, sp => sp.Record.Strings.GetValueOrDefault("meitou mod tag wc") == "wc_p:a1");
            Assert.Equal("21-t", savedPlatoon2.FactionId);
            Assert.Equal("Rivals", savedPlatoon2.Record.Strings.GetValueOrDefault("faction name"));

            // Now bring focus onto restored platoon: SpawnKeptMember rolls deferred look and refreshes equipment.
            int createdBefore = appearances.Created;
            world2.Commands.Enqueue(new FocusCommand(new Vector3(restored.Position.X, 300, restored.Position.Y)) { Tick = world2.Tick });
            world2.RunTicks(170);

            Assert.Equal(PlatoonState.Loaded, restored.State);
            Assert.True(appearances.Created > createdBefore);
            var liveId = world2.LastingIds.Find(lid);
            Assert.False(liveId.IsNone);
            var liveCold = world2.Characters.Cold(liveId.Slot)!;
            Assert.NotNull(liveCold.Appearance);
            Assert.False(liveCold.EquipmentDirty);
            Assert.Contains(liveCold.Inventory!.Items, i => i.Record == "sword-t" && i.Section != "main");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }

    [Fact]
    public void Mp1b_EnsureTownOffscreen_initializes_fixtures_shop_stock_and_hydrates_without_resets()
    {
        var db = SyntheticTown.Database(residentSquads: 0, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords(),
            changeTown: t =>
            {
                t.Bools["residents override"] = true;
                t.References["residents"] = [Ref("shop-gap", 1, 0)];
                t.References["bar squads"] = [Ref("12-t", 1, 100)];
            });
        var placements = new[]
        {
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        };
        var shopHouse = ShopBuilding("shop-house-0", SyntheticTown.Centre);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal) { ["inst"] = [shopHouse] };
        var (world, pop, _, data, _) = BuildWorld(db, placements, buildings: buildings);
        using var scope = world;

        Assert.Equal(0, world.Characters.Count);
        Assert.True(pop.EnsureTownOffscreen(world, 0, rollLooks: false));
        Assert.Equal(0, world.Characters.Count);
        Assert.True(world.Fixtures.IsRegistered(0));
        Assert.Contains(data.Sites[0].Zone, world.VisitedZones);
        Assert.DoesNotContain(data.Sites[1].Zone, world.VisitedZones);

        var shopPlatoon = Assert.Single(world.Platoons.All, p => p.Origin == 0 && p.TemplateId == "shop-gap");
        Assert.True(shopPlatoon.Pinned);
        Assert.NotNull(shopPlatoon.Stored?.Shop);
        Assert.True(shopPlatoon.Money > 0);
        var shopFixture = world.Fixtures.Find("shop-house-0/shopbox")!;
        Assert.NotEmpty(shopFixture.Contents!.Items);
        var captivePlatoon = Assert.Single(world.Platoons.All, p => p.Origin == 0 && p.TemplateId == "captive-gap");
        Assert.True(captivePlatoon.Imprisoned);
        Assert.Equal("shop-house-0/cage", captivePlatoon.Stored!.Members[0].Cold.InWhat);
        Assert.Equal(UniqueState.Imprisoned, world.Uniques.StateOf("uniq-captive"));

        // Idempotent second call changes nothing.
        int countBefore = world.Platoons.All.Count();
        long moneyBefore = shopPlatoon.Money;
        Assert.True(pop.EnsureTownOffscreen(world, 0, rollLooks: false));
        Assert.Equal(countBefore, world.Platoons.All.Count());
        Assert.Equal(moneyBefore, shopPlatoon.Money);

        // Mutate money and container stock offscreen, then teleport player focus to the town.
        shopPlatoon.Money = 12345;
        var extraItem = data.Items.Create("71-t", 4)!;
        Assert.True(shopFixture.Contents.Add(extraItem));

        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world.Tick });
        world.RunTicks(170);

        Assert.Equal(SiteStatus.Loaded, pop.StatusOf(0));
        Assert.Equal(PlatoonState.Loaded, shopPlatoon.State);
        var liveShopSquad = world.Squads.Find(shopPlatoon.SquadId)!;
        Assert.Equal(12345, liveShopSquad.Money);
        Assert.Equal(4, shopFixture.Contents.Items.Where(i => i.Record == "71-t").Sum(i => i.Quantity));
        Assert.False(world.Fixtures.Find("shop-house-0/cage")!.Occupant.IsNone);
        Assert.Equal(countBefore, world.Platoons.All.Count(p => p.Origin == 0));
    }

    [Fact]
    public void Mp1c_TransferStoredMember_and_SpawnMemberIntoPlatoon_conserve_identity_and_respect_caps()
    {
        var (world, pop, _, data, _) = BuildWorld();
        using var scope = world;
        int factionA = data.FactionIndex("20-t");
        int factionB = data.FactionIndex("21-t");

        int pA = pop.SpawnPlatoon(world, factionA, "12-t", 0, new Vector2(2000, 2000), 0, 20, maxMembers: 1);
        int pB = pop.SpawnPlatoon(world, factionB, "12-t", 0, new Vector2(2200, 2200), 0, 20, maxMembers: 1);
        Assert.True(pop.EnsurePlatoonStored(world, pA));
        Assert.True(pop.EnsurePlatoonStored(world, pB));

        var plA = world.Platoons.Find(pA)!;
        var plB = world.Platoons.Find(pB)!;
        var movingCold = plA.Stored!.Members[0].Cold;
        var lid = world.LastingIds.GetOrGive(movingCold);

        Assert.True(pop.TransferStoredMember(world, pA, 0, pB, asLeader: true));
        Assert.Null(world.Platoons.Find(pA));   // emptied source cleaned up
        Assert.Equal(2, plB.Stored!.Members.Count);
        Assert.Equal(2, plB.Size);
        Assert.Same(movingCold, plB.Stored.Members[1].Cold);
        Assert.Equal(lid, plB.Stored.Members[1].Cold.LastingId);
        Assert.Equal(factionB, movingCold.Faction);
        Assert.Equal((int)SquadRole.Leader, movingCold.Role);
        Assert.True(plB.Stored.Members[1].Leader);
        Assert.False(plB.Stored.Members[0].Leader);

        // SpawnMemberIntoPlatoon / TrySpawnMemberIntoPlatoon off-screen (animal pup + unique gating).
        Assert.True(pop.TrySpawnMemberIntoPlatoon(world, pB, "pup-t", out var liveId, out var pup, options: new SpawnOptions(0.1f)));
        Assert.True(liveId.IsNone);
        Assert.NotNull(pup);
        Assert.Equal(0.1f, pup!.Cold.ShownAge);
        Assert.Equal(3, plB.Size);

        Assert.True(pop.TrySpawnMemberIntoPlatoon(world, pB, "uniq-gap", out _, out var uniqueStored));
        Assert.NotNull(uniqueStored);
        Assert.False(pop.TrySpawnMemberIntoPlatoon(world, pB, "uniq-gap", out _, out _));   // unique already claimed

        // Load pB and spawn a live member directly into it.
        world.Commands.Enqueue(new FocusCommand(new Vector3(plB.Position.X, 300, plB.Position.Y)) { Tick = world.Tick });
        world.RunTicks(170);
        Assert.Equal(PlatoonState.Loaded, plB.State);

        var addedLive = pop.SpawnMemberIntoPlatoon(world, pB, "2-t");
        Assert.False(addedLive.IsNone);
        Assert.Equal(5, world.Squads.Find(plB.SquadId)!.Members.Count);
        Assert.Equal(5, plB.Size);
    }

    [Fact]
    public void Mp1d_TradeOffscreen_EquipStored_and_FitStoredProsthetic_operate_on_real_entities()
    {
        var db = SyntheticTown.Database(residentSquads: 0, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords(),
            changeTown: t =>
            {
                t.Bools["residents override"] = true;
                t.References["residents"] = [Ref("shop-gap", 1, 0)];
            });
        var shopHouse = ShopBuilding("shop-house-trade", SyntheticTown.Centre);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal) { ["inst"] = [shopHouse] };
        var (world, pop, trade, data, hook) = BuildWorld(db, buildings: buildings);
        using var scope = world;

        var watcher = new TradeWatcher();
        world.AddSystem(watcher);

        Assert.True(pop.EnsureTownOffscreen(world, 0));

        var trader = Assert.Single(world.Platoons.All, p => p.TemplateId == "shop-gap");
        var shop = trader.Stored!.Shop!;
        var shopFixture = world.Fixtures.Find("shop-house-trade/shopbox")!;
        var stockItem = shopFixture.Contents!.Items.First();

        int customerFaction = data.FactionIndex("21-t");
        int custId = pop.SpawnPlatoon(world, customerFaction, "12-t", 0, new Vector2(1500, 2000), 0, 20, money: 5000, maxMembers: 1);
        Assert.True(pop.EnsurePlatoonStored(world, custId));
        var customerPlatoon = world.Platoons.Find(custId)!;
        var customer = customerPlatoon.Stored!.Members[0];

        long totalCatsBefore = customerPlatoon.Money + trader.Money;
        int totalStockBefore = shopFixture.Contents.Items.Sum(i => i.Quantity);

        ShopTradeResult buyResult = default;
        RunSerial(world, hook, w => buyResult = trade.TradeOffscreen(w, customerPlatoon, customer, trader, shop, stockItem, 1, sell: false));
        Assert.Null(buyResult.Error);
        Assert.Equal(1, buyResult.Units);
        Assert.True(buyResult.Price > 0);
        Assert.Equal(totalCatsBefore, customerPlatoon.Money + trader.Money);
        Assert.Equal(totalStockBefore - 1, shopFixture.Contents.Items.Sum(i => i.Quantity));
        Assert.Contains(customer.Cold.Inventory!.Items, i => i.Record == stockItem.Record);
        Assert.Single(watcher.Sales);

        // Sell a sword back into the real shop container.
        var sword = data.Items.Create("sword-t", 1)!;
        Assert.True(customer.Cold.Inventory!.Add(sword));
        ShopTradeResult sellResult = default;
        RunSerial(world, hook, w => sellResult = trade.TradeOffscreen(w, customerPlatoon, customer, trader, shop, sword, 1, sell: true));
        Assert.Null(sellResult.Error);
        Assert.Equal(1, sellResult.Units);
        Assert.Equal(totalCatsBefore, customerPlatoon.Money + trader.Money);
        Assert.Contains(shopFixture.Contents.Items, i => i.Record == "sword-t");

        // EquipStored (equip + atomic replace).
        var w1 = data.Items.Create("sword-t", 1)!;
        var w2 = data.Items.Create("sword2-t", 1)!;
        Assert.True(customer.Cold.Inventory.Add(w1));
        Assert.True(customer.Cold.Inventory.Add(w2));
        PhysicalActionResult eq1 = default, eq2 = default;
        RunSerial(world, hook, w => eq1 = w.Physical.EquipStored(customer.Cold, w1));
        RunSerial(world, hook, w => eq2 = w.Physical.EquipStored(customer.Cold, w2, replaced: w1));
        Assert.True(eq1.Ok);
        Assert.True(eq2.Ok);
        Assert.True(customer.Cold.EquipmentDirty);
        Assert.Equal("main", w1.Section);
        Assert.NotEqual("main", w2.Section);

        // FitStoredProsthetic (fit on stump + replace).
        var medical = customer.Cold.Medical!;
        var stump = medical.LimbPart(2)!;   // Left Leg
        stump.Limb = LimbState.Stump;
        var leg1 = data.Items.Create("leg-t", 1)!;
        var leg2 = data.Items.Create("leg2-t", 1)!;
        Assert.True(customer.Cold.Inventory.Add(leg1));
        Assert.True(customer.Cold.Inventory.Add(leg2));

        PhysicalActionResult fit1 = default, fit2 = default;
        RunSerial(world, hook, w => fit1 = w.Physical.FitStoredProsthetic(customer.Cold, leg1));
        Assert.True(fit1.Ok);
        Assert.Equal(LimbState.Replaced, stump.Limb);
        Assert.Same(leg1, stump.ReplacementItem);

        RunSerial(world, hook, w => fit2 = w.Physical.FitStoredProsthetic(customer.Cold, leg2, replaced: leg1));
        Assert.True(fit2.Ok);
        Assert.Same(leg2, stump.ReplacementItem);
        Assert.Equal("main", leg1.Section);
    }

    [Fact]
    public void Mp1e_TownMachinesOf_StepTownMachineOffscreen_and_UnloadedTownMachineStride()
    {
        var water = Rec("water-m", FcsRecordType.Item, "Water");
        water.Floats["weight kg"] = 1;
        water.Ints["stackable"] = 100;

        var wellFn = Rec("well-fn", FcsRecordType.BuildingFunctionality, "Well Fn");
        wellFn.Ints["function"] = MachineData.MineFunction;
        wellFn.Ints["stat used"] = (int)StatsEnumerated.Labouring;
        wellFn.Floats["production mult"] = 0.2f;
        wellFn.Ints["max operators"] = 1;
        wellFn.References["produces"] = [Ref("water-m", 20)];

        var wellBld = Rec("well-bld", FcsRecordType.Building, "Town Well");
        wellBld.Floats["output rate"] = 1f;
        wellBld.References["functionality"] = [Ref("well-fn")];

        var crop = Rec("crop-m", FcsRecordType.Item, "Crop");
        crop.Floats["weight kg"] = 1;
        crop.Ints["stackable"] = 100;

        var farmData = Rec("farm-data", FcsRecordType.FarmData, "Farm Data");
        farmData.Ints["amount"] = 4;
        farmData.Floats["growth time"] = 1f;
        farmData.Floats["harvest time"] = 1f;
        farmData.Floats["death time"] = 10f;
        farmData.Floats["consumption rate"] = 0f;
        farmData.Floats["output per plant"] = 2f;

        var farmFn = Rec("farm-fn", FcsRecordType.BuildingFunctionality, "Farm Fn");
        farmFn.Ints["function"] = MachineData.MineFunction;
        farmFn.Ints["stat used"] = (int)StatsEnumerated.Farming;
        farmFn.Ints["max operators"] = 1;
        farmFn.References["produces"] = [Ref("crop-m", 20)];

        var farmBld = Rec("farm-bld", FcsRecordType.Building, "Town Farm");
        farmBld.References["functionality"] = [Ref("farm-fn")];
        farmBld.References["farm data"] = [Ref("farm-data")];

        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true,
            extra: [water, wellFn, wellBld, crop, farmData, farmFn, farmBld]);
        var wellBuilding = new TownBuilding("tw-well", "well-bld", "Town Well", SyntheticTown.Centre, 0, true, false, []);
        var farmBuilding = new TownBuilding("tw-farm", "farm-bld", "Town Farm", SyntheticTown.Centre + new Vector3(10, 0, 0), 0, true, false, []);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [wellBuilding, farmBuilding],
        };
        var (world, pop, _, _, hook) = BuildWorld(db, buildings: buildings);
        using var scope = world;

        var prod = world.SystemOf<ProductionSystem>()!;

        Assert.True(pop.EnsureTownOffscreen(world, 0));

        var machines = prod.TownMachinesOf(world, 0);
        Assert.Equal(2, machines.Count);
        var well = Assert.Single(machines, m => m.Site == ProductionSystem.TownWorkId(wellBuilding));
        var farm = Assert.Single(machines, m => m.Site == ProductionSystem.TownWorkId(farmBuilding));

        // Step producer offscreen with a real stored worker -> real output + real XP!
        var worker = world.Platoons.All.First(p => p.Origin == 0 && p.Stored is { Members.Count: > 0 }).Stored!.Members[0].Cold;
        float labourBefore = worker.Stats![StatsEnumerated.Labouring];
        bool stepped = false;
        RunSerial(world, hook, w => stepped = prod.StepTownMachineOffscreen(w, well, worker, 30f));
        Assert.True(stepped);
        Assert.True(well.Output!.Count > 0 || well.Output.Progress > 0);
        Assert.True(worker.Stats[StatsEnumerated.Labouring] > labourBefore);

        // UnloadedTownMachineStride validation and coalesced farm growth.
        Assert.Equal(1, world.UnloadedTownMachineStride);
        Assert.Throws<ArgumentOutOfRangeException>(() => world.UnloadedTownMachineStride = 0);

        world.UnloadedTownMachineStride = 10;
        farm.Farm!.Growth = 0.1f;
        world.RunTicks(1);   // tick 0 runs
        float growthAfterTick1 = farm.Farm.Growth;

        // Advance ticks until tick % 10 != 0 -> unloaded farm skips growth.
        world.RunTicks(1);
        Assert.Equal(growthAfterTick1, farm.Farm.Growth);

        // Advance past the stride boundary -> unloaded farm catches up cleanly.
        world.RunTicks(10);
        Assert.True(farm.Farm.Growth > growthAfterTick1);
    }

    [Fact]
    public void Mp1f_UnpinPlatoon_and_opt_in_conservation_flags_default_false_and_enforce_conservation()
    {
        var db = SyntheticTown.Database(residentSquads: 0, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords(),
            changeTown: t =>
            {
                t.Bools["residents override"] = true;
                t.References["residents"] = [Ref("shop-gap", 1, 0)];
            });
        var shopHouse = ShopBuilding("shop-house-flags", SyntheticTown.Centre);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal) { ["inst"] = [shopHouse] };
        var (world, pop, trade, data, _) = BuildWorld(db, buildings: buildings);
        using var scope = world;

        // Strict opt-in defaults.
        Assert.False(world.SuppressVanillaRestock);
        Assert.False(world.SuppressVanillaNpcTrade);
        Assert.False(world.SuppressVanillaPopulationMagic);
        Assert.False(world.AllowNpcSharedFeeding);
        Assert.False(world.AllowPhysicalTrespassBeds);
        Assert.False(world.AllowTownBoundaryConstruction);
        Assert.Equal(1, world.UnloadedTownMachineStride);

        Assert.True(pop.EnsureTownOffscreen(world, 0));

        // UnpinPlatoon unlocks HoldPlatoon / SendPlatoon for a pinned town platoon.
        var shopPlatoon = Assert.Single(world.Platoons.All, p => p.TemplateId == "shop-gap");
        Assert.True(shopPlatoon.Pinned);
        Assert.False(PopulationSystem.HoldPlatoon(world, shopPlatoon.Id, true));
        Assert.True(PopulationSystem.UnpinPlatoon(world, shopPlatoon.Id, unpin: true));
        Assert.False(shopPlatoon.Pinned);
        Assert.True(PopulationSystem.HoldPlatoon(world, shopPlatoon.Id, true));
        Assert.True(PopulationSystem.SendPlatoon(world, shopPlatoon.Id, new Vector2(3000, 3000)));
        Assert.True(PopulationSystem.UnpinPlatoon(world, shopPlatoon.Id, unpin: false));
        Assert.True(shopPlatoon.Pinned);
        Assert.False(shopPlatoon.Held);

        // SuppressVanillaRestock gates DailyRestock.Due.
        var shop = shopPlatoon.Stored!.Shop!;
        shop.NextRestockTick = 0;
        Assert.True(DailyRestock.Due(world, shop));
        world.SuppressVanillaRestock = true;
        Assert.False(DailyRestock.Due(world, shop));

        // SuppressVanillaNpcTrade blocks NpcTrade.Buy.
        world.SuppressVanillaNpcTrade = true;
        Assert.Equal(NpcSale.NoItem, NpcTrade.Buy(world, trade.Market(world), data.PlayerFaction, 0, shopHouse, 3, 1));

        // SuppressVanillaPopulationMagic prevents FillPools roaming spawns, CheckRegeneration and p.Regenerate on activation.
        world.SuppressVanillaPopulationMagic = true;
        int platoonsBefore = world.Platoons.All.Count();
        shopPlatoon.Regenerate = true;
        shopPlatoon.Stored.Members[0].Cold.Name = "Original Shopkeep";
        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world.Tick });
        world.RunTicks(170);
        Assert.Equal(PlatoonState.Loaded, shopPlatoon.State);
        var loadedSquad = world.Squads.Find(shopPlatoon.SquadId)!;
        Assert.Equal("Original Shopkeep", world.Characters.Cold(loadedSquad.Members[0].Slot)!.Name);
        Assert.Equal(platoonsBefore, world.Platoons.All.Count());

        // AllowNpcSharedFeeding lets a hungry NPC eat from a squad mate's backpack only when opted in.
        int npcFaction = data.FactionIndex("21-t");
        int npcP = pop.SpawnPlatoon(world, npcFaction, "12-t", 0, new Vector2(SyntheticTown.Centre.X, SyntheticTown.Centre.Z), 0, 20, maxMembers: 2);
        world.RunTicks(170);
        var npcSquad = world.Squads.Find(world.Platoons.Find(npcP)!.SquadId)!;
        var hungry = world.Characters.Cold(npcSquad.Members[0].Slot)!;
        var carrier = world.Characters.Cold(npcSquad.Members[1].Slot)!;
        hungry.Inventory!.Items.Clear();
        hungry.FedTo = MedicalContext.NoHungerFloor;
        hungry.Medical!.Hunger = 1.5f;
        hungry.Medical.Fed = 0f;

        var pack = data.Items.Create("pack-t", 1)!;
        pack.Section = "backpack_attach";
        pack.Contents!.Add(data.Items.Create("70-t", 1)!);
        carrier.Inventory!.Items.Add(pack);
        world.Characters.Place(npcSquad.Members[0].Slot, SyntheticTown.Centre, 0);
        world.Characters.Place(npcSquad.Members[1].Slot, SyntheticTown.Centre + new Vector3(2, 0, 0), 0);

        world.RunTicks(35);
        Assert.Equal(0f, hungry.Medical.Fed);   // default false: NPC does not eat from mate's backpack

        world.AllowNpcSharedFeeding = true;
        hungry.Medical.Hunger = 1.5f;
        world.RunTicks(35);
        Assert.True(hungry.Medical.Fed > 0f);   // opt-in true: NPC eats from mate's backpack
    }

    [Fact]
    public void Mp2a_and_Mp2b_SetSiteOwner_NpcAccounts_and_FedTo_persist_across_save_load()
    {
        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords());
        var placements = new[]
        {
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        };
        var (world, pop, _, data, hook) = BuildWorld(db, placements);
        using var scope = world;

        var playerSquad = pop.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));
        var playerLeader = world.Characters.Cold(playerSquad.Leader.Slot)!;
        playerLeader.FedTo = MedicalContext.NoHungerFloor;

        int staticFaction = data.FactionIndex("21-t");
        int dynamicFaction = -1;
        RunSerial(world, hook, w => dynamicFaction = w.Physical.RegisterNpcFaction("wc-free-cities", "Free Cities", staticFaction));
        Assert.True(dynamicFaction >= 0);

        Assert.True(world.TryAddFactionMoney(staticFaction, 4200));
        Assert.True(world.SetFactionDisplayName(staticFaction, "Renamed Rivals"));
        Assert.True(world.TryAddFactionMoney(dynamicFaction, 9876));
        Assert.True(world.SetFactionDisplayName(dynamicFaction, "Free Cities Republic"));

        Assert.True(pop.EnsureTownOffscreen(world, 1));
        Assert.True(pop.SetSiteOwner(world, 1, dynamicFaction));
        Assert.Equal(dynamicFaction, data.FactionOfSite(1));

        // Also mark an unloaded stored NPC with FedTo = NoHungerFloor.
        var storedNpc = world.Platoons.All.First(p => p.Origin == 1 && p.Stored is { Members.Count: > 0 });
        storedNpc.ModTags["wc"] = "wc_p:fed_test";
        storedNpc.Stored!.Members[0].Cold.FedTo = MedicalContext.NoHungerFloor;

        string folder = Path.Combine(TempDir("mp2ab"), "slot");
        try
        {
            var save = SaveCapture.Capture(world, data, new SaveClock(2, 10, 0), options: new SaveCaptureOptions { Placements = placements });
            save.Write(folder);

            var freshData = data.WithFreshFactionCatalogue();
            Assert.Equal(freshData.FactionIndex("20-t"), freshData.FactionOfSite(1));   // no SetSiteOwner leak into fresh clone
            var walk = new OpenGroundWalkability(SyntheticTown.Ground);
            var systems = SyntheticTown.Standard(freshData, walk, StandardParts.All,
                new PopulationSettings { CheckEveryTicks = 1, FastZoneHopping = false });
            using var world2 = new SimWorld(new WorldSettings { Seed = 19, PublishSnapshots = false }, walk, systems.Systems);
            SaveLoader.Load(world2, SaveGame.Load(folder), freshData);

            int restoredDynamic = freshData.FactionIndex("wc-free-cities");
            Assert.True(restoredDynamic >= 0);
            Assert.Equal(restoredDynamic, freshData.FactionOfSite(1));
            Assert.Equal(4200, world2.FactionMoney(freshData.FactionIndex("21-t")));
            Assert.Equal("Renamed Rivals", world2.GetFactionDisplayName(freshData.FactionIndex("21-t")));
            Assert.Equal(9876, world2.FactionMoney(restoredDynamic));
            Assert.Equal("Free Cities Republic", world2.GetFactionDisplayName(restoredDynamic));

            var restoredPlayer = world2.Squads.Find(world2.Player.Squad)!;
            Assert.Equal(MedicalContext.NoHungerFloor, world2.Characters.Cold(restoredPlayer.Leader.Slot)!.FedTo);

            var restoredNpc = world2.Platoons.All.Single(p => p.ModTags.GetValueOrDefault("wc") == "wc_p:fed_test");
            Assert.True(systems.Population!.EnsurePlatoonStored(world2, restoredNpc.Id));
            Assert.Equal(MedicalContext.NoHungerFloor, restoredNpc.Stored!.Members[0].Cold.FedTo);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }

    [Fact]
    public void Mp2a_SetSiteOwner_on_loaded_town_defers_override_version_until_unload()
    {
        var (world, pop, _, data, _) = BuildWorld();
        using var scope = world;

        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world.Tick });
        world.RunTicks(5);
        Assert.Equal(SiteStatus.Loaded, pop.StatusOf(0));

        int rival = data.FactionIndex("21-t");
        Assert.True(pop.SetSiteOwner(world, 0, rival, keepResidents: true, overrideTownId: "32-t"));
        Assert.Equal(rival, data.FactionOfSite(0));
        Assert.Null(data.Sites[0].Replacement);   // deferred while loaded

        world.Commands.Enqueue(new FocusCommand(new Vector3(-90000, 0, -90000)) { Tick = world.Tick });
        world.RunTicks(160);
        Assert.Equal(SiteStatus.Unloaded, pop.StatusOf(0));
        Assert.Equal("32-t", data.Sites[0].Replacement?.Id);
        Assert.Equal(rival, data.FactionOfSite(0));
    }

    [Fact]
    public void Mp2c_AllowPhysicalTrespassBeds_and_AllowTownBoundaryConstruction_are_opt_in()
    {
        var shack = Rec("shack-c", FcsRecordType.Building, "Shack");
        shack.Bools["is furniture"] = false;
        shack.Ints["build materials"] = 1;

        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true,
            extra: [.. GearAndTradeRecords(), shack]);
        var house = ShopBuilding("priv-house", SyntheticTown.Centre);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal) { ["inst"] = [house] };
        var (world, pop, _, _, _) = BuildWorld(db, buildings: buildings);
        using var scope = world;

        pop.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));
        Assert.True(pop.EnsureTownOffscreen(world, 0));

        var bed = world.Fixtures.Find(house.Key + "@bed0")!;
        var beds = world.SystemOf<BedSystem>()!;
        int playerFaction = world.Player.Faction;

        Assert.Equal(-1, beds.Cost(world, bed, playerFaction));
        world.AllowPhysicalTrespassBeds = true;
        Assert.Equal(0, beds.Cost(world, bed, playerFaction));

        var construction = world.SystemOf<ConstructionSystem>()!;
        var plan = new PlannedBuilding("shack-c", SyntheticTown.Centre + new Vector3(20, 0, 0), Quaternion.Identity);
        Assert.Null(construction.PlaceSites(world, [plan], complete: false)[0]);

        world.AllowTownBoundaryConstruction = true;
        var placed = construction.PlaceSites(world, [plan], complete: false)[0];
        Assert.NotNull(placed);
    }

    [Fact]
    public void Offscreen_mutations_enforce_serial_phase_and_preserve_multithread_determinism()
    {
        var (world1, pop1, trade1, data1, hook1) = BuildWorld(threads: 1);
        using var _1 = world1;
        Assert.True(pop1.EnsureTownOffscreen(world1, 0));

        var platoon = world1.Platoons.All.First(p => p.Stored is { Members.Count: > 0 });
        var cold = platoon.Stored!.Members[0].Cold;
        var item = data1.Items.Create("sword-t", 1)!;
        var shop = new Shop { Terms = new Trader(0, platoon.Faction) };

        // Outside a serial tick phase, PhysicalWorld & TradeOffscreen must fail fast.
        Assert.Throws<InvalidOperationException>(() => world1.Physical.EquipStored(cold, item));
        Assert.Throws<InvalidOperationException>(() => world1.Physical.FitStoredProsthetic(cold, item));
        Assert.Throws<InvalidOperationException>(() => trade1.TradeOffscreen(world1, platoon, platoon.Stored.Members[0], platoon, shop, item, 1, true));

        // 1-thread vs 4-thread determinism with opt-in flags & off-screen mutations.
        var (world4, pop4, _, data4, hook4) = BuildWorld(threads: 4);
        using var _4 = world4;
        Assert.True(pop4.EnsureTownOffscreen(world4, 0));

        foreach (var (w, d) in new[] { (world1, data1), (world4, data4) })
        {
            w.SuppressVanillaRestock = true;
            w.SuppressVanillaNpcTrade = true;
            w.SuppressVanillaPopulationMagic = true;
            w.AllowNpcSharedFeeding = true;
            w.AllowPhysicalTrespassBeds = true;
            w.AllowTownBoundaryConstruction = true;
            w.UnloadedTownMachineStride = 5;
            w.TryAddFactionMoney(d.FactionIndex("21-t"), 555);
        }

        world1.RunTicks(20);
        world4.RunTicks(20);
        Assert.Equal(world1.StateHash(), world4.StateHash());
        _ = hook1;
        _ = hook4;
    }

    [Fact]
    public void Mp0_JoinNpcPlatoon_on_saved_platoon_member_does_not_clone_across_save_load()
    {
        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: GearAndTradeRecords());
        var placements = new[]
        {
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        };
        var (world1, pop1, _, data1, _) = BuildWorld(db, placements);
        using var scope1 = world1;
        int faction = data1.FactionIndex("20-t");

        int pA = pop1.SpawnPlatoon(world1, faction, "12-t", 0, new Vector2(1000, 2000), 0, 50, maxMembers: 2);
        int pB = pop1.SpawnPlatoon(world1, faction, "12-t", 0, new Vector2(1010, 2000), 0, 50, maxMembers: 1);
        world1.Platoons.Find(pA)!.ModTags["wc"] = "src";
        world1.Platoons.Find(pB)!.ModTags["wc"] = "dst";

        world1.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world1.Tick });
        world1.RunTicks(170);

        string folder1 = Path.Combine(TempDir("mp0-clone-1"), "slot");
        string folder2 = Path.Combine(TempDir("mp0-clone-2"), "slot");
        try
        {
            SaveCapture.Capture(world1, data1, new SaveClock(1, 8, 0), options: new SaveCaptureOptions { Placements = placements }).Write(folder1);

            var (world2, _, _, data2, hook2) = BuildWorld(db, placements);
            using var scope2 = world2;
            SaveLoader.Load(world2, SaveGame.Load(folder1), data2);
            world2.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world2.Tick });
            world2.RunTicks(170);

            var plA2 = world2.Platoons.All.Single(p => p.ModTags.GetValueOrDefault("wc") == "src");
            var plB2 = world2.Platoons.All.Single(p => p.ModTags.GetValueOrDefault("wc") == "dst");
            var sqA2 = world2.Squads.Find(plA2.SquadId)!;
            var moving = sqA2.Members[0];
            var movingLid = world2.LastingIds.GetOrGive(moving);

            bool joined = false;
            RunSerial(world2, hook2, w => joined = w.Physical.JoinNpcPlatoon(moving, plB2.Id, asLeader: false));
            Assert.True(joined);

            SaveCapture.Capture(world2, data2, new SaveClock(1, 9, 0), options: new SaveCaptureOptions { Placements = placements }).Write(folder2);

            var (world3, pop3, _, data3, _) = BuildWorld(db, placements);
            using var scope3 = world3;
            SaveLoader.Load(world3, SaveGame.Load(folder2), data3);

            int matches = 0;
            foreach (var pl in world3.Platoons.All.Where(p => p.ModTags.GetValueOrDefault("wc") is "src" or "dst"))
            {
                Assert.True(pop3.EnsurePlatoonStored(world3, pl.Id));
                matches += pl.Stored!.Members.Count(m => m.Cold.LastingId == movingLid);
            }

            Assert.Equal(1, matches);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder1)!, recursive: true);
            Directory.Delete(Path.GetDirectoryName(folder2)!, recursive: true);
        }
    }

    [Fact]
    public void Mp1f_SuppressVanillaRestock_preserves_mod_funded_trader_and_reattached_shop_stock()
    {
        var extra = GearAndTradeRecords();
        extra.Single(r => r.StringId == "shop-gap").Bools["regenerates"] = true;
        var db = SyntheticTown.Database(residentSquads: 0, roaming: true, anatomy: true, items: true, extra: extra,
            changeTown: t =>
            {
                t.Bools["residents override"] = true;
                t.References["residents"] = [Ref("shop-gap", 1, 0)];
            });
        var shopHouse = ShopBuilding("shop-house-conserve", SyntheticTown.Centre);
        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal) { ["inst"] = [shopHouse] };
        var (world, pop, _, data, hook) = BuildWorld(db, buildings: buildings);
        using var scope = world;

        // (a) Mod-funded trader platoon with SuppressVanillaRestock keeps exact Money and empty Shop.Stock (no magical fill).
        world.SuppressVanillaRestock = true;
        world.SuppressVanillaPopulationMagic = true;
        int faction = data.FactionIndex("20-t");
        int caravanId = pop.SpawnPlatoon(world, faction, "shop-gap", 0, new Vector2(4000, 4000), 0, 50, money: 5000);
        Assert.True(pop.EnsurePlatoonStored(world, caravanId));
        var caravan = world.Platoons.Find(caravanId)!;
        Assert.NotNull(caravan.Stored?.Shop);
        Assert.Equal(5000, caravan.Money);
        Assert.Empty(caravan.Stored!.Shop!.Stock.Items);

        // (b) Town initial census still stocks once, then dead shopkeeper replacement reattaches Shop without wiping real stock or Money.
        Assert.True(pop.EnsureTownOffscreen(world, 0));
        var shopPlatoon = Assert.Single(world.Platoons.All, p => p.Origin == 0 && p.TemplateId == "shop-gap" && p.Id != caravanId);
        var shopFixture = world.Fixtures.Find("shop-house-conserve/shopbox")!;
        shopFixture.Contents!.Items.Clear();
        var sentinel = data.Items.Create("sword2-t", 1)!;
        Assert.True(shopFixture.Contents.Add(sentinel));
        shopPlatoon.Money = 4321;

        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = world.Tick });
        world.RunTicks(170);
        Assert.Equal(PlatoonState.Loaded, shopPlatoon.State);
        var liveSquad = world.Squads.Find(shopPlatoon.SquadId)!;

        // Kill original shopkeeper -> TradeSystem clears liveSquad.Shop when no living member remains.
        RunSerial(world, hook, w =>
        {
            var oldCold = w.Characters.Cold(liveSquad.Members[0].Slot)!;
            oldCold.DiedTick = w.Tick;
        });
        world.RunTicks(20);
        Assert.Null(liveSquad.Shop);

        // Replacement joins the squad while SuppressVanillaRestock is true -> Shop reattaches without clearing sentinel or resetting Money.
        var replacement = pop.SpawnMemberIntoPlatoon(world, shopPlatoon.Id, "2-t");
        Assert.False(replacement.IsNone);
        world.RunTicks(20);

        Assert.NotNull(liveSquad.Shop);
        Assert.Equal(4321, liveSquad.Money);
        Assert.Single(shopFixture.Contents.Items, i => i.Record == "sword2-t");
    }

    static FcsRecord[] StrideMachineRecords()
    {
        var water = Rec("water-s", FcsRecordType.Item, "Water");
        water.Floats["weight kg"] = 1;
        water.Ints["stackable"] = 100;

        var fuel = Rec("fuel-s", FcsRecordType.Item, "Fuel");
        fuel.Floats["weight kg"] = 1;
        fuel.Ints["stackable"] = 100;

        var crop = Rec("crop-s", FcsRecordType.Item, "Crop");
        crop.Floats["weight kg"] = 1;
        crop.Ints["stackable"] = 100;

        var autoWellFn = Rec("autowell-fn", FcsRecordType.BuildingFunctionality, "Auto Well Fn");
        autoWellFn.Ints["function"] = MachineData.MineFunction;
        autoWellFn.Floats["production mult"] = 0.25f;
        autoWellFn.Ints["max operators"] = 0;
        autoWellFn.References["produces"] = [Ref("water-s", 100)];

        var autoWellBld = Rec("autowell-bld", FcsRecordType.Building, "Auto Well");
        autoWellBld.Floats["output rate"] = 1f;
        autoWellBld.References["functionality"] = [Ref("autowell-fn")];

        var mineFn = Rec("mine-fn", FcsRecordType.BuildingFunctionality, "Mine Fn");
        mineFn.Ints["function"] = MachineData.MineFunction;
        mineFn.Ints["stat used"] = (int)StatsEnumerated.Labouring;
        mineFn.Floats["production mult"] = 0.2f;
        mineFn.Ints["max operators"] = 1;
        mineFn.References["produces"] = [Ref("water-s", 20)];

        var mineBld = Rec("mine-bld", FcsRecordType.Building, "Town Mine");
        mineBld.Floats["output rate"] = 1f;
        mineBld.References["functionality"] = [Ref("mine-fn")];

        var farmData = Rec("farm-s-data", FcsRecordType.FarmData, "Farm Data");
        farmData.Ints["amount"] = 4;
        farmData.Floats["growth time"] = 1f;
        farmData.Floats["harvest time"] = 1f;
        farmData.Floats["death time"] = 10f;
        farmData.Floats["consumption rate"] = 0f;
        farmData.Floats["output per plant"] = 2f;

        var farmFn = Rec("farm-s-fn", FcsRecordType.BuildingFunctionality, "Farm Fn");
        farmFn.Ints["function"] = MachineData.MineFunction;
        farmFn.Ints["stat used"] = (int)StatsEnumerated.Farming;
        farmFn.Ints["max operators"] = 1;
        farmFn.References["produces"] = [Ref("crop-s", 20)];

        var farmBld = Rec("farm-s-bld", FcsRecordType.Building, "Town Farm");
        farmBld.References["functionality"] = [Ref("farm-s-fn")];
        farmBld.References["farm data"] = [Ref("farm-s-data")];

        var genFn = Rec("gen-s-fn", FcsRecordType.BuildingFunctionality, "Gen Fn");
        genFn.Ints["function"] = MachineData.MineFunction;
        genFn.Ints["max operators"] = 0;

        var genBld = Rec("gen-s-bld", FcsRecordType.Building, "Town Generator");
        genBld.Ints["power output"] = 50;
        genBld.References["functionality"] = [Ref("gen-s-fn")];

        var fuelGenFn = Rec("fuelgen-s-fn", FcsRecordType.BuildingFunctionality, "Fuel Gen Fn");
        fuelGenFn.Ints["function"] = MachineData.MineFunction;
        fuelGenFn.Floats["production mult"] = 0.2f;
        fuelGenFn.Ints["max operators"] = 0;
        fuelGenFn.References["consumes"] = [Ref("fuel-s", 20, 100)];

        var fuelGenBld = Rec("fuelgen-s-bld", FcsRecordType.Building, "Town Fuel Generator");
        fuelGenBld.Ints["power output"] = 20;
        fuelGenBld.References["functionality"] = [Ref("fuelgen-s-fn")];

        var batFn = Rec("bat-s-fn", FcsRecordType.BuildingFunctionality, "Bat Fn");
        batFn.Ints["function"] = MachineData.MineFunction;
        batFn.Ints["max operators"] = 0;

        var batBld = Rec("bat-s-bld", FcsRecordType.Building, "Town Battery");
        batBld.Ints["power output"] = 25;
        batBld.Ints["power capacity"] = 500;
        batBld.References["functionality"] = [Ref("bat-s-fn")];

        var houseBld = Rec("house-s-bld", FcsRecordType.Building, "Battery House");

        return [water, fuel, crop, autoWellFn, autoWellBld, mineFn, mineBld, farmData, farmFn, farmBld, genFn, genBld,
            fuelGenFn, fuelGenBld, batFn, batBld, houseBld];
    }

    static (SimWorld World, PopulationSystem Pop, ProductionSystem Prod, Machine Farm, Machine AutoWell,
        Machine Mine, Machine Battery, Machine FuelGen, Machine PlayerWell, string FarWellSite) BuildStrideWorld(int stride, int threads = 1)
    {
        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: StrideMachineRecords());
        var farmB = new TownBuilding("tw-farm", "farm-s-bld", "Town Farm", SyntheticTown.Centre, 0, true, false, []);
        var autoWellB = new TownBuilding("tw-autowell", "autowell-bld", "Auto Well", SyntheticTown.Centre + new Vector3(5, 0, 0), 0, true, false, []);
        var mineB = new TownBuilding("tw-mine", "mine-bld", "Town Mine", SyntheticTown.Centre + new Vector3(10, 0, 0), 0, true, false, []);
        var genB = new TownBuilding("tw-gen", "gen-s-bld", "Town Generator", SyntheticTown.Centre + new Vector3(20, 0, 0), 0, true, false, []);
        var fuelGenB = new TownBuilding("tw-fuelgen", "fuelgen-s-bld", "Town Fuel Generator", SyntheticTown.Centre + new Vector3(25, 0, 0), 0, true, false, []);
        var houseBase = new TownBuilding("tw-house", "house-s-bld", "Battery House", SyntheticTown.Centre + new Vector3(15, 0, 0), 0, true, false, []);
        var batPiece = new TownLayoutBuilding(houseBase.Key + "/bat0", "bat-s-bld", false, SyntheticTown.Centre + new Vector3(15, 0, 0), Quaternion.Identity);
        var house = houseBase with { LayoutBuildings = [batPiece] };
        var farWellB = new TownBuilding("tw2-autowell", "autowell-bld", "Far Auto Well", SyntheticTown.Far, 0, true, false, []);

        var buildings = new Dictionary<string, List<TownBuilding>>(StringComparer.Ordinal)
        {
            ["inst"] = [farmB, autoWellB, mineB, genB, fuelGenB, house],
            ["inst2"] = [farWellB],
        };
        var (world, pop, _, _, _) = BuildWorld(db, threads: threads, buildings: buildings);
        var prod = world.SystemOf<ProductionSystem>()!;
        world.UnloadedTownMachineStride = stride;

        Assert.True(pop.EnsureTownOffscreen(world, 0));
        var townMachines = prod.TownMachinesOf(world, 0);
        var farm = Assert.Single(townMachines, m => m.Site == ProductionSystem.TownWorkId(farmB));
        var autoWell = Assert.Single(townMachines, m => m.Site == ProductionSystem.TownWorkId(autoWellB));
        var mine = Assert.Single(townMachines, m => m.Site == ProductionSystem.TownWorkId(mineB));
        var battery = Assert.Single(townMachines, m => m.Site == ProductionSystem.TownWorkPrefix + batPiece.Id);
        var fuelGen = prod.TownWork(world, fuelGenB.Key)!;
        fuelGen.Inputs[0].Count = 10;
        fuelGen.Inputs[0].Level = 1f;
        fuelGen.Usage = 1f;

        // Place a real player-owned unattended well so active/non-townwork machines coexist with strided townwork ones.
        var playerSite = new BuildSite
        {
            Id = "player-autowell",
            Record = "autowell-bld",
            Position = new Vector3(-90000, 0, -90000),
            Owner = world.Player.Faction,
            Materials = [],
            Complete = true,
        };
        world.Buildings.Add(playerSite);
        var playerWell = prod.Ensure(world, playerSite)!;

        return (world, pop, prod, farm, autoWell, mine, battery, fuelGen, playerWell, ProductionSystem.TownWorkId(farWellB));
    }

    [Fact]
    public void Mp1e_UnloadedTownMachineStride_skips_unloaded_machines_and_conserves_power_and_production()
    {
        var (w1, _, _, farm1, well1, _, bat1, fuel1, pWell1, _) = BuildStrideWorld(stride: 1);
        var (w10, pop10, prod10, farm10, well10, mine10, bat10, fuel10, pWell10, farWellSite) = BuildStrideWorld(stride: 10);
        using var _1 = w1;
        using var _10 = w10;

        farm1.Farm!.Growth = 0.1f;
        farm10.Farm!.Growth = 0.1f;
        for (int i = 0; i < farm1.Farm.Plants.Length; i++)
        {
            farm1.Farm.Plants[i] = 0.1f;
            farm10.Farm.Plants[i] = 0.1f;
        }

        // Tick 0 runs on both worlds so initial power grants & derived states match.
        w1.RunTicks(1);
        w10.RunTicks(1);
        Assert.True(bat10.Charge > 0f);

        // Stamp sentinels onto unloaded townwork machines after tick 0; skipped ticks 1..9 must not touch them.
        farm10.Operators = 7;
        farm10.Efficiency = -1f;
        mine10.Status = 1;
        float growth0 = farm10.Farm.Growth;
        float wellOut0 = well10.Output!.Count + well10.Output.Progress;
        float batCharge0 = bat10.Charge;
        float fuelLeft0 = fuel10.Inputs[0].Count + fuel10.Inputs[0].Level;
        float playerOut0 = pWell10.Output!.Count + pWell10.Output.Progress;

        w10.RunTicks(9);   // ticks 1..9: all skipped for unloaded townwork machines
        Assert.Equal(7, farm10.Operators);
        Assert.Equal(-1f, farm10.Efficiency);
        Assert.Equal(1, mine10.Status);
        Assert.Equal(growth0, farm10.Farm.Growth);
        Assert.Equal(wellOut0, well10.Output.Count + well10.Output.Progress);
        Assert.Equal(batCharge0, bat10.Charge);
        Assert.Equal(fuelLeft0, fuel10.Inputs[0].Count + fuel10.Inputs[0].Level);
        Assert.True(pWell10.Output.Count + pWell10.Output.Progress > playerOut0);   // player machine still ticks every skipped tick

        // Advance to tick 31 (tick 0 + three full stride-10 cycles) on both worlds and verify conservation.
        w1.RunTicks(30);
        w10.RunTicks(21);
        Assert.Equal(0, farm10.Operators);
        Assert.NotEqual(-1f, farm10.Efficiency);
        Assert.Equal(2, mine10.Status);
        Assert.True(fuel10.Inputs[0].Count + fuel10.Inputs[0].Level < fuelLeft0);
        Assert.InRange(MathF.Abs(farm1.Farm.Growth - farm10.Farm.Growth), 0f, 1e-4f);
        Assert.InRange(MathF.Abs((well1.Output!.Count + well1.Output.Progress) - (well10.Output.Count + well10.Output.Progress)), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(bat1.Charge - bat10.Charge), 0f, 1e-3f);
        Assert.InRange(MathF.Abs((fuel1.Inputs[0].Count + fuel1.Inputs[0].Level) - (fuel10.Inputs[0].Count + fuel10.Inputs[0].Level)), 0f, 1e-4f);
        Assert.Equal(pWell1.Output!.Count + pWell1.Output.Progress, pWell10.Output.Count + pWell10.Output.Progress);

        // TownMachines short-circuit must still materialize machines for a newly registered zero-fixture town.
        Assert.True(pop10.EnsureTownOffscreen(w10, 1));
        w10.RunTicks(1);
        Assert.NotNull(w10.Machines.Find(farWellSite));

        // Teleporting focus to site 0 mid-stride immediately brings its townwork machines out of the strided partition.
        w10.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = w10.Tick });
        w10.RunTicks(2);   // tick 32..33 (not a multiple of 10)
        float wellBeforeActiveTick = well10.Output.Count + well10.Output.Progress;
        w10.RunTicks(1);   // tick 34 (still mid-stride)
        Assert.True(well10.Output.Count + well10.Output.Progress > wellBeforeActiveTick);
        _ = prod10;

        // 1-thread vs 4-thread determinism at both stride=1 and stride=10.
        var (det1, _, _, _, _, _, _, _, _, _) = BuildStrideWorld(stride: 10, threads: 1);
        var (det4, _, _, _, _, _, _, _, _, _) = BuildStrideWorld(stride: 10, threads: 4);
        using var scopeDet1 = det1;
        using var scopeDet4 = det4;
        det1.RunTicks(31);
        det4.RunTicks(31);
        Assert.Equal(det1.StateHash(), det4.StateHash());

        var (det1s1, _, _, _, _, _, _, _, _, _) = BuildStrideWorld(stride: 1, threads: 1);
        var (det4s1, _, _, _, _, _, _, _, _, _) = BuildStrideWorld(stride: 1, threads: 4);
        using var scopeDet1s1 = det1s1;
        using var scopeDet4s1 = det4s1;
        det1s1.RunTicks(31);
        det4s1.RunTicks(31);
        Assert.Equal(det1s1.StateHash(), det4s1.StateHash());
    }

    /// <summary>
    /// Appearance source capturing deferred race-override rolls and <see cref="CharacterAssembly.RefreshLook"/> kit syncs.
    /// </summary>
    sealed class CapturingAppearances(GameDatabase db) : IAppearanceSource
    {
        public int RollCalls { get; private set; }
        public int SyncCalls { get; private set; }
        public string? LastRaceOverride { get; private set; }
        public Loadout? SyncedLoadout { get; private set; }

        public CharacterAppearance? Create(string recordId, string? factionId, int seed) =>
            Create(recordId, factionId, seed, null, (SpawnOptions?)null);

        public CharacterAppearance? Create(string recordId, string? factionId, int seed, string? templateId, SpawnOptions? options)
        {
            if (db.Find(recordId) is not { Type: FcsRecordType.Character }) return null;

            RollCalls++;
            string raceId = options?.RaceOverrides is { Count: > 0 } ro ? ro[0].RaceId : "1-t";
            if (recordId == "npc-fac-race") LastRaceOverride = options?.RaceOverrides is { Count: > 0 } r ? r[0].RaceId : null;
            var race = db.Find(raceId)!;
            var body = new FcsRecord { RecordType = FcsRecordType.CharacterAppearance, Name = "rolled", StringId = "rolled" };
            body.References["race"] = [Ref(raceId)];
            body.Bools["sex female"] = options?.Female ?? false;
            var loadout = new Loadout
            {
                Seed = seed,
                Race = race,
                Female = options?.Female ?? false,
                Appearance = new AppearanceFile { Record = body },
                Generated = true,
            };
            return CharacterAppearance.Build(db, "", recordId, new CharacterOptions { Loadout = loadout });
        }

        public CharacterAppearance? Create(string recordId, Loadout loadout, bool? shaved)
        {
            SyncCalls++;
            SyncedLoadout = loadout;
            return CharacterAppearance.Build(db, "", recordId, new CharacterOptions { Loadout = loadout, Shaved = shaved });
        }
    }

    static FcsRecord[] FactionRaceGearRecords()
    {
        var facRace = Rec("race-fac", FcsRecordType.Race, "Faction Race");
        facRace.Ints["speed min skill"] = 70;
        facRace.Ints["speed max skill"] = 120;
        facRace.Floats["walk speed"] = 18;
        facRace.References["combat anatomy"] = [Ref("60-t", 140, 100), Ref("61-t", 80, 100), Ref("62-t", 80, 100)];

        var facFaction = Rec("25-fac", FcsRecordType.Faction, "Faction With Races");
        facFaction.Ints["default relation"] = 0;
        facFaction.References["races"] = [Ref("race-fac", 100)];

        var armourMat = Rec("mat-arm", FcsRecordType.MaterialSpecsClothing, "Plate Mat");
        var armour = Rec("armour-s", FcsRecordType.Armour, "Faction Plate");
        armour.Ints["slot"] = (int)AttachSlot.Body;
        armour.Ints["inventory footprint width"] = 3;
        armour.Ints["inventory footprint height"] = 4;
        armour.Floats["weight kg"] = 5;
        armour.References["material"] = [Ref("mat-arm", 0, 100)];

        var wModel = Rec("model-meitou", FcsRecordType.MaterialSpecsWeapon, "Meitou");
        var wMaker = Rec("maker-cross", FcsRecordType.WeaponManufacturer, "Cross");
        wMaker.References["weapon models"] = [Ref("model-meitou", 95, 100)];

        var prosthMat = Rec("mat-leg", FcsRecordType.MaterialSpecsClothing, "Skeleton Leg Mat");
        var prosthLeg = Rec("leg-prosth", FcsRecordType.LimbReplacement, "Scout Leg Prosth");
        prosthLeg.Ints["slot"] = 52;
        prosthLeg.Ints["HP"] = 140;
        prosthLeg.Ints["HP 1"] = 140;
        prosthLeg.Ints["inventory footprint width"] = 1;
        prosthLeg.Ints["inventory footprint height"] = 3;
        prosthLeg.References["material"] = [Ref("mat-leg", 100)];

        // CHARACTER deliberately has NO `race` reference — must resolve from FACTION.races when rollLook == false.
        var npc = Rec("npc-fac-race", FcsRecordType.Character, "Faction Guard");
        npc.Ints["armour grade"] = 2;
        npc.Ints["armour upgrade chance"] = 0;
        npc.References["clothing"] = [Ref("armour-s", 1, 100)];
        npc.References["backpack"] = [Ref("pack-t", 1, 100)];
        npc.References["weapons"] = [Ref("sword-t", 1, 0, 100)];
        npc.References["weapon level"] = [Ref("maker-cross", 100)];
        npc.References["robot limbs"] = [Ref("leg-prosth", 80, 100)];

        var squad = Rec("sq-fac-race", FcsRecordType.SquadTemplate, "Faction Guard Squad");
        squad.References["leader"] = [Ref("npc-fac-race", 1)];
        squad.References["faction"] = [Ref("25-fac")];

        return [.. GearAndTradeRecords(), facRace, facFaction, armourMat, armour, wModel, wMaker, prosthMat, prosthLeg, npc, squad];
    }

    [Fact]
    public void Mp1a_Offscreen_faction_race_and_starting_gear_survive_deferred_appearance_without_regeneration()
    {
        var db = SyntheticTown.Database(residentSquads: 1, roaming: true, anatomy: true, items: true, extra: FactionRaceGearRecords());
        var appearances = new CapturingAppearances(db);
        var placements = new[]
        {
            new TownPlacement("inst", "30-t", SyntheticTown.Centre, null),
            new TownPlacement("inst2", "31-t", SyntheticTown.Far, null),
        };
        var (world, pop, _, data, _) = BuildWorld(db, placements, appearances);
        using var scope = world;

        int faction = data.FactionIndex("25-fac");
        int pId = pop.SpawnPlatoon(world, faction, "sq-fac-race", 0, new Vector2(1000, 2000), 0, 50, maxMembers: 1);
        Assert.True(pId >= 0);

        Assert.True(pop.EnsurePlatoonStored(world, pId, rollLook: false));
        Assert.Equal(0, appearances.RollCalls);
        Assert.Equal(0, world.Characters.Count);

        var p = world.Platoons.Find(pId)!;
        var cold = Assert.Single(p.Stored!.Members).Cold;
        Assert.Null(cold.Appearance);
        Assert.NotNull(cold.Race);
        Assert.Equal("race-fac", cold.Race!.StringId);
        Assert.NotNull(cold.Stats);
        Assert.NotNull(cold.Medical);
        Assert.NotNull(cold.Inventory);
        Assert.NotNull(cold.Fighter);

        // Verify real rolled starting gear (armour, backpack, Meitou-grade weapon, fitted prosthetic limb).
        Assert.Contains(cold.Inventory!.Items, i => i.Record == "armour-s" && i.Section == "armour");
        Assert.Contains(cold.Inventory.Items, i => i.Record == "pack-t" && i.Section == "backpack_attach");
        Assert.Contains(cold.Inventory.Items, i => i.Record == "sword-t" && i.Section == "hip"
            && i.CompanyId == "maker-cross" && i.MaterialId == "model-meitou" && i.Level == 95);
        Assert.Contains(cold.Inventory.Items, i => i.Record == "leg-prosth" && i.Section == "left_leg_replace");
        Assert.Equal(LimbState.Replaced, cold.Medical!.LimbPart(2)!.Limb);
        Assert.NotNull(cold.Fighter!.HipWeapon);

        // Save before teleport must persist the resolved faction race even while Appearance is still null.
        var lid = world.LastingIds.GetOrGive(cold);
        string folder = Path.Combine(TempDir("mp1a-facrace"), "slot");
        try
        {
            p.ModTags["wc"] = "wc_p:fac_guard";
            SaveCapture.Capture(world, data, new SaveClock(1, 8, 0), options: new SaveCaptureOptions { Placements = placements }).Write(folder);
            var (world2, pop2, _, data2, _) = BuildWorld(db, placements, new CapturingAppearances(db));
            using var scope2 = world2;
            SaveLoader.Load(world2, SaveGame.Load(folder), data2);
            var restored = world2.Platoons.All.Single(x => x.ModTags.GetValueOrDefault("wc") == "wc_p:fac_guard");
            Assert.True(pop2.EnsurePlatoonStored(world2, restored.Id, rollLook: false));
            Assert.Equal("race-fac", restored.Stored!.Members[0].Cold.Race!.StringId);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }

        // Snapshot exact item instances before teleport; SpawnKeptMember must roll deferred look locked to cold.Race with zero item regeneration.
        var itemsBefore = cold.Inventory.Items.ToList();

        world.Commands.Enqueue(new FocusCommand(new Vector3(p.Position.X, 300, p.Position.Y)) { Tick = world.Tick });
        world.RunTicks(170);

        Assert.Equal(PlatoonState.Loaded, p.State);
        var liveId = world.LastingIds.Find(lid);
        Assert.False(liveId.IsNone);
        var liveCold = world.Characters.Cold(liveId.Slot)!;

        Assert.NotNull(liveCold.Appearance);
        Assert.Equal("race-fac", liveCold.Race!.StringId);
        Assert.Equal("race-fac", liveCold.Appearance!.Race.StringId);
        Assert.Equal("race-fac", appearances.LastRaceOverride);
        Assert.NotNull(appearances.SyncedLoadout);
        Assert.Contains(appearances.SyncedLoadout!.Clothing, c => c.Record.StringId == "armour-s");
        Assert.Equal("pack-t", appearances.SyncedLoadout.Backpack?.Record.StringId);
        Assert.Contains(appearances.SyncedLoadout.Weapons, w => w.Weapon.StringId == "sword-t" && w.Model?.StringId == "model-meitou");
        Assert.Equal("leg-prosth", appearances.SyncedLoadout.Limbs[2]?.Prosthetic?.StringId);

        // Zero-projection invariant: exact same item count and object references in inventory after materialization.
        Assert.Equal(itemsBefore.Count, liveCold.Inventory!.Items.Count);
        for (int i = 0; i < itemsBefore.Count; i++)
            Assert.Same(itemsBefore[i], liveCold.Inventory.Items[i]);
    }
}
