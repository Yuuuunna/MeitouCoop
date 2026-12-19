namespace Meitou.Simulation.Combat;

/// <summary>
/// Immutable clip rules sampled at attack start. Seconds are real time; clip positions are normalised. Zero base duration uses the rig's strike.
/// </summary>
public sealed record MeleeTimeline(float TargetSeconds, float Compensation, float MinimumSeconds, float BaseSeconds = 0,
    float Hold = 0.15f, float Commit = 0, float Start = 0, float End = 1, float MotionScale = 1, float BlendSeconds = 0)
{
    /// <summary>
    /// Optional replacement strike markers, one per blow. Never modify the list after publishing it to a world.
    /// </summary>
    public IReadOnlyList<float>? Strikes { get; init; }

    /// <summary>
    /// Minimum seconds from a held pose to impact, bounded by the active duration.
    /// </summary>
    public float ReleaseSeconds { get; init; }

    /// <summary>
    /// Converts the first marker to an active time budget, changing the preparation before changing the committed cut.
    /// </summary>
    internal SwingWindupTiming Clock(int ticks, int strike, float rate, float dt, int floor, float factor)
    {
        if (strike <= 0) return default;
        int start = Math.Clamp((int)(Start * ticks), 0, strike - 1);
        int commit = Commit > 0 ? (int)MathF.Ceiling(Commit * ticks) : start + (strike - start) * 3 / 5;
        commit = Math.Clamp(commit, start + 1, strike);
        int hold = Math.Clamp((int)(Hold * ticks), start, Math.Min(commit, strike - 1));
        float natural = (strike - start) * dt;
        float active = BaseSeconds > 0 ? BaseSeconds / rate * (strike - start) / strike
            : natural + Math.Max(0, TargetSeconds - natural) * Compensation;
        int target = Math.Max(floor, (int)MathF.Ceiling(Math.Max(MinimumSeconds, active * factor) / dt - 0.00001f));
        target = Math.Max(1, target);
        // Keep at least one tick of preparation. Compress a very long cut only if it cannot fit in the requested budget.
        int prepare = Math.Max(1, target - (strike - commit));
        if (prepare == target && commit < strike) commit = strike;
        var clock = new SwingWindupTiming(strike, target - strike) { Entry = start, Pivot = commit, Prepare = prepare };
        int latest = Math.Max(0, target - (int)MathF.Ceiling(ReleaseSeconds / dt));
        return clock with { Hold = Math.Min(hold, (int)clock.ClipTicks(latest)) };
    }
}
