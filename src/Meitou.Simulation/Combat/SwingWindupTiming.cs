namespace Meitou.Simulation.Combat;

/// <summary>
/// Replicated melee swing windup stretch and hold parameters carried on <see cref="CharacterSnapshot.Windup"/>. Defaults to all zeros/false so
/// characters without a stretched or manually held swing cost 0 bits on entering and in delta frames.
/// </summary>
/// <param name="OriginalTicks">Authored ticks to the first strike marker before windup stretching (0 when unstretched).</param>
/// <param name="ExtraTicks">Additional windup ticks inserted before the first strike marker (0 when unstretched).</param>
/// <param name="Held">Whether the swing is currently held in manual windup before release.</param>
public readonly record struct SwingWindupSnapshot(ushort OriginalTicks, ushort ExtraTicks, bool Held = false)
{
    /// <summary>
    /// Whether any windup stretch or manual hold is active on this character.
    /// </summary>
    [Replication.WireIgnore]
    public bool IsActive => ExtraTicks != 0 || Held;

    /// <summary>
    /// Visual playback rate factor during the stretched windup phase (<c>0</c> while held, <c>Original / (Original + Extra)</c> while stretched,
    /// <c>1</c> otherwise).
    /// </summary>
    [Replication.WireIgnore]
    public float WindupFactor => Held ? 0f
        : ExtraTicks == 0 || OriginalTicks == 0 ? 1f
        : (float)OriginalTicks / (OriginalTicks + ExtraTicks);
}

/// <summary>
/// An optional melee attack clock stretch up to the first strike marker, followed by the original clip clock shifted by the same delay.
/// </summary>
/// <param name="Original">Authored ticks up to the first strike marker.</param>
/// <param name="Extra">Extra ticks added before the first strike marker.</param>
public readonly record struct SwingWindupTiming(int Original, int Extra)
{
    /// <summary>
    /// Builds a stretch only when the authored first strike, after speed modifiers and tick rounding, arrives earlier than
    /// <paramref name="minimum"/>.
    /// </summary>
    public static SwingWindupTiming AtLeast(int original, int minimum) =>
        original > 0 && minimum > original ? new(original, minimum - original) : default;

    /// <summary>
    /// Converts an authored marker's tick offset to the stretched timeline, rounding up like the original clip clock.
    /// </summary>
    public int Offset(int marker)
    {
        if (Pivot == 0) return Extra == 0 || Original <= 0 || marker >= Original ? marker + Extra
            : (int)(((long)marker * (Original + Extra) + Original - 1) / Original);
        if (marker >= Original) return marker + Extra;
        if (marker <= Entry) return 0;
        if (marker <= Pivot) return (int)Math.Ceiling((double)(marker - Entry) * Prepare / (Pivot - Entry));
        return Prepare + (int)Math.Ceiling((double)(marker - Pivot) * (Original + Extra - Prepare) / (Original - Pivot));
    }

    /// <summary>
    /// Clip ticks at entry, end of preparation, and hold; preparation duration in world ticks. A zero pivot selects the legacy stretch.
    /// </summary>
    internal int Entry { get; init; }

    /// <summary>
    /// Native clip tick at the end of preparation.
    /// </summary>
    internal int Pivot { get; init; }

    /// <summary>
    /// Native clip tick of the held pose.
    /// </summary>
    internal int Hold { get; init; }

    /// <summary>
    /// Simulation ticks spent before the pivot.
    /// </summary>
    internal int Prepare { get; init; }

    /// <summary>
    /// Maps elapsed ticks back to the original clip clock; its two phases meet continuously at the first strike.
    /// </summary>
    public float ClipTicks(long elapsed)
    {
        if (elapsed >= Original + Extra) return elapsed - Extra;
        if (Pivot == 0) return elapsed * Rate(elapsed);
        return elapsed < Prepare ? Entry + elapsed * Rate(elapsed) : Pivot + (elapsed - Prepare) * Rate(elapsed);
    }

    /// <summary>
    /// The current slope of the stretched clip clock for visual interpolation.
    /// </summary>
    public float Rate(long elapsed)
    {
        if (elapsed >= Original + Extra) return 1;
        if (Pivot == 0) return Extra == 0 ? 1 : (float)Original / (Original + Extra);
        return elapsed < Prepare ? (float)(Pivot - Entry) / Prepare : (float)(Original - Pivot) / (Original + Extra - Prepare);
    }

    /// <summary>
    /// Converts this timing and optional <paramref name="held"/> state into the compact <see cref="SwingWindupSnapshot"/> wire value; returns
    /// <c>default</c> when neither stretched nor held so unchanged/inactive characters take 0 bits.
    /// </summary>
    public SwingWindupSnapshot ToSnapshot(bool held = false)
    {
        if (Extra <= 0 && !held) return default;

        ushort orig = (ushort)Math.Clamp(Original, 0, ushort.MaxValue);
        ushort extra = (ushort)Math.Clamp(Extra, 0, ushort.MaxValue);
        return new SwingWindupSnapshot(orig, extra, held);
    }
}
