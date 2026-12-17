namespace Meitou.Simulation.Combat;

/// <summary>
/// Overrides a manually controlled fighter's post-swing waits and the wait after a hit with no stumble clip, in seconds.
/// </summary>
public sealed record ManualMeleeRecovery(float Hit, float Blocked, float Dodged, float Missed, float Interrupted)
{
    /// <summary>
    /// Whether each wait is a finite, nonnegative duration.
    /// </summary>
    internal bool IsValid => Valid(Hit) && Valid(Blocked) && Valid(Dodged) && Valid(Missed) && Valid(Interrupted);

    /// <summary>
    /// The wait for the swing's final outcome.
    /// </summary>
    internal float After(BlowOutcome outcome) => outcome switch
    {
        BlowOutcome.Blocked => Blocked,
        BlowOutcome.Dodged => Dodged,
        BlowOutcome.Missed => Missed,
        _ => Hit,
    };

    /// <summary>
    /// The waits are chosen on the authority and affect the next action's timing.
    /// </summary>
    internal void Hash(ref StateHasher hash)
    {
        hash.Add(Hit);
        hash.Add(Blocked);
        hash.Add(Dodged);
        hash.Add(Missed);
        hash.Add(Interrupted);
    }

    /// <summary>
    /// Validates one wait.
    /// </summary>
    static bool Valid(float seconds) => float.IsFinite(seconds) && seconds >= 0;
}
