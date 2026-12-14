using System.Diagnostics;
using Meitou.Data.World;
using Meitou.Diagnostics;
using Meitou.Networking.VNext;
using Meitou.Simulation;

namespace Meitou.Server;

/// <summary>One authenticated recipient's bandwidth and role locations, sampled on the existing publication loop.</summary>
sealed class ServerBandwidthDiagnostics(DiagnosticSession? session, DiagnosticScope scope, decimal thresholdKiBPerSecond)
{
    const ushort MotionDatagram = ushort.MaxValue, MotionCheckpoint = ushort.MaxValue - 1;
    const int MaxZoneComponents = 512, MaxRoles = 128;
    /// <summary>Serializes the publication loop and the transport's submission callbacks.</summary>
    readonly Lock _gate = new();
    /// <summary>Outgoing bytes in the current interval, with a separate spatial subset.</summary>
    readonly Dictionary<ushort, long> _components = [];
    readonly Dictionary<(ushort Field, DiagnosticZone Zone), long> _zones = [];
    /// <summary>At most one lookup of the recipient's roster per network sample.</summary>
    readonly List<DiagnosticRoleZones> _roles = [];
    /// <summary>Current interval baseline and the recorder generation that owns it.</summary>
    DiagnosticNetworkSample? _start;
    long _epoch = -1, _lastSample, _publicationBytes, _omittedZoneBytes;
    /// <summary>Kept across adjacent windows while the measured average is over the threshold.</summary>
    Guid? _incident;
    readonly TrafficDetail _burst = new();

    /// <summary>Snapshot the short interval separately from the ten-second operator log.</summary>
    internal TrafficSlice ReadBurst(string player, string transport, double tx, double rx, Networking.VNext.Transport.QuicTransportStatistics stats)
    {
        lock (_gate)
        {
            if (!Recording) _burst.Clear();
            return _burst.Read(player, transport, tx, rx, stats);
        }
    }

    internal const decimal DefaultThresholdKiBPerSecond = 500_000m / (8 * 1024);
    internal bool Enabled => session is { Role: "server", Recorder.Enabled: true };
    bool Recording => _start is not null && Enabled && session!.Recorder.Epoch == _epoch;

    /// <summary>Reads the same per-peer QUIC counters as the network history. Returns true when role positions are due.</summary>
    internal bool Sample(NativeGameConnection transport, long tick, bool disconnecting = false)
    {
        long now = Stopwatch.GetTimestamp();
        if (!Enabled || !disconnecting && Stopwatch.GetElapsedTime(_lastSample, now).TotalSeconds < 1) return false;

        long epoch = session!.Recorder.Epoch;
        var stats = transport.Statistics;
        var sample = new DiagnosticNetworkSample(now, scope, stats.SentUdpPayloadBytes, stats.ReceivedUdpPayloadBytes,
            stats.RttMicroseconds, stats.NativeOutstandingBytes, stats.QueuedReceiveBytes, tick, 0, transport.Transport);
        ObserveNetwork(sample, epoch, disconnecting);
        return !disconnecting;
    }

    /// <summary>Partitions cumulative transport samples into adjacent intervals.</summary>
    internal void ObserveNetwork(DiagnosticNetworkSample sample, long epoch, bool disconnecting)
    {
        var diagnostics = session!;
        _lastSample = sample.Time;
        diagnostics.Recorder.Network(sample);

        lock (_gate)
        {
            if (epoch != _epoch || _start is null || sample.SentBytes < _start.SentBytes || sample.ReceivedBytes < _start.ReceivedBytes)
            {
                _burst.Clear();
                _epoch = epoch;
                _incident = null;
                Advance(sample);
                return;
            }

            var elapsed = Stopwatch.GetElapsedTime(_start.Time, sample.Time);
            if (elapsed.TotalSeconds >= 10 || disconnecting && _incident is not null && elapsed > TimeSpan.Zero)
                Finish(diagnostics, _start, sample, elapsed.TotalSeconds, disconnecting);
        }
    }

    /// <summary>Records only the recipient's roles, using the authority's lookup for unloaded roles as well.</summary>
    internal void Roles(World world, PlayerWorldView view)
    {
        var roles = view.Roles.Take(MaxRoles).Select(role =>
        {
            var location = world.Players.LocateRole(view.Player, role.Entity);
            DiagnosticZone? zone = location?.Position is { } position ? ToDiagnosticZone(WorldLayout.ZoneOf(position.X, position.Z)) : null;
            return new DiagnosticRoleZone(role.Entity.Value, role.Availability.ToString(), zone);
        }).ToArray();

        lock (_gate)
        {
            if (Recording) _roles.Add(new(_lastSample, roles, view.Roles.Count - roles.Length));
        }
    }

