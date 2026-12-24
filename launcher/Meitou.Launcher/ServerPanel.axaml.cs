using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Meitou.Content;
using Meitou.Data.Save;

namespace Meitou.Launcher;

/// <summary>
/// Dedicated server hosting tab driving <c>MeitouClient --server --no-gpu</c> + <c>meitou.server.json</c> + Source RCON, automatic Brotli save
/// backups with GiB retention pruning, one-click archive restore, and one-click legacy <c>MeitouCoop</c> checkpoint migration.
/// </summary>
public sealed partial class ServerPanel : UserControl
{
    readonly HostedServerProcess _server = new();
    readonly DispatcherTimer _pollTimer;
    SaveArchiveStore _archives = new(ArchivesDirectory);
    LauncherConfig? _config;
    Func<(string Exe, string Version)?>? _resolveClient;
    Func<GameInstall?>? _resolveInstall;
    Func<bool>? _saveMods;
    Func<PlayerAccountEntry>? _resolveActiveAccount;
    Func<string, string, Task>? _joinLocalServer;
    Action<string>? _status;
    Func<string, string, string, string, Task<bool>>? _confirm;
    string _lastRenderedConsole = "";
    bool _updatingControls;

    /// <summary>
    /// The single in-flight console or save operation, including the RCON flush before compression.
    /// </summary>
    Task _work = Task.CompletedTask;

    /// <summary>
    /// Wait for both process exit and the final archive before allowing a restart or closing the launcher.
    /// </summary>
    Task _session = Task.CompletedTask;

    /// <summary>
    /// A requested stop blocks new work while any current snapshot finishes.
    /// </summary>
    bool _stopping;

    /// <summary>
    /// Wall-clock deadline, armed only while the hosted server has players.
    /// </summary>
    DateTimeOffset? _nextArchiveUtc;

    /// <summary>
    /// Last empty transition started as an archive or observed while scheduled archives were disabled.
    /// </summary>
    long _handledEmptyTransitions;

    /// <summary>
    /// Offline restore and migration also lock the archive controls.
    /// </summary>
    bool _busyArchiveOrMigrate;

    /// <summary>
    /// Serializes the panel's save, prune, archive and console commands with shutdown.
    /// </summary>
    bool Busy => _busyArchiveOrMigrate || !_work.IsCompleted || _stopping;

    /// <summary>
    /// Creates the Dedicated Server panel and starts its console refresh timer.
    /// </summary>
    public ServerPanel()
    {
        InitializeComponent();
        ArchiveListBox.ItemTemplate = new FuncDataTemplate<SaveArchiveListing>((item, _) =>
            item is null ? null : new TextBlock { Text = FormatArchiveLabel(item) });
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _pollTimer.Tick += (_, _) => PollServerConsole();
    }

    /// <summary>
    /// Whether the launcher currently hosts a live dedicated server child process.
    /// </summary>
    public bool IsServerRunning => !_session.IsCompleted;

    /// <summary>
    /// Directory storing compressed Brotli save snapshots (<c>&lt;data&gt;/save-archives</c>).
    /// </summary>
    public static string ArchivesDirectory => Path.Combine(LauncherConfig.DataDirectory, "save-archives");

    /// <summary>
    /// Directory storing world save folders (<c>&lt;data&gt;/save</c>).
    /// </summary>
    public static string SavesDirectory => Path.Combine(LauncherConfig.DataDirectory, "save");

    /// <summary>
    /// Connects the panel to the launcher's config, active client resolver, Kenshi install, mod saver, account store, and join callback.
    /// </summary>
    public void Attach(
        LauncherConfig config,
        Func<(string Exe, string Version)?> resolveClient,
        Func<GameInstall?> resolveInstall,
        Func<bool> saveMods,
        Func<PlayerAccountEntry> resolveActiveAccount,
        Func<string, string, Task> joinLocalServer,
        Action<string> status,
        Func<string, string, string, string, Task<bool>> confirm)
    {
        _config = config;
        _resolveClient = resolveClient;
        _resolveInstall = resolveInstall;
        _saveMods = saveMods;
        _resolveActiveAccount = resolveActiveAccount;
        _joinLocalServer = joinLocalServer;
        _status = status;
        _confirm = confirm;

        LoadSettingsIntoControls();
        ShowArchiveSchedule();
        RefreshSaves();
        UpdateServerUiState();
    }

