using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.Loader;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;
using Microsoft.Diagnostics.Tracing.Parsers;

namespace Meitou.Server;

/// <summary>Wall-time samples and sampled allocations, separated from measured per-thread CPU milliseconds.</summary>
internal sealed record StackProfile(double Start, double End, int Threshold, string[][] Stacks, StackCount[] Counts,
    Dictionary<int, double> CpuMs, long Lost, int Unresolved, int Omitted, string? Failure = null);

/// <summary>Aggregated by native thread, quarter second, type and interned stack.</summary>
internal readonly record struct StackCount(int Thread, double At, int Stack, string Kind, long Value);

/// <summary>One short, bounded EventPipe session. No profiler thread or runtime providers when inactive.</summary>
internal sealed class ManagedProfiler
{
    readonly record struct Hit(double At, int Thread, int Stack, string Kind, long Amount);
    // Only a tick-filtered session needs individual timestamps until the owner confirms each interval.
    readonly List<Hit> _hits = [];
    readonly Dictionary<(int Thread, double At, int Stack, string Kind), long> _totals = [];
    bool _filterTicks;
    readonly List<string[]> _stacks = [];
    readonly Dictionary<CallStackIndex, int> _index = [];
    readonly Dictionary<CodeAddressIndex, string> _names = [];
    readonly Dictionary<string, string> _mods = new(StringComparer.OrdinalIgnoreCase);
    int _unresolved, _omitted;

    /// <summary>Resolve mod load contexts once per capture, without paths.</summary>
    void FindMods()
    {
        foreach (var context in AssemblyLoadContext.All.Where(c => c.Name?.StartsWith("mod ", StringComparison.Ordinal) == true))
            foreach (var assembly in context.Assemblies)
                _mods[assembly.GetName().Name!] = context.Name!;
    }

    /// <summary>Measure actual CPU separately. Terminated threads may disappear between enumeration and query.</summary>
    static Dictionary<int, double> ThreadCpu()
    {
        using var process = Process.GetCurrentProcess();
        var times = new Dictionary<int, double>();
        foreach (ProcessThread thread in process.Threads)
        {
            using var owned = thread;
            try
            {
                times.Add(thread.Id, thread.TotalProcessorTime.TotalMilliseconds);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine($"Profiler skipped unavailable thread {thread.Id}: {error.Message}");
            }
        }
        return times;
    }

    /// <summary>Start the bounded reader away from the sampler. Stop from another thread even if the stream has gone quiet.</summary>
    internal StackProfile Run(int threshold, bool allocations, CancellationToken stop, Func<TickSpan[]> ticks)
    {
        double start = OwnerHistory.Ms(Stopwatch.GetTimestamp());
        _filterTicks = threshold > 0;
        FindMods();
        var cpu = ThreadCpu();
        var client = new DiagnosticsClient(Environment.ProcessId);
        long keywords = (long)(ClrTraceEventParser.Keywords.Jit | ClrTraceEventParser.Keywords.Loader);
        if (allocations) keywords |= (long)ClrTraceEventParser.Keywords.GC;
        EventPipeProvider[] providers =
        [
            new(ClrTraceEventParser.ProviderName, EventLevel.Verbose, keywords),
            new(SampleProfilerTraceEventParser.ProviderName, EventLevel.Informational)
        ];
        using var session = client.StartEventPipeSession(providers, requestRundown: false, circularBufferMB: 8);
        using var source = TraceLog.CreateFromEventPipeSession(session, TraceLog.EventPipeRundownConfiguration.Enable(client));
        var samples = new SampleProfilerTraceEventParser(source);
        samples.ThreadSample += e => Add(e, e.Type == ClrThreadSampleType.Managed ? "managed" : "external", 1);
        if (allocations) source.Clr.GCAllocationTick += e => Add(e, "alloc " + e.TypeName, e.AllocationAmount64);
        Exception? stopError = null;
        using var stopReader = stop.Register(() =>
        {
            try
            {
                session.Stop();
            }
            catch (Exception ex)
            {
                stopError = ex;
                source.StopProcessing();
            }
        });
        source.Process();
        if (stopError is not null) throw new InvalidOperationException("EventPipe stop failed.", stopError);
        double end = OwnerHistory.Ms(Stopwatch.GetTimestamp());
        var used = ThreadCpu().Where(p => cpu.ContainsKey(p.Key) && p.Value > cpu[p.Key]).ToDictionary(p => p.Key, p => p.Value - cpu[p.Key]);
        if (_filterTicks) Filter(threshold, ticks());
        var counts = _totals.Select(k => new StackCount(k.Key.Thread, k.Key.At, k.Key.Stack, k.Key.Kind, k.Value)).ToArray();
        return new(start, end, threshold, [.. _stacks], counts, used, source.EventsLost, _unresolved, _omitted);
    }

