using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meitou.Modding;
using Meitou.Networking;

namespace Meitou.Server;

/// <summary>World-owner DM grants, validation and durable updates for the loaded MountCombat settings.</summary>
sealed class ServerDmSettings(string configPath, TokenAccountStore accounts, IEnumerable<Guid> granted, ModSettingsGroup? group)
{
    /// <summary>Operator command syntax. A name may contain spaces.</summary>
    internal const string Usage = "dm list | grant <account name> | revoke <account name>";

    /// <summary>Only authoritative switches and sliders of the running MountCombat mod.</summary>
    readonly FrozenDictionary<string, ModSetting> _settings = (group?.Settings ?? [])
        .Where(s => !s.ClientLocal && s.Kind is ModSettingKind.Switch or ModSettingKind.Slider)
        .ToFrozenDictionary(s => s.Key, StringComparer.Ordinal);

    /// <summary>Immutable published revision and grants, read by the peer without taking the world owner.</summary>
    Published _published = new(1, granted.ToFrozenSet(), FrozenDictionary<string, string>.Empty);

    /// <summary>Publishes the initial effective values, including settings left at their defaults.</summary>
    internal void Initialize()
    {
        if (_settings.Count > DmSettingsProtocol.MaximumSettings) throw new InvalidDataException("Too many DM settings.");
        _published = _published with { Values = _settings.ToFrozenDictionary(p => p.Key, p => p.Value.Text, StringComparer.Ordinal) };
    }

    /// <summary>Live settings and permission for this authenticated account.</summary>
    internal DmSettingsState? State(Guid account, ulong sentRevision)
    {
        var current = Volatile.Read(ref _published);
        return current.Revision == sentRevision || current.Values.Count == 0 ? null : current.For(account);
    }

    /// <summary>Validates the whole patch before saving it. Called on the world owner after checking the session again.</summary>
    internal DmSettingsState Apply(Guid account, DmSettingsPatch patch)
    {
        var current = _published;
        if (!current.CanEdit(account)) return current.For(account, patch.Query, DmSettingsResult.Denied);
        if (patch.Revision != current.Revision) return current.For(account, patch.Query, DmSettingsResult.Stale);
        if (Normalize(patch.Values) is not { } changes) return current.For(account, patch.Query, DmSettingsResult.Invalid);
        if (changes.Count == 0) return current.For(account, patch.Query, DmSettingsResult.Saved);

        try
        {
            Commit(root => WriteSettings(root, changes));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine("DM settings could not be saved: " + error.Message);
            return current.For(account, patch.Query, DmSettingsResult.StorageFailed);
        }

        foreach (var (key, value) in changes)
            if (!_settings[key].Restore(value)) throw new InvalidOperationException("Validated DM setting was rejected.");

        var next = current with
        {
            Revision = checked(current.Revision + 1),
            Values = _settings.ToFrozenDictionary(p => p.Key, p => p.Value.Text, StringComparer.Ordinal)
        };
        Volatile.Write(ref _published, next);
        Console.WriteLine($"DM settings saved by account {account:N}: {string.Join(", ", changes.Keys)}");
        return next.For(account, patch.Query, DmSettingsResult.Saved);
    }

    /// <summary>Normalizes allowed values without mutating the mod.</summary>
    Dictionary<string, string>? Normalize(IReadOnlyDictionary<string, string> submitted)
    {
        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in submitted)
        {
            if (!_settings.TryGetValue(key, out var setting)) return null;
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
        Volatile.Write(ref _published, current with { Revision = checked(current.Revision + 1), Granted = ids.ToFrozenSet() });
        return (grant ? "Granted DM: " : "Revoked DM: ") + account.Name;
    }

    /// <summary>Replaces only this mod's changed keys in the on-disk configuration.</summary>
    static void WriteSettings(JsonObject root, Dictionary<string, string> changes)
    {
        var mods = SettingsObject(root, "ModSettings");
        var mount = SettingsObject(mods, DmSettingsProtocol.ModId);
        foreach (var (key, value) in changes) mount[key] = value;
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

    /// <summary>One immutable revision of effective values and grants.</summary>
    sealed record Published(ulong Revision, FrozenSet<Guid> Granted, FrozenDictionary<string, string> Values)
    {
        /// <summary>Permission has no effect without an enabled, loaded MountCombat group.</summary>
        internal bool CanEdit(Guid account) => Values.Count != 0 && Granted.Contains(account);

        /// <summary>Builds the recipient's state without disclosing other accounts or grants.</summary>
        internal DmSettingsState For(Guid account, Guid query = default, DmSettingsResult result = DmSettingsResult.Snapshot) =>
            new(Revision, CanEdit(account), Values, query, result);
    }
}