    /// <summary>
    /// Refreshes dynamic paths, save slots, and archives when the page is shown or language changes.
    /// </summary>
    public async void Shown()
    {
        ServerConfigPathText.Text = HostedServerProcess.ServerConfigPath;
        ShowArchiveSchedule();
        RefreshSaves();
        if (!Busy) await RunWorkAsync(RefreshArchivesAsync());
        UpdateServerUiState();
    }

    /// <summary>
    /// Stops the hosted server gracefully when the launcher closes if requested.
    /// </summary>
    public async Task StopIfRunningAsync()
    {
        if (!_stopping && _server.IsRunning)
        {
            _stopping = true;
            _nextArchiveUtc = null;
            ShowArchiveSchedule();
            UpdateServerUiState();
            await _work;
            await _server.StopGracefullyAsync();
        }

        await _session;
        await _work;
    }

    void LoadSettingsIntoControls()
    {
        if (_config is null) return;

        var s = _config.HostedServer;
        _updatingControls = true;
        SaveNameBox.Text = s.SaveName;
        ListenPortBox.Text = s.ListenPort.ToString(CultureInfo.InvariantCulture);
        RconPortBox.Text = s.RconPort.ToString(CultureInfo.InvariantCulture);
        ServerTransportBox.SelectedIndex = string.Equals(s.Transport, "tcp", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ServerModeBox.SelectedIndex = string.Equals(s.PlayerMode, "coop", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        MaxPlayersBox.Text = s.MaxPlayers.ToString(CultureInfo.InvariantCulture);
        NewGameStartBox.Text = s.NewGameStart;
        PauseWhenEmptyBox.IsChecked = s.PauseWhenEmpty;
        ShareModsBox.IsChecked = s.ShareMods;
        ArchiveOnStopBox.IsChecked = s.ArchiveOnStop;
        ScheduledArchivesBox.IsChecked = s.ScheduledArchives;
        ArchiveIntervalBox.Text = s.ArchiveIntervalMinutes.ToString(CultureInfo.InvariantCulture);
        MaxArchiveGiBBox.Text = s.MaxArchiveSizeGiB.ToString("0.##", CultureInfo.InvariantCulture);
        ServerConfigPathText.Text = HostedServerProcess.ServerConfigPath;
        if (string.IsNullOrWhiteSpace(CheckpointPathBox.Text)) CheckpointPathBox.Text = s.LegacyCheckpointPath;
        LegacyClaimPortBox.Text = s.LegacyClaimPort.ToString(CultureInfo.InvariantCulture);
        LegacyClaimDataBox.Text = s.LegacyClaimDataDirectory;
        _updatingControls = false;
    }

    bool SaveControlsIntoSettings()
    {
        if (_config is null || _updatingControls) return true;

        var s = _config.HostedServer;
        if (!int.TryParse(ListenPortBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int listenPort)
            || listenPort is < 1 or > 65535)
        {
            _status?.Invoke(LauncherText.Translate("Server listen port must be between 1 and 65535."));
            return false;
        }

        if (!int.TryParse(RconPortBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int rconPort)
            || rconPort is < 1 or > 65535 || rconPort == listenPort)
        {
            _status?.Invoke(LauncherText.Translate("RCON port must be between 1 and 65535 and different from the listen port."));
            return false;
        }

        if (!int.TryParse(MaxPlayersBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int maxPlayers)
            || maxPlayers < 0)
        {
            _status?.Invoke(LauncherText.Translate("Max players must be 0 or greater."));
            return false;
        }

        if (!double.TryParse(MaxArchiveGiBBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double maxGiB)
            || maxGiB < 0 || double.IsNaN(maxGiB) || double.IsInfinity(maxGiB))
        {
            _status?.Invoke(LauncherText.Translate("Max archive size (GiB) must be 0 or a positive number."));
            return false;
        }

        if (!int.TryParse(LegacyClaimPortBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int claimPort)
            || claimPort is < 0 or > 65535 || claimPort != 0 && (claimPort == rconPort
                || claimPort == listenPort && ServerTransportBox.SelectedItem is ComboBoxItem { Tag: "tcp" }))
        {
            _status?.Invoke(LauncherText.Translate("Invalid legacy Coop claim port."));
            return false;
        }

        s.SaveName = SaveNameBox.Text?.Trim() ?? "";
        s.ListenPort = listenPort;
        s.RconPort = rconPort;
        s.Transport = ServerTransportBox.SelectedItem is ComboBoxItem { Tag: "tcp" } ? "tcp" : "udp";
        s.PlayerMode = ServerModeBox.SelectedItem is ComboBoxItem { Tag: "coop" } ? "coop" : "clans";
        s.MaxPlayers = maxPlayers;
        s.NewGameStart = string.IsNullOrWhiteSpace(NewGameStartBox.Text) ? "Wanderer" : NewGameStartBox.Text.Trim();
        s.PauseWhenEmpty = PauseWhenEmptyBox.IsChecked == true;
        s.ShareMods = ShareModsBox.IsChecked == true;
        s.ArchiveOnStop = ArchiveOnStopBox.IsChecked == true;
        s.MaxArchiveSizeGiB = maxGiB;
        s.LegacyClaimPort = claimPort;
        s.LegacyClaimDataDirectory = string.IsNullOrWhiteSpace(LegacyClaimDataBox.Text) ? null : LegacyClaimDataBox.Text.Trim();
        _config.Save();
        return true;
    }

    public void RefreshSaves(string? selectName = null)
    {
        Directory.CreateDirectory(SavesDirectory);
        var names = Directory.EnumerateDirectories(SavesDirectory)
            .Where(d => !Path.GetFileName(d).StartsWith('.') && File.Exists(Path.Combine(d, SaveFolder.QuickSaveName)))
            .Select(Path.GetFileName)
            .OfType<string>()
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _updatingControls = true;
        SaveSlotBox.ItemsSource = names;
        string target = selectName ?? SaveNameBox.Text?.Trim() ?? _config?.HostedServer.SaveName ?? "";
        SaveSlotBox.SelectedItem = names.FirstOrDefault(n => string.Equals(n, target, StringComparison.OrdinalIgnoreCase));
        if (selectName is not null)
            SaveNameBox.Text = selectName;
        _updatingControls = false;
    }

    async Task RefreshArchivesAsync()
    {
        if (_archives.Root != ArchivesDirectory) _archives = new SaveArchiveStore(ArchivesDirectory);
        try
        {
            await Task.Run(_archives.Refresh);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status?.Invoke(ex.Message);
        }
        ShowArchives();
    }

    void ShowArchives()
    {
        // Publish only references. The worker owns the mutable list during the next pack or prune.
        var items = _archives.Archives.ToArray();
        ArchiveListBox.ItemsSource = items;
        ArchiveListBox.SelectedItem = items.FirstOrDefault();
        ArchiveSummaryText.Text = items.Length == 0
            ? LauncherText.Translate("No Brotli save archives in save-archives/ yet.")
            : LauncherText.Translate("{1} archive(s), {2} total compressed in save-archives/.", items.Length, FormatSize(_archives.TotalBytes));
    }

    static string FormatArchiveLabel(SaveArchiveListing info)
    {
        string localStamp = info.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string size = FormatSize(info.CompressedBytes);
        if (info.Summary is { } s)
        {
            return LauncherText.Translate("{1} · {2} (Day {3}, {4} clans, {5})",
                localStamp, info.SaveName, s.Day, s.ClanCount, size);
        }

        return $"{localStamp} · {info.SaveName} ({size})";
    }

    static string FormatSize(long bytes) => DataMove.Size(bytes);

    void UpdateServerUiState()
    {
        bool running = _server.IsRunning;
        StartServerButton.IsEnabled = !IsServerRunning && !Busy;
        SaveServerButton.IsEnabled = running && !Busy;
        StopServerButton.IsEnabled = running && !_stopping;
        SendRconButton.IsEnabled = running && !Busy;
        ArchiveNowButton.IsEnabled = PruneArchivesButton.IsEnabled = !Busy;
        RestoreArchiveButton.IsEnabled = !IsServerRunning && !Busy && ArchiveListBox.SelectedItem is SaveArchiveListing;
        MigrateCheckpointButton.IsEnabled = !IsServerRunning && !Busy;

        ServerStateBadge.Text = running
            ? (_server.IsReady ? LauncherText.Translate("Running (listening)") : LauncherText.Translate("Starting..."))
            : _server.LastExitCode is { } code
                ? LauncherText.Translate("Stopped (exit {1})", code)
                : LauncherText.Translate("Stopped");
    }

    void PollServerConsole()
    {
        string snapshot = _server.ConsoleSnapshot;
        if (!string.Equals(snapshot, _lastRenderedConsole, StringComparison.Ordinal))
        {
            _lastRenderedConsole = snapshot;
            ServerConsoleOutputBox.Text = snapshot;
            ServerConsoleOutputBox.CaretIndex = snapshot.Length;
        }

        UpdateServerUiState();
        CheckArchiveSchedule();
    }

    /// <summary>
    /// An external stop can arrive during a scheduled snapshot. Let that job finish before touching the archive store again.
    /// </summary>
    async Task FinishSessionAsync()
    {
        await _server.Completion;
        _pollTimer.Stop();
        _stopping = true;
        _nextArchiveUtc = null;
        PollServerConsole();
        ShowArchiveSchedule();
        await _work;
        RefreshSaves();

        var (hasPlayers, emptyTransitions) = _server.PlayerActivity;
        var settings = _config?.HostedServer;
        bool departurePending = settings is { ScheduledArchives: true } && emptyTransitions > _handledEmptyTransitions;
        bool archiveOnStop = settings is { ArchiveOnStop: true } && hasPlayers;
        if ((departurePending || archiveOnStop) && _server.StopArchiveSlot is { } slot)
            await ArchiveAsync(slot, scheduled: departurePending, onStop: true);
        else
            _status?.Invoke(LauncherText.Translate("Dedicated server stopped (exit code {1}).", _server.LastExitCode));

        _stopping = false;
    }

    void SaveSlotBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingControls || SaveSlotBox.SelectedItem is not string chosen) return;
        SaveNameBox.Text = chosen;
        SaveControlsIntoSettings();
    }

