using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Dialogue;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Player;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using static Meitou.Tests.Gameplay.EconomyTests;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Simulation;

/// <summary>Player conversations (docs/simulation.md "Dialogue", docs/game/dialogue.md) on an invented database.</summary>
public partial class DialogueTests
{
    static FcsReference Ref(string id, int v0 = 0) => new(id, v0, 0, 0);

    /// <summary>
    /// A villager with two event-1 dialogues: "rich" (needs the player's money &gt;= 500, so it scores 1) greets with the GREETING word swap and
    /// offers to sell for c.100, which locks it; "plain" (score 0) says hello.
    /// </summary>
    static PopulationData Data() => PopulationData.Create(Db([
        Rec("204-gamedata.base", FcsRecordType.Faction, r => r.Name = "Nameless"),
        Rec("f-d", FcsRecordType.Faction, r => r.Name = "Villagers"),
        Rec("npc-d", FcsRecordType.Character, r => { r.Name = "Villager"; r.References["dialogue"] = [Ref("rich-d"), Ref("plain-d")]; }),
        Rec("money-d", FcsRecordType.DialogAction, r => r.Ints["condition name"] = DialogueConditions.PlayerMoney),
        Rec("pay-d", FcsRecordType.DialogAction, r => r.Ints["action name"] = DialogueActions.TakeMoney),
        Rec("rich-d", FcsRecordType.Dialogue, r => { r.References["conditions"] = [Ref("money-d", 500)]; r.References["lines"] = [Ref("rich-l")]; }),
        Rec("rich-l", FcsRecordType.DialogueLine,
                r => { r.Strings["text0"] = "/GREETING/, rich /YOURNAME/."; r.References["lines"] = [Ref("buy-l"), Ref("bye-l")]; }),
        Rec("buy-l", FcsRecordType.DialogueLine, r =>
        {
            r.Ints["speaker"] = (int)Talker.Target;
            r.Strings["text0"] = "Here, c./COST/.";
            r.References["effects"] = [Ref("pay-d", 100)];
            r.References["locks"] = [Ref("rich-d")];
        }),
        Rec("bye-l", FcsRecordType.DialogueLine, r => { r.Ints["speaker"] = (int)Talker.Target; r.Strings["text0"] = "Bye."; }),
        Rec("plain-d", FcsRecordType.Dialogue, r => r.References["lines"] = [Ref("plain-l")]),
        Rec("plain-l", FcsRecordType.DialogueLine, r => r.Strings["text0"] = "Hello."),
        Rec("greet-d", FcsRecordType.WordSwaps, r => { r.Name = "GREETING"; r.References["lines"] = [Ref("greet-l")]; }),
        Rec("greet-l", FcsRecordType.DialogueLine, r => r.Strings["text0"] = "well met"),
    ]), []);

    /// <summary>
    /// The Shinobi Thieves' gate (docs/game/factions-squads-towns.md "Faction rank") on the same ids: at rank 0 the villager says "I don't know you."
    /// and offers to join (c.10,000 and DA_INCREASE_FACTION_RANK capped at 1); at rank 1 (checked with `who` 1, which the game ignores) it offers to
    /// buy.
    /// </summary>
    static PopulationData Guild() => PopulationData.Create(Db([
        Rec("204-gamedata.base", FcsRecordType.Faction, r => r.Name = "Nameless"),
        Rec("f-d", FcsRecordType.Faction, r => r.Name = "Thieves"),
        Rec("npc-d", FcsRecordType.Character, r => { r.Name = "Villager"; r.References["dialogue"] = [Ref("stranger-d"), Ref("member-d")]; }),
        Rec("rank-d", FcsRecordType.DialogAction, r => r.Ints["condition name"] = 10),
        Rec("rank-who-d", FcsRecordType.DialogAction, r => { r.Ints["condition name"] = 10; r.Ints["who"] = 1; }),
        Rec("pay-d", FcsRecordType.DialogAction, r => r.Ints["action name"] = DialogueActions.TakeMoney),
        Rec("raise-d", FcsRecordType.DialogAction, r => r.Ints["action name"] = DialogueActions.IncreaseFactionRank),
        Rec("stranger-d", FcsRecordType.Dialogue,
                r => { r.References["conditions"] = [Ref("rank-d", 0)]; r.References["lines"] = [Ref("stranger-l")]; }),
        Rec("stranger-l", FcsRecordType.DialogueLine, r => { r.Strings["text0"] = "I don't know you."; r.References["lines"] = [Ref("join-l")]; }),
        Rec("join-l", FcsRecordType.DialogueLine, r =>
        {
            r.Ints["speaker"] = (int)Talker.Target;
            r.Strings["text0"] = "I'll join.";
            r.References["effects"] = [Ref("pay-d", 10000), Ref("raise-d", 1)];
        }),
        Rec("member-d", FcsRecordType.Dialogue,
                r => { r.References["conditions"] = [Ref("rank-who-d", 1)]; r.References["lines"] = [Ref("member-l")]; }),
        Rec("member-l", FcsRecordType.DialogueLine, r => r.Strings["text0"] = "Need to sell off some junk?"),
    ]), []);

    sealed class Village : IDisposable
    {
        public PopulationData Data { get; }
        public SimWorld World { get; }
        public DialogueSystem Dialogue { get; }
        public CharacterId Hero { get; }
        public CharacterId Villager { get; }

        public Village(int threads = 1, float apart = 20, PopulationData? data = null)
        {
            Data = data ?? DialogueTests.Data();
            Dialogue = new DialogueSystem(Data);
            var ground = new OpenGroundWalkability((_, _) => 150);
            World = new SimWorld(new WorldSettings { Seed = 5, Threads = threads, PublishSnapshots = false }, ground,
                    [new MovementSystem(new PathService(ground, true)), Dialogue]);
            World.Player.Faction = Data.PlayerFaction;
            Hero = Spawn("hero", Vector2.Zero, Data.PlayerFaction, true, "");
            Villager = Spawn("Villager", new Vector2(apart, 0), Data.FactionIndex("f-d"), false, "npc-d");
        }

        public void Dispose() => World.Dispose();

        public CharacterId Spawn(string name, Vector2 at, int faction, bool player, string record)
        {
            var squad = new Squad { Id = World.Squads.NextId(), TemplateId = "t", Faction = faction, HomeCentre = at, HomeRadius = 10, PlayerManaged = player };
            World.Squads.Add(squad);
            var cold = new Combat.Combatant { Name = name }.MakeCold();
            cold.Faction = faction;
            cold.IsPlayer = player;
            cold.RecordId = record;
            cold.Inventory = new Inventory();
            cold.SquadId = squad.Id;
            var id = World.Characters.Spawn(new CharacterHot { Position = new Vector3(at.X, 150, at.Y), Health = 100, MaxSpeed = 60, WalkSpeed = 15,
                    Task = (byte)CharacterTask.Idle }, cold, 0);
            squad.Members.Add(id);
            squad.Leader = id;
            return id;
        }

        public void Say(SimCommand c) => World.Commands.Enqueue(c with { Tick = World.Tick });
        public ConversationView? Talk => Dialogue.PublishConversation();

        /// <summary>
        /// The bubble <paramref name="who"/> shows now, or null.
        /// </summary>
        public string? Bubble(CharacterId who) => Dialogue.PublishSpeech().FirstOrDefault(b => b.Speaker == who)?.Text;
    }

    sealed class MultiplayerVillage : IDisposable
    {
        public Village Village { get; }
        public SimWorld World => Village.World;
        public DialogueSystem Dialogue => Village.Dialogue;
        public WorldPlayer A { get; }
        public WorldPlayer B { get; }
        public CharacterId First => Village.Hero;
        public CharacterId Second { get; }
        public CharacterId NpcA => Village.Villager;
        public CharacterId NpcB { get; }

