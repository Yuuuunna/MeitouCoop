using System.Globalization;
using System.Numerics;
using System.Text;
using Meitou.Data.Gameplay.Dialogue;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using CharacterTrade = Meitou.Simulation.Dialogue.CharacterTrading.CharacterTrade;
using Conversation = Meitou.Simulation.Dialogue.DialogueSystem.Conversation;
using Interaction = Meitou.Simulation.Dialogue.DialogueSystem.Interaction;

namespace Meitou.Simulation.Dialogue;

/// <summary>
/// The player's Talk order: <see cref="Talker"/> gets order 12 Talking on <see cref="Target"/> (<see cref="PlayerTalks"/>): it walks up and the
/// conversation opens in reach (event 1). The interface names one talker, the menu's Talk To as the quick right click (<c>FUN_1407fae70</c>);
/// the original's menu gives it to every selected character (<c>FUN_1407f9e20</c>), which Meitou does not by the owner's choice.
/// </summary>
public sealed record TalkOrder(CharacterId Talker, CharacterId Target) : OrderCommand;
/// <summary>
/// Clicks choice <see cref="Index"/> of the open conversation.
/// </summary>
public sealed record DialogueChoice(int Index) : DialogueCommand;
/// <summary>
/// Leaves the open conversation (its window closed).
/// </summary>
public sealed record EndConversation : DialogueCommand;
/// <summary>
/// Fires dialogue event <see cref="Event"/> at <see cref="Npc"/> with <see cref="Target"/> as its partner (the original's <c>FUN_140684990</c>, from
/// the systems that witness it): a line of the NPC's list for the event, or of <see cref="Dialogue"/> when given, said as speech bubbles.
/// </summary>
public sealed record DialogueEvent(CharacterId Npc, CharacterId Target, int Event, string? Dialogue = null) : SimCommand
{
    /// <summary>
    /// Fired through the cut-in (<c>FUN_140685730</c>, <see cref="DialogueSystem.CutIn(World, int, CharacterId, int, bool)"/>): a conversation of another
    /// event the NPC is in ends when it has a line for this one. Not with <see cref="Dialogue"/>.
    /// </summary>
    public bool CutIn { get; init; }

    /// <summary>
    /// The NPC was conscious when the event happened, and is taken as such on delivery, as the original fires the event there and then (a lost
    /// limb's line, said before the leg's collapse knocks the character out). Being caged and asleep are still tested.
    /// </summary>
    public bool AwakeAtSource { get; init; }

    /// <summary>
    /// The NPC's AI task system is reset after the event, said or not (<c>FUN_1405074a0</c> right after the fire, as a chase's give-up does in
    /// <c>FUN_14034ca40</c>, <b>Verified</b>): the orders its line just gave go too, so "Shek give up chase"'s DA 7 leaves no walk home.
    /// </summary>
    public bool ResetsPlan { get; init; }
}

/// <summary>
/// The open player conversation as the conversation window shows it (published with the snapshot).
/// </summary>
public sealed record ConversationView(CharacterId Npc, CharacterId Player, CharacterId Speaker, string SpeakerName, string PlayerName, string Text,
    IReadOnlyList<string> Choices, IReadOnlyList<string> Log, long PlayerMoney)
{
    public ulong SessionId { get; init; }
    public ulong ChoiceRevision { get; init; }
    public bool FundsVisible { get; init; } = true;

    /// <summary>
    /// Index of the engine's Leave choice, or -1 when the line has none.
    /// </summary>
    public int LeaveChoiceIndex { get; init; } = -1;

    /// <summary>
    /// Whether the player started it: opened by a player character's talk order (the menu's Talk, a walk to the NPC ending in it); false for a
    /// conversation an NPC's approach, a bail or any other event opened (docs/modding.md "Dialogue replies").
    /// </summary>
    public bool PlayerStarted { get; init; }
    /// <summary>
    /// Optional structured localisable NPC line text (for engine-generated screens such as "Pay Bounty").
    /// </summary>
    public LocText? LocalizedText { get; init; }
}

/// <summary>
/// What a conversation asks the host to do once it has ended: DA_CHARACTER_EDITOR, the surgeon's editor on <see cref="DialogueRequest.Player"/>,
/// already paid; DA_JOIN_SQUAD_WITH_EDIT, the in-play editor on the recruit (<see cref="DialogueRequest.Player"/>); the animal buying window's
/// confirm, the in-play editor on the bought animals (<see cref="DialogueRequest.Characters"/>, to name them).
/// </summary>
public enum DialogueRequestKind : byte
{
    /// <summary>
    /// DA_CHARACTER_EDITOR: the surgeon's editor on the player character.
    /// </summary>
    CharacterEditor,
    /// <summary>
    /// DA_JOIN_SQUAD_WITH_EDIT: the in-play editor on the recruit.
    /// </summary>
    RecruitEditor,
    /// <summary>
    /// The animal buying confirm: the in-play editor on the bought animals.
    /// </summary>
    AnimalEditor
}
/// <summary>
/// A request to the host from an ended conversation: its number (rising), what to open, the player character and the NPC.
/// </summary>
public sealed record DialogueRequest(long Id, DialogueRequestKind Kind, CharacterId Player, CharacterId Npc)
{
    /// <summary>
    /// The editable appearance values for a client whose snapshot contains display data only.
    /// </summary>
    public Meitou.Data.Characters.CreationEditorView? Editor { get; init; }

    /// <summary>
    /// The characters an <see cref="DialogueRequestKind.AnimalEditor"/> request opens the editor on.
    /// </summary>
    public Guid EditSession { get; init; }
    public IReadOnlyList<CharacterId> Characters { get; init; } = [];
    public IReadOnlyDictionary<CharacterId, Guid> EditSessions
    {
        get; init;
    } = new Dictionary<CharacterId, Guid>();

}

/// <summary>
/// A system with a conversation to publish (the dialogue system).
/// </summary>
public interface IDialogueSource
{
    ConversationView? PublishConversation(World world, PlayerId player) => null;
    DialogueRequest? PublishRequest(World world, PlayerId player) => null;
    CharacterTradeView? PublishCharacterTrade(World world, PlayerId player) => null;

    ConversationView? PublishConversation();
    DialogueRequest? PublishRequest();
    CharacterTradeView? PublishCharacterTrade();
    bool HasInterrupt(CharacterId npc);

    /// <summary>
    /// The open player conversation as the window shows it; null: none.
    /// </summary>
    ConversationView? PublishConversation(PlayerId player) => player == PlayerId.Local ? PublishConversation() : null;
    /// <summary>
    /// The last request to the host (<see cref="DialogueRequest.Id"/> tells a new one); null: none.
    /// </summary>
    DialogueRequest? PublishRequest(PlayerId player) => player == PlayerId.Local ? PublishRequest() : null;
    /// <summary>
    /// The open character trading window (DA 41 / 42; null: none).
    /// </summary>
    CharacterTradeView? PublishCharacterTrade(PlayerId player) => player == PlayerId.Local ? PublishCharacterTrade() : null;
    /// <summary>
    /// The last camera cut to an announcing character (<see cref="CameraCut"/>; null: none).
    /// </summary>
    CameraCut? PublishCut() => null;
    /// <summary>
    /// The character answers the player's Talk (it has event-1 dialogue, and with <paramref name="talker"/> given, a line of it passes now).
    /// </summary>
    bool CanTalk(World world, int slot, CharacterId? talker = null);
    /// <summary>
    /// The character holds a line it wants to say to the player (the original's Dialogue <c>playerInterruptionDialog</c>, +0xc8): its quick right
    /// click pointer is <c>s_talk</c>.
    /// </summary>
    bool HasInterrupt(CharacterId npc, PlayerId? player, int? faction = null) => HasInterrupt(npc);
    /// <summary>
    /// The lines on show over characters' heads (speech bubbles).
    /// </summary>
    IReadOnlyList<SpeechBubble> PublishSpeech() => [];

    (int Serial, bool Forget) ArrivalResultFor(PlayerId player) => (0, false);