    void ServerField_LostFocus(object? sender, RoutedEventArgs e) => SaveControlsIntoSettings();

    void ServerCombo_Changed(object? sender, SelectionChangedEventArgs e) => SaveControlsIntoSettings();

    void ServerOption_Click(object? sender, RoutedEventArgs e) => SaveControlsIntoSettings();

    void ArchiveOnStop_Click(object? sender, RoutedEventArgs e) => SaveControlsIntoSettings();

    #region Scheduled archives

    /// <summary>
    /// Other server settings must not postpone a scheduled snapshot.
    /// </summary>
    void ScheduleChanged(object? sender, RoutedEventArgs e)
    {
        if (_updatingControls || _config is null) return;
        var settings = _config.HostedServer;
        bool enabled = ScheduledArchivesBox.IsChecked == true;
        if (!int.TryParse(ArchiveIntervalBox.Text?.Trim(), out int minutes) || !HostedServerSettings.ValidInterval(minutes))
        {
            minutes = settings.ArchiveIntervalMinutes;
            ArchiveIntervalBox.Text = minutes.ToString(CultureInfo.InvariantCulture);
            _status?.Invoke(LauncherText.Translate("Archive interval must be between 1 and 1440 minutes."));
        }

        if (settings.ScheduledArchives == enabled && settings.ArchiveIntervalMinutes == minutes) return;
        settings.ScheduledArchives = enabled;
        settings.ArchiveIntervalMinutes = minutes;
        _config.Save();
        _nextArchiveUtc = null;
        CheckArchiveSchedule();
        ShowArchiveSchedule();
    }

