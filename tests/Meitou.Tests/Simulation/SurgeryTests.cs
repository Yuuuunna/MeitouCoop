using System.Numerics;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Dialogue;
using Meitou.Data.World;
using Meitou.Networking;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Editing;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using Meitou.Tests.Ui;
using static Meitou.Tests.Gameplay.EconomyTests;
using static Meitou.Tests.Simulation.SyntheticTown;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

/// <summary>
/// A plastic surgeon's work (docs/characters.md "Plastic surgeons"): <see cref="EditCharacter"/> is refused unless the surgeon is in reach, the race
/// and gender are kept and the money is more than the price.
/// </summary>
public class SurgeryTests
{
    const int Price = 200;

    /// <summary>
    /// Gives every look the tests' race, and keeps the proposed record as it is.
    /// </summary>
    sealed class Looks(GameRecord race) : IAppearanceSource
    {
        public CharacterAppearance? Create(string recordId, string? factionId, int seed) => new() { Race = race };
        public CharacterAppearance? Create(string recordId, Loadout loadout) => new() { Race = race };
    }

    internal sealed class EditorFiles : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "meitou-surgery-" + Guid.NewGuid().ToString("N"));
        public EditorFiles()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "editor.xml"), """<Editor><Config gender="Male"><Category name="Body"><Range name="Height" min="0" max="100" /></Category></Config></Editor>""");
        }
        public void Dispose() { File.Delete(Path.Combine(Root, "editor.xml")); Directory.Delete(Root); }
    }

    [Fact]
    public void A_surgeon_out_of_reach_too_little_money_and_a_new_race_or_gender_are_refused_and_a_valid_edit_takes_the_price()
    {
        // A dialogue whose one line opens the character editor and takes the price, on a CHARACTER that offers it.
        var open = Rec("81-t", FcsRecordType.DialogAction, "Editor");
        open.Ints["action name"] = SurgeonDialogues.CharacterEditor;
        var take = Rec("82-t", FcsRecordType.DialogAction, "Take money");
        take.Ints["action name"] = SurgeonDialogues.TakeMoney;
        var line = Rec("83-t", FcsRecordType.DialogueLine, "Change my looks");
        line.References["effects"] = [Ref("81-t"), Ref("82-t", Price)];
        var dialogue = Rec("84-t", FcsRecordType.Dialogue, "Surgery");
        dialogue.References["lines"] = [Ref("83-t")];
        var surgeonRecord = Rec("85-t", FcsRecordType.Character, "Surgeon");
        surgeonRecord.References["race"] = [Ref("1-t", 100)];
        surgeonRecord.References["dialogue"] = [Ref("84-t")];
        var db = Database(extra: [open, take, line, dialogue, surgeonRecord, Rec("86-t", FcsRecordType.Race, "Other")]);
        using var editor = new EditorFiles();
        var raceEdit = Rec("1-t", FcsRecordType.Race, "Testers");
        raceEdit.Filenames["editor limits"] = "editor.xml";
        var editorData = new FcsFile(); editorData.Records.Add(raceEdit); db.Apply(editorData, "editor.mod");
        var data = PopulationData.Create(db, [new TownPlacement("inst", "30-t", Centre, null)], new GeneratedAppearances(db, editor.Root));

        var walk = new OpenGroundWalkability(Ground);
        var systems = Standard(data, walk, StandardParts.Population | StandardParts.Player, new PopulationSettings { CheckEveryTicks = 1 });
        using var world = new SimWorld(new WorldSettings { Seed = 11, PublishSnapshots = false }, walk, systems.Systems);
        var squad = systems.Population!.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));
        world.Commands.Enqueue(new FocusCommand(new Vector3(-90000, 0, -90000)) { Tick = 0 });
        var patient = squad.Leader;
        var cold = world.Characters.Cold(patient.Slot)!;
        var before = cold.Appearance = data.Appearances!.Create(cold.RecordId, null, 7)!;
        string name = cold.Name;
        var at = world.Characters.Previous[patient.Slot].Position;

        CharacterId Surgeon(Vector3 where) =>
            world.Characters.Spawn(new CharacterHot { Position = where, Health = 100 },
                    new CharacterCold { Name = "Surgeon", RecordId = "85-t", Faction = cold.Faction }, world.Tick);
        var near = Surgeon(at + new Vector3(10, 0, 0));
        var far = Surgeon(at + new Vector3(CharacterEditing.SurgeonReach + 40, 0, 0));
        world.RunTicks(1);

        FcsRecord Look(string raceId, bool female)
        {
            var record = Rec("look", FcsRecordType.Character, "Look");
            record.References["race"] = [Ref(raceId)];
            record.Bools["sex female"] = female;
            return record;
        }

        // Each attempt: the money at the start, the edit, and the one message the refusal posts.
        void Attempt(CharacterId surgeon, string raceId, bool female, int money, bool accepted)
        {
            world.Player.Money = money;
            // The dialogue authorizes an unpaid editor in reach; moving away afterwards must still reject the edit.
            var surgeonAt = world.Characters.Next[surgeon.Slot].Position;
            world.Characters.Place(surgeon.Slot, at + new Vector3(10, 0, 0), world.Tick);
            var session = CharacterEditing.OpenSession(world, null, patient, surgeon, EditKind.Surgery, paid: false);
            world.Characters.Place(surgeon.Slot, surgeonAt, world.Tick);
            world.Commands.Enqueue(new EditCharacter(patient, Look(raceId, female), "Renamed", EditKind.Surgery) { Tick = world.Tick, Surgeon = surgeon, SessionId = session });
            world.RunTicks(1);
            var messages = world.TakeMessages();
            if (accepted)
            {
                Assert.Empty(messages);
                Assert.Equal(money - Price, world.Player.Money);
                Assert.Equal("Renamed", cold.Name);
                Assert.NotSame(before, cold.Appearance);
                Assert.True(cold.LookEdited);
            }
            else
            {
                Assert.Single(messages);
                Assert.Equal(money, world.Player.Money);
                Assert.Equal(name, cold.Name);
                Assert.Same(before, cold.Appearance);
                Assert.False(cold.LookEdited);
            }
        }

        Attempt(far, "1-t", false, 500, accepted: false);      // out of reach
        Attempt(near, "1-t", false, Price, accepted: false);   // the money must be more than the price
        Attempt(near, "86-t", false, 500, accepted: false);    // another race
        Attempt(near, "1-t", true, 500, accepted: false);      // another gender
        Attempt(near, "1-t", false, 500, accepted: true);
    }

    /// <summary>
    /// An animal on the new-game editor's list (docs/characters.md "Character editor", #312): a name-only edit renames it, a new look sent for it is
    /// refused and leaves it as it was.
    /// </summary>
    [Fact]
    public void At_creation_a_name_only_edit_renames_an_animal_and_a_new_look_for_it_is_refused()
    {
        var animalRecord = Rec("87-t", FcsRecordType.AnimalCharacter, "Hound");
        animalRecord.References["race"] = [Ref("1-t", 100)];
        var db = Database(extra: [animalRecord]);
        var data = PopulationData.Create(db, [new TownPlacement("inst", "30-t", Centre, null)], new Looks(db.Find("1-t")!));
        var walk = new OpenGroundWalkability(Ground);
        var systems = Standard(data, walk, StandardParts.Population | StandardParts.Player, new PopulationSettings { CheckEveryTicks = 1 });
        using var world = new SimWorld(new WorldSettings { Seed = 11, PublishSnapshots = false }, walk, systems.Systems);
        var squad = systems.Population!.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));
        world.Commands.Enqueue(new FocusCommand(new Vector3(-90000, 0, -90000)) { Tick = 0 });
        var dog = squad.Leader;
        var cold = world.Characters.Cold(dog.Slot)!;
        var look = cold.Appearance = CharacterAppearance.BuildAnimal(db, "", db.Find("87-t")!);
        string name = cold.Name;
        Assert.True(world.Player.InCreation);

        void Edit(FcsRecord? appearance, string typed)
        {
            world.Commands.Enqueue(new EditCharacter(dog, appearance, typed, EditKind.Creation) { Tick = world.Tick });
            world.RunTicks(1);
        }

        var proposed = Rec("look", FcsRecordType.Character, "Look");
        proposed.References["race"] = [Ref("1-t")];
        Edit(proposed, "Wrong");
        Assert.Single(world.TakeMessages());
        Assert.Equal(name, cold.Name);
        Assert.Same(look, cold.Appearance);
        Assert.False(cold.LookEdited);

        Edit(null, "Rex");
        Assert.Empty(world.TakeMessages());
        Assert.Equal("Rex", cold.Name);
        Assert.Same(look, cold.Appearance);
    }
}

