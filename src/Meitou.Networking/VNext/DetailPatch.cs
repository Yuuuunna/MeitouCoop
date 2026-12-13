using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Meitou.Networking.VNext;

/// <summary>
/// Changed JSON values within the last complete character panel. Patches never reference another patch.
/// </summary>
internal static class DetailPatch
{
    /// <summary>
    /// Presence marker 2, expanded JSON length and the digest of the complete target JSON.
    /// </summary>
    const int HeaderBytes = 1 + sizeof(int) + SHA256.HashSizeInBytes;

    /// <summary>
    /// Health parts, HUD and character inventory share the same nullable field wrapper.
    /// </summary>
    internal static bool Supports(ushort field) => field is 2040 or 2070 or 2071;

    /// <summary>
    /// Do not retain a dictionary and basis for every NPC's empty health list or absent personal panels.
    /// </summary>
    internal static bool CanAnchor(byte[] value) => value.Length > HeaderBytes && value[0] == 1;

    /// <summary>
    /// Checks the expanded charge before staging, allocating or applying the patch.
    /// </summary>
    internal static int ExpandedSize(ReadOnlySpan<byte> patch)
    {
        if (patch.Length <= HeaderBytes) throw new InvalidDataException("Truncated panel patch.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(patch[1..]);
        if (length < patch.Length || length >= WorldViewCodec.MaximumBytes) throw new InvalidDataException("Invalid panel patch size.");
        return length + 1;
    }

    /// <summary>
    /// Match the tokens of the two canonical JSON documents. Equal ranges cost only a skip count. A change of shape
    /// splices the remaining unequal range, preserving a common suffix such as the items following an insertion.
    /// </summary>
    internal static byte[] Encode(byte[] basis, byte[] full)
    {
        if (!CanAnchor(full)) return full;
        var source = JsonComponentCompression.Json(basis.AsSpan(1));
        var target = JsonComponentCompression.Json(full.AsSpan(1));
        int limit = Math.Min(full.Length, target.Length);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        buffer.Position = HeaderBytes;
        var a = new Utf8JsonReader(source);
        var b = new Utf8JsonReader(target);
        int left = 0, right = 0, copied = 0;
        while (a.Read() && b.Read() && a.TokenType == b.TokenType)
        {
            int end = (int)a.BytesConsumed, next = (int)b.BytesConsumed;
            Splice(writer, source[left..end], target[right..next], ref copied);
            if (buffer.Position >= limit) return full;
            left = end;
            right = next;
        }

        Splice(writer, source[left..], target[right..], ref copied);
        if (buffer.Length <= HeaderBytes || buffer.Length >= limit) return full;
        var bytes = buffer.ToArray();
        bytes[0] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), target.Length);
        SHA256.HashData(target, bytes.AsSpan(5, SHA256.HashSizeInBytes));
        return bytes;
    }

    /// <summary>
    /// Each edit copies a run from the basis, skips removed bytes, then inserts literal bytes from the new value.
    /// </summary>
    static void Splice(BinaryWriter writer, ReadOnlySpan<byte> source, ReadOnlySpan<byte> target, ref int copied)
    {
        int same = source.CommonPrefixLength(target);
        copied += same;
        source = source[same..];
        target = target[same..];
        if (source.IsEmpty && target.IsEmpty) return;

        int tail = 0;
        int common = Math.Min(source.Length, target.Length);
        while (tail < common && source[^(tail + 1)] == target[^(tail + 1)]) tail++;
        writer.Write7BitEncodedInt(copied);
        writer.Write7BitEncodedInt(source.Length - tail);
        writer.Write7BitEncodedInt(target.Length - tail);
        writer.Write(target[..^tail]);
        copied = tail;
    }

    /// <summary>
    /// Restores the ordinary presence-wrapped JSON field before the existing schema and content checks.
    /// </summary>
    internal static byte[] Apply(byte[] basis, byte[] patch)
    {
        var result = new byte[ExpandedSize(patch)];
        result[0] = 1;
        var target = result.AsSpan(1);
        var source = JsonComponentCompression.Json(basis.AsSpan(1));
        using var stream = new MemoryStream(patch, false) { Position = HeaderBytes };
        using var reader = new BinaryReader(stream);
        while (stream.Position < stream.Length)
        {
            int copy = reader.Read7BitEncodedInt(), remove = reader.Read7BitEncodedInt(), insert = reader.Read7BitEncodedInt();
            if ((uint)copy > Math.Min(source.Length, target.Length) || (uint)remove > source.Length - copy)
                throw new InvalidDataException("Panel patch reads outside its basis.");
            if ((uint)insert > target.Length - copy || insert > stream.Length - stream.Position || (insert | remove) == 0)
                throw new InvalidDataException("Invalid panel patch insertion.");
            source[..copy].CopyTo(target);
            source = source[(copy + remove)..];
            stream.ReadExactly(target.Slice(copy, insert));
            target = target[(copy + insert)..];
        }

        if (source.Length != target.Length) throw new InvalidDataException("Panel patch length mismatch.");
        source.CopyTo(target);
        if (!SHA256.HashData(result.AsSpan(1)).AsSpan().SequenceEqual(patch.AsSpan(5, SHA256.HashSizeInBytes)))
            throw new InvalidDataException("Panel patch digest mismatch.");
        return result;
    }
}