    /// <summary>Intern stacks once. Stop growing at the budget and surface omissions in the report.</summary>
    void Add(TraceEvent e, string kind, long amount)
    {
        if (_hits.Count >= 250_000 || _totals.Count >= 100_000) { _omitted++; return; }
        var key = e.CallStackIndex();
        if (key == CallStackIndex.Invalid) { _unresolved++; return; }
        if (!_index.TryGetValue(key, out int index))
        {
            if (_stacks.Count >= 4096) { _omitted++; return; }
            index = _stacks.Count;
            _index.Add(key, index);
            _stacks.Add(Frames(e.CallStack()));
        }
        // Trace-relative time cannot be compared with the owner clock across provider sessions.
#pragma warning disable CS0618
        var hit = new Hit(OwnerHistory.Ms(e.TimeStampQPC), e.ThreadID, index, kind, amount);
#pragma warning restore CS0618
        if (_filterTicks) _hits.Add(hit);
        else Count(hit);
    }

    /// <summary>Root first, with assembly labels and no source filenames.</summary>
    string[] Frames(TraceCallStack? stack)
    {
        var names = new List<string>();
        for (; stack is not null && names.Count < 64; stack = stack.Caller)
        {
            var code = stack.CodeAddress;
            if (!_names.TryGetValue(code.CodeAddressIndex, out string? label))
            {
                var module = code.ModuleName ?? "";
                if (module.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) module = module[..^4];
                string prefix = _mods.TryGetValue(module, out string? mod) ? mod + "/" + module : module;
                var method = code.FullMethodName;
                label = string.IsNullOrEmpty(method) ? $"[unresolved 0x{code.Address:x}]" : $"{prefix}!{method}";
                _names.Add(code.CodeAddressIndex, label);
            }
            names.Add(label);
        }
        names.Reverse();
        return [.. names];
    }

    /// <summary>Only actual slow tick intervals on the matching owner thread qualify. Never guess which worker ran a tick.</summary>
    void Filter(int threshold, TickSpan[] ticks)
    {
        var windows = ticks.Where(t => t.Ms > threshold).OrderBy(t => t.End).ToArray();
        int i = 0;
        foreach (var hit in _hits.OrderBy(h => h.At))
        {
            while (i < windows.Length && windows[i].End < hit.At) i++;
            if (i == windows.Length) break;
            if (Contains(windows[i], hit.Thread, hit.At)) Count(hit);
        }
    }

    /// <summary>Coalesce repeated observations instead of retaining the full runtime event stream.</summary>
    void Count(Hit hit)
    {
        var key = (hit.Thread, Math.Floor(hit.At / 250) * 250, hit.Stack, hit.Kind);
        _totals[key] = _totals.GetValueOrDefault(key) + hit.Amount;
    }

    internal static bool Contains(TickSpan tick, int thread, double at) => tick.Thread == thread && at >= tick.End - tick.Ms && at <= tick.End;
}
