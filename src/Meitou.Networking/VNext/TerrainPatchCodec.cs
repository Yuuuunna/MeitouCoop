using System.Buffers.Binary;
using System.IO.Compression;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Ground;

namespace Meitou.Networking.VNext;

/// <summary>
/// Lossless planar zigzag-delta + Brotli binary codec for <see cref="TerrainPatch"/> entries in replicated world snapshots.
/// </summary>
internal static class TerrainPatchCodec
{
    const byte Version = 1;
    const int HeaderBytes = 1 + 16 + 1 + 4;

    /// <summary>
    /// Threshold above which rapid updates to an already-published terrain patch key coalesce to <see cref="LargePatchInterval"/>.
    /// </summary>
    internal const int LargePatchBytes = 16 * 1024;

    /// <summary>
    /// Minimum interval between oversized dynamic updates to the same terrain patch key (2 Hz), keeping steady-state per-player
    /// bandwidth well within the 500 KiB/s target while always delivering the final patch state.
    /// </summary>
    internal static readonly TimeSpan LargePatchInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Validates that <paramref name="patches"/> obeys world bounds.
    /// </summary>
    internal static void Validate(TerrainPatches? patches)
    {
        if (patches is null || patches.Count > WorldTerrain.MaxPatches)
            throw new InvalidDataException("Terrain patch set exceeds protocol bound.");
    }

