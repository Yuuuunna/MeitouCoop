using Meitou.Simulation.Player;
using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Networking;
using Meitou.Simulation;
using Meitou.Simulation.Population;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Production;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

public class ContainerAuthorityTests
{
    /// <summary>
    /// Takes a remote cursor command through the queue with the current holder and next serial.
    /// </summary>
    static void Drag(Scene s, HeldCommand command)
    {
        long held = s.A.State.HeldSerial;
        var actor = command is LiftItem lift ? lift.Actor : s.A.State.Held!.Actor;
        s.Send(s.A, command with { HolderActor = actor, Serial = held + 1, ExpectedHeldSerial = held });
        s.Apply();
    }

    /// <summary>
    /// The item token as published by a site grid.
    /// </summary>
    static InventoryItemToken DragToken(Inventory grid, ItemInstance item) =>
        new(grid.Items.IndexOf(item), item.Record, item.Section, item.X, item.Y, item.Quantity, item.Quality);

    /// <summary>
    /// An immediate drop may use the same revision as the lift. A swap and cancellation retain the same physical grid.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContainerDragUsesTheLiveGridAndTheRevisionImmediatelyBeforeTheLift(bool onGround)
    {
        using var s = new Scene();
        var grid = onGround ? new Inventory(4, 4) : s.Box.Contents!;
        string site = onGround ? GroundBags.Key(s.World.GroundItems.Place(new() { Record = "bag", Contents = grid },
            SyntheticTown.Centre, 0, null, -1)) : s.Box.Id;
        string section = onGround ? "backpack_content" : "main";
        var window = ItemOwner.AtSite(site);
        var item = new ItemInstance { Record = "ore", Section = section };
        grid.Items.Add(item);
        s.Send(s.A, new OpenContainerOrder([s.First], site) { Tick = 0 });
        s.Apply();

        ulong session = s.A.State.ContainerSessionId;
        Assert.Equal(site, s.World.PublishContainer(s.A.Id)?.Site);
        ulong before = s.World.InventoryRevision(grid);
        Drag(s, new LiftItem(s.First, window, DragToken(grid, item), 1) { Tick = 0, InventoryRevision = before, ContainerSessionId = session });
        Assert.Same(item, s.A.State.Held?.Item);
        Drag(s, new PlaceHeld(window, section, 2, 2) { Tick = 0, DestinationRevision = before, ContainerSessionId = session });
        Assert.Null(s.A.State.Held);
        Assert.Same(item, Assert.Single(grid.Items));
        Assert.Equal((section, 2, 2), (item.Section, item.X, item.Y));

        var own = s.Bag(s.First);
        var replacement = new ItemInstance { Record = "replacement" };
        own.Items.Add(replacement);
        Drag(s, new LiftItem(s.First, ItemOwner.Of(s.First), DragToken(own, replacement), 1) { Tick = 0, InventoryRevision = s.World.InventoryRevision(own) });
        Drag(s, new PlaceHeld(window, section, 2, 2) { Tick = 0, DestinationRevision = s.World.InventoryRevision(grid), ContainerSessionId = session });
        Assert.Same(replacement, Assert.Single(grid.Items));
        Assert.Same(item, s.A.State.Held?.Item);
        Drag(s, new ReturnHeld { Tick = 0, ContainerSessionId = session });
        Assert.Null(s.A.State.Held);
        Assert.Contains(item, grid.Items);
        Assert.Empty(own.Items);
    }

    /// <summary>
    /// An expired bag opening cannot finish a withdrawal. Rollback restores only the original grid while the bag remains on the ground.
    /// </summary>
    [Theory]
    [InlineData("reopen")]
    [InlineData("move")]
    [InlineData("remove")]
    public void GroundBagDragCannotUseAnExpiredOpeningOrAReplacedBag(string change)
    {
        using var s = new Scene();
        var grid = new Inventory(4, 4);
        var item = new ItemInstance { Record = "ore", Section = "backpack_content" };
        grid.Items.Add(item);
        var bag = new ItemInstance { Record = "bag", Contents = grid };
        int id = s.World.GroundItems.Place(bag, SyntheticTown.Centre, 0, null, -1);
        string site = GroundBags.Key(id);
        s.Send(s.A, new OpenContainerOrder([s.First], site) { Tick = 0 });
        s.Apply();
        ulong session = s.A.State.ContainerSessionId;
        Drag(s, new LiftItem(s.First, ItemOwner.AtSite(site), DragToken(grid, item), 1)
        { Tick = 0, InventoryRevision = s.World.InventoryRevision(grid), ContainerSessionId = session });
        Assert.Same(item, s.A.State.Held?.Item);

        if (change == "reopen")
        {
            s.Send(s.A, new CloseContainer { Tick = 0, SessionId = session });
            s.Apply();
            s.Send(s.A, new OpenContainerOrder([s.First], site) { Tick = 0 });
            s.Apply();
            Assert.NotEqual(session, s.A.State.ContainerSessionId);
        }
        else if (change == "move")
            Assert.True(s.World.GroundItems.Move(id, SyntheticTown.Centre + new Vector3(200, 0, 0), Quaternion.Identity));
        else
        {
            Assert.NotNull(s.World.GroundItems.Take(id));
            s.World.GroundItems.Place(bag, SyntheticTown.Centre, 0, null, -1);
        }

        var own = s.Bag(s.First);
        Drag(s, new PlaceHeld(ItemOwner.Of(s.First), "main", 1, 1) { Tick = 0, DestinationRevision = s.World.InventoryRevision(own) });
        Assert.Empty(own.Items);
        Assert.Null(s.A.State.Held);
        if (change == "remove")
        {
            Assert.Empty(grid.Items);
            Assert.Contains(s.World.GroundItems.All, loose => ReferenceEquals(loose.Item, item));
        }
        else Assert.Same(item, Assert.Single(grid.Items));
    }

