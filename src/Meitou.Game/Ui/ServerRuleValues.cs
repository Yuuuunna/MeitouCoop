using System.Globalization;
using System.Text.Json;
using Meitou.Game.Settings;
using Meitou.Networking;
using Meitou.Runtime;
using Meitou.Simulation;
using Entry = Meitou.Game.SettingsMenu.Entry;

namespace Meitou.Game.Ui;

/// <summary>
/// Rebinds built-in controls to the server before grouping, search or page-wide actions capture their callbacks.
/// </summary>
sealed class ServerRuleValues(SettingsMenu menu)
{
    /// <summary>
    /// Built-in settings never pass through UserConfig, even temporarily.
    /// </summary>
    readonly DmSettingsDraft _draft = new(menu);

    /// <summary>
    /// Serialize a replicated fallback at most once per world snapshot while waiting for page data.
    /// </summary>
    (GameplayRules? Rules, JsonElement Json) _replicated;

    /// <summary>
    /// Each page owns its own submission and cancel buttons. A missing group or revoked grant leaves only values.
    /// </summary>
    internal void Bind(List<Entry> rows)
    {
        _draft.Refresh();
        string? group = null;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!GameplayMenu.Rows.TryGetValue(row.Label, out var field)) continue;
            group = field.Group;
            var state = _draft.State(group);
            string? text = _draft.RemoteValue(group, field.Key);
            if (field.Key == nameof(GameplayRules.GroundRepair) && text is not null && !row.Locked)
            {
                bool pending = (text == "true") != menu.Player.Session.AuthorityRules?.GroundRepair;
                row = row with { Tag = pending ? "Restart to apply" : "Needs restart", TagHot = pending };
            }
            rows[i] = state is { CanEdit: true } && text is not null && !row.Locked
                ? Editable(row, field, state)
                : Locked(row, field, text);
        }
        if (group is null || _draft.State(group) is not { CanEdit: true }) return;

        var actions = new List<Entry>();
        _draft.AddActions(actions, group, depth: 0);

        // Page-wide changes stage only server controls. Cancel must not leave unrelated local changes behind.
        if (group is GameplayMenu.Advanced or GameplayMenu.Fixes)
        {
            var owned = rows.Where(e => GameplayMenu.Rows.ContainsKey(e.Label)).ToList();
            actions.Add(group == GameplayMenu.Fixes ? menu.GamePages.AllFixes(owned) : menu.GamePages.AllChanges(owned));
        }
        rows.InsertRange(0, actions);
    }

    /// <summary>
    /// Keep submission reachable when a search filters out the page's buttons.
    /// </summary>
    internal void AddSearchActions(List<Entry> results, List<Entry> found)
    {
        if (found.Any(e => e.RunLabel == "Apply to server")) return;
        foreach (var row in found)
        {
            if (!GameplayMenu.Rows.TryGetValue(row.Label, out var field)) continue;
            _draft.AddActions(results, field.Group, depth: 0);
            return;
        }
    }

    /// <summary>
    /// Preserve the original ranges, markers, choice labels and display format but replace every read and write.
    /// </summary>
    Entry Editable(Entry row, GameplayMenu.Field field, DmSettingsState state)
    {
        string key = field.Key;
        string Read() => _draft.RemoteValue(field.Group, key) ?? state.Values[key];
        void Set(string text) => _draft.Set(field.Group, key, text, state);
        var bound = row with { Tag = row.Tag ?? "Server", Reset = null, Changed = false };
        if (row.Toggle is { } toggle)
        {
            return bound with { Toggle = toggle with
            {
                Get = () => SwitchOn(key, Read()),
                Set = on => Set(SwitchValue(key, on, state.Values[key])),
                Text = null,
            } };
        }
        if (row.Choice is { } choice)
        {
            return bound with { Choice = choice with
            {
                Current = () => int.Parse(Read(), CultureInfo.InvariantCulture),
                Choose = index => Set(index.ToString(CultureInfo.InvariantCulture)),
            } };
        }
        var slider = row.Slider!;
        return bound with { Slider = slider with
        {
            Get = () => Number(key, Read()),
            Set = value => Set(Round(field, Math.Clamp(value, slider.Min, slider.Max)).ToString("R", CultureInfo.InvariantCulture)),
        } };
    }

    /// <summary>
    /// The Meitou side of the animal option disables pickup; autosave is enabled by any positive interval.
    /// </summary>
    static bool SwitchOn(string key, string value) => key switch
    {
        nameof(GameplayRules.AutoSaveSeconds) => value != "0",
        nameof(GameplayRules.AnimalsPickUp) => value == "false",
        _ => value == "true",
    };

    /// <summary>
    /// Turning autosave back on restores the submitted interval, or the server default if previously disabled.
    /// </summary>
    static string SwitchValue(string key, bool on, string original)
    {
        if (key == nameof(GameplayRules.AutoSaveSeconds))
        {
            if (!on) return "0";
            return original == "0" ? "300" : original;
        }
        if (key == nameof(GameplayRules.AnimalsPickUp)) on = !on;
        return on ? "true" : "false";
    }

    /// <summary>
    /// Server intervals are seconds, whereas the gameplay slider is in minutes.
    /// </summary>
    static float Number(string key, string text) => float.Parse(text, CultureInfo.InvariantCulture) / (key == nameof(GameplayRules.AutoSaveSeconds) ? 60 : 1);

    /// <summary>
    /// Quantize drag and text input in the same units as the offline controls.
    /// </summary>
    static float Round(GameplayMenu.Field field, float value) => field.Key switch
    {
        nameof(GameplayRules.AutoSaveSeconds) => MathF.Round(value) * 60,
        nameof(GameplayRules.FastSpeed) or nameof(GameplayRules.FastestSpeed) => MathF.Round(value * 2) / 2,
        nameof(GameplayRules.SquadXp) or nameof(GameplayRules.OthersXp) => MathF.Round(value * 100) / 100,
        _ when field.Skill >= 0 => value < 0 ? SkillXp.Follows : MathF.Round(value * 100) / 100,
        _ when field.Group == GameplayMenu.Gameplay => MathF.Round(value * 20) / 20,
        _ => MathF.Round(value),
    };

    /// <summary>
    /// Before the control stream arrives or on an older server, display the replicated world rules without enabling editing.
    /// </summary>
    Entry Locked(Entry row, GameplayMenu.Field field, string? text)
    {
        text ??= Replicated(field);
        string value = text is null ? Loc.Tr("Unavailable") : Display(row, field.Key, text);
        return row with
        {
            Hint = row.Hint + "\n" + Loc.Tr("Server") + ": " + value + ". " + Loc.Tr("Controlled by the server."),
            Slider = null, Toggle = null, Choice = null, Run = null, Reset = null, Changed = false, Locked = true,
        };
    }

    /// <summary>
    /// Read-only value, including translated choices and the unmodified (not inverted) animal pick-up permission.
    /// </summary>
    static string Display(Entry row, string key, string text)
    {
        if (row.Toggle is not null)
        {
            bool on = key == nameof(GameplayRules.AutoSaveSeconds) ? text != "0" : text == "true";
            return Loc.Tr(on ? "On" : "Off");
        }
        if (row.Choice is { } choice) return Loc.Tr(choice.Options()[int.Parse(text, CultureInfo.InvariantCulture)]);
        float number = Number(key, text);
        return number < 0 ? Loc.Tr("Squad XP") : number.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Snapshot-only fallback for sessions without built-in DM pages.
    /// </summary>
    string? Replicated(GameplayMenu.Field field)
    {
        var session = menu.Player.Session;
        if (session.AuthorityRules is not { } rules) return null;
        if (!ReferenceEquals(_replicated.Rules, rules)) _replicated = (rules, JsonSerializer.SerializeToElement(rules));
        return field.Key switch
        {
            nameof(GameplayRules.MaxFactionSize) => session.CurrentSnapshot.MaxFactionSize.ToString(CultureInfo.InvariantCulture),
            nameof(GameplayRules.MaxSquadSize) => session.CurrentSnapshot.MaxSquadSize.ToString(CultureInfo.InvariantCulture),
            nameof(GameplayRules.MaxSquads) => session.CurrentSnapshot.MaxSquads.ToString(CultureInfo.InvariantCulture),
            nameof(GameplayRules.AttackSlots) => (rules.AttackSlots ?? 1).ToString(CultureInfo.InvariantCulture),
            _ when field.Skill >= 0 => (rules.SquadSkillXp.Length > field.Skill ? rules.SquadSkillXp[field.Skill] : rules.SquadXp)
                .ToString(CultureInfo.InvariantCulture),
            _ => _replicated.Json.GetProperty(field.Key).GetRawText(),
        };
    }
}
