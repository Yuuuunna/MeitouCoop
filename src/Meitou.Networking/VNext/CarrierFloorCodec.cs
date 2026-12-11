using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Carriers;

namespace Meitou.Networking.VNext;

/// <summary>
/// Compact exact binary wire encoding and keyed collection adapter for authoritative <see cref="CarrierFloor"/> entries.
/// </summary>
internal static class CarrierFloorCodec
{
    /// <summary>
    /// Wire format version.
    /// </summary>
    const byte Version = 1;

    /// <summary>
    /// Maximum rectangles or mount nodes per floor.
    /// </summary>
    public const int MaximumElements = 256;

    /// <summary>
    /// Maximum encoded byte length of one floor entry.
    /// </summary>
    const int MaximumBytes = 10 + 28 + 4 + MaximumElements * 16 + MaximumElements * 20;

    /// <summary>
    /// Encodes one <see cref="CarrierFloor"/> into exact IEEE float32 binary bytes.
    /// </summary>
    public static byte[] Encode(CarrierFloor floor)
    {
        Validate(floor);
        using var stream = new BoundedBuffer(MaximumBytes);
        using var writer = new BinaryWriter(stream);
        writer.Write(Version);
        writer.Write((byte)(floor.Closed ? 1 : 0));
        writer.Write(floor.Carrier.Owner);
        writer.Write(floor.Carrier.Number);
        WriteVector3(writer, floor.Position);
        WriteQuaternion(writer, floor.Rotation);
        writer.Write(floor.Height);
        writer.Write((ushort)floor.Areas.Count);
        foreach (var area in floor.Areas)
        {
            writer.Write(area.Min.X);
            writer.Write(area.Min.Y);
            writer.Write(area.Max.X);
            writer.Write(area.Max.Y);
        }
        writer.Write((ushort)floor.Nodes.Count);
        foreach (var node in floor.Nodes)
        {
            writer.Write(node.NodeType);
            WriteVector3(writer, node.Position);
            writer.Write(node.Yaw);
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Decodes one <see cref="CarrierFloor"/> and validates every bound and float value.
    /// </summary>
    public static CarrierFloor Decode(byte[] bytes)
    {
        if (bytes.Length < 42 || bytes.Length > MaximumBytes || bytes[0] != Version || (bytes[1] & ~1) != 0)
            throw new InvalidDataException("Invalid carrier floor header.");

        using var stream = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(stream);
        try
        {
            _ = reader.ReadByte();
            bool closed = reader.ReadByte() == 1;
            uint owner = reader.ReadUInt32();
            int number = reader.ReadInt32();
            var position = ReadVector3(reader);
            var rotation = ReadQuaternion(reader);
            float height = reader.ReadSingle();
            int areaCount = reader.ReadUInt16();
            if (areaCount > MaximumElements || stream.Length - stream.Position < areaCount * 16 + 2)
                throw new InvalidDataException("Invalid carrier floor area count.");
            var areas = new FloorArea[areaCount];
            for (int i = 0; i < areaCount; i++)
            {
                var min = new Vector2(reader.ReadSingle(), reader.ReadSingle());
                var max = new Vector2(reader.ReadSingle(), reader.ReadSingle());
                areas[i] = new FloorArea(min, max);
            }
            int nodeCount = reader.ReadUInt16();
            if (nodeCount > MaximumElements || stream.Length - stream.Position != nodeCount * 20)
                throw new InvalidDataException("Invalid carrier floor node count.");
            var nodes = nodeCount == 0 ? [] : new FloorNode[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                int nodeType = reader.ReadInt32();
                var nodePos = ReadVector3(reader);
                float yaw = reader.ReadSingle();
                nodes[i] = new FloorNode(nodeType, nodePos, yaw);
            }
            var floor = new CarrierFloor(new CarrierId(owner, number), position, rotation, height, areas)
            {
                Closed = closed,
                Nodes = nodes,
            };
            Validate(floor);
            return floor;
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("Truncated carrier floor.", error);
        }
    }

    /// <summary>
    /// Suppresses sub-millimeter solver jitter on a parked carrier floor while keeping exact spawns and real motion.
    /// </summary>
    public static bool NearlySame(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current)
    {
        if (previous.SequenceEqual(current)) return true;
        if (previous.Length != current.Length || previous.Length < 44) return false;
        // Bytes 0..9 (Version, Closed, Owner, Number) and 42..end (Areas & Nodes) must match bit-for-bit.
        if (!previous[..10].SequenceEqual(current[..10]) || !previous[42..].SequenceEqual(current[42..])) return false;

        var oldPos = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(10, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(14, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(18, 4)));
        var curPos = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(10, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(14, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(18, 4)));
        if (Vector3.DistanceSquared(oldPos, curPos) > 1e-6f) return false;

        var oldRot = new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(22, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(26, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(30, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(34, 4)));
        var curRot = new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(22, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(26, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(30, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(current.Slice(34, 4)));
        if (!GameComponentEquivalence.SameQuaternion(oldRot, curRot)) return false;

        float oldHeight = BinaryPrimitives.ReadSingleLittleEndian(previous.Slice(38, 4));
        float curHeight = BinaryPrimitives.ReadSingleLittleEndian(current.Slice(38, 4));
        return MathF.Abs(oldHeight - curHeight) <= 1e-4f;
    }

    /// <summary>
    /// Validates semantic invariants of a <see cref="CarrierFloor"/>.
    /// </summary>
    public static void Validate(CarrierFloor? floor)
    {
        if (floor is null || floor.Carrier.IsNone || !Finite(floor.Position) || !Finite(floor.Rotation)
            || floor.Rotation.LengthSquared() <= 1e-8f || !float.IsFinite(floor.Height)
            || floor.Areas is null || floor.Areas.Count > MaximumElements
            || floor.Nodes is null || floor.Nodes.Count > MaximumElements)
            throw new InvalidDataException("Invalid carrier floor.");
        foreach (var area in floor.Areas)
        {
            if (!float.IsFinite(area.Min.X) || !float.IsFinite(area.Min.Y) || !float.IsFinite(area.Max.X) || !float.IsFinite(area.Max.Y)
                || area.Min.X > area.Max.X || area.Min.Y > area.Max.Y)
                throw new InvalidDataException("Invalid carrier floor area.");
        }
        foreach (var node in floor.Nodes)
        {
            if (!Finite(node.Position) || !float.IsFinite(node.Yaw))
                throw new InvalidDataException("Invalid carrier floor node.");
        }
    }

    static void WriteVector3(BinaryWriter writer, Vector3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }

    static Vector3 ReadVector3(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    static void WriteQuaternion(BinaryWriter writer, Quaternion q)
    {
        writer.Write(q.X);
        writer.Write(q.Y);
        writer.Write(q.Z);
        writer.Write(q.W);
    }

    static Quaternion ReadQuaternion(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    static bool Finite(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);
}

/// <summary>
/// Keyed collection schema for <see cref="WorldSnapshot.CarrierFloors"/> (field 1077), supporting multi-deck carriers.
/// </summary>
internal sealed class CarrierFloorCollection : IGameCollection
{
    /// <inheritdoc/>
    public ushort Id => 1077;

    /// <inheritdoc/>
    public (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items) Capture(
        WorldViewCodec codec, PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous, Action<string, ZoneCoordinate>? locate)
    {
        var floors = view.Snapshot.CarrierFloors;
        if (floors.Count > 65536) throw new InvalidDataException("Collection exceeds record bound.");

        var counts = new Dictionary<CarrierId, int>();
        var keys = new string[floors.Count];
        var entries = new (string Key, byte[] Value)[floors.Count];
        for (int i = 0; i < floors.Count; i++)
        {
            var floor = floors[i];
            CarrierFloorCodec.Validate(floor);
            int index = counts.GetValueOrDefault(floor.Carrier);
            counts[floor.Carrier] = index + 1;
            string key = string.Create(CultureInfo.InvariantCulture, $"{floor.Carrier.Owner}:{floor.Carrier.Number}:{index}");
            GameCollectionSchema.ValidateKey(key);
            byte[] encoded = CarrierFloorCodec.Encode(floor);
            if (previous is not null && previous.TryGetValue(key, out var old) && CarrierFloorCodec.NearlySame(old, encoded))
                encoded = old;
            keys[i] = key;
            entries[i] = (key, encoded);
            locate?.Invoke(key, WorldLayout.ZoneOf(floor.Position.X, floor.Position.Z));
        }
        return (new(true, true, keys), entries);
    }

    /// <inheritdoc/>
    public object Decode(WorldViewCodec codec, string expectedKey, byte[] value)
    {
        var floor = CarrierFloorCodec.Decode(value);
        string prefix = string.Create(CultureInfo.InvariantCulture, $"{floor.Carrier.Owner}:{floor.Carrier.Number}:");
        if (!expectedKey.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(expectedKey.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal)
            || ordinal < 0 || ordinal.ToString(CultureInfo.InvariantCulture) != expectedKey[prefix.Length..])
            throw new InvalidDataException("Carrier floor key does not match its carrier identity.");
        return floor;
    }

    /// <inheritdoc/>
    public PlayerWorldView Build(PlayerWorldView view, GameCollectionState state) => view with
    {
        Snapshot = view.Snapshot with
        {
            CarrierFloors = state.Manifest.Keys
                .Where(k => state.Items.TryGetValue(k, out var item) && item.Value is not null)
                .Select(k => (CarrierFloor)state.Items[k].Value!)
                .ToArray()
        }
    };
}
