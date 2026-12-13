using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Localisation;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Meitou.Game.Ui;

/// <summary>
/// Native party controls and the invitation strip above the world and map.
/// </summary>
sealed class PlayerPartyPanel(PlayerInterface player)
{
    /// <summary>
    /// The number of entries per roster or directory page.
    /// </summary>
    const int Rows = 6;

    /// <summary>
    /// Button and label style shared across the party controls.
    /// </summary>
    static readonly Dictionary<string, string> TextStyle = new() { ["FontName"] = "Kenshi_StandardFont_Medium", ["TextAlign"] = "HCenter VCenter" };

    /// <summary>
    /// Click handlers for the controls arranged this frame.
    /// </summary>
    readonly Dictionary<string, Action> _actions = [];

    /// <summary>
    /// Reports sampled by the server for other party members only.
    /// </summary>
    readonly PartyRescue _rescue = new();

    /// <summary>
    /// Whether the roster and directory are expanded.
    /// </summary>
    bool _open;

    /// <summary>
    /// Current page of the roster and online directory.
    /// </summary>
    int _page;

    /// <summary>
    /// Supply tab and direction. Received grants are read-only.
    /// </summary>
    bool _supplies, _receiving;

    /// <summary>
    /// Permission editor for the selected building.
    /// </summary>
    bool _assets;

    /// <summary>
    /// Outpost and building candidates for the currently displayed snapshot.
    /// </summary>
    readonly PartySites _sites = new();

    /// <summary>
    /// Explicit scope selection. Zero follows the focused outpost, negative selects just the focused building.
    /// </summary>
    int _town;

    /// <summary>
    /// The recipient presenting these controls.
    /// </summary>
    PlayerId Self => player.Session.LocalPlayer;

    /// <summary>
    /// The current party view while the multiplayer overlay is visible.
    /// </summary>
    PartyView? View
    {
        get
        {
            if (!player.Session.IsRemote || player.TitleOpen) return null;
            if (player.CharacterEditor.EditorOpen || player.FeedbackPanel.ShotWithoutMenus) return null;
            return player.Session.CurrentSnapshot.Party;
        }
    }

    /// <summary>
    /// Whether the recipient may currently issue party invitations.
    /// </summary>
    bool CanSendInvites(PartyView party)
    {
        if (party.Members.Count >= WorldParties.MaxMembers || party.OutgoingInvites.Count >= WorldParties.MaxInvites) return false;
        return party.Members.Count == 0 || party.Members[0] == Self;
    }

    /// <summary>
    /// Whether the player can offer membership to this account.
    /// </summary>
    internal bool CanInvite(PlayerId target)
    {
        if (View is not { } party || target == Self || !CanSendInvites(party)) return false;
        if (party.Members.Contains(target) || party.OutgoingInvites.Contains(target)) return false;
        return party.Players.Any(p => p.Id == target && p.Online);
    }

    /// <summary>
    /// Arranges the toolbar, first outstanding offer and optional full panel.
    /// </summary>
    internal void AddControls(List<UiControl> controls)
    {
        _actions.Clear();
        if (View is not { } party)
        {
            _sites.Clear();
            return;
        }

        float ui = player.UiScale;
        var feedback = player.FeedbackPanel.ButtonBounds;
        float right = (feedback.Width > 0 ? feedback.X : player.Width) - 8 * ui;
        float scale = MathF.Min(ui, right / 500);
        string title = party.Members.Count == 0 ? Loc.Tr("Party") : Loc.Tr("Party ({1,num})", party.Members.Count);
        _rescue.Refresh(party.Markers);
        if (_rescue.Count > 0) title = Loc.Tr("{1} · {2}", Loc.Tr("Party"), Loc.Tr("SOS ({1,num})", _rescue.Count));
        Add(controls, new(right - 150 * scale, 8 * ui, 150 * scale, 36 * ui), title, () => _open = !_open,
            colour: _rescue.Count > 0 ? PartyRescue.Colour(_rescue.Highest) : null);

        bool invited = party.IncomingInvites.Count > 0;
        if (invited) AddInvite(controls, party.IncomingInvites[0], right, scale, 48 * ui);
        if (!_open || !_assets) _sites.Clear();
        if (_open) AddDirectory(controls, party, invited ? 48 * ui + 36 * scale : 48 * ui);
    }

