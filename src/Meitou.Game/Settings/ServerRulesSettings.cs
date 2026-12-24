using Meitou.Game.Host.Replica;
using Meitou.Simulation.Replication.Protocol;
using Meitou.Simulation.Session;

namespace Meitou.Game.Settings;

/// <summary>
/// The Controls, Advanced, Gameplay and Fixes pages' server drafts. Local settings and actual mods do not use these drafts.
/// </summary>
sealed class ServerRulesSettings
{
    /// <summary>
    /// The observed revision and changed values of one page.
    /// </summary>
    sealed record Draft(long Revision, Dictionary<string, string> Values);

    /// <summary>
    /// Every open draft, keyed by the server's page ID.
    /// </summary>
    readonly Dictionary<string, Draft> _drafts = new(StringComparer.Ordinal);

    /// <summary>
    /// The replica, world and pending page, if one is waiting for its server response.
    /// </summary>
    ReplicaConnection? _connection;
    long _epoch;
    string? _submitting;

    /// <summary>
    /// Builds the server section in the actual four settings tabs, even with zero installed mods.
    /// </summary>
    internal void AddRows(SettingsMenu menu, int index, List<SettingsMenu.Entry> rows)
    {
        if (Page(index) is not { } id) return;
        if (menu.Player.Session is not ReplicaSession replica || replica.Link.State != LinkState.Seated)
        {
            Scope(null, 0);
            return;
        }

        var connection = replica.Connection;
        long epoch = replica.CurrentSnapshot.Epoch;
        Scope(connection, epoch);
        var view = connection.ServerRuleSettings.Poll(epoch, connection.AskServerRules);
        Finish(menu, view.Outcome);

        bool admin = connection.IsAdmin;
        if (!admin) _drafts.Clear();

        var page = view.Pages?.FirstOrDefault(p => string.Equals(p.Group.ModId, id, StringComparison.Ordinal));
        var server = new List<SettingsMenu.Entry> { new(Loc.Tr("Server settings")) };
        if (page is null)
        {
            server.Add(new(view.Pages is null ? Loc.Tr("Waiting for server settings.") : Loc.Tr("This server has no settings for this page."),
                Locked: true));
        }
        else
        {
            AddPage(menu, connection, page, rows, server, admin, view.Pending);
        }

        rows.InsertRange(0, server);
    }

    /// <summary>
    /// Removes duplicate local rows and inserts staged widgets and the independent Apply and Cancel actions.
    /// </summary>
    void AddPage(SettingsMenu menu, ReplicaConnection connection, ServerRulePageView page, List<SettingsMenu.Entry> local,
        List<SettingsMenu.Entry> server, bool admin, bool pending)
    {
        var group = page.Group;
        _drafts.TryGetValue(group.ModId, out var draft);
        bool stale = draft is not null && draft.Revision != page.Revision;
        bool editable = admin && !pending && !stale;

        var mirrored = group.Entries.Select(e => e.Label).ToHashSet(StringComparer.Ordinal);
        var localByLabel = local.ToLookup(row => row.Label, StringComparer.Ordinal);
        local.RemoveAll(r => mirrored.Contains(r.Label) || r.Label is "All fixes" or "All gameplay changes");

        string? status = !admin ? Loc.Tr("Log in as a server admin (F10) to change server mod settings.")
            : stale ? Loc.Tr("Server settings changed. Cancel this draft before editing again.")
            : pending ? Loc.Tr("Applying server settings.")
            : null;
        if (status is not null) server.Add(new(status, Locked: true, GroupId: group.ModId));

        var fields = group.Entries.Select(e => Field(connection, page, e, editable, localByLabel[e.Label].FirstOrDefault())).ToList();
        if (editable && fields.Any(e => e.Toggle is { Remaster: true }))
        {
            string label = group.ModId == ServerRulePages.Fixes ? "All fixes" : "All gameplay changes";
            server.Add(menu.PageSidesEntry(fields, label, Loc.Tr("Only changes this server draft until you apply it."), "setting"));
        }
        server.AddRange(fields);

        if (admin) AddActions(menu, connection, page, server, draft, editable, pending);
    }

