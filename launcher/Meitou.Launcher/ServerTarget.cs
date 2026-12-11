using System.Diagnostics;
using System.Text.Json;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// A dedicated server executable and its persistent configuration, independent of the selected game client.
/// </summary>
sealed record ServerTarget(string Exe, string ConfigPath)
{
    /// <summary>
    /// The platform's dedicated server apphost name.
    /// </summary>
    public static string ExecutableName => OperatingSystem.IsWindows() ? "Meitou.Server.exe" : "Meitou.Server";

    /// <summary>
    /// A persistent console log beside this configuration, retained across executable upgrades.
    /// </summary>
    public string LogPath => ConfigPath + ".launcher.log";

    /// <summary>
    /// Resolves an explicitly chosen folder or apphost without falling back to another server build.
    /// </summary>
    public static ServerTarget Resolve(string path, string configPath)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Choose a dedicated server folder or executable.");
        if (string.IsNullOrWhiteSpace(configPath)) throw new ArgumentException("Choose a server configuration file.");

        string exe = Path.GetFullPath(path.Trim().Trim('"'));
        if (Directory.Exists(exe)) exe = Path.Combine(exe, ExecutableName);
        if (!File.Exists(exe) || !Path.GetFileName(exe).Equals(ExecutableName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("No Meitou.Server executable was found at this path.");

        return new(exe, Path.GetFullPath(configPath.Trim().Trim('"')));
    }

    /// <summary>
    /// Finds a built server only after an explicit checkout search.
    /// </summary>
    public static string? FindCheckout() => GameTarget.FindCheckout("Meitou.Server", FindExecutable);

    /// <summary>
    /// Looks for the dedicated apphost directly in a build directory.
    /// </summary>
    static string? FindExecutable(string folder)
    {
        string exe = Path.Combine(folder, ExecutableName);
        return File.Exists(exe) ? exe : null;
    }

    /// <summary>
    /// Creates a hidden console child with redirected commands and logs, without renderer, Steam or client launch options.
    /// </summary>
    public ProcessStartInfo CreateStartInfo(GameInstall install, Guid? checkpoint)
    {
        string workingDirectory = Path.GetDirectoryName(ConfigPath)!;
        Directory.CreateDirectory(workingDirectory);
        var start = CreateStartInfo(workingDirectory);
        start.Environment[GameInstall.EnvironmentVariable] = install.Root;
        if (checkpoint is { } id)
        {
            start.ArgumentList.Add("--restore-checkpoint");
            start.ArgumentList.Add(id.ToString("D"));
        }
        return start;
    }

    /// <summary>
    /// Reads the selected server's catalogue without loading Kenshi content or starting a listener.
    /// </summary>
    public async Task<ServerCheckpointInfo[]> ListCheckpointsAsync()
    {
        var start = CreateStartInfo(Path.GetDirectoryName(Exe)!);
        start.ArgumentList.Add("--list-checkpoints");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The dedicated server did not start.");
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token));
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new TimeoutException("The server did not return its checkpoint history within 30 seconds.");
        }

        if (process.ExitCode != 0)
        {
            using var lines = new StringReader(await errors);
            throw new IOException(LauncherText.Translate("Could not load server checkpoints (exit code {1}). {2}", process.ExitCode, lines.ReadLine()));
        }

        return JsonSerializer.Deserialize(await output, ServerCheckpointJson.Default.ServerCheckpointInfoArray)
            ?? throw new InvalidDataException("The server returned no checkpoint list.");
    }

    /// <summary>
    /// Creates a hidden dedicated server child with its own runtime and redirected streams.
    /// </summary>
    ProcessStartInfo CreateStartInfo(string workingDirectory)
    {
        var start = new ProcessStartInfo(Exe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        ClientRuntime.Configure(start);
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(ConfigPath);
        return start;
    }
}