    /// <summary>
    /// Handles party presses before the map or other windows can capture them.
    /// </summary>
    internal bool Click(UiControl? control)
    {
        if (control is null || !control.Name.StartsWith("party-panel-", StringComparison.Ordinal)) return false;

        if (_actions.TryGetValue(control.Name, out var action)) action();
        return true;
    }

    /// <summary>
    /// Shows the current offer directly below the toolbar.
    /// </summary>
    void AddInvite(List<UiControl> controls, PlayerId inviter, float right, float scale, float top)
    {
        float left = right - 492 * scale;
        Add(controls, new(left, top, 492 * scale, 34 * scale), "", panel: true);
        Add(controls, new(left, top, 256 * scale, 34 * scale), Loc.Tr("Party invite: {1}", player.StealthView.OwnerName(inviter)));
        Add(controls, new(left + 256 * scale, top, 150 * scale, 34 * scale), Loc.Tr("Accept invitation"), () => Send(PartyAction.Accept, inviter));
        Add(controls, new(left + 406 * scale, top, 86 * scale, 34 * scale), Loc.Tr("Cancel"), () => Send(PartyAction.Decline, inviter));
    }

    /// <summary>
    /// Shows the roster and online accounts side by side, with a shared pager.
    /// </summary>
    void AddDirectory(List<UiControl> controls, PartyView party, float top)
    {
        if (party.Members.Count < 2) _assets = _supplies = false;
        bool roster = !_assets && !_supplies && party.Members.Count > 1;
        int width = roster ? 864 : 720;
        int body = _assets ? 472 : roster ? 292 : 258;
        int height = body + (_rescue.Count > 0 ? 36 : 0);
        float scale = MathF.Min(player.UiScale, (player.Width - 16) / width);
        scale = MathF.Min(scale, (player.Height - top - 8) / height);
        float left = player.Width - 8 * player.UiScale - width * scale;

        Add(controls, Box(left, top, scale, 0, width, height), "", panel: true);
        if (_rescue.Count > 0) AddRescue(controls, left, top + body * scale, scale);
        float headerTop = top + 4 * scale;
        Add(controls, Box(left, headerTop, scale, width - 94, 86), Loc.Tr("Close"), () => _open = false);
        if (_assets)
        {
            AddAssets(controls, party, left, top, scale);
            return;
        }
        if (_supplies)
        {
            AddSupplies(controls, party, left, top, scale);
            return;
        }

        var online = party.Players.Where(p => p.Online && p.Id != Self && !party.Members.Contains(p.Id)).ToArray();
        int pages = Math.Max(1, (Math.Max(online.Length, party.Members.Count) + Rows - 1) / Rows);
        _page = Math.Clamp(_page, 0, pages - 1);
        float directory = left + (width - 720) * scale;
        Add(controls, Box(left, headerTop, scale, 12, width - 378), Loc.Tr("Party members"));
        Add(controls, Box(directory, headerTop, scale, 368, 254), Loc.Tr("Online players"));

        bool canInvite = CanSendInvites(party);
        for (int i = 0; i < Rows; i++)
        {
            int index = _page * Rows + i;
            float rowTop = top + (38 + 30 * i) * scale;
            if (index < party.Members.Count) AddMemberRow(controls, party, index, left, rowTop, scale);
            if (index < online.Length) AddOnlineRow(controls, party, online[index], canInvite, directory, rowTop, scale);
        }

        float footerTop = top + (body - 36) * scale;
        if (roster)
        {
            Add(controls, Box(left, top + 222 * scale, scale, 8, width - 16),
                Loc.Tr("Full access includes characters, inventory, funds and demolition. Ends on disconnect."), colour: Gold);
            Add(controls, Box(left, footerTop, scale, 8, 200), Loc.Tr("Supplies"), () => SupplyTab(true));
            Add(controls, Box(directory, footerTop, scale, 476, 236), Loc.Tr("Buildings & technology"), OpenAssets);
        }
        AddPager(controls, pages, (left + directory) / 2, footerTop, scale);
    }

