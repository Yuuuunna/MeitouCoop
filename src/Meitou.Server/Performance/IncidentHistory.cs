using Meitou.Diagnostics;

namespace Meitou.Server;

/// <summary>Multiple conditions can occur in one interval. Preserve each flag across a continuous incident.</summary>
[Flags]
internal enum Alarm
{
    None = 0, Cpu = 1, Host = 2, Tick = 4, Owner = 8, Debt = 16, GC = 32, Player = 64, Total = 128, Adapter = 256,
    Sampler = 512, Pool = 1024
}

/// <summary>One interval. All rates use measured time, including scheduling delays.</summary>
internal sealed record Pulse(double At, double Duration, HostSlice Host, OwnerSlice Owner, TrafficSlice[] Players,
    int Online, double Sent, double Received, string? Alarm = null);

/// <summary>Immutable report cutoff handed to the background writer.</summary>
internal sealed record Incident(Guid Id, double Start, double End, string Reason, string State, Pulse[] Timeline,
    LatencyTraceEvent[] Events, StackProfile? Profile = null);

/// <summary>Sampler-owned history. Freeze immediately, checkpoint ongoing stalls, merge adjacent signals and bound sustained captures.</summary>
internal sealed class IncidentHistory(PerformanceSettings settings)
{
    const int BeforeMs = 60_000, QuietMs = 30_000, SegmentMs = 120_000;
    readonly Queue<Pulse> _recent = new(256);
    readonly List<Pulse> _active = new(768);
    double _start, _last, _written;
    Guid _id;
    Alarm _reason;
    StackProfile? _profile;
    LatencyTraceEvent[] _events = [];
    bool _cpu, _host, _backlog, _pool;

    /// <summary>Copy the high-volume event tail only at the trigger boundary.</summary>
    internal Func<LatencyTraceEvent[]>? Freeze { get; init; }
    internal Guid? Active => _active.Count == 0 ? null : _id;
    internal Pulse[] Recent() => [.. _recent];

    /// <summary>Require sustained saturation, while a single stalled tick, GC pause or bandwidth burst is sufficient.</summary>
    internal Alarm Detect(Pulse pulse)
    {
        var alarm = Alarm.None;
        var host = pulse.Host;
        var owner = pulse.Owner;
        if (host.Cpu >= settings.CpuPercent && _cpu) alarm |= Alarm.Cpu;
        if (host.SystemCpu >= settings.CpuPercent && _host) alarm |= Alarm.Host;
        _cpu = host.Cpu >= settings.CpuPercent;
        _host = host.SystemCpu >= settings.CpuPercent;
        if (owner.PassMs >= settings.TickMs) alarm |= Alarm.Tick;
        if (Math.Max(owner.WorkMs, Math.Max(owner.GapMs, owner.WaitMs)) >= settings.StallMs) alarm |= Alarm.Owner;
        bool behind = owner.Speed > 0 && owner.Debt >= owner.Speed * settings.StallMs / 1000;
        if (behind && _backlog) alarm |= Alarm.Debt;
        _backlog = behind;
        bool starved = host.Pending > Math.Max(host.Threads, 4) && host.Completed == 0;
        if (starved && _pool) alarm |= Alarm.Pool;
        _pool = starved;
        if (host.Pause >= settings.PauseMs) alarm |= Alarm.GC;
        if (pulse.Duration >= 750) alarm |= Alarm.Sampler;
        if (settings.TotalKiBps > 0 && pulse.Sent + pulse.Received >= settings.TotalKiBps) alarm |= Alarm.Total;
        if (settings.TotalKiBps > 0 && host.Tx + host.Rx >= settings.TotalKiBps) alarm |= Alarm.Adapter;
        if (settings.PlayerKiBps > 0 && pulse.Players.Any(p => p.Tx + p.Rx >= settings.PlayerKiBps)) alarm |= Alarm.Player;
        return alarm;
    }

    /// <summary>The trigger interval belongs to both the live timeline and the frozen evidence, exactly once in each.</summary>
    internal Incident? Add(Pulse pulse, Alarm alarm)
    {
        double now = pulse.At;
        while (_recent.TryPeek(out var old) && old.At < now - BeforeMs) _recent.Dequeue();
        bool opened = alarm != Alarm.None && Active is null;
        if (opened)
        {
            _id = Guid.NewGuid();
            _start = now;
            _active.AddRange(_recent);
            _events = Freeze?.Invoke() ?? [];
        }
        if (alarm != Alarm.None)
        {
            _reason |= alarm;
            _last = now;
            pulse = pulse with { Alarm = alarm.ToString() };
        }
        _recent.Enqueue(pulse);
        if (_recent.Count > 256) _recent.Dequeue();
        if (_reason == Alarm.None) return null;
        _active.Add(pulse);
        if (now - _last >= QuietMs) return Finish("complete");
        if (now - _start >= SegmentMs || _active.Count >= 768) return Finish("segment");
        if (!opened && now - _written < QuietMs) return null;
        _written = now;
        return Snapshot("recording");
    }

    /// <summary>Checkpoint the automatic profile alongside the actual trigger and preceding timeline.</summary>
    internal Incident? Attach(Guid id, StackProfile profile)
    {
        if (Active != id) return null;
        _profile = profile;
        _written = _active[^1].At;
        return Snapshot("recording");
    }

    /// <summary>Closing never waits for a post-window on shutdown.</summary>
    internal Incident? Finish(string state)
    {
        if (Active is null) return null;
        var report = Snapshot(state);
        _reason = Alarm.None;
        _active.Clear();
        _events = [];
        _profile = null;
        return report;
    }

    Incident Snapshot(string state) => new(_id, _start, _active[^1].At, _reason.ToString(), state, [.. _active], _events, _profile);
}
