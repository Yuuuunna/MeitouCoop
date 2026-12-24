using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Meitou.Content;
using Meitou.Data.Save;
using Meitou.Simulation.Replication.Hub;

namespace Meitou.Launcher;

/// <summary>
/// Manages one dedicated <c>MeitouClient --server --no-gpu</c> child process, writes <c>meitou.server.json</c>, streams stdout/stderr to a bounded
/// console buffer and disk log, and issues <c>save</c>, <c>stop</c>, and live console commands over loopback Source RCON.
/// </summary>
sealed class HostedServerProcess
{
    readonly Lock _gate = new();
    readonly Queue<string> _lines = new();
    Process? _process;
    Task? _observer;
    string _rconPassword = "";
    int _rconPort;

    /// <summary>
    /// Online players counted from the child process's seat events under <see cref="_gate"/>.
    /// </summary>
    int _connectedPlayers;

    /// <summary>
    /// How often the last player has left this process, including during launcher archive work.
    /// </summary>
    long _emptyTransitions;

    /// <summary>
    /// Current presence and observed departures of the last player, read together before checking the archive schedule.
    /// </summary>
    public (bool HasPlayers, long EmptyTransitions) PlayerActivity
    {
        get
        {
            lock (_gate) return (_connectedPlayers > 0, _emptyTransitions);
        }
    }

    /// <summary>
    /// Completes after the server exits and its output streams have drained.
    /// </summary>
    public Task Completion => _observer ?? Task.CompletedTask;

    /// <summary>
    /// Whether the hosted server process is currently running.
    /// </summary>
    public bool IsRunning => _observer is { IsCompleted: false };

    /// <summary>
    /// True once the server logs that its replication listener is ready.
    /// </summary>
    public bool IsReady { get; private set; }

    /// <summary>
    /// Exit code of the most recently stopped server run.
    /// </summary>
    public int? LastExitCode { get; private set; }

    /// <summary>
    /// Logical save name for the current or last run. Unnamed new games use the server's shutdown slot.
    /// </summary>
    public string ActiveSaveName { get; private set; } = "shutdown";

    /// <summary>
    /// Live saves can take up to RconCommands.SaveTimeout, unlike simple console queries.
    /// </summary>
    static readonly TimeSpan SaveTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The named slot confirmed at shutdown, or the server's own shutdown save only if it was actually rewritten.
    /// </summary>
    public string? StopArchiveSlot => _savedBeforeStop ? ActiveSaveName : ShutdownStamp != _previousShutdown ? "shutdown" : null;

    /// <summary>
    /// A successful named save immediately before the launcher sent stop.
    /// </summary>
    bool _savedBeforeStop;

    /// <summary>
    /// Baseline for a stop from the console or the launcher.
    /// </summary>
    DateTime _previousShutdown;

    /// <summary>
    /// Modification time of the slot written by RCON stop.
    /// </summary>
    static DateTime ShutdownStamp => File.GetLastWriteTimeUtc(Path.Combine(LauncherConfig.DataDirectory, "save", "shutdown", SaveFolder.QuickSaveName));

    /// <summary>
    /// Path to <c>meitou.server.json</c> inside the launcher's active data folder.
    /// </summary>
    public static string ServerConfigPath => Path.Combine(LauncherConfig.DataDirectory, "meitou.server.json");

    /// <summary>
    /// Path to the persistent hosted-server log file.
    /// </summary>
    public static string LogFilePath => Path.Combine(LauncherConfig.DataDirectory, "logs", "hosted-server.log");

    /// <summary>
    /// Current console output snapshot (up to 300 recent lines).
    /// </summary>
    public string ConsoleSnapshot
    {
        get
        {
            lock (_gate) return string.Join(Environment.NewLine, _lines);
        }
    }

