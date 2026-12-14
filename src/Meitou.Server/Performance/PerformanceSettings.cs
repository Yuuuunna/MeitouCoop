namespace Meitou.Server;

/// <summary>Operator thresholds in real time. Zero disables a bandwidth trigger. Percentages refer to total available capacity.</summary>
public sealed record PerformanceSettings
{
    /// <summary>Maximum simulation pass duration before an incident.</summary>
    public int TickMs { get; init; } = 100;
    /// <summary>Owner jobs, queue delay and missing heartbeats.</summary>
    public int StallMs { get; init; } = 250;
    /// <summary>Accumulated GC suspension in one sample interval.</summary>
    public int PauseMs { get; init; } = 50;
    /// <summary>Two consecutive high host or process CPU intervals.</summary>
    public int CpuPercent { get; init; } = 90;
    /// <summary>Individual short-window bidirectional rate. Separate from the sustained ten-second trigger.</summary>
    public double PlayerKiBps { get; init; } = 100;
    /// <summary>All authenticated transports combined, or the host interfaces combined.</summary>
    public double TotalKiBps { get; init; } = 2048;
    /// <summary>Allow bounded automatic managed stack sampling on CPU and stall incidents.</summary>
    public bool AutoProfile { get; init; } = true;
    /// <summary>Local reports share a count and byte budget.</summary>
    public int Retain { get; init; } = 48;
    /// <summary>Disk budget in MiB.</summary>
    public int BudgetMiB { get; init; } = 512;

    /// <summary>Reject impossible or unbounded settings before serving.</summary>
    internal void Validate()
    {
        if (TickMs <= 0 || StallMs <= 0 || PauseMs <= 0) throw new InvalidDataException("Performance durations must be positive.");
        if (CpuPercent is < 1 or > 100) throw new InvalidDataException("Performance.CpuPercent must be 1–100.");
        if (PlayerKiBps < 0 || TotalKiBps < 0) throw new InvalidDataException("Performance bandwidth must be non-negative.");
        if (Retain is < 1 or > 512 || BudgetMiB is < 16 or > 4096) throw new InvalidDataException("Invalid performance report budget.");
    }
}
