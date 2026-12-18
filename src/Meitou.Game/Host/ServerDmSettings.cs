using System.Globalization;
using System.Text;
using System.Text.Json;
using Meitou.Game.Multiplayer;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Replication.Protocol;
using Meitou.Simulation.Session;

namespace Meitou.Game.Host;

/// <summary>
/// Authority server manager for live DM/admin and RCON code-mod settings (<c>&lt;data&gt;/multiplayer/mod-settings.json</c>):
/// restores persisted settings, serves the built-in pages and applies their edits on the server frame thread. Actual code-mod settings alone
/// are replicated in <see cref="World.ServerModSettings"/>; the built-in pages have their own scoped query.
/// </summary>
sealed class ServerDmSettings
{
    static readonly JsonSerializerOptions WriteJsonOptions = new() { WriteIndented = true };

    readonly Dictionary<string, Dictionary<string, string>> _saved;
    readonly string _filePath;
    IReadOnlyList<ServerModSettingGroup> _snapshot = WorldRules.EmptyModSettings;

    /// <summary>
    /// The revisions of the built-in pages; changing any effective value makes its old drafts stale.
    /// </summary>
    readonly Dictionary<string, long> _pageRevisions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A monotonic revision source, including groups that are removed and registered again.
    /// </summary>
    long _pageRevision;

    /// <summary>
    /// Creates a server mod-settings manager backed by <paramref name="filePath"/> (default: <see cref="ServerFiles.ModSettings"/>).
    /// </summary>
    public ServerDmSettings(string? filePath = null)
    {
        _filePath = filePath ?? ServerFiles.ModSettings;
        _saved = LoadFile(_filePath);
    }

    /// <summary>
    /// Latest immutable snapshot of all server code-mod settings for <see cref="World.ServerModSettings"/> and <see cref="HostAnswers"/>.
    /// </summary>
    public IReadOnlyList<ServerModSettingGroup> Snapshot => _snapshot;

    /// <summary>
    /// The administrator panel's built-in pages, independent of installed code mods.
    /// </summary>
    internal IReadOnlyList<ServerRulePageView> Pages() =>
        [.. _snapshot.Where(g => ServerRulePages.IsBuiltIn(g.ModId)).Select(g => new ServerRulePageView(_pageRevisions[g.ModId], g))];

    /// <summary>
    /// Saved setting values for <paramref name="modId"/> from <c>multiplayer/mod-settings.json</c>, or null when none were persisted.
    /// </summary>
    public IReadOnlyDictionary<string, string>? SavedFor(string modId) =>
        _saved.TryGetValue(modId, out var values) ? values : null;

    /// <summary>
    /// Rebuilds <see cref="Snapshot"/> from the currently registered <paramref name="groups"/> and assigns it onto <paramref name="world"/> so
    /// <c>RuleViews.Publish</c> broadcasts any change to connected seats on the next send frame.
    /// </summary>
    public IReadOnlyList<ServerModSettingGroup> Refresh(
        IReadOnlyList<ModSettingsGroup> groups,
        IReadOnlyList<LoadedMod> loadedMods,
        IReadOnlySet<string>? extraServerOnly,
        World? world)
    {
        if (groups.Count == 0)
        {
            _snapshot = WorldRules.EmptyModSettings;
            if (world is not null) world.ServerModSettings = _snapshot;
            return _snapshot;
        }

        var serverOnlyById = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in loadedMods)
        {
            bool serverOnly = mod.Manifest.ServerOnly
                || extraServerOnly?.Contains(mod.Manifest.Id) == true
                || extraServerOnly?.Contains(mod.Info.Name) == true;
            if (serverOnly) serverOnlyById.Add(mod.Manifest.Id);
        }

