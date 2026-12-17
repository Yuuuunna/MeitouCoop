using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Meitou.Launcher;

/// <summary>One-time read of the legacy Coop launcher profile. Remove after the transition release.</summary>
static class LegacyCoopLauncherImport
{
    const string LegacyHomeName = "MeitouCoop";
    const int LegacyDefaultPort = 27800;

    /// <summary>Reads the old profile without modifying any legacy file. Existing new choices take precedence.</summary>
    internal static LauncherConfig? TryImport(LauncherConfig? current, string home, string launcherDirectory)
    {
        if (current?.LegacyCoopSettingsImported == true) return null;
        string legacyHome = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(home))!, LegacyHomeName);
        string profile = Path.Combine(legacyHome, "launcher.json");
        if (!File.Exists(profile)) return null;

        try
        {
            return Import(current, home, legacyHome, launcherDirectory, profile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            var config = current ?? new LauncherConfig();
            config.LegacyCoopImportError = e.Message;
            return config;
        }
    }

    static LauncherConfig Import(LauncherConfig? current, string home, string legacyHome, string launcherDirectory, string profile)
    {
        var old = ReadObject(profile);
        string oldData = Text(old, "InstallFolder") is { } folder && Flag(old, "DataInInstallFolder") == true
            ? Path.GetFullPath(folder, legacyHome) : legacyHome;
        var servers = ReadServers(legacyHome);
        string? address = Address(Text(old, "ServerAddress")) ?? servers.FirstOrDefault().Address;
        bool useLegacyAddress = current is null || current.LastJoinAddress is "" or "127.0.0.1:27880";
        string? selectedAddress = useLegacyAddress ? address : Address(current?.LastJoinAddress);
        string? player = servers.FirstOrDefault(s => string.Equals(Endpoint(s.Address), Endpoint(selectedAddress), StringComparison.OrdinalIgnoreCase)).Name;
        var server = ReadServer(old, oldData, legacyHome);
        var settings = SharedSettings(old);
        var config = current ?? settings;
        string? oldClient = LocalClientFinder.ResolveExecutable(Text(old, "LocalClientPath"));
        bool oldLocalSelection = config.ClientSource == ClientSourceMode.LocalClient && IsLegacyClient(LocalClientFinder.ResolveExecutable(config.LocalClientPath));
        string? client = current is null || oldLocalSelection
            ? NativeClient(oldClient, launcherDirectory)
            : null;
        var oldAddresses = (old["RecentServers"]?.AsArray() ?? []).Select(node => Address(node?.GetValue<string>()))
            .OfType<string>().Concat(servers.Select(s => s.Address));
        var recent = config.RecentServers.Concat(oldAddresses.Prepend(address).OfType<string>())
            .DistinctBy(Endpoint, StringComparer.OrdinalIgnoreCase).Take(16).ToList();
        string data = config.DataInInstallFolder && config.InstallFolder is { } install ? install : home;
        CopyUserSettings(oldData, data);

        if (string.IsNullOrWhiteSpace(config.KenshiPath)) config.KenshiPath = settings.KenshiPath;
        if (current is not null)
            config.Presets = [.. config.Presets.Concat(settings.Presets).DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
        config.RecentServers = recent;
        if (address is not null && useLegacyAddress)
        {
            config.LastJoinAddress = address;
            if (config.JoinTransport == "udp" && (address.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)
                || Text(old, "TransportMode")?.Equals("tcp", StringComparison.OrdinalIgnoreCase) == true))
                config.JoinTransport = "tcp";
        }
        if (string.IsNullOrWhiteSpace(config.JoinPlayerName) && player is not null) config.JoinPlayerName = player;
        if (config.PreConnectModSync && Flag(old, "SyncServerMods") is { } sync) config.PreConnectModSync = sync;

        if (client is not null || oldLocalSelection)
        {
            config.LocalClientPath = client;
            config.ClientSource = client is null ? ClientSourceMode.InstalledRelease : ClientSourceMode.LocalClient;
        }
        ApplyServer(config.HostedServer, server);
        config.LegacyCoopSettingsImported = true;
        config.LegacyCoopImportedNow = true;
        return config;
    }

    static LauncherConfig SharedSettings(JsonObject old)
    {
        var shared = (JsonObject)old.DeepClone();
        foreach (string key in new[] { "InstallFolder", "DataInInstallFolder", "SelectedVersion", "SkippedVersion", "LocalClientPath",
            "ClientSource", "LaunchArguments", "HostedServer", "LegacyCoopSettingsImported" })
            shared.Remove(key);
        return shared.Deserialize(LauncherJson.Default.LauncherConfig) ?? throw new JsonException("The legacy launcher profile is empty.");
    }

    static List<(string Address, string? Name)> ReadServers(string home)
    {
        string file = Path.Combine(home, "server-accounts.json");
        if (!File.Exists(file)) return [];

        var list = new List<(string, string?)>();
        foreach (var node in ReadObject(file)["Logins"]?.AsArray() ?? [])
        {
            if (node is JsonObject entry && Address(Text(entry, "Address")) is { } address)
                list.Add((address, Text(entry["Account"] as JsonObject, "Name")));
        }
        return list;
    }

    static string? Address(string? address)
    {
        if (address is null) return null;
        if (address.StartsWith("quic://", StringComparison.OrdinalIgnoreCase)) address = "udp://" + address[7..];
        if (CoopPage.TryNormalizeServerAddress(address, out string normalized, out _)) return normalized;

        string endpoint = Endpoint(address)!;
        if (Uri.CheckHostName(endpoint) is not (UriHostNameType.Dns or UriHostNameType.IPv4)) return null;
        string withPort = FormattableString.Invariant($"{address}:{LegacyDefaultPort}");
        return CoopPage.TryNormalizeServerAddress(withPort, out normalized, out _) ? normalized : null;
    }

    static string? Endpoint(string? address)
    {
        if (address is null) return null;
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        return scheme < 0 ? address : address[(scheme + 3)..];
    }

    static string? NativeClient(string? oldClient, string launcherDirectory)
    {
        if (IsNativeClient(oldClient)) return oldClient;
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(launcherDirectory));
        string? adjacent = parent is null ? null : Directory.EnumerateDirectories(parent, "Meitou-*").OrderByDescending(path => path, StringComparer.Ordinal)
            .Select(LocalClientFinder.ResolveExecutable).FirstOrDefault(IsNativeClient);
        if (adjacent is not null) return adjacent;
        string? checkout = LocalClientFinder.FindCheckoutBuild(launcherDirectory);
        return IsNativeClient(checkout) ? checkout : null;
    }

    static bool IsLegacyClient(string? executable) => executable is not null && Path.GetDirectoryName(executable) is { } directory
        && (File.Exists(Path.Combine(directory, "Meitou.Modding.dll")) || File.Exists(Path.Combine(directory, "Meitou.Networking.dll")));

    static bool IsNativeClient(string? executable) => executable is not null && Path.GetDirectoryName(executable) is { } directory
        && Path.GetFileNameWithoutExtension(executable) == "MeitouClient" && File.Exists(Path.Combine(directory, "MeitouClient.dll"))
        && File.Exists(Path.Combine(directory, "Meitou.Simulation.dll")) && !IsLegacyClient(executable);

    sealed record ServerSettings(int? Port, int? MaxPlayers, string? Start, bool? Pause, bool? Share, double? Archives, string? Checkpoint);

    static ServerSettings? ReadServer(JsonObject old, string oldData, string legacyHome)
    {
        string file = Text(old, "HostedServerConfig") is { } path ? Path.GetFullPath(path, legacyHome)
            : Path.Combine(oldData, "server", "server.json");
        if (!File.Exists(file)) return null;

        var server = ReadObject(file);
        string data = Path.GetFullPath(Text(server, "DataDirectory") ?? "server-data", Path.GetDirectoryName(file)!);
        string world = Path.GetFullPath(Text(server, "WorldDirectory") ?? "world", data);
        string? checkpoint = new[] { "current.json", "metadata.json", "multiplayer.json", "snapshot.br" }
            .Any(name => File.Exists(Path.Combine(world, name))) ? world : null;
        return new(server["Port"]?.GetValue<int>(), server["MaximumPlayers"]?.GetValue<int>(), Text(server, "DefaultStart"),
            Flag(server, "PauseWhenEmpty"), Flag(server, "ShareMods"), server["MaxCheckpointSizeGiB"]?.GetValue<double>(), checkpoint);
    }

    static void ApplyServer(HostedServerSettings current, ServerSettings? old)
    {
        if (old is null) return;
        current.LegacyCheckpointPath ??= old.Checkpoint;
        if (current.SaveName.Length != 0) return;

        var defaults = new HostedServerSettings();
        if (current.ListenPort == defaults.ListenPort && old.Port is >= 1 and <= 65535)
            current.ListenPort = old.Port.Value;
        if (current.RconPort == current.ListenPort)
            current.RconPort = current.ListenPort == 65535 ? 65534 : current.ListenPort + 1;
        if (current.MaxPlayers == defaults.MaxPlayers && old.MaxPlayers is >= 1)
            current.MaxPlayers = Math.Min(old.MaxPlayers.Value, 200);
        if (current.NewGameStart == defaults.NewGameStart && old.Start is not null) current.NewGameStart = old.Start;
        if (current.PauseWhenEmpty == defaults.PauseWhenEmpty && old.Pause is { } pause) current.PauseWhenEmpty = pause;
        if (current.ShareMods == defaults.ShareMods && old.Share is { } share) current.ShareMods = share;
        if (current.MaxArchiveSizeGiB == defaults.MaxArchiveSizeGiB && old.Archives is >= 0 and < double.PositiveInfinity)
            current.MaxArchiveSizeGiB = old.Archives.Value;
    }

    static void CopyUserSettings(string from, string to)
    {
        string source = Path.Combine(from, "meitou.user.json");
        string destination = Path.Combine(to, "meitou.user.json");
        if (!File.Exists(source) || File.Exists(destination)) return;

        Directory.CreateDirectory(to);
        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            File.Copy(source, staging, overwrite: false);
            File.Move(staging, destination, overwrite: false);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    static JsonObject ReadObject(string path) =>
        JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject
        ?? throw new JsonException("The legacy settings file must contain a JSON object.");

    static string? Text(JsonObject? obj, string key) => obj?[key]?.GetValue<string>()?.Trim() is { Length: > 0 } value ? value : null;
    static bool? Flag(JsonObject? obj, string key) => obj?[key]?.GetValue<bool>();
}
