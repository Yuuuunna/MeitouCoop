namespace Meitou.Simulation;

/// <summary>
/// The simulation state visible to a runtime boundary callback.
/// </summary>
internal enum RuntimeBoundaryPhase
{
    /// <summary>
    /// Explicit synchronization, including paused commands and world binding.
    /// </summary>
    Explicit,

    /// <summary>
    /// Commands have run, before schedule and movement.
    /// </summary>
    AfterInputs,

    /// <summary>
    /// The tick's state and calendar are committed, before publication.
    /// </summary>
    TickEnd,
}
