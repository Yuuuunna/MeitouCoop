using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Meitou.Data.World;
using Meitou.Simulation.Ground;

namespace Meitou.Networking.VNext;

/// <summary>
/// Lossless 2D planar ClampedGrad + Brotli binary codec for <see cref="MapPatch"/> entries (<see cref="GroundMaps"/>) in replicated world snapshots.
/// </summary>
internal static class MapPatchCodec
{
    const byte Version = 1;
    const int FixedHeaderBytes = 1 + 1 + 16 + 1 + 2 + 4;

    /// <summary>
    /// Threshold above which rapid updates to an already-published map patch key coalesce to <see cref="LargePatchInterval"/>.
    /// </summary>
    internal const int LargePatchBytes = 16 * 1024;

    /// <summary>
    /// Minimum interval between oversized dynamic updates to the same map patch key (2 Hz), keeping steady-state per-player
    /// bandwidth well within the 500 KiB/s target while always delivering the final patch state.
    /// </summary>
    internal static readonly TimeSpan LargePatchInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Formats the keyed collection identity of a <see cref="MapPatch"/> across all three map layers.
    /// </summary>
    internal static string FormatKey(MapKind kind, string id)
    {
        if (string.IsNullOrEmpty(id) || Encoding.UTF8.GetByteCount(id) > GridPatch.MaxIdBytes)
            throw new InvalidDataException("Invalid map patch id.");
        return kind switch
        {
            MapKind.Paint => "p:" + id,
            MapKind.Biome => "b:" + id,
            MapKind.Area => "a:" + id,
            _ => throw new InvalidDataException("Invalid map patch kind."),
        };
    }

    /// <summary>
    /// Parses a keyed collection identity into its <see cref="MapKind"/> and patch id.
    /// </summary>
    internal static (MapKind Kind, string Id) ParseKey(string key)
    {
        if (key is null || key.Length < 3 || key[1] != ':')
            throw new InvalidDataException("Invalid map patch collection key.");
        MapKind kind = key[0] switch
        {
            'p' => MapKind.Paint,
            'b' => MapKind.Biome,
            'a' => MapKind.Area,
            _ => throw new InvalidDataException("Invalid map patch collection prefix."),
        };
        string id = key[2..];
        if (Encoding.UTF8.GetByteCount(id) > GridPatch.MaxIdBytes)
            throw new InvalidDataException("Map patch id exceeds protocol bound.");
        return (kind, id);
    }

    /// <summary>
    /// Validates that <paramref name="maps"/> obeys world bounds across all three map kinds.
    /// </summary>
    internal static void Validate(GroundMaps? maps)
    {
        if (maps is null
            || maps.Paint is null || maps.Paint.Kind != MapKind.Paint || maps.Paint.Count > WorldMaps.MaxPatches
            || maps.Biome is null || maps.Biome.Kind != MapKind.Biome || maps.Biome.Count > WorldMaps.MaxPatches
            || maps.Area is null || maps.Area.Kind != MapKind.Area || maps.Area.Count > WorldMaps.MaxPatches)
        {
            throw new InvalidDataException("Map patch set exceeds protocol bound.");
        }
    }