        public MultiplayerVillage(PopulationData? data = null, bool sharedFaction = false)
        {
            Village = new Village(data: data);
            int other = sharedFaction ? Village.Data.PlayerFaction : Village.Data.RegisterFaction("remote", "Remote", Village.Data.PlayerFaction);
            A = World.Players.Register(new PlayerId(2)); B = World.Players.Register(new PlayerId(3));
            World.Players.SetMembership(A.Id, Village.Data.PlayerFaction, FactionPermission.All);
            World.Players.SetMembership(B.Id, other, FactionPermission.All);
            Second = Village.Spawn("second", new Vector2(1, 0), other, true, "");
            NpcB = Village.Spawn("other villager", new Vector2(11, 0), Village.Data.FactionIndex("f-d"), false, "npc-d");
            A.State.Squad = World.Characters.Cold(First.Slot)!.SquadId;
            B.State.Squad = World.Characters.Cold(Second.Slot)!.SquadId;
            World.Players.AssignInitial(A.Id, First); World.Players.AssignInitial(B.Id, Second);
            A.State.Money = B.State.Money = 1000;
        }

        public void Send(PlayerId actor, SimCommand command) => World.Commands.Enqueue(actor, command with { Tick = World.Tick });
        public ConversationView View(PlayerId actor) => Assert.IsType<ConversationView>(Dialogue.PublishConversation(actor));
        public void OpenBoth(bool secondRemainsOpen = true)
        {
            Send(A.Id, new TalkOrder(First, NpcA) { Tick = 0 });
            Send(B.Id, new TalkOrder(Second, NpcB) { Tick = 0 });
            World.RunTicks(2);
            Assert.NotNull(Dialogue.PublishConversation(A.Id));
            if (secondRemainsOpen) Assert.NotNull(Dialogue.PublishConversation(B.Id));
            else Assert.Null(Dialogue.PublishConversation(B.Id));
        }
        public void Choose(PlayerId actor, ConversationView view, int index) => Send(actor,
            new DialogueChoice(index) { Tick = 0, SessionId = view.SessionId, ChoiceRevision = view.ChoiceRevision });
        public void Dispose() => Village.Dispose();
    }

    [Fact]
    public void IndependentConversationsChargeTheirOwnFactionAndChildlessRepliesBecomeBubbles()
    {
        using var v = new MultiplayerVillage();
        v.B.State.Money = 100;
        v.OpenBoth(secondRemainsOpen: false);
        var a = v.View(v.A.Id);
        Assert.Contains("rich", a.Text);
        Assert.Equal("Hello.", v.Village.Bubble(v.NpcB));
        Assert.Null(v.Dialogue.PublishConversation());
        v.Choose(v.A.Id, a, 0);
        v.World.RunTick();
        Assert.Equal(900, v.A.State.Money);
        Assert.Equal(100, v.B.State.Money);
        Assert.Null(v.Dialogue.PublishConversation(v.B.Id));
        Assert.Equal("Hello.", v.Village.Bubble(v.NpcB));
        Assert.Contains(v.World.TakeMessages(v.A.Id), m => m.Contains("Paid", StringComparison.Ordinal));
        Assert.Empty(v.World.TakeMessages(v.B.Id));
        Assert.Empty(v.World.TakeMessages());
    }

    [Fact]
    public void OneNpcCannotBeClaimedByTwoPlayerConversations()
    {
        using var v = new MultiplayerVillage();
        v.Send(v.A.Id, new TalkOrder(v.First, v.NpcA) { Tick = 0 });
        v.Send(v.B.Id, new TalkOrder(v.Second, v.NpcA) { Tick = 0 });
        v.World.RunTicks(2);
        var a = v.View(v.A.Id);
        Assert.Null(v.Dialogue.PublishConversation(v.B.Id));
        Assert.Contains("This character is busy.", v.World.TakeMessages(v.B.Id));
        v.Send(v.B.Id, new EndConversation { Tick = 0, SessionId = a.SessionId });
        v.World.RunTick();
        Assert.Equal(a.SessionId, v.View(v.A.Id).SessionId);
        v.Send(v.A.Id, new EndConversation { Tick = 0, SessionId = a.SessionId });
        v.World.RunTick();
        v.Send(v.B.Id, new TalkOrder(v.Second, v.NpcA) { Tick = 0 });
        v.World.RunTick();
        Assert.Equal(v.NpcA, v.View(v.B.Id).Npc);
    }

    [Fact]
    public void AStaleChoiceCannotChargeAgainAfterTheDialogueAdvances()
    {
        var data = Data();
        var file = new FcsFile();
        file.Records.Add(Rec("buy-l", FcsRecordType.DialogueLine, r => r.References["lines"] = [Ref("again-l")]));
        file.Records.Add(Rec("again-l", FcsRecordType.DialogueLine, r => { r.Strings["text0"] = "Again?"; r.References["lines"] = [Ref("pay-again-l")]; }));
        file.Records.Add(Rec("pay-again-l", FcsRecordType.DialogueLine, r =>
        {
            r.Ints["speaker"] = (int)Talker.Target; r.Strings["text0"] = "Pay again";
            r.References["effects"] = [Ref("pay-d", 100)]; r.References["lines"] = [Ref("again-l")];
        }));
        data.Db.Apply(file, "repeat.mod");
        using var v = new MultiplayerVillage(data);
        v.OpenBoth();
        var a = v.View(v.A.Id);
        v.Choose(v.A.Id, a, 0); v.Choose(v.A.Id, a, 0);
        v.World.RunTick();
        Assert.Equal(900, v.A.State.Money);
        var next = v.View(v.A.Id);
        Assert.Equal(a.SessionId, next.SessionId);
        Assert.NotEqual(a.ChoiceRevision, next.ChoiceRevision);
        v.Choose(v.A.Id, next, 0); v.World.RunTick();
        Assert.Equal(800, v.A.State.Money);
    }

    [Fact]
    public void RevokedAuthorityAndSharedFundsAreRecheckedBeforeDialogueEffects()
    {
        using var v = new MultiplayerVillage(ExtraExtensions(), sharedFaction: true);
        var firstItems = v.World.Characters.Cold(v.First.Slot)!.Inventory!;
        var secondItems = v.World.Characters.Cold(v.Second.Slot)!.Inventory!;
        firstItems.Items.Add(new ItemInstance { Record = "quest-token", Type = FcsRecordType.Item, Quantity = 2 });
        secondItems.Items.Add(new ItemInstance { Record = "quest-token", Type = FcsRecordType.Item, Quantity = 2 });
        v.OpenBoth();
        var a = v.View(v.A.Id); var b = v.View(v.B.Id);
        v.A.State.Money = 150;
        v.Choose(v.A.Id, a, 0); v.Choose(v.B.Id, b, 0);
        v.World.RunTick();
        Assert.Equal(50, v.A.State.Money);
        Assert.NotNull(v.Dialogue.PublishConversation(v.B.Id));
        Assert.False(v.World.Characters.Cold(v.NpcB.Slot)!.DialogueLocks?.GetValueOrDefault("rich-d") == true);
        Assert.Equal(1, Assert.Single(firstItems.Items).Quantity);
        Assert.Equal(2, Assert.Single(secondItems.Items).Quantity);
        Assert.Empty(v.World.Characters.Cold(v.NpcB.Slot)!.Inventory!.Items);
        Assert.Equal(1, v.World.Variables.Value(v.Village.Data.Db, "paid-quests"));
        v.A.State.Money = 1000;
        var pending = v.View(v.B.Id);
        v.Choose(v.B.Id, pending, 0);
        v.World.Players.SetMembership(v.B.Id, v.B.State.Faction, FactionPermission.None);
        v.World.Players.SetMembership(v.B.Id, v.B.State.Faction, FactionPermission.All);
        v.World.RunTick();
        Assert.Equal(1000, v.A.State.Money);
        Assert.Null(v.Dialogue.PublishConversation(v.B.Id));
        Assert.Equal(2, Assert.Single(secondItems.Items).Quantity);
        Assert.Equal(1, v.World.Variables.Value(v.Village.Data.Db, "paid-quests"));
    }

