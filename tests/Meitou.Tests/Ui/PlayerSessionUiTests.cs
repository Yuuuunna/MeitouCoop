using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Ogre;
using Meitou.Data.Ui;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Game.Host.Input;
using Meitou.Game.Ui;
using Meitou.Simulation.Session;
using Meitou.Game;
using Meitou.Localisation;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Editing;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Tests.Simulation;
using Meitou.Tests.Engine;

namespace Meitou.Tests.Ui;

[Collection("Shown text")]
public class PlayerSessionUiTests
{
    // Intentionally owns no World or simulation clock: the UI may only consume this presentation boundary.
    sealed class RemotePresentation : IPlayerSession
    {
        public WorldSnapshot CurrentSnapshot { get; set; } = WorldSnapshot.Empty;
        public bool HasWorldView { get; set; } = true;
        public PlayerMessageBatch Messages { get; set; } = PlayerMessageBatch.Empty;
        public object WorldIdentity { get; set; } = new();
        public long CommandTick => 123;
        public CameraRig Camera { get; } = new((_, _) => 0);
        public InputState Input { get; } = new();
        public InputBindings Bindings { get; } = new();
        public GameClock Clock { get; } = new();
        public int ActiveFaction => 17;
        public long? Money { get; set; }
        public bool HasPlayer => true;
        public IReadOnlyList<string> CreationRaces => [];
        public int Formation => (int)SquadFormation.Random;
        public bool IsRemote => true;
        public bool CanSaveWorld => false;
        public bool CanChangeSpeed => false;
        public double TimeScale => 1;
        public void SetSpeed(double speed) => throw new InvalidOperationException("UI must not set shared speed.");
        public void TogglePause() => throw new InvalidOperationException("UI must not pause the shared world.");
        public bool ModalOpen { get; private set; }
        public void SetModalPause(bool paused) => ModalOpen = paused;
        public List<SimCommand> Commands { get; } = [];
        public void Submit(SimCommand command) => Commands.Add(command);
        public bool TalkAvailable, TalkPending, FollowupWaiting;
        public bool CanTalk(CharacterId target, CharacterId? speaker = null) => TalkAvailable;
        public bool TalkHintPending(CharacterId target, CharacterId? speaker = null) => TalkPending;
        public bool WantsToTalk(CharacterId target) => FollowupWaiting;
        public ProspectReport? Prospected => null;
        public void EnableFloaters(bool enabled) { }
        public bool TryDequeueFloater(out Floater floater) { floater = default; return false; }
    }

