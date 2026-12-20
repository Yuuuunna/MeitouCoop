using System.Diagnostics;
using Meitou.Content;
using Meitou.Data.Parity;
using Meitou.Game.Host.Steamworks;
using Meitou.Game.Multiplayer;
using Meitou.Modding;
using Meitou.ModSync;
using Meitou.Simulation;
using Meitou.Simulation.Network;
using Meitou.Simulation.Replication.Hub;
using Meitou.Simulation.Replication.Transport;

namespace Meitou.Game.Host;

/// <summary>
/// The replication hub of a <c>--server --listen &lt;port&gt;</c> run (docs/replication.md "Transport and fan-out"): listens on the port and is given the
/// world once per loop frame, after the world's ticks. Logs the hub's figures and the world's tick time every <see cref="LogEvery"/>, then the
/// tick profile over that time.
/// </summary>
sealed class ServerHubHost : IDisposable
{
    /// <summary>
    /// The environment variable holding the host token (not a command line argument, which log.txt records).
    /// </summary>
    public const string HostTokenVariable = "MEITOU_HOST_TOKEN";

    /// <summary>
    /// The environment variable holding the admin password a player logs in with to use the cheats (not a command line argument, which log.txt
    /// records).
    /// </summary>
    public const string AdminPasswordVariable = "MEITOU_ADMIN_PASSWORD";

    /// <summary>
    /// The start of the line logged once the hub accepts connections (the Host dialog's <c>HostLauncher</c> waits for it in the server's log).
    /// </summary>
    public const string ListeningLine = "hub       listening on";

    /// <summary>
    /// The seconds between the log lines.
    /// </summary>
    static readonly TimeSpan LogEvery = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The hub.
    /// </summary>
    readonly ReplicationHub _hub;

    /// <summary>
    /// The lobby and presence of a hub that listens over Steam (null otherwise).
    /// </summary>
    readonly SteamHosting? _hosting;

    /// <summary>
    /// Ends the server with its host (<c>--stop-with-host</c>); null without it.
    /// </summary>
    readonly HostWatchdog? _watchdog;

    /// <summary>
    /// The clock at the last log line.
    /// </summary>
    long _loggedAt = Stopwatch.GetTimestamp();

    /// <summary>
    /// A host for a hub accepting on <paramref name="port"/> over the transport of <paramref name="options"/>, with the roster put in its player mode before
    /// the first client joins, the loose sound files of <paramref name="mods"/> named on the wire, direct mod sharing packaged when
    /// <see cref="GameOptions.ShareMods"/> is enabled, and the mods' <paramref name="commands"/> taken from players.
    /// </summary>
    ServerHubHost(GameOptions options, int port, GameInstall? install, Func<IReadOnlyList<LoadedMod>> mods,
        Func<IReadOnlyList<(string Name, string Folder)>>? modFolders, ModCommands? commands, ModParityManifest parity,
        IHubHostActions hostActions)
    {
        var listener = OpenListener(options, port);
        var package = BuildModPackage(options, install, parity);
        var settings = new HubSettings
        {
            Mode = options.PlayerMode,
            NoPlayerShops = options.NoPlayerShops,
            MutualWar = options.MutualWar,
            Motd = options.Motd,
            ModParity = parity,
            ShareMods = options.ShareMods,
            ModShare = package,
            HostToken = Environment.GetEnvironmentVariable(HostTokenVariable),
            AdminPassword = Environment.GetEnvironmentVariable(AdminPasswordVariable),
            AllowlistFile = ServerFiles.Allowlist,
            ModerationFile = ServerFiles.Moderation,
            MaxPlayers = options.MaxPlayers,
            ChatLocalRadius = options.ChatLocalRadius,
            MeitouChatHighlight = !options.NoMeitouChatHighlight,
            VoiceEnabled = !options.NoVoice,
            VoiceRadius = options.EffectiveVoiceRadius,
        };
        _hub = new ReplicationHub(listener, settings, commands)
        {
            SoundAssets = new ModSoundAssets(mods, modFolders),
            HostActions = hostActions,
        };
        if (options.StopWithHost && settings.HostToken is { Length: > 0 }) _watchdog = new HostWatchdog();
        Console.WriteLine($"{ListeningLine} {_hub.Endpoint}{SecretsNote(settings, package)}");
        if (SteamTransports.Wanted(options)) _hosting = SteamHosting.Start(port, options.MaxPlayers);
    }

    static ServerModPackage? BuildModPackage(GameOptions options, GameInstall? install, ModParityManifest parity)
    {
        string[] clientEnabled = [.. parity.ModFiles.Select(m => m.Name)];
        if (!options.ShareMods || install is null)
            return ServerModPackage.Disabled(parity.Hash, clientEnabled);

        var stripCodeMods = GatherStrippedHybridCodeMods(install, options.ServerOnlyMods, parity);
        var sw = Stopwatch.StartNew();
        var pkg = ServerModPackage.Build(install, parity.Hash, clientEnabled, stripCodeMods);
        Console.WriteLine($"mods      share-mods indexed {pkg.Catalog.Mods.Count} mod(s) in {sw.ElapsedMilliseconds} ms");
        return pkg;
    }

