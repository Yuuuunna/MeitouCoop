namespace Meitou.Networking.VNext;
public enum ScheduledLane
{
    Control,
    Lifecycle,
    State,
    Bulk
}

public enum ScheduleOutcome
{
    Queued,
    Coalesced,
    Busy,
    ReduceSubscription,
    CloseSlowPeer
}

public sealed record ScheduledSend(ulong Reservation, ulong Peer, ScheduledLane Lane, ulong Key, byte[] Payload)
{
    /// <summary>
    /// The exact roots behind an admitted motion payload for latency and zone diagnostics.
    /// </summary>
    internal MotionDatagram? Motion { get; init; }
}
/// <summary>
/// Single-owner deterministic queue admission, state coalescing and native send reservation tracking.
/// Does not artificially rate-limit or throttle application traffic.
/// </summary>
public sealed class BandwidthScheduler
{
    public const int MaximumStateKeys = 4096;
    public const int MaximumReliableQueuedItems = 256;
    public const int MaximumQueuedBytes = 256 * 1024;
    public const int MaximumOutstandingSends = 64;
    public const int MaximumLaneOutstandingSends = 24;
    readonly Func<TimeSpan> _now;
    readonly SortedDictionary<ulong, Peer> _peers = new();
    readonly Dictionary<ulong, ScheduledSend> _reservations = new();
    TimeSpan _last;
    ulong _nextReservation = 1;
    ulong _cursor;
    readonly int _stateLimit;
    public BandwidthScheduler(Func<TimeSpan> monotonicNow, int stateLimit = MaximumLaneOutstandingSends)
    {
        if (stateLimit is < 1 or > MaximumLaneOutstandingSends) throw new ArgumentOutOfRangeException(nameof(stateLimit));
        _stateLimit = stateLimit;
        ArgumentNullException.ThrowIfNull(monotonicNow);
        _now = monotonicNow;
        _last = _now();
    }

    sealed class Peer
    {
        public readonly LinkedList<Work>[] Queues = [new(), new(), new(), new()];
        public readonly int[] Bytes = new int[4];
        public readonly Dictionary<ulong, LinkedListNode<Work>> State = [];
        public LinkedList<Work> Motion => Queues[(int)ScheduledLane.State];

        public Work Remove(LinkedListNode<Work> node)
        {
            var work = node.Value;
            Queues[(int)work.Lane].Remove(node);
            Bytes[(int)work.Lane] -= work.MaximumBytes;
            if (work.Lane == ScheduledLane.State) State.Remove(work.Key);
            return work;
        }

        public void ClearMotion()
        {
            Motion.Clear();
            State.Clear();
            Bytes[(int)ScheduledLane.State] = 0;
        }

        public int Outstanding;
        public readonly int[] OutstandingByLane = new int[4];
    }

    sealed record Work(ScheduledLane Lane, ulong Key, int MaximumBytes, Func<byte[]> Serialize, TimeSpan Created, MotionDatagram? Motion);
    public void RegisterPeer(ulong peer)
    {
        Advance();
        if (peer == 0 || !_peers.TryAdd(peer, new()))
            throw new ArgumentException("Peer must be unique and nonzero.", nameof(peer));
    }

    public void RemovePeer(ulong peer)
    {
        if (_peers.TryGetValue(peer, out var state) && state.Outstanding != 0)
            throw new InvalidOperationException("Complete outstanding sends before removing a peer.");
        _peers.Remove(peer);
    }

    /// <summary>
    /// Releases all unsent closures on withdrawal. Already admitted native buffers remain
    /// accounted until completion. This is not a cross-lane transport or authorization fence.
    /// </summary>
    public void DiscardPending(ulong peer)
    {
        var state = _peers[peer];
        foreach (var queue in state.Queues) queue.Clear();
        state.State.Clear();
        Array.Clear(state.Bytes);
    }
    /// <summary>
    /// Discards one unsent state key; admitted buffers and other lanes are unchanged.
    /// </summary>
    public bool CancelState(ulong peer, ulong key)
    {
        var state = _peers[peer];
        if (!state.State.TryGetValue(key, out var node)) return false;
        state.Remove(node);
        return true;
    }
    /// <summary>
    /// State key is an opaque collision-free entity/component/generation identity assigned by the caller.
    /// Descriptor counts and declared payload bytes are bounded independently. Callers must bound
    /// serializer capture storage; arbitrary delegate captures are not covered by these limits.
    /// </summary>
    public ScheduleOutcome Enqueue(ulong peer, ScheduledLane lane, ulong key, int maximumApplicationBytes, Func<byte[]> serialize) =>
        Enqueue(peer, lane, key, maximumApplicationBytes, serialize, null);

