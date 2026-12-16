using System.Buffers.Binary;
using System.Numerics;

namespace Meitou.Networking.VNext;

/// <summary>
/// Recipient relevance used to order due motion and retain its established refresh cadence.
/// </summary>
public enum MotionRelevance
{
    /// <summary>
    /// A character controlled by this recipient.
    /// </summary>
    Controlled,
    /// <summary>
    /// A character directly interacting with this recipient.
    /// </summary>
    Interactive,
    /// <summary>
    /// A nearby observer-visible character.
    /// </summary>
    Near,
    /// <summary>
    /// A distant observer-visible character.
    /// </summary>
    Far
}

/// <summary>
/// Whether an absolute motion capture was retained or needs subscription or checkpoint pressure relief.
/// </summary>
public enum MotionCaptureOutcome
{
    /// <summary>
    /// A newer record was retained.
    /// </summary>
    Accepted,
    /// <summary>
    /// The existing revision was validated and its relevance refreshed.
    /// </summary>
    Unchanged,
    /// <summary>
    /// The retained entity identity bound is full.
    /// </summary>
    ReduceSubscription,
    /// <summary>
    /// Reliable transitions must drain before another capture can be retained.
    /// </summary>
    CheckpointBackpressure
}

/// <summary>
/// The scheduling result for one coherent motion capture boundary.
/// </summary>
public enum MotionPumpOutcome
{
    /// <summary>
    /// No retained entity needs a refresh.
    /// </summary>
    Idle,
    /// <summary>
    /// All due records entered the scheduler within their overdue tolerance.
    /// </summary>
    Queued,
    /// <summary>
    /// Queue pressure or overdue records prevented the desired cadence.
    /// </summary>
    ReducedCadence
}

/// <summary>
/// One retained reliable transition with its original recipient epochs, capture tick and authority publication.
/// </summary>
public sealed record MotionCheckpoint(ulong Id, ulong SessionEpoch, ulong ViewEpoch, ulong CaptureTick, MotionRecord Record,
    ulong AuthorityPublication = 0);

/// <summary>
/// Single-owner, already-authorized absolute motion capture. No transport or authority decisions.
/// </summary>
public sealed class MotionReplicationProducer
{
    /// <summary>
    /// Maximum active entity identities and maximum pending checkpoints.
    /// </summary>
    public const int MaximumKeys = 4096;
    /// <summary>
    /// Maximum retained motion and checkpoint bytes.
    /// </summary>
    public const int MaximumRetainedBytes = 256 * 1024;
    /// <summary>
    /// Complete canonical records that always fit the wire MTU, also the fallback and worst-case scheduler-key capacity.
    /// </summary>
    const int Capacity = (MotionDatagramCodec.MaximumDatagramBytes - MotionDatagramCodec.HeaderBytes - 2) / (MotionDatagramCodec.RecordBytes + 2);
    /// <summary>
    /// The consecutive scheduler keys reserved by one producer for a complete retained motion capture.
    /// </summary>
    public const int MaximumBatches = (MaximumKeys + Capacity - 1) / Capacity;
    /// <summary>
    /// The caller-owned scheduler serializing queue admission.
    /// </summary>
    readonly BandwidthScheduler _scheduler;
    /// <summary>
    /// The recipient peer and first reserved state key.
    /// </summary>
    readonly ulong _peer, _schedulerKey;
    /// <summary>
    /// The monotonic capture and admission clock.
    /// </summary>
    readonly Func<TimeSpan> _now;
    /// <summary>
    /// Latest absolute records for currently observed entities.
    /// </summary>
    readonly Dictionary<ulong, Entry> _entries = new();
    /// <summary>
    /// Withdrawn generations that must not reenter the current view.
    /// </summary>
    readonly Dictionary<ulong, uint> _retired = new();
    /// <summary>
    /// Reliable transitions retained until explicitly acknowledged or withdrawn.
    /// </summary>
    readonly Dictionary<ulong, MotionCheckpoint> _checkpoints = new();
    /// <summary>
    /// Unsubmitted batches owned by this producer; each capture cancels them before replacing any referenced entry.
    /// </summary>
    readonly HashSet<ulong> _pendingBatches = [];
    /// <summary>
    /// Epoch identities and monotonic packet, checkpoint, ordering and capture counters.
    /// </summary>
    ulong _session, _view, _sequence = 1, _nextCheckpoint = 1, _order, _latestCaptureTick;
    /// <summary>
    /// Whether this epoch was initialized from its reliable baseline.
    /// </summary>
    bool _baselineSeeded;
    /// <summary>
    /// Immutable packet references retained separately from unsent state and reliable checkpoints.
    /// </summary>
    readonly MotionHistory _sent = new();

