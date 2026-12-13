using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Ui;
using Meitou.Game;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Host.Input;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Items;
using Meitou.Simulation.Production;
using Meitou.Simulation.Session;
using Meitou.Simulation.Trading;

namespace Meitou.Tests.Ui;

/// <summary>
/// Right clicks on rendered item cells submit the command for the displayed owner and action.
/// </summary>
public class InventoryRightClickTests
{
    /// <summary>
    /// Local and remote maps use the same command, and only local maps can show unlearned town names.
    /// </summary>
    [Theory]
    [InlineData(false, "map")]
    [InlineData(true, "map")]
    [InlineData(true, "BLUEPRINT_ITEM")]
    public void Own_inventory_reads_maps_and_keeps_the_blueprint_action(bool remote, string record)
    {
        var item = Item(record);
        var hero = Character(1, 41, item, selected: true);
        var session = new TestSession(new(1, [hero]), remote);
        var ui = Interface(session);
        ui.WorldMap.MapItemTowns = id => remote ? throw new InvalidOperationException("Remote map preview accessed local state.")
            : id == "map" ? ["Undiscovered Town"] : null;
        ui.FaithfulScreens.Open("inventory");

        var click = Click(ui, Cell(hero, item));
        var command = Assert.Single(session.Commands);
        var mapNote = ui.TooltipRuntime.ItemTips[click.Name].MapNote;

        if (record != "map")
        {
            var quick = Assert.IsType<QuickMoveItem>(command);
            Assert.Equal((hero.Id, InventoryItemToken.Of(item), 41UL), (quick.Character, quick.Item, quick.InventoryRevision));
            Assert.True(quick.Into.IsNone);
            return;
        }

        var read = Assert.IsType<ReadMapItem>(command);
        Assert.Equal((hero.Id, InventoryItemToken.Of(item), 41UL), (read.Character, read.Item, read.InventoryRevision));
        if (remote) Assert.Null(mapNote);
        else Assert.Contains("Undiscovered Town", mapNote);
    }