    /// <summary>
    /// A paid line that transfers one quest item and advances an Extra Extensions world variable before its ordinary effects.
    /// </summary>
    static PopulationData ExtraExtensions()
    {
        var data = Data();
        var file = new FcsFile();
        file.Records.Add(Rec("quest-token", FcsRecordType.Item));
        file.Records.Add(Rec("paid-quests", (FcsRecordType)Meitou.Data.Gameplay.VariableData.RecordType, r => r.Ints["value"] = 0));
        file.Records.Add(Rec("buy-l", FcsRecordType.DialogueLine, r =>
        {
            r.References["take item"] = [Ref("quest-token", 1)];
            r.References["add to variable"] = [Ref("paid-quests", 1)];
        }));
        data.Db.Apply(file, "quest-effects.mod");
        return data;
    }

    /// <summary>
    /// Both players act on their own talker's inventory while the plugin's world variable is shared; replaying a consumed choice does neither.
    /// </summary>
    [Fact]
    public void ExtraExtensionEffectsUseTheInitiatingCharacterAndRunOncePerAcceptedChoice()
    {
        using var v = new MultiplayerVillage(ExtraExtensions());
        var firstItems = v.World.Characters.Cold(v.First.Slot)!.Inventory!;
        var secondItems = v.World.Characters.Cold(v.Second.Slot)!.Inventory!;
        firstItems.Items.Add(new ItemInstance { Record = "quest-token", Type = FcsRecordType.Item, Quantity = 2 });
        secondItems.Items.Add(new ItemInstance { Record = "quest-token", Type = FcsRecordType.Item, Quantity = 2 });
        v.OpenBoth();
        var a = v.View(v.A.Id);
        v.Choose(v.A.Id, a, 0);
        v.Choose(v.A.Id, a, 0);
        v.World.RunTick();

        Assert.Equal(1, Assert.Single(firstItems.Items).Quantity);
        Assert.Equal(2, Assert.Single(secondItems.Items).Quantity);
        Assert.Equal("quest-token", Assert.Single(v.World.Characters.Cold(v.NpcA.Slot)!.Inventory!.Items).Record);
        Assert.Empty(v.World.Characters.Cold(v.NpcB.Slot)!.Inventory!.Items);
        Assert.Equal(1, v.World.Variables.Value(v.Village.Data.Db, "paid-quests"));
        Assert.Equal(900, v.A.State.Money);
        Assert.Equal(1000, v.B.State.Money);

        v.Choose(v.B.Id, v.View(v.B.Id), 0);
        v.World.RunTick();
        Assert.Equal(1, Assert.Single(secondItems.Items).Quantity);
        Assert.Equal("quest-token", Assert.Single(v.World.Characters.Cold(v.NpcB.Slot)!.Inventory!.Items).Record);
        Assert.Equal(2, v.World.Variables.Value(v.Village.Data.Db, "paid-quests"));
        Assert.Equal(900, v.B.State.Money);
    }

    [Fact]
    public void GuildRankAndNpcFactionMemoryDoNotLeakBetweenPlayerFactions()
    {
        using var v = new MultiplayerVillage(Guild());
        v.A.State.Money = 20000;
        v.OpenBoth();
        v.Choose(v.A.Id, v.View(v.A.Id), 0); v.World.RunTick();
        int guild = v.Village.Data.FactionIndex("f-d");
        Assert.Equal(1, v.A.State.FactionState.Rank(guild));
        Assert.Equal(0, v.B.State.FactionState.Rank(guild));
        v.Send(v.A.Id, new TalkOrder(v.First, v.NpcA) { Tick = 0 }); v.World.RunTick();
        Assert.Null(v.Dialogue.PublishConversation(v.A.Id));
        Assert.Contains("sell off", v.Village.Bubble(v.NpcA));
        Assert.Equal("I don't know you.", v.View(v.B.Id).Text);
        int squad = v.World.Characters.Cold(v.NpcA.Slot)!.SquadId;
        v.Dialogue.Memory.Remember(v.World, squad, v.First, MemoryTag.Captor);
        v.Dialogue.Memory.Flag(v.World, squad, v.First, MemoryTag.TempAlly);
        Assert.Null(v.Dialogue.Memory.Find(v.World, squad, v.Second));
        Assert.False(v.Dialogue.Memory.HasShort(v.World, squad, v.Second, MemoryTag.TempAlly));
        var saved = v.Dialogue.Memory.Take(squad);
        v.Dialogue.Memory.Restore(squad, saved);
        Assert.True((v.Dialogue.Memory.Find(v.World, squad, v.First)!.Long & (1u << MemoryTag.Captor)) != 0);
        Assert.True(v.Dialogue.Memory.HasShort(v.World, squad, v.First, MemoryTag.TempAlly));
        Assert.Null(v.Dialogue.Memory.Find(v.World, squad, v.Second));
    }

    static PopulationData Recruiting(int factionLimit = 30)
    {
        var data = Data();
        var file = new FcsFile();
        file.Records.AddRange([
            Rec("limits", FcsRecordType.Constants, r => r.Ints["max faction size"] = factionLimit),
            Rec("recruit-npc", FcsRecordType.Character, r => r.References["dialogue"] = [Ref("recruit-d")]),
            Rec("join-da", FcsRecordType.DialogAction, r => r.Ints["action name"] = DialogueActions.JoinSquadFast),
            Rec("recruit-d", FcsRecordType.Dialogue, r => r.References["lines"] = [Ref("recruit-l")]),
            Rec("recruit-l", FcsRecordType.DialogueLine, r => { r.Strings["text0"] = "Hire me"; r.References["lines"] = [Ref("hire-l")]; }),
            Rec("hire-l", FcsRecordType.DialogueLine, r =>
            {
                r.Ints["speaker"] = (int)Talker.Target; r.Strings["text0"] = "Join us";
                r.References["effects"] = [Ref("pay-d", 100), Ref("join-da")];
            }),
        ]);
        data.Db.Apply(file, "recruit.mod");
        return data;
    }

    [Fact]
    public void RecruitingUsesTheTalkersFactionAndGrantsControlToTheInitiatingPlayer()
    {
        using var v = new MultiplayerVillage(Recruiting());
        v.World.Characters.Cold(v.NpcA.Slot)!.RecordId = "recruit-npc";
        v.World.Characters.Cold(v.NpcB.Slot)!.RecordId = "recruit-npc";
        v.OpenBoth();
        Assert.Equal("Hire me", v.View(v.A.Id).Text);
        int actual = v.A.State.Faction;
        v.World.Players.SetMembership(v.A.Id, v.B.State.Faction, FactionPermission.None);
        Assert.True(v.World.Players.SelectFaction(v.A.Id, v.B.State.Faction));
        v.Choose(v.A.Id, v.View(v.A.Id), 0);
        v.World.RunTick();
        var recruit = v.World.Characters.Cold(v.NpcA.Slot)!;
        Assert.True(recruit.IsPlayer);
        Assert.Equal(actual, recruit.Faction);
        Assert.Equal(v.World.Characters.Cold(v.First.Slot)!.SquadId, recruit.SquadId);
        Assert.True(v.World.Players.CanControl(v.A.Id, v.NpcA));
        Assert.False(v.World.Players.CanControl(v.B.Id, v.NpcA));
        Assert.Equal(900, v.World.Factions.Find(actual)!.Money);
        Assert.Equal(1000, v.B.State.Money);
    }