    bool IsBusy(World world, CharacterId npc, PlayerId actor) => false;
}

/// <summary>
/// Settings of the <see cref="DialogueSystem"/>.
/// </summary>
public sealed class DialogueSettings
{
    /// <summary>
    /// Characters react to those they sense with an event line (the sight pass: 3 neutral, 66 enemy, 67 ally, 27 animals and the rest) and fire the
    /// other event lines as speech bubbles (docs/game/dialogue.md "Ambient conversations"): off by default (the pinned scenarios), the game turns it
    /// on.
    /// </summary>
    public bool AmbientEvents { get; init; }
    /// <summary>
    /// Whether the displayed lines go through <see cref="Censorship"/> (the player's setting, read when a line is built).
    /// </summary>
    public Func<bool>? Censored { get; init; }
}

/// <summary>
/// Dialogue (docs/game/dialogue.md; the engine design is its "Meitou design"): the player's conversations with NPCs. A <see cref="TalkOrder"/>'s
/// order 12 walks the talker up and fires event 1
/// (PLAYER_TALK_TO_ME) at the NPC: its event-1 dialogue is chosen (score, line checks, a random pick at the top score), the NPC's line is said (its
/// effects run at once) and the
/// passing replies become choices. The window pauses the game, so <see cref="DialogueChoice"/> and <see cref="EndConversation"/> apply between ticks
/// (<see cref="World.ApplyPausedInterfaceCommands"/>);
/// effects that give AI orders start on the next tick.
/// <list type="bullet">
/// <item><b>Engine choices</b>: an NPC line whose children all fail is shown with a single <c>[Leave]</c> (a childless one ends the conversation
/// and is said as a bubble, as the original's); a reply whose best
/// next line is another reply shows that reply as the only choice; conditions whose inputs Meitou lacks compute "no"
/// (<see cref="Condition"/>).</item>
/// <item><b>State</b> (hashed): last use per line (global, as the original's), permanent chance rolls and event counters per character, the squads'
/// memories (<see cref="Memory"/>), pending
/// interrupts, the open conversation. The characters' dialogue locks are on <see cref="CharacterCold.DialogueLocks"/>.</item>
/// </list>
/// </summary>
public sealed partial class DialogueSystem : ITickSystem, IStateHashed, IDialogueSource, ITaskOwner
{
    /// <summary>
    /// The world's data: dialogue, factions, towns and the game database.
    /// </summary>
    readonly PopulationData _data;
    /// <summary>
    /// The dialogue records (the data's).
    /// </summary>
    readonly DialogueDatabase _dialogue;
    /// <summary>
    /// The game hour each line was last used, by line id (global, as the original's).
    /// </summary>
    readonly SortedDictionary<string, double> _lastUse = new(StringComparer.Ordinal);
    /// <summary>
    /// The permanent chance rolls per character and line: whether it passed.
    /// </summary>
    readonly SortedDictionary<(CharacterId, string), bool> _permanent = new(Comparer<(CharacterId, string)>.Create((a, b) =>
        a.Item1 != b.Item1 ? CompareIds(a.Item1, b.Item1) : string.CompareOrdinal(a.Item2, b.Item2)));
    /// <summary>
    /// Per NPC and event: how often it fired and the game hour of the last time.
    /// </summary>
    readonly SortedDictionary<(CharacterId, int), (int Count, double Last)> _counters = new(Comparer<(CharacterId, int)>.Create((a, b) =>
        a.Item1 != b.Item1 ? CompareIds(a.Item1, b.Item1) : a.Item2.CompareTo(b.Item2)));
    /// <summary>
    /// Per NPC: the status town it stood in when its last ANNOUNCEMENT (event 2) conversation ended, or when the player's talk took over one it was
    /// saying (the Dialogue's per-event map <c>+0xf8</c>, written by <c>FUN_140674830</c> and <c>FUN_140684320</c>, <b>Verified</b>; never cleared,
    /// not saved: <see cref="MessageDelivered"/>).
    /// </summary>
    readonly SortedDictionary<CharacterId, CampaignTown> _delivered = new(Comparer<CharacterId>.Create(CompareIds));
    /// <summary>
    /// Per NPC: the id of its pending <c>interrupt</c> dialogue, opened when the player talks to it.
    /// </summary>
    readonly SortedDictionary<CharacterId, string> _interrupts = new(Comparer<CharacterId>.Create(CompareIds));
    /// <summary>
    /// The dice rolled so far (the dialogue RNG's counter).
    /// </summary>
    ulong _rolls;
    /// <summary>
    /// The last request number given (<see cref="DialogueRequest.Id"/>).
    /// </summary>
    long _requestId;

    /// <summary>
    /// The NPCs on order 102, walking up to a player character to talk (<c>DA_TALK_TO_LEADER</c>).
    /// </summary>
    readonly ApproachQueue _npcApproaches;

    /// <summary>
    /// The characters on order 12, walking up to talk or trade.
    /// </summary>
    readonly PlayerTalks _talks;

    /// <summary>
    /// The owner of the talk orders 12, 102, 164 and 165 and their act-outs.
    /// </summary>
    readonly DialogueOrders _orders;

    /// <summary>
    /// The camera cuts of announcements' starts.
    /// </summary>
    readonly AnnouncementCuts _cuts = new();

    /// <summary>
    /// The population system whose states and town levels the line checks read; null: the data's states and no town levels.
    /// </summary>
    readonly PopulationSystem? _population;

    /// <summary>
    /// The cultures' illegal goods and the smuggling messages posted (DC_HAS_ILLEGAL_ITEM).
    /// </summary>
    readonly IllegalGoods _illegalGoods;

    /// <summary>
    /// The arrival banter tries (<see cref="AreaArrival"/>) and the last one's result.
    /// </summary>
    readonly AreaArrivalDialogue _arrival;

    /// <summary>
    /// The character trading window (DA 41, 42, 48).
    /// </summary>
    readonly CharacterTrading _characterTrading;

    /// <summary>
    /// The speakers following their targets while they talk (DA_FOLLOW_WHILE_TALKING).
    /// </summary>
    readonly TalkFollowers _followers;

    /// <summary>
    /// The town stalkers (DA_THUG_HUNTER).
    /// </summary>
    readonly TownStalkers _stalkers;

    /// <summary>
    /// Who started each character's last conversation (Dialogue <c>+0x2a0</c>).
    /// </summary>
    readonly ConversationStarters _starters = new();
    /// <summary>
    /// BFrizz's Extra Extensions' conditions 1000-1006, tested ahead of the line check.
    /// </summary>
    readonly ExtraExtensionChecks _extraChecks;
    /// <summary>
    /// BFrizz's Extra Extensions' item actions, run ahead of a line's other effects.
    /// </summary>
    readonly ExtraExtensionActions _extraActions;

    /// <summary>
    /// Sets up the dialogue system on <paramref name="data"/>'s dialogue (default settings when none are given) and its helpers.
    /// </summary>
    public DialogueSystem(PopulationData data, DialogueSettings? settings = null, PopulationSystem? population = null)
    {
        this._data = data;
        this._population = population;
        _dialogue = data.Dialogue;
        Settings = settings ?? new DialogueSettings();
        _talks = new(this);
        _npcApproaches = new(this);
        _illegalGoods = new(data);
        _arrival = new(this, data, _dialogue);
        _characterTrading = new(this, data);
        _extraChecks = new(this);
        _extraActions = new(data);
        _followers = new(this);
        _stalkers = new(this, data);
        _orders = new(_talks, _npcApproaches, _followers, _stalkers);
    }

    /// <summary>
    /// The settings.
    /// </summary>
    public DialogueSettings Settings { get; }

    /// <summary>
    /// The owner of the talk orders 12, 102, 164 and 165 (<see cref="World.OrderOwnerOf"/>).
    /// </summary>
    internal IOrderOwner TalkOrders => _orders;

    /// <summary>
    /// Registers the talk act-out (orders 12, 102 and 165).
    /// </summary>
    public void RegisterTasks(TaskHandlers tasks) => tasks.Register(CharacterTask.Talk, _orders);

