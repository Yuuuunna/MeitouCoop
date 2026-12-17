using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Host.Input;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;

namespace Meitou.Game.Ui;

/// <summary>
/// Conversations (docs/game/dialogue.md "UI", docs/simulation.md "Dialogue"), the same in both UI modes: while the world publishes a conversation the
/// original's conversation panel (<c>Kenshi_ConversationPanel</c>) is open, modal, so the game is paused as the original pauses it. The NPC panel
/// shows the speaker's name and line, the player panel the talker's name, the money and the choices (colours <c>DialogueTextOption</c> #b3b3b3,
/// <c>DialogueTextOptionHover</c> #00ff00 from <c>kenshi_colours.xml</c>); a click on a choice says it, Esc or closing leaves the conversation. The
/// portraits are the speaker's and the player character's, drawn into the last two cells of the portrait atlas.
/// </summary>
sealed class DialogueWindow(PlayerInterface player)
{
    /// <summary>
    /// The choices' text colour and their hover colour.
    /// </summary>
    static readonly Vector4 ChoiceColour = new(0xb3 / 255f, 0xb3 / 255f, 0xb3 / 255f, 1), ChoiceHover = new(0, 1, 0, 1);

    /// <summary>
    /// The conversation window is shown, and its end was sent.
    /// </summary>
    internal bool ConversationShown, ConversationEndSent;

    /// <summary>
    /// The last dialogue request handled. Kept by reference on a local world, not by id: a loaded or new world numbers its requests from 1 again,
    /// so an id seen in the world before would hide its first ones (the surgeon's editor after a load, #1047).
    /// </summary>
    DialogueRequest? _dialogueRequestHandled;

    /// <summary>
    /// The session <see cref="_dialogueRequestHandled"/> came from, so a replica keyframe that decodes the same request id again does not reopen
    /// the editor.
    /// </summary>
    Host.ClientSession? _dialogueRequestSession;

    /// <summary>
    /// The last announcement camera cut handled, kept by reference as <see cref="_dialogueRequestHandled"/> is.
    /// </summary>
    CameraCut? _cutHandled;

    /// <summary>
    /// The NPC line shown; a new one scrolls the box back to the top.
    /// </summary>
    string? _dialogueText;

    /// <summary>
    /// The choices' rows and the player panel grown to hold them.
    /// </summary>
    readonly DialogueChoiceLayout _choices = new();

    /// <summary>
    /// The code mods' replies shown after the game's choices, and the conversation view they were asked for (asked again only when its NPC, line
    /// or choices change, so the rows keep still while the player reads them).
    /// </summary>
    (ConversationView? For, IReadOnlyList<UiDialogueReply> Replies) _modReplies = (null, []);

    /// <summary>
    /// The non-modal conversation screen and its edit box.
    /// </summary>
    internal const string ModScreen = "mod-dialogue", ModInputWidget = "mod-dialogue-input";

    /// <summary>
    /// The mod conversation currently shown.
    /// </summary>
    UiDialoguePanel? _modPanel;

    /// <summary>
    /// The edit control arranged for the current panel.
    /// </summary>
    UiControl? _modInput;

    /// <summary>
    /// The portraits requested by the extension conversation.
    /// </summary>
    internal (CharacterId Npc, CharacterId Player)? ModPortraitCharacters => _modPanel is { } panel ? (panel.Npc, panel.Player) : null;

    /// <summary>
    /// Whether the mod conversation accepts native references.
    /// </summary>
    internal bool HasNativeDrop => _modPanel?.OnNativeDrop is not null;

    /// <summary>
    /// Opens the panel when a conversation opens, closes it when it ends, ends the conversation when the player closed the panel; runs a finished
    /// conversation's request.
    /// </summary>
    internal void SyncDialogueScreen()
    {
        if (player.FaithfulScreens is null) return;

        var snapshot = player.Session.CurrentSnapshot;
        var talk = snapshot.Conversation;
        if (talk is null)
        {
            if (ConversationShown && player.FaithfulScreens.IsOpen("dialogue")) player.FaithfulScreens.Close("dialogue");
            if (ConversationShown) player.UpdateMenuPause();
            ConversationShown = ConversationEndSent = false;
        }
        else if (!ConversationShown)
        {
            ConversationShown = true;
            ConversationEndSent = false;
            player.ContextMenuWindow.CloseContextMenu();
            player.FaithfulScreens.Open("dialogue");
            player.UpdateMenuPause();
        }
        else if (!player.FaithfulScreens.IsOpen("dialogue") && !ConversationEndSent)
        {
            player.Say(new EndConversation { Tick = player.Session.CommandTick });
            ConversationEndSent = true;
            player.UpdateMenuPause();
        }

        if (snapshot.DialogueRequest is { } request && !RequestHandled(request))
        {
            _dialogueRequestHandled = request;
            _dialogueRequestSession = player.Session;
            if (request.Kind == DialogueRequestKind.CharacterEditor)
                player.CharacterEditor.OpenEditor(Simulation.Editing.EditKind.Surgery, [request.Player], request.Npc, paid: true);
            else if (request.Kind == DialogueRequestKind.RecruitEditor)
                player.CharacterEditor.OpenEditor(Simulation.Editing.EditKind.Recruit, [request.Player]);
            else if (request.Kind == DialogueRequestKind.AnimalEditor)
                player.CharacterEditor.OpenEditor(Simulation.Editing.EditKind.Recruit, request.Characters);
        }

        SyncModDialogue(talk is not null);
        CutToAnnouncer(snapshot);
    }

