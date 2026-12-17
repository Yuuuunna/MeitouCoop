using Meitou.Data.Gameplay.Combat;

namespace Meitou.Simulation.Combat;

/// <summary>
/// The original attack choice and query, plus the next attack sequence.
/// </summary>
public readonly record struct AttackChoiceAsk(
    long Tick,
    CharacterId Attacker,
    CharacterId Defender,
    int Sequence,
    AttackQuery Query,
    int Technique);

/// <summary>
/// Changes the attack technique index during the parallel combat phase.
/// </summary>
public interface ICombatAttackFilter : ITickSystem
{
    /// <summary>
    /// Returns a melee attack index or -1 to skip the attack.
    /// </summary>
    int Attack(World world, in AttackChoiceAsk ask);
}

/// <summary>
/// Ordered, concurrent attack-choice hooks.
/// </summary>
sealed class CombatAttackFilters : IHookHolder
{
    /// <summary>
    /// Registrations and fault state.
    /// </summary>
    readonly ParallelHooks<ICombatAttackFilter> _hooks = new(0x41545446, "combat attack filter");

    /// <summary>
    /// Whether any hook can change an attack choice.
    /// </summary>
    internal bool Active => _hooks.Active;

    /// <summary>
    /// Registers an attack filter in system order.
    /// </summary>
    void IHookHolder.Register(ITickSystem system, int systemIndex) => Register(system, systemIndex);

    /// <summary>
    /// Hashes faulted registrations.
    /// </summary>
    void IHookHolder.HashFaults(ref StateHasher hash) => HashFaults(ref hash);

    /// <summary>
    /// Registers an attack filter in system order.
    /// </summary>
    internal void Register(ITickSystem system, int index)
    {
        if (system is ICombatAttackFilter hook) _hooks.Add(hook, system, index);
    }

    /// <summary>
    /// Hashes faulted registrations.
    /// </summary>
    internal void HashFaults(ref StateHasher hash) => _hooks.HashFaults(ref hash);

    /// <summary>
    /// Passes an attack choice through the registered filters.
    /// </summary>
    internal int Pass(World world, IReadOnlyList<CombatTechnique> techniques, AttackChoiceAsk ask)
    {
        for (int i = 0; i < _hooks.Count; i++)
        {
            if (_hooks.Asked(i, ask.Tick)) ask = ask with { Technique = Ask(i, world, techniques, ask) };
        }

        return ask.Technique;
    }

    /// <summary>
    /// Validates one answer and records faults at the current tick.
    /// </summary>
    int Ask(int index, World world, IReadOnlyList<CombatTechnique> techniques, in AttackChoiceAsk ask)
    {
        try
        {
            int answer = _hooks[index].Attack(world, ask);
            if (answer == -1 || IsAttack(techniques, answer)) return answer;

            _hooks.Fault(index, ask.Tick, "invalid attack technique");
        }
        catch (Exception error)
        {
            _hooks.Threw(index, ask.Tick, error);
        }

        return ask.Technique;
    }

    /// <summary>
    /// Whether the index identifies an attack technique.
    /// </summary>
    internal static bool IsAttack(IReadOnlyList<CombatTechnique> techniques, int index) =>
        (uint)index < (uint)techniques.Count && techniques[index] is { IsBlock: false, IsDodge: false };
}
