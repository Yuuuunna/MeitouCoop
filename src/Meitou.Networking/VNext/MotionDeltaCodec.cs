using System.Buffers.Binary;
using System.Numerics;

namespace Meitou.Networking.VNext;

/// <summary>
/// Lossless motion deltas. Each root identifies a positively acknowledged packet and slot, or carries a complete absolute record.
/// </summary>
internal static class MotionDeltaCodec
{
    /// <summary>
    /// A sender-side index into the same packet history the receiver holds.
    /// </summary>
    internal readonly record struct Basis(ulong Sequence, byte Slot);

    /// <summary>
    /// The wire prefix is distinct from MTN2, MTBP and MBCF.
    /// </summary>
    internal static bool IsDelta(ReadOnlySpan<byte> bytes) => bytes.StartsWith("MTD1"u8);

    /// <summary>
    /// The predictor follows the authority's position difference and simulation step, including its floating-point operation order.
    /// </summary>
    internal static Vector3 Velocity(Vector3 position, Vector3 previous, ulong ticks, float step) =>
        ticks == 0 ? Vector3.Zero : (position - previous) / (ticks * step);

    /// <summary>
    /// Writes up to 32 records. A null result requests the independent encoding when no basis is usable or the delta exceeds the MTU.
    /// </summary>
    internal static byte[]? Encode(MotionDatagram packet, ReadOnlySpan<Basis> bases, MotionHistory history, float step)
    {
        var header = packet.Header;
        using var stream = new MemoryStream(MotionDatagramCodec.MaximumDatagramBytes);
        using var writer = new BinaryWriter(stream);
        writer.Write("MTD1"u8);
        writer.Write(header.SessionEpoch);
        writer.Write(header.ViewEpoch);
        writer.Write(header.PacketSequence);
        writer.Write(header.ServerTick);
        writer.Write(header.AuthorityPublication);
        writer.Write(step);
        writer.Write((byte)bases.Length);

        // Adjacent roots commonly share the same base packet, slot offset and mask. Write their descriptor just once.
        int mapOffset = (int)stream.Position;
        writer.Write(0u);
        uint descriptors = 0, last = 0;
        Span<byte> absolute = stackalloc byte[MotionDatagramCodec.RecordBytes];
        Span<int> fields = stackalloc int[10];
        for (int i = 0; i < bases.Length; i++)
        {
            ulong age = header.PacketSequence - bases[i].Sequence;
            var previous = age < MotionHistory.Capacity ? history.Find(bases[i].Sequence) : null;
            uint descriptor = 0;
            if (previous is not null)
            {
                var before = previous.Records[bases[i].Slot];
                int mask = Residuals(before, packet.Records[i], header.ServerTick - previous.Header.ServerTick, step, fields);
                descriptor = (uint)age << 24 | (uint)(bases[i].Slot ^ i) << 16 | (uint)mask;
            }
            if (descriptor != last)
            {
                descriptors |= 1u << i;
                writer.Write(descriptor);
                last = descriptor;
            }
            if (previous is null)
            {
                MotionDatagramCodec.WriteRecord(absolute, packet.Records[i]);
                writer.Write(absolute);
                continue;
            }
            foreach (int field in fields)
                if (field != 0) writer.Write7BitEncodedInt(unchecked((int)ZigZag(field)));
        }
        if (descriptors == 0 || stream.Length > MotionDatagramCodec.MaximumDatagramBytes) return null;
        BinaryPrimitives.WriteUInt32LittleEndian(stream.GetBuffer().AsSpan(mapOffset), descriptors);
        return stream.ToArray();
    }

    /// <summary>
    /// Bits 0..9 select position XYZ, yaw, draw yaw, flags, revision and velocity XYZ. Bit 10 selects the yaw predictor.
    /// Bits 11..13 select velocity prediction per axis. All residuals are differences of IEEE bits modulo 2^32.
    /// </summary>
    static int Residuals(MotionRecord before, MotionRecord current, ulong ticks, float step, Span<int> fields)
    {
        var velocity = Velocity(current.Position, before.Position, ticks, step);
        fields[0] = Difference(current.Position.X, before.Position.X);
        fields[1] = Difference(current.Position.Y, before.Position.Y);
        fields[2] = Difference(current.Position.Z, before.Position.Z);
        fields[3] = Difference(current.Yaw, before.Yaw);
        fields[4] = Difference(current.DrawYaw, before.DrawYaw);
        fields[5] = (int)(current.Flags ^ before.Flags);
        fields[6] = unchecked((int)(current.Revision - before.Revision - 1));
        int mask = 0;
        if (fields[4] != 0 && fields[4] == fields[3])
        {
            mask |= 1 << 10;
            fields[4] = 0;
        }

        for (int axis = 0; axis < 3; axis++)
        {
            int direct = Difference(current.Velocity[axis], before.Velocity[axis]);
            int predicted = Difference(current.Velocity[axis], velocity[axis]);
            bool predict = ZigZag(predicted) < ZigZag(direct);
            if (predict) mask |= 1 << (11 + axis);
            fields[7 + axis] = predict ? predicted : direct;
        }

        for (int i = 0; i < fields.Length; i++)
            if (fields[i] != 0) mask |= 1 << i;
        return mask;
    }

    /// <summary>
    /// Small differences of either sign use short unsigned varints.
    /// </summary>
    static uint ZigZag(int value) => unchecked((uint)((value << 1) ^ (value >> 31)));