    /// <summary>
    /// Opens the roster or supply grid at its first page.
    /// </summary>
    void SupplyTab(bool supplies)
    {
        _assets = false;
        _sites.Clear();
        _supplies = supplies;
        _receiving = false;
        _page = 0;
    }

    /// <summary>
    /// Prefer the focused outpost, or the first managed one if nothing is selected.
    /// </summary>
    void OpenAssets()
    {
        _assets = true;
        _town = 0;
        _page = 0;
    }

    /// <summary>
    /// Section headings, granted permissions and revocation controls.
    /// </summary>
    static readonly Vector4 Gold = new(.94f, .78f, .48f, 1), Mint = new(.56f, .92f, .67f, 1), Rose = new(.98f, .65f, .53f, 1);

    /// <summary>
    /// Muted fills separate headings, enabled actions and inactive cells without relying on text colour alone.
    /// </summary>
    static Vector4 CellFill(Vector4? colour, bool button)
    {
        if (colour == Gold) return new(.23f, .19f, .13f, 1);
        if (colour == Mint) return new(.12f, .24f, .19f, 1);
        if (colour == Rose && button) return new(.30f, .15f, .12f, 1);
        return button ? new(.23f, .22f, .19f, 1) : new(.13f, .13f, .12f, 1);
    }