    /// <summary>
    /// Returns the expanded memory budget of one encoded patch without decompressing its Brotli stream.
    /// </summary>
    internal static int ExpandedSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes || bytes[0] != Version)
            throw new InvalidDataException("Invalid terrain patch header.");
        int columns = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(9, 4));
        int rows = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(13, 4));
        if (columns is < 1 or > TerrainPatch.MaxSide || rows is < 1 or > TerrainPatch.MaxSide)
            throw new InvalidDataException("Invalid terrain patch dimensions.");
        int rawBytes = columns * rows * sizeof(ushort);
        int maskBytes = (bytes[17] & 1) != 0 ? 0 : (columns * rows + 7) / 8;
        return Math.Max(bytes.Length, HeaderBytes + maskBytes + rawBytes);
    }

    /// <summary>
    /// Encodes one <see cref="TerrainPatch"/> using 2D planar ClampedGrad prediction, bijective mod-65536 zigzag mapping, byte-plane
    /// separation, and fast Brotli compression.
    /// </summary>
    internal static byte[] Encode(TerrainPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        int cols = patch.Columns, rows = patch.Rows, count = cols * rows;
        var raw = patch.Raw;
        byte[] planes = new byte[count * 2];
        Span<byte> low = planes.AsSpan(0, count);
        Span<byte> high = planes.AsSpan(count, count);

        for (int r = 0; r < rows; r++)
        {
            int rowOffset = r * cols;
            for (int c = 0; c < cols; c++)
            {
                int idx = rowOffset + c;
                int pred = r == 0
                    ? (c == 0 ? 0 : raw[idx - 1])
                    : c == 0
                        ? raw[idx - cols]
                        : Math.Clamp((int)raw[idx - 1] + raw[idx - cols] - raw[idx - cols - 1], 0, ushort.MaxValue);
                int diff = unchecked((short)(raw[idx] - (ushort)pred));
                ushort zz = (ushort)((diff << 1) ^ (diff >> 31));
                low[idx] = (byte)zz;
                high[idx] = (byte)(zz >> 8);
            }
        }

        byte[] compressed;
        using (var compressedStream = new MemoryStream())
        {
            using (var brotli = new BrotliStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
                brotli.Write(planes);
            compressed = compressedStream.ToArray();
        }

        bool ownsAll = patch.OwnsAll;
        int maskBytes = ownsAll ? 0 : (count + 7) / 8;
        byte[] output = new byte[HeaderBytes + maskBytes + compressed.Length];
        output[0] = Version;
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(1, 4), patch.Column0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(5, 4), patch.Row0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(9, 4), cols);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(13, 4), rows);
        output[17] = ownsAll ? (byte)1 : (byte)0;
        int cursor = 18;
        if (!ownsAll)
        {
            var mask = output.AsSpan(cursor, maskBytes);
            for (int r = 0; r < rows; r++)
            {
                int rowOffset = r * cols;
                for (int c = 0; c < cols; c++)
                {
                    int bit = rowOffset + c;
                    if (patch.Owns(c, r))
                        mask[bit >> 3] |= (byte)(1 << (bit & 7));
                }
            }
            cursor += maskBytes;
        }

        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(cursor, 4), compressed.Length);
        compressed.CopyTo(output.AsSpan(cursor + 4));
        return output;
    }

    /// <summary>
    /// Decodes a <see cref="TerrainPatch"/> for the given collection <paramref name="id"/>, enforcing strict dimension and decompression bounds.
    /// </summary>
    internal static TerrainPatch Decode(string id, ReadOnlySpan<byte> bytes)
    {
        GameCollectionSchema.ValidateKey(id);
        if (bytes.Length < HeaderBytes || bytes[0] != Version)
            throw new InvalidDataException("Invalid terrain patch payload.");
        int column0 = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(1, 4));
        int row0 = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(5, 4));
        int cols = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(9, 4));
        int rows = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(13, 4));
        byte flags = bytes[17];
        if ((flags & ~1) != 0)
            throw new InvalidDataException("Invalid terrain patch flags.");
        if (cols is < 1 or > TerrainPatch.MaxSide || rows is < 1 or > TerrainPatch.MaxSide
            || column0 < 0 || row0 < 0
            || column0 > WorldLayout.HeightmapSize - cols || row0 > WorldLayout.HeightmapSize - rows)
            throw new InvalidDataException("Terrain patch bounds leave the heightmap.");

        int count = cols * rows;
        bool ownsAll = (flags & 1) != 0;
        int maskBytes = ownsAll ? 0 : (count + 7) / 8;
        if (bytes.Length < HeaderBytes + maskBytes)
            throw new InvalidDataException("Truncated terrain patch mask.");

        bool[]? owned = null;
        int cursor = 18;
        if (!ownsAll)
        {
            var mask = bytes.Slice(cursor, maskBytes);
            owned = new bool[count];
            for (int i = 0; i < count; i++)
                owned[i] = (mask[i >> 3] & (1 << (i & 7))) != 0;
            cursor += maskBytes;
        }

        int compressedLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(cursor, 4));
        cursor += 4;
        if (compressedLength <= 0 || bytes.Length - cursor != compressedLength)
            throw new InvalidDataException("Invalid terrain patch compressed length.");

        int planeBytes = count * 2;
        byte[] planes = new byte[planeBytes];
        using (var input = new MemoryStream(bytes.Slice(cursor, compressedLength).ToArray(), writable: false))
        using (var brotli = new BrotliStream(input, CompressionMode.Decompress))
        {
            int readTotal = 0;
            while (readTotal < planeBytes)
            {
                int n = brotli.Read(planes, readTotal, planeBytes - readTotal);
                if (n <= 0)
                    throw new InvalidDataException("Truncated compressed terrain patch samples.");
                readTotal += n;
            }
            if (brotli.ReadByte() != -1)
                throw new InvalidDataException("Trailing compressed terrain patch samples.");
        }

        ushort[] raw = new ushort[count];
        ReadOnlySpan<byte> low = planes.AsSpan(0, count);
        ReadOnlySpan<byte> high = planes.AsSpan(count, count);
        for (int r = 0; r < rows; r++)
        {
            int rowOffset = r * cols;
            for (int c = 0; c < cols; c++)
            {
                int idx = rowOffset + c;
                int pred = r == 0
                    ? (c == 0 ? 0 : raw[idx - 1])
                    : c == 0
                        ? raw[idx - cols]
                        : Math.Clamp((int)raw[idx - 1] + raw[idx - cols] - raw[idx - cols - 1], 0, ushort.MaxValue);
                ushort zz = (ushort)(low[idx] | (high[idx] << 8));
                int diff = (zz >> 1) ^ -(zz & 1);
                raw[idx] = unchecked((ushort)((ushort)pred + (short)diff));
            }
        }

        return new TerrainPatch(id, column0, row0, cols, rows, raw, owned);
    }

    /// <summary>
    /// Encodes a complete <see cref="TerrainPatches"/> set for standalone component serialization.
    /// </summary>
    internal static byte[] EncodeSet(TerrainPatches patches)
    {
        Validate(patches);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Version);
        writer.Write7BitEncodedInt(patches.Count);
        foreach (var patch in patches.All)
        {
            writer.Write(patch.Id);
            byte[] encoded = Encode(patch);
            writer.Write7BitEncodedInt(encoded.Length);
            writer.Write(encoded);
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Decodes a complete <see cref="TerrainPatches"/> set from standalone component serialization.
    /// </summary>
    internal static TerrainPatches DecodeSet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return TerrainPatches.Empty;
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadByte() != Version)
            throw new InvalidDataException("Invalid terrain patch set header.");
        int count = reader.Read7BitEncodedInt();
        if (count < 0 || count > WorldTerrain.MaxPatches)
            throw new InvalidDataException("Invalid terrain patch set count.");
        if (count == 0)
        {
            if (stream.Position != stream.Length)
                throw new InvalidDataException("Trailing empty terrain patch set data.");
            return TerrainPatches.Empty;
        }

        var list = new TerrainPatch[count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string id = reader.ReadString();
            if (!seen.Add(id))
                throw new InvalidDataException("Duplicate terrain patch id.");
            int length = reader.Read7BitEncodedInt();
            if (length <= 0 || length > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid terrain patch entry length.");
            byte[] payload = reader.ReadBytes(length);
            list[i] = Decode(id, payload);
        }
        if (stream.Position != stream.Length)
            throw new InvalidDataException("Trailing terrain patch set data.");
        return TerrainPatches.Of(list);
    }
}