    /// <summary>
    /// Drives the remote dialogue's editor through its UI actions and verifies the generated looks before returning the submitted commands.
    /// </summary>
    internal static (InPlayEditorOpened Opened, EditCharacter Edit) EditRemoteCharacter(
        WorldSnapshot snapshot, PopulationData data, string root, string originalName)
    {
        var id = snapshot.DialogueRequest!.Player;
        var own = Assert.IsType<CharacterAppearance>(snapshot.Characters.Single(c => c.Id == id).Appearance);
        Assert.Null(own.Loadout);
        Assert.Null(own.Body);
        var session = new RemotePresentation { CurrentSnapshot = snapshot };
        var ui = InventoryInterface(session);
        try
        {
            var panel = ui.CharacterEditor;
            panel.EditorData = (data.Db, root);
            panel.Previews.PreviewSource = (record, kit, shaved) => data.Appearances!.Create(record, kit, shaved);
            ui.DialogueWindow.SyncDialogueScreen();
            Assert.True(panel.EditorOpen);
            var draft = Assert.IsType<CharacterDraft>(panel.Draft(id));
            Assert.Equal(originalName, draft.Name);
            var height = Assert.Single(draft.Controls(EditorTab.Body), control => control.Label == "Height");
            Assert.Equal(33, draft.Value(height));
            draft.Set(height, 72);
            draft.Step(EditorControlKind.HairStyle, 1);
            panel.EditorAction(new("editor", "NameText", "text", "Renamed"));

            CharacterAppearance Preview(bool clothes)
            {
                CharacterAppearance? preview = null;
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    preview = panel.Previews.EditorPreview(id, own);
                    return preview?.Loadout is { } kit && (kit.Backpack is not null) == clothes;
                }, TimeSpan.FromSeconds(3)));
                return Assert.IsType<CharacterAppearance>(preview);
            }

            var dressed = Preview(true);
            Assert.Equal("editor-shirt", Assert.Single(dressed.BodyLayers).Record.StringId);
            Assert.Equal("second-hair", dressed.Hair?.StringId);
            Assert.Equal(72f, dressed.Body!.Record.Floats["Height"]);
            panel.EditorAction(new("editor", "ClothesButton", "click"));
            var undressed = Preview(false);
            Assert.Empty(undressed.BodyLayers);
            Assert.DoesNotContain(undressed.Parts, part => part.Record.StringId == "editor-bag");
            panel.EditorAction(new("editor", "ConfirmButton", "click"));
            Assert.False(panel.EditorOpen);
            return (Assert.Single(session.Commands.OfType<InPlayEditorOpened>()), Assert.Single(session.Commands.OfType<EditCharacter>()));
        }
        finally
        {
            ui.DisposeUi();
        }
    }

    [Fact]
    public void InterfaceSubmitsIntentThroughSessionWithoutALocalWorld()
    {
        var session = new RemotePresentation();
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position);
        var role = new CharacterId(4, 2);
        ui.Select([role], additive: false);
        ui.Move(new(5, 6, 7), queued: true);
        var select = Assert.IsType<SelectCommand>(session.Commands[0]);
        Assert.Equal(role, Assert.Single(select.Characters)); Assert.Equal(123, select.Tick);
        var move = Assert.IsType<MoveOrder>(session.Commands[1]);
        Assert.Equal(new Vector3(5, 6, 7), move.Target); Assert.True(move.Queued); Assert.Equal(123, move.Tick);
        Assert.Same(WorldSnapshot.Empty, session.CurrentSnapshot);
    }

    /// <summary>
    /// A remote UI resolves same-named characters from compatible presentation records and exact replicated IDs, without a local population.
    /// Text refresh stays local, and an old baseline cannot restore a character after the authority withdraws it.
    /// </summary>
    [Fact]
    public void Remote_character_names_use_presentation_records_and_replicated_identity_and_respect_withdrawal()
    {
        var database = WorldViewCodecTests.Database();
        var source = WorldViewCodecTests.View(database);
        var first = source.Snapshot.Characters[0] with
        {
            Name = "Guard", RecordId = "2-t", LastingId = new(0xfedcba9876543210), Animations = [],
        };
        var second = first with { Id = new(2, 2), LastingId = new(0xfedcba9876543211) };
        source = source with { Snapshot = source.Snapshot with { Characters = [first, second] } };
        var codec = new WorldViewCodec(database);
        var publisher = new GameStatePublisher(codec, id => (ulong)id.Slot + 100, 11, 22);
        var baseline = publisher.Capture(source);
        var replica = new GameStateReplica(codec, 11, 22);
        foreach (var frame in baseline.Frames) replica.Apply(frame);
        var session = new RemotePresentation { CurrentSnapshot = replica.View!.Snapshot };
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position)
        {
            PopulationOf = () => throw new InvalidOperationException("Remote presentation must not inspect a local population."),
            FactionName = _ => "Testfolk",
        };
        ui.ConfigureFrontend(database, () => [], "");
        var host = new object();
        string title = "Captain";
        ShownText.Add(host, "remote-character-names", context => context.Character == 0 ? null : $"{title}:{context.Character:X16}:{context.Place}");
        try
        {
            var a = session.CurrentSnapshot.Characters.Single(c => c.Id == first.Id);
            var b = session.CurrentSnapshot.Characters.Single(c => c.Id == second.Id);
            Assert.Equal(first.LastingId, a.LastingId);
            Assert.Equal(second.LastingId, b.LastingId);
            Assert.Equal("Captain:FEDCBA9876543210:Label", ui.ShownName(a, ShownPlace.Label));
            Assert.Equal("Captain:FEDCBA9876543211:Label", ui.ShownName(b, ShownPlace.Label));
            Assert.Equal("Captain:FEDCBA9876543210:Panel", ui.ShownLeadName(a, ShownPlace.Panel));
            Assert.Equal("Testfolk", ui.ShownFactionName(17));
            Assert.Equal("Testfolk", ui.ShownFactionName("Testfolk"));
            title = "Commander";
            ShownText.Refresh();
            Assert.Equal("Commander:FEDCBA9876543210:Label", ui.ShownName(a, ShownPlace.Label));
            Assert.All(session.CurrentSnapshot.Characters, character => Assert.Equal("Guard", character.Name));

            var unchanged = publisher.Capture(source with { Publication = 2 });
            Assert.DoesNotContain((ushort)2007, unchanged.ComponentBytes.Keys);
            Assert.DoesNotContain((ushort)2008, unchanged.ComponentBytes.Keys);
            Assert.DoesNotContain((ushort)2104, unchanged.ComponentBytes.Keys);
            var withdrawal = publisher.Capture(source with { Publication = 3, Snapshot = source.Snapshot with { Characters = [] } });
            foreach (var frame in withdrawal.Frames) replica.Apply(frame);
            foreach (var frame in baseline.Frames) replica.Apply(frame);
            session.CurrentSnapshot = replica.View!.Snapshot;
            Assert.Empty(session.CurrentSnapshot.Characters);
            Assert.Null(ui.ShownLeadName(session.CurrentSnapshot.Characters.FirstOrDefault(), ShownPlace.Panel));
            Assert.Empty(session.Commands);
        }
        finally
        {
            ShownText.Remove(host);
            ui.DisposeUi();
        }
    }

    /// <summary>
    /// A quick KO keeps selection order, like the context menu and server preview, instead of substituting the nearest selected character.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Quick_stealth_ko_submits_the_selection_used_for_the_displayed_chance(bool hostile)
    {
        var first = new CharacterSnapshot(new(1, 1), null, Vector3.Zero, 0, []) { IsPlayer = true, Faction = 17 };
        var nearer = new CharacterSnapshot(new(2, 1), null, new(9, 0, 0), 0, []) { IsPlayer = true, Faction = 17 };
        var target = new CharacterSnapshot(new(3, 1), null, new(10, 0, 0), 0, [])
        {
            Faction = 18, HostileToPlayer = hostile, CanStealthKo = true, StealthKoChance = 75,
        };
        var session = new RemotePresentation { CurrentSnapshot = new(1, [first, nearer, target]) };
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position);
        CharacterId[] selection = [first.Id, nearer.Id];

        var quick = ui.QuickOrderFor(target, selection)!.Value;
        quick.Do!();

        Assert.Equal("knockout", quick.Pointer);
        var order = Assert.IsType<Meitou.Simulation.Carrying.StealthKoOrder>(Assert.Single(session.Commands));
        Assert.Equal(selection, order.Attackers);
        Assert.Equal(target.Id, order.Target);
    }

    [Fact]
    public void RemoteHistoryRestoresWithoutPopupReplayAndNewNoticesAreDeliveredOnce()
    {
        var session = new RemotePresentation { HasWorldView = false };
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position);
        ui.PollSessionMessages();
        session.HasWorldView = true;
        var old = new PlayerMessage(1, PlayerMessageKind.Notice, "", "Old private notice");
        session.Messages = new(1, [old]); ui.PollSessionMessages();
        Assert.Contains("Old private notice", ui.MessagesText()); Assert.Equal(0, ui.PendingNoticeCount);
        session.Messages = new(2, [old, new(2, PlayerMessageKind.Notice, "", "Fresh private notice")]);
        ui.PollSessionMessages(); ui.PollSessionMessages();
        Assert.Equal(1, ui.PendingNoticeCount);
        Assert.Equal(2, ui.MessagesText().Split("Fresh private notice", StringSplitOptions.None).Length);
        session.HasWorldView = false; ui.PollSessionMessages(); session.HasWorldView = true; ui.PollSessionMessages();
        Assert.Equal(1, ui.PendingNoticeCount);
    }

    [Fact]
    public void PrivateFollowupMakesAnEnemyTalkCandidateWithoutExposingCampaignInternals()
    {
        var own = new CharacterSnapshot(new(1, 1), null, Vector3.Zero, 0, []) { IsPlayer = true, Faction = 17 };
        var target = new CharacterSnapshot(new(2, 1), null, new(10, 0, 0), 0, []) { Faction = 18, HostileToPlayer = true };
        var session = new RemotePresentation { CurrentSnapshot = new(1, [own, target]), FollowupWaiting = true, TalkPending = true };
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position);
        ui.QuickOrderFor(target, [own.Id])!.Value.Do!();
        ui.PollPendingTalk(); Assert.Empty(session.Commands);
        session.TalkPending = false; session.TalkAvailable = true; ui.PollPendingTalk();
        Assert.IsType<Meitou.Simulation.Dialogue.TalkOrder>(Assert.Single(session.Commands));
    }

    [Fact]
    public void UnknownHostileDialogueDoesNotBecomeAnAttackAndANewerOrderCancelsTheDeferredClick()
    {
        var own = new CharacterSnapshot(new(1, 1), null, Vector3.Zero, 0, []) { IsPlayer = true, Faction = 17 };
        var target = new CharacterSnapshot(new(2, 1), null, new(10, 0, 0), 0, []) { Faction = 18, IsDiplomat = true, HostileToPlayer = true };
        var session = new RemotePresentation { CurrentSnapshot = new(1, [own, target]), TalkPending = true };
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position);
        ui.QuickOrderFor(target, [own.Id])!.Value.Do!();
        ui.PollPendingTalk(); Assert.Empty(session.Commands);
        session.TalkPending = false; session.TalkAvailable = true;
        ui.PollPendingTalk();
        Assert.IsType<Meitou.Simulation.Dialogue.TalkOrder>(Assert.Single(session.Commands));
        session.Commands.Clear(); session.TalkAvailable = false; session.TalkPending = true;
        ui.QuickOrderFor(target, [own.Id])!.Value.Do!();
        ui.Move(new(50, 0, 0), false);
        session.TalkPending = false; session.TalkAvailable = true; ui.PollPendingTalk();
        Assert.IsType<MoveOrder>(Assert.Single(session.Commands));
        session.Commands.Clear(); session.TalkAvailable = false; session.TalkPending = true;
        ui.QuickOrderFor(target, [own.Id])!.Value.Do!();
        session.WorldIdentity = new(); // the same slots may belong to a different world after a session change
        session.TalkPending = false; session.TalkAvailable = true; ui.PollPendingTalk();
        Assert.Empty(session.Commands);
    }

    /// <summary>
    /// Dismissing a displayed window binds its opening even if a same-site replacement arrives before the next frame.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Closing_an_order_window_cannot_dismiss_a_new_opening_of_the_same_site(bool container, bool escape)
    {
        var opener = InventoryCharacter(1, selected: true);
        string site = container ? GroundBags.Key(7) : "depot";
        var machine = new MachineSnapshot(site, "depot", [], null, new(6, 6, 0, 0, []), null, 0, 0, 0)
        {
            IsContainer = container,
            ContainerSessionId = 17,
            ContainerOpener = opener.Id,
        };
        var session = new RemotePresentation
        {
            CurrentSnapshot = new(1, [opener])
            {
                Machines = [machine], OpenContainer = site, ContainerOpener = opener.Id, ContainerOpenings = 1,
                Buildings = container ? [] : [new BuildingSnapshot(site, "depot", Vector3.Zero, Quaternion.Identity, 0, null, 17, 1, 1, [], true, false)],
            },
        };
        var ui = InventoryInterface(session);
        try
        {
            ui.Build.UpdateBuild();
            _ = ui.UiFrame;
            Assert.True(ui.FaithfulScreens.IsOpen("storage"));

            if (escape) ui.UiKey(Key.Escape);
            else
            {
                var close = ScreenControl(ui, "storage", c => c.Action == "mygui:close:Root");
                var p = Centre(close.Bounds);
                ui.MouseDown(MouseButton.Left, p, false);
                ui.MouseUp(MouseButton.Left, p, false);
            }

            session.CurrentSnapshot = session.CurrentSnapshot with { Machines = [machine with { ContainerSessionId = 18 }], ContainerOpenings = 2 };
            ui.Build.UpdateBuild();
            _ = ui.UiFrame;

            Assert.Equal(17ul, Assert.Single(session.Commands.OfType<CloseContainer>()).SessionId);
            Assert.True(ui.FaithfulScreens.IsOpen("storage"));
            ui.UiKey(Key.Escape);
            _ = ui.UiFrame;
            _ = ui.UiFrame;
            Assert.Equal(new ulong[] { 17, 18 }, session.Commands.OfType<CloseContainer>().Select(c => c.SessionId));
            Assert.False(ui.FaithfulScreens.IsOpen("storage"));
        }
        finally
        {
            ui.DisposeUi();
        }
    }

    /// <summary>
    /// Right-clicking a chest after changing portraits binds the visible inventory and keeps the original opening.
    /// </summary>
    [Fact]
    public void ContainerQuickMoveUsesTheSelectedInventory()
    {
        var opener = InventoryCharacter(1, selected: true);
        var recipient = InventoryCharacter(2);
        var chest = new MachineSnapshot("chest", "Chest", [], null, opener.ItemGrid, null, 0, 0, 0)
        {
            IsContainer = true, ContainerSessionId = 33, ContainerOpener = opener.Id, StorageRevision = 23,
        };
        var session = new RemotePresentation
        {
            CurrentSnapshot = new(1, [opener, recipient])
            {
                OpenContainer = chest.Site, ContainerOpenings = 1, ContainerOpener = opener.Id, Machines = [chest],
            },
        };
        var ui = InventoryInterface(session);
        try
        {
            _ = ui.UiFrame;
            session.CurrentSnapshot = session.CurrentSnapshot with { Characters = [opener with { Selected = false }, recipient with { Selected = true }] };
            _ = ui.UiFrame;
            var item = ScreenControl(ui, "storage", c => c.Properties.ContainsKey("MachineItem"));
            var point = Centre(item.Bounds);
            ui.MouseDown(MouseButton.Right, point, false);
            ui.MouseUp(MouseButton.Right, point, false);

            var take = Assert.Single(session.Commands.OfType<TakeFromMachine>());
            Assert.Equal(recipient.Id, take.Character);
            Assert.Equal(recipient.ItemGrid!.Revision, take.InventoryRevision);
            Assert.Equal(chest.ContainerSessionId, take.ContainerSessionId);
            Assert.Equal(chest.StorageRevision, take.StorageRevision);
        }
        finally
        {
            ui.DisposeUi();
        }
    }

    /// <summary>
    /// Either side of the currently open ground bag or corpse can exchange items with the newly selected character.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dragging_after_switching_character_binds_only_the_involved_window(bool ground)
    {
        var opener = InventoryCharacter(1, selected: true);
        var recipient = InventoryCharacter(2);
        var body = InventoryCharacter(3) with { IsPlayer = false };
        string site = GroundBags.Key(4);
        var machine = new MachineSnapshot(site, "bag", [], null, body.ItemGrid, null, 0, 0, 0)
        {
            IsContainer = true, ContainerSessionId = 33, ContainerOpener = opener.Id, StorageRevision = 23,
        };
        var session = new RemotePresentation
        {
            CurrentSnapshot = new(1, [opener, recipient, body])
            {
                OpenContainer = ground ? site : null, ContainerOpenings = ground ? 1 : 0,
                ContainerOpener = ground ? opener.Id : CharacterId.None, Machines = ground ? [machine] : [],
                OpenLoot = ground ? CharacterId.None : body.Id, LootSessionId = ground ? 0 : 33,
                LootOpener = ground ? CharacterId.None : opener.Id,
            },
        };
        var ui = InventoryInterface(session);
        try
        {
            _ = ui.UiFrame;
            session.CurrentSnapshot = session.CurrentSnapshot with { Characters = [opener with { Selected = false }, recipient with { Selected = true }, body] };
            _ = ui.UiFrame;

            string remote = ground ? "storage" : "loot";
            string section = ground ? "backpack_content" : "main";
            var outside = ground ? ItemOwner.AtSite(site) : ItemOwner.Of(body.Id);
            var inside = ItemOwner.Of(recipient.Id);
            DragInventoryItem(ui, remote, "inventory", "main");

            var take = Assert.Single(session.Commands.OfType<LiftItem>());
            Assert.Equal(outside, take.From);
            Assert.Equal(recipient.Id, take.Actor);
            Assert.Equal((ground ? 23ul : body.ItemGrid!.Revision, ground ? 0ul : 33ul, ground ? 33ul : 0ul),
                (take.InventoryRevision, take.SessionId, take.ContainerSessionId));
            Assert.Equal(section, take.Item.Section);
            var receive = Assert.Single(session.Commands.OfType<PlaceHeld>());
            Assert.Equal(inside, receive.Into);
            Assert.Equal(recipient.Id, receive.HolderActor);
            Assert.Equal((recipient.ItemGrid!.Revision, 0ul, 0ul), (receive.DestinationRevision, receive.SessionId, receive.ContainerSessionId));
            Assert.Empty(receive.ControlledCharacters);
            Assert.Equal(take.Serial, receive.ExpectedHeldSerial);

            session.CurrentSnapshot = session.CurrentSnapshot with { HeldSerial = receive.Serial };
            session.Commands.Clear();
            _ = ui.UiFrame;
            DragInventoryItem(ui, "inventory", remote, section);

            var send = Assert.Single(session.Commands.OfType<LiftItem>());
            Assert.Equal(inside, send.From);
            Assert.Equal(recipient.Id, send.Actor);
            Assert.Equal((recipient.ItemGrid!.Revision, 0ul, 0ul), (send.InventoryRevision, send.SessionId, send.ContainerSessionId));
            var deposit = Assert.Single(session.Commands.OfType<PlaceHeld>());
            Assert.Equal(outside, deposit.Into);
            Assert.Equal(recipient.Id, deposit.HolderActor);
            Assert.Equal(section, deposit.Section);
            Assert.Equal((ground ? 23ul : body.ItemGrid!.Revision, ground ? 0ul : 33ul, ground ? 33ul : 0ul),
                (deposit.DestinationRevision, deposit.SessionId, deposit.ContainerSessionId));
            Assert.Empty(deposit.ControlledCharacters);
        }
        finally
        {
            ui.DisposeUi();
        }
    }

    /// <summary>
    /// Resizing a bag repositions it beside its independently dragged inventory, including after pinning.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_open_resized_bag_keeps_the_dragged_character_window_position(bool pinned)
    {
        var lead = InventoryCharacter(1, selected: true);
        var session = new RemotePresentation { CurrentSnapshot = new(1, [lead]) };
        var ui = InventoryInterface(session);
        try
        {
            ui.InventoryWindows.AutoOpenBags = true;
            ui.FaithfulScreens.Open("inventory");
            _ = ui.UiFrame;
            var root = ScreenControl(ui, "inventory", c => c.Name == "Root").Bounds;
            var grab = new Vector2(root.X + 5, root.Y + 5);
            ui.MouseDown(MouseButton.Left, grab, false);
            ui.MouseMove(grab + new Vector2(400, 120));
            ui.MouseUp(MouseButton.Left, grab + new Vector2(400, 120), false);

            ui.FaithfulScreens.SetPinned("inventory", pinned);
            _ = ui.UiFrame;
            string inventory = pinned ? ui.InventoryWindows.PinnedWindowOf(lead.Id)! : "inventory";
            string bag = Assert.Single(ui.OpenScreens, s => s == "bag" || InventoryWindows.IsPinnedBag(s));
            var oldInventory = ScreenControl(ui, inventory, c => c.Name == "Root").Bounds;
            var oldBag = ScreenControl(ui, bag, c => c.Name == "Root").Bounds;
            Assert.True(oldInventory.X > root.X);

            session.CurrentSnapshot = session.CurrentSnapshot with { Characters = [lead with { ItemGrid = lead.ItemGrid! with { BagWidth = 14 } }] };
            _ = ui.UiFrame;

            var newBag = ScreenControl(ui, bag, c => c.Name == "Root").Bounds;
            Assert.Equal(oldInventory, ScreenControl(ui, inventory, c => c.Name == "Root").Bounds);
            Assert.True(newBag.Width > oldBag.Width);
            Assert.Equal(oldInventory.X, newBag.X + newBag.Width, 3);
            Assert.Equal(oldInventory.Y, newBag.Y, 3);
        }
        finally
        {
            ui.DisposeUi();
        }
    }

    /// <summary>
    /// A minimal faithful layout lets the input and window synchronization run against a remote snapshot without installed game assets.
    /// </summary>
    static PlayerInterface InventoryInterface(RemotePresentation session)
    {
        var empty = MyGuiReader.ParseLayout("<MyGUI type='Layout'/>");
        var character = InventoryTestLayout("main");
        var storage = InventoryTestLayout("backpack_content");
        var screens = new MyGuiScreenHost(new());
        foreach (var (id, _, modal) in PlayerInterface.FaithfulScreenFiles)
            screens.Register(id, id is "inventory" or "loot" ? character : id is "storage" or "bag" or "loot-bag" ? storage : empty, modal);
        screens.Follow("bag", "inventory");
        screens.Follow("loot-bag", "loot");

        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position)
        {
            Width = 1920, Height = 1080, FaithfulHud = empty, FaithfulScreens = screens,
        };
        ui.TradeWindows.CharacterInventoryLayout = character;
        ui.InventoryWindows.BagLayout = storage;
        return ui;
    }

    /// <summary>
    /// The root and grid names used by the character, bag and storage bindings.
    /// </summary>
    static MyGuiLayout InventoryTestLayout(string grid) => MyGuiReader.ParseLayout($"""
        <MyGUI type="Layout"><Widget type="Window" name="Root" position="0 0 190 205">
            <Widget type="Button" name="Close" position="160 0 30 30" align="Right Top">
                <Property key="TemplateEvent" value="close"/><Property key="TemplateOwner" value="Root"/>
            </Widget>
            <Widget type="Widget" name="Content" position="10 35 170 160" align="Stretch">
                <Widget type="Widget" name="{grid}" skin="Kenshi_InventorySlotSkin" position="5 5 150 150"/>
            </Widget>
        </Widget></MyGUI>
        """);

    /// <summary>
    /// A character whose main grid has one item and whose attached bag has room for items.
    /// </summary>
    static CharacterSnapshot InventoryCharacter(int index, bool selected = false) => new(new(index, 1), null, Vector3.Zero, 0, [])
    {
        Selected = selected, IsPlayer = true, Faction = 17,
        ItemGrid = new(6, 6, 2, 2, [new(0, "item", "Item", "main", 0, 0, 1, 1, 1, 1, 1)]) { Revision = (ulong)(10 + index) },
    };

    /// <summary>
    /// An arranged control of a specific screen, whose controls may otherwise share names with its neighbors.
    /// </summary>
    static UiControl ScreenControl(PlayerInterface ui, string screen, Func<UiControl, bool> match) =>
        ui.FaithfulScreens.LastFrame.Single(f => f.Id == screen).Controls.Single(match);

    /// <summary>
    /// The middle of a control's pickable rectangle.
    /// </summary>
    static Vector2 Centre(UiRect rect) => new(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

    /// <summary>
    /// Lifts the source's only item then releases it at an empty point in the destination grid.
    /// </summary>
    static void DragInventoryItem(PlayerInterface ui, string from, string into, string grid)
    {
        var item = ScreenControl(ui, from, c => c.Properties.ContainsKey("InventoryItem") || c.Properties.ContainsKey("MachineItem"));
        var source = Centre(item.Bounds);
        var target = Centre(ScreenControl(ui, into, c => c.Name == grid).Bounds);
        ui.MouseDown(MouseButton.Left, source, false);
        ui.MouseMove(target);
        ui.MouseUp(MouseButton.Left, target, false);
    }

    [Theory, Slow]
    [InlineData(UiMode.Faithful)]
    [InlineData(UiMode.Meitou)]
    public void RemoteHudHidesUnauthorizedFundsAndLocalSaveActionsAndDoesNotOfferSharedPause(UiMode mode)
    {
        var install = GameInstall.Locate(); Assert.SkipWhen(install is null, "No Kenshi install configured.");
        var resources = OgreScriptResources.ForInstall(install!, LoadOrder.FromInstall(install!));
        var session = new RemotePresentation();
        var ui = new PlayerInterface(session, (_, _) => 0, c => c.Position) { Width = 1600, Height = 900 };
        ui.LoadUi(mode, name => resources.Find(name));
        ui.ConfigureFrontend(SyntheticTown.Database(), () => throw new InvalidOperationException("Remote UI must not enumerate local saves."), "");
        try
        {
            var hud = ui.FaithfulBindings("hud").Bindings;
            Assert.Equal("—", hud.Text["MoneyAmountText"]);
            for (int i = 1; i <= 4; i++) Assert.Contains($"TimeSpeedButton{i}", hud.Disabled);
            session.Money = 731;
            Assert.Equal("c.731", ui.FaithfulBindings("hud").Bindings.Text["MoneyAmountText"]);
            ui.ShowTitle();
            var title = ui.FaithfulBindings("title").Bindings;
            foreach (string button in new[] { "NewGameButton", "SaveGameButton", "LoadGameButton", "ImportGameButton", "ContinueButton" })
                Assert.Contains(button, title.Hidden);
            ui.CloseFrontend(); ui.ShowUiPanel("menu");
            Assert.True(session.ModalOpen);
            Assert.Contains("SaveGameButton", ui.FaithfulBindings("menu").Bindings.Hidden);
            foreach (string panel in new[] { "save", "load", "import", "new-game", "title-load", "title-import", "title-new-game" })
            {
                ui.ShowUiPanel(panel);
                Assert.DoesNotContain(ui.OpenScreens, s => s is "save" or "load" or "import" or "new-game");
            }
            ui.CloseFrontend(); Assert.False(session.ModalOpen); Assert.Equal(1, session.TimeScale);
        }
        finally { ui.DisposeUi(); }
    }
}
