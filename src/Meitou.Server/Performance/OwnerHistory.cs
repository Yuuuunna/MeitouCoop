using Meitou.Simulation;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Meitou.Server;

/// <summary>One authoritative tick, identified by its actual native thread and interval (the owner migrates across awaits).</summary>
internal readonly record struct TickSpan(double End, double Ms, long Tick, int Thread, string? Detail);

/// <summary>Completed work and in-progress owner heartbeat for the latest sample.</summary>
internal sealed record OwnerSlice(double Speed, double Debt, int Queue, double WorkMs, double PassMs, double GapMs,
    double WaitMs, string? Job, TickSpan[] Ticks, int Lost)
{
    /// <summary>
    /// System and phase attribution frozen at the actual worst tick, including a spike that ended before EventPipe started.
    /// </summary>
    public TickCosts? Peak { get; init; }

    /// <summary>
    /// Latest per-source region demand breakdown and active simulated entity counts observed on the world thread.
    /// </summary>
    public RegionDemandTelemetry? Regions { get; init; }
}

/// <summary>Parallel-system times include waiting for their workers. Phase and system totals overlap.</summary>
internal sealed record TickCosts(long Tick, string[] Names, double[] Systems, double[] Phases);

/// <summary>Single world owner writes value types. Only the sampler materializes arrays.</summary>
internal sealed class OwnerHistory
{
    /// <summary>Bounded even if sampling is descheduled.</summary>
    readonly List<TickSpan> _ticks = new(64);
    readonly Lock _gate = new();
    string[] _names = [];
    TickCosts? _peak;

    /// <summary>
    /// Latest region demand and entity telemetry observed from the authoritative world.
    /// </summary>
    RegionDemandTelemetry? _regions;
    double _peakMs;
    long _epoch = -1;
    double _speed, _debt, _work, _pass, _wait, _gap, _last, _jobCost;
    int _queue, _lost;
    string? _job;
    double _jobWait, _jobRun;
    volatile string? _running;

    /// <summary>Monotonic milliseconds shared with EventPipe on Windows.</summary>
    internal static double Ms(long timestamp) => timestamp * (1000d / Stopwatch.Frequency);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("libc", EntryPoint = "gettid")]
    static extern int GetTid();

    /// <summary>Preserve the origin even if an owner job never returns.</summary>
    internal string? Running { set => _running = value; }

    /// <summary>Retain the most expensive job and peak queue delay independently.</summary>
    internal void Job(string origin, double wait, double execute, long epoch)
    {
        lock (_gate)
        {
            Reset(epoch);
            _wait = Math.Max(_wait, wait);
            if (wait + execute <= _jobCost) return;
            _jobCost = wait + execute;
            (_job, _jobWait, _jobRun) = (origin, wait, execute);
        }
    }

    /// <summary>Keep timer-only synchronization separate from real ticks.</summary>
    internal void Pass(long epoch, double speed, long tick, bool advanced, double end, double work, double pass,
        int queue, double debt, string? detail, World? world = null)
    {
        lock (_gate)
        {
            Reset(epoch);
            _gap = Math.Max(_gap, _last == 0 ? 0 : end - _last);
            _last = end;
            _speed = speed;
            _debt = debt;
            _queue = Math.Max(_queue, queue);
            _work = Math.Max(_work, work);
            _pass = Math.Max(_pass, pass);
            if (world is not null) _regions = world.Regions.Telemetry;
            if (!advanced) return;
            if (_ticks.Count == 256) { _lost++; return; }
            int thread = OperatingSystem.IsWindows() ? (int)GetCurrentThreadId() : OperatingSystem.IsLinux() ? GetTid() : 0;
            _ticks.Add(new(end, pass, tick, thread, detail));
            if (world is not null && pass > _peakMs) Capture(world, pass);
        }
    }

    /// <summary>Reuse the peak arrays within a bucket. Copy only the profile's dense timing columns, never the entity set.</summary>
    void Capture(World world, double elapsed)
    {
        var profile = world.Profile;
        if (profile.Ticks == 0) return;
        if (_names.Length != profile.SystemMs.Length) _names = world.Systems.Select(s => s.GetType().Name).ToArray();
        if (_peak is null || _peak.Names != _names)
            _peak = new(world.Tick, _names, new double[profile.SystemMs.Length], new double[profile.PhaseMs.Length]);
        else
            _peak = _peak with { Tick = world.Tick };
        _peakMs = elapsed;
        profile.SystemMs.CopyTo(_peak.Systems, 0);
        profile.PhaseMs.CopyTo(_peak.Phases, 0);
    }

    /// <summary>Close one interval without resetting the heartbeat.</summary>
    internal OwnerSlice Read(long epoch, double now)
    {
        lock (_gate)
        {
            Reset(epoch);
            double gap = Math.Max(_gap, _last == 0 ? 0 : now - _last);
            string? job = _job is null ? null : $"{_job} wait={_jobWait:F1}ms run={_jobRun:F1}ms";
            var slice = new OwnerSlice(_speed, _debt, _queue, _work, _pass, gap, _wait, _running ?? job, [.. _ticks], _lost)
            {
                Peak = _peak,
                Regions = _regions
            };
            Clear();
            if (_last == 0) _last = now;
            return slice;
        }
    }

    /// <summary>Never join measurements across a switch transition.</summary>
    void Reset(long epoch)
    {
        if (_epoch == epoch) return;
        Clear();
        _speed = _debt = _last = 0;
        _regions = null;
        _epoch = epoch;
    }

    /// <summary>Reuse the owner buffer.</summary>
    void Clear()
    {
        _work = _pass = _wait = _gap = _jobCost = 0;
        _peakMs = 0;
        _peak = null;
        _lost = _queue = 0;
        _job = null;
        _ticks.Clear();
    }
}
