using System.Text.Json;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// Selects whether the launcher starts an installed GitHub release or a local client binary/checkout build.
/// </summary>
public enum ClientSourceMode
{
    /// <summary>
    /// Launch from <c>versions/&lt;version&gt;</c> installed from <c>Yuuuunna/MeitouCoop</c>.
    /// </summary>
    InstalledRelease = 0,

    /// <summary>
    /// Launch a local checkout or custom client executable directly without overwriting it with GitHub releases.
    /// </summary>
    LocalClient = 1,
}

/// <summary>
/// Persistent dedicated server hosting settings stored inside <c>launcher.json</c>.
/// </summary>
public sealed class HostedServerSettings
{
    /// <summary>
    /// Replication UDP/TCP listen port (<c>--listen</c>).
    /// </summary>
    public int ListenPort { get; set; } = 27880;

    /// <summary>
    /// Loopback Source RCON TCP port (<c>--rcon-port</c>).
    /// </summary>
    public int RconPort { get; set; } = 27881;

    /// <summary>
    /// Socket transport (<c>udp</c> or <c>tcp</c>).
    /// </summary>
    public string Transport { get; set; } = "udp";

    /// <summary>
    /// Roster player mode (<c>clans</c> for FreeClans or <c>coop</c> for SharedCoop).
    /// </summary>
    public string PlayerMode { get; set; } = "clans";

    /// <summary>
    /// Maximum concurrent players (<c>0</c> = unlimited).
    /// </summary>
    public int MaxPlayers { get; set; } = 16;

    /// <summary>
    /// Pause the simulation clock when no player is connected (<c>--pause-when-empty</c>).
    /// </summary>
    public bool PauseWhenEmpty { get; set; } = true;

    /// <summary>
    /// Share the enabled client mods directly with joining players.
    /// </summary>
    public bool ShareMods { get; set; } = true;

    /// <summary>
    /// Selected save folder name under <c>&lt;data&gt;/save/&lt;name&gt;</c>; empty starts a new game when none is chosen.
    /// </summary>
    public string SaveName { get; set; } = "";

    /// <summary>
    /// New-game start record name when hosting a fresh world without a save.
    /// </summary>
    public string NewGameStart { get; set; } = "Wanderer";

    /// <summary>
    /// Automatically create a Brotli save archive when the hosted server stops with players connected.
    /// </summary>
    public bool ArchiveOnStop { get; set; } = true;

    /// <summary>
    /// Archive the active slot at regular intervals while players are connected and once when the last player leaves.
    /// </summary>
    public bool ScheduledArchives { get; set; }

    /// <summary>
    /// Real minutes between scheduled snapshots while players are connected, including game pauses.
    /// </summary>
    public int ArchiveIntervalMinutes { get; set; } = 30;

    /// <summary>
    /// Accept whole minutes up to one day, including for hand-edited launcher settings.
    /// </summary>
    internal static bool ValidInterval(int minutes) => minutes is >= 1 and <= 1440;

    /// <summary>
    /// Creation time of the last successful scheduled snapshot across hosted sessions.
    /// </summary>
    public DateTimeOffset? LastScheduledArchiveUtc { get; set; }

    /// <summary>
    /// Retention size budget in GiB for <c>&lt;data&gt;/save-archives/</c> (<c>0</c> disables pruning).
    /// </summary>
    public double MaxArchiveSizeGiB { get; set; } = 2.0;

    /// <summary>
    /// The last legacy checkpoint location offered by the migration panel.
    /// </summary>
    public string? LegacyCheckpointPath { get; set; }

    /// <summary>TCP port for legacy Coop claims, or zero to keep the claim listener disabled.</summary>
    public int LegacyClaimPort { get; set; }

    /// <summary>Optional original server data folder; otherwise located from the migration report.</summary>
    public string? LegacyClaimDataDirectory { get; set; }
}

/// <summary>
/// The launcher's settings and mod presets, in <c>launcher.json</c> in <see cref="HomeDirectory"/>.
/// </summary>
public sealed class LauncherConfig
{
    #region Folders