    /// <summary>
    /// A same-machine drag can cross slots using the displayed revision, unless another slot changed after the lift.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MachineDragAcrossSlotsOnlyAcceptsTheRevisionChangedByItsOwnLift(bool changed)
    {
        using var s = new Scene();
        var storage = s.AddStorage(s.A.State.Faction);
        var input = new InputSlot(new RecipeInput("ore", 10, 1));
        var output = new OutputSlot(new RecipeOutput("ore", 10)) { Count = 3 };
        var machine = new Machine { Site = storage.Site, Data = storage.Data, Position = storage.Position, Inputs = [input], Output = output };
        s.World.Machines.Replace(machine);
        var window = ItemOwner.AtSite(machine.Site);
        ulong site = s.World.BuildingRevision(s.Production.SaveWorkSite(s.World, machine.Site)!);
        ulong before = s.World.MachineRevision(machine);
        Drag(s, new LiftItem(s.First, window, new(0, "ore", "out", 0, 0, 3, 0), 1) { Tick = 0, InventoryRevision = before, SiteRevision = site });
        Assert.Equal(2, output.Count);
        Assert.NotNull(s.A.State.Held);
        if (changed) input.AddStray("another", 1);

        Drag(s, new PlaceHeld(window, "in1", 0, 0) { Tick = 0, DestinationRevision = before, SiteRevision = site });
        Assert.Equal(changed ? 0 : 1, input.Count);
        if (changed)
        {
            Assert.NotNull(s.A.State.Held);
            Drag(s, new ReturnHeld() { Tick = 0 });
        }
        Assert.Null(s.A.State.Held);
        Assert.Equal(changed ? 3 : 2, output.Count);
    }

    sealed class Scene : IDisposable
    {
        public PopulationData Data { get; }
        public SimWorld World { get; }
        public ProductionSystem Production { get; }
        public WorldPlayer A { get; }
        public WorldPlayer B { get; }
        public CharacterId First { get; }
        public CharacterId Second { get; }
        public Fixture Box => World.Fixtures.Find("box")!;
        public Fixture OtherBox => World.Fixtures.Find("other-box")!;
        public Inventory Bag(CharacterId id) => World.Characters.Cold(id.Slot)!.Inventory!;
        public Scene()
        {
            var chest = SyntheticTown.Rec("chest", FcsRecordType.Building, "Chest");
            chest.Bools["has lock"] = true; chest.Bools["has inventory"] = true;
            var house = SyntheticTown.Rec("house", FcsRecordType.Building, "House");
            var function = SyntheticTown.Rec("store-fn", FcsRecordType.BuildingFunctionality, "Storage");
            function.Ints["function"] = TownBuildings.GeneralStorageFunction;
            var store = SyntheticTown.Rec("store", FcsRecordType.Building, "Storage");
            store.Bools["has inventory"] = true;
            store.References["functionality"] = [SyntheticTown.Ref("store-fn")];
            var resource = SyntheticTown.Rec("resource-fn", FcsRecordType.BuildingFunctionality, "Resource Storage");
            resource.Ints["function"] = MachineData.ResourceStorageFunction;
            var resourceStore = SyntheticTown.Rec("resource-store", FcsRecordType.Building, "Ore Storage");
            resourceStore.Bools["has inventory"] = true;
            resourceStore.References["functionality"] = [SyntheticTown.Ref("resource-fn")];
            var ore = SyntheticTown.Rec("ore", FcsRecordType.Item, "Ore"); ore.Ints["stackable"] = 10;
            var db = SyntheticTown.Database(extra: [chest, house, store, function, resourceStore, resource, ore]);
            var at = SyntheticTown.Centre;
            var building = new TownBuilding("home", "house", "House", at, 0, true, false, [])
            {
                Zone = WorldLayout.ZoneOf(at.X, at.Z), CanHouse = true, Furnished = true,
                Fixtures = [new TownFixture("box", "chest", false, at, 0) { Function = TownBuildings.GeneralStorageFunction, StorageWidth = 4, StorageHeight = 4 },
                    new TownFixture("other-box", "chest", false, at + new Vector3(5, 0, 0), 0) { Function = TownBuildings.GeneralStorageFunction, StorageWidth = 4, StorageHeight = 4 }],
            };
            Data = PopulationData.Create(db, [new TownPlacement("inst", "30-t", at, null)],
                buildings: new Dictionary<string, List<TownBuilding>> { ["inst"] = [building] });
            int remote = Data.RegisterFaction("remote", "Remote", Data.PlayerFaction);
            Production = new ProductionSystem(db, Data.Bodies.Constants, Data.BodyOptions, Data.Items, null);
            World = new SimWorld(new WorldSettings { PublishSnapshots = false }, new OpenGroundWalkability((_, _) => at.Y), [new PlayerSystem(Data), Production]);
            World.Fixtures.RegisterSite(World, Data, 0);
            Box.Owner = OtherBox.Owner = -1;
            A = World.Players.Register(new PlayerId(2)); B = World.Players.Register(new PlayerId(3));
            World.Players.SetMembership(A.Id, Data.PlayerFaction, FactionPermission.All);
            World.Players.SetMembership(B.Id, remote, FactionPermission.All);
            First = Spawn(A); Second = Spawn(B);
        }
        public CharacterId Spawn(WorldPlayer player, Vector3? at = null)
        {
            var id = World.Characters.Spawn(new CharacterHot { Position = at ?? SyntheticTown.Centre },
                new CharacterCold { Faction = player.State.Faction, IsPlayer = true, Inventory = new Inventory(), Medical = Bodies.BodyFixtures.Healthy() }, 0);
            World.Players.AssignInitial(player.Id, id); return id;
        }
        public void Send(WorldPlayer player, SimCommand command) => World.Commands.Enqueue(player.Id, command with { Tick = World.Tick });
        public void Apply() => World.ApplyPausedInterfaceCommands();
        public void Open(WorldPlayer player, CharacterId actor, Fixture? fixture = null)
        { Send(player, new OpenContainerOrder([actor], (fixture ?? Box).Id) { Tick = World.Tick }); Apply(); }
        public TakeFromMachine Take(WorldPlayer player, CharacterId actor, Fixture? fixture = null) =>
            new(actor, (fixture ?? Box).Id, -1) { Tick = World.Tick, InventoryRevision = World.InventoryRevision(Bag(actor)),
                StorageRevision = World.InventoryRevision((fixture ?? Box).Contents!), ContainerSessionId = player.State.ContainerSessionId };
        public Machine AddStorage(int faction, string record = "store")
        {
            var site = new BuildSite { Id = World.Buildings.NewId(WorldLayout.ZoneOf(SyntheticTown.Centre.X, SyntheticTown.Centre.Z)),
                Record = record, Owner = faction, Position = SyntheticTown.Centre, Complete = true, Materials = [] };
            World.Buildings.Add(site); return Production.Ensure(World, site)!;
        }
        /// <summary>
        /// Opens a recipient connection for command binding and capture.
        /// </summary>
        public AuthorityConnection Connect(WorldPlayer player)
        {
            var connection = World.Authority.Open(player.Id);
            Assert.True(World.Authority.BeginSynchronization(connection));
            Assert.True(World.Authority.Activate(connection));
            return connection;
        }
        /// <summary>
        /// Captures the same recipient view that the host sends.
        /// </summary>
        public PlayerWorldView View(AuthorityConnection connection) => World.Authority.CaptureView(connection, new(), new(100))!;
        public void Dispose() => World.Dispose();
    }