    /// <summary>
    /// Capture the displayed teammate, scope and revisions for each interaction.
    /// </summary>
    void AddAssets(List<UiControl> controls, PartyView party, float left, float top, float scale)
    {
        var members = party.Members.Where(id => id != Self).ToArray();
        _page = Math.Clamp(_page, 0, members.Length - 1);
        var snapshot = player.Session.CurrentSnapshot;
        string? focus = player.BuildingSelection.BuildingFocus()?.SiteId ?? player.Production.ShownMachine;
        _sites.Refresh(snapshot, party);
        var selected = _sites.Find(focus);
        var towns = _sites.Towns;
        int index = Array.IndexOf(towns, _town > 0 ? _town : selected?.OutpostNumber ?? 0);
        bool batch = _town >= 0 && towns.Length > 0 && (selected is null || index >= 0);
        index = Math.Max(0, index);
        BuildingSnapshot[] targets = batch ? _sites.Group(towns[index]) : selected is null ? [] : [selected];

        var incoming = batch || selected is null ? null : party.Received(Self, selected.Id, selected.Owner);
        if (incoming is not null) _page = Array.IndexOf(members, incoming.Manager);
        var peer = player.StealthView.PartyEntry(members[_page]);

        void Cell(int x, int y, int width, string label, Action? click = null, Vector4? colour = null)
        {
            var box = Box(left, top + y * scale, scale, x, width);
            Add(controls, box, label, click, colour: colour);
            var fill = CellFill(colour, click is not null);
            controls[^1] = controls[^1] with
            {
                Skin = "", Background = fill, HoverColour = fill + new Vector4(.09f, .08f, .06f, 0), Clip = box
            };
        }

        Cell(10, 5, 150, Loc.Tr("Party members"), () => SupplyTab(false));
        Cell(164, 5, 290, peer.Name, colour: Gold);
        if (incoming is null)
            AddPager(controls, members.Length, left + 181 * scale, top + 5 * scale, scale);
        Cell(10, 44, 165, Loc.Tr("Whole outpost"), batch || towns.Length == 0 ? null : () => _town = towns[index], batch ? Gold : null);
        Cell(179, 44, 165, Loc.Tr("This building"), batch ? () => _town = -1 : null, batch ? null : Gold);
        if (targets.Length == 0)
        {
            Cell(10, 120, 700, Loc.Tr("Select a building to share"));
            return;
        }

        var site = targets[0];
        string name = batch ? Loc.Tr("{1} · {2,num}", site.TownName ?? site.Name, targets.Length) : site.CustomName ?? site.Name;
        Cell(386, 44, 286, name);
        if (batch && index > 0) Cell(350, 44, 34, "‹", () => _town = towns[index - 1]);
        if (batch && index + 1 < towns.Length) Cell(674, 44, 34, "›", () => _town = towns[index + 1]);

        bool edit = incoming is null && party.ManagedFactions.Contains(site.Owner);
        if (edit && peer.GivingAll)
        {
            Cell(10, 120, 700, Loc.Tr("Full access"), colour: Mint);
            return;
        }
        if (!edit && incoming is null)
        {
            Cell(10, 120, 700, Loc.Tr("Select a building to share"));
            return;
        }
        if (targets.Length > 2048)
        {
            Cell(10, 120, 700, Loc.Tr("More than 2048 buildings. Select a single building."));
            return;
        }

        var counts = _sites.Counts(party, edit ? peer.Id : Self, targets);
        void Submit(SiteRight right, bool enable, string label)
        {
            if (right == SiteRight.Place && !enable && counts.ContainsKey(SiteRight.Technology)) right = SiteChange.Blueprints;
            var change = new SiteChange(site.Id, site.SiteRevision, party.SupplyRevision, right, enable)
            {
                DurationOnly = right == SiteRight.None,
                Town = batch ? site.OutpostNumber : 0,
                Batch = batch ? targets.Select(b => new SiteTarget(b.Id, b.SiteRevision)).ToArray() : null
            };
            void SendChange() => player.Say(new PartyCommand(PartyAction.SetAsset, peer.Id)
                { Tick = player.Session.CommandTick, Asset = change });

            string prompt = Loc.Tr("{1} · {2} · {3}", peer.Name, name, enable ? Loc.Tr("On") : Loc.Tr("Off"));
            if (right == SiteChange.Cooperation) prompt = Loc.Tr("Share work, stock transfers, hauling and entry with {1}?", peer.Name);
            if (right == SiteRight.Demolish && enable) prompt = Loc.Tr("Allow {1} to dismantle {2}?", peer.Name, name);
            if (right == SiteRight.None && enable)
                prompt = Loc.Tr("{1} · {2}", peer.Name, Loc.Tr("Saved until revoked or either player leaves the party."));
            if (batch || !BitOperations.IsPow2((uint)right) || right == SiteRight.Demolish)
                player.Confirm(Loc.Tr("{1} · {2}", label, name), prompt, SendChange);
            else SendChange();
        }

        if (edit)
        {
            string share = Loc.Tr("Enable cooperation");
            string revoke = Loc.Tr("Revoke all");
            Cell(10, 85, 228, share, peer.Online ? () => Submit(SiteChange.Cooperation, true, share) : null, Mint);
            Cell(242, 85, 228, revoke, counts.Count > 0 ? () => Submit(SiteRight.All, false, revoke) : null, Rose);
            Switch(474, 85, SiteRight.None, Loc.Tr("Keep access"));
        }
        else if (incoming is not null && (incoming.Rights & SiteRight.Place) != 0)
            Cell(10, 85, 700, Loc.Tr("Build for {1}", site.TownName ?? name), () =>
            {
                player.Build.BuildFor(site, incoming);
                _open = false;
            });

        if (incoming?.Rights == SiteRight.All)
        {
            Cell(10, 125, 700, Loc.Tr("Full access"), colour: Mint);
            return;
        }
        Cell(10, 125, 700, Loc.Tr("Shared blueprints allow building here without learning the technology."), colour: Gold);
        Switch(10, 157, SiteChange.Blueprints, Loc.Tr("Share blueprints"));
        Switch(242, 157, SiteRight.Research, Loc.Tr("Research work"));
        if (!batch && counts.ContainsKey(SiteRight.Technology) && !counts.ContainsKey(SiteRight.Place))
            Switch(474, 157, SiteRight.Technology, Loc.Tr("Use blueprints"));
        else if (!batch) Switch(474, 157, SiteRight.Place, Loc.Tr("Place buildings"));
        else Cell(474, 157, 228, Loc.Tr("{1} · {2,num}", Loc.Tr("Place buildings"), counts.GetValueOrDefault(SiteRight.Place)));

        Cell(10, 198, 228, Loc.Tr("Buildings"), colour: Gold);
        Cell(242, 198, 228, Loc.Tr("Storage"), colour: Gold);
        Cell(474, 198, 228, Loc.Tr("Production & access"), colour: Gold);
        AddRights(Switch, !batch && !counts.ContainsKey(SiteRight.None));
        Cell(10, 437, 700, batch ? Loc.Tr("Applies to existing buildings only. Individual switches can override it.")
            : counts.ContainsKey(SiteRight.None) ? Loc.Tr("Saved until revoked or either player leaves the party.")
            : Loc.Tr("Access ends on disconnect. Withdrawals require viewing stock."));

        void Switch(int x, int y, SiteRight right, string label)
        {
            int count = counts.GetValueOrDefault(right);
            bool on = count > 0;
            if (!batch && !on && !_sites.Supports(site, right)) return;
            if (right == SiteRight.None && !on && counts.Count == 0)
            {
                Cell(x, y, 228, Loc.Tr("Keep access"), colour: new(.55f, .54f, .48f, 1));
                return;
            }
            if (!edit || !batch)
            {
                Action? toggle = edit && (peer.Online || on) ? () => Submit(right, !on, label) : null;
                Cell(x, y, 228, Loc.Tr("{1} · {2}", label, on ? Loc.Tr("On") : Loc.Tr("Off")), toggle, on ? Mint : null);
                return;
            }

            Cell(x, y, 166, Loc.Tr("{1} · {2,num}", label, count), colour: on ? Mint : null);
            Cell(x + 166, y, 30, "+", peer.Online ? () => Submit(right, true, label) : null);
            Cell(x + 198, y, 30, "−", on ? () => Submit(right, false, label) : null, on ? Rose : null);
        }
    }

