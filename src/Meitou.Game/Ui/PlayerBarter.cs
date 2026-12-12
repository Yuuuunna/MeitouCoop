using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Localisation;
using Meitou.Simulation;
using Meitou.Simulation.Trading;

namespace Meitou.Game.Ui;

/// <summary>
/// The player-to-player trade panel; every mutation names the displayed session and quote revision.
/// </summary>
sealed class PlayerBarter(PlayerInterface player)
{
    /// <summary>
    /// The right-click menu caption for a consensual exchange.
    /// </summary>
    internal const string MenuCaption = "Trade with player";

    /// <summary>
    /// The own-item and other-item pages.
    /// </summary>
    int _playerTradePage, _playerTradeOtherPage;

    /// <summary>
    /// The world and quote that produced the visible controls.
    /// </summary>
    object? _shownWorld;
    PlayerTradeView? _shownTrade;

    /// <summary>
    /// The displayed invitation choices and the acceptance they would send.
    /// </summary>
    CharacterId? _chosenActor;
    int? _chosenFaction;
    AcceptPlayerTrade? _shownAcceptance;

    /// <summary>
    /// The item rows on each side of a barter page.
    /// </summary>
    const int PlayerTradeRows = 8;

    /// <summary>
    /// Whether a visible character can use an inventory and is in a state that permits barter.
    /// </summary>
    internal static bool Eligible(CharacterSnapshot c) => c.CanOpenInventory && !c.Down && !c.Asleep && c.Body is not { Dead: true }
        && c.CarriedBy.IsNone && !c.Imprisoned && c.Prison is null;