    /// <summary>
    /// Changing the inventory window keeps the original opener's grant and checks the new recipient's range.
    /// </summary>
    [Fact]
    public void ContainerOpenerAndPackAnimalHaveIndependentReachAndControl()
    {
        using var s = new Scene();
        var animal = s.Spawn(s.A);
        var bag = SyntheticTown.PackAnimal(s.World.Characters.Cold(animal.Slot)!);
        var grid = s.Box.Contents!;
        grid.Items.Add(new ItemInstance { Record = "ore" });
        s.Open(s.A, s.First);
        var far = SyntheticTown.Centre + new Vector3(100, 0, 0);
        s.World.Characters.Place(animal.Slot, far, 0);
        s.Send(s.A, s.Take(s.A, animal));
        s.Apply();
        Assert.Single(grid.Items);
        s.World.Characters.Place(animal.Slot, SyntheticTown.Centre, 0);
        s.Send(s.A, s.Take(s.A, s.Second));
        s.Apply();
        Assert.Single(grid.Items);

        s.Send(s.A, s.Take(s.A, animal));
        s.Apply();
        Assert.Empty(grid.Items);
        Assert.Equal("ore", Assert.Single(bag.Items).Record);
        Assert.Equal(s.First, s.A.State.ContainerOpener);

        grid.Items.Add(new ItemInstance { Record = "ore" });
        s.World.Characters.Place(s.First.Slot, far, 0);
        s.Send(s.A, s.Take(s.A, animal));
        s.Apply();
        Assert.Single(grid.Items);
        s.Open(s.A, animal);
        Assert.Equal(animal, s.A.State.ContainerOpener);
    }

    /// <summary>
    /// A character switched in after opening cannot carry the cursor out of reach or pass it to a distant inventory.
    /// </summary>
    [Fact]
    public void ChestDragRechecksBothInventoriesAtPlacement()
    {
        using var s = new Scene();
        var animal = s.Spawn(s.A);
        var bag = SyntheticTown.PackAnimal(s.World.Characters.Cold(animal.Slot)!);
        var grid = s.Box.Contents!;
        var item = new ItemInstance { Record = "ore" };
        grid.Items.Add(item);
        s.Open(s.A, s.First);
        var far = SyntheticTown.Centre + new Vector3(100, 0, 0);
        s.World.Characters.Place(animal.Slot, far, 0);
        Lift(s.First);
        Place();
        Assert.Empty(bag.Items);
        Assert.Same(item, s.A.State.Held?.Item);
        Drag(s, new ReturnHeld { Tick = 0 });
        Assert.Same(item, Assert.Single(grid.Items));

        s.World.Characters.Place(animal.Slot, SyntheticTown.Centre, 0);
        Lift(animal);
        s.World.Characters.Place(animal.Slot, far, 0);
        Place();
        Assert.Same(item, Assert.Single(grid.Items));
        Assert.Null(s.A.State.Held);

        s.World.Characters.Place(animal.Slot, SyntheticTown.Centre, 0);
        Lift(animal);
        Place();
        Assert.Same(item, Assert.Single(bag.Items));
        Assert.Empty(grid.Items);

        void Lift(CharacterId actor)
        {
            Drag(s, new LiftItem(actor, ItemOwner.AtSite(s.Box.Id), DragToken(grid, item), 1)
            {
                Tick = 0, InventoryRevision = s.World.InventoryRevision(grid), ContainerSessionId = s.A.State.ContainerSessionId
            });
            Assert.Same(item, s.A.State.Held?.Item);
        }

        void Place() => Drag(s, new PlaceHeld(ItemOwner.Of(animal), "backpack_content", 0, 0)
        {
            Tick = 0, ControlledCharacters = [animal], DestinationRevision = s.World.InventoryRevision(s.Bag(animal))
        });
    }

