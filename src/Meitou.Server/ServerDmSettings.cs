using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meitou.Modding;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Runtime;

namespace Meitou.Server;

/// <summary>World-owner DM grants, validation and durable updates for gameplay and loaded code mods.</summary>
sealed class ServerDmSettings(string configPath, TokenAccountStore accounts, IEnumerable<Guid> granted, IEnumerable<ModSettingsGroup> groups,
    ServerGameplay? gameplay = null)
{
    /// <summary>Operator command syntax. A name may contain spaces.</summary>
    internal const string Usage = "dm list | grant <account name> | revoke <account name>";

    /// <summary>Authoritative data settings indexed by manifest ID and setting key.</summary>
    readonly FrozenDictionary<string, FrozenDictionary<string, ModSetting>> _settings = groups
        .Select(g => (g.ModId, Settings: g.Settings.Where(s => !s.ClientLocal && s.Kind != ModSettingKind.Action)
            .ToFrozenDictionary(s => s.Key, StringComparer.Ordinal)))
        .Where(g => g.Settings.Count != 0)
        .ToFrozenDictionary(g => g.ModId, g => g.Settings, StringComparer.Ordinal);

    /// <summary>Immutable published values and grants, read by the peer without taking the world owner.</summary>
    Published _published = new(granted.ToFrozenSet(), ImmutableDictionary.Create<string, Revision>(StringComparer.Ordinal));

    /// <summary>Publishes the initial effective values, including settings left at their defaults.</summary>
    internal void Initialize()
    {
        var revisions = _published.Mods.ToBuilder();
        foreach (var (modId, settings) in _settings) Add(modId, ReadValues(settings));
        if (gameplay is not null)
            foreach (string group in GameplayMenu.Groups.Keys) Add(group, gameplay.Values(group, gameplay.Current));
        _published = _published with { Mods = revisions.ToImmutable() };

        void Add(string id, FrozenDictionary<string, string> values)
        {
            if (!DmSettingsProtocol.CanPublish(id, values)) throw new InvalidDataException($"{id}: DM settings exceed the control message limit.");
            if (!revisions.TryAdd(id, new(1, values))) throw new InvalidDataException($"Reserved settings group: {id}");
        }
    }

    /// <summary>Reads effective values, including defaults, on the world owner.</summary>
    static FrozenDictionary<string, string> ReadValues(FrozenDictionary<string, ModSetting> settings) =>
        settings.ToFrozenDictionary(p => p.Key, p => p.Value.Text, StringComparer.Ordinal);

    /// <summary>Validates the whole patch before saving it. Called on the world owner after checking the session again.</summary>
    internal DmSettingsState Apply(Guid account, DmSettingsPatch patch)
    {
        var current = _published;
        bool canEdit = current.Granted.Contains(account);
        string modId = patch.ModId;
        if (!current.Mods.TryGetValue(modId, out var revision))
            return new(modId, patch.Revision, false, FrozenDictionary<string, string>.Empty,
                patch.Query, canEdit ? DmSettingsResult.Invalid : DmSettingsResult.Denied);

        DmSettingsState Reply(DmSettingsResult result) => revision.For(modId, canEdit, patch.Query, result);
        if (!canEdit) return Reply(DmSettingsResult.Denied);
        if (patch.Revision != revision.Number) return Reply(DmSettingsResult.Stale);
        ulong nextNumber = checked(revision.Number + 1);
        FrozenDictionary<string, string>? values;
        IEnumerable<string> keys;
        if (_settings.TryGetValue(modId, out var settings))
        {
            if (Normalize(settings, patch.Values) is not { } changes) return Reply(DmSettingsResult.Invalid);
            if (changes.Count == 0) return Reply(DmSettingsResult.Saved);
            var result = Store(modId, settings, changes, out values);
            if (result != DmSettingsResult.Saved) return Reply(result);
            keys = changes.Keys;
        }
        else
        {
            if (gameplay?.Stage(modId, patch.Values) is not { } config) return Reply(DmSettingsResult.Invalid);
            values = gameplay.Values(modId, config);
            if (!DmSettingsProtocol.CanPublish(modId, values)) return Reply(DmSettingsResult.Invalid);
            keys = patch.Values.Keys.Where(k => values[k] != revision.Values[k]).ToArray();
            if (!keys.Any()) return Reply(DmSettingsResult.Saved);
            if (!Save(root => ServerGameplay.Write(root, modId, keys, config))) return Reply(DmSettingsResult.StorageFailed);
            gameplay.Activate(config);
        }

        var next = new Revision(nextNumber, values!);
        Volatile.Write(ref _published, current with { Mods = current.Mods.SetItem(modId, next) });
        if (settings is not null)
            foreach (string key in keys) settings[key].Group.RaiseChanged(settings[key]);
        Console.WriteLine($"DM settings for {modId} saved by account {account:N}: {string.Join(", ", keys)}");
        return next.For(modId, true, patch.Query, DmSettingsResult.Saved);
    }

    /// <summary>Stages setters on the world owner, rolls back a failure, and leaves callbacks to the committed path.</summary>
    DmSettingsResult Store(string modId, FrozenDictionary<string, ModSetting> settings, Dictionary<string, string> changes,
        out FrozenDictionary<string, string>? values)
    {
        values = null;
        var original = new List<(ModSetting Setting, object? Value)>(changes.Count);
        bool saved = false;
        try
        {
            foreach (var (key, value) in changes)
            {
                var setting = settings[key];
                original.Add((setting, setting.Get()));
                if (!setting.Load(value) || setting.Text != value) return DmSettingsResult.Invalid;
            }

            values = ReadValues(settings);
            if (!DmSettingsProtocol.CanPublish(modId, values)) return DmSettingsResult.Invalid;
            saved = Save(root => WriteSettings(root, modId, changes));
            return saved ? DmSettingsResult.Saved : DmSettingsResult.StorageFailed;
        }
        finally
        {
            if (!saved) RollBack(original);
        }
    }

    /// <summary>Unwinds staged values in reverse order without publishing events.</summary>
    static void RollBack(List<(ModSetting Setting, object? Value)> original)
    {
        for (int i = original.Count - 1; i >= 0; i--)
        {
            var (setting, value) = original[i];
            if (!Equals(setting.Get(), value)) setting.RollBack(value);
        }
    }

    /// <summary>Writes a validated group, reporting storage errors to the requester.</summary>
    bool Save(Action<JsonObject> write)
    {
        try
        {
            Commit(write);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Console.Error.WriteLine("DM settings could not be saved: " + error.Message);
            return false;
        }
    }

    /// <summary>Normalizes allowed values without mutating the mod.</summary>
    static Dictionary<string, string>? Normalize(FrozenDictionary<string, ModSetting> settings, IReadOnlyDictionary<string, string> submitted)
    {
        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in submitted)
        {
            if (!settings.TryGetValue(key, out var setting)) return null;
            if (setting.NormalizeServerValue(text) is not { } value) return null;
            if (value != setting.Text) changes.Add(key, value);
        }
        return changes;
    }

    /// <summary>Resolves a console-only account name and updates its grant on the world owner.</summary>
    internal string Execute(string line)
    {
        string[] parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts is [_, var verb] && verb.Equals("list", StringComparison.OrdinalIgnoreCase)) return List();
        if (parts is not [_, var action, var name]) return Usage;

        return action.ToLowerInvariant() switch
        {
            "grant" => ChangeGrant(name, true),
            "revoke" => ChangeGrant(name, false),
            _ => Usage,
        };
    }

    /// <summary>Displays login names instead of asking the operator to handle IDs.</summary>
    string List()
    {
        string[] names = accounts.List().Where(a => _published.Granted.Contains(a.Id))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Select(a => a.Enabled ? a.Name : a.Name + " (disabled)").ToArray();
        return names.Length == 0 ? "No DM accounts." : "DM accounts: " + string.Join(", ", names);
    }

    /// <summary>Applies or revokes a persistent grant without changing credentials or world ownership.</summary>
    string ChangeGrant(string name, bool grant)
    {
        var account = accounts.List().SingleOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (account is null) return "Account not found: " + name;
        if (grant && !account.Enabled) return "Account is disabled: " + account.Name;

        var current = _published;
        var ids = current.Granted.ToHashSet();
        if (!(grant ? ids.Add(account.Id) : ids.Remove(account.Id)))
            return grant ? "Already a DM: " + account.Name : "Not a DM: " + account.Name;

        Commit(root => root["DmAccounts"] = JsonSerializer.SerializeToNode(ids.Order().ToArray()));
        var revised = current.Mods.ToImmutableDictionary(p => p.Key, p => p.Value.Bump(), StringComparer.Ordinal);
        Volatile.Write(ref _published, new(ids.ToFrozenSet(), revised));
        return (grant ? "Granted DM: " : "Revoked DM: ") + account.Name;
    }

    /// <summary>Replaces only this mod's changed keys in the on-disk configuration.</summary>
    static void WriteSettings(JsonObject root, string modId, Dictionary<string, string> changes)
    {
        var mods = SettingsObject(root, "ModSettings");
        var group = SettingsObject(mods, modId);
        foreach (var (key, value) in changes) group[key] = value;
    }

    /// <summary>Creates a missing settings object, but refuses to replace one with an invalid type.</summary>
    static JsonObject SettingsObject(JsonObject parent, string key) =>
        (parent[key] ??= new JsonObject()) as JsonObject ?? throw new InvalidDataException("Invalid settings object: " + key);

    /// <summary>Serializes rare operator edits and atomically replaces the config without relocating relative paths.</summary>
    void Commit(Action<JsonObject> mutate)
    {
        string path = Path.GetFullPath(configPath);
        string temporary = path + ".dm-" + Guid.NewGuid().ToString("N");
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException("Invalid server configuration.");
            mutate(root);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
                JsonSerializer.Serialize(file, root, new JsonSerializerOptions { WriteIndented = true });
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>One mod's effective values and edit epoch.</summary>
    sealed record Revision(ulong Number, FrozenDictionary<string, string> Values)
    {
        /// <summary>Forces a new snapshot when permissions change.</summary>
        internal Revision Bump() => this with { Number = checked(Number + 1) };

        /// <summary>Builds the recipient's state without disclosing other accounts.</summary>
        internal DmSettingsState For(string modId, bool canEdit, Guid query = default, DmSettingsResult result = DmSettingsResult.Snapshot) =>
            new(modId, Number, canEdit, Values, query, result);
    }

    /// <summary>One immutable view of all current settings and grants.</summary>
    sealed record Published(FrozenSet<Guid> Granted, ImmutableDictionary<string, Revision> Mods);

    /// <summary>Per-peer progress publishing each mod's revision on the control stream.</summary>
    internal sealed class Delivery
    {
        /// <summary>Latest revision queued for each group.</summary>
        readonly Dictionary<string, ulong> _sent = new(StringComparer.Ordinal);

        /// <summary>Latest publication queued in full.</summary>
        Published? _completed;

        /// <summary>Queues changed groups and resumes later if the control lane is full.</summary>
        internal void Publish(ServerDmSettings dm, NativeGameConnection transport, Guid account)
        {
            var current = Volatile.Read(ref dm._published);
            if (ReferenceEquals(current, _completed)) return;

            bool canEdit = current.Granted.Contains(account);
            foreach (var (id, revision) in current.Mods)
            {
                if (_sent.GetValueOrDefault(id) == revision.Number) continue;
                if (!transport.TrySendProtocolControl(DmSettingsProtocol.State(revision.For(id, canEdit)))) return;
                _sent[id] = revision.Number;
            }
            _completed = current;
        }
    }
}
