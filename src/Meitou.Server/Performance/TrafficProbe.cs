using Meitou.Diagnostics;
using Meitou.Networking.VNext;
using Meitou.Networking.VNext.Transport;

namespace Meitou.Server;

/// <summary>Authenticated transport deltas and publication counters for the same time bucket. IDs remain exact in JavaScript.</summary>
internal readonly record struct TrafficSlice(string Player, string Transport, double Tx, double Rx, ulong RttUs, ulong Outstanding,
    ulong Queued, long Frames, int Baselines, DiagnosticComponentTraffic[] Components, DiagnosticComponentTraffic? Zone, string? Largest)
{
    /// <summary>Per-interval QUIC counters, not available on framed TCP.</summary>
    public QuicReliability? Reliability { get; init; }
}

/// <summary>Only fields touched since the last sample are visited. Publication and transport byte counts must not be added together.</summary>
internal sealed class TrafficDetail
{
    readonly Dictionary<ushort, long> _components = [];
    readonly Dictionary<DiagnosticZone, long> _zones = [];
    (ulong Entity, ushort Field, int Bytes) _largest;
    long _frames;
    int _baselines;

    /// <summary>Count actual framed publication sizes, including compression and framing.</summary>
    internal void Publication(GameStatePublication publication, long frames)
    {
        _frames += frames;
        if (publication.Baseline) _baselines++;
        if (publication.LargestRecord.Bytes > _largest.Bytes) _largest = publication.LargestRecord;
    }

    /// <summary>Accumulate uncompressed record sizes, including submitted motion.</summary>
    internal void Add(ushort field, long bytes) => _components[field] = _components.GetValueOrDefault(field) + bytes;

    /// <summary>Bound spatial attribution on mixed or very large snapshots.</summary>
    internal void Zone(DiagnosticZone zone, long bytes)
    {
        if (_zones.TryGetValue(zone, out long size) || _zones.Count < 128) _zones[zone] = size + bytes;
    }

    /// <summary>Copy only a bounded set of active fields and the hottest attributed zone.</summary>
    internal TrafficSlice Read(string player, string transport, double tx, double rx, QuicTransportStatistics stats)
    {
        DiagnosticComponentTraffic[] fields = _components.Count == 0 ? [] : new DiagnosticComponentTraffic[_components.Count];
        int i = 0;
        foreach (var (key, size) in _components) fields[i++] = new(ServerBandwidthDiagnostics.FieldName(key), size);
        var top = _zones.Count == 0 ? default : _zones.MaxBy(z => z.Value);
        string? largest = _largest.Bytes == 0 ? null : $"{_largest.Entity} / {ServerBandwidthDiagnostics.FieldName(_largest.Field)} / {_largest.Bytes} B";
        var result = new TrafficSlice(player, transport, tx, rx, stats.RttMicroseconds, stats.NativeOutstandingBytes, stats.QueuedReceiveBytes,
            _frames, _baselines, fields, _zones.Count == 0 ? null : new("zone", top.Value, top.Key), largest);
        Clear();
        return result;
    }

    /// <summary>Start a fresh interval even after a diagnostic gate change.</summary>
    internal void Clear()
    {
        _components.Clear();
        _zones.Clear();
        _frames = _baselines = 0;
        _largest = default;
    }
}

/// <summary>Read transport counters independently of the replication loop. Only the watchdog owns the baseline.</summary>
internal sealed class TrafficProbe(NativeGameConnection transport, ServerBandwidthDiagnostics bandwidth, DiagnosticScope scope)
{
    readonly string _player = $"{scope.Connection}/{scope.Generation}";
    QuicTransportStatistics _previous = transport.Statistics;
    long _epoch = DiagnosticSession.Current?.Epoch ?? -1;

    /// <summary>A false loss detection can be corrected in a later interval.</summary>
    internal static QuicReliability? Delta(QuicReliability? old, QuicReliability? current)
    {
        if (old is not { } a || current is not { } b) return null;
        if (b.Suspected < a.Suspected || b.Spurious < a.Spurious) return null;
        if (b.Congestion < a.Congestion || b.Duplicates < a.Duplicates) return null;
        return new(b.Suspected - a.Suspected, b.Spurious - a.Spurious, b.Congestion - a.Congestion, b.Duplicates - a.Duplicates);
    }

    /// <summary>Reset on epoch change instead of charging disabled time to the first enabled interval.</summary>
    internal TrafficSlice Read(long epoch, double seconds)
    {
        var stats = transport.Statistics;
        double tx = Rate(_previous.SentUdpPayloadBytes, stats.SentUdpPayloadBytes);
        double rx = Rate(_previous.ReceivedUdpPayloadBytes, stats.ReceivedUdpPayloadBytes);
        QuicReliability? reliability = epoch == _epoch ? Delta(_previous.Reliability, stats.Reliability) : null;
        _previous = stats;
        _epoch = epoch;
        var slice = bandwidth.ReadBurst(_player, transport.Transport, tx, rx, stats);
        return reliability is null ? slice : slice with { Reliability = reliability };

        double Rate(ulong start, ulong end) => epoch == _epoch && end >= start ? (end - start) / seconds / 1024 : 0;
    }
}
