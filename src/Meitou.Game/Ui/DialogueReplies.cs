using Meitou.Simulation;
using Meitou.Simulation.Dialogue;

namespace Meitou.Game.Ui;

/// <summary>
/// A player reply an extension adds to a conversation (<see cref="UiRegistration.AddDialogueReplies"/>): its text, shown after the game's own
/// choices, and what choosing it does (on the host's thread; it changes the world only by queueing commands, and may open the mod's own window).
/// </summary>
public sealed record UiDialogueReply(string Text, Action Press)
{
    /// <summary>
    /// Places this reply immediately before the native Leave choice, or after native choices if there is no Leave.
    /// </summary>
    public bool BeforeLeave { get; init; }
}

/// <summary>
/// What an extension's dialogue replies get: the open conversation as the window shows it, the NPC talked to and the player's character (their
/// snapshots: record, faction, name; null when not in the snapshot), who says the current line, the snapshot, the tick and the command queue.
/// </summary>
public sealed class UiDialogueContext(ConversationView conversation, WorldSnapshot snapshot, Func<long> tick, Action<SimCommand> enqueue)
{
    /// <summary>
    /// The conversation: its NPC, player and speaker ids, the line, the game's choices and the log.
    /// </summary>
    public ConversationView Conversation { get; } = conversation;

    /// <summary>
    /// The NPC the player talks to (<see cref="CharacterSnapshot.RecordId"/>, <see cref="CharacterSnapshot.Faction"/>); null when not shown.
    /// </summary>
    public CharacterSnapshot? Npc { get; } = Find(snapshot, conversation.Npc);

    /// <summary>
    /// The player's character in the conversation; null when not shown.
    /// </summary>
    public CharacterSnapshot? Player { get; } = Find(snapshot, conversation.Player);

    /// <summary>
    /// Who says the current line (the NPC, or an interjector); null when not shown.
    /// </summary>
    public CharacterSnapshot? Speaker { get; } = Find(snapshot, conversation.Speaker.IsNone ? conversation.Npc : conversation.Speaker);

    /// <summary>
    /// The snapshot the window is laid out from (the one on screen).
    /// </summary>
    public WorldSnapshot Snapshot { get; } = snapshot;

    /// <summary>
    /// The world's tick now, for a command's <see cref="SimCommand.Tick"/>.
    /// </summary>
    public long Tick => tick();

    /// <summary>
    /// Queues a command for the world.
    /// </summary>
    public void Enqueue(SimCommand command) => enqueue(command);

    /// <summary>
    /// Ends the conversation (queues <see cref="EndConversation"/>), as closing the window does.
    /// </summary>
    public void Leave() => enqueue(new EndConversation { Tick = tick(), SessionId = Conversation.SessionId });

    /// <summary>
    /// The snapshot of <paramref name="id"/>; null for none or one not in the snapshot.
    /// </summary>
    static CharacterSnapshot? Find(WorldSnapshot snapshot, CharacterId id) =>
        id.IsNone ? null : snapshot.Characters.FirstOrDefault(c => c.Id == id);
}

/// <summary>
/// The extensions' dialogue reply sources (docs/modding.md "Dialogue replies"), asked when a conversation's line or choices change.
/// </summary>
sealed class DialogueReplies
{
    /// <summary>
    /// The most replies the extensions together add to one line's choices.
    /// </summary>
    public const int MaxReplies = 4;

    /// <summary>
    /// The most characters a reply's text keeps.
    /// </summary>
    public const int MaxText = 200;

    /// <summary>
    /// Diagnostic texts for dialogue replies.
    /// </summary>
    static readonly UiHookDiagnostic RepliesDiagnostic = new("dialogue replies")
    {
        Invalid = static () => new InvalidOperationException("A dialogue reply needs a text and a press."),
        Cut = static () =>
            new InvalidOperationException($"A conversation holds {MaxReplies} replies of all extensions together; the rest are left out."),
    };

    /// <summary>
    /// The sources, with their owners, in registration order.
    /// </summary>
    readonly List<(string Owner, Func<UiDialogueContext, IEnumerable<UiDialogueReply>> Source)> _sources = [];

    /// <summary>
    /// The extensions whose replies were left out past <see cref="MaxReplies"/>, each reported once.
    /// </summary>
    readonly HashSet<(string Owner, string What)> _cut = [];

    /// <summary>
    /// Whether any extension adds replies.
    /// </summary>
    public bool Any => _sources.Count > 0;

    /// <summary>
    /// Adds <paramref name="owner"/>'s source.
    /// </summary>
    public void Add(string owner, Func<UiDialogueContext, IEnumerable<UiDialogueReply>> source) => _sources.Add((owner, source));

    /// <summary>
    /// Removes <paramref name="owner"/>'s sources.
    /// </summary>
    public void Remove(string owner) => _sources.RemoveAll(s => s.Owner == owner);

    /// <summary>
    /// The replies for <paramref name="context"/>, in registration order, at most <see cref="MaxReplies"/> of all sources together (a copy of the
    /// sources is walked). Texts are put on one line and cut to <see cref="MaxText"/>; presses are guarded by <paramref name="guard"/>. A source
    /// that throws, or gives a reply without a text or press, is reported once through <paramref name="report"/> and dropped; one whose replies pass
    /// the limit keeps those that fit, the rest left out and reported once.
    /// </summary>
    public IReadOnlyList<UiDialogueReply> For(UiDialogueContext context, CharacterPanelHooks.PressGuard guard, Action<UiDiagnostic>? report) =>
        UiHookSources.Collect(_sources, context, MaxReplies, RepliesDiagnostic,
            static r => r is not null && !string.IsNullOrWhiteSpace(r.Text) && r.Press is not null,
            (owner, r) => Shown(owner, r, guard), _cut, report);