    /// <summary>
    /// Supplies a staged row to the common slider, switch and choice implementation, carrying over the local row's help and side labels.
    /// </summary>
    SettingsMenu.Entry Field(ReplicaConnection connection, ServerRulePageView page, ServerModSettingEntry entry, bool editable,
        SettingsMenu.Entry? local)
    {
        string Read() => _drafts.TryGetValue(page.Group.ModId, out var draft) && draft.Values.TryGetValue(entry.Key, out var value)
            ? value : entry.Value;
        var row = ModSettingsRows.ServerSettingEntry(entry, $"server-rule:{page.Group.ModId}:{entry.Key}", Read,
            value => Stage(connection, page, entry, value));

        if (row.Toggle is { } toggle && local?.Toggle is { Remaster: true } sides)
            row = row with { Toggle = toggle with { Remaster = true, OnOff = sides.OnOff } };

        if (entry.Key == "DyeAllGear" && row.Choice is { } choice && local?.Choice is { } dye)
            row = row with { Choice = choice with { Options = dye.Options } };

        return row with
        {
            Hint = entry.Hint ?? local?.Hint ?? "",
            Changed = Read() != entry.Value,
            Locked = !editable,
            GroupId = page.Group.ModId,
        };
    }

    /// <summary>
    /// Keeps an edit local to the open world and page until Apply is selected.
    /// </summary>
    void Stage(ReplicaConnection connection, ServerRulePageView page, ServerModSettingEntry entry, string value)
    {
        if (_connection != connection || !connection.IsAdmin || _submitting is not null) return;

        string id = page.Group.ModId;
        if (!_drafts.TryGetValue(id, out var draft)) _drafts[id] = draft = new(page.Revision, new(StringComparer.Ordinal));
        if (draft.Revision != page.Revision) return;

        if (value == entry.Value) draft.Values.Remove(entry.Key);
        else draft.Values[entry.Key] = value;

        if (draft.Values.Count == 0) _drafts.Remove(id);
    }

    /// <summary>
    /// Adds the legacy per-page confirmation and local-only discard.
    /// </summary>
    void AddActions(SettingsMenu menu, ReplicaConnection connection, ServerRulePageView page, List<SettingsMenu.Entry> rows,
        Draft? draft, bool editable, bool pending)
    {
        string id = page.Group.ModId;
        rows.Add(new(Loc.Tr("Apply to server"), Run: () => Apply(menu, connection, id), Locked: !editable || draft is null, GroupId: id));
        rows.Add(new(Loc.Tr("Cancel"), Run: () => _drafts.Remove(id), Locked: pending || draft is null, GroupId: id));
    }

    /// <summary>
    /// Sends a copy of one draft, after checking current connection authority again.
    /// </summary>
    void Apply(SettingsMenu menu, ReplicaConnection connection, string page)
    {
        if (_connection != connection || !connection.IsAdmin || _submitting is not null || !_drafts.TryGetValue(page, out var draft)) return;

        var edit = new ServerRulePageEdit(_epoch, page, draft.Revision, new Dictionary<string, string>(draft.Values, StringComparer.Ordinal));
        if (connection.ServerRuleSettings.Submit(edit, connection.ApplyServerRules)) _submitting = page;
        else menu.Notice = Loc.Tr("Could not apply server settings.");
    }

    /// <summary>
    /// Clears only the approved page on success, and explains errors without losing another page's draft.
    /// </summary>
    void Finish(SettingsMenu menu, HostResult? outcome)
    {
        if (outcome is null || _submitting is not { } page) return;

        _submitting = null;
        if (outcome == HostResult.Ok) _drafts.Remove(page);

        menu.Notice = outcome switch
        {
            HostResult.Ok => Loc.Tr("Saved"),
            HostResult.NotAdmin => Loc.Tr("Log in as a server admin (F10) to change server mod settings."),
            HostResult.SettingsChanged => Loc.Tr("Server settings changed. Cancel this draft before editing again."),
            _ => Loc.Tr("Could not apply server settings."),
        };
    }

    /// <summary>
    /// Discards the prior server or world's drafts on reconnect or load.
    /// </summary>
    void Scope(ReplicaConnection? connection, long epoch)
    {
        if (_connection == connection && _epoch == epoch) return;

        _connection = connection;
        _epoch = epoch;
        _submitting = null;
        _drafts.Clear();
    }

    /// <summary>
    /// The same four tabs used by the legacy settings dialog.
    /// </summary>
    static string? Page(int index) => index switch
    {
        SettingsMenu.ControlsPageIndex => ServerRulePages.Controls,
        SettingsMenu.AdvancedPageIndex => ServerRulePages.Advanced,
        6 => ServerRulePages.Gameplay,
        7 => ServerRulePages.Fixes,
        _ => null,
    };
}