    [Fact]
    public void RecruitmentCapacityIsPerFactionAndRejectedRecruitmentDoesNotTakePayment()
    {
        var data = Recruiting(factionLimit: 2);
        using var v = new MultiplayerVillage(data);
        Assert.Equal(2, data.Bodies.Constants.MaxFactionSize);
        v.World.Characters.Cold(v.NpcA.Slot)!.RecordId = "recruit-npc";
        v.World.Characters.Cold(v.NpcB.Slot)!.RecordId = "recruit-npc";
        var extra = v.Village.Spawn("extra", Vector2.Zero, v.A.State.Faction, true, "");
        v.World.Players.AssignInitial(v.A.Id, extra);
        v.OpenBoth();
        v.Choose(v.A.Id, v.View(v.A.Id), 0);
        v.Choose(v.B.Id, v.View(v.B.Id), 0);
        v.World.RunTick();
        Assert.False(v.World.Characters.Cold(v.NpcA.Slot)!.IsPlayer);
        Assert.Equal(1000, v.A.State.Money);
        Assert.True(v.World.Characters.Cold(v.NpcB.Slot)!.IsPlayer);
        Assert.Equal(v.B.State.Faction, v.World.Characters.Cold(v.NpcB.Slot)!.Faction);
        Assert.True(v.World.Players.CanControl(v.B.Id, v.NpcB));
        Assert.Equal(900, v.B.State.Money);
    }

    [Fact]
    public void DialogueCannotReadOrSpendFactionFundsWithoutTheCorrespondingPermission()
    {
        var data = Data();
        var file = new FcsFile();
        file.Records.Add(Rec("plain-l", FcsRecordType.DialogueLine, r => r.References["lines"] = [Ref("bye-l")]));
        data.Db.Apply(file, "funds-view.mod");
        using var v = new MultiplayerVillage(data);
        v.World.Players.SetMembership(v.A.Id, v.A.State.Faction, FactionPermission.ReadFunds);
        v.World.Players.SetMembership(v.B.Id, v.B.State.Faction, FactionPermission.None);
        v.OpenBoth();
        var a = v.View(v.A.Id); var b = v.View(v.B.Id);
        Assert.Contains("rich", a.Text);
        Assert.True(a.FundsVisible);
        Assert.Equal("Hello.", b.Text);
        Assert.False(b.FundsVisible);
        Assert.Equal(0, b.PlayerMoney);
        v.Choose(v.A.Id, a, 0); v.World.RunTick();
        Assert.Equal(1000, v.A.State.Money);
        Assert.False(v.World.Characters.Cold(v.NpcA.Slot)!.DialogueLocks?.GetValueOrDefault("rich-d") == true);
    }

    [Fact]
    public void SpendingPermissionAloneDoesNotAuthorizeRecruitingForTheFaction()
    {
        using var v = new MultiplayerVillage(Recruiting());
        v.World.Characters.Cold(v.NpcA.Slot)!.RecordId = "recruit-npc";
        v.World.Players.SetMembership(v.A.Id, v.A.State.Faction, FactionPermission.ReadFunds | FactionPermission.SpendFunds);
        v.OpenBoth();
        v.Choose(v.A.Id, v.View(v.A.Id), 0); v.World.RunTick();
        Assert.Equal(1000, v.A.State.Money);
        Assert.False(v.World.Characters.Cold(v.NpcA.Slot)!.IsPlayer);
        Assert.False(v.World.Players.CanControl(v.A.Id, v.NpcA));
    }

    [Fact]
    public void PausedChoicesKeepSessionIsolationAndRejectAnOldRevision()
    {
        using var v = new MultiplayerVillage();
        v.OpenBoth();
        var a = v.View(v.A.Id); var b = v.View(v.B.Id);
        long tick = v.World.Tick;
        v.Choose(v.A.Id, a, 0); v.Choose(v.A.Id, a, 0);
        v.World.ApplyPausedInterfaceCommands();
        Assert.Equal(tick, v.World.Tick);
        Assert.Equal(900, v.A.State.Money);
        Assert.Equal(1000, v.B.State.Money);
        Assert.Equal(b.SessionId, v.View(v.B.Id).SessionId);
    }

    [Fact]
    public void AnNpcAssignedToAnotherPlayerCannotBeRecruitedThroughAnOldConversation()
    {
        using var v = new MultiplayerVillage(Recruiting());
        v.World.Characters.Cold(v.NpcA.Slot)!.RecordId = "recruit-npc";
        v.OpenBoth();
        var quote = v.View(v.A.Id);
        int npcFaction = v.World.Characters.Cold(v.NpcA.Slot)!.Faction;
        v.World.Players.SetMembership(v.B.Id, npcFaction, FactionPermission.None);
        v.World.Players.AssignInitial(v.B.Id, v.NpcA);
        v.Choose(v.A.Id, quote, 0); v.World.RunTick();
        Assert.Equal(1000, v.A.State.Money);
        Assert.Equal(npcFaction, v.World.Characters.Cold(v.NpcA.Slot)!.Faction);
        Assert.True(v.World.Players.CanControl(v.B.Id, v.NpcA));
        Assert.False(v.World.Players.CanControl(v.A.Id, v.NpcA));
        Assert.Null(v.Dialogue.PublishConversation(v.A.Id));
    }