    /// <summary>
    /// The console timer also ticks off-tab. Preserve departures during other work and restart the regular interval when players return.
    /// </summary>
    void CheckArchiveSchedule()
    {
        if (_config is null || _stopping || !_server.IsRunning) return;

        var settings = _config.HostedServer;
        var (hasPlayers, emptyTransitions) = _server.PlayerActivity;
        if (!settings.ScheduledArchives)
        {
            _handledEmptyTransitions = emptyTransitions;
            return;
        }

        bool departurePending = emptyTransitions > _handledEmptyTransitions;
        if (!hasPlayers || departurePending) SetArchiveDeadline(null);
        if (!_server.IsReady || Busy) return;

        if (departurePending)
        {
            _handledEmptyTransitions++;
            _ = RunWorkAsync(ArchiveAsync(_server.ActiveSaveName, scheduled: true));
            return;
        }

        if (!hasPlayers) return;
        if (!HostedServerSettings.ValidInterval(settings.ArchiveIntervalMinutes)) return;
        var now = DateTimeOffset.UtcNow;
        if (_nextArchiveUtc > now) return;

        bool due = _nextArchiveUtc.HasValue;
        SetArchiveDeadline(now.AddMinutes(settings.ArchiveIntervalMinutes));
        if (due) _ = RunWorkAsync(ArchiveAsync(_server.ActiveSaveName, scheduled: true));
    }