    /// <summary>
    /// Returns the expanded memory budget of one encoded map patch without decompressing its Brotli stream.
    /// </summary>
    internal static int ExpandedSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < FixedHeaderBytes || bytes[0] != Version)
            throw new InvalidDataException("Invalid map patch header.");
        MapKind kind = DecodeKind(bytes[1]);
        int maxSide = MapPatch.MaxSide(kind);
        int columns = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(10, 4));
        int rows = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(14, 4));
        if (columns is < 1 || columns > maxSide || rows is < 1 || rows > maxSide)
            throw new InvalidDataException("Invalid map patch dimensions.");
        byte flags = bytes[18];
        if ((flags & ~1) != 0)
            throw new InvalidDataException("Invalid map patch flags.");
        int biomeBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(19, 2));
        if (kind == MapKind.Biome ? biomeBytes is < 1 or > MapPatch.MaxBiomeBytes : biomeBytes != 0)
            throw new InvalidDataException("Invalid map patch biome length.");
        int count = columns * rows;
        int maskBytes = (flags & 1) != 0 ? 0 : (count + 7) / 8;
        long expanded = (long)FixedHeaderBytes + biomeBytes + maskBytes + (long)count * sizeof(uint);
        if (expanded > GameStateWire.MaximumBytes)
            throw new InvalidDataException("Expanded map patch exceeds bulk bound.");
        return Math.Max(bytes.Length, (int)expanded);
    }

    /// <summary>
    /// Encodes one <see cref="MapPatch"/> using 2D planar ClampedGrad prediction, channel separation, ownership bitset, and fast Brotli compression.
    /// </summary>
    internal static byte[] Encode(MapPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        int cols = patch.Columns, rows = patch.Rows, count = cols * rows;
        int channels = ChannelsOf(patch.Kind);
        byte[] residual = new byte[count * channels];
        var samples = patch.Samples;

        if (channels == 1)
        {
            byte[] plane = new byte[count];
            for (int i = 0; i < count; i++) plane[i] = (byte)samples[i];
            PredictPlane(plane, residual, cols, rows);
        }
        else if (channels == 3)
        {
            byte[] planar = new byte[count * 3];
            for (int i = 0; i < count; i++)
            {
                uint v = samples[i];
                planar[i] = (byte)(v & 0xFF);
                planar[count + i] = (byte)((v >> 8) & 0xFF);
                planar[count * 2 + i] = (byte)((v >> 16) & 0xFF);
            }
            for (int ch = 0; ch < 3; ch++)
                PredictPlane(planar.AsSpan(ch * count, count), residual.AsSpan(ch * count, count), cols, rows);
        }
        else
        {
            byte[] planar = new byte[count * 4];
            for (int i = 0; i < count; i++)
            {
                uint v = samples[i];
                planar[i] = (byte)(v & 0xFF);
                planar[count + i] = (byte)((v >> 8) & 0xFF);
                planar[count * 2 + i] = (byte)((v >> 16) & 0xFF);
                planar[count * 3 + i] = (byte)((v >> 24) & 0xFF);
            }
            for (int ch = 0; ch < 4; ch++)
                PredictPlane(planar.AsSpan(ch * count, count), residual.AsSpan(ch * count, count), cols, rows);
        }

        byte[] compressed;
        using (var compressedStream = new MemoryStream())
        {
            using (var brotli = new BrotliStream(compressedStream, CompressionLevel.Fastest, leaveOpen: true))
                brotli.Write(residual);
            compressed = compressedStream.ToArray();
        }

        byte[] biomeBytes = patch.Biome is { } biome ? Encoding.UTF8.GetBytes(biome) : [];
        bool ownsAll = patch.OwnsAll;
        int maskBytes = ownsAll ? 0 : (count + 7) / 8;
        byte[] output = new byte[FixedHeaderBytes + biomeBytes.Length + maskBytes + compressed.Length];
        output[0] = Version;
        output[1] = (byte)patch.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(2, 4), patch.Column0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(6, 4), patch.Row0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(10, 4), cols);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(14, 4), rows);
        output[18] = ownsAll ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(19, 2), checked((ushort)biomeBytes.Length));
        int cursor = 21;
        if (biomeBytes.Length > 0)
        {
            biomeBytes.CopyTo(output.AsSpan(cursor, biomeBytes.Length));
            cursor += biomeBytes.Length;
        }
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
    /// Decodes a <see cref="MapPatch"/> for the given collection <paramref name="key"/>, enforcing strict dimension and decompression bounds.
    /// </summary>
    internal static MapPatch Decode(string key, ReadOnlySpan<byte> bytes)
    {
        GameCollectionSchema.ValidateKey(key);
        var (expectedKind, id) = ParseKey(key);
        return DecodeWithId(expectedKind, id, bytes);
    }

    internal static MapPatch DecodeWithId(MapKind expectedKind, string id, ReadOnlySpan<byte> bytes)
    {
        if (string.IsNullOrEmpty(id) || Encoding.UTF8.GetByteCount(id) > GridPatch.MaxIdBytes)
            throw new InvalidDataException("Invalid map patch id.");
        if (bytes.Length < FixedHeaderBytes || bytes[0] != Version)
            throw new InvalidDataException("Invalid map patch payload.");
        MapKind kind = DecodeKind(bytes[1]);
        if (kind != expectedKind)
            throw new InvalidDataException("Map patch kind does not match its collection key.");
        int column0 = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(2, 4));
        int row0 = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(6, 4));
        int cols = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(10, 4));
        int rows = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(14, 4));
        byte flags = bytes[18];
        if ((flags & ~1) != 0)
            throw new InvalidDataException("Invalid map patch flags.");
        int gridSize = MapPatch.GridSize(kind);
        int maxSide = MapPatch.MaxSide(kind);
        if (cols < 1 || cols > maxSide || rows < 1 || rows > maxSide
            || column0 < 0 || row0 < 0 || column0 > gridSize - cols || row0 > gridSize - rows)
        {
            throw new InvalidDataException("Map patch bounds leave its map grid.");
        }

        int biomeLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(19, 2));
        if (kind == MapKind.Biome ? biomeLength is < 1 or > MapPatch.MaxBiomeBytes : biomeLength != 0)
            throw new InvalidDataException("Invalid map patch biome id length.");

        int count = cols * rows;
        bool ownsAll = (flags & 1) != 0;
        int maskBytes = ownsAll ? 0 : (count + 7) / 8;
        if (bytes.Length < FixedHeaderBytes + biomeLength + maskBytes)
            throw new InvalidDataException("Truncated map patch metadata.");

        int cursor = 21;
        string? biome = null;
        if (biomeLength > 0)
        {
            biome = Encoding.UTF8.GetString(bytes.Slice(cursor, biomeLength));
            cursor += biomeLength;
        }

        bool[]? owned = null;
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
            throw new InvalidDataException("Invalid map patch compressed length.");

        int channels = ChannelsOf(kind);
        int planeBytes = count * channels;
        byte[] residual = new byte[planeBytes];
        using (var input = new MemoryStream(bytes.Slice(cursor, compressedLength).ToArray(), writable: false))
        using (var brotli = new BrotliStream(input, CompressionMode.Decompress))
        {
            int readTotal = 0;
            while (readTotal < planeBytes)
            {
                int n = brotli.Read(residual, readTotal, planeBytes - readTotal);
                if (n <= 0)
                    throw new InvalidDataException("Truncated compressed map patch samples.");
                readTotal += n;
            }
            if (brotli.ReadByte() != -1)
                throw new InvalidDataException("Trailing compressed map patch samples.");
        }

        uint[] samples = new uint[count];
        if (channels == 1)
        {
            byte[] plane = new byte[count];
            UnpredictPlane(residual, plane, cols, rows);
            for (int i = 0; i < count; i++) samples[i] = plane[i];
        }
        else if (channels == 3)
        {
            byte[] planar = new byte[count * 3];
            for (int ch = 0; ch < 3; ch++)
                UnpredictPlane(residual.AsSpan(ch * count, count), planar.AsSpan(ch * count, count), cols, rows);
            for (int i = 0; i < count; i++)
                samples[i] = planar[i] | ((uint)planar[count + i] << 8) | ((uint)planar[count * 2 + i] << 16);
        }
        else
        {
            byte[] planar = new byte[count * 4];
            for (int ch = 0; ch < 4; ch++)
                UnpredictPlane(residual.AsSpan(ch * count, count), planar.AsSpan(ch * count, count), cols, rows);
            for (int i = 0; i < count; i++)
                samples[i] = planar[i] | ((uint)planar[count + i] << 8) | ((uint)planar[count * 2 + i] << 16) | ((uint)planar[count * 3 + i] << 24);
        }

        return new MapPatch(kind, id, column0, row0, cols, rows, samples, owned, biome);
    }

    /// <summary>
    /// Encodes a complete <see cref="GroundMaps"/> set for standalone component serialization.
    /// </summary>
    internal static byte[] EncodeSet(GroundMaps maps)
    {
        Validate(maps);
        if (maps.IsEmpty) return [];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Version);
        foreach (MapKind kind in (MapKind[])[MapKind.Paint, MapKind.Biome, MapKind.Area])
        {
            var all = maps[kind].All;
            writer.Write7BitEncodedInt(all.Count);
            foreach (var patch in all)
            {
                writer.Write(patch.Id);
                byte[] encoded = Encode(patch);
                writer.Write7BitEncodedInt(encoded.Length);
                writer.Write(encoded);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Decodes a complete <see cref="GroundMaps"/> set from standalone component serialization.
    /// </summary>
    internal static GroundMaps DecodeSet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return GroundMaps.Empty;
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadByte() != Version)
            throw new InvalidDataException("Invalid map patch set header.");

        var maps = GroundMaps.Empty;
        foreach (MapKind kind in (MapKind[])[MapKind.Paint, MapKind.Biome, MapKind.Area])
        {
            int count = reader.Read7BitEncodedInt();
            if (count < 0 || count > WorldMaps.MaxPatches)
                throw new InvalidDataException("Invalid map patch set count.");
            if (count == 0) continue;

            var set = MapPatches.Empty(kind);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                string id = reader.ReadString();
                if (!seen.Add(id))
                    throw new InvalidDataException("Duplicate map patch id.");
                int length = reader.Read7BitEncodedInt();
                if (length <= 0 || length > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid map patch entry length.");
                byte[] payload = reader.ReadBytes(length);
                set = set.With(DecodeWithId(kind, id, payload));
            }
            maps = maps.With(set);
        }
        if (stream.Position != stream.Length)
            throw new InvalidDataException("Trailing map patch set data.");
        return maps;
    }

    static MapKind DecodeKind(byte value) => value switch
    {
        (byte)MapKind.Paint => MapKind.Paint,
        (byte)MapKind.Biome => MapKind.Biome,
        (byte)MapKind.Area => MapKind.Area,
        _ => throw new InvalidDataException("Invalid map patch kind."),
    };

    static int ChannelsOf(MapKind kind) => kind switch
    {
        MapKind.Biome => 1,
        MapKind.Area => 3,
        MapKind.Paint => 4,
        _ => throw new InvalidDataException("Invalid map patch kind."),
    };

    static void PredictPlane(ReadOnlySpan<byte> src, Span<byte> dst, int cols, int rows)
    {
        for (int r = 0; r < rows; r++)
        {
            int rowOffset = r * cols;
            for (int c = 0; c < cols; c++)
            {
                int idx = rowOffset + c;
                int pred = r == 0
                    ? (c == 0 ? 0 : src[idx - 1])
                    : c == 0
                        ? src[idx - cols]
                        : Math.Clamp(src[idx - 1] + src[idx - cols] - src[idx - cols - 1], 0, 255);
                dst[idx] = unchecked((byte)(src[idx] - pred));
            }
        }
    }

    static void UnpredictPlane(ReadOnlySpan<byte> residual, Span<byte> dst, int cols, int rows)
    {
        for (int r = 0; r < rows; r++)
        {
            int rowOffset = r * cols;
            for (int c = 0; c < cols; c++)
            {
                int idx = rowOffset + c;
                int pred = r == 0
                    ? (c == 0 ? 0 : dst[idx - 1])
                    : c == 0
                        ? dst[idx - cols]
                        : Math.Clamp(dst[idx - 1] + dst[idx - cols] - dst[idx - cols - 1], 0, 255);
                dst[idx] = unchecked((byte)(residual[idx] + pred));
            }
        }
    }
}

