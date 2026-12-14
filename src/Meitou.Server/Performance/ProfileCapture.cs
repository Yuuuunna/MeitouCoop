using System.Diagnostics;

namespace Meitou.Server;

/// <summary>Runs at most one bounded sampling session. The watchdog keeps draining the world even during runtime rundown.</summary>
internal sealed class ProfileCapture : IDisposable
{
    readonly CancellationTokenSource _stop;
    readonly Task<StackProfile> _worker;
    readonly List<Pulse> _timeline;
    readonly int _threshold;
    readonly double _start;
    readonly string _reason;
    internal Guid? IncidentId { get; init; }
    public bool Complete => _worker.IsCompleted;

    /// <summary>Separate profiles are linked to the automatic incident via its identifier.</summary>
    internal ProfileCapture(double start, string reason, Pulse[] context, int timeout, int threshold = 0, bool allocations = false)
    {
        _start = start;
        _reason = reason;
        _threshold = threshold;
        _timeline = [.. context];
        _stop = new(TimeSpan.FromSeconds(timeout));
        _worker = Task.Factory.StartNew(() => Capture(allocations), TaskCreationOptions.LongRunning);
    }

    /// <summary>Only copy the list containing immutable frames, never hold the lock during grouping.</summary>
    TickSpan[] Ticks()
    {
        Pulse[] frames;
        lock (_timeline) frames = [.. _timeline];
        return frames.SelectMany(p => p.Owner.Ticks).ToArray();
    }

    StackProfile Capture(bool allocations)
    {
        try
        {
            return new ManagedProfiler().Run(_threshold, allocations, _stop.Token, Ticks);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Performance profiler failed: " + ex);
            return new(_start, OwnerHistory.Ms(Stopwatch.GetTimestamp()), _threshold, [], [], [], 0, 0, 0, ex.Message);
        }
    }

    /// <summary>Bound retained frames even if the runtime is slow to close its diagnostic session.</summary>
    internal void Add(Pulse pulse)
    {
        lock (_timeline)
        {
            if (_timeline.Count < 768) _timeline.Add(pulse);
        }
    }

    internal void Stop() => _stop.CancelAsync().GetAwaiter().GetResult();

    /// <summary>Standalone profiler report, distinct from the automatic checkpoint stream.</summary>
    internal Incident Result()
    {
        var data = _worker.GetAwaiter().GetResult();
        return new(Guid.NewGuid(), _start, data.End, _reason, data.Failure is null ? "profile" : "failed", [.. _timeline], [], data);
    }

    public void Dispose() => _stop.Dispose();
}