    /// <summary>
    /// Hybrid data+code mods whose C# code is marked <c>serverOnly</c> (so <paramref name="parity"/> stripped their DLL entry while retaining their
    /// <c>.mod</c> data file): direct mod sharing serves their data/asset files while stripping <c>meitou.json</c> and <c>.dll</c> binaries.
    /// </summary>
    static HashSet<string> GatherStrippedHybridCodeMods(GameInstall install, HashSet<string> extraServerOnly, ModParityManifest parity)
    {
        var stripped = new HashSet<string>(StringComparer.Ordinal);
        var parityMods = parity.ModFiles.ToDictionary(m => m.Name, StringComparer.Ordinal);
        foreach (var mod in ModList.Discover(install))
        {
            if (!parityMods.TryGetValue(mod.Name, out var entry) || entry.Code is not null || !mod.HasCode) continue;

            string manifestPath = Path.Combine(mod.Folder, ModList.CodeManifestFile);
            bool serverOnly = extraServerOnly.Contains(mod.Name)
                || (CodeModManifest.TryRead(manifestPath, out _) is { } manifest
                    && (manifest.ServerOnly || extraServerOnly.Contains(manifest.Id)));
            if (serverOnly) stripped.Add(mod.Name);
        }

        return stripped;
    }

    /// <summary>
    /// What the listening line says of the host token, admin password, mod sharing and allowlist.
    /// </summary>
    static string SecretsNote(HubSettings settings, ServerModPackage? package)
    {
        string note = settings.HostToken is { Length: > 0 } ? ", host token set" : "";
        if (settings.AdminPassword is { Length: > 0 }) note += ", admin password set";
        if (settings.MaxPlayers > 0) note += $", at most {settings.MaxPlayers} players";
        note += package?.Catalog.Available == true ? ", share-mods on" : ", share-mods off";
        return File.Exists(settings.AllowlistFile) ? note + $", only the players listed in {settings.AllowlistFile} join" : note;
    }

    /// <summary>
    /// The listener of <c>--transport</c>: UDP (the default) or TCP on <paramref name="port"/>, or the Steam peer-to-peer one on that virtual port
    /// (with a loopback TCP listener on <c>127.0.0.1:&lt;port&gt;</c> alongside it when <c>--stop-with-host</c> is set, so the host's own game connects
    /// locally while friends join over Steam). Throws <see cref="ListenFailedException"/> when the port is taken or Steam refuses.
    /// </summary>
    static IListener OpenListener(GameOptions options, int port) => ListenFailure.Guard("hub", port, () => OpenListenerOn(options, port));

    /// <summary>
    /// <see cref="OpenListener"/>'s listeners, which throw what they meet.
    /// </summary>
    static IListener OpenListenerOn(GameOptions options, int port)
    {
        if (!SteamTransports.Wanted(options)) return Transports.Listen(options.EffectiveTransport, port, ListenBind(options));

        var steam = SteamTransports.Listen(port, out string? problem)
            ?? throw new ListenFailedException("hub", $"Steam refused port {port}: {problem}");
        if (!options.StopWithHost) return steam;

        try
        {
            return new CompositeListener(steam, new TcpServerListener(port, null, loopbackOnly: true));
        }
        catch
        {
            steam.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The address <c>--listen-bind</c> names (checked when the options were read); null without it: every address.
    /// </summary>
    static System.Net.IPAddress? ListenBind(GameOptions options) => options.ListenBind is { } bind ? System.Net.IPAddress.Parse(bind) : null;

    /// <summary>
    /// Forwarding overload preserving binary/source compatibility for callers without <see cref="GameInstall"/>.
    /// </summary>
    public static ServerHubHost? Start(GameOptions options, Func<IReadOnlyList<LoadedMod>> mods, ModCommands? commands,
        Func<ModParityManifest> parity, IHubHostActions hostActions) =>
        Start(options, install: null, mods, modFolders: null, commands, parity, hostActions);

    /// <summary>
    /// Starts the hub of <paramref name="options"/>; null without <c>--listen</c>.
    /// </summary>
    public static ServerHubHost? Start(GameOptions options, GameInstall? install, Func<IReadOnlyList<LoadedMod>> mods,
        Func<IReadOnlyList<(string Name, string Folder)>>? modFolders, ModCommands? commands,
        Func<ModParityManifest> parity, IHubHostActions hostActions) =>
        options.Listen is { } port ? new ServerHubHost(options, port, install, mods, modFolders, commands, parity(), hostActions) : null;

    /// <summary>
    /// Whether the server's host is gone (<c>--stop-with-host</c>) and the run is to end.
    /// </summary>
    public bool StopRequested => _watchdog?.Expired == true;

    /// <summary>
    /// What the hub measures.
    /// </summary>
    public HubStats Stats => _hub.Stats;

    /// <summary>
    /// The hub, for its operator's moderation commands.
    /// </summary>
    public ReplicationHub Hub => _hub;

    /// <summary>
    /// One loop frame: the hub takes the clients' messages and sends the state when it is due. <paramref name="tickMs"/> is the world's average
    /// tick time, for the log.
    /// </summary>
    public void Frame(World world, double tickMs)
    {
        _hub.Frame(world);
        _watchdog?.Observe(_hub.HostConnected, _hub.HostLeft);
        if (Stopwatch.GetElapsedTime(_loggedAt) < LogEvery) return;

        _loggedAt = Stopwatch.GetTimestamp();
        string time = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var paths = world.SystemOf<Meitou.Simulation.Movement.MovementSystem>()?.Paths;
        string routes = $"routes {paths?.RoutesAccepted} accepted {paths?.RoutesRejected} rejected";
        Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{time} {_hub.Stats.Summary()}; {routes}; world tick {tickMs:0.00} ms"));
        LogTickProfile(world, time);
    }

    /// <summary>
    /// The line after the hub's: the world's tick profile summed since the last one.
    /// </summary>
    static void LogTickProfile(World world, string time)
    {
        if (TickProfileText.Summary(world) is { } profile) Console.WriteLine($"{time} tickprof  {profile}");
        world.Profile.Clear();
    }

    /// <summary>
    /// Closes the connections and stops listening.
    /// </summary>
    public void Dispose()
    {
        _hosting?.Dispose();
        _hub.Dispose();
    }
}
