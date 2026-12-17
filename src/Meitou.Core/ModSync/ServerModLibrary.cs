using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Meitou.Content;

namespace Meitou.ModSync;

/// <summary>
/// Result of preparing an isolated client session mod root and <c>mods.cfg</c> from a server's <see cref="DirectModCatalog"/> or parity plan,
/// leaving the player's own <c>mods/</c> directory and <c>data/mods.cfg</c> untouched.
/// </summary>
/// <param name="SessionModsDirectory">Isolated session mod directory (<c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;</c>).</param>
/// <param name="ModsCfgPath">Session load-order file (<c>&lt;data&gt;/mp-session/mods.cfg</c>).</param>
/// <param name="DownloadedMods">Number of missing or changed mods downloaded from the server into the content-addressed library.</param>
/// <param name="ReusedMods">Number of mods satisfied from local installations or previously cached library versions.</param>
public sealed record PreparedModSession(string SessionModsDirectory, string ModsCfgPath, int DownloadedMods, int ReusedMods);

/// <summary>
/// Progress update emitted while downloading and verifying server-shared mods.
/// </summary>
/// <param name="ModName">Name of the mod currently being transferred or verified.</param>
/// <param name="CompletedMods">Zero-based index of completed mods among those needing download.</param>
/// <param name="TotalMods">Total number of mods needing download.</param>
/// <param name="BytesReceived">Uncompressed verified bytes received so far across all missing mods.</param>
/// <param name="TotalBytes">Total uncompressed bytes across all missing mods.</param>
public readonly record struct DirectModProgress(string ModName, int CompletedMods, int TotalMods, long BytesReceived, long TotalBytes);

/// <summary>
/// Content-addressed client library (<c>&lt;data&gt;/server-mods/library/&lt;modName&gt;/&lt;versionSha256&gt;/</c>) and isolated per-session mod
/// materializer (<c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;/</c> + <c>&lt;data&gt;/mp-session/mods.cfg</c>). Usable by both
/// <c>Meitou.Launcher</c> before starting the client and in-game <c>ModSyncRun</c> before relaunching.
/// </summary>
public static class ServerModLibrary
{
    #region Library Paths & Verification

    /// <summary>
    /// Number of past materialized session folders retained when pruning old <c>&lt;data&gt;/server-mods/sessions</c> directories.
    /// </summary>
    const int RetainedSessions = 6;

    /// <summary>
    /// Delegate that fetches one <see cref="DirectModChunk"/> for a <see cref="DirectModFileRequest"/> over any transport (TCP pre-connect or live
    /// <c>IConnection</c>).
    /// </summary>
    public delegate Task<DirectModChunk> ChunkFetcher(DirectModFileRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The immutable library folder for <paramref name="modName"/> at <paramref name="versionSha256"/>.
    /// </summary>
    public static string VersionDirectory(string modName, string versionSha256) =>
        Path.Combine(DataFolder.ServerModsLibrary, modName, versionSha256.ToLowerInvariant());

    /// <summary>
    /// Checks whether a local or Workshop <see cref="ModInfo"/> on disk already matches every file and digest of <paramref name="entry"/>, allowing
    /// the session to run directly against the existing installation without re-downloading or copying it unless shadowed.
    /// </summary>
    public static bool MatchesFolder(string folder, DirectModEntry entry)
    {
        if (!Directory.Exists(folder) || IsReparsePoint(folder)) return false;

        foreach (var file in entry.Files)
        {
            if (!DirectModWire.IsSafeRelativePath(file.RelativePath)) return false;

            string full = Path.Combine(folder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!VerifyFile(full, file.Length, file.Sha256)) return false;
        }

        return !HasUnexpectedCodeFiles(folder, entry);
    }

    /// <summary>
    /// Checks whether the content-addressed library already holds a complete, byte-verified copy of <paramref name="entry"/>.
    /// </summary>
    public static bool HasVerifiedVersion(DirectModEntry entry)
    {
        if (!DirectModWire.IsSafeModName(entry.Name) || !DirectModWire.IsValidSha256(entry.VersionSha256)) return false;

        string dir = VersionDirectory(entry.Name, entry.VersionSha256);
        if (!Directory.Exists(dir) || IsReparsePoint(dir)) return false;

        var onDisk = new HashSet<string>(StringComparer.Ordinal);
        if (!CollectRegularFiles(dir, dir, onDisk) || onDisk.Count != entry.Files.Count) return false;

        foreach (var file in entry.Files)
        {
            if (!onDisk.Contains(file.RelativePath)) return false;

            string full = Path.Combine(dir, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!VerifyFile(full, file.Length, file.Sha256)) return false;
        }

        return true;
    }

    #endregion

    #region Selective Download & Session Materialization

    /// <summary>
    /// Validates <paramref name="catalog"/>, selectively downloads only missing or changed mod versions via <paramref name="fetchChunk"/> into
    /// <c>&lt;data&gt;/server-mods/library/&lt;modName&gt;/&lt;versionSha256&gt;/</c>, materializes an isolated session root under
    /// <c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;/</c> plus <c>&lt;data&gt;/mp-session/mods.cfg</c>, and returns the launch paths.
    /// </summary>
    public static async Task<PreparedModSession> PrepareSessionAsync(
        GameInstall install,
        DirectModCatalog catalog,
        ChunkFetcher fetchChunk,
        IProgress<DirectModProgress>? progress,
        CancellationToken cancellationToken)
    {
        ValidateCatalog(catalog);

        var localMods = DiscoverNonSessionMods(install);
        var byName = catalog.Mods.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var missing = new List<DirectModEntry>();
        var needSessionCopy = new List<DirectModEntry>();
        int reused = 0;

        foreach (string modName in catalog.EnabledMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!byName.TryGetValue(modName, out var entry)) continue;

            if (localMods.TryGetValue(modName, out var local) && MatchesFolder(local.Folder, entry))
            {
                reused++;
                continue;
            }

            needSessionCopy.Add(entry);
            if (HasVerifiedVersion(entry)) reused++;
            else missing.Add(entry);
        }

        if (missing.Count > 0)
            await DownloadMissingVersionsAsync(missing, fetchChunk, progress, cancellationToken).ConfigureAwait(false);

        string sessionDir = MaterializeSessionRoot(needSessionCopy, cancellationToken);
        string modsCfg = WriteSessionModsCfg(catalog.EnabledMods);
        return new PreparedModSession(sessionDir, modsCfg, missing.Count, reused);
    }