    /// <summary>
    /// Preserves signed zero, yaw wrap and NaN payloads without rounding.
    /// </summary>
    static int Difference(float value, float basis) =>
        unchecked(BitConverter.SingleToInt32Bits(value) - BitConverter.SingleToInt32Bits(basis));

    /// <summary>
    /// Inverse of Difference.
    /// </summary>
    static float Restore(float basis, int delta) =>
        BitConverter.Int32BitsToSingle(unchecked(BitConverter.SingleToInt32Bits(basis) + delta));

    /// <summary>
    /// Validates every reconstructed record before publishing any of them to the receiver history.
    /// </summary>
    internal static MotionDatagram? Decode(ReadOnlyMemory<byte> payload, ulong session, ulong view, MotionHistory history)
    {
        try
        {
            return ReadPacket(payload, session, view, history);
        }
        catch (Exception error) when (error is EndOfStreamException or FormatException)
        {
            throw new InvalidDataException("Malformed motion delta.", error);
        }
    }

    /// <summary>
    /// Reads one bounded delta and resolves only exact history slots in this view.
    /// </summary>
    static MotionDatagram? ReadPacket(ReadOnlyMemory<byte> payload, ulong session, ulong view, MotionHistory history)
    {
        if (payload.Length is < 53 or > MotionDatagramCodec.MaximumDatagramBytes)
            throw new InvalidDataException("Invalid motion delta length.");
        using var stream = new MemoryStream(payload[4..].ToArray(), writable: false);
        using var reader = new BinaryReader(stream);
        var header = new MotionHeader(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64());
        MotionDatagramCodec.ValidateHeader(header);
        if (header.SessionEpoch != session || header.ViewEpoch != view) return null;
        float step = reader.ReadSingle();
        int count = reader.ReadByte();
        if (!(step > 0 && float.IsFinite(step)) || count is 0 or > MotionPayloadCompression.MaximumRecords)
            throw new InvalidDataException("Invalid motion delta clock or count.");

        uint descriptors = reader.ReadUInt32(), descriptor = 0;
        if (descriptors == 0 || (descriptors >> (count - 1)) > 1) throw new InvalidDataException("Invalid motion descriptor map.");
        var records = new MotionRecord[count];
        for (int i = 0; i < count; i++)
        {
            if ((descriptors & (1u << i)) != 0) descriptor = reader.ReadUInt32();
            int age = (int)(descriptor >> 24);
            if (descriptor == 0)
            {
                var bytes = reader.ReadBytes(MotionDatagramCodec.RecordBytes);
                if (bytes.Length != MotionDatagramCodec.RecordBytes) throw new InvalidDataException("Truncated absolute root.");
                records[i] = MotionDatagramCodec.ReadRecord(bytes);
                continue;
            }
            if (age is 0 or >= MotionHistory.Capacity || (ulong)age >= header.PacketSequence)
                throw new InvalidDataException("Invalid motion basis age.");
            var previous = history.Find(header.PacketSequence - (ulong)age);
            if (previous is null) return null;
            int slot = (byte)(descriptor >> 16) ^ i;
            if (slot >= previous.Records.Count || previous.Header.ServerTick > header.ServerTick)
                throw new InvalidDataException("Invalid motion basis slot or tick.");
            records[i] = ReadDelta(reader, (ushort)descriptor, previous.Records[slot], header.ServerTick - previous.Header.ServerTick, step);
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing motion delta bytes.");
        MotionDatagramCodec.ValidateRecords(records);
        return new(header, records);
    }

    /// <summary>
    /// Only zero residuals omit a field. Missing velocity axes use the exact predictor selected by the sender.
    /// </summary>
    static MotionRecord ReadDelta(BinaryReader reader, int mask, MotionRecord before, ulong ticks, float step)
    {
        if ((mask & 0xc000) != 0 || (mask & 0x410) == 0x410) throw new InvalidDataException("Invalid motion delta fields.");
        Span<int> fields = stackalloc int[10];
        fields.Clear();
        for (int i = 0; i < fields.Length; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            uint value = unchecked((uint)reader.Read7BitEncodedInt());
            fields[i] = (int)(value >> 1) ^ -(int)(value & 1);
        }

        Vector3 position = new(Restore(before.Position.X, fields[0]), Restore(before.Position.Y, fields[1]), Restore(before.Position.Z, fields[2]));
        var velocity = Velocity(position, before.Position, ticks, step);
        for (int axis = 0; axis < 3; axis++)
        {
            float basis = (mask & (1 << (11 + axis))) != 0 ? velocity[axis] : before.Velocity[axis];
            velocity[axis] = Restore(basis, fields[7 + axis]);
        }

        uint revision = unchecked(before.Revision + 1 + (uint)fields[6]);
        if (revision < before.Revision || (uint)fields[5] > ushort.MaxValue) throw new InvalidDataException("Invalid motion revision or flags.");
        var result = new MotionRecord(before.EntityId, before.InterestGeneration, revision, position, velocity, Restore(before.Yaw, fields[3]),
            before.Flags ^ (MotionFlags)fields[5], Restore(before.DrawYaw, (mask & (1 << 10)) != 0 ? fields[3] : fields[4]));
        MotionDatagramCodec.ValidateDuplicate(before, result);
        return result;
    }
}
