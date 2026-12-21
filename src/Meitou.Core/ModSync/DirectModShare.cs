using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Meitou.ModSync;

/// <summary>
/// One file in a server-shared mod folder, identified by its forward-slash relative path within the mod folder, byte length, and lower-case
/// SHA-256 hex digest.
/// </summary>
/// <param name="RelativePath">Forward-slash path relative to the mod's folder (for example <c>MyMod.mod</c> or <c>meshes/sword.mesh</c>).</param>
/// <param name="Length">Uncompressed file size in bytes.</param>
/// <param name="Sha256">Lower-case 64-character hexadecimal SHA-256 digest of the uncompressed file contents.</param>
public sealed record DirectModFileEntry(string RelativePath, long Length, string Sha256);

/// <summary>
/// One enabled non-server-only mod offered by a server when direct mod sharing (<c>--share-mods</c> / <c>shareMods</c>) is active.
/// </summary>
/// <param name="Name">The mod's stem name (without <c>.mod</c>), matching <c>mods.cfg</c> and <c>ModParityEntry.Name</c>.</param>
/// <param name="WorkshopId">Steam Workshop item id when the server loaded the mod from Workshop; 0 for local/private mods.</param>
/// <param name="HasCode">Whether the shared package carries executable C# code (<c>meitou.json</c> and assemblies) requiring user trust.</param>
/// <param name="VersionSha256">Deterministic lower-case SHA-256 digest over every <see cref="Files"/> member's path, length, and digest.</param>
/// <param name="Files">Every shared file in the mod folder, ordered by ordinal <see cref="DirectModFileEntry.RelativePath"/>.</param>
public sealed record DirectModEntry(
    string Name,
    ulong WorkshopId,
    bool HasCode,
    string VersionSha256,
    IReadOnlyList<DirectModFileEntry> Files);

/// <summary>
/// The server's direct mod sharing catalog returned in response to a pre-connect or parity-prompt mod query.
/// </summary>
/// <param name="Available">Whether direct mod downloads are enabled on this server (<c>shareMods</c>).</param>
/// <param name="ManifestHash">The server's active <c>ModParityManifest.Hash</c> that joining clients must satisfy.</param>
/// <param name="EnabledMods">The client-required enabled mod names in load order (server-only mods already omitted).</param>
/// <param name="Mods">Packaged entries for every downloadable mod when <paramref name="Available"/> is true; empty when disabled.</param>
public sealed record DirectModCatalog(
    bool Available,
    string ManifestHash,
    IReadOnlyList<string> EnabledMods,
    IReadOnlyList<DirectModEntry> Mods);

/// <summary>
/// One selective file range request sent from a client or launcher to a mod-sharing server.
/// </summary>
/// <param name="ModName">Target mod stem name from <see cref="DirectModEntry.Name"/>.</param>
/// <param name="RelativePath">Target file path relative to the mod folder from <see cref="DirectModFileEntry.RelativePath"/>.</param>
/// <param name="Offset">Uncompressed byte offset to read from (<c>&gt;= 0</c>).</param>
/// <param name="MaxBytes">Maximum uncompressed bytes requested in this chunk (<c>1..MaxChunkBytes</c>).</param>
public readonly record struct DirectModFileRequest(string ModName, string RelativePath, long Offset, int MaxBytes);

/// <summary>
/// One file chunk returned by the server for a <see cref="DirectModFileRequest"/>.
/// </summary>
/// <param name="ModName">Target mod stem name.</param>
/// <param name="RelativePath">Target file path relative to the mod folder.</param>
/// <param name="Offset">Uncompressed byte offset of this slice.</param>
/// <param name="TotalLength">Total uncompressed file length in bytes.</param>
/// <param name="UncompressedLength">Number of uncompressed bytes represented by <paramref name="Data"/>.</param>
/// <param name="Compressed">Whether <paramref name="Data"/> is raw RFC 1951 deflate-compressed.</param>
/// <param name="Data">Payload bytes (deflate-compressed when <paramref name="Compressed"/> is true, raw otherwise).</param>
/// <param name="Error">Non-empty error token when the request could not be served (disabled, missing file, or invalid range).</param>
public sealed record DirectModChunk(
    string ModName,
    string RelativePath,
    long Offset,
    long TotalLength,
    int UncompressedLength,
    bool Compressed,
    byte[] Data,
    string? Error);

/// <summary>
/// Trim- and AOT-safe binary wire codec and validation rules for direct server-to-client mod sync. Shares the exact message tags and 4-byte
/// little-endian TCP framing of <c>HubProtocol</c> and <c>TcpConnection</c> so both <c>Meitou.Launcher</c> and in-game <c>ReplicaLink</c> speak one
/// protocol without reflection or external serializers.
/// </summary>
public static class DirectModWire
{
    #region Constants