    [Fact]
    public void The_best_scoring_passing_dialogue_is_said_with_its_word_swaps_and_its_effects_lock_it()
    {
        var data = Data();

        Assert.Equal(1, data.Dialogue.Node("rich-d")!.ListScore);   // one condition
        Assert.Equal(0, data.Dialogue.Node("plain-d")!.ListScore);

        using var v = new Village();
        v.World.Player.Money = 100;   // too poor for "rich": the condition fails, "plain" is said
        v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
        v.World.RunTicks(2);

        // a childless line ends the talk and is said as a bubble (FUN_1406839a0)
        Assert.Equal((null, "Hello."), (v.Talk, v.Bubble(v.Villager)));

        v.World.Player.Money = 1000;
        v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
        v.World.RunTicks(2);

        Assert.Equal("Well met, rich hero.", v.Talk!.Text);
        Assert.Equal(["Here, c.100. [c.100]", "Bye."], v.Talk.Choices);   // one " [c.N]" per take-money effect (FUN_140675320)

        v.Say(new DialogueChoice(0) { Tick = 0 });
        v.World.RunTicks(1);

        Assert.Null(v.Talk);   // nothing follows the reply
        Assert.Equal(900, v.World.Player.Money);

        var cold = v.World.Characters.Cold(v.Villager.Slot)!;

        Assert.True(cold.DialogueLocks!["rich-d"]);

        v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });   // locked: back to "plain"
        v.World.RunTicks(2);

        Assert.Equal((null, "Hello."), (v.Talk, v.Bubble(v.Villager)));

        // The lock is saved as the original's lok0 pair.
        var state = new FcsRecord { StringId = "s", RecordType = FcsRecordType.GamestateCharacter };
        DialogueSave.Write(state, cold);

        Assert.Equal(("rich-d", true), (state.Strings["lok0"], state.Bools["lok0"]));

        var loaded = new Combat.Combatant { Name = "x" }.MakeCold();
        DialogueSave.Read(state, loaded);

        Assert.True(loaded.DialogueLocks!["rich-d"]);
    }

    /// <summary>
    /// DC 46 refuses a carried body the buyer regards as an enemy (docs/game/dialogue.md "Conditions"), even when its NPC class is eligible.
    /// A neutral body is offered; a temporary enemy tag changes that without changing either faction or the customer's relationship.
    /// </summary>
    [Fact]
    public void A_slave_sale_offer_rejects_a_body_the_buyer_regards_as_an_enemy()
    {
        var data = PopulationData.Create(Db([
            Rec("204-gamedata.base", FcsRecordType.Faction, r => r.Name = "Nameless"),
            Rec("f-d", FcsRecordType.Faction, r => r.Name = "Slavers"),
            Rec("npc-d", FcsRecordType.Character, r => r.References["dialogue"] = [Ref("offer-d")]),
            Rec("carried-d", FcsRecordType.DialogAction, r => { r.Ints["condition name"] = 46; r.Ints["who"] = 1; }),
            Rec("offer-d", FcsRecordType.Dialogue, r =>
            {
                r.References["conditions"] = [Ref("carried-d", 1)];
                r.References["lines"] = [Ref("offer-l")];
            }),
            Rec("offer-l", FcsRecordType.DialogueLine, r => r.Strings["text0"] = "A new slave?"),
        ]), []);
        using var v = new Village(data: data);
        var body = new Combat.Combatant { Name = "captive" }.MakeCold();
        body.Faction = data.PlayerFaction;
        body.NpcClass = Meitou.Data.Gameplay.FundamentalType.Adventurer;
        var id = v.World.Characters.Spawn(new CharacterHot { Position = new Vector3(0, 150, 0), Health = 100 }, body, 0);
        v.World.Characters.Cold(v.Hero.Slot)!.Carrying = id;
        body.CarriedBy = v.Hero;

        Assert.True(v.Dialogue.CanTalk(v.World, v.Villager.Slot, v.Hero));

        int buyerSquad = v.World.Characters.Cold(v.Villager.Slot)!.SquadId;
        v.Dialogue.Memory.Flag(v.World, buyerSquad, id, MemoryTag.TempEnemy);

        Assert.False(v.Dialogue.CanTalk(v.World, v.Villager.Slot, v.Hero));
    }

    /// <summary>
    /// A dumb villager (Agnu, Ray) with one dialogue; <paramref name="listed"/>: the dialogue's <c>is character</c> names it.
    /// </summary>
    static PopulationData Dumb(bool listed) => PopulationData.Create(Db([
        Rec("204-gamedata.base", FcsRecordType.Faction, r => r.Name = "Nameless"),
        Rec("f-d", FcsRecordType.Faction, r => r.Name = "Villagers"),
        Rec("npc-d", FcsRecordType.Character, r => { r.Name = "Villager"; r.Bools["dumb"] = true; r.References["dialogue"] = [Ref("plain-d")]; }),
        Rec("plain-d", FcsRecordType.Dialogue,
                r => { r.References["lines"] = [Ref("plain-l")]; if (listed) r.References["is character"] = [Ref("npc-d")]; }),
        Rec("plain-l", FcsRecordType.DialogueLine, r => r.Strings["text0"] = "Hello."),
    ]), []);

    [Fact]
    public void A_dumb_character_answers_talk_whatever_its_is_character_list()
    {
        // The line check (FUN_140678f30) has no dumb rule: only the interjector and arrival banter finders have it, so Agnu answers (#446).
        using (var v = new Village(data: Dumb(listed: false)))
        {
            v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
            v.World.RunTicks(2);

            Assert.Equal("Hello.", v.Bubble(v.Villager));
        }
        using (var v = new Village(data: Dumb(listed: true)))
        {
            v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
            v.World.RunTicks(2);

            Assert.Equal("Hello.", v.Bubble(v.Villager));
        }
    }

    [Fact]
    public void Joining_the_guild_raises_its_rank_to_the_cap_and_switches_its_dialogue()
    {
        using var v = new Village(data: Guild());
        int guild = v.Data.FactionIndex("f-d");
        v.World.Player.Money = 12000;
        v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
        v.World.RunTicks(2);

        Assert.Equal(("I don't know you.", "I'll join. [c.10,000]"), (v.Talk!.Text, v.Talk.Choices.Single()));

        v.Say(new DialogueChoice(0) { Tick = 0 });
        v.World.RunTicks(1);

        Assert.Equal((1, 2000), (v.Data.Relations.Rank(guild), v.World.Player.Money));

        v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
        v.World.RunTicks(2);

        Assert.Equal("Need to sell off some junk?", v.Bubble(v.Villager));
        Assert.False(v.Data.Relations.RaiseRank(guild, 1));   // the join line's cap
        Assert.Equal(1, v.Data.Relations.Rank(guild));
    }

    /// <summary>
    /// A guard greets a stranger of another squad and faction he sees on his sight pass (event 3; its line refuses player targets), the chain
    /// passes to the line the stranger says back (speaker T_TARGET), and the guard's third line has a crowd trigger: the whole squad, the guard
    /// with it, cheers (event 74), the cheer taking the place of the line that set it off and turning the mate to the stranger, whom it greets too.
    /// </summary>
    [Fact]
    public void A_greeting_between_npcs_sets_off_the_crowd_and_the_target_answers()
    {
        var data = PopulationData.Create(Db([
            Rec("204-gamedata.base", FcsRecordType.Faction, r => r.Name = "Nameless"),
            Rec("f-d", FcsRecordType.Faction, r => r.Name = "Villagers"),
            Rec("f-o", FcsRecordType.Faction, r => r.Name = "Drifters"),
            Rec("guard-c", FcsRecordType.Character, r => { r.Name = "Guard"; r.References["dialogue package"] = [Ref("guard-p")]; }),
            Rec("guard-p", FcsRecordType.DialoguePackage, r => r.References["dialogs"] = [Ref("hail-d", 3)]),
            Rec("player-dc", FcsRecordType.DialogAction, r => { r.Ints["condition name"] = 36; r.Ints["who"] = (int)Talker.Target; }),
            Rec("hail-d", FcsRecordType.Dialogue, r => { r.Bools["monologue"] = true; r.References["lines"] = [Ref("hail-l")]; }),
            Rec("hail-l", FcsRecordType.DialogueLine, r =>
            {
                r.Strings["text0"] = "Hail, /YOURNAME/.";
                r.References["conditions"] = [Ref("player-dc", 0)];
                r.References["lines"] = [Ref("answer-l")];
            }),
            Rec("answer-l", FcsRecordType.DialogueLine, r =>
            {
                (r.Ints["speaker"], r.Strings["text0"]) = ((int)Talker.Target, "Hail yourself.");
                r.References["lines"] = [Ref("cheer-on-l")];
            }),
            Rec("cheer-on-l", FcsRecordType.DialogueLine, r =>
            {
                r.Strings["text0"] = "Cheer, lads!";
                r.References["crowd trigger"] = [Ref("cheer-d", 100)];
            }),
            Rec("cheer-d", FcsRecordType.Dialogue, r => { r.Bools["monologue"] = true; r.References["lines"] = [Ref("cheer-l")]; }),
            Rec("cheer-l", FcsRecordType.DialogueLine, r => r.Strings["text0"] = "Hurrah!"),
        ]), []);
        var dialogue = new DialogueSystem(data, new DialogueSettings { AmbientEvents = true });
        var ground = new OpenGroundWalkability((_, _) => 150);
        var senses = new Meitou.Simulation.Aggro.AggroSystem(data.Relations);
        var bodies = new Meitou.Simulation.Bodies.BodySystem(Meitou.Tests.Bodies.BodyFixtures.BaseGame);
        var sight = new Meitou.Simulation.Perception.SightSystem(data);
        using var world = new SimWorld(new WorldSettings { Seed = 5, PublishSnapshots = false }, ground, [bodies, senses, dialogue, sight]);
        world.Player.Faction = data.PlayerFaction;
        world.ViewPosition = new Vector3(0, 150, 100);   // NPCs look at NPCs only in view (+0x1a9); all face +Z
        int villagers = data.FactionIndex("f-d");
        Squad? last = null;
        CharacterId Spawn(string name, float z, int faction, bool player, string record, bool join = false)
        {
            if (!join)
            {
                last = new Squad { Id = world.Squads.NextId(), TemplateId = "t", Faction = faction };
                world.Squads.Add(last);
            }
            var cold = new Combat.Combatant { Name = name }.MakeCold();
            (cold.Faction, cold.IsPlayer, cold.RecordId, cold.Inventory, cold.SquadId) = (faction, player, record, new Inventory(), last!.Id);
            var id = world.Characters.Spawn(new CharacterHot { Position = new Vector3(0, 150, z), Health = 100, MaxSpeed = 60, WalkSpeed = 15,
                    Task = (byte)CharacterTask.Idle }, cold, 0);
            last.Members.Add(id);
            if (!join) last.Leader = id;
            return id;
        }
        Spawn("hero", 0, data.PlayerFaction, true, "");
        Spawn("Guard", 100, villagers, false, "guard-c");
        Spawn("Mate", 200, villagers, false, "guard-c", join: true);   // past the stranger: only the guard faces him at first
        Spawn("Stranger", 150, data.FactionIndex("f-o"), false, "");   // of a faction the guards do not regard as friendly

        var said = new HashSet<string>();
        for (int i = 0; i < 400; i++)
        {
            world.RunTicks(1);
            foreach (var s in dialogue.PublishSpeech()) said.Add($"{world.Characters.Cold(s.Speaker.Slot)!.Name}: {s.Text}");
        }

        string[] all = [.. said.Order()];

        // The mate's cheer turns it once to face the target, the stranger behind it (FUN_140683f90, docs/game/dialogue.md "Ambient
        // conversations"), whom it then sees and greets too.
        Assert.Equal(["Guard: Hail, Stranger.", "Guard: Hurrah!", "Mate: Hail, Stranger.", "Mate: Hurrah!", "Stranger: Hail yourself."], all);
    }

    /// <summary>
    /// A guard's line with DA_TALK_TO_LEADER sends his squad's leader, 200 away, to the hero; within reach the leader opens the conversation window
    /// (event 1).
    /// </summary>
    [Fact]
    public void Talk_to_leader_sends_the_leader_to_open_a_conversation()
    {
        var data = PopulationData.Create(Db([
            Rec("204-gamedata.base", FcsRecordType.Faction, r => r.Name = "Nameless"),
            Rec("f-d", FcsRecordType.Faction, r => r.Name = "Villagers"),
            Rec("guard-c", FcsRecordType.Character, r => { r.Name = "Guard"; r.References["dialogue"] = [Ref("ask-d")]; }),
            Rec("boss-c", FcsRecordType.Character, r => { r.Name = "Boss"; r.References["dialogue"] = [Ref("boss-d")]; }),
            Rec("leader-da", FcsRecordType.DialogAction, r => r.Ints["action name"] = DialogueActions.TalkToLeader),
            Rec("ask-d", FcsRecordType.Dialogue, r => r.References["lines"] = [Ref("ask-l")]),
            Rec("ask-l", FcsRecordType.DialogueLine,
                    r => { r.Strings["text0"] = "Talk to the boss."; r.References["effects"] = [Ref("leader-da")]; }),
            Rec("boss-d", FcsRecordType.Dialogue, r => r.References["lines"] = [Ref("boss-l")]),
            Rec("boss-l", FcsRecordType.DialogueLine, r => { r.Strings["text0"] = "What do you want?"; r.References["lines"] = [Ref("nothing-l")]; }),
            Rec("nothing-l", FcsRecordType.DialogueLine, r => { r.Ints["speaker"] = (int)Talker.Target; r.Strings["text0"] = "Nothing."; }),
        ]), []);
        var dialogue = new DialogueSystem(data);
        var ground = new OpenGroundWalkability((_, _) => 150);
        using var world = new SimWorld(new WorldSettings { Seed = 5, PublishSnapshots = false }, ground,
                [new MovementSystem(new PathService(ground, true)), dialogue]);
        world.Player.Faction = data.PlayerFaction;
        int villagers = data.FactionIndex("f-d");
        Squad? last = null;
        CharacterId Spawn(string name, float x, int faction, bool player, string record, bool join = false)
        {
            if (!join)
            {
                last = new Squad { Id = world.Squads.NextId(), TemplateId = "t", Faction = faction };
                world.Squads.Add(last);
            }
            var cold = new Combat.Combatant { Name = name }.MakeCold();
            (cold.Faction, cold.IsPlayer, cold.RecordId, cold.Inventory, cold.SquadId) = (faction, player, record, new Inventory(), last!.Id);
            var id = world.Characters.Spawn(new CharacterHot { Position = new Vector3(x, 150, 0), Health = 100, MaxSpeed = 60, WalkSpeed = 15,
                    Task = (byte)CharacterTask.Idle }, cold, 0);
            last.Members.Add(id);
            if (!join) last.Leader = id;
            return id;
        }
        var hero = Spawn("hero", 0, data.PlayerFaction, true, "");
        var boss = Spawn("Boss", 220, villagers, false, "boss-c");
        var guard = Spawn("Guard", 20, villagers, false, "guard-c", join: true);

        world.Commands.Enqueue(new TalkOrder(hero, guard) { Tick = world.Tick });
        world.RunTicks(2);

        // the guard's childless line ends the talk as a bubble (FUN_1406839a0); its effect still sends the leader
        Assert.Null(dialogue.PublishConversation());
        Assert.Equal("Talk to the boss.", dialogue.PublishSpeech().Single(b => b.Speaker == guard).Text);

        for (int i = 0; i < 600 && dialogue.PublishConversation() is null; i++) world.RunTicks(1);
        var talk = dialogue.PublishConversation();

        Assert.NotNull(talk);
        Assert.Equal((boss, "What do you want?"), (talk.Npc, talk.Text));
    }

    /// <summary>
    /// A slaver of the jail town's faction whose reply carries DA 42 (CHOOSE_SLAVES_BUYING) lists its caged slave at the formula price, trunc(20 + 15
    /// + 10.4) x 100 (docs/game/economy.md 12); buying it takes the money and frees it from cage and slavery, without joining the hero's squad.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Buying_a_caged_slave_lists_it_at_its_value_and_paying_frees_it(bool multiplayer)
    {
        var data = ArrestTests.Town([
            Rec("slaver-c", FcsRecordType.Character, r => { r.Name = "Slaver"; r.References["dialogue"] = [Ref("trade-d")]; }),
            Rec("buy-da", FcsRecordType.DialogAction, r => r.Ints["action name"] = 42),
            Rec("trade-d", FcsRecordType.Dialogue, r => r.References["lines"] = [Ref("trade-l")]),
            Rec("trade-l", FcsRecordType.DialogueLine, r => { r.Strings["text0"] = "Looking to trade?"; r.References["lines"] = [Ref("buy-l")]; }),
            Rec("buy-l", FcsRecordType.DialogueLine,
                    r =>
                    {
                        r.Ints["speaker"] = (int)Talker.Target;
                        r.Strings["text0"] = "I'm looking to buy some slaves";
                        r.References["effects"] = [Ref("buy-da")];
                    }),
        ]);
        var dialogue = new DialogueSystem(data);
        var ground = new OpenGroundWalkability((_, _) => 150);
        using var world = new SimWorld(new WorldSettings { Seed = 5, PublishSnapshots = false }, ground,
                [new MovementSystem(new PathService(ground, true)), dialogue]);
        world.Fixtures.RegisterSite(world, data, 0);
        world.Player.Faction = data.PlayerFaction;
        int city = data.FactionIndex("50-a");
        var centre = new Vector3(2000, 150, 2000);
        CharacterId Spawn(string name, Vector3 at, Squad squad, Action<CharacterCold> tweak)
        {
            var cold = new Combat.Combatant { Name = name }.MakeCold();
            (cold.Inventory, cold.SquadId) = (new Inventory(), squad.Id);
            tweak(cold);
            var id = world.Characters.Spawn(new CharacterHot { Position = at, Health = 100, MaxSpeed = 60, WalkSpeed = 15,
                    Task = (byte)CharacterTask.Idle }, cold, 0);
            squad.Members.Add(id);
            if (squad.Leader.IsNone) squad.Leader = id;
            return id;
        }
        Squad NewSquad(int faction, int town = -1)
        {
            var s = new Squad { Id = world.Squads.NextId(), TemplateId = "t", Faction = faction, Town = town,
                    HomeCentre = new Vector2(centre.X, centre.Z), HomeRadius = 500 };
            world.Squads.Add(s);
            return s;
        }
        var players = NewSquad(data.PlayerFaction);
        var slavers = NewSquad(city, town: 0);
        var hero = Spawn("hero", centre + new Vector3(100, 0, 20), players, c => (c.Faction, c.IsPlayer) = (data.PlayerFaction, true));
        var slaver = Spawn("Slaver", centre + new Vector3(100, 0, 0), slavers, c => (c.Faction, c.RecordId) = (city, "slaver-c"));
        var slave = Spawn("Slave", centre, NewSquad(city), c =>
        {
            c.Faction = city;
            (c.Stats![StatsEnumerated.Strength], c.Stats[StatsEnumerated.MeleeAttack], c.Stats[StatsEnumerated.Dexterity]) = (20, 15, 10.4f);
        });
        var sc = world.Characters.Cold(slave.Slot)!;
        Meitou.Simulation.Locks.FixtureRegistry.Enslave(world, sc, city);
        var cage = world.Fixtures.Find("0.0:cageA")!;

        Assert.True(world.Fixtures.Imprison(world, slave, cage));

        world.Player.Money = 10000;
        var firstActor = new PlayerId(2); var secondActor = new PlayerId(3);
        CharacterId otherHero = CharacterId.None, otherSlaver = CharacterId.None;
        if (multiplayer)
        {
            int otherFaction = data.RegisterFaction("other", "Other", data.PlayerFaction);
            world.Players.Register(firstActor); world.Players.Register(secondActor);
            world.Players.SetMembership(firstActor, data.PlayerFaction, FactionPermission.All);
            world.Players.SetMembership(secondActor, otherFaction, FactionPermission.All);
            world.Players.Find(secondActor)!.State.Money = 10000;
            world.Players.AssignInitial(firstActor, hero);
            otherHero = Spawn("other", centre + new Vector3(110, 0, 20), NewSquad(otherFaction), c => (c.Faction, c.IsPlayer) = (otherFaction, true));
            otherSlaver = Spawn("other slaver", centre + new Vector3(110, 0, 0), slavers, c => (c.Faction, c.RecordId) = (city, "slaver-c"));
            world.Players.AssignInitial(secondActor, otherHero);
        }
        void Send(SimCommand command) { if (multiplayer) world.Commands.Enqueue(firstActor, command); else world.Commands.Enqueue(command); }
        ConversationView Talk() => (multiplayer ? dialogue.PublishConversation(firstActor) : dialogue.PublishConversation())!;
        CharacterTradeView Window() => (multiplayer ? dialogue.PublishCharacterTrade(firstActor) : dialogue.PublishCharacterTrade())!;
        Send(new TalkOrder(hero, slaver) { Tick = world.Tick });
        if (multiplayer) world.Commands.Enqueue(secondActor, new TalkOrder(otherHero, otherSlaver) { Tick = world.Tick });
        world.RunTicks(2);
        Assert.Equal("Looking to trade?", Talk().Text);
        Send(new DialogueChoice(0) { Tick = world.Tick, SessionId = Talk().SessionId, ChoiceRevision = Talk().ChoiceRevision });
        if (multiplayer)
        {
            var other = dialogue.PublishConversation(secondActor)!;
            world.Commands.Enqueue(secondActor, new DialogueChoice(0) { Tick = world.Tick, SessionId = other.SessionId, ChoiceRevision = other.ChoiceRevision });
        }
        world.RunTicks(2);
        var window = Window();
        Assert.Equal("Buying Slaves", window.Title);
        Assert.Equal([(slave, 4500L)], window.Rows.Select(r => (r.Character, r.Price)));

        Send(new ConfirmCharacterTrade([slave]) { Tick = world.Tick, TradeId = window.Id });
        if (multiplayer)
        {
            var other = dialogue.PublishCharacterTrade(secondActor)!;
            world.Commands.Enqueue(secondActor, new ConfirmCharacterTrade([slave]) { Tick = world.Tick, TradeId = other.Id });
        }
        world.RunTicks(2);
        Assert.Null(multiplayer ? dialogue.PublishCharacterTrade(firstActor) : dialogue.PublishCharacterTrade());
        if (multiplayer) Assert.Equal(10000, world.Players.Find(secondActor)!.State.Money);
        Assert.Equal(5500, world.Player.Money);
        Assert.Equal((0, false, false), (sc.SlaveState, sc.IsImprisoned, sc.IsPlayer));
        Assert.False(cage.Lock!.Locked);
        Assert.DoesNotContain(slave, players.Members);
    }

    /// <summary>
    /// The hero walks 300 up to the villager and talks twice (rich, buying; then plain), pinned in <see cref="GoldenHashTests"/>.
    /// </summary>
    internal static List<ulong> Scripted(int threads)
    {
        using var v = new Village(threads, apart: 300);
        v.World.Player.Money = 1000;
        var hashes = new List<ulong>();
        string said = "";
        foreach (int target in new[] { 1, 60, 300, 310, 320, 400 })
        {
            v.World.RunTicks(target - (int)v.World.Tick);
            if (target == 1) v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
            if (target == 300) said += v.Talk?.Text + "|";
            if (target == 320) said += v.Bubble(v.Villager) + "|";   // "Hello." is childless: said as a bubble (FUN_1406839a0)
            if (target == 300) v.Say(new DialogueChoice(0) { Tick = 0 });
            if (target == 310) v.Say(new TalkOrder(v.Hero, v.Villager) { Tick = 0 });
            hashes.Add(v.World.StateHash());
        }

        Assert.Equal("Well met, rich hero.|Hello.|", said);   // it covers what it is for: an approach, a choice with effects, the lock

        return hashes;
    }
}

