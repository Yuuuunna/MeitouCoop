using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Meitou.Content;

namespace Meitou.ModSync;

/// <summary>
/// Indexes and serves a dedicated or listen server's enabled non-server-only mod folders for direct server-to-client synchronization
/// (<c>--share-mods</c> / <c>shareMods</c>). Refuses symbolic links, junctions, path traversal, and server-only C# assemblies, and serves bounded
/// deflate-compressed slices directly from the verified mod directories.
/// </summary>
public sealed class ServerModPackage
{
    #region State

    /// <summary>
    /// File extensions treated as server-side executable or debug code artifacts when stripping a hybrid server-only code mod's root directory.
    /// </summary>
    static readonly string[] CodeExtensions = [".dll", ".so", ".dylib", ".pdb"];

    /// <summary>
    /// Indexed physical file on the server disk backing a <see cref="DirectModFileEntry"/>.
    /// </summary>
    readonly record struct IndexedFile(string FullPath, DirectModFileEntry Entry);

    /// <summary>
    /// Indexed mod folder backing a <see cref="DirectModEntry"/>.
    /// </summary>
    sealed record IndexedMod(DirectModEntry Entry, Dictionary<string, IndexedFile> Files);

    /// <summary>
    /// Indexed mods keyed by exact mod stem name.
    /// </summary>
    readonly Dictionary<string, IndexedMod> _mods;

    /// <summary>
    /// Pre-encoded catalog message ready to send without per-client allocations.
    /// </summary>
    readonly byte[] _catalogMessage;

    /// <summary>
    /// The public catalog represented by this package.
    /// </summary>
    public DirectModCatalog Catalog { get; }

    #endregion

    #region Construction

    /// <summary>
    /// Wraps an indexed catalog and its backing file map.
    /// </summary>
    ServerModPackage(DirectModCatalog catalog, Dictionary<string, IndexedMod> mods)
    {
        Catalog = catalog;
        _mods = mods;
        _catalogMessage = DirectModWire.WriteCatalog(catalog);
    }

    /// <summary>
    /// Builds a disabled <see cref="ServerModPackage"/> when <c>--no-share-mods</c> (<c>shareMods: false</c>) is configured, still advertising the
    /// manifest hash and client-required load order while refusing file transfers.
    /// </summary>
    public static ServerModPackage Disabled(string manifestHash, IReadOnlyList<string> clientEnabledMods) =>
        new(new DirectModCatalog(false, manifestHash, [.. clientEnabledMods], []), new(StringComparer.Ordinal));

    /// <summary>
    /// Indexes every client-required mod in <paramref name="clientEnabledMods"/> from <paramref name="install"/>, skipping code files on hybrid
    /// mods in <paramref name="stripServerOnlyCodeMods"/> whose data records remain client-visible while their C# assemblies are server-only.
    /// </summary>
    public static ServerModPackage Build(
        GameInstall install,
        string manifestHash,
        IReadOnlyList<string> clientEnabledMods,
        IReadOnlySet<string>? stripServerOnlyCodeMods = null)
    {
        var discovered = ModList.Discover(install).ToDictionary(m => m.Name, StringComparer.Ordinal);
        var entries = new List<DirectModEntry>(clientEnabledMods.Count);
        var indexedMods = new Dictionary<string, IndexedMod>(StringComparer.Ordinal);

        foreach (string modName in clientEnabledMods)
        {
            if (!DirectModWire.IsSafeModName(modName) || !discovered.TryGetValue(modName, out var mod))
                continue;

            bool stripCode = stripServerOnlyCodeMods is not null && stripServerOnlyCodeMods.Contains(modName);
            var indexed = IndexMod(mod, stripCode);
            entries.Add(indexed.Entry);
            indexedMods[modName] = indexed;
        }

        var catalog = new DirectModCatalog(true, manifestHash, [.. clientEnabledMods], entries);
        return new ServerModPackage(catalog, indexedMods);
    }

    #endregion

    #region Indexing

    /// <summary>
    /// Walks <paramref name="mod"/>'s folder without following symbolic links or reparse points, hashes every regular file, and builds its
    /// deterministic <see cref="DirectModEntry"/>.
    /// </summary>
    static IndexedMod IndexMod(ModInfo mod, bool stripCode)
    {
        string root = Path.GetFullPath(mod.Folder);
        EnsureNotReparsePoint(root);

        var rawFiles = new List<(string Relative, string Full)>();
        CollectSafeFiles(root, root, stripCode, rawFiles);
        rawFiles.Sort((a, b) => StringComparer.Ordinal.Compare(a.Relative, b.Relative));

        var computed = new IndexedFile[rawFiles.Count];
        Parallel.For(0, rawFiles.Count, i =>
        {
            (string relative, string full) = rawFiles[i];
            var info = new FileInfo(full);
            if (info.Length < 0 || info.Length > DirectModWire.MaxSingleFileBytes)
                throw new InvalidDataException($"Shared mod file exceeds maximum size: {mod.Name}/{relative}");

            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
            string sha = Convert.ToHexStringLower(SHA256.HashData(stream));
            computed[i] = new IndexedFile(full, new DirectModFileEntry(relative, info.Length, sha));
        });

        var fileEntries = new List<DirectModFileEntry>(computed.Length);
        var fileMap = new Dictionary<string, IndexedFile>(computed.Length, StringComparer.Ordinal);
        foreach (var item in computed)
        {
            fileEntries.Add(item.Entry);
            fileMap[item.Entry.RelativePath] = item;
        }

        bool hasCode = !stripCode && mod.HasCode;
        ulong workshopId = WorkshopItem.IdOf(mod) ?? 0;
        string versionSha = DirectModWire.ComputeVersionSha256(fileEntries);
        var entry = new DirectModEntry(mod.Name, workshopId, hasCode, versionSha, fileEntries);
        return new IndexedMod(entry, fileMap);
    }