    /// <summary>
    /// The result of the last arrival try (<see cref="AreaArrivalDialogue.ArrivalResult"/>).
    /// </summary>
    public (int Serial, bool Forget) ArrivalResult => _arrival.ArrivalResult;

    /// <summary>
    /// The squads' memories of characters (docs/game/dialogue.md "Squad memory"): written by dialogue effects and player conversations, read by the
    /// conditions.
    /// </summary>
    public SquadMemory Memory { get; } = new();

    /// <summary>
    /// Orders character ids by slot, then generation (the sorted maps' order).
    /// </summary>
    internal static int CompareIds(CharacterId a, CharacterId b) =>
        a.Slot != b.Slot ? a.Slot.CompareTo(b.Slot) : a.Generation.CompareTo(b.Generation);

    /// <summary>
    /// One open player conversation.
    /// </summary>
    internal sealed class Conversation
    {
        /// <summary>
        /// The NPC and the player character talking.
        /// </summary>
        public required CharacterId Npc, Player;
        /// <summary>
        /// The event the conversation was fired by.
        /// </summary>
        public required int Event;
        /// <summary>
        /// The Talk menu's dry run of the pick: conditions post no messages.
        /// </summary>
        public bool DryRun { get; init; }
        /// <summary>
        /// Opened by a player character's talk order (<see cref="ConversationView.PlayerStarted"/>).
        /// </summary>
        public bool PlayerStarted { get; init; }
        /// <summary>
        /// The dialogue root the conversation runs.
        /// </summary>
        public DialogueNode? Root;
        /// <summary>
        /// The NPC-side line on screen and who said it.
        /// </summary>
        public DialogueNode? Line;
        public LocText? LocalizedText;
        /// <summary>
        /// Who said <see cref="Line"/>.
        /// </summary>
        public CharacterId Speaker;
        /// <summary>
        /// The text of <see cref="Line"/> as shown.
        /// </summary>
        public string Text = "";
        /// <summary>
        /// The three interjectors the lines' speakers 1 to 3 name (none for an empty slot).
        /// </summary>
        public readonly CharacterId[] Interjectors = [CharacterId.None, CharacterId.None, CharacterId.None];
        /// <summary>
        /// The choices: a reply line, or <c>null</c> for <c>[...]</c> (continue <see cref="Line"/>) / <c>[Leave]</c> (when <see cref="Line"/> has no
        /// next).
        /// </summary>
        public readonly List<(DialogueNode? Reply, string Text, string? Shown)> Choices = [];
        /// <summary>
        /// The lines said so far, "name: text", for the window's log.
        /// </summary>
        public readonly List<string> Log = [];
        /// <summary>
        /// The conversation has ended (an effect or the last line); the caller closes it.
        /// </summary>
        public bool Ended;

        public Interaction? Interaction;

        public PlayerId? Actor;

        public int Faction = -1;

        public CharacterControl? Control;

        public ulong MembershipRevision, Revision;
    }

