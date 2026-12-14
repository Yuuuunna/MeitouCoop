using System.Diagnostics;
using System.Threading.Channels;
using Meitou.Diagnostics;

namespace Meitou.Server;

/// <summary>One watchdog per dedicated server. No simulation, network-publisher, file writer or thread-pool scheduling dependency.</summary>
internal sealed class ServerPerformance : IDisposable
{
    readonly DiagnosticSession _session;
    readonly PerformanceSettings _settings;
    readonly IncidentStore _store;
    readonly HostCounters _host = new();
    readonly Lock _connections = new();
    volatile TrafficProbe[] _peers = [];
    readonly ManualResetEventSlim _stop = new();
    readonly Task _sampler;
    readonly Channel<string[]> _commands = Channel.CreateBounded<string[]>(8);
    IncidentHistory _history;
    ProfileCapture? _profile;
    double _nextProfile, _previous;
    long _epoch = -1;
    string? _failure;
    internal OwnerHistory Owner { get; } = new();

    /// <summary>The watchdog exclusively owns interval and trigger state.</summary>
    internal ServerPerformance(DiagnosticSession session, PerformanceSettings settings)
    {
        _session = session;
        _settings = settings;
        _store = new(session.Store.Root, session.Run, settings);
        _history = History();
        _sampler = Task.Factory.StartNew(Run, TaskCreationOptions.LongRunning);
    }

    IncidentHistory History() => new(_settings) { Freeze = () => _session.Snapshot(Guid.NewGuid(), new(), "performance").Events };

    /// <summary>Maintain the authenticated connection index on join/leave, never search the world for connections.</summary>
    internal IDisposable Watch(TrafficProbe probe)
    {
        lock (_connections) _peers = [.. _peers, probe];
        return new Registration(this, probe);
    }

    sealed class Registration(ServerPerformance server, TrafficProbe probe) : IDisposable
    {
        public void Dispose()
        {
            lock (server._connections) server._peers = server._peers.Where(p => p != probe).ToArray();
        }
    }

    /// <summary>Only expensive jobs cross the owner lock a second time.</summary>
    internal void Job(string origin, double wait, double execute)
    {
        if (_session.Recorder.Enabled) Owner.Job(origin, wait, execute, _session.Epoch);
    }

    /// <summary>Route existing diagnostic commands unchanged. Print readouts on the sampler's next pulse.</summary>
    internal bool Command(string[] parts)
    {
        if (parts.Length < 2) return false;
        string verb = parts[1].ToLowerInvariant();
        if (verb == "incidents")
        {
            foreach (var file in _store.Files().Take(20)) Console.WriteLine($"{file.Length / 1024} KiB {file.FullName}");
            Console.WriteLine("Latest this run: " + (_store.Latest ?? "none"));
            return true;
        }
        if (verb is not ("health" or "tps" or "gc" or "bandwidth" or "regions" or "profiler" or "report" or "status")) return false;
        if (!_commands.Writer.TryWrite(parts)) Console.Error.WriteLine("Performance command queue full.");
        return verb != "status";
    }

    /// <summary>Real elapsed time is authoritative. Never catch up missed intervals with invented samples.</summary>
    void Run()
    {
        while (!_stop.Wait(250))
        {
            try
            {
                Poll();
            }
            catch (Exception ex)
            {
                if (_failure != ex.Message) Console.Error.WriteLine("Performance sample failed: " + ex);
                _failure = ex.Message;
            }
        }
        _profile?.Stop();
        if (_profile is not null) FinishProfile();
        Close("shutdown");
    }

    /// <summary>Seal on disable and rebaseline all counters across recorder epochs.</summary>
    void Poll()
    {
        double now = OwnerHistory.Ms(Stopwatch.GetTimestamp());
        long epoch = _session.Epoch;
        bool enabled = _session.Recorder.Enabled;
        if (_epoch != epoch)
        {
            Close("disabled");
            _history = History();
            if (enabled) _host.Read(1);
            _previous = now;
            _epoch = epoch;
        }
        if (enabled && now > _previous) Sample(now);
        if (_profile?.Complete == true) FinishProfile();
        while (_commands.Reader.TryRead(out var command)) Dispatch(command, now, enabled);
    }