    /// <summary>
    /// Z-order changes leave the first registered character as the map's destination.
    /// </summary>
    [Fact]
    public void Pinned_recipient_follows_registration_order_after_another_window_is_raised()
    {
        var map = Item("map");
        var hero = Character(1, 31, map, selected: true);
        var first = Character(2, 42);
        var second = Character(3, 53);
        var session = new TestSession(new(1, [hero, first, second]));
        var ui = Interface(session);
        ui.FaithfulScreens.Open("inventory");
        Pin(ui, "inventory-pin-1", first, 210);
        Pin(ui, "inventory-pin-2", second, 420);
        ui.FaithfulScreens.Open("inventory-pin-2");
        _ = ui.UiFrame;
        session.Commands.Clear();

        Click(ui, Cell(hero, map), shift: true);

        var move = Assert.IsType<QuickMoveItem>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, first.Id, 31UL, 42UL), (move.Character, move.Into, move.InventoryRevision, move.TargetRevision));
        Assert.True(move.All);
    }

    /// <summary>
    /// The town under the camera selects the shared construction catalogue and research without changing squad context.
    /// </summary>
    [Fact]
    public void PartyTownUsesSharedPlansAndResearchWithoutSwitchingFactions()
    {
        var snapshot = new WorldSnapshot(1, [])
        {
            Party = new([], [], [], [], []) { FullAccess = new Dictionary<int, PartyAccess> { [9] = new(new(9), PlayerId.Local, 9, 71) } },
            Outposts = [new(1, "Town", Vector3.Zero, 1000, 9, false, default)],
        };
        var session = new TestSession(snapshot)
        {
            Property = new(9, "Town", FactionPermission.ManageAssets, 71, null, ResearchSnapshot.Empty with { QueueRevision = 42 }, [])
            { UnlockedBuildings = new HashSet<string> { "shared-plan" } }
        };
        var ui = Interface(session);
        ui.UiMode = UiMode.Meitou;
        ui.TownPanel.SyncTownPanel(true);
        Assert.Equal(9, ui.TownPanel.Owner);
        Assert.Equal(42UL, ui.TownPanel.Research.QueueRevision);
        Assert.Contains("shared-plan", ui.Build.Unlocked());
        Assert.Equal(17, session.ActiveFaction);
        Assert.Empty(session.Commands);
    }

    /// <summary>
    /// An ordered storage has priority over a selected storage, including storage managed through the party.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ordered_and_selected_storage_windows_keep_their_own_authority(bool fixture)
    {
        var map = Item("map");
        var hero = Character(1, 31, map, selected: true);
        var stored = Item("stored", index: 3);
        var target = new MachineSnapshot("target", "storage", [], null, new(4, 4, 0, 0, []), null, 0, 0, 0)
        {
            AuthorityFaction = 9, IsContainer = fixture, IsStorage = true, ContainerSessionId = 81, StorageRevision = 44, ContainerOpener = hero.Id,
        };
        var own = new MachineSnapshot("own", "storage", [], null, new(4, 4, 0, 0, [stored]), null, 0, 0, 0)
        {
            IsStorage = true, ContainerSessionId = 99, StorageRevision = 55,
        };
        var snapshot = new WorldSnapshot(1, [hero])
        {
            Machines = [target, own], OpenContainer = target.Site, ContainerOpener = hero.Id, ContainerOpenings = 3,
            WorkSites = [new(own.Site, Vector3.Zero, 17, 91)],
            Party = new([], [], [], [], []) { FullAccess = new Dictionary<int, PartyAccess> { [9] = new(new(9), PlayerId.Local, 9, 71) } },
        };
        var session = new TestSession(snapshot);
        var ui = Interface(session);
        ui.FixReplaceTargetWindow = false;
        if (!fixture) ui.Build.StorageWithInventory = new(target.Site, 81);
        _ = ui.UiFrame;
        ui.BuildingSelection.Selected = new("Own storage", null, null, null, own.Site, own.Site, Vector3.Zero, null);
        _ = ui.UiFrame;
        Assert.True(ui.FaithfulScreens.IsOpen("storage-own"));
        ui.FaithfulScreens.SetOffset("storage-own", new(450, 0));

        Click(ui, Cell(hero, map), shift: true);

        var put = Assert.IsType<PutInMachine>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, target.Site, 31UL, 44UL, fixture ? 81UL : 0UL, 0),
            (put.Character, put.Site, put.InventoryRevision, put.StorageRevision, put.ContainerSessionId, put.Count));
        Assert.Equal(0UL, put.AccessRevision);

        session.Commands.Clear();
        Click(ui, "machine-item-3");

        var take = Assert.IsType<TakeFromMachine>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, own.Site, 31UL, 55UL, 0UL, 1),
            (take.Character, take.Site, take.InventoryRevision, take.StorageRevision, take.ContainerSessionId, take.Count));
        Assert.Equal(InventoryItemToken.Of(stored), take.Item);
    }

    /// <summary>
    /// The map moves to the loot body and a take names that same body's session.
    /// </summary>
    [Fact]
    public void Open_loot_moves_the_map_with_both_inventory_revisions()
    {
        var map = Item("map");
        var corpseItem = Item("loot");
        var hero = Character(1, 31, map, selected: true);
        var body = Character(2, 42, corpseItem) with { IsPlayer = false, Faction = 18 };
        var session = new TestSession(new WorldSnapshot(1, [hero, body]) { OpenLoot = body.Id, LootOpener = hero.Id, LootSessionId = 122 });
        var ui = Interface(session);

        Click(ui, Cell(hero, map));

        var put = Assert.IsType<PutLootItem>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, body.Id, 122L, 31UL, 42UL), (put.Actor, put.Target, put.SessionId, put.InventoryRevision, put.DestinationRevision));
        session.Commands.Clear();
        Click(ui, Cell(body, corpseItem));

        var take = Assert.IsType<TakeLootItem>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, body.Id, 122L, 42UL, 31UL), (take.Actor, take.Target, take.SessionId, take.InventoryRevision, take.DestinationRevision));
    }

    /// <summary>
    /// Shop stock and seller goods keep their own versions and click counts.
    /// </summary>
    [Fact]
    public void Shop_buys_and_sells_maps_using_trade_versions()
    {
        var map = Item("map");
        var hero = Character(1, 31, map, selected: true);
        var trader = new CharacterId(2, 1);
        var stock = new TradeItemView(0, map.Record, map.Name, "main", 0, 0, 1, 1, 3, 1, 30, 10, false);
        var trade = new TradeView(hero.Id, trader, "Shop", 100, 100, 4, 4, [stock], [], false)
        {
            SessionId = 114, StockRevision = 54, GoodsRevisions = new Dictionary<CharacterId, ulong> { [hero.Id] = 63 },
        };
        var session = new TestSession(new WorldSnapshot(1, [hero]) { Trade = trade });
        var ui = Interface(session);

        Click(ui, Cell(hero, map));

        var sell = Assert.IsType<SellItem>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, 114UL, 63UL, 1), (sell.From, sell.SessionId, sell.InventoryRevision, sell.Quantity));
        session.Commands.Clear();
        Click(ui, "trade-item-0", shift: true);

        var buy = Assert.IsType<BuyItem>(Assert.Single(session.Commands));
        Assert.Equal((hero.Id, 114UL, 54UL, 3), (buy.Into, buy.SessionId, buy.InventoryRevision, buy.Quantity));
    }

    /// <summary>
    /// Uses the normal mouse events and a rendered cell from the inventory, machine, or trader layout.
    /// </summary>
    static UiControl Click(PlayerInterface ui, string name, bool shift = false)
    {
        var cell = Assert.Single(ui.UiFrame, control => control.Name == name);
        var area = cell.Bounds;
        var point = new Vector2(area.X + area.Width / 2, area.Y + area.Height / 2);
        Assert.Equal(name, ui.FaithfulScreens.HitTest(point)?.Control.Name);
        Assert.True(ui.MouseDown(MouseButton.Right, point, shift));
        ui.MouseUp(MouseButton.Right, point, shift);
        return cell;
    }

    /// <summary>
    /// An item cell's rendered name carries its owner and index.
    /// </summary>
    static string Cell(CharacterSnapshot character, InventoryItemView item) => $"inventory-item-{character.Id}-{item.Index}";

    /// <summary>
    /// Registers a pinned window with the same layout as the main inventory and gives it its own screen position.
    /// </summary>
    static void Pin(PlayerInterface ui, string screen, CharacterSnapshot owner, float x)
    {
        ui.FaithfulScreens.Register(screen, ui.FaithfulScreens.Layout("inventory"));
        ui.FaithfulScreens.Open(screen);
        ui.FaithfulScreens.SetOffset(screen, new(x, 0));
        ui.FaithfulScreens.SetPinned(screen, true);
        ui.InventoryWindows.PinnedInventories.Add(screen, owner.Id);
    }

    /// <summary>
    /// Loads synthetic item records and minimal layouts with working cells.
    /// </summary>
    static PlayerInterface Interface(TestSession session)
    {
        var hud = MyGuiReader.ParseLayout("<MyGUI type='Layout'><Widget name='Root' position='0 0 1 1'/></MyGUI>");
        var window = MyGuiReader.ParseLayout("""
            <MyGUI type="Layout">
              <Widget type="Window" name="Root" position="20 80 160 160">
                <Widget name="Content" position="5 20 150 130">
                  <Widget name="main" position="10 10 100 100"/>
                  <Widget name="backpack_content" position="10 10 100 100"/>
                </Widget>
              </Widget>
            </MyGUI>
            """);
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position)
        {
            Width = 1280, Height = 1080, FaithfulHud = hud, FaithfulScreens = new(new()), UiMode = UiMode.Faithful,
        };
        var trader = MyGuiReader.ParseLayout("""
            <MyGUI type="Layout">
              <Widget type="Window" name="Root" position="20 80 160 160">
                <Widget name="Content" position_real="0 0 1 1">
                  <Widget name="backpack_content" position_real="0.05 0.1 0.8 0.8"/>
                </Widget>
              </Widget>
            </MyGUI>
            """);
        foreach (var (id, _, modal) in PlayerInterface.FaithfulScreenFiles) ui.FaithfulScreens.Register(id, id == "trader" ? trader : window, modal);
        ui.TradeWindows.CharacterInventoryLayout = window;

        var file = new FcsFile();
        file.Records.Add(new FcsRecord { StringId = "map", Name = "Map", RecordType = FcsRecordType.MapItem, Flags = 0x10 });
        file.Records.Add(new FcsRecord { StringId = "BLUEPRINT_ITEM", Name = "Blueprint", RecordType = FcsRecordType.Item, Flags = 0x10 });
        var db = new GameDatabase();
        db.Apply(file, "tests.mod");
        ui.ConfigureFrontend(db, () => [], "");
        ui.TooltipRuntime.ItemRecordOf = id => db.Find(id);
        return ui;
    }

    /// <summary>
    /// A stack in the first cell of its owner's grid.
    /// </summary>
    static InventoryItemView Item(string record, int index = 0) => new(index, record, record, "main", 0, 0, 1, 1, 3, 1, 1);

    /// <summary>
    /// A visible character with a versioned inventory.
    /// </summary>
    static CharacterSnapshot Character(int slot, ulong revision, InventoryItemView? item = null, bool selected = false) =>
        new(new(slot, 1), null, Vector3.Zero, 0, [])
        {
            IsPlayer = true, Faction = 17, Selected = selected,
            ItemGrid = new(4, 4, 0, 0, item is null ? [] : [item]) { Revision = revision },
        };

    /// <summary>
    /// Records commands sent through the client presentation boundary.
    /// </summary>
    sealed class TestSession(WorldSnapshot snapshot, bool remote = true) : IPlayerSession
    {
        public WorldSnapshot CurrentSnapshot => snapshot;
        public object WorldIdentity { get; } = new();
        public long CommandTick => 123;
        public CameraRig Camera { get; } = new((_, _) => 0);
        public InputState Input { get; } = new();
        public InputBindings Bindings { get; } = new();
        public GameClock Clock { get; } = new();
        public int ActiveFaction => 17;

        /// <summary>
        /// An optional party owner's published technology.
        /// </summary>
        public PlayerFactionView? Property { get; init; }

        /// <summary>
        /// Only the matching property supplies plans.
        /// </summary>
        public PlayerFactionView? PropertyView(int owner) => Property?.Faction == owner ? Property : null;
        public long? Money => null;
        public bool HasPlayer => true;
        public IReadOnlyList<string> CreationRaces => [];
        public int Formation => 0;
        public bool IsRemote => remote;
        public bool CanSaveWorld => false;
        public bool CanChangeSpeed => false;
        public double TimeScale => 1;
        public void SetSpeed(double speed) => throw new InvalidOperationException();
        public void TogglePause() => throw new InvalidOperationException();
        public void SetModalPause(bool paused) { }
        public List<SimCommand> Commands { get; } = [];
        public void Submit(SimCommand command) => Commands.Add(command);
        public bool CanTalk(CharacterId target, CharacterId? speaker = null) => false;
        public bool WantsToTalk(CharacterId target) => false;
        public ProspectReport? Prospected => null;
        public void EnableFloaters(bool enabled) { }
        public bool TryDequeueFloater(out Floater floater) { floater = default; return false; }
    }
}