public partial class DialogueTests
{
    /// <summary>
    /// A remote player's dialogue opens a draft from display-only data and authorizes both regrowth and confirmation.
    /// </summary>
    [Theory]
    [InlineData(DialogueRequestKind.CharacterEditor)]
    [InlineData(DialogueRequestKind.RecruitEditor)]
    public async Task Remote_dialogue_editor_previews_and_confirms_the_authorized_character(DialogueRequestKind kind)
    {
        bool surgery = kind == DialogueRequestKind.CharacterEditor;
        using var files = new SurgeryTests.EditorFiles();
        var data = RemoteEditorData(files.Root, surgery);
        using var v = new MultiplayerVillage(data);
        v.World.AddSystem(new PlayerSystem(data));
        var id = surgery ? v.First : v.NpcA;
        var cold = v.World.Characters.Cold(id.Slot)!;
        DressEditorCharacter(data, cold);
        string originalName = cold.Name;
        Assert.True(cold.Appearance!.Shaved);

        var connection = v.World.Authority.Open(v.A.Id);
        Assert.True(v.World.Authority.BeginSynchronization(connection));
        Assert.True(v.World.Authority.Activate(connection));
        v.OpenBoth();
        v.Choose(v.A.Id, v.View(v.A.Id), 0);
        v.World.RunTick();
        long balance = surgery ? 900 : 1000;
        Assert.Equal(balance, v.A.State.Money);
        Assert.Equal(surgery ? ["Paid c.100"] : Array.Empty<string>(), v.World.TakeMessages(v.A.Id));

        var codec = new WorldViewCodec(data.Db);
        var view = codec.Decode(codec.Encode(v.World.Authority.CaptureView(connection, new(), new(100))!));
        var request = Assert.IsType<DialogueRequest>(view.Snapshot.DialogueRequest);
        Assert.Equal(kind, request.Kind);
        Assert.Equal(id, request.Player);
        Assert.NotNull(request.Editor);

        var hello = new CompatibilityHello(CompatibilityHandshake.Protocol, "test-build", new('A', 64), new('B', 64));
        using var channel = new AuthoritativeCommandChannel(hello, v.World.Authority);
        Assert.Equal(CompatibilityFailure.None, channel.ReceiveHello(new(WireMessage.Hello, CompatibilityHandshake.Encode(hello))));
        channel.BindAuthenticated(connection);
        async Task Send(ulong number, SimCommand command)
        {
            var binding = ClientCommandBinding.Bind(view, command, [], view.ActiveFaction);
            var receipt = channel.ReceiveCommand(CommandProtocol.Encode(view.World, number, binding.Command, binding.Expected));
            v.World.RunTick();
            Assert.Equal(AuthorityStatus.Evaluated, (await receipt).Status);
            Assert.Empty(v.World.TakeMessages(v.A.Id));
        }

        var (opened, edit) = PlayerSessionUiTests.EditRemoteCharacter(view.Snapshot, data, files.Root, originalName);
        Assert.Equal(request.EditSession, opened.SessionId);
        Assert.Equal(request.EditSession, edit.SessionId);
        await Send(1, opened);
        Assert.False(cold.Shaved);
        Assert.False(cold.Appearance!.Shaved);
        Assert.Equal("first-hair", cold.Appearance.Hair?.StringId);
        Assert.False(cold.LookEdited);

        await Send(2, edit);
        Assert.Equal("Renamed", cold.Name);
        Assert.True(cold.LookEdited);
        Assert.Equal(72f, cold.Appearance!.Loadout!.Appearance.Record.Floats["Height"]);
        Assert.Equal("second-hair", cold.Appearance.Hair?.StringId);
        Assert.Equal(balance, v.A.State.Money);
        Assert.Equal(v.World.Characters.Cold(v.First.Slot)!.Faction, cold.Faction);
        Assert.True(v.World.Players.CanControl(v.A.Id, id));
        Assert.False(v.World.Players.CanControl(v.B.Id, id));
    }

