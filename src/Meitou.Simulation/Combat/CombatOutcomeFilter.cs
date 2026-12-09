using Meitou.Data.Gameplay.Combat;

namespace Meitou.Simulation.Combat;

/// <summary>
/// The original melee blow outcome and the facts available to each ordered filter.
/// </summary>
public readonly record struct BlowOutcomeAsk(long Tick, CharacterId Attacker, CharacterId Defender, CombatTechnique Attack, int Sequence,
    int Blow, int BlowDirection, bool FromBehind, CombatTechnique? Reaction, float ReactionProgress, BlowOutcome Outcome);

/// <summary>
/// Changes a melee blow outcome during serial damage application.
/// </summary>
public interface ICombatOutcomeFilter : ITickSystem
{
    /// <summary>
    /// Returns the outcome to pass to the next filter and damage application.
    /// </summary>
    BlowOutcome DecideOutcome(World world, in BlowOutcomeAsk ask);
}

/// <summary>
/// The ordered serial outcome hooks.
/// </summary>
sealed class CombatOutcomeFilters : IHookHolder
{
    void IHookHolder.Register(ITickSystem system, int systemIndex) => Register(system, systemIndex);
    void IHookHolder.HashFaults(ref StateHasher hash) => HashFaults(ref hash);
    /// <summary>
    /// Registrations and fault state.
    /// </summary>
    readonly SerialHooks<ICombatOutcomeFilter> _hooks = new(0x4F555443, "combat outcome filter");

    /// <summary>
    /// Whether any hook can change an outcome.
    /// </summary>
    internal bool Active => _hooks.Active;

    /// <summary>
    /// Registers an outcome filter in system order.
    /// </summary>
    internal void Register(ITickSystem system, int index) => _hooks.Register(system, index);

    /// <summary>
    /// Hashes faulted registrations.
    /// </summary>
    internal void HashFaults(ref StateHasher hash) => _hooks.HashFaults(ref hash);

    /// <summary>
    /// Passes the outcome through the registered filters.
    /// </summary>
    internal BlowOutcome Pass(World world, BlowOutcomeAsk ask)
    {
        for (int i = 0; i < _hooks.Count; i++)
        {
            if (_hooks.Enabled(i)) ask = ask with { Outcome = Ask(i, world, ask) };
        }

        return ask.Outcome;
    }

    /// <summary>
    /// Validates one answer. A fault disables that registration for the world.
    /// </summary>
    BlowOutcome Ask(int index, World world, in BlowOutcomeAsk ask)
    {
        try
        {
            var answer = _hooks[index].DecideOutcome(world, ask);
            if ((uint)answer <= (uint)BlowOutcome.Missed) return answer;

            _hooks.Disable(index, $"invalid outcome {answer}");
        }
        catch (Exception error)
        {
            if (SimulationExtensions.FactoryOf(_hooks[index]) is { } factory)
                world.ModFaults.Notify($"Mod {factory.Owner}: its {factory.Name} outcome filter failed ({error.GetType().Name}).");

            _hooks.Threw(index, error);
        }

        return ask.Outcome;
    }
}