        var list = new List<ServerModSettingGroup>(groups.Count);
        foreach (var group in groups)
        {
            var entries = new List<ServerModSettingEntry>();
            foreach (var setting in group.Settings)
            {
                if (setting.Kind == ModSettingKind.Action || setting.Look) continue;
                entries.Add(ToEntry(group, setting));
            }

            if (entries.Count == 0) continue;
            list.Add(new ServerModSettingGroup(group.ModId, group.Name, ServerRulePages.IsBuiltIn(group.ModId) || serverOnlyById.Contains(group.ModId), entries));
        }

        foreach (var group in list)
        {
            if (!ServerRulePages.IsBuiltIn(group.ModId)) continue;

            var previous = _snapshot.FirstOrDefault(g => g.ModId == group.ModId);
            if (previous is null || !previous.Entries.Select(e => (e.Key, e.Value)).SequenceEqual(group.Entries.Select(e => (e.Key, e.Value))))
                _pageRevisions[group.ModId] = ++_pageRevision;
        }

        _snapshot = list.Count == 0 ? WorldRules.EmptyModSettings : list;
        if (world is not null)
        {
            var mods = list.Where(g => !ServerRulePages.IsBuiltIn(g.ModId)).ToArray();
            world.ServerModSettings = mods.Length == 0 ? WorldRules.EmptyModSettings : mods;
        }