    /// <summary>
    /// Takes the Talk orders, the choices and ends of the open conversation, the character trade window, arrivals and dialogue events; then says
    /// bubbles a choice started and refreshes the view.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        foreach (var command in commands)
        {
            if (command is not (TalkOrder or DialogueCommand or ConfirmCharacterTrade or CloseCharacterTrade or AreaArrival or DialogueEvent)) continue;
            if (command is AreaArrival arrivalEvent)
            {
                if (command.Issuer is null) _arrival.Arrive(world, arrivalEvent);
                else if (world.CommandPlayer(command) is { } player
                    && world.Squads.Find(arrivalEvent.SquadId >= 0 ? arrivalEvent.SquadId : player.Squad) is { } squad
                    && squad.Faction == player.Faction && arrivalEvent.Leader == squad.Leader && world.MayOrder(command, squad.Leader)
                    && world.Characters.TryResolveNext(squad.Leader, out int leader)
                    && _data.BiomeGroupAt(new Vector2(world.Characters.Next[leader].Position.X, world.Characters.Next[leader].Position.Z)) == arrivalEvent.GroupId)
                    _arrival.Arrive(world, arrivalEvent);
                continue;
            }
            if (command is DialogueEvent scripted)
            {
                if (command.Issuer is not null) continue;
                if (scripted.Event == UnlockMyCageOrShackles && scripted.Dialogue is null) Freed(world, scripted.Npc, scripted.Target);
                if (scripted.Dialogue is { } rootId) { if (_dialogue.Node(rootId) is { IsRoot: true } root) StartBubbles(world, scripted.Npc, scripted.Target, root, scripted.Event); }
                else if (Settings.AmbientEvents) Fire(world, scripted.Npc, scripted.Target, scripted.Event);
                continue;
            }
            var actor = command.Issuer ?? PlayerId.Local;
            if (world.Players.Find(actor) is null) continue;
            var state = InteractionFor(actor);
            if (command is DialogueCommand scoped && (command.Issuer.HasValue != state.Attributed
                || command.Issuer is not null && scoped.SessionId == 0 || scoped.SessionId != 0 && scoped.SessionId != state.Id)) continue;
            if (command is not TalkOrder && !Valid(world, state)) { CloseForPlayer(world, actor); continue; }
            switch (command)
            {
                case TalkOrder talk:
                    if (!world.MayOrder(command, talk.Talker) || !world.Characters.TryResolveNext(talk.Talker, out int p)) break;
                    if (command.Issuer is not null && world.Players.ControlOf(talk.Target) is not null) break;
                    int faction = world.Characters.Cold(p)!.Faction;
                    if (command.Issuer is not null && (command.FactionGrantRevision == 0
                        || world.Players.Find(actor)!.MembershipRevision(faction) != command.FactionGrantRevision)) break;
                    if (!NpcAvailable(world, talk.Target, state)) { world.Post(actor, "This character is busy."); break; }
                    End(world, state, followups: false);
                    CancelApproach(world, state);
                    state.Trade = null; state.TradeView = null;
                    state.Id = _nextInteraction = checked(_nextInteraction + 1);
                    state.Attributed = command.Issuer is not null;
                    state.Control = state.Attributed ? world.Players.ControlFor(state.Actor, talk.Talker) : null;
                    state.MembershipRevision = command.FactionGrantRevision;
                    state.Faction = faction;
                    world.SystemOf<Trading.TradeSystem>()?.CloseForPlayer(world, actor);
                    StartApproach(world, talk, state);
                    break;
                case DialogueChoice choice when state.Open is { } conversation:
                    if (command.Issuer is not null && choice.ChoiceRevision != conversation.Revision
                        || command.Issuer is null && choice.ChoiceRevision != 0 && choice.ChoiceRevision != conversation.Revision) break;
                    Choose(world, conversation, choice.Index);
                    if (conversation.Ended) End(world, state);
                    break;
                case EndConversation:
                    state.Handoff = state.View;
                    End(world, state, followups: false);
                    CancelApproach(world, state);
                    break;
                case ConfirmCharacterTrade confirm:
                    ConfirmTrade(world, state, confirm);
                    break;
                case CloseCharacterTrade close:
                    if (state.Trade is { } trade && command.Issuer == trade.Context.Actor
                        && (command.Issuer is null && close.TradeId == 0 || trade.Id == close.TradeId)) { state.Trade = null; state.TradeView = null; }
                    break;
                case AreaArrival arrival:
                    _arrival.Arrive(world, arrival);
                    break;
                case DialogueEvent e:
                    if (e.Event == UnlockMyCageOrShackles && e.Dialogue is null) Freed(world, e.Npc, e.Target);
                    if (e.Dialogue is { } id)
                    {
                        if (_dialogue.Node(id) is { IsRoot: true } root) StartBubbles(world, e.Npc, e.Target, root, e.Event);
                    }
                    else if (Settings.AmbientEvents) FireQueued(world, ThanksCutIn(world, e));

                    if (e.ResetsPlan && world.Characters.TryResolveNext(e.Npc, out int reset))
                        PlayerOrders.Wipe(world, reset, world.Characters.Cold(reset)!, "dialogue_reset");
                    break;
            }
        }
        if (_bubbles.Count > 0) StepBubbles(world);
        RefreshView(world);
    }

    /// <summary>
    /// <see cref="World.FreedThanksFix"/>: a freed character's thanks (event 13) goes through the cut-in, which ends a conversation of its own still
    /// running (its last line on show after a talk) instead of dropping the event, as <c>FUN_140684990</c> does (#2060).
    /// </summary>
    static DialogueEvent ThanksCutIn(World world, DialogueEvent e) =>
        world.FreedThanksFix && e.Event == UnlockMyCageOrShackles ? e with { CutIn = true } : e;

    /// <summary>
    /// The slow-world step: the speech and trade window upkeep, the memory's ageing, the bubbles, the get-up events and the talk orders' act-outs
    /// (the player's talks, walk-ups, followers, stalkers; a talk's conversation opens in talk range). The sight events are
    /// <see cref="Perception.SightSystem"/>'s.
    /// </summary>
    public void SlowWorld(World world)
    {
        StepAreaArrivals(world);
        ExpireSpeech(world);
        foreach (var state in _interactions.Values.ToArray()) KeepCharacterTrade(world, state);
        Memory.Age(world);

        if (_bubbles.Count > 0) StepBubbles(world);
        if (Settings.AmbientEvents) SeeGettingUp(world);
        DropRunOutCooldowns(world);
        _starters.DropGone(world);
        foreach (var state in _interactions.Values.ToArray())
        {
            if (!Valid(world, state)) { CloseForPlayer(world, state.Actor); continue; }
            if (state.Open is { } c && (!Authorized(world, c) || !world.Characters.TryResolveNext(c.Player, out int player)
                || !Awake(world.Characters, player) || !world.Characters.TryResolveNext(c.Npc, out int npc)
                || !Talkable(world.Characters, npc))) End(world, state, followups: false);
        }
        _orders.Step(world);
        RefreshView(world);
    }

    /// <summary>
    /// Gives a Talk order: a player character gets order 12 on an awake NPC through its queue (<see cref="PlayerOrders.Give"/>, the queue cleared
    /// unless <see cref="OrderCommand.Queued"/>); the order check (<c>FUN_1405d1940</c>, before the giver's clear) refuses a dumb talker, and a
    /// hostile NPC without a pending interrupt, prison hold, diplomat status or state-1 slavery is attacked instead.
    /// </summary>
    void StartApproach(World world, TalkOrder order, Interaction state)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(order.Talker, out int p) || table.Cold(p) is not { IsPlayer: true } pc
            || !table.TryResolveNext(order.Target, out int n) || table.Cold(n) is not { IsPlayer: false } nc || !Talkable(table, n)) return;
        if (_data.Db.Find(pc.RecordId)?.GetBool("dumb") == true)
        {
            var context = Context(world, new Conversation { Npc = order.Target, Player = order.Talker, Event = DialogueEvents.PlayerTalkToMe }, state);
            Post(world, context, LocText.Tr("{1} can't talk to people", world.ShownNameLoc(pc, ShownPlace.Notice)));
            return;
        }
        if (!Talkable(table, n) || SleepsThrough(table, n, DialogueEvents.PlayerTalkToMe)) return;
        // A campaign member with a pending interrupt (its negotiation), a caged NPC (#737), a diplomat (such as a Pacifier) and a state-1 slave talk
        // even when their faction is hostile (FUN_1407fb410, docs/game/ui-input.md "Quick right click on a character").
        bool hostile = _data.Relations.Contains(nc.Faction) && _data.Relations.Contains(pc.Faction) && _data.Relations.IsHostile(nc.Faction, pc.Faction);
        if (hostile && !HostileTalkExempt(nc) && !HasInterrupt(order.Target, state.Attributed ? state.Actor : null, state.Faction))
        {
            if (state.Attributed) { world.Post(state.Actor, "This character will not talk right now."); return; }
            var context = Context(world, new Conversation { Npc = order.Target, Player = order.Talker, Event = DialogueEvents.PlayerTalkToMe }, state);
            DeferPlayer(world, context, new Combat.AttackOrder([order.Talker], order.Target)
            {
                Tick = world.Tick + 1, Cause = "talking to a hostile character",
            });
            return;
        }
        var entry = world.BindOrder(order, new OrderEntry(Data.Gameplay.Ai.TaskType.PlayerTalkTo, _orders) { Target = order.Target });
        if (PlayerOrders.Give(world, p, entry, order.Queued).Verdict == OrderVerdict.Gone) return;
        state.Talker = order.Talker;
        state.Target = order.Target;
    }

    /// <summary>
    /// The talk distance beyond the target's radius while walking (7 x 3, <c>AI::isWithinChoppingRange</c> for a character, docs/game/dialogue.md
    /// "Player conversation").
    /// </summary>
    public const float TalkReach = 21;
    /// <summary>
    /// The reach that replaces <see cref="TalkReach"/> for a shopkeeper at its counter while <see cref="World.CounterTalk"/> is on (Meitou): the
    /// customer talks from the counter's front instead of walking round behind it (docs/game/dialogue.md "Player conversation", counter reach).
    /// </summary>
    public const float CounterTalkReach = 31;
    /// <summary>
    /// The largest height difference to talk across (the original's on the same floor; engine choice, the sim has no floors here).
    /// </summary>
    public const float TalkHeight = 35;

    /// <summary>
    /// Whether <paramref name="talker"/> is near enough <paramref name="target"/> to talk: X/Z within the target's scaled radius (footprint x body
    /// scale) + <see cref="TalkReach"/> while walking (<see cref="CounterTalkReach"/> for a shopkeeper standing at its counter,
    /// <see cref="CounterReach"/>), or twice <see cref="TalkReach"/> once the talker has stopped, and within <see cref="TalkHeight"/> in height.
    /// </summary>
    internal static bool InTalkRange(World world, int talker, int target)
    {
        var table = world.Characters;
        var (a, b) = (table.Next[talker].Position, table.Next[target].Position);
        bool stopped = (table.Next[talker].Flags & (ushort)MoveFlags.AnyPath) == 0;
        float stride = stopped ? TalkReach * 2
            : CounterReach(world, target) ? CounterTalkReach
            : TalkReach;
        float reach = Combat.CombatSteering.Radius(table.Cold(target)) + stride;
        return Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z)) < reach && MathF.Abs(a.Y - b.Y) < TalkHeight;
    }

    /// <summary>
    /// Whether the character in <paramref name="target"/> is talked to across a shop counter: <see cref="World.CounterTalk"/> is on, it is not
    /// walking, and its AI goal is standing at a shopkeeper node (row 20, the node behind the counter).
    /// </summary>
    static bool CounterReach(World world, int target) =>
        world.CounterTalk
        && (world.Characters.Next[target].Flags & (ushort)MoveFlags.AnyPath) == 0
        && world.Characters.Cold(target)?.Ai?.Goal?.Task.Type == Data.Gameplay.Ai.TaskType.StandAtShopkeeperNode;

    /// <summary>
    /// Whether the character is alive, not imprisoned and not incapacitated.
    /// </summary>
    internal static bool Awake(CharacterTable table, int slot) =>
        table.Current[slot].Alive && table.Cold(slot) is { IsImprisoned: false } c && c.Medical?.Incapacitated != true;

    /// <summary>
    /// Whether a Talk order's target can be talked to: alive and not incapacitated, a caged one too (the order check <c>FUN_1405d1940</c> and the
    /// conversation start <c>FUN_140684320</c> test no imprisonment; Recruitable Prisoners' cage dialogue, #737).
    /// </summary>
    internal static bool Talkable(CharacterTable table, int slot) =>
        table.Next[slot].Alive && table.Cold(slot) is { } c && c.Medical?.Incapacitated != true;

    /// <summary>
    /// The events an asleep owner still fires, by bit (the mask <c>DAT_141eeaecc</c> of <c>FUN_140684990</c>, which shifts by the event's low five
    /// bits): 11, 23, 24, 25 and those 32 above them.
    /// </summary>
    const uint AsleepEvents = 0x03800800;

    /// <summary>
    /// Whether <paramref name="ev"/> is refused because its owner sleeps (<see cref="Carrying.CarrySystem.Asleep"/>): the original fires nothing
    /// at a sleeper but <see cref="AsleepEvents"/>, so a shopkeeper in bed neither greets nor answers a Talk (docs/game/dialogue.md "Firing an
    /// event").
    /// </summary>
    internal static bool SleepsThrough(CharacterTable table, int slot, int ev) =>
        (AsleepEvents >> (ev & 31) & 1) == 0 && Carrying.CarrySystem.Asleep(table, slot);

    /// <summary>
    /// A player conversation is open.
    /// </summary>
    internal bool InConversation => _interactions.Values.Any(s => s.Open is not null);

    /// <summary>
    /// Whether the open player conversation is with <paramref name="npc"/>.
    /// </summary>
    internal bool TalksWith(CharacterId npc) => _interactions.Values.Any(s => s.Open?.Npc == npc);

    /// <summary>
    /// The farthest the talking player character may be from the camera for a player conversation to start (<c>FUN_140684320</c>, constant 9216).
    /// </summary>
    public const float CameraReach = 9216;

    /// <summary>
    /// Whether the talker is more than <see cref="CameraReach"/> from the camera focus (no focus known: never; headless runs and tests have none).
    /// </summary>
    bool TooFarFromCamera(CharacterTable table, CharacterId talker) =>
        _population?.Focus is { } focus && table.TryResolveNext(talker, out int p) && Vector3.Distance(table.Next[p].Position, focus) > CameraReach;

    /// <summary>
    /// Event 1 without a pending interrupt is refused when its target, the talker, is in a campaign of its faction (<c>FUN_140684990</c> asks
    /// <c>FUN_1409c4b90</c> of the talker, not of the NPC; docs/game/dialogue.md "Firing an event").
    /// </summary>
    bool TalkerInCampaign(World world, CharacterId npc, CharacterId talker, int ev) =>
        ev == DialogueEvents.PlayerTalkToMe && !_interrupts.ContainsKey(npc)
        && world.Characters.TryResolveNext(talker, out int t) && world.Characters.Cold(t) is { } tc
        && CharacterFacts.Campaign(world, tc) is not null;

    /// <summary>
    /// Fires <paramref name="ev"/> at <paramref name="npc"/> with <paramref name="player"/> as its target and opens the conversation
    /// (docs/game/dialogue.md "Player conversation"); <paramref name="playerStarted"/>: a player character's talk order opens it.
    /// </summary>
    internal void Start(World world, CharacterId npc, CharacterId player, int ev, bool quiet = false, Interaction? state = null, bool playerStarted = false)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(npc, out int n) || table.Cold(n) is not { } nc) return;
        string pair = $"{EventLog.Who(world, npc)} with {EventLog.Who(world, player)}, {DialogueLog.Event(ev)}";
        if (SleepsThrough(table, n, ev))
        {
            world.DialogueLines.Line(world, "talk", $"{pair}: not opened, asleep");
            return;
        }
        if (world.Players.RequiresExplicitControl && world.Players.ControlOf(player) is null) return;
        if (!world.Players.RequiresExplicitControl && ev == DialogueEvents.PlayerTalkToMe && TooFarFromCamera(table, player))
        {
            world.DialogueLines.Line(world, "talk", $"{pair}: not opened, the talker is too far from the camera");
            return;
        }
        if (StarterRefuses(world, npc, ev))
        {
            world.DialogueLines.Line(world, "talk", $"{pair}: not opened, the starter of its last conversation still talks");
            return;
        }
        if (TalkerInCampaign(world, npc, player, ev))
        {
            world.DialogueLines.Line(world, "talk", $"{pair}: not opened, the talker is in a campaign");
            return;
        }

        bool supplied = state is not null;
        state ??= InteractionFor(world.Players.ControlOf(player)?.Player ?? PlayerId.Local);
        if (!NpcAvailable(world, npc, state) || state.Open is not null) return;
        if (!supplied || state.Id == 0) state.Id = _nextInteraction = checked(_nextInteraction + 1);
        var c = Context(world, new Conversation { Npc = npc, Player = player, Event = ev, PlayerStarted = playerStarted }, supplied ? state : null);
        c.Interaction = state;
        state.Attributed = c.Actor is not null;
        state.Control = c.Control;
        state.Faction = c.Faction;
        state.MembershipRevision = c.MembershipRevision;
        bool interrupted = TakeInterrupt(npc, c.Actor, c.Faction, out var pending) && _dialogue.Node(pending) is { IsRoot: true };
        IReadOnlyList<DialogueNode> roots = interrupted ? [_dialogue.Node(pending)!] : SetOf(world, n).For(ev);
        string from = pending is null ? $"{roots.Count} root(s) of the event" : $"pending interrupt {pending}";
        var picked = Pick(world, c, roots);
        if (picked is not { } p)
        {
            world.DialogueLines.Line(world, "talk", $"{pair}: nothing to say (from {from})");
            if (!quiet) Post(world, c, $"{world.ShownName(nc, ShownPlace.Notice)} has nothing to say.");
            return;
        }

        if (Announcing(npc)) Deliver(world, npc);   // the talk cuts an announcement short: it counts as delivered (FUN_140684320)
        DropBubbles(npc);   // the conversation takes over the NPC's dialogue state: a chain it was saying does not go on after (#707)
        _starters.Started(npc, player);
        world.DialogueLines.Line(world, "talk", $"{pair}: conversation opens with {DialogueLog.Node(p.Root ?? p.Line)} (from {from})");
        state.Open = c;
        FaceOnce(world, n, player);
        c.Root = p.Root;

        // A Talk's opening line is picked before the start, which sets the talker as the target before saying it (FUN_140684990, FUN_140684320,
        // Verified): a squad search during the pick moves nothing. A pending interrupt's line is picked inside the start, after that reset.
        if (!interrupted) c.Player = player;

        if (IsNpcSide(p.Line.Speaker)) Say(world, c, p.Line, p.Speaker, p.Through);
        else Offer(world, c, p.Root ?? p.Line);
        // Reply-list target searches do not move the initial conversation away from its authorized talker.
        if (c.Ended) End(world, state);
        else c.Player = player;
    }

    /// <summary>
    /// A conversation's start turns its owner once to face the other party (<c>FUN_140684320</c> for the player's, <c>FUN_140683f90</c> for a
    /// bubble's: the owner's mover, Dialogue <c>+0x180</c>, <b>Verified</b>), unless the owner is down or carried (<c>FUN_1407d1440</c>) or talks to
    /// itself; nobody is stopped and the other party is not turned.
    /// </summary>
    static void FaceOnce(World world, int owner, CharacterId other)
    {
        var table = world.Characters;
        if (table.Cold(owner) is not { CarriedBy.IsNone: true } oc || oc.Medical is { Incapacitated: true }) return;
        if (!table.TryResolveNext(other, out int o) || o == owner) return;

        DialogueOrders.Face(table, owner, table.Next[o].Position);
    }

    /// <summary>
    /// The character's dialogue (its record, its squad's template and its role, docs/game/dialogue.md "Who has which dialogue").
    /// </summary>
    internal DialogueSet SetOf(World world, int slot)
    {
        var cold = world.Characters.Cold(slot)!;
        var squad = cold.SquadId >= 0 ? world.Squads.Find(cold.SquadId) : null;
        bool animal = cold.Fighter?.IsAnimal ?? cold.Appearance?.Animal is not null;
        string? playerFaction = _data.Relations.Contains(cold.Faction) ? _data.FactionTemplate(cold.Faction) : null;
        return _dialogue.SetFor(cold.RecordId, squad?.TemplateId, squad is not null && squad.Leader == world.Characters.IdOf(slot),
            cold.IsPlayer, animal, playerFaction);
    }

    /// <summary>
    /// Whether the character's dialogue has a line for one of the sight events (<see cref="DialogueEvents.Sight"/>): the original's Dialogue
    /// <c>+0x28</c> flag, without which its sight pass reacts to nobody it sees (docs/game/dialogue.md "Sight").
    /// </summary>
    public bool HasSightLines(World world, int slot)
    {
        var set = SetOf(world, slot);

        foreach (int ev in DialogueEvents.Sight)
            if (set.For(ev).Count > 0) return true;

        return false;
    }

    /// <summary>
    /// Whether the NPC's record or dialogue identifies it as a trader.
    /// </summary>
    public bool IsTrader(World world, int slot) => world.Characters.Cold(slot) is { IsPlayer: false } cold
        && (_data.Db.Find(cold.RecordId)?.GetBool("is trader") == true || SetOf(world, slot).Trades);

    /// <summary>
    /// The character offers Trade: its squad has a shop, or has no home building and a template with <c>vendors</c> (a Caravan, stocked at its first
    /// trade), and its record says <c>is trader</c> or its dialogue reaches a Trade line (docs/game/economy.md "Who trades"); the guards and other
    /// members of a trader squad do not, nor does a trader held in a cage (engine choice).
    /// </summary>
    public bool Trades(World world, int slot) =>
        world.Characters.Cold(slot) is { IsPlayer: false, IsImprisoned: false, SquadId: >= 0 } cold && world.Squads.Find(cold.SquadId) is { } squad
        && (squad.Shop is not null || squad.HomeBuilding is null && _data.Db.Find(squad.TemplateId)?.ReferenceCount("vendors") > 0)
        && IsTrader(world, slot);

    /// <inheritdoc/>
    public bool CanTalk(World world, int slot, CharacterId? talker = null)
    {
        if (world.Characters.Cold(slot) is not { IsPlayer: false } target || !Talkable(world.Characters, slot) ||
            talker is { } speaking && (!world.Characters.TryResolveNext(speaking, out int speakerSlot) || !Awake(world.Characters, speakerSlot))) return false;
        if (SleepsThrough(world.Characters, slot, DialogueEvents.PlayerTalkToMe)) return false;
        var npc = world.Characters.IdOf(slot);
        if (world.Players.RequiresExplicitControl && world.Players.ControlOf(npc) is not null) return false;
        var grant = talker is { } who ? world.Players.ControlOf(who) : null;
        PlayerId? actor = grant?.Player;
        if (world.Players.RequiresExplicitControl && talker is not null && actor is null) return false;
        if (actor is { } owner && (IsServingOther(npc, owner) || world.SystemOf<Trading.TradeSystem>()?.IsServingOther(npc, owner) == true)) return false;
        if (HasInterrupt(npc, actor, grant?.Faction)) return true;
        int npcFaction = target.Faction;
        bool hostile = grant is { } controlled && _data.Relations.Contains(npcFaction) && _data.Relations.Contains(controlled.Faction)
            && _data.Relations.IsHostile(npcFaction, controlled.Faction);
        if (hostile && !HostileTalkExempt(target)) return false;
        var roots = SetOf(world, slot).For(DialogueEvents.PlayerTalkToMe);
        if (roots.Count == 0) return false;
        if (talker is not { } player) return true;
        // A dry run of Start's pick (it rolls dice and memoizes permanent chances: both put back), so the menu never offers a Talk that ends in "has
        // nothing to say".
        var (savedRolls, known) = (_rolls, _permanent.Keys.ToList());
        try
        {
            return Pick(world, Context(world,
            new Conversation { Npc = npc, Player = player, Event = DialogueEvents.PlayerTalkToMe, DryRun = true }), roots) is not null;
        }
        finally
        {
            _rolls = savedRolls;
            foreach (var key in _permanent.Keys.Except(known).ToList()) _permanent.Remove(key);
        }
    }

    /// <summary>
    /// Whether Meitou's Trade order may open the trade with the trader in <paramref name="slot"/> for <paramref name="talker"/> at once. The
    /// original trades only through a dialogue line with the Trade effect (docs/game/economy.md "Who trades"), so a trader whose dialogue has such
    /// lines opens the trade only when the line a talk would open with (a dry run of <see cref="Start"/>'s pick) leads to one: the shopkeepers'
    /// "I ain't trading with no thief!" (DC 23 STOLE_FROM_ME on the talker) has none, so a thief gets that conversation instead (#1506). A trader
    /// without Trade lines (<c>is trader</c>, a code mod's shop) or with nothing to say opens it.
    /// </summary>
    internal bool OpensTrade(World world, int slot, CharacterId talker)
    {
        var set = SetOf(world, slot);
        if (!set.Trades) return true;

        var npc = world.Characters.IdOf(slot);
        var roots = set.For(DialogueEvents.PlayerTalkToMe);
        var (savedRolls, known) = (_rolls, _permanent.Keys.ToList());
        var picked = Pick(world, new Conversation { Npc = npc, Player = talker, Event = DialogueEvents.PlayerTalkToMe, DryRun = true }, roots);
        _rolls = savedRolls;
        foreach (var key in _permanent.Keys.Except(known).ToList()) _permanent.Remove(key);

        return picked is not { } p || LeadsToTrade(p.Line, []);
    }

    /// <summary>
    /// Whether <paramref name="node"/> or a line under it has the Trade effect (conditions of the lines below not checked, as
    /// <see cref="DialogueSet.Trades"/>).
    /// </summary>
    static bool LeadsToTrade(DialogueNode node, HashSet<DialogueNode> seen) =>
        seen.Add(node) && (node.Effects.Any(e => e.Action == DialogueActions.Trade) || node.Children.Any(n => LeadsToTrade(n, seen)));

    /// <summary>
    /// Whether an NPC may still be talked to when its faction is hostile: a caged prisoner (#737), a diplomat (such as a Pacifier) or a state-1 slave.
    /// </summary>
    static bool HostileTalkExempt(CharacterCold npc) =>
        npc.IsImprisoned || npc.NpcClass == Data.Gameplay.FundamentalType.Diplomat || npc.SlaveState == 1;

    /// <summary>
    /// Whether <paramref name="t"/> is a speaker on the NPC's side (itself, an interjector or its whole squad).
    /// </summary>
    static bool IsNpcSide(Talker t) => t is Talker.Me or Talker.Interjector1 or Talker.Interjector2 or Talker.Interjector3 or Talker.WholeSquad;

    /// <summary>
    /// The NPC side says <paramref name="line"/> (docs/game/dialogue.md "Saying a line"): a text, marked used with the interjection nodes
    /// <paramref name="through"/> its pick went through, its effects at once, then the choices.
    /// </summary>
    void Say(World world, Conversation c, DialogueNode line, CharacterId speaker, IReadOnlyList<DialogueNode> through)
    {
        if (line.Children.Count == 0)
        {
            SayAsBubble(world, c, line, speaker, through);
            return;
        }

        c.Line = line;
        c.Speaker = speaker;
        MarkUsed(world, c, line, through);
        var (said, shown) = Line(world, c, line, speaker, speaker, c.Player);
        string cost = MoneySuffix(line);
        string text = said + cost;
        c.Text = shown + cost;
        string name = world.ShownName(speaker, ShownPlace.Dialogue);
        c.Log.Add($"{name}: {c.Text}");
        LogLine(world, c, speaker, name, c.Text, false);
        world.DialogueLines.Line(world, "say", $"{EventLog.Who(world, speaker)} to {EventLog.Who(world, c.Player)}: \"{text}\" "
            + $"(line {DialogueLog.Node(line)}{DialogueLog.Effects(line)})");
        RunEffectsAndNotify(world, c, line, speaker, speaker, c.Text, isBubble: false);
        if (c.Ended) return;
        Offer(world, c, line);
    }

    /// <summary>
    /// A player conversation's NPC line with no children (<c>FUN_1406839a0</c>, <b>Verified</b>): the conversation ends and the line is said as a
    /// bubble (<c>FUN_140683910</c>: its text and bubble, then its effects), never shown in the window.
    /// </summary>
    void SayAsBubble(World world, Conversation c, DialogueNode line, CharacterId speaker, IReadOnlyList<DialogueNode> through)
    {
        c.Ended = true;
        if (!world.Characters.TryResolveNext(speaker, out int n)) return;

        SayBubble(world, new Bubble(c, line, world.Tick, speaker) { Through = through }, n);
    }

    /// <summary>
    /// The choices after <paramref name="line"/> (docs/game/dialogue.md "Choices"): the passing children in order; an NPC-side one makes a single
    /// <c>[...]</c>.
    /// </summary>
    void Offer(World world, Conversation c, DialogueNode line)
    {
        c.Revision++;
        c.Choices.Clear();
        foreach (var child in line.Children)
        {
            if (!SpeakerOf(world, c, child, out var speaker)) continue;
            var me = IsNpcSide(child.Speaker) ? speaker : c.Npc;
            if (!Check(world, c, child, me, c.Player)) continue;
            if (IsNpcSide(child.Speaker))
            {
                c.Choices.Clear();
                c.Choices.Add((null, "[...]", null));
                return;
            }
            var (said, shown) = Line(world, c, child, c.Player, c.Player, c.Npc);
            string cost = MoneySuffix(child);
            // a choice with no text and no cost is never offered (FUN_140680130); the button shows the mods' text
            if ((said + cost).Length > 0) c.Choices.Add((child, said + cost, shown + cost));
        }
        if (c.Choices.Count == 0) c.Choices.Add((null, LeaveChoice, null));
    }

    /// <summary>
    /// Answers choice <paramref name="index"/> of <paramref name="c"/>: a bail list's pick, a reply said and its next line, or <c>[...]</c>
    /// and <c>[Leave]</c>.
    /// </summary>
    void Choose(World world, Conversation c, int index)
    {
        if ((uint)index >= (uint)c.Choices.Count || !Authorized(world, c)) return;
        c.Revision++;
        if (c.Interaction?.BailList is not null)
        {
            ChooseBail(world, c, index);
            return;
        }
        var (reply, text, chosen) = c.Choices[index];
        bool leave = reply is null && text == LeaveChoice;
        if (world.DialogueChoiceObservers.Picked(world, c.Player, c.Npc, reply?.Record.StringId ?? "", text, index, leave))
        {
            c.Ended = true;
            return;
        }
        DialogueNode? from = c.Line;
        if (reply is not null)
        {
            if (!PrepareEffects(world, c, reply, c.Npc)) return;
            string name = world.ShownName(c.Player, ShownPlace.Dialogue);
            string spoken = chosen ?? text;
            c.Log.Add($"{name}: {spoken}");
            LogLine(world, c, c.Player, name.Length > 0 ? name : "Player", spoken, true);
            world.DialogueLines.Line(world, "reply", $"{EventLog.Who(world, c.Player)} to {EventLog.Who(world, c.Npc)}: \"{text}\" "
                + $"(line {DialogueLog.Node(reply)}{DialogueLog.Effects(reply)})");
            MarkUsed(world, c, reply, []);
            RunEffectsAndNotify(world, c, reply, c.Npc, c.Player, spoken, isBubble: false);
            if (c.Ended) return;
            from = reply;
        }
        else if (text == LeaveChoice || from is null)
        {
            c.Ended = true;
            return;
        }
        var next = Pick(world, c, from.Children);
        if (next is not { } p)
        {
            c.Ended = true;
            return;
        }
        if (IsNpcSide(p.Line.Speaker)) Say(world, c, p.Line, p.Speaker, p.Through);
        else
        {
            c.Choices.Clear();
            var (said, shown) = Line(world, c, p.Line, c.Player, c.Player, c.Npc);
            string cost = MoneySuffix(p.Line);
            if ((said + cost).Length == 0) c.Ended = true;   // nothing to offer: the conversation ends
            else c.Choices.Add((p.Line, said + cost, shown + cost));
        }
    }

    /// <summary>
    /// Ends the open conversation (<c>FUN_140674830</c>): the event counter and its time, the speaker squad's memory of the partner; nobody's AI is
    /// reset.
    /// </summary>
    void End(World world, Interaction state, bool followups = true)
    {
        if (state.Open is not { } c) return;
        state.Open = null;
        _starters.Ended(c.Npc);
        world.DialogueLines.Line(world, "talk", $"{EventLog.Who(world, c.Npc)} with {EventLog.Who(world, c.Player)}: conversation ends");
        state.View = null;

        // the bail list closing: the conversation was counted already
        if (state.BailList is not null)
        {
            state.BailList = null; state.BailAfter = null; state.TradeAfter = null;
            return;
        }
        var key = (c.Npc, c.Event);
        var (count, _) = _counters.GetValueOrDefault(key);
        _counters[key] = (count + 1, world.GameHours);
        // A player conversation (event 1) leaves the speaker's squad remembering the partner (FUN_140674830; other events do not).
        if (c.Event == DialogueEvents.PlayerTalkToMe && world.Characters.TryResolveNext(c.Npc, out int n)
            && world.Characters.Cold(n) is { SquadId: >= 0 } nc)
            Memory.Remember(world, nc.SquadId, c.Player, MemoryTag.None);
        if (followups)
        {
            OpenBail(world, state);
            _characterTrading.OpenCharacterTrade(world, state);
        }
        else { state.BailAfter = null; state.TradeAfter = null; }
    }

    /// <summary>
    /// Marks <paramref name="line"/>, the interjection nodes <paramref name="through"/> its pick went through and the conversation's root used at
    /// this game hour (the original's stamp walks the line's parent chain, <c>FUN_140671770</c>, and an interjection node is a parent:
    /// docs/game/dialogue.md "Last use"). Without the nodes a once-only interjection, such as the bar patrons' Twomoon story, was told again
    /// whenever its root's own limit ran out (#1695).
    /// </summary>
    void MarkUsed(World world, Conversation c, DialogueNode line, IReadOnlyList<DialogueNode> through)
    {
        _lastUse[line.StringId] = world.GameHours;
        foreach (var node in through) _lastUse[node.StringId] = world.GameHours;
        if (c.Root is { } root) _lastUse[root.StringId] = world.GameHours;
    }

    /// <summary>
    /// The game hour each line, root and word swap was last used, by its string id (saved by <see cref="Saving.LineUseSave"/>).
    /// </summary>
    internal IReadOnlyDictionary<string, double> LastUses => _lastUse;

    /// <summary>
    /// Sets the game hour <paramref name="id"/> was last used (a load's <see cref="Saving.LineUseSave"/>).
    /// </summary>
    internal void SetLastUse(string id, double hours) => _lastUse[id] = hours;

    /// <summary>
    /// The next dialogue roll of <paramref name="who"/>'s (counted by <see cref="_rolls"/>).
    /// </summary>
    ulong NextRoll(World world, CharacterId who) => Rng.Hash(world.Seed, Rng.Key(who), RngPurpose.Dialogue, _rolls++);

    /// <summary>
    /// One of the line's texts: none, its only one, or a roll's pick.
    /// </summary>
    string PickText(World world, CharacterId who, DialogueNode line) =>
        line.Texts.Count switch { 0 => "", 1 => line.Texts[0], var n => line.Texts[Rng.Int(NextRoll(world, who), n)] };

    /// <summary>
    /// The cost a line's text shows (<c>FUN_140675320</c>, for a said line and a choice button alike): " [c.N]" once for every DA_TAKE_MONEY effect,
    /// N its own val0 with thousands separators, in effect order. DA_GIVE_MONEY adds nothing.
    /// </summary>
    static string MoneySuffix(DialogueNode line)
    {
        var sb = new StringBuilder();
        foreach (var e in line.Effects)
            if (e.Action == DialogueActions.TakeMoney) sb.Append(" [c.").Append(e.Value.ToString("N0", CultureInfo.InvariantCulture)).Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// The character's name; empty when the id no longer resolves.
    /// </summary>
    string NameOf(World world, CharacterId id) => world.Characters.TryResolveNext(id, out int s) && world.Characters.Cold(s) is { } c ? c.Name : "";

    /// <summary>
    /// Rebuilds the published view of the open conversation and the character trade window.
    /// </summary>
    internal void RefreshView(World world)
    {
        foreach (var state in _interactions.Values)
        {
            RefreshCharacterTrade(world, state);
            if (state.Open is not { } c) { state.View = null; continue; }
            bool visible = c.Actor is null || world.Players.Find(c.Actor.Value)?.HasPermission(c.Faction, FactionPermission.ReadFunds) == true;
            string speaker = world.ShownName(c.Speaker.IsNone ? c.Npc : c.Speaker, ShownPlace.Dialogue);
            state.View = new ConversationView(c.Npc, c.Player, c.Speaker, speaker, world.ShownName(c.Player, ShownPlace.Dialogue), c.Text,
                [.. c.Choices.Select(Shown)], [.. c.Log], visible ? Funds(world, c)?.Money ?? 0 : 0)
            {
                SessionId = state.Id, ChoiceRevision = c.Revision, FundsVisible = visible, PlayerStarted = c.PlayerStarted,
                LeaveChoiceIndex = c.Choices.FindIndex(choice => choice.Reply is null && choice.Text == LeaveChoice),
                LocalizedText = c.LocalizedText
            };
        }
    }

    /// <summary>
    /// The engine's own choice that ends the conversation. The simulation keeps this English marker; only the published view shows it translated.
    /// </summary>
    public const string LeaveChoice = "[Leave]";

    /// <summary>
    /// A choice as the window shows it: the engine's [Leave] in the player's language; a reply's text is the data's own and stays as it is.
    /// </summary>
    static string Shown((DialogueNode? Reply, string Text, string? Shown) choice) =>
        choice.Shown ?? (choice.Reply is null && choice.Text == LeaveChoice ? Loc.Tr(LeaveChoice) : choice.Text);

    /// <inheritdoc/>
    public ConversationView? PublishConversation() => Local.View;
    /// <inheritdoc/>
    public DialogueRequest? PublishRequest() => Local.Request;
    /// <inheritdoc/>
    public CharacterTradeView? PublishCharacterTrade() => Local.TradeView;
    /// <inheritdoc/>
    public CameraCut? PublishCut() => _cuts.Published;

    /// <summary>
    /// EV_BOUGHT_ME_FROM_SLAVERY.
    /// </summary>
    internal const int BoughtMeFromSlavery = 51;

    /// <summary>
    /// The end of the animal buying confirm (<c>FUN_1406aac20</c> -> <c>FUN_1406e32f0</c>, <b>Verified</b>): the character editor opens in mode 1 on
    /// the animals that were bought, after the money is taken, and not at all when none was. The host acts on the request (it names them: the
    /// editor's animal page, <see cref="Editing.CharacterEditing"/>'s name-only edit).
    /// </summary>
    internal void OpenAnimalEditor(World world, Interaction state, CharacterTrade t, List<CharacterId> bought)
    {
        if (bought.Count == 0) return;
        var sessions = Editing.CharacterEditing.OpenAnimalSessions(world, t.Context.Actor, bought);
        if (sessions.Count == 0) return;
        state.Request = new DialogueRequest(++_requestId, DialogueRequestKind.AnimalEditor, bought[0], bought[0])
        { Characters = bought.ToArray(), EditSessions = sessions, EditSession = sessions.GetValueOrDefault(bought[0]) };
    }

    /// <summary>
    /// Adds the dialogue state (rolls, line uses, permanent rolls, counters, memories, followers, stalkers, interrupts, bubbles, cooldowns,
    /// approaches, downs, starters, the player's talks and the open conversation) to the world hash; nothing while all are empty.
    /// </summary>
    public void Hash(ref StateHasher hasher)
    {
        HashAreaArrivals(ref hasher);
        HashInteractions(ref hasher);
        var (open, talker, target) = (Local.Open, Local.Talker, Local.Target);
        if (_lastUse.Count == 0 && _permanent.Count == 0 && _counters.Count == 0 && Memory.IsEmpty && _interrupts.Count == 0
            && _playerInterrupts.Count == 0 && _bubbles.Count == 0 && _eventCooldown.Count == 0 && _npcApproaches.Count == 0
            && _down.Count == 0 && _starters.Count == 0 && _followers.Count == 0 && _stalkers.Count == 0
            && _delivered.Count == 0 && _talks.Count == 0 && open is null && talker.IsNone)
        {
            return;
        }
        hasher.Add(0x44696167);
        hasher.Add(_rolls);
        foreach (var (line, hours) in _lastUse)
        {
            hasher.Add(Rng.StableHash(line));
            hasher.Add(hours);
        }
        foreach (var ((who, line), passed) in _permanent)
        {
            hasher.Add(who);
            hasher.Add(Rng.StableHash(line));
            hasher.Add(passed);
        }
        foreach (var ((who, ev), (count, last)) in _counters)
        {
            hasher.Add(who);
            hasher.Add(ev);
            hasher.Add(count);
            hasher.Add(last);
        }
        Memory.Hash(ref hasher);
        _followers.Hash(ref hasher);
        _stalkers.Hash(ref hasher);
        foreach (var (who, line) in _interrupts)
        {
            hasher.Add(who);
            hasher.Add(Rng.StableHash(line));
        }
        foreach (var ((actor, npc), factions) in _playerInterrupts)
            foreach (var (faction, line) in factions)
            { hasher.Add(0x496E7450); hasher.Add(actor); hasher.Add(npc); hasher.Add(faction); hasher.Add(Rng.StableHash(line)); }
        foreach (var (who, town) in _delivered)
        {
            hasher.Add(who);
            hasher.Add(town.Site);
            hasher.Add(town.PlayerTown);
            hasher.Add(town.Nest);
        }
        foreach (var b in _bubbles)
        {
            hasher.Add(b.C.Npc);
            hasher.Add(Rng.StableHash(b.Line.StringId));
            hasher.Add(b.DueTick);
        }
        foreach (var ((npc, ev), until) in _eventCooldown)
        {
            hasher.Add(npc);
            hasher.Add(ev);
            hasher.Add(until);
        }
        _npcApproaches.Hash(ref hasher);
        foreach (var id in _down) hasher.Add(id);
        _starters.Hash(ref hasher);
        _talks.Hash(ref hasher);
        hasher.Add(talker);
        hasher.Add(target);
        if (open is { } c)
        {
            hasher.Add(c.Npc);
            hasher.Add(c.Player);
            hasher.Add(c.Line is { } l ? Rng.StableHash(l.StringId) : 0UL);
            hasher.Add(c.Choices.Count);
        }
    }

    public ConversationView? PublishConversation(PlayerId player) => _interactions.GetValueOrDefault(player.Value)?.View;
    public DialogueRequest? PublishRequest(PlayerId player) => _interactions.GetValueOrDefault(player.Value)?.Request;
    public CharacterTradeView? PublishCharacterTrade(PlayerId player) => _interactions.GetValueOrDefault(player.Value)?.TradeView;
    public (int Serial, bool Forget) ArrivalResultFor(PlayerId player) => _arrival.ArrivalResultFor(player);
    public AreaArrivalMemory[] CaptureAreaArrivals() => _arrival.CaptureAreaArrivals();
    public void RestoreAreaArrivals(IEnumerable<AreaArrivalMemory> memories) => _arrival.RestoreAreaArrivals(memories);
    void HashAreaArrivals(ref StateHasher hasher) => _arrival.HashAreaArrivals(ref hasher);
    void StepAreaArrivals(World world) => _arrival.StepAreaArrivals(world);
    void KeepCharacterTrade(World world, Interaction state) => _characterTrading.KeepCharacterTrade(world, state);
    void RefreshCharacterTrade(World world, Interaction state) => _characterTrading.RefreshCharacterTrade(world, state);
    void ConfirmTrade(World world, Interaction state, ConfirmCharacterTrade command) => _characterTrading.ConfirmTrade(world, state, command);
}

public abstract record DialogueCommand : SimCommand
{
    public ulong SessionId { get; init; }
    public ulong ChoiceRevision { get; init; }
}