    /// <summary>
    /// Rights arranged by activity, with demolition isolated from bulk and durable edits.
    /// </summary>
    static void AddRights(Action<int, int, SiteRight, string> show, bool demolition)
    {
        show(10, 230, SiteRight.Build, Loc.Tr("Construction work"));
        show(10, 264, SiteRight.Repair, Loc.Tr("Repair building"));
        show(10, 298, SiteRight.Upgrade, Loc.Tr("Upgrade building"));
        show(10, 332, SiteRight.Enter, Loc.Tr("Private entry"));
        show(10, 366, SiteRight.Doors, Loc.Tr("Open and close doors"));
        if (demolition) show(10, 400, SiteRight.Demolish, Loc.Tr("Allow demolition"));
        show(242, 230, SiteRight.View, Loc.Tr("View stock"));
        show(242, 264, SiteRight.Deposit, Loc.Tr("Deposit items"));
        show(242, 298, SiteRight.Withdraw, Loc.Tr("Withdraw items"));
        show(242, 332, SiteRight.Haul, Loc.Tr("Automatic hauling"));
        show(242, 366, SiteRight.Arrange, Loc.Tr("Arrange"));
        show(242, 400, SiteRight.Settings, Loc.Tr("Storage settings"));
        show(474, 230, SiteRight.Operate, Loc.Tr("Operate machine"));
        show(474, 264, SiteRight.Queue, Loc.Tr("Manage craft queue"));
        show(474, 298, SiteRight.Bed, Loc.Tr("Use bed"));
    }

    /// <summary>
    /// Shows permission switches only for the local donor; the other direction is informational.
    /// </summary>
    void AddSupplies(List<UiControl> controls, PartyView party, float left, float top, float scale)
    {
        const int rows = Rows - 1;
        var members = party.Members.Where(id => id != Self).ToArray();
        int pages = (members.Length + rows - 1) / rows;
        _page = Math.Clamp(_page, 0, pages - 1);
        float header = top + 4 * scale;
        Add(controls, Box(left, header, scale, 8, 180), Loc.Tr("Party members"), () => SupplyTab(false));
        Add(controls, Box(left, header, scale, 192, 210), Loc.Tr("I share"), _receiving ? () => _receiving = false : null);
        Add(controls, Box(left, header, scale, 406, 216), Loc.Tr("Shared with me"), _receiving ? null : () => _receiving = true);

        float labels = top + 38 * scale;
        Add(controls, Box(left, labels, scale, 8, 190), Loc.Tr("Supplies"));
        Add(controls, Box(left, labels, scale, 200, 112), Loc.Tr("Food"));
        Add(controls, Box(left, labels, scale, 314, 128), Loc.Tr("Medical kits"));
        Add(controls, Box(left, labels, scale, 444, 128), Loc.Tr("Pack animals"));
        Add(controls, Box(left, labels, scale, 574, 138), Loc.Tr("Storage"));
        var production = player.Production;
        var depot = production.Machine(production.ShownMachine ?? production.OwnMachine);
        for (int i = 0; i < rows && _page * rows + i < members.Length; i++)
        {
            var entry = player.StealthView.PartyEntry(members[_page * rows + i]);
            float y = labels + (i + 1) * 30 * scale;
            Add(controls, Box(left, y, scale, 8, 190), entry.Name);
            if (!entry.Online) continue;
            if (_receiving ? entry.ReceivingAll : entry.GivingAll)
            {
                Add(controls, Box(left, y, scale, 200, 512), Loc.Tr("Full access"), colour: Mint);
                continue;
            }
            AddSupply(controls, Box(left, y, scale, 200, 112), entry, party.SupplyRevision, PartySupply.Food);
            AddSupply(controls, Box(left, y, scale, 314, 128), entry, party.SupplyRevision, PartySupply.Medicine);
            AddSupply(controls, Box(left, y, scale, 444, 128), entry, party.SupplyRevision, PartySupply.PackAnimals);
            AddSupply(controls, Box(left, y, scale, 574, 138), entry, party.SupplyRevision, PartySupply.Depot, depot);
        }
        float footer = top + 222 * scale;
        Add(controls, Box(left, footer, scale, 8, 528), Loc.Tr("Nearby use only. Sharing ends on disconnect."));
        AddPager(controls, pages, left + 267 * scale, footer, scale);
    }

