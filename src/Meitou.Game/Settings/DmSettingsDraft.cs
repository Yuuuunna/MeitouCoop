using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Networking;

namespace Meitou.Game.Settings;

/// <summary>Edits independent mod revisions without touching the local config or the running mod.</summary>
sealed class DmSettingsDraft(SettingsMenu menu)
{
    /// <summary>Only mods with an unsubmitted edit or an outstanding receipt need a draft.</summary>
    readonly Dictionary<string, Draft> _drafts = new(StringComparer.Ordinal);

    /// <summary>Connection and authority snapshots used to build this frame's rows.</summary>
    RemoteGameSession? _connection;

    /// <summary>One coherent view of the server's settings.</summary>
    IReadOnlyDictionary<string, DmSettingsState>? _states;

    /// <summary>A pending edit belongs to the mod and snapshot it was made against.</summary>
    sealed class Draft(DmSettingsState state)
    {
        /// <summary>Authority at the time of the first edit.</summary>
        internal DmSettingsState State { get; } = state;

        /// <summary>Changed keys only.</summary>
        internal Dictionary<string, string> Changes { get; } = new(StringComparer.Ordinal);

        /// <summary>One outstanding submission for this mod.</summary>
        internal Task<DmSettingsState>? Pending { get; set; }
    }

    /// <summary>Refreshes drafts and completes receipts on the interface thread.</summary>
    internal void Refresh()
    {
        var connection = (menu.Player.Session as RemotePlayerSession)?.Connection;
        if (connection?.State.Disconnection is not null) connection = null;
        if (!ReferenceEquals(connection, _connection)) _drafts.Clear();
        _connection = connection;
        _states = connection?.DmSettings;

        foreach (var (id, draft) in _drafts)
        {
            if (draft.Pending is { IsCompleted: true } pending) Finish(draft, pending);
            if (draft.Pending is null && !ReferenceEquals(State(id), draft.State) && draft.Changes.Count != 0)
            {
                draft.Changes.Clear();
                menu.Notice = Loc.Tr("Submission failed.");
            }
            if (draft.Pending is null && draft.Changes.Count == 0) _drafts.Remove(id);
        }
    }

    /// <summary>The snapshot from which this mod's rows are built.</summary>
    internal DmSettingsState? State(string modId) => _states?.GetValueOrDefault(modId);

    /// <summary>Checks edit permission and membership in the server's schema.</summary>
    internal bool Editable(ModSetting setting) => !setting.ClientLocal && setting.Kind != ModSettingKind.Action
        && State(setting.Group.ModId) is { CanEdit: true } state && state.Values.ContainsKey(setting.Key);

    /// <summary>Value shown on the row, including any unsubmitted edit.</summary>
    internal string Value(ModSetting setting) => RemoteValue(setting.Group.ModId, setting.Key, setting.ClientLocal) ?? setting.Text;

    /// <summary>Uses a staged or authoritative switch to show dependent rows.</summary>
    internal bool Visible(ModSetting setting) =>
        RemoteValue(setting.Group.ModId, setting.VisibleWhen, setting.ClientLocal) is { } text ? text == "true" : setting.Visible;

    /// <summary>
    /// Local-only values always come from the client. Built-in server rows use the same staged values as mods.
    /// </summary>
    internal string? RemoteValue(string id, string key, bool clientLocal = false)
    {
        if (clientLocal) return null;
        var state = State(id);
        if (_drafts.TryGetValue(id, out var draft) && ReferenceEquals(state, draft.State) && draft.Changes.TryGetValue(key, out var text))
            return text;
        return state?.Values.GetValueOrDefault(key);
    }

    /// <summary>Stages a single value. A text editor may still hold a callback from an earlier snapshot.</summary>
    internal void Set(ModSetting setting, object value, DmSettingsState? expected = null)
    {
        if (!Editable(setting)) return;
        Set(setting.Group.ModId, setting.Key, setting.FormatChange(value), expected);
    }

    /// <summary>
    /// Stage against the exact revision that produced the control, including after a delayed drag or numeric edit.
    /// </summary>
    internal void Set(string id, string key, string text, DmSettingsState? expected)
    {
        if (State(id) is not { CanEdit: true } state || !state.Values.ContainsKey(key)) return;
        if (expected is not null && !ReferenceEquals(state, expected))
        {
            menu.Notice = Loc.Tr("Submission failed.");
            return;
        }

        if (!_drafts.TryGetValue(id, out var draft)) _drafts.Add(id, draft = new(state));
        if (draft.Pending is not null) return;
        if (text == state.Values[key]) draft.Changes.Remove(key);
        else draft.Changes[key] = text;
    }

    /// <summary>Adds server apply and cancel actions scoped to this mod.</summary>
    internal void AddActions(List<SettingsMenu.Entry> rows, string id, int depth = 1)
    {
        if (State(id) is not { CanEdit: true }) return;
        rows.Add(new("Server", Run: () => Apply(id), RunLabel: "Apply to server", Depth: depth));
        rows.Add(new("Cancel", Run: () => Cancel(id), Depth: depth));
    }

    /// <summary>Discards this mod's unsubmitted draft.</summary>
    void Cancel(string id)
    {
        if (_drafts.GetValueOrDefault(id)?.Pending is null) _drafts.Remove(id);
    }

    /// <summary>Submits only the selected mod's draft.</summary>
    void Apply(string id)
    {
        if (_connection is not { } connection || !_drafts.TryGetValue(id, out var draft)) return;
        if (draft.Pending is not null || draft.Changes.Count == 0 || !ReferenceEquals(State(id), draft.State)) return;
        try
        {
            draft.Pending = connection.ApplyDmSettingsAsync(id, draft.State.Revision, draft.Changes);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine("DM settings submission failed: " + error.Message);
            menu.Notice = Loc.Tr("Submission failed.");
        }
    }

    /// <summary>Clears accepted or superseded drafts and leaves rejected input available for correction.</summary>
    void Finish(Draft draft, Task<DmSettingsState> pending)
    {
        draft.Pending = null;
        if (!pending.IsCompletedSuccessfully)
        {
            Console.Error.WriteLine("DM settings submission did not complete: " + pending.Exception?.GetBaseException().Message);
            menu.Notice = Loc.Tr("Submission failed.");
            return;
        }

        var result = pending.Result.Result;
        if (result is DmSettingsResult.Saved or DmSettingsResult.Denied or DmSettingsResult.Stale) draft.Changes.Clear();
        menu.Notice = result == DmSettingsResult.Saved ? Loc.Tr("Saved") : Loc.Tr("Submission failed.");
    }
}