    /// <summary>
    /// Refreshes the displayed schedule when its next deadline changes.
    /// </summary>
    void SetArchiveDeadline(DateTimeOffset? deadline)
    {
        if (_nextArchiveUtc == deadline) return;

        _nextArchiveUtc = deadline;
        ShowArchiveSchedule();
    }

    /// <summary>
    /// Last successful scheduled snapshot and next deadline, in local time.
    /// </summary>
    void ShowArchiveSchedule()
    {
        if (_config is null) return;
        var settings = _config.HostedServer;
        ArchiveIntervalBox.IsEnabled = settings.ScheduledArchives;
        ArchiveScheduleText.Text = HostedServerSettings.ValidInterval(settings.ArchiveIntervalMinutes)
            ? LauncherText.Translate("Last: {1} · Next: {2}", settings.LastScheduledArchiveUtc?.ToLocalTime().ToString("g") ?? "—",
                _nextArchiveUtc?.ToLocalTime().ToString("g") ?? "—")
            : LauncherText.Translate("Archive interval must be between 1 and 1440 minutes.");
    }

    /// <summary>
    /// Track an operation through completion, including during a requested server stop.
    /// </summary>
    async Task RunWorkAsync(Task work)
    {
        _work = work;
        UpdateServerUiState();
        await work;
        UpdateServerUiState();
    }

    #endregion

    void RefreshSaves_Click(object? sender, RoutedEventArgs e) => RefreshSaves();