    /// <summary>
    /// Binds a new depot grant to the displayed, managed inventory. Revoking it never requires reopening that storage.
    /// </summary>
    void AddSupply(List<UiControl> controls, UiRect box, PartyPlayerEntry entry, ulong revision, PartySupply flag,
        Simulation.Production.MachineSnapshot? depot = null)
    {
        bool on = ((_receiving ? entry.Receiving : entry.Giving) & flag) != 0;
        bool bind = flag == PartySupply.Depot && !on && !_receiving;
        if (bind && depot is not { IsStorageBuilding: true, SiteRevision: > 0, ControlRevision: > 0, StorageRevision: > 0 })
        {
            Add(controls, box, Loc.Tr("Open storage"));
            return;
        }

        void Change() => Send(PartyAction.SetSupply, entry.Id, new(flag, !on, revision, bind ? depot!.Site : null, bind ? depot!.SiteRevision : 0));
        Add(controls, box, on ? Loc.Tr("On") : Loc.Tr("Off"), _receiving ? null : Change, colour: on ? new(.56f, .92f, .67f, 1) : null);
    }

    /// <summary>
    /// Page controls shared by the party directory and the supply grid.
    /// </summary>
    void AddPager(List<UiControl> controls, int pages, float left, float footerTop, float scale)
    {
        if (_page > 0) Add(controls, Box(left, footerTop, scale, 275, 44), "‹", () => _page--);
        if (_page + 1 < pages) Add(controls, Box(left, footerTop, scale, 401, 44), "›", () => _page++);
        if (pages > 1) Add(controls, Box(left, footerTop, scale, 319, 82), Loc.Tr("{1,num}/{2,num}", _page + 1, pages));
    }

    /// <summary>
    /// Shows one report at a time. Travel uses the sampled location, not a tracking order or a grant on the patient.
    /// </summary>
    void AddRescue(List<UiControl> controls, float left, float top, float scale)
    {
        var marker = _rescue.Current;
        var at = new Vector3(marker.Position.X, 0, marker.Position.Y);
        var owner = player.StealthView.OwnerName(marker.Owner);
        string label = Loc.Tr("{1} · {2}", owner, marker.Name);
        Add(controls, Box(left, top, scale, 8, 110), PartyRescue.Caption(marker.Distress), colour: PartyRescue.Colour(marker.Distress));
        Add(controls, Box(left, top, scale, 118, 208), label);
        if (_rescue.Count > 1)
        {
            Add(controls, Box(left, top, scale, 328, 34), "‹", () => _rescue.Step(-1));
            Add(controls, Box(left, top, scale, 362, 70), Loc.Tr("{1,num}/{2,num}", _rescue.Index + 1, _rescue.Count));
            Add(controls, Box(left, top, scale, 432, 34), "›", () => _rescue.Step(1));
        }

        Add(controls, Box(left, top, scale, 470, 90), Loc.Tr("Locate"), () =>
        {
            _open = false;
            if (marker.Character.IsNone || player.WorldMap.MapTabShown) player.WorldMap.Locate(at);
            else player.CentreOn(marker.Character, follow: false);
        });
        var dispatch = Box(left, top, scale, 562, 150);
        if (player.Selected().Count == 0) Add(controls, dispatch, Loc.Tr("Select characters"));
        else Add(controls, dispatch, Loc.Tr("Send selected"), () => player.WorldMap.SendSelected(at));
    }