    /// <summary>
    /// Refreshes the provider without reopening its screen or resetting focus.
    /// </summary>
    void SyncModDialogue(bool native)
    {
        bool open = player.FaithfulScreens.IsOpen(ModScreen);
        bool closed = !native && !open && _modPanel is not null;
        if (closed) _modPanel?.OnClose?.Invoke();

        _modPanel = native || closed || !player.HasModDialoguePanels ? null : player.ModDialoguePanel();
        if (_modPanel is null && open) player.FaithfulScreens.Close(ModScreen);
        if (_modPanel is not null && !open)
        {
            _dialogueText = null;
            player.FaithfulScreens.Open(ModScreen);
        }
    }

    /// <summary>
    /// Whether <paramref name="request"/> was already acted on: by reference on a local world (where a reload resets ids from 1), and also by id
    /// within the same replica session (where a keyframe decodes a fresh object for the same request).
    /// </summary>
    bool RequestHandled(DialogueRequest request) =>
        ReferenceEquals(request, _dialogueRequestHandled)
        || (player.Session is not Host.WorldSession && ReferenceEquals(player.Session, _dialogueRequestSession)
            && _dialogueRequestHandled?.Id == request.Id);

    /// <summary>
    /// A new announcement camera cut puts the camera's pivot on the announcer, keeping the view, and stops following (<c>CameraClass::teleport</c>:
    /// the pivot on the point, then on the ground, and <c>stopTrackCharacter</c>).
    /// </summary>
    void CutToAnnouncer(Simulation.WorldSnapshot snapshot)
    {
        if (snapshot.CameraCut is not { } cut || ReferenceEquals(cut, _cutHandled)) return;

        _cutHandled = cut;
        player.CentreOn(cut.Speaker, follow: false);
    }

    /// <summary>
    /// The dialogue window's bindings: the names, the NPC line (scrolled to the top when new) and the choices.
    /// </summary>
    internal void BindDialogueScreen(UiBindings b, string screen = "dialogue")
    {
        if (screen == ModScreen && _modPanel is { } panel)
            BindConversation(b, screen, panel.NpcName, panel.PlayerName, panel.Text, ModChoices(), player.Viewer.Money, InputHeight(),
                panel.IsTranscript);
        else if (player.Session.CurrentSnapshot.Conversation is { } talk)
            BindConversation(b, screen, talk.SpeakerName, talk.PlayerName, talk.Text, Choices(talk), talk.PlayerMoney);
    }

