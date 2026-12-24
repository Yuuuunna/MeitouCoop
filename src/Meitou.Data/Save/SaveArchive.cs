using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meitou.Data.Fcs;

namespace Meitou.Data.Save;

/// <summary>
/// Distinguishes upstream save archives from legacy MeitouCoop v1 and v2 checkpoints.
/// </summary>
public enum SaveArchiveKind
{
    /// <summary>
    /// Packed upstream save folder (<c>manifest.json</c> + Brotli <c>snapshot.br</c>).
    /// </summary>
    UpstreamSave,

    /// <summary>
    /// Legacy MeitouCoop v2 checkpoint (<c>manifest.json</c> + Brotli <c>snapshot.br</c> with <c>world/</c> prefix).
    /// </summary>
    LegacyCoopPacked,

    /// <summary>
    /// Legacy MeitouCoop v1 loose checkpoint (<c>world/</c> folder + <c>multiplayer.json</c> or <c>metadata.json</c>).
    /// </summary>
    LegacyCoopLoose,
}

/// <summary>
/// Lightweight save metadata stored inside an archive manifest so tools and the launcher can list archives without decompressing.
/// </summary>
public sealed record SaveArchiveSummary(
    string PlayerName,
    double GameTime,
    int Day,
    long Money,
    int SquadCount,
    int CharacterCount,
    int ClanCount,
    int PlayerMode);

/// <summary>
/// One file entry inside a packed save archive or legacy checkpoint manifest.
/// </summary>
public sealed record SaveArchiveFileEntry(string Name, long Bytes, string Sha256);

/// <summary>
/// Parsed <c>manifest.json</c> describing an upstream save archive or legacy MeitouCoop checkpoint.
/// </summary>
public sealed record SaveArchiveManifest(
    int Version,
    Guid Id,
    string SaveName,
    DateTimeOffset CreatedUtc,
    SaveArchiveKind Kind,
    IReadOnlyList<SaveArchiveFileEntry> Files,
    string? LayoutSha256,
    string? ArchiveSha256,
    SaveArchiveSummary? Summary);

/// <summary>
/// Compresses, verifies, and extracts upstream save folders using Brotli quality-6 streams (<c>snapshot.br</c> + <c>manifest.json</c>),
/// and reads/extracts legacy MeitouCoop v1 and v2 checkpoints.
/// </summary>
public static class SaveArchive
{
    /// <summary>
    /// Manifest file name inside an archive folder.
    /// </summary>
    public const string ManifestFileName = "manifest.json";

    /// <summary>
    /// Concatenated Brotli stream file name inside a packed archive folder.
    /// </summary>
    public const string PayloadFileName = "snapshot.br";

    /// <summary>
    /// Manifest format version for Brotli-packed save archives.
    /// </summary>
    public const int PackedVersion = 2;

    /// <summary>
    /// Legacy loose-directory checkpoint format version.
    /// </summary>
    public const int LegacyLooseVersion = 1;

    /// <summary>
    /// Brotli quality level (6 balances throughput and ratio on FCS save files and zone sidecars).
    /// </summary>
    public const int BrotliQuality = 6;

    const string LegacyWorldPrefix = "world/";
    const string LegacyMultiplayerFile = "multiplayer.json";
    const string LegacyMetadataFile = "metadata.json";
    const string UpstreamFormatTag = "meitou-save";