    /// <summary>
    /// The first publication of a fixture or ground bag supplies the authorized grid and revisions without a window hint.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstContainerPublicationIncludesOnlyTheCurrentOpenersGrid(bool ground)
    {
        using var s = new Scene();
        var a = s.Connect(s.A);
        var b = s.Connect(s.B);
        var grid = ground ? new Inventory() : s.Box.Contents!;
        grid.Items.Add(new ItemInstance { Record = "ore", Section = ground ? "backpack_content" : "main" });
        int owner = s.A.State.Faction;
        s.Box.Owner = owner;
        var bag = new ItemInstance { Record = "pack", Type = FcsRecordType.Container, Contents = grid };
        string site = ground ? GroundBags.Key(s.World.GroundItems.Place(bag, SyntheticTown.Centre, 0, null, owner)) : s.Box.Id;
        s.Send(s.B, new ShowMachinesCommand([site]) { Tick = s.World.Tick });
        s.Apply();
        Assert.Null(s.View(a).Snapshot.OpenContainer);

        var bound = ClientCommandBinding.Bind(s.View(a), new OpenContainerOrder([s.First], site) { Tick = s.World.Tick }, [s.First], owner);
        var grants = bound.Expected.Roles.Select(r => new CharacterControl(a.Player, r.Entity, r.Faction, r.Revision)).ToArray();
        var context = new AuthorityContext(grants, bound.Expected.Faction, bound.Expected.MembershipRevision);
        var pending = s.World.Authority.Submit(a, 1, bound.Command, context);
        s.Apply();
        Assert.Equal(AuthorityStatus.Evaluated, (await pending).Status);

        var opened = s.View(a).Snapshot;
        var container = Assert.Single(opened.Machines, m => m.Site == site);
        Assert.Equal(site, opened.OpenContainer);
        Assert.Equal(s.First, opened.ContainerOpener);
        Assert.Equal(owner, container.AuthorityFaction);
        Assert.True(container.IsContainer);
        Assert.NotEqual(0UL, container.ContainerSessionId);
        Assert.Equal(s.World.InventoryRevision(grid), container.StorageRevision);
        Assert.Equal("ore", Assert.Single(container.Storage!.Items).Record);
        Assert.Empty(s.A.State.ShownMachines);
        Assert.DoesNotContain(s.View(b).Snapshot.Machines, m => m.Site == site);

        s.World.Characters.Place(s.First.Slot, SyntheticTown.Centre + new Vector3(500, 0, 0), 0);
        Assert.Null(s.View(a).Snapshot.OpenContainer);
        Assert.DoesNotContain(s.View(a).Snapshot.Machines, m => m.Site == site);
    }

    /// <summary>
    /// An ordered machine shows its current grid immediately and ties closure to that one opening.
    /// </summary>
    [Fact]
    public void OrderedMachinePublishesOnArrivalAndExpiresWithItsOpener()
    {
        using var s = new Scene();
        var a = s.Connect(s.A);
        var b = s.Connect(s.B);
        var machine = s.AddStorage(s.A.State.Faction);
        machine.Storage!.Items.Add(new ItemInstance { Record = "ore" });
        Assert.Null(Stock(a).Storage);
        Assert.Null(Stock(b).Storage);

        Open();
        var first = Stock(a);
        Assert.False(first.IsContainer);
        Assert.Equal(s.First, first.ContainerOpener);
        Assert.NotEqual(0UL, first.ContainerSessionId);
        Assert.Equal(s.World.MachineRevision(machine), first.StorageRevision);
        Assert.Equal("ore", Assert.Single(first.Storage!.Items).Record);
        Assert.Null(Stock(b).Storage);
        Assert.Empty(s.A.State.ShownMachines);

        Open();
        ulong second = Stock(a).ContainerSessionId;
        Assert.NotEqual(first.ContainerSessionId, second);
        s.Send(s.A, new CloseContainer { Tick = s.World.Tick, SessionId = first.ContainerSessionId });
        s.Apply();
        Assert.Equal(second, Stock(a).ContainerSessionId);

        s.Send(s.A, new CloseContainer { Tick = s.World.Tick, SessionId = second });
        s.Apply();
        Assert.Null(s.View(a).Snapshot.OpenContainer);
        Assert.Null(Stock(a).Storage);

        Open();
        s.World.Characters.Place(s.First.Slot, SyntheticTown.Centre + new Vector3(500, 0, 0), 0);
        Assert.Null(s.View(a).Snapshot.OpenContainer);
        Assert.Null(Stock(a).Storage);
        s.World.Characters.Place(s.First.Slot, SyntheticTown.Centre, 0);
        Open();
        s.World.Players.SetMembership(s.A.Id, s.A.State.Faction, FactionPermission.ReadFunds);
        Assert.Null(s.View(a).Snapshot.OpenContainer);
        Assert.All(s.View(a).Snapshot.Machines, m => Assert.Null(m.Storage));

        MachineSnapshot Stock(AuthorityConnection connection) => Assert.Single(s.View(connection).Snapshot.Machines, m => m.Site == machine.Site);
        void Open()
        {
            s.Send(s.A, new OpenContainerOrder([s.First], machine.Site) { Tick = s.World.Tick });
            s.Apply();
            Assert.Equal(machine.Site, s.View(a).Snapshot.OpenContainer);
        }
    }

