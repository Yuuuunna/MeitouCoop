using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Localisation;
using Meitou.Simulation;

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
    /// Group edits are opt-in and expire when the selection changes.
    /// </summary>
    string? _batchSite;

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
        if (View is not { } party) return;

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
        float scale = MathF.Min(player.UiScale, (player.Width - 16) / 720f);
        float left = player.Width - 8 * player.UiScale - 720 * scale;

        Add(controls, Box(left, top, scale, 0, 720, _rescue.Count > 0 ? 294 : 258), "", panel: true);
        if (_rescue.Count > 0) AddRescue(controls, left, top + 258 * scale, scale);
        float headerTop = top + 4 * scale;
        Add(controls, Box(left, headerTop, scale, 626, 86), Loc.Tr("Close"), () => _open = false);
        if (party.Members.Count == 0) _assets = _supplies = false;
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
        Add(controls, Box(left, headerTop, scale, 12, 342), Loc.Tr("Party members"));
        Add(controls, Box(left, headerTop, scale, 368, 254), Loc.Tr("Online players"));

        bool canInvite = CanSendInvites(party);
        for (int i = 0; i < Rows; i++)
        {
            int index = _page * Rows + i;
            float rowTop = top + (38 + 30 * i) * scale;
            if (index < party.Members.Count) AddMemberRow(controls, party, index, left, rowTop, scale);
            if (index < online.Length) AddOnlineRow(controls, party, online[index], canInvite, left, rowTop, scale);
        }

        float footerTop = top + 222 * scale;
        if (party.Members.Count > 0) Add(controls, Box(left, footerTop, scale, 8, 200), Loc.Tr("Supplies"), () => SupplyTab(true));
        if (party.Members.Count > 0)
            Add(controls, Box(left, footerTop, scale, 476, 236), Loc.Tr("Building access"), () => { _assets = true; _page = 0; });
        AddPager(controls, pages, left, footerTop, scale);
    }

    /// <summary>
    /// Opens the roster or supply grid at its first page.
    /// </summary>
    void SupplyTab(bool supplies)
    {
        _assets = false;
        _batchSite = null;
        _supplies = supplies;
        _receiving = false;
        _page = 0;
    }

    /// <summary>
    /// One teammate at a time. The focused building and permission versions are captured by the button, never resolved again on click.
    /// </summary>
    void AddAssets(List<UiControl> controls, PartyView party, float left, float top, float scale)
    {
        var members = party.Members.Where(id => id != Self).ToArray();
        _page = Math.Clamp(_page, 0, members.Length - 1);
        var peer = player.StealthView.PartyEntry(members[_page]);
        var snapshot = player.Session.CurrentSnapshot;
        string? id = player.BuildingSelection.BuildingFocus()?.SiteId ?? player.Production.ShownMachine;
        var site = snapshot.Buildings.FirstOrDefault(s => s.Id == id);
        var machine = player.Production.Machine(id);
        var grant = id is null ? null : party.Received(Self, id);
        if (grant?.Manager != peer.Id) grant = null;
        if (id is not null && party.Received(peer.Id, id) is { } outgoing) grant = outgoing;
        bool edit = site is { WallParent: null } && party.ManagedFactions.Contains(site.Owner);
        Add(controls, Box(left, top + 4 * scale, scale, 8, 180), Loc.Tr("Party members"), () => SupplyTab(false));
        Add(controls, Box(left, top + 4 * scale, scale, 192, 420), Loc.Tr("{1} · {2}", edit ? Loc.Tr("I share") : Loc.Tr("Shared with me"), peer.Name));
        AddPager(controls, members.Length, left, top + 222 * scale, scale);
        if (site is null || !edit && grant is null)
        {
            Add(controls, Box(left, top + 78 * scale, scale, 8, 704), Loc.Tr("Select a building to share"));
            return;
        }

        if (_batchSite != id || !edit) _batchSite = null;
        bool batch = _batchSite is not null;
        Add(controls, Box(left, top + 38 * scale, scale, 8, 460), site.CustomName ?? site.Name);
        if (edit && site.OutpostNumber > 0)
            Add(controls, Box(left, top + 38 * scale, scale, 470, 242), batch ? Loc.Tr("Whole outpost") : Loc.Tr("This building"),
                () => _batchSite = batch ? null : id);
        Switch(0, SiteRight.Build, Loc.Tr("Construction work"));
        Switch(1, SiteRight.Repair, Loc.Tr("Repair building"));
        if (site.LevelPlacement is null)
        {
            Switch(2, SiteRight.Upgrade, Loc.Tr("Upgrade building"));
            if (!batch && grant?.Persistent != true) Switch(3, SiteRight.Demolish, Loc.Tr("Allow demolition"));
        }
        Switch(10, SiteRight.Enter, Loc.Tr("Private entry"));
        if (snapshot.Doors.Keys.Any(d => d.Building == site.Id)) Switch(11, SiteRight.Doors, Loc.Tr("Open and close doors"));
        if (snapshot.Beds.Any(b => b.Id == site.Id + "@bed0")) Switch(4, SiteRight.Bed, Loc.Tr("Use bed"));
        else if (machine is not null) MachineRights();

        if (!batch && (site.OutpostNumber > 0 || (grant?.Rights & (SiteRight.Place | SiteRight.Technology)) > 0))
        {
            Switch(12, SiteRight.Place, Loc.Tr("Place buildings"));
            Switch(13, SiteRight.Technology, Loc.Tr("Use blueprints"));
        }
        if (site.LevelPlacement is null && grant is not null && (grant.Rights & SiteRight.Demolish) == 0)
            Switch(14, SiteRight.None, Loc.Tr("Keep access"));
        string duration = grant?.Persistent == true ? Loc.Tr("Saved until revoked or either player leaves the party.")
            : Loc.Tr("Access ends on disconnect. Withdrawals require viewing stock.");
        Add(controls, Box(left, top + 190 * scale, scale, 8, 704), batch
            ? Loc.Tr("Applies to existing buildings only. Individual switches can override it.")
            : duration);

        void MachineRights()
        {
            Switch(4, SiteRight.View, Loc.Tr("View stock"));
            Switch(5, SiteRight.Deposit, Loc.Tr("Deposit items"));
            Switch(6, SiteRight.Withdraw, Loc.Tr("Withdraw items"));
            Switch(7, SiteRight.Haul, Loc.Tr("Automatic hauling"));
            if (machine?.IsStorage == true || (grant?.Rights & (SiteRight.Arrange | SiteRight.Settings)) > 0)
            {
                Switch(8, SiteRight.Arrange, Loc.Tr("Arrange"));
                Switch(9, SiteRight.Settings, Loc.Tr("Storage settings"));
            }
            else
            {
                bool research = machine is { TechLevel: > 0 } || (grant?.Rights & SiteRight.Research) > 0;
                if (research) Switch(8, SiteRight.Research, Loc.Tr("Research work"));
                else if (machine!.Operable || (grant?.Rights & SiteRight.Operate) > 0) Switch(8, SiteRight.Operate, Loc.Tr("Operate machine"));
                if (machine?.Craft is not null || (grant?.Rights & SiteRight.Queue) > 0)
                    Switch(9, SiteRight.Queue, Loc.Tr("Manage craft queue"));
            }
        }

        void Switch(int index, SiteRight right, string label)
        {
            bool lifetime = right == SiteRight.None;
            bool on = lifetime ? grant?.Persistent == true : ((grant?.Rights ?? SiteRight.None) & right) != 0;
            var box = Box(left, top + (68 + 30 * (index / 4)) * scale, scale, 8 + index % 4 * 176, 174);
            var change = new SiteChange(site.Id, site.SiteRevision, party.SupplyRevision, right, !on) { DurationOnly = lifetime };
            void Submit(SiteChange request) => player.Say(new PartyCommand(PartyAction.SetAsset, peer.Id)
                { Tick = player.Session.CommandTick, Asset = request });
            void SendChange() => Submit(change);
            void Toggle()
            {
                if (batch)
                {
                    var targets = snapshot.Buildings.Where(b => b.OutpostNumber == site.OutpostNumber && b.Owner == site.Owner && b.WallParent is null)
                        .Select(b => new SiteTarget(b.Id, b.SiteRevision)).Take(2049).ToArray();
                    if (targets.Length > 2048)
                    {
                        player.Confirm(label, Loc.Tr("More than 2048 buildings. Select a single building."), () => _batchSite = null);
                        return;
                    }
                    var prompt = Loc.Tr("{1} · {2} · {3}", peer.Name, label, on ? Loc.Tr("Off") : Loc.Tr("On"));
                    player.Confirm(Loc.Tr("Whole outpost"), prompt, () => Submit(change with { Town = site.OutpostNumber, Batch = targets }));
                    return;
                }
                if (lifetime && !on)
                    player.Confirm(label, Loc.Tr("Saved until revoked or either player leaves the party."), SendChange);
                else if (right == SiteRight.Demolish && !on)
                    player.Confirm(Loc.Tr("Allow demolition"), Loc.Tr("Allow {1} to dismantle {2}?", peer.Name, site.CustomName ?? site.Name), SendChange);
                else SendChange();
            }
            Add(controls, box, Loc.Tr("{1} · {2}", label, on ? Loc.Tr("On") : Loc.Tr("Off")), edit && (peer.Online || on) ? Toggle : null,
                colour: on ? new(.56f, .92f, .67f, 1) : null);
        }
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
        if (party.Members[0] != Self) return;

        Add(controls, Box(left, rowTop, scale, 174, 112), Loc.Tr("Make leader"), () => Send(PartyAction.Promote, id));
        Add(controls, Box(left, rowTop, scale, 288, 66), Loc.Tr("Kick"), () => Send(PartyAction.Kick, id));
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