/// <summary>
/// Keyed collection schema for <see cref="Meitou.Simulation.WorldSnapshot.MapPatches"/> (field 1079), preserving exact per-layer application order.
/// </summary>
internal sealed class MapPatchCollection : IGameCollection
{
    /// <inheritdoc/>
    public ushort Id => MapPatchPublication.Field;

    /// <inheritdoc/>
    public (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items) Capture(
        WorldViewCodec codec, Meitou.Simulation.PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous,
        Action<string, ZoneCoordinate>? locate)
    {
        var maps = view.Snapshot.MapPatches ?? GroundMaps.Empty;
        MapPatchCodec.Validate(maps);
        int total = maps.Paint.Count + maps.Biome.Count + maps.Area.Count;
        var keys = new List<string>(total);
        var entries = new List<(string Key, byte[] Value)>(total);
        foreach (MapKind kind in (MapKind[])[MapKind.Paint, MapKind.Biome, MapKind.Area])
        {
            foreach (var patch in maps[kind].All)
            {
                string key = MapPatchCodec.FormatKey(kind, patch.Id);
                GameCollectionSchema.ValidateKey(key);
                keys.Add(key);
                entries.Add((key, MapPatchCodec.Encode(patch)));
            }
        }
        return (new(true, true, keys), entries);
    }