    /// <summary>
    /// Computes the deterministic layout hash (<c>"{Bytes} {Name}\n"</c> UTF-8 SHA-256) across ordered manifest entries.
    /// </summary>
    public static string ComputeLayoutHash(IReadOnlyList<SaveArchiveFileEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var builder = new StringBuilder(files.Count * 48);
        for (int i = 0; i < files.Count; i++)
        {
            if (i > 0) builder.Append('\n');
            builder.Append(files[i].Bytes.ToString(CultureInfo.InvariantCulture));
            builder.Append(' ');
            builder.Append(files[i].Name);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// Packs an upstream save folder into <paramref name="archiveDirectory"/> atomically and verifies all checksums on write.
    /// </summary>
    public static SaveArchiveManifest PackSaveDirectory(string saveDirectory, string archiveDirectory, string? saveName = null, DateTimeOffset? createdUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(saveDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveDirectory);

        string fullSave = Path.GetFullPath(saveDirectory);
        if (!Directory.Exists(fullSave))
            throw new DirectoryNotFoundException($"Save directory not found: {fullSave}");

        string quickSave = Path.Combine(fullSave, SaveFolder.QuickSaveName);
        if (!File.Exists(quickSave))
            throw new FileNotFoundException($"Save directory '{fullSave}' does not contain {SaveFolder.QuickSaveName}.", quickSave);

        string resolvedName = string.IsNullOrWhiteSpace(saveName)
            ? new DirectoryInfo(fullSave).Name
            : saveName.Trim();
        DateTimeOffset timestamp = (createdUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        SaveArchiveSummary? summary = TryReadSaveSummary(fullSave);

        var sourceFiles = EnumerateRelativeFiles(fullSave);
        if (sourceFiles.Count == 0)
            throw new InvalidDataException($"Save directory '{fullSave}' contains no files.");

        string fullArchive = Path.GetFullPath(archiveDirectory);
        string parent = Path.GetDirectoryName(fullArchive)
            ?? throw new ArgumentException("Archive directory must have a parent folder.", nameof(archiveDirectory));
        Directory.CreateDirectory(parent);

        string staging = Path.Combine(parent, $".pack-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        try
        {
            string payloadPath = Path.Combine(staging, PayloadFileName);
            var entries = WritePayload(fullSave, sourceFiles, payloadPath);
            string layoutHash = ComputeLayoutHash(entries);
            string archiveHash = ComputeFileSha256(payloadPath);

            var manifest = new SaveArchiveManifest(
                PackedVersion,
                Guid.NewGuid(),
                resolvedName,
                timestamp,
                SaveArchiveKind.UpstreamSave,
                entries,
                layoutHash,
                archiveHash,
                summary);

            WriteManifest(Path.Combine(staging, ManifestFileName), manifest);

            // Verify checksums on write before publishing the archive directory.
            VerifyArchive(staging);

            CommitDirectoryAtomically(staging, fullArchive);
            return manifest;
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }
    }

    /// <summary>
    /// Reads <c>manifest.json</c> (or synthesizes a legacy loose manifest if given a raw legacy Coop checkpoint directory).
    /// </summary>
    public static SaveArchiveManifest ReadManifest(string archiveOrCheckpointDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveOrCheckpointDirectory);
        string root = ResolveCheckpointOrArchiveRoot(archiveOrCheckpointDirectory);
        string manifestPath = Path.Combine(root, ManifestFileName);

        if (File.Exists(manifestPath))
            return ParseManifestFile(manifestPath);

        // Support raw legacy Coop directories containing world/quick.save + multiplayer.json/metadata.json without manifest.json.
        string worldDir = Path.Combine(root, "world");
        if (Directory.Exists(worldDir) && File.Exists(Path.Combine(worldDir, SaveFolder.QuickSaveName)))
            return BuildLooseLegacyManifest(root);

        throw new FileNotFoundException($"Archive manifest not found: {manifestPath}", manifestPath);
    }

    /// <summary>
    /// Verifies the archive or legacy checkpoint at <paramref name="archiveDirectory"/> (layout hash, archive hash, and every file's SHA-256).
    /// </summary>
    public static SaveArchiveManifest VerifyArchive(string archiveDirectory)
    {
        string root = ResolveCheckpointOrArchiveRoot(archiveDirectory);
        var manifest = ReadManifest(root);
        ValidateEntries(manifest);

        if (manifest.Kind == SaveArchiveKind.LegacyCoopLoose || manifest.Version == LegacyLooseVersion)
        {
            VerifyLooseFiles(root, manifest.Files);
            return manifest;
        }

        string payloadPath = Path.Combine(root, PayloadFileName);
        if (!File.Exists(payloadPath))
            throw new FileNotFoundException($"Archive payload not found: {payloadPath}", payloadPath);

        if (!string.IsNullOrEmpty(manifest.ArchiveSha256))
        {
            string actualArchiveHash = ComputeFileSha256(payloadPath);
            if (!string.Equals(actualArchiveHash, manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Archive payload checksum mismatch for '{payloadPath}': expected {manifest.ArchiveSha256}, actual {actualArchiveHash}.");
            }
        }

        VerifyBrotliEntries(payloadPath, manifest.Files);
        return manifest;
    }

    /// <summary>
    /// Verifies and extracts an upstream save archive (or legacy Coop checkpoint's <c>world/</c> payload) atomically into <paramref name="targetSaveDirectory"/>.
    /// </summary>
    public static SaveArchiveManifest ExtractToSaveDirectory(string archiveDirectory, string targetSaveDirectory)
    {
        var (manifest, _) = ExtractCore(archiveDirectory, targetSaveDirectory, stripLegacyWorldPrefix: true);
        return manifest;
    }

    /// <summary>
    /// Extracts a legacy MeitouCoop checkpoint (v2 packed <c>snapshot.br</c>, v1 loose <c>world/</c>, <c>current.json</c> store root, or raw extracted world)
    /// into <paramref name="workingWorldDirectory"/> and returns the accompanying Coop registry JSON bytes (<c>multiplayer.json</c> or <c>metadata.json</c>).
    /// </summary>
    public static (SaveArchiveManifest? Manifest, byte[] MetadataJson) ExtractLegacyCoopCheckpoint(string checkpointPath, string workingWorldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingWorldDirectory);

        string root = ResolveCheckpointOrArchiveRoot(checkpointPath);

        // Case 1: Packed v2 or loose v1 checkpoint with manifest.json, or loose directory with world/ subfolder.
        if (File.Exists(Path.Combine(root, ManifestFileName)) || Directory.Exists(Path.Combine(root, "world")))
        {
            var (manifest, metadata) = ExtractCore(root, workingWorldDirectory, stripLegacyWorldPrefix: true);
            if (metadata is null)
                metadata = TryReadLooseCoopMetadata(root);
            if (metadata is null)
            {
                throw new InvalidDataException(
                    $"Checkpoint '{root}' does not contain '{LegacyMultiplayerFile}' or '{LegacyMetadataFile}'.");
            }

            return (manifest, metadata);
        }

        // Case 2: Raw extracted Coop world directory containing quick.save + metadata.json / multiplayer.json directly.
        string rawQuickSave = Path.Combine(root, SaveFolder.QuickSaveName);
        if (File.Exists(rawQuickSave))
        {
            byte[]? metadata = TryReadLooseCoopMetadata(root);
            if (metadata is null)
            {
                throw new InvalidDataException(
                    $"Coop world directory '{root}' is missing '{LegacyMetadataFile}' / '{LegacyMultiplayerFile}'.");
            }

            CopyRawWorldDirectory(root, workingWorldDirectory);
            return (null, metadata);
        }

        throw new InvalidDataException(
            $"'{checkpointPath}' is neither a packed save archive (manifest.json + snapshot.br), a loose Coop checkpoint (world/), nor a save folder (quick.save).");
    }

    /// <summary>
    /// Resolves a checkpoint store root containing <c>current.json</c> to its active <c>checkpoints/&lt;guid&gt;</c> directory; otherwise returns the full path.
    /// </summary>
    public static string ResolveCheckpointOrArchiveRoot(string path)
    {
        string full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"Directory not found: {full}");

        string pointerPath = Path.Combine(full, "current.json");
        if (!File.Exists(pointerPath) || File.Exists(Path.Combine(full, ManifestFileName)))
            return full;

        using var doc = JsonDocument.Parse(File.ReadAllBytes(pointerPath));
        var root = doc.RootElement;
        if (!TryGetPropertyCaseInsensitive(root, "Id", out var idProp) || idProp.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idProp.GetString(), out Guid id) || id == Guid.Empty)
        {
            throw new InvalidDataException($"Invalid checkpoint pointer in '{pointerPath}'.");
        }

        string snapshotDir = Path.Combine(full, "checkpoints", id.ToString("N"));
        if (!Directory.Exists(snapshotDir))
            snapshotDir = Path.Combine(full, "checkpoints", id.ToString("D"));
        if (!Directory.Exists(snapshotDir))
            throw new DirectoryNotFoundException($"Active checkpoint '{id:N}' referenced by '{pointerPath}' was not found.");

        return snapshotDir;
    }

    static (SaveArchiveManifest Manifest, byte[]? LegacyMetadata) ExtractCore(
        string archiveDirectory,
        string targetSaveDirectory,
        bool stripLegacyWorldPrefix)
    {
        string root = ResolveCheckpointOrArchiveRoot(archiveDirectory);
        var manifest = ReadManifest(root);
        ValidateEntries(manifest);

        string fullTarget = Path.GetFullPath(targetSaveDirectory);
        string parent = Path.GetDirectoryName(fullTarget)
            ?? throw new ArgumentException("Target directory must have a parent folder.", nameof(targetSaveDirectory));
        Directory.CreateDirectory(parent);

        string staging = Path.Combine(parent, $".extract-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        try
        {
            byte[]? legacyMetadata;
            if (manifest.Kind == SaveArchiveKind.LegacyCoopLoose || manifest.Version == LegacyLooseVersion)
            {
                legacyMetadata = ExtractLooseEntries(root, manifest.Files, staging, manifest.Kind != SaveArchiveKind.UpstreamSave && stripLegacyWorldPrefix);
            }
            else
            {
                string payloadPath = Path.Combine(root, PayloadFileName);
                if (!File.Exists(payloadPath))
                    throw new FileNotFoundException($"Archive payload not found: {payloadPath}", payloadPath);

                if (!string.IsNullOrEmpty(manifest.ArchiveSha256))
                {
                    string actualArchiveHash = ComputeFileSha256(payloadPath);
                    if (!string.Equals(actualArchiveHash, manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"Archive payload checksum mismatch for '{payloadPath}': expected {manifest.ArchiveSha256}, actual {actualArchiveHash}.");
                    }
                }

                legacyMetadata = ExtractBrotliEntries(payloadPath, manifest.Files, staging, manifest.Kind != SaveArchiveKind.UpstreamSave && stripLegacyWorldPrefix);
            }

            CommitDirectoryAtomically(staging, fullTarget);
            return (manifest, legacyMetadata);
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }
    }

    static List<SaveArchiveFileEntry> WritePayload(string saveRoot, IReadOnlyList<string> relativeFiles, string payloadPath)
    {
        var entries = new List<SaveArchiveFileEntry>(relativeFiles.Count);
        byte[] buffer = new byte[64 * 1024];

        using var fileStream = new FileStream(payloadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
        using var brotli = new BrotliStream(fileStream, new BrotliCompressionOptions { Quality = BrotliQuality });

        foreach (string rel in relativeFiles)
        {
            string diskPath = Path.Combine(saveRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            using var input = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            long total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                brotli.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
                total += read;
            }

            entries.Add(new SaveArchiveFileEntry(rel, total, Convert.ToHexString(hash.GetHashAndReset())));
        }

        brotli.Flush();
        return entries;
    }

    static void VerifyBrotliEntries(string payloadPath, IReadOnlyList<SaveArchiveFileEntry> entries)
    {
        byte[] buffer = new byte[64 * 1024];
        using var fileStream = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        using var brotli = new BrotliStream(fileStream, CompressionMode.Decompress);

        foreach (var entry in entries)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = entry.Bytes;
            while (remaining > 0)
            {
                int chunk = (int)Math.Min(buffer.Length, remaining);
                int read = brotli.Read(buffer, 0, chunk);
                if (read <= 0)
                    throw new InvalidDataException($"Unexpected end of Brotli stream while verifying '{entry.Name}'.");
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }

            string actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Entry checksum mismatch for '{entry.Name}': expected {entry.Sha256}, actual {actual}.");
        }

        if (brotli.Read(buffer, 0, 1) != 0)
            throw new InvalidDataException("Archive Brotli stream contains unexpected trailing bytes.");
    }

    static byte[]? ExtractBrotliEntries(
        string payloadPath,
        IReadOnlyList<SaveArchiveFileEntry> entries,
        string stagingDirectory,
        bool stripLegacyWorldPrefix)
    {
        byte[] buffer = new byte[64 * 1024];
        byte[]? legacyMetadata = null;

        using var fileStream = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        using var brotli = new BrotliStream(fileStream, CompressionMode.Decompress);

        foreach (var entry in entries)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            string? targetRel = MapExtractedRelativePath(entry.Name, stripLegacyWorldPrefix, out bool isLegacyMetadata);

            if (isLegacyMetadata)
            {
                using var ms = new MemoryStream(checked((int)entry.Bytes));
                CopyExactAndHash(brotli, ms, entry.Bytes, buffer, hash, entry.Name);
                VerifyEntryHash(entry, hash);
                legacyMetadata = ms.ToArray();
                continue;
            }

            if (targetRel is null)
            {
                DrainExactAndHash(brotli, entry.Bytes, buffer, hash, entry.Name);
                VerifyEntryHash(entry, hash);
                continue;
            }

            string outPath = ResolveSafeChildPath(stagingDirectory, targetRel);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            using (var output = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                CopyExactAndHash(brotli, output, entry.Bytes, buffer, hash, entry.Name);
            }

            VerifyEntryHash(entry, hash);
        }

        if (brotli.Read(buffer, 0, 1) != 0)
            throw new InvalidDataException("Archive Brotli stream contains unexpected trailing bytes.");

        return legacyMetadata;
    }

    static void VerifyLooseFiles(string root, IReadOnlyList<SaveArchiveFileEntry> entries)
    {
        foreach (var entry in entries)
        {
            string sourcePath = ResolveSafeChildPath(root, entry.Name);
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"Loose checkpoint file missing: {entry.Name}", sourcePath);

            var info = new FileInfo(sourcePath);
            if (info.Length != entry.Bytes)
                throw new InvalidDataException($"Loose checkpoint size mismatch for '{entry.Name}': expected {entry.Bytes}, actual {info.Length}.");

            string actual = ComputeFileSha256(sourcePath);
            if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Loose checkpoint checksum mismatch for '{entry.Name}': expected {entry.Sha256}, actual {actual}.");
        }
    }

