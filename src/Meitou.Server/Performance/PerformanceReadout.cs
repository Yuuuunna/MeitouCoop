namespace Meitou.Server;

/// <summary>Expensive sorting only runs on operator request.</summary>
internal static class PerformanceReadout
{
    /// <summary>Use a real-time window including slow or empty intervals.</summary>
    internal static void Print(string verb, Pulse[] pulses)
    {
        var latest = pulses[^1];
        var host = latest.Host;
        var owner = latest.Owner;
        var recent = pulses.Where(p => p.At > latest.At - 10_000).ToArray();
        double seconds = recent.Sum(p => p.Duration) / 1000;
        if (verb is "tps" or "health")
        {
            var ticks = recent.SelectMany(p => p.Owner.Ticks).Select(t => t.Ms).Order().ToArray();
            double Percentile(double fraction) => ticks.Length == 0 ? 0 : ticks[(int)Math.Ceiling(ticks.Length * fraction) - 1];
            Console.WriteLine($"TPS={ticks.Length / seconds:F1} target={30 * owner.Speed:F0} p95={Percentile(.95):F1}ms " +
                $"p99={Percentile(.99):F1}ms max={Percentile(1):F1}ms debt={owner.Debt:F3}s queue={owner.Queue}");
        }
        if (verb is "gc" or "health")
            Console.WriteLine($"GC({seconds:F1}s) gen0/1/2={recent.Sum(p => p.Host.Gen0)}/{recent.Sum(p => p.Host.Gen1)}/{recent.Sum(p => p.Host.Gen2)} " +
                $"pause={recent.Sum(p => p.Host.Pause):F1}ms alloc={recent.Sum(p => p.Host.Allocated) / seconds / 1048576:F1}MiB/s heap={host.HeapMiB}MiB");
        if (verb == "health")
            Console.WriteLine($"CPU process={host.Cpu:F1}% host={host.SystemCpu?.ToString("F1") ?? "n/a"}% RSS={host.WorkingMiB}MiB " +
                $"pool={host.Threads} pending={host.Pending} sample={latest.Duration:F1}ms");
        if (verb is "health" or "regions") PrintRegions(owner.Regions, verb == "regions");
        if (verb is not ("health" or "bandwidth")) return;
        Console.WriteLine($"Players={latest.Online} tx/rx KiB/s game={latest.Sent:F1}/{latest.Received:F1} host={host.Tx:F1}/{host.Rx:F1}");
        if (verb == "bandwidth")
            foreach (var p in latest.Players.OrderByDescending(p => p.Tx + p.Rx))
                Console.WriteLine($"{p.Player} {p.Transport} tx/rx={p.Tx:F1}/{p.Rx:F1} KiB/s outstanding={p.Outstanding}B queued={p.Queued}B");
    }

    /// <summary>
    /// Prints the per-source zone demand breakdown and active simulated entity counts.
    /// </summary>
    static void PrintRegions(Simulation.RegionDemandTelemetry? telemetry, bool explicitRequest)
    {
        if (telemetry is not { } r)
        {
            if (explicitRequest) Console.WriteLine("Regions telemetry unavailable.");
            return;
        }

        Console.WriteLine($"Regions active={r.ActiveZones} ready={r.ReadyZones} player={r.Player} outer-sim={r.FastHopSimulated} preload={r.FastHopPreload} " +
            $"combat={r.Combat} work={r.Work} prod={r.Production} base={r.Base} town={r.Town} prep={r.Preparation} " +
            $"entities={r.ActiveEntities}/{r.TotalEntities}");
    }

    /// <summary>Reject malformed commands before starting any provider.</summary>
    internal static bool Options(string[] parts, out int timeout, out int threshold, out bool alloc)
    {
        timeout = 30;
        threshold = 0;
        alloc = false;
        if (parts.Length < 3 || parts[2] != "start") return false;
        for (int i = 3; i < parts.Length; i++)
        {
            string flag = parts[i];
            if (flag == "--alloc") { alloc = true; continue; }
            if (++i >= parts.Length || !int.TryParse(parts[i], out int value) || value <= 0) return false;
            if (flag == "--only-ticks-over") threshold = value;
            else if (flag == "--timeout" && value <= 120) timeout = value;
            else return false;
        }
        return true;
    }
}
