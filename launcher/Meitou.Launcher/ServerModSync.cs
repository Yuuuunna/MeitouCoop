using Meitou.Connections;

namespace Meitou.Launcher;

/// <summary>
/// One cancellable pre-launch synchronization, keeping network downloads and profile publication outside the window's process-start code.
/// </summary>
sealed class ServerModSync
{
    /// <summary>
    /// The current operation, including its download and file verification.
    /// </summary>
    CancellationTokenSource? _stop;

    /// <summary>
    /// Prevents another Play or Connect from racing a pending mod selection.
    /// </summary>
    public bool IsBusy => _stop is not null;

    /// <summary>
    /// Requests cancellation without touching existing verified caches.
    /// </summary>
    public void Cancel() => _stop?.Cancel();

    /// <summary>
    /// Queries, obtains explicit executable-code consent and publishes the verified server profile before any client is started.
    /// </summary>
    public async Task<ServerModSession?> PrepareAsync(GameTarget target, string address, Func<ServerModManifest, Task<bool>> consent, IProgress<string> status,
        string? identity = null)
    {
        if (IsBusy) throw new InvalidOperationException("Server mods are already synchronizing.");

        using var stop = new CancellationTokenSource();
        _stop = stop;
        try
        {
            if (target.Local && identity is null) await target.RefreshSchemaAsync();
            stop.Token.ThrowIfCancellationRequested();
            if (target.ReadSchema()?.ServerModSyncFormat != 1)
                throw new InvalidOperationException("Update the selected client to support isolated server mod synchronization.");

            status.Report(LauncherText.Translate("Reading the server mod list…"));
            var (manifest, selective) = await ServerModClient.QueryLibraryAsync(address, identity, stop.Token);
            if (!manifest.Available) throw new InvalidOperationException("This server has disabled mod downloads (ShareMods).");
            if (manifest.Mods.Any(m => m.ExecuteCode) && !await consent(manifest)) return null;

            stop.Token.ThrowIfCancellationRequested();
            status.Report(LauncherText.Translate("Checking {1} server mods…", manifest.Mods.Length));
            string root = Path.Combine(LauncherConfig.DataDirectory, "server-mods");
            string directory = await Task.Run(() => PrepareLibraryAsync(root, address, identity, manifest, selective, status, stop.Token),
                stop.Token);
            return new(directory);
        }
        finally
        {
            _stop = null;
        }
    }

    /// <summary>
    /// Chooses the transfer once from negotiated capability; a failed selective transfer is never retried as a full archive.
    /// </summary>
    static Task<string> PrepareLibraryAsync(string root, string address, string? identity, ServerModManifest manifest, bool selective,
        IProgress<string> status, CancellationToken token)
    {
        const long mib = 1024 * 1024;
        Task DownloadArchive(string path, CancellationToken cancellation)
        {
            var progress = new Progress<long>(done => status.Report(LauncherText.Translate("Downloading server mods: {1} / {2} MiB",
                done / mib, manifest.ArchiveBytes / mib)));
            return ServerModClient.DownloadAsync(address, manifest, path, progress, identity, cancellation);
        }

        Task DownloadVersions(IReadOnlyList<ServerModVersion> versions, Func<ServerModVersion, Stream, CancellationToken, Task> receive,
            CancellationToken cancellation)
        {
            long total = versions.SelectMany(version => version.Files).Sum(file => file.Length);
            long done = 0;
            async Task Receive(ServerModVersion version, Stream stream, CancellationToken transfer)
            {
                await receive(version, stream, transfer).ConfigureAwait(false);
                done += version.Files.Sum(file => file.Length);
                status.Report(LauncherText.Translate("Downloading server mods: {1} / {2} MiB", done / mib, total / mib));
            }

            status.Report(LauncherText.Translate("Downloading server mods: {1} / {2} MiB", 0, total / mib));
            return ServerModClient.DownloadVersionsAsync(address, identity, manifest, versions, Receive, cancellation);
        }

        token.ThrowIfCancellationRequested();
        ServerModSession.ReapExited(root);
        return new ServerModLibrary(root).PrepareAsync(manifest, DownloadArchive, selective ? DownloadVersions : null, token);
    }

    /// <summary>
    /// Supplies only the synchronized client process with its mod roots, exact order and consented code permissions.
    /// </summary>
    public static void Configure(System.Diagnostics.ProcessStartInfo start, string directory)
    {
        start.Environment["MEITOU_MODS_DIRECTORY"] = Path.Combine(directory, "mods");
        start.Environment[ServerModProfile.EnvironmentVariable] = Path.Combine(directory, "profile.json");
        start.Environment["MEITOU_MODS_CFG"] = Path.Combine(directory, "mods.cfg");
    }
}