    /// <summary>
    /// Only newly captured or unconfirmed roots participate in scheduling. The entry owns its last admission and basis.
    /// </summary>
    readonly HashSet<Entry> _pendingRoots = [];

    /// <summary>
    /// Reserves MaximumBatches consecutive state keys beginning at schedulerKey; other producers must use a disjoint key range.
    /// </summary>
    public MotionReplicationProducer(BandwidthScheduler scheduler, ulong peer, ulong schedulerKey, ulong sessionEpoch, ulong viewEpoch,
        Func<TimeSpan> monotonicNow)
    {
        if (schedulerKey > ulong.MaxValue - (MaximumBatches - 1)) throw new ArgumentOutOfRangeException(nameof(schedulerKey));

        _scheduler = scheduler;
        _peer = peer;
        _schedulerKey = schedulerKey;
        _now = monotonicNow;
        BeginEpoch(sessionEpoch, viewEpoch);
    }

    /// <summary>
    /// The latest retained record and its last actual scheduler admission.
    /// </summary>
    sealed class Entry(MotionRecord record, MotionRelevance relevance, ulong order, TimeSpan capturedAt)
    {
        /// <summary>
        /// The current absolute capture.
        /// </summary>
        public MotionRecord Record = record;
        /// <summary>
        /// The first capture time, used until the first send.
        /// </summary>
        public readonly TimeSpan CapturedAt = capturedAt;
        /// <summary>
        /// Current recipient relevance.
        /// </summary>
        public MotionRelevance Relevance = relevance;
        /// <summary>
        /// Last scheduler admission time, or the unsent sentinel.
        /// </summary>
        public TimeSpan LastSent = TimeSpan.MinValue;
        /// <summary>
        /// Stable capture or last-admission order for equal-priority records.
        /// </summary>
        public ulong Order = order;
        /// <summary>
        /// The last admitted payload used to distinguish movement from idle refreshes.
        /// </summary>
        public MotionRecord? LastSentRecord;
        /// <summary>
        /// Latest explicitly acknowledged packet for this incarnation, independent of scheduler admission.
        /// </summary>
        public MotionDeltaCodec.Basis Basis;
    }

    /// <summary>
    /// Retained current and withdrawn entity identities.
    /// </summary>
    public int RetainedKeys => _entries.Count + _retired.Count;
    /// <summary>
    /// Cancels unsubmitted motion immediately when the connection withdraws its view, before a replacement baseline exists.
    /// </summary>
    public void CancelPending() => CancelPendingBatches();
    /// <summary>
    /// Diagnostic notification of the exact immutable batch queued; coalescing may discard it later.
    /// </summary>
    public Action<MotionDatagram>? PacketQueued { get; set; }
    /// <summary>
    /// Encoded record and generation-fence storage retained independently of scheduler buffers.
    /// </summary>
    public int RetainedBytes => RetainedMotionBytes + _retired.Count * 12;

    /// <summary>
    /// Encoded active records and pending checkpoints subject to motion backpressure.
    /// </summary>
    int RetainedMotionBytes => (_entries.Count + _checkpoints.Count) * MotionDatagramCodec.RecordBytes;

    /// <summary>
    /// Ordered transitions for reliable lifecycle delivery; acknowledgement requires peer receipt, not native buffer release.
    /// </summary>
    public IReadOnlyList<MotionCheckpoint> PendingCheckpoints => _checkpoints.Values.OrderBy(c => c.Id).ToArray();

    /// <summary>
    /// Releases one explicitly acknowledged transition from the matching recipient epoch.
    /// </summary>
    public bool AcknowledgeCheckpoint(ulong sessionEpoch, ulong viewEpoch, ulong id) =>
        sessionEpoch == _session && viewEpoch == _view && _checkpoints.Remove(id);