    /// <summary>
    /// Retains the packet alongside its encoded bytes so send observers never decode against a moving baseline.
    /// </summary>
    internal ScheduleOutcome Enqueue(ulong peer, ScheduledLane lane, ulong key, int maximumApplicationBytes, Func<byte[]> serialize, MotionDatagram? motion)
    {
        Advance();
        ArgumentNullException.ThrowIfNull(serialize);
        if (!Enum.IsDefined(lane))
            throw new ArgumentOutOfRangeException(nameof(lane));
        int limit = lane switch
        {
            ScheduledLane.Control => 16 * 1024,
            ScheduledLane.State => 1150,
            _ => 64 * 1024
        };
        if (maximumApplicationBytes <= 0 || maximumApplicationBytes > limit)
            throw new ArgumentOutOfRangeException(nameof(maximumApplicationBytes));
        var state = _peers[peer];
        Expire(state);
        bool replaced = lane == ScheduledLane.State && CancelState(peer, key);
        int index = (int)lane;
        var queue = state.Queues[index];
        int capacity = lane switch { ScheduledLane.Control => 64, ScheduledLane.State => MaximumStateKeys, _ => MaximumReliableQueuedItems };
        if (queue.Count >= capacity || state.Bytes[index] + maximumApplicationBytes > MaximumQueuedBytes)
        {
            if (lane != ScheduledLane.State) return lane == ScheduledLane.Lifecycle ? ScheduleOutcome.CloseSlowPeer : ScheduleOutcome.Busy;
            state.ClearMotion();
            return ScheduleOutcome.ReduceSubscription;
        }
        var node = queue.AddLast(new Work(lane, key, maximumApplicationBytes, serialize, _last, motion));
        state.Bytes[index] += maximumApplicationBytes;
        if (lane == ScheduledLane.State) state.State.Add(key, node);
        return replaced ? ScheduleOutcome.Coalesced : ScheduleOutcome.Queued;
    }

    LinkedListNode<Work>? Next(Peer peer)
    {
        if (peer.Outstanding >= MaximumOutstandingSends) return null;
        if (peer.Queues[0].First is { } control) return control;
        if (peer.Outstanding >= MaximumOutstandingSends - 16) return null;
        for (int i = 1; i < peer.Queues.Length; i++)
        {
            int limit = i == (int)ScheduledLane.State ? _stateLimit : MaximumLaneOutstandingSends;
            if (peer.OutstandingByLane[i] < limit && peer.Queues[i].First is { } node) return node;
        }
        return null;
    }

    public bool TryAdmit(out ScheduledSend? send)
    {
        Advance();
        send = null;
        foreach (ulong id in _peers.Keys.Where(id => id > _cursor).Concat(_peers.Keys.Where(id => id <= _cursor)))
        {
            var peer = _peers[id];
            Expire(peer);
            var node = Next(peer);
            if (node is null) continue;
            if (_nextReservation == ulong.MaxValue)
                throw new InvalidOperationException("Reservation IDs exhausted.");
            var work = peer.Remove(node);
            byte[] payload = work.Serialize() ?? throw new InvalidDataException("Serializer returned null.");
            if (payload.Length > work.MaximumBytes)
                throw new InvalidDataException("Serializer exceeded admitted size.");
            send = new(_nextReservation++, id, work.Lane, work.Key, payload) { Motion = work.Motion };
            _reservations.Add(send.Reservation, send);
            peer.Outstanding++;
            peer.OutstandingByLane[(int)work.Lane]++;
            _cursor = id;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Releases native submission ownership.
    /// </summary>
    public void CompleteSend(ScheduledSend send)
    {
        ArgumentNullException.ThrowIfNull(send);
        if (!_reservations.TryGetValue(send.Reservation, out var admitted) || !ReferenceEquals(send, admitted))
            throw new InvalidOperationException("Unknown or already completed reservation.");
        _reservations.Remove(send.Reservation);
        _peers[send.Peer].Outstanding--;
        _peers[send.Peer].OutstandingByLane[(int)send.Lane]--;
    }

    public (int Keys, int Bytes) PendingState(ulong peer)
    {
        Advance();
        var state = _peers[peer];
        Expire(state);
        return (state.State.Count, state.Bytes[(int)ScheduledLane.State]);
    }

    void Advance()
    {
        TimeSpan current = _now();
        if (current < _last)
            throw new InvalidOperationException("Monotonic clock moved backwards.");
        _last = current;
    }

    void Expire(Peer peer)
    {
        while (peer.Motion.First is { } node && _last - node.Value.Created >= TimeSpan.FromMilliseconds(100))
            peer.Remove(node);
    }
}