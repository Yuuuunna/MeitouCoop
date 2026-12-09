using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.Networking;

namespace Meitou.Game.Settings;

/// <summary>Edits a revision of server settings without touching either the local config or the running mod.</summary>
sealed class DmSettingsDraft(SettingsMenu menu)
{
    /// <summary>The settings changed since the last authoritative snapshot.</summary>
    readonly Dictionary<string, string> _changes = new(StringComparer.Ordinal);

    /// <summary>The current UI snapshot, retained while the entries for one frame are built.</summary>
    DmSettingsState? _state;

    /// <summary>At most one explicitly applied patch per page.</summary>
    Task<DmSettingsState>? _pending;

    /// <summary>The remote session providing this page's settings.</summary>
    RemoteGameSession? Connection => (menu.Player.Session as RemotePlayerSession)?.Connection;

    /// <summary>Reads authoritative values and reports the result on the interface's own thread.</summary>
    internal void Refresh()
    {
        var connection = Connection;
        var state = connection is not null && connection.State.Disconnection is null ? connection.DmSettings : null;
        if (_pending is { IsCompleted: true } pending)
        {
            _pending = null;
            Finish(pending);
        }
        if (state?.Revision != _state?.Revision && _changes.Count != 0)
        {
            _changes.Clear();
            menu.Notice = Loc.Tr("Submission failed.");
        }
        _state = state;
    }

    /// <summary>Checks this setting against the authenticated capability and the server's schema.</summary>
    internal bool Editable(ModSetting setting) => !setting.ClientLocal &&
        setting.Group.ModId == DmSettingsProtocol.ModId && _state is { CanEdit: true } state && state.Values.ContainsKey(setting.Key);

    /// <summary>Value shown on a switch or slider, including any unsubmitted draft.</summary>
    internal string Value(ModSetting setting) => !setting.ClientLocal && setting.Group.ModId == DmSettingsProtocol.ModId &&
        _changes.TryGetValue(setting.Key, out var text) ? text : setting.Text;

    /// <summary>Allows a draft switch to reveal or hide its dependent sliders.</summary>
    internal bool Visible(ModSetting setting) => !setting.ClientLocal && setting.Group.ModId == DmSettingsProtocol.ModId &&
        _changes.TryGetValue(setting.VisibleWhen, out var text) ? text == "true" : setting.Visible;

    /// <summary>Stages a single validated value. Returning to the authoritative value removes that edit.</summary>
    internal void Set(ModSetting setting, object value)
    {
        if (_pending is not null || !Editable(setting)) return;
        string text = setting.FormatChange(value);
        if (text == _state!.Values[setting.Key]) _changes.Remove(setting.Key);
        else _changes[setting.Key] = text;
    }

    /// <summary>Adds the server apply and cancel actions to the existing mod group.</summary>
    internal void AddActions(List<SettingsMenu.Entry> rows, ModSettingsGroup group)
    {
        if (group.ModId != DmSettingsProtocol.ModId || _state is not { CanEdit: true }) return;
        rows.Add(new("Server", Run: Apply, RunLabel: "Apply to server", Depth: 1));
        rows.Add(new("Cancel", Run: Cancel, Depth: 1));
    }

    /// <summary>Discards edits that have not been submitted.</summary>
    void Cancel()
    {
        if (_pending is null) _changes.Clear();
    }

    /// <summary>Submits only the staged settings and never automatically retries a mutation.</summary>
    void Apply()
    {
        if (_pending is not null || _state is not { CanEdit: true } state || _changes.Count == 0) return;
        if (Connection is not { } connection) return;
        try
        {
            _pending = connection.ApplyDmSettingsAsync(state.Revision, _changes);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine("DM settings submission failed: " + error.Message);
            menu.Notice = Loc.Tr("Submission failed.");
        }
    }

    /// <summary>Successful or superseded drafts are cleared; storage failure leaves a draft available to retry.</summary>
    void Finish(Task<DmSettingsState> pending)
    {
        if (!pending.IsCompletedSuccessfully)
        {
            Console.Error.WriteLine("DM settings submission did not complete: " + pending.Exception?.GetBaseException().Message);
            menu.Notice = Loc.Tr("Submission failed.");
            return;
        }

        var reply = pending.Result;
        if (reply.Result is DmSettingsResult.Saved or DmSettingsResult.Denied or DmSettingsResult.Stale) _changes.Clear();
        menu.Notice = reply.Result == DmSettingsResult.Saved ? Loc.Tr("Saved") : Loc.Tr("Submission failed.");
    }
}