    /// <summary>
    /// Releases only records submitted to the ordered lifecycle lane, never merely captured records or a newer epoch.
    /// A late cumulative ACK cannot clear higher checkpoint IDs.
    /// </summary>
    public int AcknowledgeCheckpointsThrough(ulong sessionEpoch, ulong viewEpoch, ulong highWater, IReadOnlySet<ulong> submitted)
    {
        if (sessionEpoch != _session || viewEpoch != _view) return 0;

        var released = _checkpoints.Keys.Where(id => id <= highWater && submitted.Contains(id)).ToArray();
        foreach (ulong id in released) _checkpoints.Remove(id);

        return released.Length;
    }

    /// <summary>
    /// Cancels unsent state and resets retained records for a strictly newer view of this session.
    /// </summary>
    public void BeginEpoch(ulong sessionEpoch, ulong viewEpoch)
    {
        if (sessionEpoch == 0 || viewEpoch == 0 || (_session != 0 && (sessionEpoch != _session || viewEpoch <= _view)))
            throw new ArgumentOutOfRangeException(nameof(viewEpoch));
        if (_session != 0) CancelPendingBatches();

        _session = sessionEpoch;
        _view = viewEpoch;
        _sequence = 1;
        _latestCaptureTick = 0;
        _baselineSeeded = false;
        _sent.Clear();
        _pendingRoots.Clear();
        _entries.Clear();
        _checkpoints.Clear();
        _retired.Clear();
    }

    /// <summary>
    /// Initializes a fresh producer from the exact roots and interest generations already encoded in its reliable baseline.
    /// The caller waits for that baseline's readiness acknowledgement before using this producer. No checkpoint ACK is fabricated.
    /// </summary>
    public void SeedReliableBaseline(ulong sessionEpoch, ulong viewEpoch, ulong captureTick,
        IReadOnlyList<(MotionRecord Record, MotionRelevance Relevance)> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (sessionEpoch != _session || viewEpoch != _view || _baselineSeeded || _entries.Count != 0
            || _retired.Count != 0 || _checkpoints.Count != 0 || _sequence != 1)
            throw new InvalidOperationException("Reliable baseline requires a fresh producer in the matching epoch.");
        if (roots.Count > MaximumKeys || (long)roots.Count * MotionDatagramCodec.RecordBytes > MaximumRetainedBytes)
            throw new InvalidDataException("Reliable baseline motion exceeds retention bounds.");
        var identities = new HashSet<ulong>();
        foreach (var (record, relevance) in roots)
        {
            MotionDatagramCodec.ValidateRecord(record);
            if (!Enum.IsDefined(relevance) || !identities.Add(record.EntityId))
                throw new InvalidDataException("Invalid reliable baseline motion identity or relevance.");
        }

        var capturedAt = _now();
        foreach (var (record, relevance) in roots)
        {
            var entry = new Entry(record, relevance, _order++, capturedAt) { LastSent = capturedAt, LastSentRecord = record };
            _entries.Add(record.EntityId, entry);
            // The reliable spawn already includes position and both angles. Other motion fields need their own receipt.
            if (record.Flags != MotionFlags.None || record.Velocity != Vector3.Zero) _pendingRoots.Add(entry);
        }
        _latestCaptureTick = captureTick;
        _baselineSeeded = true;
    }

    /// <summary>
    /// Withdraws one observed generation, cancels unsent batches and removes its no-longer-visible reliable transitions.
    /// </summary>
    public void Withdraw(ulong entityId, uint generation)
    {
        CancelPendingBatches();
        if (_entries.TryGetValue(entityId, out var entry) && entry.Record.InterestGeneration == generation)
        {
            _pendingRoots.Remove(entry);
            _entries.Remove(entityId);
            _retired[entityId] = generation;
        }

        var withdrawn = _checkpoints.Where(p => p.Value.Record.EntityId == entityId && p.Value.Record.InterestGeneration == generation)
            .Select(p => p.Key)
            .ToArray();
        foreach (var id in withdrawn) _checkpoints.Remove(id);
    }