/// <summary>
/// Talking to the Hub's barman, and the residents' speech bubbles, over the installed game's data. Skipped without the game.
/// </summary>
[Slow]
public class DialogueInstallTests
{
    [Fact]
    public void The_hub_barman_talks_and_offers_two_replies_and_a_resident_says_a_speech_bubble()
    {
        Assert.SkipWhen(InstallData.Install is null, "Kenshi install not found");

        var install = InstallData.Install!;
        var db = InstallData.BaseGame!;
        var levels = InstallData.LevelsWithInteriors!;
        using var map = TerrainHeightmap.Open(install);
        var buildings = TownBuildings.Build(db, levels, new BuildingLayouts(db, levels.Interiors), (x, z) => map.HeightAt((float)x, (float)z));
        var data = PopulationData.Create(db, levels.Towns(), new GeneratedAppearances(db, install.Root), buildings: buildings);
        var hub = data.Sites.Single(s => s.Town.Name == "The Hub");
        var dialogue = new DialogueSystem(data, new DialogueSettings { AmbientEvents = true });
        var walk = new OpenGroundWalkability((_, _) => 300);
        var bodies = new Meitou.Simulation.Bodies.BodySystem(Meitou.Tests.Bodies.BodyFixtures.BaseGame);
        var senses = new Meitou.Simulation.Aggro.AggroSystem(data.Relations);
        var sight = new Meitou.Simulation.Perception.SightSystem(data);
        using var world = new SimWorld(new WorldSettings { Seed = 1, PublishSnapshots = false }, walk,
            [new PopulationSystem(data, new PopulationSettings { CheckEveryTicks = 1 }), new MovementSystem(new PathService(walk, true)), bodies,
                senses, dialogue, sight]);
        world.Player.Faction = data.PlayerFaction;
        world.Commands.Enqueue(new FocusCommand(hub.Position) { Tick = 0 });
        world.RunTicks(5);

        var table = world.Characters;
        int barman = Enumerable.Range(0, table.HighWater).First(i => table.Next[i].Alive && table.Cold(i) is { Name: "Barman" });
        var at = table.Next[barman].Position;
        var squad = new Squad { Id = world.Squads.NextId(), TemplateId = "p", Faction = data.PlayerFaction };
        world.Squads.Add(squad);
        var cold = new Combat.Combatant { Name = "hero" }.MakeCold();
        cold.Faction = data.PlayerFaction;
        cold.IsPlayer = true;
        cold.Inventory = new Inventory();
        cold.SquadId = squad.Id;
        var hero = table.Spawn(new CharacterHot { Position = at + new Vector3(20, 0, 0), Health = 100, MaxSpeed = 60, WalkSpeed = 15 }, cold, 0);
        squad.Members.Add(hero);
        squad.Leader = hero;

        Assert.True(world.CanTalk(table.IdOf(barman)));

        world.Commands.Enqueue(new TalkOrder(hero, table.IdOf(barman)) { Tick = world.Tick });
        world.RunTicks(2);
        var talk = dialogue.PublishConversation();

        Assert.NotNull(talk);
        Assert.Equal("Barman", talk.SpeakerName);
        Assert.NotEmpty(talk.Text);
        Assert.Equal(2, talk.Choices.Count);   // trade or decline; their texts are picked at random

        // A resident who sees the player character says a speech bubble. The sight pass needs the residents' bodies (their races come with their
        // looks), update turns (bodies) and senses (aggro). With the Hub allied, a resident reacts on each update turn to one character it senses,
        // trying its event 67 lines (I_SEE_ALLY_PLAYER) at the player character; a said line cools that speaker's event for 1 s. The Hungry
        // bandit's (Holy Nation Outlaws) "Good Relations - bandit gang" fires; the "You saved my life!" roots most residents share need a rescue
        // (docs/game/dialogue.md "Sight").
        for (int i = 0; i < table.HighWater; i++)
            if (table.Next[i].Alive && table.Cold(i) is { IsPlayer: false } resident)
                data.Relations.Set(resident.Faction, data.PlayerFaction, 100);

        bool spoke = false;
        for (int i = 0; i < 8000 && !spoke; i++)
        {
            world.RunTicks(1);
            spoke = dialogue.PublishSpeech().Any(s => s.Text.Length > 0);
        }

        Assert.True(spoke);
    }