    static byte[]? ExtractLooseEntries(
        string root,
        IReadOnlyList<SaveArchiveFileEntry> entries,
        string stagingDirectory,
        bool stripLegacyWorldPrefix)
    {
        byte[]? legacyMetadata = null;
        foreach (var entry in entries)
        {
            string sourcePath = ResolveSafeChildPath(root, entry.Name);
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"Loose checkpoint file missing: {entry.Name}", sourcePath);

            byte[] bytes;
            string actual;
            string? targetRel = MapExtractedRelativePath(entry.Name, stripLegacyWorldPrefix, out bool isLegacyMetadata);
            if (isLegacyMetadata)
            {
                bytes = File.ReadAllBytes(sourcePath);
                if (bytes.LongLength != entry.Bytes)
                    throw new InvalidDataException($"Size mismatch for '{entry.Name}': expected {entry.Bytes}, actual {bytes.LongLength}.");
                actual = Convert.ToHexString(SHA256.HashData(bytes));
                if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Checksum mismatch for '{entry.Name}': expected {entry.Sha256}, actual {actual}.");
                legacyMetadata = bytes;
                continue;
            }

            actual = ComputeFileSha256(sourcePath, out long length);
            if (length != entry.Bytes)
                throw new InvalidDataException($"Size mismatch for '{entry.Name}': expected {entry.Bytes}, actual {length}.");
            if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Checksum mismatch for '{entry.Name}': expected {entry.Sha256}, actual {actual}.");

            if (targetRel is null) continue;

            string outPath = ResolveSafeChildPath(stagingDirectory, targetRel);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.Copy(sourcePath, outPath, overwrite: false);
        }