    /// <summary>
    /// Discovers the player's baseline Workshop and local <c>mods/</c> installations while ignoring any prior <c>MEITOU_MODS_DIRECTORY</c>, so a
    /// local mod with another version is properly shadowed in the new session directory.
    /// </summary>
    static Dictionary<string, ModInfo> DiscoverNonSessionMods(GameInstall install)
    {
        string? previous = DataFolder.SessionModsRoot;
        DataFolder.UseSessionModsDirectory(null);
        try
        {
            return ModList.Discover(install).ToDictionary(m => m.Name, StringComparer.Ordinal);
        }
        finally
        {
            if (previous is not null) DataFolder.UseSessionModsDirectory(previous);
            else DataFolder.ClearSessionModsDirectory();
        }
    }

    /// <summary>
    /// Downloads and SHA-256-verifies every mod in <paramref name="missing"/> into the immutable content-addressed library before atomic publish.
    /// </summary>
    static async Task DownloadMissingVersionsAsync(
        IReadOnlyList<DirectModEntry> missing,
        ChunkFetcher fetchChunk,
        IProgress<DirectModProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(DataFolder.ServerModsLibrary);
        EnsureNotReparsePoint(DataFolder.ServerModsLibrary);

        long totalBytes = missing.Sum(m => m.Files.Sum(f => f.Length));
        long receivedBytes = 0;

        for (int m = 0; m < missing.Count; m++)
        {
            var entry = missing[m];
            progress?.Report(new DirectModProgress(entry.Name, m, missing.Count, receivedBytes, totalBytes));

            string target = VersionDirectory(entry.Name, entry.VersionSha256);
            string group = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(group);
            EnsureNotReparsePoint(group);

            string staging = Path.Combine(group, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                foreach (var file in entry.Files)
                {
                    receivedBytes = await DownloadVerifiedFileAsync(
                        entry, file, staging, fetchChunk, m, missing.Count, receivedBytes, totalBytes, progress, cancellationToken)
                        .ConfigureAwait(false);
                }

                PublishDirectory(staging, target);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
        }

        progress?.Report(new DirectModProgress("", missing.Count, missing.Count, receivedBytes, totalBytes));
    }

    /// <summary>
    /// Downloads one file chunk-by-chunk, decompresses deflate payloads with strict output bounds, and verifies the complete file's SHA-256 digest.
    /// </summary>
    static async Task<long> DownloadVerifiedFileAsync(
        DirectModEntry mod,
        DirectModFileEntry file,
        string stagingFolder,
        ChunkFetcher fetchChunk,
        int modIndex,
        int modCount,
        long receivedSoFar,
        long totalBytes,
        IProgress<DirectModProgress>? progress,
        CancellationToken cancellationToken)
    {
        string destination = Path.Combine(stagingFolder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
        {
            long offset = 0;
            while (offset < file.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int want = (int)Math.Min(DirectModWire.MaxChunkBytes, file.Length - offset);
                var chunk = await fetchChunk(new DirectModFileRequest(mod.Name, file.RelativePath, offset, want), cancellationToken)
                    .ConfigureAwait(false);

                if (chunk.Error is not null)
                    throw new InvalidDataException($"Server refused mod file '{mod.Name}/{file.RelativePath}': {chunk.Error}");

                if (chunk.Offset != offset || chunk.TotalLength != file.Length || chunk.UncompressedLength <= 0 || chunk.UncompressedLength > want)
                    throw new InvalidDataException($"Invalid chunk bounds while downloading '{mod.Name}/{file.RelativePath}'.");

                WriteChunkBytes(chunk, output, hash);
                offset += chunk.UncompressedLength;
                receivedSoFar += chunk.UncompressedLength;
                progress?.Report(new DirectModProgress(mod.Name, modIndex, modCount, receivedSoFar, totalBytes));
            }
        }

        string actualSha = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (!actualSha.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch for downloaded server mod file '{mod.Name}/{file.RelativePath}'.");

        return receivedSoFar;
    }

    /// <summary>
    /// Decompresses or copies <paramref name="chunk"/> into <paramref name="output"/> and appends the verified uncompressed bytes to
    /// <paramref name="hash"/>, rejecting zip-bomb expansion past <see cref="DirectModChunk.UncompressedLength"/>.
    /// </summary>
    static void WriteChunkBytes(DirectModChunk chunk, Stream output, IncrementalHash hash)
    {
        if (!chunk.Compressed)
        {
            if (chunk.Data.Length != chunk.UncompressedLength)
                throw new InvalidDataException("Uncompressed mod chunk byte length mismatch.");

            hash.AppendData(chunk.Data);
            output.Write(chunk.Data);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunk.UncompressedLength);
        try
        {
            using var compressed = new MemoryStream(chunk.Data, writable: false);
            using var deflate = new DeflateStream(compressed, CompressionMode.Decompress);

            int readTotal = 0;
            while (readTotal < chunk.UncompressedLength)
            {
                int n = deflate.Read(buffer, readTotal, chunk.UncompressedLength - readTotal);
                if (n == 0) throw new InvalidDataException("Deflate mod chunk ended before declared uncompressed length.");
                readTotal += n;
            }

            Span<byte> extra = stackalloc byte[1];
            if (deflate.Read(extra) != 0)
                throw new InvalidDataException("Deflate mod chunk expanded beyond declared uncompressed length.");

            hash.AppendData(buffer.AsSpan(0, readTotal));
            output.Write(buffer, 0, readTotal);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Copies every mod in <paramref name="sessionMods"/> from its verified library folder into a fresh
    /// <c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;/&lt;modName&gt;/</c> directory and prunes stale session directories.
    /// </summary>
    static string MaterializeSessionRoot(IReadOnlyList<DirectModEntry> sessionMods, CancellationToken cancellationToken)
    {
        string sessionsRoot = DataFolder.ServerModsSessions;
        Directory.CreateDirectory(sessionsRoot);
        EnsureNotReparsePoint(sessionsRoot);
        PruneOldSessions(sessionsRoot);

        string sessionId = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..8];
        string sessionDir = Path.Combine(sessionsRoot, sessionId);
        Directory.CreateDirectory(sessionDir);

        try
        {
            foreach (var entry in sessionMods)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string libraryDir = VersionDirectory(entry.Name, entry.VersionSha256);
                string targetModDir = Path.Combine(sessionDir, entry.Name);
                foreach (var file in entry.Files)
                {
                    string src = Path.Combine(libraryDir, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    string dst = Path.Combine(targetModDir, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.Copy(src, dst, overwrite: false);
                }
            }

            return sessionDir;
        }
        catch
        {
            if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, recursive: true);
            throw;
        }
    }

    /// <summary>
    /// Writes <c>&lt;data&gt;/mp-session/mods.cfg</c> with <paramref name="enabledMods"/> in load order using Kenshi's code page.
    /// </summary>
    public static string WriteSessionModsCfg(IReadOnlyList<string> enabledMods)
    {
        Directory.CreateDirectory(DataFolder.MpSessionDirectory);
        string modsCfg = Path.Combine(DataFolder.MpSessionDirectory, "mods.cfg");
        ModList.WriteModsCfg(modsCfg, enabledMods);
        return modsCfg;
    }

    #endregion

    #region Validation & Filesystem Helpers

    /// <summary>
    /// Validates every mod name, path, SHA-256 digest, version hash, and code-page compatibility in <paramref name="catalog"/>.
    /// </summary>
    public static void ValidateCatalog(DirectModCatalog catalog)
    {
        if (!catalog.Available)
            throw new InvalidOperationException("Direct mod sharing (shareMods) is disabled on this server.");

        foreach (string enabled in catalog.EnabledMods)
        {
            if (!DirectModWire.IsSafeModName(enabled) || !GameNameEncoding.CanEncode(enabled))
                throw new InvalidDataException($"Server mod name cannot be represented safely: {enabled}");
        }

        foreach (var mod in catalog.Mods)
        {
            if (!DirectModWire.IsSafeModName(mod.Name) || !GameNameEncoding.CanEncode(mod.Name))
                throw new InvalidDataException($"Invalid server mod name in catalog: {mod.Name}");

            var sorted = mod.Files.OrderBy(f => f.RelativePath, StringComparer.Ordinal).ToList();
            for (int i = 0; i < sorted.Count; i++)
            {
                if (!string.Equals(sorted[i].RelativePath, mod.Files[i].RelativePath, StringComparison.Ordinal))
                    throw new InvalidDataException($"Unsorted file inventory in server mod '{mod.Name}'.");
            }

            string computedVersion = DirectModWire.ComputeVersionSha256(mod.Files);
            if (!computedVersion.Equals(mod.VersionSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Version fingerprint mismatch in server mod '{mod.Name}'.");
        }
    }

    /// <summary>
    /// Ensures a local folder reused in-place does not carry an unexpected <c>meitou.json</c> or root C# assembly when the server catalog says
    /// <see cref="DirectModEntry.HasCode"/> is false (for example when a hybrid mod's code is server-only).
    /// </summary>
    static bool HasUnexpectedCodeFiles(string folder, DirectModEntry entry)
    {
        if (!entry.HasCode && File.Exists(Path.Combine(folder, ModList.CodeManifestFile)))
            return true;

        var declaredRoot = entry.Files
            .Where(f => !f.RelativePath.Contains('/'))
            .Select(f => f.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(folder))
        {
            string name = Path.GetFileName(file);
            string ext = Path.GetExtension(name);
            bool isCode = name.Equals(ModList.CodeManifestFile, StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".so", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".so.", StringComparison.OrdinalIgnoreCase);
            if (isCode && !declaredRoot.Contains(name)) return true;
        }

        return false;
    }

    /// <summary>
    /// Verifies that <paramref name="fullPath"/> is a regular non-reparse file matching <paramref name="expectedLength"/> and
    /// <paramref name="expectedSha256"/>.
    /// </summary>
    static bool VerifyFile(string fullPath, long expectedLength, string expectedSha256)
    {
        try
        {
            if (!File.Exists(fullPath) || IsReparsePoint(fullPath)) return false;

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
            if (stream.Length != expectedLength) return false;

            string actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            return actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Collects all relative forward-slash file paths under <paramref name="directory"/>, failing if any symbolic link or junction is encountered.
    /// </summary>
    static bool CollectRegularFiles(string directory, string root, HashSet<string> files)
    {
        if (IsReparsePoint(directory)) return false;

        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            FileAttributes attr = File.GetAttributes(entry);
            if ((attr & FileAttributes.ReparsePoint) != 0) return false;
            if ((attr & FileAttributes.Directory) != 0)
            {
                if (!CollectRegularFiles(entry, root, files)) return false;
            }
            else
            {
                files.Add(Path.GetRelativePath(root, entry).Replace('\\', '/'));
            }
        }

        return true;
    }

    /// <summary>
    /// Atomically publishes <paramref name="staging"/> to <paramref name="target"/> when no verified folder exists there yet.
    /// </summary>
    static void PublishDirectory(string staging, string target)
    {
        if (Directory.Exists(target))
        {
            string old = target + ".old-" + Guid.NewGuid().ToString("N");
            Directory.Move(target, old);
            try
            {
                Directory.Move(staging, target);
            }
            catch
            {
                if (Directory.Exists(old) && !Directory.Exists(target)) Directory.Move(old, target);
                throw;
            }

            if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
            return;
        }

        Directory.Move(staging, target);
    }

    /// <summary>
    /// Best-effort cleanup of older materialized session directories beyond <see cref="RetainedSessions"/>.
    /// </summary>
    static void PruneOldSessions(string sessionsRoot)
    {
        try
        {
            var dirs = new DirectoryInfo(sessionsRoot)
                .GetDirectories()
                .OrderByDescending(d => d.CreationTimeUtc)
                .Skip(RetainedSessions);

            foreach (var dir in dirs)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) == 0)
                    dir.Delete(recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An older session still open in another client instance is left alone.
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> carries the reparse-point attribute.
    /// </summary>
    static bool IsReparsePoint(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Throws when <paramref name="path"/> exists and is a symbolic link or junction.
    /// </summary>
    static void EnsureNotReparsePoint(string path)
    {
        if (Directory.Exists(path) && IsReparsePoint(path))
            throw new InvalidDataException($"Refusing to use linked server-mod directory: {path}");
    }

    #endregion
}
