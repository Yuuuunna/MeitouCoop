namespace Meitou.Connections;

/// <summary>
/// Stores verified mod versions by name and fingerprint. A connection only materializes its selected versions.
/// </summary>
public sealed class ServerModLibrary(string root)
{
    /// <summary>
    /// Plans against the exact manifest, imports only missing versions and returns an isolated launch directory.
    /// </summary>
    public async Task<string> PrepareAsync(ServerModManifest manifest, Func<string, CancellationToken, Task> downloadArchive,
        Func<IReadOnlyList<ServerModVersion>, Func<ServerModVersion, Stream, CancellationToken, Task>, CancellationToken, Task>? downloadVersions,
        CancellationToken token)
    {
        ServerModCache.ValidateProfile(manifest);
        var versions = ServerModVersion.FromManifest(manifest);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        using var gate = File.Open(Path.Combine(root, "library.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        CheckUnlinked(Path.Combine(root, "library"));
        string sessions = Path.Combine(root, "sessions");
        CheckUnlinked(sessions);
        string session = Path.Combine(sessions, Guid.NewGuid().ToString("N"));
        string mods = Path.Combine(session, "mods");
        Directory.CreateDirectory(mods);
        try
        {
            var missing = await AssembleAsync(versions, session, manifest.Identity, token).ConfigureAwait(false);
            if (missing.Count != 0)
                await FillAsync(manifest, missing, session, downloadArchive, downloadVersions, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            ServerModCache.WriteProfile(session, manifest);
            return session;
        }
        catch
        {
            Directory.Delete(session, recursive: true);
            throw;
        }
    }

    /// <summary>
    /// Copies and checks each existing version in one read. The missing list keeps the manifest's order.
    /// </summary>
    async Task<List<ServerModVersion>> AssembleAsync(ServerModVersion[] versions, string session, string identity, CancellationToken token)
    {
        string legacy = Path.Combine(root, identity);
        string staged = Path.Combine(session, "legacy-import");
        CheckUnlinked(legacy);
        var missing = new List<ServerModVersion>();
        foreach (var version in versions)
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.Combine(session, "mods", version.Name);
            if (await TryCopyVersionAsync(version, VersionPath(version), destination, token).ConfigureAwait(false)) continue;
            if (await ImportLegacyAsync(version, legacy, staged, destination, token).ConfigureAwait(false)) continue;

            missing.Add(version);
        }

        return missing;
    }

    /// <summary>
    /// Adopts verified files from the exact legacy snapshot without changing its files or trusting its old profile.
    /// </summary>
    async Task<bool> ImportLegacyAsync(ServerModVersion version, string legacy, string staged, string destination, CancellationToken token)
    {
        string source = Path.Combine(legacy, "mods", version.Name);
        if (!await TryCopyVersionAsync(version, source, staged, token).ConfigureAwait(false)) return false;

        Publish(version, staged);
        return await TryCopyVersionAsync(version, VersionPath(version), destination, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Selective transfers commit one complete version at a time. Legacy transfers verify the full ZIP before importing versions.
    /// </summary>
    async Task FillAsync(ServerModManifest manifest, List<ServerModVersion> missing, string session,
        Func<string, CancellationToken, Task> downloadArchive,
        Func<IReadOnlyList<ServerModVersion>, Func<ServerModVersion, Stream, CancellationToken, Task>, CancellationToken, Task>? downloadVersions,
        CancellationToken token)
    {
        string staging = Path.Combine(session, "import");
        Directory.CreateDirectory(staging);
        if (downloadVersions is null)
        {
            string archive = Path.Combine(staging, "download.zip");
            await downloadArchive(archive, token).ConfigureAwait(false);
            await ServerModCache.ExtractAsync(archive, staging, manifest, token).ConfigureAwait(false);
        }
        else
        {
            Task Receive(ServerModVersion version, Stream stream, CancellationToken cancellation)
                => InstallAsync(version, staging, stream, cancellation);

            await downloadVersions(missing, Receive, token).ConfigureAwait(false);
        }

        foreach (var version in missing)
        {
            token.ThrowIfCancellationRequested();
            if (downloadVersions is null) Publish(version, Path.Combine(staging, "mods", version.Name));
            if (!await TryCopyVersionAsync(version, VersionPath(version), Path.Combine(session, "mods", version.Name), token).ConfigureAwait(false))
                throw new InvalidDataException("The synchronized mod version could not be verified: " + version.Name);
        }

        Directory.Delete(staging, recursive: true);
    }

    /// <summary>
    /// Verifies a downloaded mod before making that version available to future connections.
    /// </summary>
    async Task InstallAsync(ServerModVersion version, string staging, Stream stream, CancellationToken token)
    {
        string folder = Path.Combine(staging, version.Name);
        foreach (var file in version.Files)
        {
            string path = MemberPath(folder, version, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await ServerModCache.CopyVerifiedAsync(stream, output, file, token, contiguous: true).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        Publish(version, folder);
    }

    /// <summary>
    /// Inventories the source without following links, then copies only advertised files while verifying them.
    /// </summary>
    static async Task<bool> TryCopyVersionAsync(ServerModVersion version, string source, string destination, CancellationToken token)
    {
        CheckUnlinked(Path.GetDirectoryName(source)!);
        if (!Directory.Exists(source)) return false;

        var inventory = new HashSet<string>(StringComparer.Ordinal);
        if (!ServerModCache.CollectFiles(source, source, inventory) || inventory.Count != version.Files.Length) return false;
        if (!version.Files.All(file => inventory.Contains(RelativeMember(version, file)))) return false;

        try
        {
            foreach (var file in version.Files)
            {
                string path = MemberPath(destination, version, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var input = File.OpenRead(MemberPath(source, version, file));
                await using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await ServerModCache.CopyVerifiedAsync(input, output, file, token).ConfigureAwait(false);
            }
        }
        catch (InvalidDataException)
        {
            Directory.Delete(destination, recursive: true);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Publishes one immutable version without overwriting any sibling version.
    /// </summary>
    void Publish(ServerModVersion version, string staging)
    {
        string target = VersionPath(version);
        string group = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(group);
        CheckUnlinked(group);
        ServerModCache.Publish(staging, target);
    }

    /// <summary>
    /// Never reads or publishes through a linked library or session parent.
    /// </summary>
    static void CheckUnlinked(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A server mod directory is linked: " + path);
    }

    /// <summary>
    /// The on-disk catalog is the index: no duplicated metadata or full-library scan is needed when connecting.
    /// </summary>
    string VersionPath(ServerModVersion version) => Path.Combine(root, "library", version.Name, version.Fingerprint);

    /// <summary>
    /// Removes the validated mods/name prefix from a declared member.
    /// </summary>
    static string RelativeMember(ServerModVersion version, ServerModFile file) => file.Path[(6 + version.Name.Length)..];

    /// <summary>
    /// Places a declared member relative to its version folder.
    /// </summary>
    static string MemberPath(string folder, ServerModVersion version, ServerModFile file)
        => Path.Combine(folder, RelativeMember(version, file).Replace('/', Path.DirectorySeparatorChar));
}