    /// <summary>
    /// DC 69 HAS_ILLEGAL_ITEM: a Holy Nation gate guard's inspection finds the player's Hashish (the faction culture's <c>illegal goods</c>) and
    /// posts the find once.
    /// </summary>
    [Fact]
    public void A_holy_nation_gate_guard_finds_hashish_and_posts_the_smuggling_once()
    {
        Assert.SkipWhen(InstallData.Install is null, "Kenshi install not found");

        var db = InstallData.BaseGame!;
        var data = PopulationData.Create(db, []);
        var dialogue = new DialogueSystem(data);
        var ground = new OpenGroundWalkability((_, _) => 150);
        using var world = new SimWorld(new WorldSettings { Seed = 1, PublishSnapshots = false }, ground,
                [new MovementSystem(new PathService(ground, true)), dialogue]);
        world.Player.Faction = data.PlayerFaction;

        // The check (DIALOGUE 52700) starts locked, and its male greeting (DIALOGUE_LINE 52728) asks for one personality tag of the guard.
        int tag = db.Find("52728-Dialogue.mod")!.GetReferences("conditions").Select(c => db.Find(c.TargetStringId)!)
                .First(a => a.GetInt("condition name") == 26).GetInt("tag");

        CharacterId Spawn(string name, float x, int faction, bool player, string template)
        {
            var squad = new Squad { Id = world.Squads.NextId(), TemplateId = template, Faction = faction, HomeCentre = new(x, 0), HomeRadius = 10 };
            world.Squads.Add(squad);
            var cold = new Combat.Combatant { Name = name }.MakeCold();
            cold.Faction = faction;
            cold.IsPlayer = player;
            cold.Inventory = new Inventory();
            cold.SquadId = squad.Id;
            // part 1 (53178) unlocks the check as it stops the player
            if (!player) (cold.Personality, cold.DialogueLocks) = (tag, new(StringComparer.Ordinal) { ["52700-Dialogue.mod"] = false });
            var id = world.Characters.Spawn(new CharacterHot { Position = new Vector3(x, 150, 0), Health = 100, MaxSpeed = 60, WalkSpeed = 15,
                    Task = (byte)CharacterTask.Idle }, cold, 0);
            squad.Members.Add(id);
            squad.Leader = id;
            return id;
        }
        var hero = Spawn("hero", 0, data.PlayerFaction, true, "");
        var guard = Spawn("Guard", 20, data.FactionIndex("1083-gamedata.base"), false, "18881-rebirth.mod");   // Holy Gate Guards

        Assert.True(world.Characters.TryResolveNext(hero, out int hs));
        Assert.True(world.Characters.Cold(hs)!.Inventory!.Add(new ItemInstance { Record = "1230-gamedata.base" }));   // Hashish

        world.Commands.Enqueue(new TalkOrder(hero, guard) { Tick = world.Tick });

        // Show the gear, then take the first reply each time until the guard orders the seizure ("/SEIZE/" says "Attack"); every line on the way
        // re-checks DC 69. The order has no replies, so it ends the talk and is said as the guard's bubble (FUN_1406839a0).
        var posted = new List<string>();
        string said = "";
        for (int step = 0; step < 12 && !said.StartsWith("Attack", StringComparison.Ordinal); step++)
        {
            world.RunTicks(2);
            posted.AddRange(world.TakeMessages());
            var talk = dialogue.PublishConversation();
            if (talk is null)
            {
                // The final guard line closes the conversation and is published as speech.
                said = dialogue.PublishSpeech().FirstOrDefault(line => line.Speaker == guard)?.Text ?? "";
                break;
            }

            said = talk.Text;
            int gear = talk.Choices.ToList().FindIndex(t => t.Contains("Show him your gear", StringComparison.Ordinal));
            world.Commands.Enqueue(new DialogueChoice(Math.Max(0, gear)) { Tick = world.Tick });
        }

        Assert.StartsWith("Attack", said);

        world.RunTicks(2);
        posted.AddRange(world.TakeMessages());

        Assert.Equal(["hero has been discovered smuggling Hashish"], posted.Where(m => m.Contains("smuggling", StringComparison.Ordinal)));
    }
}