    /// <summary>
    /// Wire tag matching <c>ClientMessage.ModShareQuery</c>.
    /// </summary>
    public const byte ClientQueryTag = 200;

    /// <summary>
    /// Wire tag matching <c>ClientMessage.ModFileRequest</c>.
    /// </summary>
    public const byte ClientFileRequestTag = 201;

    /// <summary>
    /// Wire tag matching <c>ServerMessage.ModShareCatalog</c>.
    /// </summary>
    public const byte ServerCatalogTag = 200;

    /// <summary>
    /// Wire tag matching <c>ServerMessage.ModFileChunk</c>.
    /// </summary>
    public const byte ServerFileChunkTag = 201;

    /// <summary>
    /// Current direct mod share wire format revision inside the message payload.
    /// </summary>
    public const byte WireRevision = 1;

    /// <summary>
    /// Default and maximum uncompressed slice bytes served per chunk (256 KiB, well under <c>TcpOptions.MaxOutboundBytes</c> and 8 MiB link limits).
    /// </summary>
    public const int MaxChunkBytes = 256 * 1024;

    /// <summary>
    /// Maximum mods allowed in a single catalog message.
    /// </summary>
    public const int MaxCatalogMods = 2048;

    /// <summary>
    /// Maximum files allowed in a single mod package.
    /// </summary>
    public const int MaxFilesPerMod = 65536;

    /// <summary>
    /// Maximum UTF-8 byte length of a mod name or relative path on the wire.
    /// </summary>
    public const int MaxPathBytes = 512;

    /// <summary>
    /// Maximum uncompressed bytes accepted for a single shared mod file (2 GiB - 1).
    /// </summary>
    public const long MaxSingleFileBytes = int.MaxValue;

    #endregion

    #region Path & Digest Validation

    /// <summary>
    /// Checks that <paramref name="modName"/> is a single safe directory name with no separators, traversal segments, or control characters.
    /// </summary>
    public static bool IsSafeModName(string modName)
    {
        if (string.IsNullOrWhiteSpace(modName) || modName.Length > 128) return false;
        if (modName is "." or ".." || modName[^1] is '.' or ' ') return false;

        foreach (char c in modName)
        {
            if (char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
        }

        return true;
    }

    /// <summary>
    /// Checks that <paramref name="relativePath"/> is a normalized forward-slash relative path inside a mod folder with no empty, dot, traversal,
    /// drive-letter, or control-character segments.
    /// </summary>
    public static bool IsSafeRelativePath(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath) || Encoding.UTF8.GetByteCount(relativePath) > MaxPathBytes) return false;
        if (relativePath[0] == '/' || relativePath[^1] == '/') return false;

        int start = 0;
        for (int i = 0; i <= relativePath.Length; i++)
        {
            if (i < relativePath.Length && relativePath[i] != '/')
            {
                char c = relativePath[i];
                if (char.IsControl(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                    return false;
                continue;
            }

            int length = i - start;
            if (length == 0) return false;

            ReadOnlySpan<char> part = relativePath.AsSpan(start, length);
            if (part is "." or ".." || part[^1] is '.' or ' ') return false;

            start = i + 1;
        }

        return true;
    }

    /// <summary>
    /// Checks that <paramref name="sha256"/> is a 64-character hexadecimal SHA-256 string.
    /// </summary>
    public static bool IsValidSha256(string sha256)
    {
        if (sha256.Length != 64) return false;

        foreach (char c in sha256)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }

        return true;
    }