    /// <summary>Counts each accepted replication publication once, using the encoder's per-component record sizes.</summary>
    internal void Publication(GameStatePublication publication)
    {
        if (!Enabled) return;

        lock (_gate)
        {
            if (!Recording) return;
            long bytesOnWire = publication.Frames.Sum(frame => (long)frame.Length);
            _publicationBytes += bytesOnWire;
            _burst.Publication(publication, bytesOnWire);
            foreach (var (field, bytes) in publication.ComponentBytes) Add(field, bytes);
            if (publication.ComponentZoneBytes is null) return;
            foreach (var (key, bytes) in publication.ComponentZoneBytes) AddZone(key.Field, ToDiagnosticZone(key.Zone), bytes);
        }
    }

    /// <summary>Counts motion payloads on native submission. A packet spanning multiple zones has no single zone.</summary>
    internal void Motion(MotionDatagram packet, int bytes, bool checkpoint)
    {
        if (!Enabled) return;

        lock (_gate)
        {
            if (!Recording) return;
            ushort field = checkpoint ? MotionCheckpoint : MotionDatagram;
            Add(field, bytes);
            if (packet.Records.Count == 0) return;
            var position = packet.Records[0].Position;
            var zone = WorldLayout.ZoneOf(position.X, position.Z);
            if (packet.Records.All(r => WorldLayout.ZoneOf(r.Position.X, r.Position.Z) == zone))
                AddZone(field, ToDiagnosticZone(zone), bytes);
        }
    }

    /// <summary>Commits one complete interval and keeps the same incident ID through consecutive excess intervals.</summary>
    void Finish(DiagnosticSession diagnostics, DiagnosticNetworkSample start, DiagnosticNetworkSample end, double seconds, bool disconnecting)
    {
        ulong sent = end.SentBytes - start.SentBytes, received = end.ReceivedBytes - start.ReceivedBytes;
        bool exceeds = thresholdKiBPerSecond > 0 && seconds >= 10 && sent + (double)received > (double)thresholdKiBPerSecond * 1024 * seconds;
        string? trigger = null;
        if (_incident is not null)
            trigger = disconnecting ? "disconnected" : exceeds ? "continued" : "below-threshold";
        else if (exceeds && !disconnecting)
        {
            _incident = Guid.NewGuid();
            trigger = "started";
        }

        diagnostics.RecordBandwidth(new(diagnostics.Run, scope, _incident, trigger, DateTimeOffset.UtcNow,
            start.Time, end.Time, Stopwatch.Frequency, thresholdKiBPerSecond, sent, received, _publicationBytes,
            _components.OrderByDescending(p => p.Value).Select(p => new DiagnosticComponentTraffic(Name(p.Key), p.Value)).ToArray(),
            _zones.OrderByDescending(p => p.Value).Select(p => new DiagnosticComponentTraffic(Name(p.Key.Field), p.Value, p.Key.Zone)).ToArray(),
            [.. _roles]) { Transport = end.Transport, OmittedZoneBytes = _omittedZoneBytes }, _epoch);

        if (!exceeds || disconnecting) _incident = null;
        Advance(end);
    }

    /// <summary>Starts an adjacent interval at the same cumulative sample.</summary>
    void Advance(DiagnosticNetworkSample start)
    {
        _start = start;
        _components.Clear();
        _zones.Clear();
        _roles.Clear();
        _publicationBytes = _omittedZoneBytes = 0;
    }

    void Add(ushort field, long bytes)
    {
        _components[field] = _components.GetValueOrDefault(field) + bytes;
        _burst.Add(field, bytes);
    }

    void AddZone(ushort field, DiagnosticZone zone, long bytes)
    {
        _burst.Zone(zone, bytes);
        var key = (field, zone);
        if (_zones.TryGetValue(key, out long total) || _zones.Count < MaxZoneComponents)
            _zones[key] = total + bytes;
        else
            _omittedZoneBytes += bytes;
    }

    static DiagnosticZone ToDiagnosticZone(ZoneCoordinate zone) => new(zone.X, zone.Y);

    static readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, string> Names = new();
    internal static string FieldName(ushort field) => Names.GetOrAdd(field, Name);
    static string Name(ushort field) => field switch
    {
        MotionDatagram => "MotionDatagram",
        MotionCheckpoint => "MotionCheckpoint",
        _ => GameStatePublisher.ComponentName(field),
    };
}