    /// <summary>
    /// Recursively collects regular non-reparse files under <paramref name="directory"/>, skipping root code artifacts when
    /// <paramref name="stripCode"/> is true or transient OS metadata files.
    /// </summary>
    static void CollectSafeFiles(string directory, string root, bool stripCode, List<(string Relative, string Full)> results)
    {
        EnsureNotReparsePoint(directory);
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Refusing to share mod folder containing a symbolic link or junction: {entry}");

            if ((attributes & FileAttributes.Directory) != 0)
            {
                string dirName = Path.GetFileName(entry);
                if (dirName.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                CollectSafeFiles(entry, root, stripCode, results);
                continue;
            }

            string relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
            if (!DirectModWire.IsSafeRelativePath(relative))
                throw new InvalidDataException($"Refusing to share non-portable mod file path: {relative}");

            if (stripCode && IsRootCodeArtifact(relative)) continue;
            results.Add((relative, entry));
        }
    }

    /// <summary>
    /// Whether <paramref name="relativePath"/> is a root-level code manifest or program binary belonging to a server-only code mod.
    /// </summary>
    static bool IsRootCodeArtifact(string relativePath)
    {
        if (relativePath.Contains('/')) return false;
        if (relativePath.Equals(ModList.CodeManifestFile, StringComparison.OrdinalIgnoreCase)) return true;
        if (relativePath.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (relativePath.Contains(".so.", StringComparison.OrdinalIgnoreCase)) return true;

        string ext = Path.GetExtension(relativePath);
        return CodeExtensions.Any(candidate => ext.Equals(candidate, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Throws if <paramref name="path"/> is a symbolic link or junction point.
    /// </summary>
    static void EnsureNotReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Refusing to index linked mod directory: {path}");
    }

    #endregion

    #region Serving Wire Requests

    /// <summary>
    /// Pre-encoded <see cref="DirectModWire.ServerCatalogTag"/> message bytes for immediate network transmission.
    /// </summary>
    public ReadOnlySpan<byte> EncodedCatalog => _catalogMessage;

    /// <summary>
    /// Reads and deflate-compresses (when smaller) one slice of an indexed mod file for <paramref name="request"/>, returning a ready-to-send
    /// <see cref="DirectModWire.ServerFileChunkTag"/> message.
    /// </summary>
    public byte[] ReadChunkMessage(DirectModFileRequest request) => DirectModWire.WriteFileChunk(ReadChunk(request));

    /// <summary>
    /// Serves <paramref name="request"/> into a <see cref="DirectModChunk"/> without throwing on untrusted client offsets or names.
    /// </summary>
    public DirectModChunk ReadChunk(DirectModFileRequest request)
    {
        if (!Catalog.Available)
            return ErrorChunk(request, "share_mods_disabled");

        if (!_mods.TryGetValue(request.ModName, out var mod) || !mod.Files.TryGetValue(request.RelativePath, out var file))
            return ErrorChunk(request, "file_not_found");

        long total = file.Entry.Length;
        if (request.Offset < 0 || request.Offset > total || (request.Offset == total && total > 0))
            return ErrorChunk(request, "offset_out_of_range");

        int toRead = (int)Math.Min(Math.Min(request.MaxBytes, DirectModWire.MaxChunkBytes), total - request.Offset);
        if (toRead == 0)
            return new DirectModChunk(request.ModName, request.RelativePath, request.Offset, total, 0, false, [], null);

        byte[] raw = ArrayPool<byte>.Shared.Rent(toRead);
        try
        {
            if ((File.GetAttributes(file.FullPath) & FileAttributes.ReparsePoint) != 0)
                return ErrorChunk(request, "linked_file_refused");

            using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            if (stream.Length != total)
                return ErrorChunk(request, "file_changed_on_server");

            stream.Seek(request.Offset, SeekOrigin.Begin);
            int readTotal = 0;
            while (readTotal < toRead)
            {
                int n = stream.Read(raw, readTotal, toRead - readTotal);
                if (n == 0) return ErrorChunk(request, "unexpected_eof");
                readTotal += n;
            }

            return PackPayload(request.ModName, request.RelativePath, request.Offset, total, raw.AsSpan(0, readTotal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ErrorChunk(request, "io_error");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    /// <summary>
    /// Compresses <paramref name="raw"/> with raw deflate when it shrinks the payload; otherwise keeps uncompressed bytes.
    /// </summary>
    static DirectModChunk PackPayload(string modName, string relativePath, long offset, long totalLength, ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 128)
        {
            using var compressed = new MemoryStream(raw.Length);
            using (var deflate = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write(raw);
            }

            if (compressed.Length < raw.Length)
            {
                return new DirectModChunk(modName, relativePath, offset, totalLength, raw.Length, true, compressed.ToArray(), null);
            }
        }

        return new DirectModChunk(modName, relativePath, offset, totalLength, raw.Length, false, raw.ToArray(), null);
    }

    /// <summary>
    /// Builds an error chunk response for <paramref name="request"/>.
    /// </summary>
    static DirectModChunk ErrorChunk(DirectModFileRequest request, string error) =>
        new(request.ModName, request.RelativePath, request.Offset, 0, 0, false, [], error);

    #endregion
}
