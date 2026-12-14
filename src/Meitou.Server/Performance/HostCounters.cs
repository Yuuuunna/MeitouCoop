using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Meitou.Server;

/// <summary>Host interface totals include traffic outside the game. Null means unavailable or a discontinuity.</summary>
internal readonly record struct HostSlice(double Cpu, double? SystemCpu, double? Tx, double? Rx,
    long WorkingMiB, long HeapMiB, long Allocated, double Pause, int Gen0, int Gen1, int Gen2, int Threads, long Pending, long Completed);

/// <summary>Counter deltas with actual elapsed time. Re-enumerate interfaces occasionally, never on a gameplay thread.</summary>
internal sealed class HostCounters : IDisposable
{
    readonly Process _process = Process.GetCurrentProcess();
    NetworkInterface[] _interfaces = [];
    long _sent, _received, _allocated, _completed;
    ulong _busy, _total;
    double _cpu, _pause;
    int _refresh, _gen0, _gen1, _gen2;
    double _retryAt;
    internal string? NetworkError { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    /// <summary>Return cumulative busy and total times in the platform's own units.</summary>
    static (ulong Busy, ulong Total) SystemTimes()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) throw new System.ComponentModel.Win32Exception();
            return (kernel + user - idle, kernel + user);
        }
        if (!OperatingSystem.IsLinux()) return default;
        using var file = File.OpenText("/proc/stat");
        var values = file.ReadLine()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ulong busy = ulong.Parse(values[1]) + ulong.Parse(values[2]) + ulong.Parse(values[3]) + ulong.Parse(values[6]) + ulong.Parse(values[7]);
        return (busy, busy + ulong.Parse(values[4]) + ulong.Parse(values[5]) + ulong.Parse(values[8]));
    }

    /// <summary>Rates in KiB/s. Skip deltas across a change of active interfaces.</summary>
    (double? Tx, double? Rx) Network(double seconds)
    {
        bool changed = false;
        if (_refresh++ % 120 == 0)
        {
            var current = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();
            changed = !current.Select(n => n.Id).SequenceEqual(_interfaces.Select(n => n.Id));
            _interfaces = current;
        }
        long sent = 0, received = 0;
        foreach (var adapter in _interfaces)
        {
            var stats = adapter.GetIPStatistics();
            sent += stats.BytesSent;
            received += stats.BytesReceived;
        }
        long tx = sent - _sent, rx = received - _received;
        (_sent, _received) = (sent, received);
        if (changed || _interfaces.Length == 0 || Math.Min(tx, rx) < 0) return default;
        return (tx / 1024d / seconds, rx / 1024d / seconds);
    }

    /// <summary>An interface can disappear between discovery and reading. Keep CPU/owner sampling live and mark missing rates.</summary>
    (double? Tx, double? Rx) Interfaces(double seconds)
    {
        if (Environment.TickCount64 < _retryAt) return default;
        try
        {
            var rates = Network(seconds);
            NetworkError = null;
            return rates;
        }
        catch (Exception ex) when (ex is NetworkInformationException or IOException or PlatformNotSupportedException)
        {
            NetworkError = ex.Message;
            Console.Error.WriteLine("Performance interface sampling failed: " + ex.Message);
            _interfaces = [];
            _refresh = 0;
            _retryAt = Environment.TickCount64 + 30000;
            return default;
        }
    }

    /// <summary>Seed once after each enable, discarding the initial cumulative values.</summary>
    internal HostSlice Read(double seconds)
    {
        var (busy, total) = SystemTimes();
        double? system = total > _total && busy >= _busy ? 100d * (busy - _busy) / (total - _total) : null;
        (_busy, _total) = (busy, total);
        _process.Refresh();
        double cpu = _process.TotalProcessorTime.TotalSeconds, pause = GC.GetTotalPauseDuration().TotalMilliseconds;
        long allocated = GC.GetTotalAllocatedBytes(), completed = ThreadPool.CompletedWorkItemCount;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var (tx, rx) = Interfaces(seconds);
        var sample = new HostSlice(100 * (cpu - _cpu) / seconds / Environment.ProcessorCount, system, tx, rx,
            Environment.WorkingSet >> 20, GC.GetTotalMemory(false) >> 20, allocated - _allocated, pause - _pause,
            g0 - _gen0, g1 - _gen1, g2 - _gen2, ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount, completed - _completed);
        (_cpu, _pause, _allocated, _completed) = (cpu, pause, allocated, completed);
        (_gen0, _gen1, _gen2) = (g0, g1, g2);
        return sample;
    }

    public void Dispose() => _process.Dispose();
}