    /// <summary>Combine all transport deltas before limiting report detail to the busiest connections.</summary>
    void Sample(double now)
    {
        double duration = now - _previous;
        double seconds = duration / 1000;
        var host = _host.Read(seconds);
        var owner = Owner.Read(_epoch, now);
        var peers = _peers;
        TrafficSlice[] players = peers.Length == 0 ? [] : new TrafficSlice[peers.Length];
        double sent = 0, received = 0;
        for (int i = 0; i < peers.Length; i++)
        {
            var traffic = peers[i].Read(_epoch, seconds);
            players[i] = traffic;
            sent += traffic.Tx;
            received += traffic.Rx;
        }
        _previous = now;
        if (_session.Epoch != _epoch || _stop.IsSet) return;
        if (players.Length > 32) players = players.OrderByDescending(p => p.Tx + p.Rx).Take(32).ToArray();
        var pulse = new Pulse(now, duration, host, owner, players, peers.Length, sent, received);
        var alarm = _history.Detect(pulse);
        var report = _history.Add(pulse, alarm);
        if (report is not null) _store.Save(report);
        _profile?.Add(pulse);
        const Alarm stackSignals = Alarm.Cpu | Alarm.Host | Alarm.Tick | Alarm.Owner | Alarm.Debt | Alarm.GC | Alarm.Pool;
        if (!_settings.AutoProfile || (alarm & stackSignals) == 0) return;
        if (_profile is not null || now < _nextProfile) return;
        _profile = new(now, $"Profile {_history.Active ?? report?.Id:N} {alarm}", _history.Recent(), 6, allocations: (alarm & Alarm.GC) != 0)
        {
            IncidentId = _history.Active
        };
        _nextProfile = now + 300_000;
    }

    void Close(string state)
    {
        if (_history.Finish(state) is { } report) _store.Save(report);
        _profile?.Stop();
    }

    void FinishProfile()
    {
        using var profile = _profile!;
        _profile = null;
        var report = profile.Result();
        if (report.Profile!.Failure is { } error) _failure = error;
        var attached = profile.IncidentId is { } id ? _history.Attach(id, report.Profile) : null;
        _store.Save(attached ?? report);
    }

    /// <summary>Commands operate on immutable interval snapshots, independent of gameplay locks.</summary>
    void Dispatch(string[] parts, double now, bool enabled)
    {
        string verb = parts[1].ToLowerInvariant();
        if (verb == "status")
        {
            Console.WriteLine($"Performance incident={_history.Active?.ToString("N") ?? "none"} profiler={(_profile is null ? "idle" : "running")} " +
                $"samplerError={_failure ?? "none"} adapterError={_host.NetworkError ?? "none"} writerError={_store.Error ?? "none"}");
            return;
        }
        if (!enabled) { Console.WriteLine("Diagnostics off."); return; }
        if (verb == "profiler") { ProfileCommand(parts, now); return; }
        var pulses = _history.Recent();
        if (pulses.Length == 0) { Console.WriteLine("Waiting for first performance sample."); return; }
        if (verb == "report")
        {
            _store.Save(new(Guid.NewGuid(), pulses[0].At, now, "Manual", "snapshot", pulses, _history.Freeze!()));
            return;
        }
        PerformanceReadout.Print(verb, pulses);
    }

    /// <summary>Bound manual duration to the in-memory profile budget.</summary>
    void ProfileCommand(string[] parts, double now)
    {
        if (parts.Length == 3 && parts[2] == "stop") { _profile?.Stop(); return; }
        if (parts.Length == 3 && parts[2] == "info") { Console.WriteLine(_profile is null ? "Profiler idle." : "Profiler running."); return; }
        if (!PerformanceReadout.Options(parts, out int timeout, out int threshold, out bool alloc))
        {
            Console.WriteLine("diagnostics profiler start [--timeout 1..120] [--only-ticks-over MS] [--alloc] | stop | info");
            return;
        }
        if (_profile is not null) { Console.WriteLine("Profiler already running."); return; }
        _profile = new(now, "Profile manual", _history.Recent(), timeout, threshold, alloc);
        _nextProfile = now + timeout * 1000 + 30_000;
        Console.WriteLine($"Profiler started for up to {timeout}s. Stack times include waiting.");
    }

    /// <summary>Stop before the deliberate final checkpoint, which would otherwise register as a stall.</summary>
    internal void Stop() => _stop.Set();

    public void Dispose()
    {
        Stop();
        _sampler.GetAwaiter().GetResult();
        _stop.Dispose();
        _host.Dispose();
        _store.Dispose();
    }
}