    /// <summary>
    /// Party storage can be opened immediately. The live window closes when the player leaves.
    /// </summary>
    [Fact]
    public void PartyStorageOpensNormallyAndClosesOnDeparture()
    {
        using var s = new Scene();
        var a = s.Connect(s.A);
        var b = s.Connect(s.B);
        var machine = s.AddStorage(s.B.State.Faction);
        var site = s.World.Buildings.Find(machine.Site)!;
        machine.Storage!.Items.Add(new ItemInstance { Record = "ore" });
        s.Send(s.B, new PartyCommand(PartyAction.Invite, s.A.Id) { Tick = s.World.Tick });
        s.Apply();
        s.Send(s.A, new PartyCommand(PartyAction.Accept, s.B.Id) { Tick = s.World.Tick });
        s.Apply();
        s.Send(s.A, new OpenContainerOrder([s.First], site.Id) { Tick = s.World.Tick });
        s.Apply();
        var view = s.View(a).Snapshot;
        Assert.Equal(site.Id, view.OpenContainer);
        var storage = Assert.Single(view.Machines, m => m.Site == site.Id);
        Assert.Equal("ore", Assert.Single(storage.Storage!.Items).Record);
        s.Send(s.A, new PartyCommand(PartyAction.Leave) { Tick = s.World.Tick });
        s.Apply();
        Assert.Null(s.View(a).Snapshot.OpenContainer);
        Assert.Null(Assert.Single(s.View(a).Snapshot.Machines, m => m.Site == site.Id).Storage);
    }

    /// <summary>
    /// A player-faction resource storage clears the stolen mark on the remote player's ordinary put.
    /// </summary>
    [Fact]
    public void RemotePlayerResourceStorageClearsStolenMarks()
    {
        using var s = new Scene();
        Assert.NotEqual(s.World.Player.Faction, s.B.State.Faction);
        var machine = s.AddStorage(s.B.State.Faction, "resource-store");
        var item = new ItemInstance { Record = "ore", StolenFrom = s.A.State.Faction };
        s.Bag(s.Second).Items.Add(item);
        s.Send(s.B, new PutInMachine(s.Second, InventoryItemToken.Of(InventoryItemView.Of(0, item)), machine.Site, -1)
        {
            Tick = s.World.Tick,
            InventoryRevision = s.World.InventoryRevision(s.Bag(s.Second)),
            StorageRevision = s.World.MachineRevision(machine),
        });
        s.Apply();

        Assert.Empty(s.Bag(s.Second).Items);
        Assert.Equal(-1, Assert.Single(machine.Storage!.Items).StolenFrom);
    }

    [Fact]
    public void ContainerSessionsAndCloseCommandsBelongToOnePlayerAndOneOpening()
    {
        using var s = new Scene();
        s.Open(s.A, s.First); s.Open(s.B, s.Second, s.OtherBox);
        Assert.Equal("box", s.World.PublishContainer(s.A.Id)!.Site);
        Assert.Equal("other-box", s.World.PublishContainer(s.B.Id)!.Site);
        Assert.Null(s.World.PublishContainer(PlayerId.Local));
        ulong old = s.A.State.ContainerSessionId, b = s.B.State.ContainerSessionId;
        s.Open(s.A, s.First);
        s.Send(s.A, new CloseContainer { Tick = 0, SessionId = old });
        s.Send(s.A, new CloseContainer { Tick = 0, SessionId = b }); s.Apply();
        Assert.NotNull(s.World.PublishContainer(s.A.Id)); Assert.NotNull(s.World.PublishContainer(s.B.Id));
        s.Send(s.B, new CloseContainer { Tick = 0, SessionId = b }); s.Apply();
        Assert.Null(s.World.PublishContainer(s.B.Id)); Assert.NotNull(s.World.PublishContainer(s.A.Id));
    }

    [Fact]
    public void TwoOpenersCompeteForOneInventoryAndIdenticalReplacementInvalidatesTheRequest()
    {
        using var s = new Scene();
        var item = new ItemInstance { Record = "ore" };
        s.Box.Contents!.Items.Add(item);
        s.Open(s.A, s.First); s.Open(s.B, s.Second);
        s.Send(s.A, s.Take(s.A, s.First)); s.Send(s.B, s.Take(s.B, s.Second)); s.Apply();
        Assert.Empty(s.Box.Contents.Items); Assert.Same(item, Assert.Single(s.Bag(s.First).Items)); Assert.Empty(s.Bag(s.Second).Items);
        s.Box.Contents.Items.Add(new ItemInstance { Record = "ore" });
        var stale = s.Take(s.B, s.Second);
        s.Box.Contents.Items.Clear(); s.Box.Contents.Items.Add(new ItemInstance { Record = "ore" });
        s.Send(s.B, stale); s.Apply();
        Assert.Single(s.Box.Contents.Items); Assert.Empty(s.Bag(s.Second).Items);
    }