        return legacyMetadata;
    }

    static void CopyExactAndHash(Stream source, Stream destination, long bytes, byte[] buffer, IncrementalHash hash, string entryName)
    {
        long remaining = bytes;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, chunk);
            if (read <= 0)
                throw new InvalidDataException($"Unexpected end of Brotli stream while extracting '{entryName}'.");
            destination.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }

    static void DrainExactAndHash(Stream source, long bytes, byte[] buffer, IncrementalHash hash, string entryName)
    {
        long remaining = bytes;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, chunk);
            if (read <= 0)
                throw new InvalidDataException($"Unexpected end of Brotli stream while reading '{entryName}'.");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }

    static void VerifyEntryHash(SaveArchiveFileEntry entry, IncrementalHash hash)
    {
        string actual = Convert.ToHexString(hash.GetHashAndReset());
        if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Checksum mismatch for '{entry.Name}': expected {entry.Sha256}, actual {actual}.");
    }

    static string? MapExtractedRelativePath(string entryName, bool stripLegacyWorldPrefix, out bool isLegacyMetadata)
    {
        if (stripLegacyWorldPrefix)
        {
            if (string.Equals(entryName, LegacyMultiplayerFile, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entryName, LegacyMetadataFile, StringComparison.OrdinalIgnoreCase))
            {
                isLegacyMetadata = true;
                return null;
            }

            isLegacyMetadata = false;
            return entryName.StartsWith(LegacyWorldPrefix, StringComparison.Ordinal)
                ? entryName[LegacyWorldPrefix.Length..]
                : null;
        }

        isLegacyMetadata = false;
        return entryName;
    }

    static void ValidateEntries(SaveArchiveManifest manifest)
    {
        if (manifest.Version is not (LegacyLooseVersion or PackedVersion))
            throw new InvalidDataException($"Unsupported save archive manifest version: {manifest.Version}.");

        if (manifest.Files.Count == 0)
            throw new InvalidDataException("Save archive manifest contains no file entries.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            ValidateRelativePath(file.Name);
            if (file.Bytes < 0)
                throw new InvalidDataException($"Negative byte length in manifest entry '{file.Name}'.");
            if (file.Sha256.Length != 64)
                throw new InvalidDataException($"Invalid SHA-256 digest in manifest entry '{file.Name}'.");
            if (!seen.Add(file.Name))
                throw new InvalidDataException($"Duplicate manifest entry path '{file.Name}'.");
        }

        if (!string.IsNullOrEmpty(manifest.LayoutSha256))
        {
            string expectedLayout = ComputeLayoutHash(manifest.Files);
            if (!string.Equals(expectedLayout, manifest.LayoutSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Manifest layout checksum mismatch: expected {manifest.LayoutSha256}, actual {expectedLayout}.");
            }
        }
        else if (manifest.Version == PackedVersion)
        {
            throw new InvalidDataException("Packed v2 archive manifest is missing LayoutSha256.");
        }

        if (manifest.Version == PackedVersion && string.IsNullOrEmpty(manifest.ArchiveSha256))
            throw new InvalidDataException("Packed v2 archive manifest is missing ArchiveSha256.");
    }

    static void ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\\') || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Invalid archive entry path '{relativePath}'.");

        foreach (string segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                throw new InvalidDataException($"Unsafe archive entry path '{relativePath}'.");
        }
    }

    static string ResolveSafeChildPath(string rootDirectory, string relativePath)
    {
        ValidateRelativePath(relativePath);
        string rootFull = Path.GetFullPath(rootDirectory);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        string candidate = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(rootFull, StringComparison.Ordinal))
            throw new InvalidDataException($"Archive path '{relativePath}' escapes target root.");

        return candidate;
    }

    static List<string> EnumerateRelativeFiles(string rootDirectory)
    {
        var list = new List<string>();
        foreach (string file in Directory.EnumerateFiles(rootDirectory, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(rootDirectory, file).Replace('\\', '/');
            if (rel.StartsWith('.') || rel.Contains("/.")) continue;
            list.Add(rel);
        }

        list.Sort(StringComparer.Ordinal);
        return list;
    }

    static SaveArchiveSummary? TryReadSaveSummary(string saveDirectory)
    {
        try
        {
            string mainPath = Path.Combine(saveDirectory, SaveFolder.QuickSaveName);
            var game = new SaveGame(SaveFile.ReadFile(mainPath));
            var camera = game.Camera;

            string playerName = camera.PlayerFactionName;
            int day = Math.Max(1, camera.Day);
            double computedSeconds = ((day - 1) * 86400.0) + (camera.Hour * 3600.0) + (camera.Minute * 60.0);
            double gameTime = camera.Record.Floats.TryGetValue("totalTime", out float totalTime) && totalTime > 0
                ? totalTime
                : computedSeconds;
            int squadCount = camera.Squads;
            int charCount = camera.Members;
            long money = camera.PlayerMoney;
            if (camera.Record.Strings.TryGetValue("meitou player money", out string? rawMoney)
                && long.TryParse(rawMoney, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedMoney))
            {
                money = parsedMoney;
            }

            int clanCount = 0;
            int playerMode = 0;
            string factionsPath = Path.Combine(saveDirectory, SaveFolder.ClansName.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(factionsPath) && SaveClans.ReadJson(File.ReadAllBytes(factionsPath)) is { } clans)
            {
                clanCount = clans.Clans.Count;
                playerMode = clans.Mode;
            }

            return new SaveArchiveSummary(playerName, gameTime, day, money, squadCount, charCount, clanCount, playerMode);
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    static void WriteManifest(string path, SaveArchiveManifest manifest)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

        writer.WriteStartObject();
        writer.WriteNumber("version", manifest.Version);
        writer.WriteString("format", UpstreamFormatTag);
        writer.WriteString("id", manifest.Id.ToString("D"));
        writer.WriteString("saveName", manifest.SaveName);
        writer.WriteString("createdUtc", manifest.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if (manifest.LayoutSha256 is not null) writer.WriteString("layoutSha256", manifest.LayoutSha256);
        if (manifest.ArchiveSha256 is not null) writer.WriteString("archiveSha256", manifest.ArchiveSha256);

        if (manifest.Summary is { } s)
        {
            writer.WritePropertyName("summary");
            writer.WriteStartObject();
            writer.WriteString("playerName", s.PlayerName);
            writer.WriteNumber("gameTime", s.GameTime);
            writer.WriteNumber("day", s.Day);
            writer.WriteNumber("money", s.Money);
            writer.WriteNumber("squadCount", s.SquadCount);
            writer.WriteNumber("characterCount", s.CharacterCount);
            writer.WriteNumber("clanCount", s.ClanCount);
            writer.WriteNumber("playerMode", s.PlayerMode);
            writer.WriteEndObject();
        }

        writer.WritePropertyName("files");
        writer.WriteStartArray();
        foreach (var file in manifest.Files)
        {
            writer.WriteStartObject();
            writer.WriteString("name", file.Name);
            writer.WriteNumber("bytes", file.Bytes);
            writer.WriteString("sha256", file.Sha256);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    // The list and retention policy need the same header as restore, without retaining file paths or hashes.
    internal static (string SaveName, DateTimeOffset CreatedUtc, SaveArchiveSummary? Summary) ReadHeader(string manifestPath)
    {
        using var stream = File.OpenRead(manifestPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (!TryGetPropertyCaseInsensitive(root, "files", out var files) || files.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Missing file list in '{manifestPath}'.");

        // Keep malformed entries out of retention without decoding their strings.
        foreach (var entry in files.EnumerateArray())
        {
            if (!TryGetPropertyCaseInsensitive(entry, "name", out var name) || name.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Missing file name in '{manifestPath}'.");
            if (!TryGetPropertyCaseInsensitive(entry, "sha256", out var sha) || sha.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Missing file hash in '{manifestPath}'.");
        }
        return ReadHeader(root, manifestPath);
    }

    static (string SaveName, DateTimeOffset CreatedUtc, SaveArchiveSummary? Summary) ReadHeader(JsonElement root, string manifestPath)
    {
        string saveName = ReadString(root, "saveName") ?? Path.GetFileName(Path.GetDirectoryName(manifestPath)!);

        DateTimeOffset createdUtc = ReadString(root, "createdUtc") is { } rawTime
            && DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTime)
            ? parsedTime.ToUniversalTime()
            : new DateTimeOffset(File.GetLastWriteTimeUtc(manifestPath), TimeSpan.Zero);

        SaveArchiveSummary? summary = null;
        if (TryGetPropertyCaseInsensitive(root, "summary", out var sumElem) && sumElem.ValueKind == JsonValueKind.Object)
        {
            summary = new SaveArchiveSummary(
                ReadString(sumElem, "playerName") ?? "",
                ReadDouble(sumElem, "gameTime", 0),
                ReadInt(sumElem, "day", 1),
                ReadLong(sumElem, "money", 0),
                ReadInt(sumElem, "squadCount", 0),
                ReadInt(sumElem, "characterCount", 0),
                ReadInt(sumElem, "clanCount", 0),
                ReadInt(sumElem, "playerMode", 0));
        }

        return (saveName, createdUtc, summary);
    }

    static SaveArchiveManifest ParseManifestFile(string manifestPath)
    {
        using var stream = File.OpenRead(manifestPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        int version = ReadInt(root, "version", PackedVersion);
        Guid id = ReadString(root, "id") is { } rawId && Guid.TryParse(rawId, out Guid parsedId)
            ? parsedId
            : Guid.Empty;
        string? format = ReadString(root, "format");
        var (saveName, createdUtc, summary) = ReadHeader(root, manifestPath);
        string? layoutSha = ReadString(root, "layoutSha256");
        string? archiveSha = ReadString(root, "archiveSha256");

        var files = new List<SaveArchiveFileEntry>();
        if (TryGetPropertyCaseInsensitive(root, "files", out var filesElem) && filesElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filesElem.EnumerateArray())
            {
                string name = ReadString(item, "name")
                    ?? throw new InvalidDataException($"Manifest entry in '{manifestPath}' is missing 'name'.");
                long length = ReadLong(item, "bytes", -1);
                string sha = ReadString(item, "sha256")
                    ?? throw new InvalidDataException($"Manifest entry '{name}' in '{manifestPath}' is missing 'sha256'.");
                files.Add(new SaveArchiveFileEntry(name, length, sha));
            }
        }

        bool isLegacyPaths = !string.Equals(format, UpstreamFormatTag, StringComparison.OrdinalIgnoreCase)
            && files.Any(f => f.Name.StartsWith(LegacyWorldPrefix, StringComparison.Ordinal)
                || string.Equals(f.Name, LegacyMultiplayerFile, StringComparison.OrdinalIgnoreCase)
                || string.Equals(f.Name, LegacyMetadataFile, StringComparison.OrdinalIgnoreCase));

        SaveArchiveKind kind = version == LegacyLooseVersion
            ? SaveArchiveKind.LegacyCoopLoose
            : isLegacyPaths
                ? SaveArchiveKind.LegacyCoopPacked
                : SaveArchiveKind.UpstreamSave;

        return new SaveArchiveManifest(version, id, saveName, createdUtc, kind, files, layoutSha, archiveSha, summary);
    }

    static SaveArchiveManifest BuildLooseLegacyManifest(string root)
    {
        var entries = new List<SaveArchiveFileEntry>();
        string worldDir = Path.Combine(root, "world");
        foreach (string rel in EnumerateRelativeFiles(worldDir))
        {
            string disk = Path.Combine(worldDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string sha = ComputeFileSha256(disk, out long len);
            entries.Add(new SaveArchiveFileEntry(LegacyWorldPrefix + rel, len, sha));
        }

        foreach (string metaName in new[] { LegacyMultiplayerFile, LegacyMetadataFile })
        {
            string metaPath = Path.Combine(root, metaName);
            if (!File.Exists(metaPath)) continue;
            string sha = ComputeFileSha256(metaPath, out long len);
            entries.Add(new SaveArchiveFileEntry(metaName, len, sha));
            break;
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        string layout = ComputeLayoutHash(entries);
        var created = new DateTimeOffset(Directory.GetLastWriteTimeUtc(root), TimeSpan.Zero);
        return new SaveArchiveManifest(
            LegacyLooseVersion,
            Guid.Empty,
            new DirectoryInfo(root).Name,
            created,
            SaveArchiveKind.LegacyCoopLoose,
            entries,
            layout,
            null,
            null);
    }

    static byte[]? TryReadLooseCoopMetadata(string root)
    {
        string mp = Path.Combine(root, LegacyMultiplayerFile);
        if (File.Exists(mp)) return File.ReadAllBytes(mp);

        string meta = Path.Combine(root, LegacyMetadataFile);
        if (File.Exists(meta)) return File.ReadAllBytes(meta);

        return null;
    }

    static void CopyRawWorldDirectory(string sourceRoot, string targetWorldDir)
    {
        string fullTarget = Path.GetFullPath(targetWorldDir);
        string parent = Path.GetDirectoryName(fullTarget)
            ?? throw new ArgumentException("Target directory must have a parent folder.", nameof(targetWorldDir));
        Directory.CreateDirectory(parent);

        string staging = Path.Combine(parent, $".rawcopy-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string rel in EnumerateRelativeFiles(sourceRoot))
            {
                if (string.Equals(rel, LegacyMultiplayerFile, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rel, LegacyMetadataFile, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string src = Path.Combine(sourceRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                string dst = ResolveSafeChildPath(staging, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: false);
            }

            CommitDirectoryAtomically(staging, fullTarget);
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }
    }

    internal static void CommitDirectoryAtomically(string stagingDirectory, string destinationDirectory)
    {
        if (!Directory.Exists(destinationDirectory))
        {
            Directory.Move(stagingDirectory, destinationDirectory);
            return;
        }

        string parent = Path.GetDirectoryName(destinationDirectory)!;
        string backup = Path.Combine(parent, $".backup-{Guid.NewGuid():N}.tmp");
        Directory.Move(destinationDirectory, backup);
        try
        {
            Directory.Move(stagingDirectory, destinationDirectory);
        }
        catch
        {
            if (!Directory.Exists(destinationDirectory) && Directory.Exists(backup))
                Directory.Move(backup, destinationDirectory);
            throw;
        }

        TryDeleteDirectory(backup);
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cleanup of temporary staging folders is best-effort after commit or rollback.
        }
    }

    static string ComputeFileSha256(string path) => ComputeFileSha256(path, out _);

    static string ComputeFileSha256(string path, out long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        length = stream.Length;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    static string? ReadString(JsonElement obj, string name) =>
        TryGetPropertyCaseInsensitive(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static int ReadInt(JsonElement obj, string name, int fallback) =>
        TryGetPropertyCaseInsensitive(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : fallback;

    static long ReadLong(JsonElement obj, string name, long fallback) =>
        TryGetPropertyCaseInsensitive(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : fallback;

    static double ReadDouble(JsonElement obj, string name, double fallback) =>
        TryGetPropertyCaseInsensitive(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) ? n : fallback;
}
