using System.Buffers.Binary;

namespace Meitou.Networking.VNext;

/// <summary>
/// A single view's bounded packet history. References address immutable, fully reconstructed records, never other deltas.
/// </summary>
internal sealed class MotionHistory(bool receiving = false)
{
    /// <summary>
    /// Maximum sender window. The receiver keeps one extra window for packets overtaken in flight.
    /// </summary>
    internal const int Capacity = 128;

    /// <summary>
    /// Packet numbers are consecutive within the view, including holes from canceled captures.
    /// </summary>
    readonly MotionDatagram?[] _packets = new MotionDatagram[receiving ? 2 * Capacity : Capacity];

    /// <summary>
    /// Highest retained sequence, including out-of-order arrivals.
    /// </summary>
    ulong _latest;

    /// <summary>
    /// A new view may reuse packet numbers but never old slots.
    /// </summary>
    internal void Clear()
    {
        Array.Clear(_packets);
        _latest = 0;
    }

    /// <summary>
    /// Returns only the exact requested packet.
    /// </summary>
    internal MotionDatagram? Find(ulong sequence)
    {
        if (Expired(sequence)) return null;
        var packet = _packets[sequence % (ulong)_packets.Length];
        return packet?.Header.PacketSequence == sequence ? packet : null;
    }

    /// <summary>
    /// A sequence gap also consumes history slots, even when the packets in the gap were lost.
    /// </summary>
    bool Expired(ulong sequence) => _latest >= sequence && _latest - sequence >= (ulong)_packets.Length;

    /// <summary>
    /// Never let an old arrival evict a newer reference.
    /// </summary>
    internal bool Store(MotionDatagram packet)
    {
        ulong sequence = packet.Header.PacketSequence;
        if (Expired(sequence)) return false;
        if (sequence <= _latest && Find(sequence) is { } prior)
        {
            ValidateDuplicate(prior, packet);
            return true;
        }

        _latest = Math.Max(_latest, sequence);
        _packets[sequence % (ulong)_packets.Length] = packet;
        return true;
    }

    /// <summary>
    /// A packet sequence must always identify the same slot table, even after a newer root supersedes it in the replica.
    /// </summary>
    static void ValidateDuplicate(MotionDatagram prior, MotionDatagram packet)
    {
        if (prior.Header != packet.Header || prior.Records.Count != packet.Records.Count)
            throw new InvalidDataException("Conflicting motion packet identity.");
        for (int i = 0; i < prior.Records.Count; i++)
            if (!MotionDatagramCodec.SamePayload(prior.Records[i], packet.Records[i]))
                throw new InvalidDataException("Conflicting motion packet slot.");
    }
}

/// <summary>
/// Decodes one view's motion lane. Acknowledgements cover only decoded packets, independently of lifecycle checkpoint progress.
/// </summary>
public sealed class MotionReceiver(ulong session, ulong view)
{
    /// <summary>
    /// History belongs to this session and view only.
    /// </summary>
    readonly MotionHistory _history = new(receiving: true);

    /// <summary>
    /// Bit zero names the highest pending packet. A hole is never acknowledged implicitly.
    /// </summary>
    ulong _highest, _received;

    /// <summary>
    /// An old epoch or a delayed delta whose basis has already rotated out cannot update the replica or establish a basis.
    /// </summary>
    public MotionDatagram? Decode(ReadOnlyMemory<byte> payload)
    {
        var packet = Read(payload);
        if (packet is not null) Retain(packet);
        return packet;
    }

    /// <summary>
    /// A datagram may precede its reliable declaration. Suppress feedback until the replica actually retains every root.
    /// </summary>
    public bool Apply(GameStateReplica replica, ReadOnlyMemory<byte> payload)
    {
        var packet = Read(payload);
        if (packet is null) return false;
        bool changed = replica.ApplyMotion(packet);
        if (replica.HoldsMotionRoots(packet)) Retain(packet);
        return changed;
    }

    /// <summary>
    /// Resolve a packet only within this receiver's authenticated epoch.
    /// </summary>
    MotionDatagram? Read(ReadOnlyMemory<byte> payload)
    {
        var packet = MotionDeltaCodec.IsDelta(payload.Span)
            ? MotionDeltaCodec.Decode(payload, session, view, _history)
            : MotionDatagramCodec.Decode(payload.Span);
        if (packet is null || packet.Header.SessionEpoch != session || packet.Header.ViewEpoch != view) return null;
        return packet;
    }

    /// <summary>
    /// Advance the selective feedback window only for retained packets.
    /// </summary>
    void Retain(MotionDatagram packet)
    {
        if (!_history.Store(packet)) return;
        ulong sequence = packet.Header.PacketSequence;
        if (sequence > _highest)
        {
            ulong shift = sequence - _highest;
            _received = shift < 64 ? _received << (int)shift : 0;
            _highest = sequence;
        }
        if (_highest - sequence < 64) _received |= 1UL << (int)(_highest - sequence);
    }

    /// <summary>
    /// Coalesces a burst on the existing control flush. The authenticated control header supplies both epochs.
    /// </summary>
    public void Flush(Func<WireFrame, bool> submit)
    {
        if (_received == 0) return;
        byte[] payload = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(payload, _highest);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(8), _received);
        if (submit(new(WireMessage.MotionAck, payload) { SessionEpoch = session, ViewEpoch = view }))
            _highest = _received = 0;
    }
}