    [Fact]
    public void MembershipDoesNotOpenOwnedAssetsAndPermissionRevocationClosesTheSession()
    {
        using var s = new Scene();
        s.Box.Owner = s.A.State.Faction;
        s.World.Players.SetMembership(s.B.Id, s.Box.Owner, FactionPermission.None);
        s.Open(s.B, s.Second);
        Assert.Null(s.World.PublishContainer(s.B.Id));
        s.World.Players.SetMembership(s.B.Id, s.Box.Owner, FactionPermission.ManageAssets);
        s.Open(s.B, s.Second); Assert.NotNull(s.World.PublishContainer(s.B.Id));
        s.Box.Contents!.Items.Add(new ItemInstance { Record = "ore" });
        var request = s.Take(s.B, s.Second);
        s.World.Players.SetMembership(s.B.Id, s.Box.Owner, FactionPermission.None);
        s.World.Players.SetMembership(s.B.Id, s.Box.Owner, FactionPermission.ManageAssets);
        s.Send(s.B, request); s.Apply();
        Assert.Empty(s.Bag(s.Second).Items); Assert.Null(s.World.PublishContainer(s.B.Id));
        s.Open(s.B, s.Second); s.Send(s.B, s.Take(s.B, s.Second)); s.Apply();
        Assert.Equal(-1, Assert.Single(s.Bag(s.Second).Items).StolenFrom); // delegated access is not theft by the role's other faction
    }

    [Fact]
    public void LockedContainersForeignRolesAndMissingSessionsCannotBeBypassed()
    {
        using var s = new Scene();
        s.Box.Contents!.Items.Add(new ItemInstance { Record = "ore" });
        s.Send(s.A, s.Take(s.A, s.First)); s.Apply(); Assert.Empty(s.Bag(s.First).Items);
        s.Open(s.A, s.Second); Assert.Null(s.World.PublishContainer(s.A.Id));
        s.Open(s.A, s.First);
        s.Box.Lock!.Level = 10; s.Box.Lock.Locked = true;
        s.Send(s.A, s.Take(s.A, s.First)); s.Apply();
        Assert.Empty(s.Bag(s.First).Items); Assert.Single(s.Box.Contents.Items); Assert.Null(s.World.PublishContainer(s.A.Id));
    }

    /// <summary>
    /// A worker can remove a different stack while a click is in flight. Emptying and replacing the clicked stack never reuses that click.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HaulingChangesOnlyInvalidateClicksOnTheAffectedStock(bool replace)
    {
        using var s = new Scene();
        var connection = s.Connect(s.A);
        var machine = s.AddStorage(s.A.State.Faction);
        var grid = machine.Storage!;
        var ore = new ItemInstance { Record = "ore", X = 1 };
        grid.Items.AddRange([new ItemInstance { Record = "coal" }, ore]);
        s.Send(s.A, new OpenContainerOrder([s.First], machine.Site) { Tick = 0 });
        s.Apply();
        var window = Assert.Single(s.View(connection).Snapshot.Machines, m => m.Site == machine.Site);
        var shown = Assert.Single(window.Storage!.Items, item => item.Record == "ore");
        var request = new TakeFromMachine(s.First, machine.Site, -1, shown.Index, 1)
        {
            Tick = s.World.Tick, InventoryRevision = s.World.InventoryRevision(s.Bag(s.First)),
            StorageRevision = window.StorageRevision, Item = InventoryItemToken.Of(shown), Operation = new(),
        };

        var worker = new Inventory();
        Assert.Equal(1, ProductionSystem.TakeStored(grid, worker, replace ? "ore" : "coal", 1));
        if (replace) grid.Items.Add(new ItemInstance { Record = "ore", X = 1 });
        s.Send(s.A, request);
        s.Apply();
        Assert.Equal(replace ? ItemOutcome.Changed : ItemOutcome.Moved, request.Operation.ResultFor(AuthorityStatus.Evaluated).Outcome);
        Assert.Same(ore, Assert.Single(replace ? worker.Items : s.Bag(s.First).Items));
        Assert.Equal(replace, grid.Items.Any(i => i.Record == "ore"));
        Assert.Equal(replace, s.Bag(s.First).Items.Count == 0);
    }

    [Fact]
    public void MachineStorageRequiresPermissionAndARevisionBoundToTheInstance()
    {
        using var s = new Scene();
        var machine = s.AddStorage(s.A.State.Faction);
        machine.Storage!.Items.Add(new ItemInstance { Record = "ore" });
        TakeFromMachine Take(WorldPlayer player, CharacterId actor) => new(actor, machine.Site, -1)
            { Tick = s.World.Tick, InventoryRevision = s.World.InventoryRevision(s.Bag(actor)), StorageRevision = s.World.MachineRevision(machine) };
        s.Send(s.B, Take(s.B, s.Second)); s.Apply(); Assert.Empty(s.Bag(s.Second).Items);
        var old = Take(s.A, s.First);
        var copy = new Machine { Site = machine.Site, Data = machine.Data, Position = machine.Position, Inputs = [], Storage = new Inventory() };
        copy.Storage.Items.Add(new ItemInstance { Record = "ore" });
        s.World.Machines.Replace(copy);
        s.Send(s.A, old); s.World.Commands.Enqueue(old); s.Apply(); Assert.Empty(s.Bag(s.First).Items); Assert.Single(copy.Storage.Items);
        machine = copy;
        s.Send(s.A, Take(s.A, s.First)); s.Apply(); Assert.Single(s.Bag(s.First).Items); Assert.Empty(machine.Storage.Items);
    }

    [Fact]
    public void LocalUiAlsoHonorsTheSessionIdItDisplays()
    {
        using var s = new Scene();
        s.World.Commands.Enqueue(new OpenContainerOrder([s.First], "box") { Tick = 0 }); s.Apply();
        ulong old = s.World.Player.ContainerSessionId;
        Assert.NotEqual(0UL, old);
        s.World.Commands.Enqueue(new OpenContainerOrder([s.First], "box") { Tick = 0 }); s.Apply();
        s.World.Commands.Enqueue(new CloseContainer { Tick = 0, SessionId = old }); s.Apply();
        Assert.Equal("box", s.World.Player.OpenContainer);
        s.World.Commands.Enqueue(new CloseContainer { Tick = 0, SessionId = s.World.Player.ContainerSessionId }); s.Apply();
        Assert.Null(s.World.Player.OpenContainer);
    }