    /// <summary>
    /// Retains a validated absolute record and its required reliable transition without advancing the send cadence.
    /// </summary>
    public MotionCaptureOutcome Capture(ulong sessionEpoch, ulong viewEpoch, ulong captureTick, MotionRecord record, MotionRelevance relevance,
        ulong authorityPublication = 0)
    {
        var previous = ValidateCapture(sessionEpoch, viewEpoch, captureTick, record, relevance);
        if (previous is not null && record.Revision == previous.Record.Revision)
        {
            MotionDatagramCodec.ValidateDuplicate(previous.Record, record);
            CancelPendingBatches();
            _latestCaptureTick = captureTick;
            previous.Relevance = relevance;
            return MotionCaptureOutcome.Unchanged;
        }

        bool checkpoint = NeedsCheckpoint(previous, record);
        int additional = (previous is null ? 1 : 0) + (checkpoint ? 1 : 0);
        if (previous is null && _entries.Count >= MaximumKeys)
            return MotionCaptureOutcome.ReduceSubscription;
        if (_checkpoints.Count >= MaximumKeys || RetainedMotionBytes + additional * MotionDatagramCodec.RecordBytes > MaximumRetainedBytes)
            return MotionCaptureOutcome.CheckpointBackpressure;

        RetainCapture(captureTick, record, relevance, authorityPublication, previous, checkpoint);
        return MotionCaptureOutcome.Accepted;
    }

    /// <summary>
    /// Checks epoch, capture clock, identity, interest generation and revision before modifying any retained capture.
    /// </summary>
    Entry? ValidateCapture(ulong sessionEpoch, ulong viewEpoch, ulong captureTick, MotionRecord record, MotionRelevance relevance)
    {
        if (sessionEpoch != _session || viewEpoch != _view) throw new InvalidOperationException("Stale capture epoch.");
        if (captureTick < _latestCaptureTick) throw new InvalidOperationException("Capture tick regressed.");

        MotionDatagramCodec.ValidateRecord(record);
        if (!Enum.IsDefined(relevance)) throw new ArgumentOutOfRangeException(nameof(relevance));

        _entries.TryGetValue(record.EntityId, out var previous);
        if (_retired.TryGetValue(record.EntityId, out uint retiredGeneration) && record.InterestGeneration <= retiredGeneration)
            throw new InvalidOperationException("Withdrawn generation cannot re-enter.");
        if (previous is null) return null;
        if (record.InterestGeneration != previous.Record.InterestGeneration)
            throw new InvalidOperationException("Withdraw the old interest generation before replacing it.");
        if (record.Revision < previous.Record.Revision) throw new InvalidDataException("Motion revision regressed.");

        return previous;
    }

    /// <summary>
    /// Entry, movement/carry/ragdoll transitions and explicit discontinuities require reliable absolute checkpoints.
    /// </summary>
    static bool NeedsCheckpoint(Entry? previous, MotionRecord record) => previous is null
        || ((previous.Record.Flags ^ record.Flags) & (MotionFlags.Moving | MotionFlags.Carried | MotionFlags.Ragdoll | MotionFlags.UpperBodyTechniques)) != 0
        || (record.Flags & MotionFlags.Discontinuity) != 0;

    /// <summary>
    /// Replaces the latest capture only after retention admission, canceling every closure that refers to older mutable entries.
    /// </summary>
    void RetainCapture(ulong captureTick, MotionRecord record, MotionRelevance relevance, ulong authorityPublication, Entry? previous,
        bool checkpoint)
    {
        _latestCaptureTick = captureTick;
        CancelPendingBatches();
        _retired.Remove(record.EntityId);
        if (checkpoint)
        {
            if (_nextCheckpoint >= long.MaxValue) throw new InvalidOperationException("Checkpoint identity exhausted.");

            _checkpoints.Add(_nextCheckpoint, new(_nextCheckpoint++, _session, _view, captureTick, record, authorityPublication));
        }

        if (previous is null)
        {
            previous = new(record, relevance, _order++, _now());
            _entries.Add(record.EntityId, previous);
        }
        previous.Record = record;
        previous.Relevance = relevance;
        _pendingRoots.Add(previous);
    }

    /// <summary>
    /// Tick identifies the coherent capture boundary of all preceding Capture calls. Capture cancels unsent batches.
    /// </summary>
    public MotionPumpOutcome Pump(ulong serverTick, ulong authorityPublication = 0) => Pump(serverTick, authorityPublication, 1f / 30);