    /// <summary>
    /// Binds the same native layout for both conversation sources.
    /// </summary>
    void BindConversation(UiBindings b, string screen, string npc, string name, string text, IReadOnlyList<string> choices, long money,
        float extraHeight = 0, bool isTranscript = false)
    {
        b.Text["NpcName"] = npc;
        b.Text["PlayerName"] = name;
        b.Text["NpcDialog"] = text;
        b.Properties["NpcDialog"] = new Dictionary<string, string> { ["Static"] = "true", ["WordWrap"] = "true", ["TextAlign"] = "Left Top" };

        // The EditBox clamps the requested offset to its measured text height during layout.
        if (text != _dialogueText)
        {
            _dialogueText = text;
            player.FaithfulScreens.SetScroll(screen, "NpcDialog", isTranscript ? float.MaxValue : 0);
        }

        // The choices are drawn as buttons, so the player box's template scroll bar would only be an empty track.
        var layout = player.FaithfulScreens.Layout(screen);
        _choices.Bind(b, layout, choices, player.UiPainter, player.Width, player.Height, player.StandardPixels, extraHeight);
        var playerBox = layout.Find("PlayerDialog");
        foreach (var bar in playerBox?.Children.Where(w => w.Type == "ScrollBar") ?? [])
            b.HiddenWidgets.Add(bar);
        b.NativeScroll.Add("PlayerDialog");   // the choices are drawn against the box, not scrolled by its canvas
        b.Text["MoneyLabelText"] = Loc.Tr("Money:");
        b.Text["MoneyAmountText"] = "c." + money.ToString("N0", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The choices, wrapped, down the player panel's dialog area.
    /// </summary>
    internal void AddDialogueChoices(List<UiControl> controls)
    {
        player.PortraitBar.AddDialoguePortraits(controls);
        if (player.Session.CurrentSnapshot.Conversation is not { } talk || controls.FirstOrDefault(c => c.Name == "PlayerDialog") is not { } area)
            return;

        _choices.AddChoices(controls, area, Choices(talk), ChoiceColour, ChoiceHover);
    }

    /// <summary>
    /// Captions for the current mod choices.
    /// </summary>
    string[] ModChoices() => [.. _modPanel!.Choices.Select(choice => choice.Text)];

    /// <summary>
    /// The editor row and the optional hint row, in screen pixels.
    /// </summary>
    float InputHeight() => _modPanel?.Input is { } input ? (input.Hint.Length == 0 ? 30 : 50) * player.UiScale : 0;

    /// <summary>
    /// Draws the mod conversation's portraits, choices and editor.
    /// </summary>
    internal void AddModDialogueContent(List<UiControl> controls)
    {
        _modInput = null;
        if (_modPanel is null || controls.FirstOrDefault(c => c.Name == "PlayerDialog") is not { } area) return;

        player.PortraitBar.AddDialoguePortraits(controls);
        _choices.AddChoices(controls, area, ModChoices(), ChoiceColour, ChoiceHover, "mod-dialogue-choice");
        if (_modPanel.Input is not { } input) return;

        var box = new UiRect(area.Bounds.X + _choices.MarginX, area.Bounds.Y + _choices.ChoicesBottom, _choices.RowWidth, 28 * player.UiScale);
        var properties = new Dictionary<string, string>
        {
            [MyGuiScreenHost.OverlayEditProperty] = "true",
            ["MaxTextLength"] = input.MaxLength.ToString(CultureInfo.InvariantCulture),
            ["TextPadding"] = "8 0 8 0",
            ["FontName"] = "Kenshi_StandardFont_Medium",
        };
        if (input.Focus) properties[MyGuiScreenHost.FocusRequestProperty] = "true";
        controls.Add(_modInput = new(ModInputWidget, "EditBox", box, input.Text, "", "Kenshi_GenericInputBoxSkin", input.Enabled,
            properties, Vector4.Zero, TextColour: MyGuiColours.Ink, Pickable: true, Clip: area.Clip ?? area.Bounds));
        if (input.Hint.Length > 0)
            controls.Add(new("mod-dialogue-hint", "TextBox", box with { Y = box.Y + box.Height, Height = 20 * player.UiScale }, input.Hint,
                "", "", true, new Dictionary<string, string> { ["FontName"] = "Kenshi_StandardFont_Medium" },
                Vector4.Zero, TextColour: ChoiceColour, Pickable: false, Clip: area.Clip ?? area.Bounds));
    }

    /// <summary>
    /// Runs the mod choice picked in the native panel.
    /// </summary>
    internal void ModDialogueAction(MyGuiEvent e)
    {
        if (e.Action.Split(':') is ["mod-dialogue-choice", var choice] &&
            int.TryParse(choice, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            _modPanel?.Choices.ElementAtOrDefault(index)?.Press();
    }

    /// <summary>
    /// Routes edit events for the conversation's input.
    /// </summary>
    internal bool ModDialogueText(MyGuiEvent e)
    {
        if (e is not { Screen: MyGuiScreenHost.OverlayScreen, Widget: ModInputWidget }) return false;
        if (_modPanel?.Input is not { Enabled: true } input) return true;
        if (e.Action == "text") input.Change(e.Text);
        else if (e.Action == MyGuiScreenHost.SubmitAction) input.Submit(e.Text);
        return true;
    }

    /// <summary>
    /// Delivers a native reference dropped anywhere on the topmost conversation panel.
    /// </summary>
    internal bool DropNative(Vector2 point, UiNativeReference reference)
    {
        if (_modPanel?.OnNativeDrop is not { } drop || player.FaithfulScreens.HitTest(point)?.Screen != ModScreen) return false;

        drop(reference);
        return true;
    }

    /// <summary>
    /// The choices shown for <paramref name="talk"/>: the game's, then the code mods' replies (<see cref="UiRegistration.AddDialogueReplies"/>).
    /// </summary>
    /// <summary>
    /// Resolves the Leave choice index from the view or by matching the localized engine Leave caption.
    /// </summary>
    static int LeaveIndex(ConversationView talk)
    {
        if (talk.LeaveChoiceIndex >= 0 && talk.LeaveChoiceIndex < talk.Choices.Count) return talk.LeaveChoiceIndex;

        string translated = Loc.Tr(DialogueSystem.LeaveChoice);
        for (int i = talk.Choices.Count - 1; i >= 0; i--)
            if (talk.Choices[i] == translated || talk.Choices[i] == DialogueSystem.LeaveChoice) return i;

        return -1;
    }

    internal IReadOnlyList<string> Choices(ConversationView talk)
    {
        var replies = ModReplies(talk);
        if (replies.Count == 0) return talk.Choices;
        int leave = LeaveIndex(talk);
        if (leave < 0) return [.. talk.Choices, .. replies.Select(reply => reply.Text)];

        return [.. talk.Choices.Take(leave), .. replies.Where(reply => reply.BeforeLeave).Select(reply => reply.Text),
            .. talk.Choices.Skip(leave), .. replies.Where(reply => !reply.BeforeLeave).Select(reply => reply.Text)];
    }

    /// <summary>
    /// The code mods' replies for <paramref name="talk"/>, asked again only when its NPC, line or choices changed; none without a mod that adds any.
    /// </summary>
    IReadOnlyList<UiDialogueReply> ModReplies(ConversationView talk)
    {
        if (!player.HasModDialogueReplies) return [];
        if (_modReplies.For is { } asked && SameLine(asked, talk)) return _modReplies.Replies;

        _modReplies = (talk, player.ModDialogueReplies(talk));
        return _modReplies.Replies;
    }

    /// <summary>
    /// Whether two views show the same line with the same choices to the same NPC.
    /// </summary>
    static bool SameLine(ConversationView a, ConversationView b) =>
        ReferenceEquals(a, b) || a.Npc == b.Npc && a.Player == b.Player && a.Text == b.Text && a.Choices.SequenceEqual(b.Choices);

    /// <summary>
    /// Picks choice <paramref name="index"/>: one of the game's goes to the world, a code mod's reply runs.
    /// </summary>
    internal void Choose(ConversationView talk, int index)
    {
        if (index < 0) return;

        var replies = ModReplies(talk);
        int leave = LeaveIndex(talk);
        int inserted = leave < 0 ? 0 : replies.Count(reply => reply.BeforeLeave);
        if (inserted > 0 && index >= leave && index - leave < inserted)
        {
            replies.Where(reply => reply.BeforeLeave).ElementAt(index - leave).Press();
            return;
        }

        int nativeIndex = inserted > 0 && index >= leave ? index - inserted : index;
        if (nativeIndex < talk.Choices.Count)
        {
            player.Say(new DialogueChoice(nativeIndex) { Tick = player.Session.CommandTick });
            return;
        }

        var trailing = inserted == 0 ? replies : replies.Where(reply => !reply.BeforeLeave);
        trailing.ElementAtOrDefault(nativeIndex - talk.Choices.Count)?.Press();
    }

    /// <summary>
    /// A choice picked: it goes to the world.
    /// </summary>
    internal void DialogueAction(MyGuiEvent e)
    {
        if (!e.Action.StartsWith("dialogue-choice:", StringComparison.Ordinal)) return;
        if (!int.TryParse(e.Action[16..], CultureInfo.InvariantCulture, out int index) || index < 0) return;

        if (player.Session.CurrentSnapshot.Conversation is { } talk) Choose(talk, index);
    }

    /// <summary>
    /// The number keys pick a choice while the panel is open (engine convenience).
    /// </summary>
    internal bool DialogueKey(Key key)
    {
        int index = key - Key.D1;
        if (player.FaithfulScreens.IsOpen(ModScreen) && !player.FaithfulScreens.HasKeyboardFocus && !player.FaithfulScreens.HasModal)
        {
            if (key == Key.Enter && _modInput is { Enabled: true } input)
            {
                player.FaithfulScreens.FocusDecoratedEdit(MyGuiScreenHost.OverlayScreen, input);
                return true;
            }
            if (index is < 0 or > 8 || _modPanel?.Choices.ElementAtOrDefault(index) is not { } reply) return false;
            reply.Press();
            return true;
        }

        if (!player.FaithfulScreens.IsOpen("dialogue") || player.Session.CurrentSnapshot.Conversation is not { } talk) return false;

        if (index is < 0 or > 8) return false;
        Choose(talk, index);
        return true;
    }
}