    /// <summary>
    /// Shared controls for either renderer; every action carries the displayed quote revision.
    /// </summary>
    internal void AddControls(List<UiControl> controls)
    {
        var snapshot = player.Session.CurrentSnapshot;
        var trade = snapshot.PlayerTrade;
        if (!ReferenceEquals(_shownWorld, player.Session.WorldIdentity) || _shownTrade?.SessionId != trade?.SessionId)
        {
            _playerTradePage = _playerTradeOtherPage = 0;
            _chosenActor = null;
            _chosenFaction = null;
        }

        _shownWorld = player.Session.WorldIdentity;
        _shownTrade = trade;
        _shownAcceptance = null;
        if (trade is null) return;

        float scale = Math.Clamp(player.Height / 900f, .65f, 1.5f);
        float width = 720 * scale, left = Math.Max(0, (player.Width - width) / 2), top = 50 * scale;
        var textProperties = new Dictionary<string, string> { ["FontName"] = "Kenshi_StandardFont_Medium", ["TextAlign"] = "Left VCenter" };
        string quote = QuoteKey(trade);
        void Row(string id, string text, float x, float y, float w, bool button = false, bool enabled = true, string? argument = null)
        {
            controls.Add(new("player-trade-" + id, button ? "Button" : "TextBox", new(left + x * scale, top + y * scale, w * scale, 28 * scale), text,
                button ? "player-trade-" + id : "", button ? "Kenshi_Button1Skin" : "Kenshi_GenericTextBoxFlatSkin", enabled,
                textProperties, Vector4.Zero, TextColour: new Vector4(.9f, .9f, .86f, 1), Pickable: button, Argument: argument ?? quote));
        }
        controls.Add(new("player-trade-panel", "Window", new(left, top, width, (trade.Own.Accepted ? 490 : 206) * scale),
            Loc.Tr("Player trade"), "", "", true, textProperties, new Vector4(.09f, .09f, .08f, .98f)));
        Row("title", Loc.Tr("PLAYER TRADE  |  quote {1}", trade.Revision), 12, 8, 550);
        Row("cancel", Loc.Tr("Cancel"), 610, 8, 95, true);
        Row("own", Loc.Tr("Your offer: c.{1}  {2}", trade.Own.Money, trade.Own.Confirmed ? Loc.Tr("CONFIRMED") : ""), 12, 42, 340);
        Row("other", Loc.Tr("Their offer: c.{1}  {2}", trade.Other.Money, trade.Other.Confirmed ? Loc.Tr("CONFIRMED") : ""), 370, 42, 335);
        var other = snapshot.Characters.FirstOrDefault(c => c.Id == trade.Other.Actor);
        Row("other-role", Name(other), 370, 74, 335);
        if (!trade.Own.Accepted)
        {
            var actors = InvitationActors(snapshot, other);
            var actor = actors.FirstOrDefault(c => c.Id == _chosenActor)
                ?? actors.FirstOrDefault(c => c.Id == trade.Own.Actor)
                ?? actors.FirstOrDefault();
            _chosenActor = actor?.Id;
            Row("role", Name(actor), 12, 74, 300);
            if (actors.Length > 1) Row("next-role", ">", 317, 74, 35, true);

            if (trade.PaymentFactions.Count == 0)
            {
                Row("no-funds", Loc.Tr("You need an account with spending permission."), 12, 110, 690);
                return;
            }

            int faction = _chosenFaction is { } chosen && trade.PaymentFactions.Contains(chosen) ? chosen : trade.PaymentFactions[0];
            _chosenFaction = faction;
            Row("faction", Loc.Tr("Paying faction: {1} (change)", FactionName(faction)), 12, 110, 340, true);
            if (actor is not null) _shownAcceptance = new(trade.SessionId, trade.Revision, actor.Id, faction) { Tick = player.Session.CommandTick };

            Row("accept", Loc.Tr("Accept invitation"), 12, 148, 340, true, _shownAcceptance is not null,
                _shownAcceptance is { } acceptance ? AcceptanceKey(trade, acceptance) : quote);
            return;
        }
        Row("own-role", Name(snapshot.Characters.FirstOrDefault(c => c.Id == trade.Own.Actor)), 12, 74, 340);
        Row("account", Loc.Tr("Your paying faction: {1}", FactionName(trade.Own.PaymentFaction)), 12, 102, 340);
        Row("other-account", trade.Other.Accepted ? Loc.Tr("Their paying faction: {1}", FactionName(trade.Other.PaymentFaction))
            : Loc.Tr("Waiting for invitation acceptance"), 370, 102, 335);
        for (int i = 0; i < 4; i++)
        {
            long step = i switch { 0 => 1, 1 => 10, 2 => 100, _ => 1000 };
            Row("minus-" + step, "-" + step, 12 + i * 85, 134, 80, true);
            Row("plus-" + step, "+" + step, 12 + i * 85, 166, 80, true);
        }
        int pages = Math.Max(1, (trade.Available.Count + PlayerTradeRows - 1) / PlayerTradeRows);
        _playerTradePage = Math.Clamp(_playerTradePage, 0, pages - 1);
        int otherPages = Math.Max(1, (trade.Other.Items.Count + PlayerTradeRows - 1) / PlayerTradeRows);
        _playerTradeOtherPage = Math.Clamp(_playerTradeOtherPage, 0, otherPages - 1);
        Row("help", Loc.Tr("Click a stack to add/remove the whole stack"), 12, 206, 345);
        Row("their-items", Loc.Tr("Offered items"), 370, 206, 335);
        for (int i = 0; i < PlayerTradeRows; i++)
        {
            int index = _playerTradePage * PlayerTradeRows + i;
            if (index < trade.Available.Count)
            {
                var row = trade.Available[index];
                bool offered = trade.Own.Items.Any(item => item.Item == row.Item);
                Row("item-" + index, $"{(offered ? "[x]" : "[ ]")} {row.Name} x{row.Count}", 12, 236 + i * 26, 340, true);
            }
            int otherIndex = _playerTradeOtherPage * PlayerTradeRows + i;
            if (otherIndex < trade.Other.Items.Count)
            {
                var row = trade.Other.Items[otherIndex];
                Row("other-item-" + otherIndex, $"{row.Name} x{row.Count}", 370, 236 + i * 26, 335);
            }
        }
        Row("previous", "<", 12, 451, 35, true);
        Row("page", $"{_playerTradePage + 1}/{pages}", 52, 451, 70);
        Row("next", ">", 125, 451, 35, true);
        Row("confirm", trade.Own.Confirmed ? Loc.Tr("Confirmed; waiting") : Loc.Tr("Confirm this quote"),
            170, 451, 182, true, trade.Other.Accepted && !trade.Own.Confirmed);
        Row("other-previous", "<", 370, 451, 35, true);
        Row("other-page", $"{_playerTradeOtherPage + 1}/{otherPages}", 410, 451, 70);
        Row("other-next", ">", 485, 451, 35, true);
    }

    /// <summary>
    /// Nearby controlled roles that can answer this invitation.
    /// </summary>
    CharacterSnapshot[] InvitationActors(WorldSnapshot snapshot, CharacterSnapshot? other) => other is null ? []
        : snapshot.Characters.Where(c => Eligible(c) && player.Session.CanControlCharacter(c) && !player.Independent(c.Id)
            && PlayerTradeService.InRange(c.Position, other.Position)).ToArray();

    /// <summary>
    /// The visible name of a participating role.
    /// </summary>
    string Name(CharacterSnapshot? actor) => actor is null ? "" : player.ShownName(actor, ShownPlace.Panel);