    /// <summary>
    /// Draws one member entry and its leader or self action buttons.
    /// </summary>
    void AddMemberRow(List<UiControl> controls, PartyView party, int index, float left, float rowTop, float scale)
    {
        var id = party.Members[index];
        string name = player.StealthView.OwnerName(id);
        Add(controls, Box(left, rowTop, scale, 8, 164), index == 0 ? Loc.Tr("{1} · {2}", name, Loc.Tr("Leader")) : name);
        if (id == Self)
        {
            Add(controls, Box(left, rowTop, scale, 174, 162), Loc.Tr("Leave party"), () => Send(PartyAction.Leave));
            return;
        }
        var peer = player.StealthView.PartyEntry(id);
        if (peer.Online)
        {
            var action = peer.GivingAll ? PartyAction.RevokeAll : PartyAction.GrantAll;
            void Toggle() => player.Say(new PartyCommand(action, id) { Tick = player.Session.CommandTick, TrustRevision = party.SupplyRevision });
            Add(controls, Box(left, rowTop, scale, 174, 142), peer.GivingAll ? Loc.Tr("End full access") : Loc.Tr("Grant full access"),
                Toggle, colour: peer.GivingAll ? Rose : Mint);
        }
        if (party.Members[0] != Self) return;

        Add(controls, Box(left, rowTop, scale, 318, 112), Loc.Tr("Make leader"), () => Send(PartyAction.Promote, id));
        Add(controls, Box(left, rowTop, scale, 432, 66), Loc.Tr("Kick"), () => Send(PartyAction.Kick, id));
    }

    /// <summary>
    /// Draws one online player entry and its invitation state.
    /// </summary>
    void AddOnlineRow(List<UiControl> controls, PartyView party, PartyPlayerEntry entry, bool canInvite, float left, float rowTop, float scale)
    {
        string text = entry.Faction.Length == 0 || entry.Name == entry.Faction ? entry.Name : Loc.Tr("{1} · {2}", entry.Name, entry.Faction);
        Add(controls, Box(left, rowTop, scale, 366, 200), text);
        if (party.OutgoingInvites.Contains(entry.Id))
            Add(controls, Box(left, rowTop, scale, 568, 144), Loc.Tr("Pending"));
        else if (canInvite)
            Add(controls, Box(left, rowTop, scale, 568, 144), Loc.Tr("Invite to party"), () => Send(PartyAction.Invite, entry.Id));
    }

    /// <summary>
    /// Computes a scaled row control box relative to the directory panel origin.
    /// </summary>
    static UiRect Box(float left, float top, float scale, float x, float width, float height = 30) =>
        new(left + x * scale, top, width * scale, height * scale);

    /// <summary>
    /// Adds a native button, label or panel background.
    /// </summary>
    void Add(List<UiControl> controls, UiRect box, string text, Action? action = null, bool panel = false, Vector4? colour = null)
    {
        string name = $"party-panel-{controls.Count}";
        if (action is not null) _actions.Add(name, action);
        controls.Add(new(name, action is not null ? "Button" : panel ? "Window" : "TextBox", box, text, action is null ? "" : name,
            action is null ? "" : "Kenshi_Button1Skin", true, TextStyle, panel ? new(.09f, .09f, .08f, .98f) : Vector4.Zero,
            TextColour: colour ?? new(.9f, .9f, .86f, 1), Pickable: action is not null || panel));
    }

    /// <summary>
    /// Sends the selected operation through the remote authority.
    /// </summary>
    void Send(PartyAction action, PlayerId target = default, PartySupplyChange? supply = null) =>
        player.Say(new PartyCommand(action, target) { Tick = player.Session.CommandTick, Supply = supply });
}