    /// <summary>
    /// Computes the deterministic lower-case SHA-256 version fingerprint over an ordinal-sorted file inventory.
    /// </summary>
    public static string ComputeVersionSha256(IReadOnlyList<DirectModFileEntry> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            string line = string.Concat(file.RelativePath, "\0", file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "\0", file.Sha256.ToLowerInvariant(), "\n");
            hash.AppendData(Encoding.UTF8.GetBytes(line));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    #endregion

    #region Client Messages

    /// <summary>
    /// Encodes a <see cref="ClientQueryTag"/> message asking the server for its <see cref="DirectModCatalog"/>.
    /// </summary>
    public static byte[] WriteQuery() => [ClientQueryTag, WireRevision];

    /// <summary>
    /// Validates a <see cref="ClientQueryTag"/> message payload (including the leading tag byte).
    /// </summary>
    public static bool TryReadQuery(ReadOnlySpan<byte> message) =>
        message.Length == 2 && message[0] == ClientQueryTag && message[1] == WireRevision;

    /// <summary>
    /// Encodes a <see cref="ClientFileRequestTag"/> message asking for one chunk of a shared mod file.
    /// </summary>
    public static byte[] WriteFileRequest(DirectModFileRequest request)
    {
        using var ms = new MemoryStream(96);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(ClientFileRequestTag);
        w.Write(WireRevision);
        WriteUtf8(w, request.ModName);
        WriteUtf8(w, request.RelativePath);
        w.Write(request.Offset);
        w.Write(request.MaxBytes);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes and validates a <see cref="ClientFileRequestTag"/> message (including the leading tag byte).
    /// </summary>
    public static bool TryReadFileRequest(ReadOnlySpan<byte> message, out DirectModFileRequest request)
    {
        request = default;
        if (message.Length < 2 || message[0] != ClientFileRequestTag || message[1] != WireRevision) return false;

        int cursor = 2;
        if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string modName) || !IsSafeModName(modName)) return false;
        if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string relativePath) || !IsSafeRelativePath(relativePath)) return false;
        if (cursor + 12 > message.Length) return false;

        long offset = BinaryPrimitives.ReadInt64LittleEndian(message.Slice(cursor, 8));
        int maxBytes = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(cursor + 8, 4));
        if (offset < 0 || maxBytes <= 0) return false;

        request = new DirectModFileRequest(modName, relativePath, offset, Math.Min(maxBytes, MaxChunkBytes));
        return true;
    }

    #endregion

    #region Server Messages

    /// <summary>
    /// Encodes a <see cref="ServerCatalogTag"/> message holding <paramref name="catalog"/>.
    /// </summary>
    public static byte[] WriteCatalog(DirectModCatalog catalog)
    {
        using var ms = new MemoryStream(512);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(ServerCatalogTag);
        w.Write(WireRevision);
        w.Write(catalog.Available);
        WriteUtf8(w, catalog.ManifestHash);
        w.Write(catalog.EnabledMods.Count);
        foreach (string enabled in catalog.EnabledMods) WriteUtf8(w, enabled);

        w.Write(catalog.Mods.Count);
        foreach (var mod in catalog.Mods)
        {
            WriteUtf8(w, mod.Name);
            w.Write(mod.WorkshopId);
            w.Write(mod.HasCode);
            WriteUtf8(w, mod.VersionSha256);
            w.Write(mod.Files.Count);
            foreach (var file in mod.Files)
            {
                WriteUtf8(w, file.RelativePath);
                w.Write(file.Length);
                WriteUtf8(w, file.Sha256);
            }
        }

        w.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes and validates a <see cref="ServerCatalogTag"/> message (including the leading tag byte).
    /// </summary>
    public static bool TryReadCatalog(ReadOnlySpan<byte> message, out DirectModCatalog? catalog)
    {
        catalog = null;
        if (message.Length < 3 || message[0] != ServerCatalogTag || message[1] != WireRevision) return false;

        bool available = message[2] != 0;
        int cursor = 3;
        if (!TryReadUtf8(message, ref cursor, 128, out string manifestHash)) return false;
        if (!TryReadCount(message, ref cursor, MaxCatalogMods, out int enabledCount)) return false;

        var enabled = new List<string>(enabledCount);
        for (int i = 0; i < enabledCount; i++)
        {
            if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string modName) || !IsSafeModName(modName)) return false;
            enabled.Add(modName);
        }

        if (!TryReadCount(message, ref cursor, MaxCatalogMods, out int modCount)) return false;
        var mods = new List<DirectModEntry>(modCount);
        for (int i = 0; i < modCount; i++)
        {
            if (!TryReadModEntry(message, ref cursor, out var entry)) return false;
            mods.Add(entry!);
        }

        catalog = new DirectModCatalog(available, manifestHash, enabled, mods);
        return true;
    }

    /// <summary>
    /// Reads and validates one <see cref="DirectModEntry"/> inside a catalog buffer.
    /// </summary>
    static bool TryReadModEntry(ReadOnlySpan<byte> message, ref int cursor, out DirectModEntry? entry)
    {
        entry = null;
        if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string name) || !IsSafeModName(name)) return false;
        if (cursor + 9 > message.Length) return false;

        ulong workshopId = BinaryPrimitives.ReadUInt64LittleEndian(message.Slice(cursor, 8));
        bool hasCode = message[cursor + 8] != 0;
        cursor += 9;

        if (!TryReadUtf8(message, ref cursor, 64, out string versionSha) || !IsValidSha256(versionSha)) return false;
        if (!TryReadCount(message, ref cursor, MaxFilesPerMod, out int fileCount)) return false;

        var files = new List<DirectModFileEntry>(fileCount);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int j = 0; j < fileCount; j++)
        {
            if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string relPath) || !IsSafeRelativePath(relPath)) return false;
            if (!seenPaths.Add(relPath) || cursor + 8 > message.Length) return false;

            long length = BinaryPrimitives.ReadInt64LittleEndian(message.Slice(cursor, 8));
            cursor += 8;
            if (length < 0 || length > MaxSingleFileBytes) return false;
            if (!TryReadUtf8(message, ref cursor, 64, out string fileSha) || !IsValidSha256(fileSha)) return false;

            files.Add(new DirectModFileEntry(relPath, length, fileSha.ToLowerInvariant()));
        }

        entry = new DirectModEntry(name, workshopId, hasCode, versionSha.ToLowerInvariant(), files);
        return true;
    }

    /// <summary>
    /// Encodes a <see cref="ServerFileChunkTag"/> message carrying a file slice or error response.
    /// </summary>
    public static byte[] WriteFileChunk(DirectModChunk chunk)
    {
        using var ms = new MemoryStream(chunk.Data.Length + 96);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(ServerFileChunkTag);
        w.Write(WireRevision);
        WriteUtf8(w, chunk.ModName);
        WriteUtf8(w, chunk.RelativePath);
        w.Write(chunk.Offset);
        w.Write(chunk.TotalLength);
        w.Write(chunk.UncompressedLength);
        w.Write(chunk.Compressed);
        WriteUtf8(w, chunk.Error ?? "");
        w.Write(chunk.Data.Length);
        w.Write(chunk.Data);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes and validates a <see cref="ServerFileChunkTag"/> message (including the leading tag byte).
    /// </summary>
    public static bool TryReadFileChunk(ReadOnlySpan<byte> message, out DirectModChunk? chunk)
    {
        chunk = null;
        if (message.Length < 2 || message[0] != ServerFileChunkTag || message[1] != WireRevision) return false;

        int cursor = 2;
        if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string modName)) return false;
        if (!TryReadUtf8(message, ref cursor, MaxPathBytes, out string relativePath)) return false;
        if (cursor + 21 > message.Length) return false;

        long offset = BinaryPrimitives.ReadInt64LittleEndian(message.Slice(cursor, 8));
        long totalLength = BinaryPrimitives.ReadInt64LittleEndian(message.Slice(cursor + 8, 8));
        int uncompressedLength = BinaryPrimitives.ReadInt32LittleEndian(message.Slice(cursor + 16, 4));
        bool compressed = message[cursor + 20] != 0;
        cursor += 21;

        if (!TryReadUtf8(message, ref cursor, 256, out string error)) return false;
        if (!TryReadCount(message, ref cursor, MaxChunkBytes * 2, out int dataLength)) return false;
        if (cursor + dataLength > message.Length || offset < 0 || totalLength < 0 || uncompressedLength < 0 || uncompressedLength > MaxChunkBytes)
            return false;

        byte[] data = message.Slice(cursor, dataLength).ToArray();
        chunk = new DirectModChunk(modName, relativePath, offset, totalLength, uncompressedLength, compressed, data,
            error.Length == 0 ? null : error);
        return true;
    }

    #endregion

    #region Primitive Helpers

    /// <summary>
    /// Writes a 32-bit byte count followed by UTF-8 bytes.
    /// </summary>
    static void WriteUtf8(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    /// <summary>
    /// Reads a bounded 32-bit non-negative count from <paramref name="buffer"/>.
    /// </summary>
    static bool TryReadCount(ReadOnlySpan<byte> buffer, ref int cursor, int max, out int count)
    {
        count = 0;
        if (cursor + 4 > buffer.Length) return false;

        int raw = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(cursor, 4));
        if (raw < 0 || raw > max) return false;

        cursor += 4;
        count = raw;
        return true;
    }

    /// <summary>
    /// Reads a length-prefixed UTF-8 string of at most <paramref name="maxBytes"/> bytes from <paramref name="buffer"/>.
    /// </summary>
    static bool TryReadUtf8(ReadOnlySpan<byte> buffer, ref int cursor, int maxBytes, out string value)
    {
        value = "";
        if (!TryReadCount(buffer, ref cursor, maxBytes, out int byteCount)) return false;
        if (cursor + byteCount > buffer.Length) return false;

        value = Encoding.UTF8.GetString(buffer.Slice(cursor, byteCount));
        cursor += byteCount;
        return true;
    }

    #endregion
}