    /// <summary>
    /// The launcher's own folder and the default data and install folder (<see cref="DataFolder.Default"/>).
    /// </summary>
    public static string HomeDirectory { get; } = DataFolder.Default;

    /// <summary>
    /// The launcher's settings file, <c>launcher.json</c> in <see cref="HomeDirectory"/>.
    /// </summary>
    static string FilePath => Path.Combine(HomeDirectory, "launcher.json");

    /// <summary>
    /// Where <c>versions/</c> and <c>downloads/</c> go: <see cref="InstallFolder"/>, else <see cref="HomeDirectory"/>.
    /// </summary>
    public static string InstallDirectory { get; private set; } = HomeDirectory;

    /// <summary>
    /// Meitou's data folder: the game's working directory and <see cref="DataFolder"/> for saves, accounts, archives, and caches.
    /// </summary>
    public static string DataDirectory { get; private set; } = HomeDirectory;

    string? _installFolder;
    bool _dataInInstallFolder;

    /// <summary>
    /// The folder the user chose for the installed versions and Meitou's data; null (or blank) for the home folder.
    /// </summary>
    public string? InstallFolder
    {
        get => _installFolder;
        set
        {
            _installFolder = string.IsNullOrWhiteSpace(value) ? null : value;
            UseDataDirectory();
        }
    }

    /// <summary>
    /// Meitou's data lives in the install folder: set once it was moved there.
    /// </summary>
    public bool DataInInstallFolder
    {
        get => _dataInInstallFolder;
        set
        {
            _dataInInstallFolder = value;
            UseDataDirectory();
        }
    }

    /// <summary>
    /// Whether the data waits in the home folder for the question at start.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool DataLeftAtHome => _installFolder is not null && !_dataInInstallFolder;

    void UseDataDirectory()
    {
        InstallDirectory = _installFolder ?? HomeDirectory;
        DataDirectory = _dataInInstallFolder ? InstallDirectory : HomeDirectory;
        DataFolder.Use(DataDirectory);
    }

    /// <summary>
    /// <paramref name="path"/> as the stored install folder: null when it is the home folder.
    /// </summary>
    public static string? StoredInstallFolder(string path) => Path.GetFullPath(path) == Path.GetFullPath(HomeDirectory) ? null : path;

    #endregion

    #region Settings

    /// <summary>
    /// The user confirmed the install and Kenshi folders in the first-start dialog.
    /// </summary>
    public bool FoldersConfirmed { get; set; }

    /// <summary>
    /// The graphics preset was chosen for the hardware once.
    /// </summary>
    public bool PresetDetected { get; set; }

    /// <summary>
    /// The Kenshi folder the user chose; null to search for one.
    /// </summary>
    public string? KenshiPath { get; set; }

    /// <summary>
    /// Whether Play, Multiplayer join, and Server hosting launch an installed GitHub release or a local client binary.
    /// </summary>
    public ClientSourceMode ClientSource
    {
        get => _clientSource;
        set => _clientSource = Enum.IsDefined(value) ? value : ClientSourceMode.InstalledRelease;
    }

    ClientSourceMode _clientSource;

    /// <summary>
    /// Path to a local client build folder or <c>MeitouClient</c> executable when <see cref="ClientSource"/> is <see cref="ClientSourceMode.LocalClient"/>.
    /// </summary>
    public string? LocalClientPath { get; set; }

    /// <summary>
    /// Nightly builds are offered among the versions.
    /// </summary>
    public bool IncludePrereleases { get; set; }

    /// <summary>
    /// The Versions page's chosen tab.
    /// </summary>
    public ReleaseTab VersionsTab
    {
        get => _versionsTab;
        set => _versionsTab = Enum.IsDefined(value) ? value : ReleaseTab.All;
    }

    ReleaseTab _versionsTab;

    /// <summary>
    /// macOS only: <c>auto</c>, <c>metal</c> or <c>vulkan</c>.
    /// </summary>
    public string Renderer
    {
        get => _renderer;
        set => _renderer = value is "auto" or "metal" or "vulkan" ? value : "auto";
    }

    string _renderer = "auto";