    /// <inheritdoc/>
    public object Decode(WorldViewCodec codec, string expectedKey, byte[] value) =>
        MapPatchCodec.Decode(expectedKey, value);

    /// <inheritdoc/>
    public Meitou.Simulation.PlayerWorldView Build(Meitou.Simulation.PlayerWorldView view, GameCollectionState state)
    {
        if (state.Manifest.Keys.Count == 0)
        {
            return view.Snapshot.MapPatches.IsEmpty
                ? view
                : view with { Snapshot = view.Snapshot with { MapPatches = GroundMaps.Empty } };
        }

        var paint = MapPatches.Empty(MapKind.Paint);
        var biome = MapPatches.Empty(MapKind.Biome);
        var area = MapPatches.Empty(MapKind.Area);
        foreach (string key in state.Manifest.Keys)
        {
            if (state.Items.TryGetValue(key, out var item) && item.Value is MapPatch patch)
            {
                switch (patch.Kind)
                {
                    case MapKind.Paint: paint = paint.With(patch); break;
                    case MapKind.Biome: biome = biome.With(patch); break;
                    case MapKind.Area: area = area.With(patch); break;
                }
            }
        }

        var built = paint.IsEmpty && biome.IsEmpty && area.IsEmpty
            ? GroundMaps.Empty
            : new GroundMaps(paint, biome, area);
        return view with { Snapshot = view.Snapshot with { MapPatches = built } };
    }
}