    /// <summary>
    /// Writes <c>meitou.server.json</c> and launches <c>MeitouClient --server --no-gpu</c>.
    /// </summary>
    public void Start(string clientExecutable, GameInstall install, HostedServerSettings settings)
    {
        if (IsRunning)
            throw new InvalidOperationException("The dedicated server is already running.");

        Directory.CreateDirectory(LauncherConfig.DataDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
        WriteServerConfigJson(ServerConfigPath, settings);

        _rconPort = settings.RconPort;
        _rconPassword = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        string saveRoot = Path.Combine(LauncherConfig.DataDirectory, "save");
        Directory.CreateDirectory(saveRoot);

        string trimmedSave = settings.SaveName.Trim();
        string? existingSaveDir = trimmedSave.Length > 0 ? Path.Combine(saveRoot, trimmedSave) : null;
        bool loadExisting = existingSaveDir is not null && File.Exists(Path.Combine(existingSaveDir, "quick.save"));

        ActiveSaveName = trimmedSave.Length > 0 ? trimmedSave : "shutdown";
        _previousShutdown = ShutdownStamp;
        _savedBeforeStop = false;

        var start = new ProcessStartInfo(clientExecutable)
        {
            WorkingDirectory = LauncherConfig.DataDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.Environment[GameInstall.EnvironmentVariable] = install.Root;
        start.Environment["MEITOU_DATA_DIR"] = LauncherConfig.DataDirectory;
        start.Environment["MEITOU_RCON_PASSWORD"] = _rconPassword;

        start.ArgumentList.Add("--server");
        start.ArgumentList.Add("--no-gpu");
        start.ArgumentList.Add("--utf8-names");
        start.ArgumentList.Add("--listen");
        start.ArgumentList.Add(settings.ListenPort.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--transport");
        start.ArgumentList.Add(string.Equals(settings.Transport, "tcp", StringComparison.OrdinalIgnoreCase) ? "tcp" : "udp");
        start.ArgumentList.Add("--player-mode");
        start.ArgumentList.Add(string.Equals(settings.PlayerMode, "coop", StringComparison.OrdinalIgnoreCase) ? "coop" : "clans");
        if (settings.MaxPlayers > 0)
        {
            start.ArgumentList.Add("--max-players");
            start.ArgumentList.Add(settings.MaxPlayers.ToString(CultureInfo.InvariantCulture));
        }

        if (settings.PauseWhenEmpty)
            start.ArgumentList.Add("--pause-when-empty");

        start.ArgumentList.Add("--rcon-port");
        start.ArgumentList.Add(settings.RconPort.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--rcon-bind");
        start.ArgumentList.Add("127.0.0.1");

        if (loadExisting)
        {
            start.ArgumentList.Add("--load");
            start.ArgumentList.Add(existingSaveDir!);
        }
        else
        {
            start.ArgumentList.Add("--new-game");
            if (!string.IsNullOrWhiteSpace(settings.NewGameStart))
                start.ArgumentList.Add(settings.NewGameStart.Trim());
        }

        var writer = new StreamWriter(LogFilePath, append: true) { AutoFlush = true };
        LegacyCoopClaimServer? claims = null;
        try
        {
            if (settings.LegacyClaimPort != 0)
            {
                if (!loadExisting || settings.PlayerMode != "clans") throw new InvalidOperationException("Legacy Coop claims require a migrated FreeClans save.");
                claims = new LegacyCoopClaimServer(existingSaveDir!, settings.LegacyClaimDataDirectory, settings.LegacyClaimPort,
                    _rconPort, _rconPassword, AppendExternalLine);
            }
            _process?.Dispose();
            _process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start dedicated server process.");
        }
        catch
        {
            claims?.Dispose();
            writer.Dispose();
            throw;
        }

        IsReady = false;
        LastExitCode = null;
        lock (_gate)
        {
            _lines.Clear();
            _connectedPlayers = 0;
            _emptyTransitions = 0;
        }

        string header = $"[{DateTimeOffset.Now:O}] {clientExecutable} {string.Join(' ', start.ArgumentList)}";
        AppendLine(header, writer);
        _observer = ObserveWithClaimsAsync(_process, writer, claims);
        if (claims is not null) _ = RunClaimsAsync(claims);
    }

    async Task ObserveWithClaimsAsync(Process process, StreamWriter log, LegacyCoopClaimServer? claims)
    {
        using (claims) await ObserveAsync(process, log);
    }

    async Task RunClaimsAsync(LegacyCoopClaimServer claims)
    {
        try { await claims.RunAsync(); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            AppendExternalLine(e.Message);
        }
    }

    /// <summary>
    /// Executes one RCON command against the running server and logs both the command and response to the live console.
    /// </summary>
    public async Task<string> ExecuteRconAsync(string command, CancellationToken ct = default, TimeSpan? deadline = null)
    {
        if (!IsRunning)
            throw new InvalidOperationException("The dedicated server is not running.");
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Enter an RCON command.", nameof(command));

        string trimmed = command.Trim();
        AppendExternalLine("> " + trimmed);
        string reply = await ServerRconClient.ExecuteAsync(_rconPort, _rconPassword, trimmed, ct, deadline);
        if (reply.Length > 0)
        {
            foreach (string line in reply.ReplaceLineEndings("\n").Split('\n'))
                AppendExternalLine(line);
        }

        return reply;
    }

    /// <summary>
    /// Saves the active world slot over RCON (<c>save &lt;saveName&gt;</c>).
    /// </summary>
    public async Task<string> SaveWorldAsync(string? saveNameOverride = null, CancellationToken ct = default)
    {
        string target = string.IsNullOrWhiteSpace(saveNameOverride) ? ActiveSaveName : saveNameOverride.Trim();
        string directory = SaveCatalog.SlotFolder(Path.Combine(LauncherConfig.DataDirectory, "save"), target);
        string quick = Path.Combine(directory, SaveFolder.QuickSaveName);
        DateTime previous = File.GetLastWriteTimeUtc(quick);

        // RconCommands waits for the writer to go idle, not for a successful install. Never archive an unchanged older slot.
        string reply = await ExecuteRconAsync("save " + target, ct, SaveTimeout);
        if (reply != "saved (" + target + ")") throw new InvalidOperationException(reply);
        if (!File.Exists(quick) || File.GetLastWriteTimeUtc(quick) == previous)
            throw new IOException(LauncherText.Translate("The server did not update save '{1}'.", target));

        ActiveSaveName = target;
        _previousShutdown = ShutdownStamp;
        return reply;
    }

    /// <summary>
    /// Saves the active slot (when named), requests a clean <c>stop</c> over RCON, and waits for exit before falling back to process termination.
    /// </summary>
    public async Task StopGracefullyAsync()
    {
        var proc = _process;
        var obs = _observer;
        if (proc is null || obs is null || obs.IsCompleted) return;

        try
        {
            if (!string.Equals(ActiveSaveName, "shutdown", StringComparison.OrdinalIgnoreCase)) await SaveBeforeStopAsync();
            await ExecuteRconAsync("stop", deadline: SaveTimeout);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            AppendExternalLine(LauncherText.Translate("RCON stop did not answer ({1}); terminating server process.", ex.Message));
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await obs.WaitAsync(waitTimeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            await obs;
        }
    }

    /// <summary>
    /// If the named save fails, the server's stop command still writes the shutdown slot.
    /// </summary>
    async Task SaveBeforeStopAsync()
    {
        try
        {
            await SaveWorldAsync();
            _savedBeforeStop = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException
            or System.Net.Sockets.SocketException or ArgumentException or UnauthorizedAccessException)
        {
            AppendExternalLine(LauncherText.Translate("Server save failed: {1}", ex.Message));
        }
    }

    /// <summary>
    /// Updates only the launcher-owned keys in <c>meitou.server.json</c>, keeping other server options and secrets.
    /// </summary>
    public static void WriteServerConfigJson(string path, HostedServerSettings settings)
    {
        using var existing = ReadServerConfig(path);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            if (existing is not null)
            {
                foreach (var property in existing.RootElement.EnumerateObject())
                {
                    // noShareMods is the inverse spelling of the launcher-owned shareMods switch.
                    if (property.Name is "listen" or "transport" or "playerMode" or "maxPlayers" or "pauseWhenEmpty"
                        or "shareMods" or "noShareMods" or "rconPort" or "rconBind")
                        continue;
                    property.WriteTo(w);
                }
            }

            w.WriteNumber("listen", settings.ListenPort);
            w.WriteString("transport", string.Equals(settings.Transport, "tcp", StringComparison.OrdinalIgnoreCase) ? "tcp" : "udp");
            w.WriteString("playerMode", string.Equals(settings.PlayerMode, "coop", StringComparison.OrdinalIgnoreCase) ? "coop" : "clans");
            w.WriteNumber("maxPlayers", Math.Max(0, settings.MaxPlayers));
            w.WriteBoolean("pauseWhenEmpty", settings.PauseWhenEmpty);
            w.WriteBoolean("shareMods", settings.ShareMods);
            w.WriteNumber("rconPort", settings.RconPort);
            w.WriteString("rconBind", "127.0.0.1");
            w.WriteEndObject();
        }

        AtomicFile.WriteAllBytes(path, ms.ToArray());
    }

    /// <summary>
    /// Reads an existing server config using the same JSON syntax as the server. Refuse to start rather than replace an unreadable or malformed file.
    /// </summary>
    static JsonDocument? ReadServerConfig(string path)
    {
        try
        {
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var document = JsonDocument.Parse(File.ReadAllText(path), options);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;

            document.Dispose();
            throw new InvalidOperationException($"{path} is not a JSON object.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not read server configuration: {path}", ex);
        }
    }

    async Task ObserveAsync(Process process, StreamWriter log)
    {
        int code = -1;
        using (log)
        {
            try
            {
                await Task.WhenAll(
                    DrainStreamAsync(process.StandardOutput, log),
                    DrainStreamAsync(process.StandardError, log),
                    process.WaitForExitAsync()).ConfigureAwait(false);
                code = process.ExitCode;
                LastExitCode = code;
                AppendLine($"[{DateTimeOffset.Now:O}] " + LauncherText.Translate("Exit code: {1}", code), log);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                AppendLine(ex.Message, log);
                await process.WaitForExitAsync().ConfigureAwait(false);
                code = process.ExitCode;
                LastExitCode = code;
            }
        }
    }

    async Task DrainStreamAsync(StreamReader reader, StreamWriter log)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            AppendLine(line, log);
    }

    void AppendLine(string line, StreamWriter log)
    {
        lock (_gate)
        {
            ObservePlayerActivity(line);
            if (line.Contains("listening on", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("hub ", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("rcon ", StringComparison.OrdinalIgnoreCase))
            {
                IsReady = true;
            }

            EnqueueBounded(line);
            try
            {
                log.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Reads seat changes before console truncation. A server that starts empty has no departure to archive.
    /// </summary>
    void ObservePlayerActivity(string line)
    {
        int change = SeatAnnouncer.ReadPresenceChange(line);
        if (change == 0 || _connectedPlayers + change < 0) return;

        _connectedPlayers += change;
        if (_connectedPlayers == 0) _emptyTransitions++;
    }

    public void AppendExternalLine(string line)
    {
        lock (_gate) EnqueueBounded(line);
    }

    void EnqueueBounded(string line)
    {
        _lines.Enqueue(line.Length > 2000 ? line[..2000] : line);
        while (_lines.Count > 300) _lines.Dequeue();
    }
}