    /// <summary>
    /// macOS Metal: the soft GPU allocation budget in MB (5120 safe, 6144 balanced, 8120 high), or 0 for automatic.
    /// </summary>
    public int MetalMemoryBudget
    {
        get => _metalMemoryBudget;
        set
        {
            if (value is not (0 or 5120 or 6144 or 8120))
            {
                _metalMemoryBudget = 0;
                return;
            }
            _metalMemoryBudget = value == 8120 && !MacSupport.CanUseHighBudget ? 5120 : value;
        }
    }

    int _metalMemoryBudget;

    /// <summary>
    /// The version Play starts; null for the newest installed.
    /// </summary>
    public string? SelectedVersion { get; set; }

    /// <summary>
    /// A game release the user chose not to be offered as an update.
    /// </summary>
    public string? SkippedVersion { get; set; }

    /// <summary>
    /// Extra command-line arguments for the game.
    /// </summary>
    public string LaunchArguments { get; set; } = "";

    /// <summary>
    /// Last local Continue launch, which supersedes older joins even before the next save.
    /// </summary>
    public DateTime LastContinueUtc { get; set; }

    /// <summary>
    /// Windows and Linux: start the game with Kenshi's Steam App ID (steam_appid.txt and SteamAppId), so Steam sees it as Kenshi.
    /// </summary>
    public bool LaunchAsSteamKenshi { get; set; } = true;

    /// <summary>
    /// The locale code of the launcher and the game.
    /// </summary>
    public string Language { get; set; } = "en_GB";

    /// <summary>
    /// Whether the Mods page hides disabled rows.
    /// </summary>
    public bool HideDisabledMods { get; set; }

    /// <summary>
    /// Mods the launcher has not seen before (newly subscribed or copied in) start disabled on the Mods page instead of enabled
    /// (<see cref="Meitou.Content.ModList.LauncherOrder(Meitou.Content.GameInstall, IReadOnlyList{Meitou.Content.ModInfo}, bool)"/>); off by default, as the original launcher enables them.
    /// </summary>
    public bool LeaveNewModsDisabled { get; set; }

    /// <summary>
    /// Launcher interface size as a percentage of the system scale.
    /// </summary>
    public int LauncherScale { get; set; } = 100;

    /// <summary>
    /// An installed launcher applies its own update at startup and restarts into it.
    /// </summary>
    public bool AutoUpdateLauncher { get; set; } = true;

    /// <summary>
    /// The window's width at the last close, when it was not maximised.
    /// </summary>
    public double? WindowWidth { get; set; }

    /// <summary>
    /// The window's height at the last close.
    /// </summary>
    public double? WindowHeight { get; set; }

    /// <summary>
    /// Whether the window was maximised or full screen at the last close.
    /// </summary>
    public Avalonia.Controls.WindowState WindowState { get; set; }

    /// <summary>
    /// Whether the Mods page shows the selected mod's details in its side pane.
    /// </summary>
    public bool ModDetailsShown { get; set; } = true;

    /// <summary>
    /// The saved mod presets.
    /// </summary>
    public List<ModPreset> Presets { get; set; } = [];

    /// <summary>
    /// The Workshop items whose folders are on disk though they are no longer subscribed.
    /// </summary>
    public List<ulong> WorkshopUnsubscribed { get; set; } = [];

    /// <summary>
    /// The RE_Kenshi mods whose endorsed ports the Mods page has offered once.
    /// </summary>
    public List<string> OfferedPorts { get; set; } = [];

    /// <summary>
    /// The Benchmark page's install id, handle and machine record.
    /// </summary>
    public Benchmarks.BenchmarkSettings Benchmark { get; set; } = new();

    /// <summary>
    /// Active named player identity (<c>&lt;data&gt;/accounts/&lt;name&gt;.key</c>) selected in Multiplayer / ServerAccountsPanel.
    /// </summary>
    public string ActiveAccountName { get; set; } = "default";

    /// <summary>
    /// Optional multiplayer player name passed via <c>--player-id</c> when joining servers.
    /// </summary>
    public string JoinPlayerName { get; set; } = "";