    /// <summary>
    /// Extends the village dialogue and supplies one editable race with a body slider and two hair options.
    /// </summary>
    static PopulationData RemoteEditorData(string root, bool surgery)
    {
        var db = Data().Db;
        var file = new FcsFile();
        file.Records.AddRange([
            Rec("editor-d", FcsRecordType.DialogAction,
                r => r.Ints["action name"] = surgery ? DialogueActions.CharacterEditor : DialogueActions.JoinSquadWithEdit),
            Rec("buy-l", FcsRecordType.DialogueLine,
                r => r.References["effects"] = [surgery ? Ref("pay-d", 100) : FcsReference.Removed("pay-d"), Ref("editor-d")]),
            Rec("editor-race", FcsRecordType.Race, r =>
            {
                r.Filenames["editor limits"] = "editor.xml";
                r.References["hairs"] = [Ref("first-hair", 100), Ref("second-hair", 100)];
            }),
            Rec("first-hair", FcsRecordType.Attachment, r => r.Filenames["mesh"] = "first.mesh"),
            Rec("second-hair", FcsRecordType.Attachment, r => r.Filenames["mesh"] = "second.mesh"),
            Rec("editor-shirt", FcsRecordType.Armour, r =>
            {
                r.Ints["slot"] = (int)AttachSlot.Shirt;
                r.Filenames["vest texture"] = "vest.dds";
            }),
            Rec("editor-bag", FcsRecordType.Container, r => r.Filenames["mesh"] = "bag.mesh"),
            Rec("editor-hero", FcsRecordType.Character),
        ]);
        db.Apply(file, "remote-editor.mod");
        return PopulationData.Create(db, [], new GeneratedAppearances(db, root));
    }

    /// <summary>
    /// Gives the edited character a shaven look, a visible bag and a shirt drawn only as a body layer.
    /// </summary>
    static void DressEditorCharacter(PopulationData data, CharacterCold cold)
    {
        if (cold.IsPlayer) cold.RecordId = "editor-hero";
        cold.Inventory!.Items.Add(new ItemInstance { Record = "editor-shirt", Type = FcsRecordType.Armour, Section = "shirt" });
        cold.Inventory.Items.Add(new ItemInstance { Record = "editor-bag", Type = FcsRecordType.Container, Section = "backpack_attach" });
        var record = Rec("editor-look", FcsRecordType.CharacterAppearance, r =>
        {
            r.References["race"] = [Ref("editor-race")];
            r.Floats["Height"] = 33f;
            r.Strings["hair style"] = "first-hair";
        });
        var kit = SavedKit.LoadoutOf(record, SavedKit.FromInventory(cold.Inventory), data.Db, 1)!;
        cold.Shaved = true;
        cold.Appearance = data.Appearances!.Create(cold.RecordId, kit, cold.Shaved);
    }
}