    async void OpenSavesFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        Directory.CreateDirectory(SavesDirectory);
        await FileManager.OpenFolderAsync(window, SavesDirectory);
    }

    async void OpenServerLog_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        string dir = Path.GetDirectoryName(HostedServerProcess.LogFilePath)!;
        Directory.CreateDirectory(dir);
        await FileManager.OpenFolderAsync(window, dir);
    }

    async void OpenArchivesFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        Directory.CreateDirectory(ArchivesDirectory);
        await FileManager.OpenFolderAsync(window, ArchivesDirectory);
    }

    async void StartServer_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null || _resolveInstall is null || _resolveClient is null) return;
        if (Busy || IsServerRunning || !SaveControlsIntoSettings()) return;

        if (_resolveInstall() is not { } install)
        {
            _status?.Invoke(LauncherText.Translate("Set the Kenshi folder first (Settings)."));
            return;
        }

        if (_resolveClient() is not (string exe, string version))
            return;

        if (_saveMods is not null && !_saveMods())
            return;

        try
        {
            _server.Start(exe, install, _config.HostedServer);
            _handledEmptyTransitions = 0;
            _pollTimer.Start();
            _session = FinishSessionAsync();
            PollServerConsole();
            _status?.Invoke(LauncherText.Translate("Dedicated server started ({1}) on port {2}.",
                version, _config.HostedServer.ListenPort));
            await _session;
            UpdateServerUiState();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            _status?.Invoke(LauncherText.Translate("Could not start dedicated server: {1}", ex.Message));
        }
    }

    async void SaveServer_Click(object? sender, RoutedEventArgs e)
    {
        if (!_server.IsRunning || Busy || !SaveControlsIntoSettings()) return;
        await RunWorkAsync(SaveServerAsync());
    }

    /// <summary>
    /// A successful manual save also changes the active slot for scheduled snapshots.
    /// </summary>
    async Task SaveServerAsync()
    {
        try
        {
            string? requestedName = string.IsNullOrWhiteSpace(SaveNameBox.Text) ? null : SaveNameBox.Text.Trim();
            string reply = await _server.SaveWorldAsync(requestedName);
            PollServerConsole();
            RefreshSaves();
            _status?.Invoke(LauncherText.Translate("Server saved: {1}", reply));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException
            or ArgumentException or InvalidDataException or UnauthorizedAccessException)
        {
            _status?.Invoke(LauncherText.Translate("Server save failed: {1}", ex.Message));
        }
    }

    async void StopServer_Click(object? sender, RoutedEventArgs e)
    {
        if (!_server.IsRunning) return;

        StopServerButton.IsEnabled = false;
        _status?.Invoke(LauncherText.Translate("Saving and stopping dedicated server..."));
        await StopIfRunningAsync();
    }

    async void JoinLocalServer_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null || _joinLocalServer is null) return;
        if (!SaveControlsIntoSettings()) return;

        string address = "127.0.0.1:" + _config.HostedServer.ListenPort.ToString(CultureInfo.InvariantCulture);
        await _joinLocalServer(address, _config.HostedServer.Transport);
    }

    async void RconCommandBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _server.IsRunning)
        {
            e.Handled = true;
            await SubmitRconCommandAsync();
        }
    }

    async void SendRcon_Click(object? sender, RoutedEventArgs e) => await SubmitRconCommandAsync();

    async Task SubmitRconCommandAsync()
    {
        string cmd = RconCommandBox.Text?.Trim() ?? "";
        if (cmd.Length == 0 || !_server.IsRunning || Busy) return;

        RconCommandBox.Text = "";
        await RunWorkAsync(SendCommandAsync(cmd));
    }

    /// <summary>
    /// A console command can itself initiate a save or load.
    /// </summary>
    async Task SendCommandAsync(string cmd)
    {
        try
        {
            await _server.ExecuteRconAsync(cmd);
            PollServerConsole();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            _server.AppendExternalLine(LauncherText.Translate("RCON error: {1}", ex.Message));
            PollServerConsole();
            _status?.Invoke(LauncherText.Translate("RCON command failed: {1}", ex.Message));
        }
    }

    async void ArchiveNow_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null || Busy || !SaveControlsIntoSettings()) return;
        string slotName = SaveNameBox.Text?.Trim() ?? "";
        if (slotName.Length == 0)
        {
            _status?.Invoke(LauncherText.Translate("Select or enter a world save slot to archive."));
            return;
        }

        await RunWorkAsync(ArchiveAsync(slotName));
    }

    /// <summary>
    /// Scheduled and manual archives flush the live slot first. On exit the server has already stopped writing.
    /// </summary>
    async Task ArchiveAsync(string slot, bool scheduled = false, bool onStop = false)
    {
        if (_config is null) return;
        double maxGiB = _config.HostedServer.MaxArchiveSizeGiB;
        try
        {
            if (!onStop && (scheduled || _server.IsRunning))
            {
                await _server.SaveWorldAsync(slot);
                RefreshSaves();
            }

            string saveDir = SaveCatalog.SlotFolder(SavesDirectory, slot);
            if (!File.Exists(Path.Combine(saveDir, SaveFolder.QuickSaveName)))
            {
                _status?.Invoke(LauncherText.Translate("Save folder '{1}' was not found under save/.", slot));
                return;
            }
            _status?.Invoke(LauncherText.Translate("Compressing save '{1}' with Brotli...", slot));
            var (archive, prune) = await Task.Run(() =>
            {
                var created = _archives.Add(saveDir, slot);
                var pruned = SaveArchiveRetention.Prune(_archives, maxGiB);
                return (created, pruned);
            });

            if (scheduled)
            {
                _config.HostedServer.LastScheduledArchiveUtc = archive.CreatedUtc;
                ShowArchiveSchedule();
                _config.Save();
            }
            _status?.Invoke(onStop
                ? LauncherText.Translate("Server stopped; archived '{1}' ({2}, {3} old archive(s) pruned).",
                    archive.SaveName, FormatSize(archive.CompressedBytes), prune.DeletedCount)
                : LauncherText.Translate("Archived '{1}' -> {2} ({3}, {4} pruned).",
                    archive.SaveName, archive.FolderName, FormatSize(archive.CompressedBytes), prune.DeletedCount));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
            or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException or System.Text.Json.JsonException)
        {
            string message = LauncherText.Translate("Save archive failed: {1}", ex.Message);
            _server.AppendExternalLine(message);
            _status?.Invoke(message);
        }
        finally
        {
            ShowArchives();
        }
    }

    async void PruneArchives_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null || Busy || !SaveControlsIntoSettings()) return;
        double maxGiB = _config.HostedServer.MaxArchiveSizeGiB;
        if (maxGiB <= 0)
        {
            _status?.Invoke(LauncherText.Translate("Archive pruning is disabled when Max archive size is 0 GiB."));
            return;
        }

        await RunWorkAsync(PruneAsync(maxGiB));
    }

    /// <summary>
    /// Prune the shared archive store between snapshots.
    /// </summary>
    async Task PruneAsync(double maxGiB)
    {
        try
        {
            var result = await Task.Run(() => SaveArchiveRetention.Prune(_archives, maxGiB, refresh: true));
            _status?.Invoke(LauncherText.Translate("Pruned save archives: kept {1} ({2}), removed {3} ({4} freed).",
                result.KeptCount, FormatSize(result.KeptBytes), result.DeletedCount, FormatSize(result.FreedBytes)));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            _status?.Invoke(LauncherText.Translate("Archive prune failed: {1}", ex.Message));
        }
        ShowArchives();
    }

    async void RestoreArchive_Click(object? sender, RoutedEventArgs e)
    {
        if (IsServerRunning || Busy || ArchiveListBox.SelectedItem is not SaveArchiveListing selected)
            return;

        string targetName = !string.IsNullOrWhiteSpace(SaveNameBox.Text)
            ? SaveNameBox.Text.Trim()
            : selected.SaveName;
        string targetPath = Path.Combine(SavesDirectory, targetName);

        if (Directory.Exists(targetPath) && _confirm is not null)
        {
            bool ok = await _confirm(
                LauncherText.Translate("Restore save archive?"),
                LauncherText.Translate("Overwrite existing save slot '{1}' with archive '{2}'?", targetName, selected.FolderName),
                LauncherText.Translate("Restore"),
                LauncherText.Translate("Cancel"));
            if (!ok) return;
        }

        _busyArchiveOrMigrate = true;
        UpdateServerUiState();
        try
        {
            _status?.Invoke(LauncherText.Translate("Verifying and restoring archive '{1}'...", selected.FolderName));
            await Task.Run(() => SaveArchiveStore.RestoreToSaveRoot(selected.DirectoryPath, SavesDirectory, targetName));
            RefreshSaves(targetName);
            SaveControlsIntoSettings();
            _status?.Invoke(LauncherText.Translate("Restored archive '{1}' into save/{2}.", selected.FolderName, targetName));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            _status?.Invoke(LauncherText.Translate("Archive restore failed: {1}", ex.Message));
        }
        finally
        {
            _busyArchiveOrMigrate = false;
            UpdateServerUiState();
        }
    }

    async void BrowseCheckpoint_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LauncherText.Translate("Select legacy MeitouCoop checkpoint folder"),
            AllowMultiple = false,
        });
        if (folders is not [var folder] || folder.TryGetLocalPath() is not { } path)
            return;

        CheckpointPathBox.Text = path;
        if (string.IsNullOrWhiteSpace(MigrateTargetSaveBox.Text))
        {
            string baseName = new DirectoryInfo(path).Name;
            MigrateTargetSaveBox.Text = string.Equals(baseName, "checkpoints", StringComparison.OrdinalIgnoreCase)
                ? "migrated-coop"
                : "coop-" + baseName;
        }
    }

    void BindActiveKey_Click(object? sender, RoutedEventArgs e)
    {
        if (_resolveActiveAccount is null) return;

        var account = _resolveActiveAccount();
        string who = !string.IsNullOrWhiteSpace(MigrateHostAccountBox.Text)
            ? MigrateHostAccountBox.Text.Trim()
            : account.Name;
        string spec = who + "=" + account.Identity;

        string current = MigrateBindingsBox.Text?.Trim() ?? "";
        MigrateBindingsBox.Text = current.Length == 0 ? spec : current + ", " + spec;
    }

    async void MigrateCheckpoint_Click(object? sender, RoutedEventArgs e)
    {
        if (IsServerRunning || Busy) return;

        string checkpointPath = CheckpointPathBox.Text?.Trim() ?? "";
        if (checkpointPath.Length == 0 || !Directory.Exists(checkpointPath))
        {
            _status?.Invoke(LauncherText.Translate("Choose an existing legacy MeitouCoop checkpoint folder first."));
            return;
        }

        string targetSaveName = MigrateTargetSaveBox.Text?.Trim() ?? "";
        if (targetSaveName.Length == 0 || targetSaveName.Contains('/') || targetSaveName.Contains('\\'))
        {
            _status?.Invoke(LauncherText.Translate("Enter a valid target save name for the migrated FreeClans world."));
            return;
        }

        Dictionary<string, string> bindings;
        try
        {
            bindings = ParseBindingsText(MigrateBindingsBox.Text);
        }
        catch (ArgumentException ex)
        {
            _status?.Invoke(LauncherText.Translate("Invalid key binding: {1}", ex.Message));
            return;
        }

        string targetSaveDir = Path.Combine(SavesDirectory, targetSaveName);
        if (Directory.Exists(targetSaveDir) && _confirm is not null)
        {
            bool ok = await _confirm(
                LauncherText.Translate("Overwrite save slot?"),
                LauncherText.Translate("Save slot '{1}' already exists. Replace it with the migrated Coop checkpoint?", targetSaveName),
                LauncherText.Translate("Overwrite"),
                LauncherText.Translate("Cancel"));
            if (!ok) return;
        }

        string? hostAccount = string.IsNullOrWhiteSpace(MigrateHostAccountBox.Text) ? null : MigrateHostAccountBox.Text.Trim();
        _busyArchiveOrMigrate = true;
        UpdateServerUiState();
        try
        {
            _status?.Invoke(LauncherText.Translate("Migrating legacy Coop checkpoint into save/{1}...", targetSaveName));
            var report = await Task.Run(() => CoopCheckpointMigrator.Migrate(
                checkpointPath,
                targetSaveDir,
                new CoopMigrationOptions
                {
                    HostAccount = hostAccount,
                    AccountBindings = bindings,
                }));

            ServerModeBox.SelectedIndex = 0; // FreeClans mode
            RefreshSaves(targetSaveName);
            SaveControlsIntoSettings();

            MigrationReportText.Text = FormatMigrationReport(report);
            MigrationReportBox.IsVisible = true;
            _status?.Invoke(LauncherText.Translate("Migrated Coop checkpoint into save/{1} ({2} clan(s)).",
                targetSaveName, report.Clans.Count));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
                                       or System.Text.Json.JsonException or Meitou.Data.Fcs.FcsFormatException)
        {
            _status?.Invoke(LauncherText.Translate("Coop checkpoint migration failed: {1}", ex.Message));
        }
        finally
        {
            _busyArchiveOrMigrate = false;
            UpdateServerUiState();
        }
    }

    static Dictionary<string, string> ParseBindingsText(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return result;

        foreach (string part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0 || eq == part.Length - 1)
                throw new ArgumentException($"Expected '<account>=<key_hex>', got '{part}'.");

            string account = part[..eq].Trim();
            string key = CoopCheckpointMigrator.NormalizePlayerKeyIdentity(part[(eq + 1)..]);
            result[account] = key;
        }

        return result;
    }

    static string FormatMigrationReport(CoopMigrationReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(LauncherText.Translate("Host faction: {1} ({2}) · {3} cats · {4} squad(s), {5} character(s)",
            report.HostDisplayName, report.HostFactionId, report.HostMoney, report.HostSquadCount, report.HostCharacterCount));

        foreach (var clan in report.Clans)
        {
            string owners = clan.MemberAccounts.Count > 0 ? string.Join(", ", clan.MemberAccounts) : "-";
            sb.AppendLine(LauncherText.Translate(
                "Clan {1}: {2} · {3} cats · {4} squad(s), {5} char(s), {6} outpost(s), {7} site(s), {8} house(s) [{9}]",
                clan.ClanId, clan.Name, clan.Money, clan.SquadCount, clan.CharacterCount,
                clan.OutpostCount, clan.SiteCount, clan.PropertyCount, owners));
        }

        foreach (var acc in report.Accounts)
        {
            string bound = acc.BoundPlayerKey is not null ? " -> " + acc.BoundPlayerKey : "";
            sb.AppendLine(LauncherText.Translate("Account {1} (#{2}) -> {3}{4}",
                acc.DisplayName, acc.CoopPlayerId, acc.TargetFactionId, bound));
        }

        return sb.ToString().TrimEnd();
    }
}