    /// <summary>
    /// Last entered server address on the Multiplayer page.
    /// </summary>
    public string LastJoinAddress { get; set; } = "127.0.0.1:27880";

    /// <summary>
    /// Default socket transport (<c>udp</c> or <c>tcp</c>) on the Multiplayer page when no scheme is in the address.
    /// </summary>
    public string JoinTransport { get; set; } = "udp";

    /// <summary>
    /// Whether joining from the Multiplayer page passes <c>--sync-mods</c> for automatic pre-connect mod synchronization.
    /// </summary>
    public bool PreConnectModSync { get; set; } = true;

    /// <summary>
    /// Most-recently joined server addresses (newest first, capped at 16).
    /// </summary>
    public List<string> RecentServers { get; set; } = [];

    /// <summary>
    /// Dedicated server hosting configuration managed by <see cref="ServerPanel"/>.
    /// </summary>
    public HostedServerSettings HostedServer { get; set; } = new();

    /// <summary>
    /// Whether the transitional release has imported the old Coop launcher settings.
    /// </summary>
    public bool LegacyCoopSettingsImported { get; set; }

    /// <summary>
    /// Whether the legacy profile was imported by this launch.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool LegacyCoopImportedNow { get; set; }

    /// <summary>
    /// The failure to display when the launcher could not import the profile.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? LegacyCoopImportError { get; set; }

    /// <summary>
    /// Records <paramref name="address"/> at the top of <see cref="RecentServers"/>.
    /// </summary>
    public void RememberServer(string address)
    {
        string trimmed = address.Trim();
        if (trimmed.Length == 0) return;

        LastJoinAddress = trimmed;
        RecentServers.RemoveAll(s => string.Equals(s, trimmed, StringComparison.OrdinalIgnoreCase));
        RecentServers.Insert(0, trimmed);
        if (RecentServers.Count > 16)
            RecentServers.RemoveRange(16, RecentServers.Count - 16);
    }

    /// <summary>
    /// Reads <c>launcher.json</c>, defaults when it is missing or cannot be read, and uses its data folder.
    /// </summary>
    public static LauncherConfig Load()
    {
        var existing = Read();
        var config = existing ?? new();
        // Remove this import hook and its status fields after the Coop transition release.
        bool transition = !config.LegacyCoopSettingsImported && (existing is not null || !File.Exists(FilePath));
        if (transition)
            config = LegacyCoopLauncherImport.TryImport(existing, HomeDirectory, AppContext.BaseDirectory) ?? config;
        config.UseDataDirectory();
        if (config.LegacyCoopImportedNow) config.Save();
        return config;
    }

    static LauncherConfig? Read()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize(File.ReadAllText(FilePath), LauncherJson.Default.LauncherConfig);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return null;
    }

    /// <summary>
    /// Writes <c>launcher.json</c> (the home folder made when missing).
    /// </summary>
    public void Save()
    {
        Directory.CreateDirectory(HomeDirectory);
        AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, LauncherJson.Default.LauncherConfig));
    }

    #endregion
}

/// <summary>
/// A named mod list: mod names in load order, each enabled or not.
/// </summary>
public sealed class ModPreset
{
    /// <summary>
    /// The preset's name.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The mods in load order.
    /// </summary>
    public List<PresetMod> Mods { get; set; } = [];
    public override string ToString() => Name;
}

/// <summary>
/// A mod of a preset: its name and whether it is enabled.
/// </summary>
public sealed class PresetMod
{
    /// <summary>
    /// The mod's name (its folder).
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The mod is enabled.
    /// </summary>
    public bool Enabled { get; set; }
}

/// <summary>
/// Source-generated JSON for the launcher's files, so it works trimmed and Native AOT compiled.
/// </summary>
[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true)]
[System.Text.Json.Serialization.JsonSerializable(typeof(LauncherConfig))]
[System.Text.Json.Serialization.JsonSerializable(typeof(HostedServerSettings))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ReleaseCache.Cache))]
sealed partial class LauncherJson : System.Text.Json.Serialization.JsonSerializerContext;