/// <summary>
/// Keyed collection schema for <see cref="WorldSnapshot.TerrainPatches"/> (field 1078), preserving exact application order.
/// </summary>
internal sealed class TerrainPatchCollection : IGameCollection
{
    /// <inheritdoc/>
    public ushort Id => 1078;

    /// <inheritdoc/>
    public (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items) Capture(
        WorldViewCodec codec, PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous, Action<string, ZoneCoordinate>? locate)
    {
        var patches = view.Snapshot.TerrainPatches ?? TerrainPatches.Empty;
        TerrainPatchCodec.Validate(patches);
        var all = patches.All;
        var keys = new string[all.Count];
        var entries = new (string Key, byte[] Value)[all.Count];
        for (int i = 0; i < all.Count; i++)
        {
            var patch = all[i];
            GameCollectionSchema.ValidateKey(patch.Id);
            keys[i] = patch.Id;
            entries[i] = (patch.Id, TerrainPatchCodec.Encode(patch));
        }
        return (new(true, true, keys), entries);
    }

    /// <inheritdoc/>
    public object Decode(WorldViewCodec codec, string expectedKey, byte[] value) =>
        TerrainPatchCodec.Decode(expectedKey, value);

    /// <inheritdoc/>
    public PlayerWorldView Build(PlayerWorldView view, GameCollectionState state)
    {
        if (state.Manifest.Keys.Count == 0)
        {
            return view.Snapshot.TerrainPatches.IsEmpty
                ? view
                : view with { Snapshot = view.Snapshot with { TerrainPatches = TerrainPatches.Empty } };
        }

        var list = new List<TerrainPatch>(state.Manifest.Keys.Count);
        foreach (string key in state.Manifest.Keys)
        {
            if (state.Items.TryGetValue(key, out var item) && item.Value is TerrainPatch patch)
                list.Add(patch);
        }
        return view with
        {
            Snapshot = view.Snapshot with
            {
                TerrainPatches = list.Count == 0 ? TerrainPatches.Empty : TerrainPatches.Of(list)
            }
        };
    }
}