    /// <summary>
    /// The named payment account, or its faction index when the client has no name.
    /// </summary>
    string FactionName(int faction) => player.ShownFactionName(faction) ?? faction.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A control's authoritative session, terms and available inventory revision.
    /// </summary>
    static string QuoteKey(PlayerTradeView trade) => FormattableString.Invariant($"{trade.SessionId}/{trade.Revision}/{trade.Own.InventoryRevision}");

    /// <summary>
    /// The options displayed when the player chooses to accept.
    /// </summary>
    static string AcceptanceKey(PlayerTradeView trade, AcceptPlayerTrade accept) =>
        FormattableString.Invariant($"{QuoteKey(trade)}/{accept.Actor}/{accept.PaymentFaction}");

    /// <summary>
    /// Handles an action against the current barter quote.
    /// </summary>
    internal bool Click(UiControl control)
    {
        const string prefix = "player-trade-";
        if (!control.Name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var snapshot = player.Session.CurrentSnapshot;
        if (!control.Enabled || !ReferenceEquals(_shownWorld, player.Session.WorldIdentity) || _shownTrade is not { } trade
            || snapshot.PlayerTrade is not { } current || QuoteKey(trade) != QuoteKey(current)) return true;

        string action = control.Name[prefix.Length..];
        string key = action == "accept" && _shownAcceptance is { } shown ? AcceptanceKey(trade, shown) : QuoteKey(trade);
        if (control.Argument != key) return true;

        switch (action)
        {
            case "cancel":
                player.Say(new CancelPlayerTrade(trade.SessionId, trade.Revision) { Tick = player.Session.CommandTick });
                return true;
            case "accept":
                if (_shownAcceptance is { } accept)
                    player.Say(accept with { Tick = player.Session.CommandTick });
                return true;
            case "faction":
                var factions = trade.PaymentFactions.ToArray();
                if (factions.Length > 0)
                    _chosenFaction = factions[(Array.IndexOf(factions, _chosenFaction ?? -1) + 1) % factions.Length];
                return true;
            case "next-role":
                var other = snapshot.Characters.FirstOrDefault(c => c.Id == trade.Other.Actor);
                var actors = InvitationActors(snapshot, other);
                if (actors.Length > 0)
                    _chosenActor = actors[(Array.FindIndex(actors, c => c.Id == _chosenActor) + 1) % actors.Length].Id;
                return true;
            case "confirm":
                if (trade.Own.Accepted && trade.Other.Accepted && !trade.Own.Confirmed)
                    player.Say(new ConfirmPlayerTrade(trade.SessionId, trade.Revision) { Tick = player.Session.CommandTick });
                return true;
            case "previous":
                _playerTradePage = Math.Max(0, _playerTradePage - 1);
                return true;
            case "next":
                _playerTradePage++;
                return true;
            case "other-previous":
                _playerTradeOtherPage = Math.Max(0, _playerTradeOtherPage - 1);
                return true;
            case "other-next":
                _playerTradeOtherPage++;
                return true;
        }
        if (trade.Own.Accepted) Revise(trade, action);
        return true;
    }

    /// <summary>
    /// Revises one displayed item stack or amount, retaining the other terms of this side's quote.
    /// </summary>
    void Revise(PlayerTradeView trade, string action)
    {
        long money = trade.Own.Money;
        var items = trade.Own.Items.Select(row => new PlayerTradeItemOffer(row.Item, row.Count)).ToList();
        if (action.StartsWith("item-", StringComparison.Ordinal) && int.TryParse(action.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && index >= 0 && index < trade.Available.Count)
        {
            var row = trade.Available[index];
            if (items.RemoveAll(item => item.Item == row.Item) == 0) items.Add(new(row.Item, row.Count));
        }
        else if ((action.StartsWith("plus-", StringComparison.Ordinal) || action.StartsWith("minus-", StringComparison.Ordinal))
            && long.TryParse(action.AsSpan(action.IndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long amount))
        {
            money = action.StartsWith("plus-", StringComparison.Ordinal) ? money > long.MaxValue - amount ? long.MaxValue : money + amount : Math.Max(0, money - amount);
        }
        else return;
        player.Say(new RevisePlayerTrade(trade.SessionId, trade.Revision, money, trade.Own.InventoryRevision,
            items.Select(row => row.Item.ModTagDigest.Length == 0 ? row : row with { Item = row.Item with { ModTag = "", Tags = "" } }).ToArray())
            { Tick = player.Session.CommandTick });
    }
}