    /// <summary>
    /// <paramref name="reply"/> as the window shows it: its text on one line and cut, its press guarded.
    /// </summary>
    internal static UiDialogueReply Shown(string owner, UiDialogueReply reply, CharacterPanelHooks.PressGuard guard, int maxText = MaxText)
    {
        string text = UiHost.Cut(reply.Text, maxText)
            .ReplaceLineEndings(" ")
            .Trim();
        return reply with { Text = text, Press = guard(owner, "dialogue reply " + text, reply.Press) };
    }
}

/// <summary>
/// A single-line conversation editor and its host-thread callbacks.
/// </summary>
public sealed record UiDialogueInput(string Text, Action<string> Change, Action<string> Submit)
{
    /// <summary>
    /// The maximum number of characters the player can enter.
    /// </summary>
    public int MaxLength { get; init; } = 250;
    /// <summary>
    /// Whether the editor requests focus on opening.
    /// </summary>
    public bool Focus { get; init; } = true;
    /// <summary>
    /// Whether the editor takes input.
    /// </summary>
    public bool Enabled { get; init; } = true;
    /// <summary>
    /// A status line below the editor.
    /// </summary>
    public string Hint { get; init; } = "";
}

/// <summary>
/// A non-modal conversation shown in the native panel.
/// </summary>
public sealed record UiDialoguePanel(CharacterId Npc, CharacterId Player, string NpcName, string PlayerName, string Text,
    IReadOnlyList<UiDialogueReply> Choices)
{
    /// <summary>
    /// Whether Text is a chronological transcript. The panel accepts up to 64 Ki characters and scrolls to the end when it changes.
    /// </summary>
    public bool IsTranscript { get; init; }
    /// <summary>
    /// The optional conversation editor.
    /// </summary>
    public UiDialogueInput? Input { get; init; }
    /// <summary>
    /// Receives a native reference dropped on either conversation panel.
    /// </summary>
    public Action<UiNativeReference>? OnNativeDrop { get; init; }
    /// <summary>
    /// Runs when the player closes the screen.
    /// </summary>
    public Action? OnClose { get; init; }
}

/// <summary>
/// The snapshot, UI frame and command queue available to a conversation provider.
/// </summary>
public sealed class UiDialoguePanelContext(WorldSnapshot snapshot, UiFrameContext frame, Func<long> tick, Action<SimCommand> enqueue)
{
    /// <summary>
    /// The world shown on screen.
    /// </summary>
    public WorldSnapshot Snapshot { get; } = snapshot;
    /// <summary>
    /// The current interface mode, viewport and extension views.
    /// </summary>
    public UiFrameContext Frame { get; } = frame;
    /// <summary>
    /// The current command tick.
    /// </summary>
    public long Tick => tick();
    /// <summary>
    /// Queues a command on the simulation thread.
    /// </summary>
    public void Enqueue(SimCommand command) => enqueue(command);
}

/// <summary>
/// Chooses the first extension supplying a valid conversation.
/// </summary>
sealed class DialoguePanels
{
    /// <summary>
    /// Caption limits for the transcript and choices.
    /// </summary>
    const int MaxText = 4000, MaxChoices = 12, MaxChoiceText = 240;

    /// <summary>
    /// The providers in registration order.
    /// </summary>
    readonly List<(string Owner, Func<UiDialoguePanelContext, UiDialoguePanel?> Provider)> _sources = [];

    /// <summary>
    /// Whether any extension supplies a panel.
    /// </summary>
    public bool Any => _sources.Count > 0;

    /// <summary>
    /// Appends an extension's provider.
    /// </summary>
    public void Add(string owner, Func<UiDialoguePanelContext, UiDialoguePanel?> provider) => _sources.Add((owner, provider));

    /// <summary>
    /// Removes an extension's providers.
    /// </summary>
    public void Remove(string owner) => _sources.RemoveAll(source => source.Owner == owner);

    /// <summary>
    /// Queries providers and guards the selected panel's callbacks.
    /// </summary>
    public UiDialoguePanel? For(UiDialoguePanelContext context, UiHost host)
    {
        foreach (var (owner, provider) in _sources.ToArray())
        {
            UiDialoguePanel? panel = null;
            host.GuardedPress(owner, "dialogue panel", () =>
            {
                if (provider(context) is not { Npc.IsNone: false, Player.IsNone: false } view) return;
                panel = view with
                {
                    Text = UiHost.Cut(view.Text, view.IsTranscript ? PlayerModViews.MaximumBytes : MaxText),
                    Choices = [.. view.Choices.Take(MaxChoices)
                        .Select(choice => DialogueReplies.Shown(owner, choice, host.GuardedPress, MaxChoiceText))],
                    Input = view.Input is not { } input ? null : input with
                    {
                        Change = host.GuardedAction(owner, "dialogue input", input.Change),
                        Submit = host.GuardedAction(owner, "dialogue submit", input.Submit),
                    },
                    OnNativeDrop = view.OnNativeDrop is { } drop ? host.GuardedAction(owner, "dialogue drop", drop) : null,
                    OnClose = view.OnClose is { } close ? host.GuardedPress(owner, "dialogue close", close) : null,
                };
            })();
            if (panel is not null) return panel;
        }

        return null;
    }
}
