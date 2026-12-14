using Meitou.Simulation;

namespace Meitou.Networking.VNext;

/// <summary>
/// One consumer per authenticated session. Reliable cues survive successive publications until acknowledged;
/// combat visuals are retained only as far back as the renderer can use.
/// </summary>
public sealed class ClientPresentationEventJournal(WorldViewCodec codec)
{
    /// <summary>
    /// Latest effects retained per visual family at each handoff to presentation.
    /// </summary>
    public const int CombatVisualCapacity = 128;

    readonly PendingPresentationEvents _pending = new(codec);

    /// <summary>
    /// Blood marks waiting for the next presentation update, ordered by ID.
    /// </summary>
    readonly SortedList<ulong, BloodVisualEvent> _blood = new(CombatVisualCapacity + 1);

    /// <summary>
    /// Block sparks waiting for the next presentation update, ordered by ID.
    /// </summary>
    readonly SortedList<ulong, BlockSparkEvent> _sparks = new(CombatVisualCapacity + 1);

    PresentationEventBatch? _lastSource;
    PresentationEventBatch _current = PresentationEventBatch.Empty;

    /// <summary>
    /// Visual delivery advances separately from the highest event ID received from the server.
    /// </summary>
    ulong _visualsConsumed, _observed;
    bool _registered, _started;
    public void Register() => _registered = true;

    public void Observe(PresentationEventBatch source)
    {
        if (ReferenceEquals(_lastSource, source))
            return;
        _lastSource = source;
        _observed = Math.Max(_observed, source.HighWater);
        if (!_started) return;

        _current = _pending.Observe(new(_observed, source.Floaters) { Sounds = source.Sounds, Speech = source.Speech }, includeAdmittedSource: false);
        RetainVisuals(_blood, source.Blood, value => value.Id);
        RetainVisuals(_sparks, source.Sparks, value => value.Id);
    }

    public PresentationEventBatch Read() => Read(consumeCombatVisuals: false);

    /// <summary>
    /// When handing off combat visuals, release them independently of the acknowledgement for reliable cues.
    /// </summary>
    internal PresentationEventBatch Read(bool consumeCombatVisuals)
    {
        if (!_registered)
            throw new InvalidOperationException("Register the presentation event consumer before reading.");
        if (!_started)
        {
            _started = true;
            ResetPending();
        }

        var batch = _blood.Count == 0 && _sparks.Count == 0
            ? _current
            : _current with { Blood = _blood.Values.ToArray(), Sparks = _sparks.Values.ToArray() };
        if (consumeCombatVisuals) ClearVisuals();
        return batch;
    }

    public void Acknowledge(ulong watermark)
    {
        if (watermark > _observed)
            throw new InvalidDataException("Presentation consumer acknowledged an unobserved event watermark.");

        _pending.Admit(watermark);
        _current = _pending.Observe(new(_observed, []), includeAdmittedSource: false);

        _visualsConsumed = Math.Max(_visualsConsumed, watermark);
        DiscardConsumedVisuals(_blood);
        DiscardConsumedVisuals(_sparks);
    }

    public void Fence()
    {
        ResetPending();
        _lastSource = null;
    }

    /// <summary>
    /// Keeps the latest visual IDs in order across live captures and overlapping baselines.
    /// </summary>
    void RetainVisuals<T>(SortedList<ulong, T> pending, IReadOnlyList<T> source, Func<T, ulong> identity)
    {
        foreach (var entry in source)
        {
            ulong id = identity(entry);
            if (id <= _visualsConsumed || (pending.Count == CombatVisualCapacity && id < pending.Keys[0])) continue;

            pending[id] = entry;
            if (pending.Count > CombatVisualCapacity) pending.RemoveAt(0);
        }
    }

    /// <summary>
    /// Removes the acknowledged prefix when the caller uses the combined read and acknowledgement API.
    /// </summary>
    void DiscardConsumedVisuals<T>(SortedList<ulong, T> pending)
    {
        while (pending.Count > 0 && pending.Keys[0] <= _visualsConsumed) pending.RemoveAt(0);
    }

    /// <summary>
    /// Clears received visuals and prevents their replay while audio is still waiting for acknowledgement.
    /// </summary>
    void ClearVisuals()
    {
        _visualsConsumed = _observed;
        _blood.Clear();
        _sparks.Clear();
    }

    /// <summary>
    /// Releases all payloads at startup or withdrawal and keeps the observed event watermark.
    /// </summary>
    void ResetPending()
    {
        _pending.Reset();
        _pending.Admit(_observed);
        _current = new(_observed, []);
        ClearVisuals();
    }
}