    [Fact]
    public void ApproachingAndOpenSessionsLoseAccessWhenTheirRoleIsTransferredOrTheContainerIsRemoved()
    {
        using var s = new Scene();
        var upstairs = s.Spawn(s.A, SyntheticTown.Centre + new Vector3(0, 100, 0));
        s.Open(s.A, upstairs);
        Assert.Null(s.World.PublishContainer(s.A.Id));
        Assert.Equal("box", s.A.State.OpeningContainer);
        s.World.Players.SetMembership(s.B.Id, s.A.State.Faction, FactionPermission.None);
        Assert.True(s.World.Players.TryTransfer(s.A.Id, s.World.Players.ControlOf(upstairs)!.Value, s.B.Id, out _));
        s.World.RunTick();
        Assert.Null(s.A.State.OpeningContainer); Assert.Equal(0UL, s.A.State.ContainerSessionId);
        s.Open(s.A, s.First);
        Assert.NotNull(s.World.PublishContainer(s.A.Id));
        s.World.Fixtures.Unregister(s.Box.Building);
        Assert.Null(s.World.PublishContainer(s.A.Id));
        s.World.RunTick(); Assert.Null(s.A.State.OpenContainer);
    }

    /// <summary>
    /// Stamped clicks may continue their own slot change, but an intervening production tick invalidates the chain.
    /// </summary>
    [Fact]
    public void RepeatedOutputClicksStopWhenProductionChangesTheSlot()
    {
        using var s = new Scene();
        var basis = s.AddStorage(s.A.State.Faction);
        var machine = new Machine { Site = basis.Site, Data = basis.Data, Position = basis.Position, Inputs = [],
            Output = new OutputSlot(new RecipeOutput("ore", 10)) { Count = 4 } };
        s.World.Machines.Replace(machine);
        var click = new TakeFromMachine(s.First, machine.Site, -2, Count: 1)
        {
            Tick = 0, InventoryRevision = s.World.InventoryRevision(s.Bag(s.First)), StorageRevision = s.World.MachineRevision(machine),
            Item = new(0, "ore", "out", 0, 0, 4, 0)
        };
        s.Send(s.A, click);
        s.Send(s.A, click);
        s.Apply();
        Assert.Equal(2, machine.Output.Count);
        machine.Output.Count++;
        s.Send(s.A, click);
        s.Apply();
        Assert.Equal(3, machine.Output.Count);
        Assert.Equal(2, Assert.Single(s.Bag(s.First).Items).Quantity);
    }

    [Fact]
    public void MachineSlotRequestsSurviveProgressButRejectChangedCountsAndConsumedAuthority()
    {
        using var s = new Scene();
        var baseMachine = s.AddStorage(s.A.State.Faction);
        var machine = new Machine { Site = baseMachine.Site, Data = baseMachine.Data, Position = baseMachine.Position,
            Inputs = [new InputSlot(new RecipeInput("ore", 10, 1))], Output = new OutputSlot(new RecipeOutput("ore", 10)) { Count = 2 } };
        s.World.Machines.Replace(machine);
        var request = new TakeFromMachine(s.First, machine.Site, -2, Count: 1)
        { Tick = s.World.Tick, InventoryRevision = s.World.InventoryRevision(s.Bag(s.First)), StorageRevision = s.World.MachineRevision(machine) };
        machine.Output.Progress = 0.8f; machine.Inputs[0].Level = 0.7f;
        Assert.Equal(request.StorageRevision, s.World.MachineRevision(machine));
        s.Send(s.A, request); s.Send(s.A, request); s.Apply();
        Assert.Equal(1, machine.Output.Count); Assert.Equal(1, Assert.Single(s.Bag(s.First).Items).Quantity);
        var stale = request with { InventoryRevision = s.World.InventoryRevision(s.Bag(s.First)), StorageRevision = s.World.MachineRevision(machine) };
        machine.Output.Count = 3;
        s.Send(s.A, stale); s.Apply(); Assert.Equal(3, machine.Output.Count);
        var ready = stale with { StorageRevision = s.World.MachineRevision(machine) };
        s.Send(s.A, ready);
        s.World.Players.SetMembership(s.A.Id, s.A.State.Faction, FactionPermission.None);
        s.World.Players.SetMembership(s.A.Id, s.A.State.Faction, FactionPermission.All);
        s.Apply(); Assert.Equal(3, machine.Output.Count);
    }