    /// <summary>
    /// Sends with the exact step used to derive this capture's velocity.
    /// </summary>
    public MotionPumpOutcome Pump(ulong serverTick, ulong authorityPublication, float step)
    {
        if (!float.IsFinite(step) || step <= 0) throw new ArgumentOutOfRangeException(nameof(step));
        if (serverTick != _latestCaptureTick)
            throw new InvalidOperationException("Packet tick must match the latest capture boundary.");

        CancelPendingBatches();
        var time = _now();
        if (_pendingRoots.Count == 0) return MotionPumpOutcome.Idle;
        var due = _pendingRoots.Where(e => Due(e, time))
            .OrderBy(e => e.Relevance)
            .ThenBy(e => e.LastSent)
            .ThenBy(e => e.Order)
            .ToArray();
        if (due.Length == 0) return MotionPumpOutcome.Idle;

        int batch = 0;
        for (int offset = 0; offset < due.Length;)
        {
            ulong key = _schedulerKey + (ulong)batch++;
            int count = QueueBatch(key, due, offset, serverTick, authorityPublication, step);
            if (count == 0) return MotionPumpOutcome.ReducedCadence;
            offset += count;
        }

        bool overdue = due.Any(e => time - (e.LastSent == TimeSpan.MinValue ? e.CapturedAt : e.LastSent)
            > Cadence(e) + TimeSpan.FromMilliseconds(100));
        return overdue ? MotionPumpOutcome.ReducedCadence : MotionPumpOutcome.Queued;
    }

    /// <summary>
    /// Selective feedback on the authenticated control lane. Acknowledging a hole, another epoch or a withdrawn generation cannot advance a basis.
    /// </summary>
    public void AcknowledgeMotion(WireFrame frame)
    {
        if (frame.Kind != WireMessage.MotionAck || frame.Payload.Length != 16) throw new InvalidDataException("Invalid motion acknowledgement.");
        if (frame.SessionEpoch != _session || frame.ViewEpoch != _view) return;

        ulong highest = BinaryPrimitives.ReadUInt64LittleEndian(frame.Payload.Span);
        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(frame.Payload.Span[8..]);
        if (highest == 0 || highest >= _sequence || (mask & 1) == 0) throw new InvalidDataException("Invalid motion acknowledgement sequence.");
        if (highest < 64 && (mask >> (int)highest) != 0) throw new InvalidDataException("Invalid motion acknowledgement mask.");

        for (; mask != 0; mask &= mask - 1)
        {
            ulong sequence = highest - (ulong)BitOperations.TrailingZeroCount(mask);
            if (_sent.Find(sequence) is { } packet) Confirm(packet);
        }
    }

    /// <summary>
    /// A delayed receipt can only advance an entry within the generation actually sent.
    /// </summary>
    void Confirm(MotionDatagram packet)
    {
        ulong sequence = packet.Header.PacketSequence;
        for (byte slot = 0; slot < packet.Records.Count; slot++)
        {
            var root = packet.Records[slot];
            if (!_entries.TryGetValue(root.EntityId, out var entry)) continue;
            if (root.InterestGeneration != entry.Record.InterestGeneration || sequence <= entry.Basis.Sequence) continue;
            entry.Basis = new(sequence, slot);
            if (root.Revision == entry.Record.Revision) _pendingRoots.Remove(entry);
        }
    }

    /// <summary>
    /// Tiny deltas bypass the whole-packet compressor. Compare larger candidates with the existing absolute representation.
    /// </summary>
    byte[]? EncodeBatch(MotionDatagram packet, Entry[] entries, float step)
    {
        Span<MotionDeltaCodec.Basis> bases = stackalloc MotionDeltaCodec.Basis[entries.Length];
        bool haveBasis = false;
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            // The idle heartbeat remains independently decodable even if the last moving update was lost.
            bases[i] = entry.LastSentRecord?.Revision == entry.Record.Revision ? default : entry.Basis;
            haveBasis |= bases[i].Sequence != 0;
        }

