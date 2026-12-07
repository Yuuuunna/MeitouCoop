namespace Meitou.Simulation.Combat;

/// <summary>
/// An optional attack clock stretch up to the first strike, then the original clock shifted by the same delay.
/// </summary>
internal readonly record struct SwingWindupTiming(int Original, int Extra)
{
    /// <summary>
    /// Builds a stretch only when the authored strike, after speed modifiers and tick rounding, would come too soon.
    /// </summary>
    internal static SwingWindupTiming AtLeast(int original, int minimum) => minimum > original ? new(original, minimum - original) : default;

    /// <summary>
    /// Converts an authored marker's tick offset to the stretched timeline, rounding up like the original clip clock.
    /// </summary>
    internal int Offset(int marker) => Extra == 0 || marker >= Original
        ? marker + Extra
        : (int)(((long)marker * (Original + Extra) + Original - 1) / Original);

    /// <summary>
    /// Maps elapsed ticks back to the original clip clock; its two phases meet at the first strike.
    /// </summary>
    internal float ClipTicks(long elapsed) => Extra == 0 || elapsed >= Original + Extra
        ? elapsed - Extra
        : elapsed * ((float)Original / (Original + Extra));

    /// <summary>
    /// The current slope of the stretched clip clock for visual interpolation.
    /// </summary>
    internal float Rate(long elapsed) => Extra == 0 || elapsed >= Original + Extra ? 1 : (float)Original / (Original + Extra);
}