    [Fact]
    public void RightClickSplitKeepsThePartlyUsedUnitAtItsSource()
    {
        using var s = new Scene();
        s.Open(s.A, s.First);
        var food = new ItemInstance { Record = "ore", Type = FcsRecordType.Item, Quantity = 5, StackLimit = 10, Charges = 20, MaxCharges = 100 };
        s.Box.Contents!.Items.Add(food);
        s.Send(s.A, s.Take(s.A, s.First) with { Count = 1 }); s.Apply();
        Assert.Equal((4, 20f), (food.Quantity, food.Charges));
        var taken = Assert.Single(s.Bag(s.First).Items);
        Assert.Equal((1, 100f), (taken.Quantity, taken.Charges));
        s.Bag(s.First).Items.Clear();
        var carried = new ItemInstance { Record = "other", Type = FcsRecordType.Item, Quantity = 5, StackLimit = 10, Charges = 30, MaxCharges = 100 };
        s.Bag(s.First).Items.Add(carried);
        s.Send(s.A, new PutInMachine(s.First, new(0, "other", "main", 0, 0, 5, 0), "box", -1, X: -1, Count: 2)
        { Tick = 0, InventoryRevision = s.World.InventoryRevision(s.Bag(s.First)), StorageRevision = s.World.InventoryRevision(s.Box.Contents), ContainerSessionId = s.A.State.ContainerSessionId });
        s.Apply();
        Assert.Equal((3, 30f), (carried.Quantity, carried.Charges));
        var put = s.Box.Contents.Items.Single(i => i.Record == "other");
        Assert.Equal((2, 100f), (put.Quantity, put.Charges));
    }

    [Fact]
    public void PositionedPutMovesOnlyTheRequestedUnitsAndReplayCannotRepeatIt()
    {
        using var s = new Scene();
        s.Open(s.A, s.First);
        var item = new ItemInstance { Record = "ore", Quantity = 5, StackLimit = 10 };
        s.Bag(s.First).Items.Add(item);
        var command = new PutInMachine(s.First, new(0, "ore", "main", 0, 0, 5, 0), "box", -1, 1, 1, 2)
        { Tick = s.World.Tick, InventoryRevision = s.World.InventoryRevision(s.Bag(s.First)), StorageRevision = s.World.InventoryRevision(s.Box.Contents!), ContainerSessionId = s.A.State.ContainerSessionId };
        s.Send(s.A, command); s.Send(s.A, command); s.Apply();
        Assert.Equal(3, item.Quantity);
        var placed = Assert.Single(s.Box.Contents!.Items);
        Assert.Equal((2, 1, 1), (placed.Quantity, placed.X, placed.Y)); Assert.Null(s.A.State.Held);
    }
    /// <summary>
    /// Two remote windows hold and focus their own openers; closing one cannot change the other's pause or recovery delay.
    /// </summary>
    [Fact]
    public void RemoteContainerPauseAndCloseDelayBelongToTheirOpener()
    {
        using var s = new Scene();
        s.Open(s.A, s.First);
        s.Open(s.B, s.Second, s.OtherBox);
        s.World.RunTicks(3);

        Assert.Equal([s.First], s.A.State.Selection);
        Assert.Equal([s.Second], s.B.State.Selection);
        Assert.True(ContainerAccess.Holds(s.World, s.First.Slot, s.Box.Id));
        Assert.True(ContainerAccess.Holds(s.World, s.Second.Slot, s.OtherBox.Id));

        ulong current = s.A.State.ContainerSessionId;
        s.Send(s.A, new CloseContainer { Tick = 0, SessionId = s.B.State.ContainerSessionId });
        s.Apply();
        Assert.Equal(0, s.World.Characters.Cold(s.First.Slot)!.JobsWaitUntil);
        Assert.True(ContainerAccess.Holds(s.World, s.First.Slot, s.Box.Id));

        s.Send(s.A, new CloseContainer { Tick = 0, SessionId = current });
        s.Apply();
        long due = s.World.Tick + (long)MathF.Ceiling(InventoryPause.ResumeSeconds / s.World.TickSeconds);
        Assert.Equal(due, s.World.Characters.Cold(s.First.Slot)!.JobsWaitUntil);
        Assert.False(ContainerAccess.Holds(s.World, s.First.Slot, s.Box.Id));
        Assert.True(ContainerAccess.Holds(s.World, s.Second.Slot, s.OtherBox.Id));
        Assert.Equal(0, s.World.Characters.Cold(s.Second.Slot)!.JobsWaitUntil);
    }

    /// <summary>
    /// A stale former opener can close its own UI but cannot hold or delay a role whose current controller is another player.
    /// </summary>
    [Fact]
    public void ATransferredContainerOpenerCannotBePausedByItsFormerWindow()
    {
        using var s = new Scene();
        s.Open(s.A, s.First);
        ulong session = s.A.State.ContainerSessionId;
        s.World.Players.SetMembership(s.B.Id, s.A.State.Faction, FactionPermission.None);
        Assert.True(s.World.Players.TryTransfer(s.A.Id, s.World.Players.ControlOf(s.First)!.Value, s.B.Id, out _));

        s.Send(s.A, new CloseContainer { Tick = 0, SessionId = session });
        s.Apply();
        s.World.RunTick();

        Assert.Null(s.A.State.OpenContainer);
        Assert.Equal(0, s.World.Characters.Cold(s.First.Slot)!.JobsWaitUntil);
        Assert.False(ContainerAccess.Holds(s.World, s.First.Slot, s.Box.Id));
    }

    /// <summary>
    /// Disconnect cleanup withdraws only that player's container hold; the other player's window stays usable.
    /// </summary>
    [Fact]
    public void DisconnectCleanupReleasesOnlyThatPlayersContainerPause()
    {
        using var s = new Scene();
        s.Open(s.A, s.First);
        s.Open(s.B, s.Second, s.OtherBox);

        s.World.ResetPlayerInteractions(s.A.Id);
        s.World.RunTick();

        Assert.Null(s.A.State.OpenContainer);
        Assert.False(ContainerAccess.Holds(s.World, s.First.Slot, s.Box.Id));
        Assert.True(ContainerAccess.Holds(s.World, s.Second.Slot, s.OtherBox.Id));
        Assert.Equal(s.OtherBox.Id, s.World.PublishContainer(s.B.Id)!.Site);
    }

}