        if (!haveBasis) return MotionDatagramCodec.EncodePacked(packet);
        var delta = MotionDeltaCodec.Encode(packet, bases, _sent, step);
        if (delta is null) return MotionDatagramCodec.EncodePacked(packet);
        if (delta.Length <= 52 + entries.Length * 12) return delta;
        var absolute = MotionDatagramCodec.EncodePacked(packet);
        return absolute is null || delta.Length < absolute.Length ? delta : absolute;
    }

    /// <summary>
    /// Tries 32 records from this capture boundary, then the canonical capacity if their compressed bytes exceed the MTU. Queues the immutable
    /// result with its actual wire charge; native queue capacity governs admission. Returns the queued count, or zero on pressure.
    /// </summary>
    int QueueBatch(ulong key, Entry[] due, int offset, ulong serverTick, ulong authorityPublication, float step)
    {
        if (_sequence >= long.MaxValue) throw new InvalidOperationException("Motion sequence exhausted; start a new session.");

        var selected = due.AsSpan(offset, Math.Min(MotionPayloadCompression.MaximumRecords, due.Length - offset)).ToArray();
        var header = new MotionHeader(_session, _view, _sequence, serverTick, authorityPublication);
        var packet = new MotionDatagram(header, selected.Select(e => e.Record).ToArray());
        byte[]? bytes = EncodeBatch(packet, selected, step);
        if (bytes is null)
        {
            selected = selected.AsSpan(0, Math.Min(Capacity, selected.Length)).ToArray();
            packet = new(packet.Header, selected.Select(e => e.Record).ToArray());
            bytes = EncodeBatch(packet, selected, step) ?? throw new InvalidDataException("Canonical motion batch does not fit its MTU.");
        }

        _sequence++;
        byte[] payload = bytes;
        var outcome = _scheduler.Enqueue(_peer, ScheduledLane.State, key, payload.Length, () => SerializeBatch(key, packet, selected, payload), packet);
        if (outcome is not (ScheduleOutcome.Queued or ScheduleOutcome.Coalesced)) return 0;

        _pendingBatches.Add(key);
        try
        {
            PacketQueued?.Invoke(packet);
        }
        catch
        {
            // Diagnostics never change scheduling.
        }

        return selected.Length;
    }

    /// <summary>
    /// Validates an uncanceled batch and advances cadence only when the scheduler actually admits it.
    /// </summary>
    byte[] SerializeBatch(ulong key, MotionDatagram packet, Entry[] selected, byte[] bytes)
    {
        if (packet.Header.SessionEpoch != _session || packet.Header.ViewEpoch != _view)
            throw new InvalidOperationException("Canceled epoch closure invoked.");

        for (int index = 0; index < selected.Length; index++)
        {
            var entry = selected[index];
            if (!_entries.TryGetValue(entry.Record.EntityId, out var current) || !ReferenceEquals(current, entry)
                || entry.Record != packet.Records[index])
                throw new InvalidOperationException("Canceled motion capture closure invoked.");
        }

        _sent.Store(packet);
        _pendingBatches.Remove(key);
        var now = _now();
        foreach (var entry in selected)
        {
            entry.LastSent = now;
            entry.LastSentRecord = entry.Record;
            entry.Order = _order++;
        }

        return bytes;
    }

    /// <summary>
    /// Removes every unsent packet before a new capture, withdrawal, or epoch changes its referenced entries.
    /// Already admitted immutable packets keep their original epoch and per-entity revisions.
    /// </summary>
    void CancelPendingBatches()
    {
        foreach (ulong key in _pendingBatches) _scheduler.CancelState(_peer, key);
        _pendingBatches.Clear();
    }

    /// <summary>
    /// A record is due until first admitted and thereafter at its established relevance or idle interval.
    /// </summary>
    static bool Due(Entry entry, TimeSpan time) => entry.LastSent == TimeSpan.MinValue || time - entry.LastSent >= Cadence(entry);

    /// <summary>
    /// Unconfirmed unchanged payloads retry once per second. Changed records retain their controlled, interactive, near or far cadence.
    /// </summary>
    static TimeSpan Cadence(Entry entry)
    {
        if (entry.LastSentRecord is { } sent && MotionDatagramCodec.SamePayload(sent with { Revision = entry.Record.Revision }, entry.Record))
            return TimeSpan.FromMilliseconds(1000);

        return TimeSpan.FromMilliseconds(entry.Relevance switch
        {
            MotionRelevance.Controlled or MotionRelevance.Interactive => 50,
            MotionRelevance.Near => 200,
            _ => 500
        });
    }
}