        return _snapshot;
    }

    /// <summary>
    /// Records an in-process change to <paramref name="setting"/>, persists <c>multiplayer/mod-settings.json</c>, and refreshes
    /// <see cref="World.ServerModSettings"/>.
    /// </summary>
    public void NoteChanged(
        ModSetting setting,
        IReadOnlyList<ModSettingsGroup> groups,
        IReadOnlyList<LoadedMod> loadedMods,
        IReadOnlySet<string>? extraServerOnly,
        World? world)
    {
        if (setting.Kind == ModSettingKind.Action || setting.Look) return;

        KeepSetting(setting);
        SaveFile();
        Refresh(groups, loadedMods, extraServerOnly, world);
    }

    /// <summary>
    /// Validates and applies a live DM/admin or RCON setting modification (<paramref name="value"/>, or <c>--reset</c> to restore default),
    /// persists to disk, and updates <paramref name="world"/> for immediate broadcast to all seats.
    /// </summary>
    public HostResult TrySet(
        IReadOnlyList<ModSettingsGroup> groups,
        IReadOnlyList<LoadedMod> loadedMods,
        IReadOnlySet<string>? extraServerOnly,
        World? world,
        string modQuery,
        string keyQuery,
        string value,
        string actorName,
        out string message)
    {
        var group = FindGroup(groups, modQuery);
        if (group is null)
        {
            message = $"no mod with settings matching '{modQuery}'";
            return HostResult.BadText;
        }

        var setting = group.Settings.FirstOrDefault(s =>
            s.Kind != ModSettingKind.Action && !s.Look && string.Equals(s.Key, keyQuery, StringComparison.OrdinalIgnoreCase));
        if (setting is null)
        {
            message = $"mod '{group.ModId}' has no server setting '{keyQuery}'";
            return HostResult.BadText;
        }

        if (ServerRulePages.IsBuiltIn(group.ModId))
        {
            var result = StoreBuiltIn(setting, value, actorName, out message);
            if (result == HostResult.Ok) Refresh(groups, loadedMods, extraServerOnly, world);
            return result;
        }

        try
        {
            if (string.Equals(value, "--reset", StringComparison.OrdinalIgnoreCase))
            {
                setting.Reset();
            }
            else if (!ApplyValue(setting, value))
            {
                message = $"invalid value '{value}' for {group.ModId}.{setting.Key} ({DescribeConstraint(setting)})";
                return HostResult.BadText;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"mods      setting {group.ModId}.{setting.Key} failed: {e}");
            message = $"{group.ModId}.{setting.Key} failed: {e.GetBaseException().Message}";
            return HostResult.Failed;
        }

        KeepSetting(setting);
        SaveFile();
        Refresh(groups, loadedMods, extraServerOnly, world);
        string updated = setting.Text;
        Console.WriteLine($"mods      setting {group.ModId}.{setting.Key} = {updated} (by {actorName})");
        message = $"{group.ModId}.{setting.Key} = {updated}";
        return HostResult.Ok;
    }

    /// <summary>
    /// Rejects old worlds and stale, empty or unknown pages before validating the entire submitted draft.
    /// </summary>
    internal HostResult TrySetPage(
        IReadOnlyList<ModSettingsGroup> groups, IReadOnlyList<LoadedMod> loadedMods, IReadOnlySet<string>? extraServerOnly,
        World? world, ServerRulePageEdit edit, string actor)
    {
        if (world is null || world.Epoch != edit.WorldEpoch) return HostResult.SettingsChanged;
        if (edit.Values.Count is 0 or > 64 || !ServerRulePages.IsBuiltIn(edit.Page) || FindGroup(groups, edit.Page) is not { } group)
            return HostResult.BadText;

        if (!_pageRevisions.TryGetValue(group.ModId, out long revision) || revision != edit.Revision) return HostResult.SettingsChanged;

        var result = StoreBuiltInPage(group, edit.Values, actor, out _);
        if (result == HostResult.Ok) Refresh(groups, loadedMods, extraServerOnly, world);
        return result;
    }

    /// <summary>
    /// A normalized change and the effective value to recover if activation unexpectedly throws.
    /// </summary>
    sealed record PageChange(ModSetting Setting, string Value, bool Reset, object? Prior);

    /// <summary>
    /// RCON's single built-in edit uses the same write-before-activate transaction as the four pages.
    /// </summary>
    HostResult StoreBuiltIn(ModSetting setting, string value, string actor, out string message) =>
        StoreBuiltInPage(setting.Group, new Dictionary<string, string> { [setting.Key] = value }, actor, out message);

    /// <summary>
    /// Validates every submitted field, then writes one file before activating any of them.
    /// </summary>
    HostResult StoreBuiltInPage(ModSettingsGroup group, IReadOnlyDictionary<string, string> values, string actor, out string message)
    {
        var changes = new List<PageChange>(values.Count);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            var setting = group.Settings.FirstOrDefault(s => s.Kind != ModSettingKind.Action && !s.Look
                && string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
            bool reset = string.Equals(value, "--reset", StringComparison.OrdinalIgnoreCase);
            string? normalized = setting is null ? null : reset ? setting.DefaultText : setting.NormalizeServerValue(value);
            if (setting is null || !keys.Add(key) || normalized is null)
            {
                message = $"invalid server setting {group.ModId}.{key}";
                return HostResult.BadText;
            }

            changes.Add(new(setting, normalized, reset, setting.Get()));
        }

        string id = group.ModId;
        _saved.TryGetValue(id, out var prior);
        var edited = prior is null ? new(StringComparer.Ordinal) : new Dictionary<string, string>(prior, StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change.Reset) edited.Remove(change.Setting.Key);
            else edited[change.Setting.Key] = change.Value;
        }

        SetPageValues(id, edited);
        if (!SaveFile())
        {
            SetPageValues(id, prior);
            message = $"{id} was not saved";
            return HostResult.Failed;
        }

        if (!ActivatePage(id, changes, prior))
        {
            message = $"{id} could not be applied";
            return HostResult.Failed;
        }

        message = changes.Count == 1 ? $"{id}.{changes[0].Setting.Key} = {changes[0].Setting.Text}" : $"{id}: applied {changes.Count} settings";
        Console.WriteLine($"server    {message} (by {actor})");
        return HostResult.Ok;
    }

    /// <summary>
    /// Activates a saved transaction and restores both the effective values and saved page if a setter unexpectedly fails.
    /// </summary>
    bool ActivatePage(string id, List<PageChange> changes, Dictionary<string, string>? prior)
    {
        int applied = 0;
        try
        {
            foreach (var change in changes)
            {
                applied++;
                if (!change.Setting.Load(change.Value)) throw new InvalidOperationException($"Cannot load {change.Setting.Key}.");
            }

            return true;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"server    could not apply {id}: {e}");
            for (int i = applied - 1; i >= 0; i--)
            {
                try
                {
                    changes[i].Setting.RollBack(changes[i].Prior);
                }
                catch (Exception rollback)
                {
                    Console.Error.WriteLine($"server    could not restore {id}.{changes[i].Setting.Key}: {rollback}");
                }
            }

            SetPageValues(id, prior);
            SaveFile();
            return false;
        }
    }

    /// <summary>
    /// Keeps only non-empty saved setting groups.
    /// </summary>
    void SetPageValues(string id, Dictionary<string, string>? values)
    {
        if (values is not { Count: > 0 }) _saved.Remove(id);
        else _saved[id] = values;
    }

    /// <summary>
    /// Formats <c>modsettings [mod] [--json]</c> output for RCON and operator tools.
    /// </summary>
    public string FormatRcon(string? modFilter, bool asJson)
    {
        IEnumerable<ServerModSettingGroup> selected = _snapshot;
        if (!string.IsNullOrWhiteSpace(modFilter))
        {
            selected = _snapshot.Where(g =>
                string.Equals(g.ModId, modFilter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g.ModName, modFilter, StringComparison.OrdinalIgnoreCase));
        }

        var list = selected.ToList();
        if (asJson) return FormatJson(list);
        if (list.Count == 0)
            return string.IsNullOrWhiteSpace(modFilter) ? "no server mod settings" : $"no server mod settings matching '{modFilter}'";

        var sb = new StringBuilder();
        foreach (var g in list)
        {
            string tag = g.ServerOnly ? " [server-only]" : "";
            sb.AppendLine($"{g.ModId} ({g.ModName}){tag}:");
            foreach (var e in g.Entries)
            {
                string range = e.Kind is ServerModSettingKind.Int or ServerModSettingKind.Float
                    ? string.Create(CultureInfo.InvariantCulture, $" [{e.Min:0.##}..{e.Max:0.##}]")
                    : e.Choices is { Count: > 0 } choices
                        ? $" [{string.Join('|', choices.Select(ChoiceKey))}]"
                        : "";
                sb.AppendLine($"  {e.Key} = {e.Value} (default {e.DefaultValue}, {e.Kind.ToString().ToLowerInvariant()}{range}) - {e.Label}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    static string ChoiceKey(string encoded)
    {
        int eq = encoded.IndexOf('=');
        return eq > 0 ? encoded[..eq] : encoded;
    }

    static string FormatJson(List<ServerModSettingGroup> groups)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartArray();
            foreach (var g in groups)
            {
                w.WriteStartObject();
                w.WriteString("modId", g.ModId);
                w.WriteString("modName", g.ModName);
                w.WriteBoolean("serverOnly", g.ServerOnly);
                w.WriteStartArray("settings");
                foreach (var e in g.Entries)
                {
                    w.WriteStartObject();
                    w.WriteString("key", e.Key);
                    w.WriteString("label", e.Label);
                    if (!string.IsNullOrEmpty(e.Hint)) w.WriteString("hint", e.Hint);
                    w.WriteString("kind", e.Kind.ToString());
                    w.WriteString("value", e.Value);
                    w.WriteString("default", e.DefaultValue);
                    if (e.Kind is ServerModSettingKind.Int or ServerModSettingKind.Float)
                    {
                        w.WriteNumber("min", e.Min);
                        w.WriteNumber("max", e.Max);
                        w.WriteNumber("step", e.Step);
                    }
                    if (e.Choices is { Count: > 0 } choices)
                    {
                        w.WriteStartArray("choices");
                        foreach (string c in choices) w.WriteStringValue(ChoiceKey(c));
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    static ModSettingsGroup? FindGroup(IReadOnlyList<ModSettingsGroup> groups, string query) =>
        groups.FirstOrDefault(g => string.Equals(g.ModId, query, StringComparison.OrdinalIgnoreCase))
        ?? groups.FirstOrDefault(g => string.Equals(g.Name, query, StringComparison.OrdinalIgnoreCase));

    static bool ApplyValue(ModSetting setting, string value)
    {
        if (setting.Kind == ModSettingKind.Switch)
        {
            bool? on = value.ToLowerInvariant() switch
            {
                "true" or "on" or "1" => true,
                "false" or "off" or "0" => false,
                _ => null,
            };
            if (on is null) return false;
            setting.Set(on.Value);
            return true;
        }

        if (setting.Kind == ModSettingKind.List)
        {
            string? match = setting.Options.FirstOrDefault(o => string.Equals(o, value, StringComparison.Ordinal))
                ?? setting.Options.FirstOrDefault(o => string.Equals(o, value, StringComparison.OrdinalIgnoreCase));
            if (match is null) return false;
            return setting.Restore(match);
        }

        return setting.Restore(value);
    }

    static string DescribeConstraint(ModSetting s) => s.Kind switch
    {
        ModSettingKind.Switch => "true|false",
        ModSettingKind.Slider => string.Create(CultureInfo.InvariantCulture, $"{s.Min:0.##}..{s.Max:0.##}"),
        ModSettingKind.List => string.Join('|', s.Options),
        ModSettingKind.Text => $"at most {s.MaxLength} chars, single line",
        _ => "unsupported",
    };

    static ServerModSettingEntry ToEntry(ModSettingsGroup group, ModSetting s)
    {
        var kind = s.Kind switch
        {
            ModSettingKind.Switch => ServerModSettingKind.Bool,
            ModSettingKind.Slider when s.Whole => ServerModSettingKind.Int,
            ModSettingKind.Slider => ServerModSettingKind.Float,
            _ => ServerModSettingKind.Choice,
        };
        string defText = FormatDefault(s.Default);
        IReadOnlyList<string>? choices = s.Kind == ModSettingKind.List
            ? [.. s.Options.Select(o => $"{o}={group.Shown(o)}")]
            : null;
        string format = s.Whole ? "0" : "0.##";
        return new ServerModSettingEntry(
            s.Key,
            group.Shown(s.Label),
            s.Hint.Length > 0 ? group.Shown(s.Hint) : null,
            kind,
            s.Text,
            defText,
            (float)s.Min,
            (float)s.Max,
            (float)s.Step,
            format,
            choices);
    }

    static string FormatDefault(object? value) => value switch
    {
        bool b => b ? "true" : "false",
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
        _ => value?.ToString() ?? "",
    };

    void KeepSetting(ModSetting setting)
    {
        string modId = setting.Group.ModId;
        if (setting.IsDefault)
        {
            if (_saved.TryGetValue(modId, out var dict))
            {
                dict.Remove(setting.Key);
                if (dict.Count == 0) _saved.Remove(modId);
            }
            return;
        }

        if (!_saved.TryGetValue(modId, out var target)) _saved[modId] = target = new(StringComparer.Ordinal);
        target[setting.Key] = setting.Text;
    }

    bool SaveFile()
    {
        try
        {
            if (Path.GetDirectoryName(_filePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(_saved, WriteJsonOptions);
            string tmp = _filePath + ".tmp";
            File.WriteAllBytes(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"mods      could not write {_filePath}: {e.Message}");
            return false;
        }
    }

    static Dictionary<string, Dictionary<string, string>> LoadFile(string path)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (!File.Exists(path)) return result;

        try
        {
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path), options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;

            foreach (var modProp in doc.RootElement.EnumerateObject())
            {
                if (modProp.Value.ValueKind != JsonValueKind.Object) continue;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in modProp.Value.EnumerateObject())
                {
                    string? val = kv.Value.ValueKind switch
                    {
                        JsonValueKind.String => kv.Value.GetString(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Number => kv.Value.GetRawText(),
                        _ => null,
                    };
                    if (val is not null) map[kv.Name] = val;
                }
                if (map.Count > 0) result[modProp.Name] = map;
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"mods      could not read {path}: {e.Message}");
        }

        return result;
    }
}
