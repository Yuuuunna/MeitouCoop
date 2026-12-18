using System.Numerics;
using Meitou.Simulation.Movement;

namespace Meitou.Simulation;

/// <summary>
/// Presentation of an authority-published line over a character's head.
/// </summary>
public enum SpeechStyle
{
    /// <summary>
    /// Normal conversational volume and reach.
    /// </summary>
    Normal,

    /// <summary>
    /// Quiet close-range speech.
    /// </summary>
    Whisper,

    /// <summary>
    /// Loud long-range shout.
    /// </summary>
    Shout,
}

/// <summary>
/// A short-lived pause leaves the underlying route intact. Serial phases own the map. Movement workers only read it.
/// </summary>
public sealed class TalkPauses(World world)
{
    /// <summary>
    /// A listener's target, expiry and initial blood percentage for detecting damage outside combat.
    /// </summary>
    readonly record struct Pause(CharacterId Target, long Until, float Health);

    /// <summary>
    /// Active pauses in stable character order.
    /// </summary>
    readonly SortedList<CharacterId, Pause> _active =
        new(Comparer<CharacterId>.Create((a, b) => a.Slot != b.Slot ? a.Slot.CompareTo(b.Slot) : a.Generation.CompareTo(b.Generation)));

    /// <summary>
    /// Whether ordinary combat contacts must be reported for interruption.
    /// </summary>
    public bool Active => _active.Count > 0;

    /// <summary>
    /// Grants a pause of up to thirty seconds to an available listener.
    /// </summary>
    public bool Give(CharacterId who, CharacterId target, int ticks)
    {
        var table = world.Characters;
        if (who == target || ticks <= 0 || ticks > MathF.Ceiling(30 / world.TickSeconds) || world.StartProvenance.IsProtected(who)
            || !TryParticipant(table, who, out var listener, out var hot)
            || !TryParticipant(table, target, out var speaker, out _) || speaker.Medical is { Incapacitated: true }
            || !Available(listener, hot)) return false;

        _active[who] = new(target, world.Tick + ticks, hot.Health);
        return true;
    }

    /// <summary>
    /// Resolves both halves of a participant from the current phase, never mixing a recycled cold slot with the prior hot generation.
    /// </summary>
    static bool TryParticipant(CharacterTable table, CharacterId id,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CharacterCold? cold, out CharacterHot hot)
    {
        cold = null;
        hot = default;
        bool outside = table.Phase == TablePhase.Outside;
        if (outside ? !table.IsAlive(id) : !table.TryResolveNext(id, out _)) return false;
        if (table.Cold(id.Slot) is not { DiedTick: < 0 } body || body.Id != id) return false;

        cold = body;
        hot = (outside ? table.Previous : table.Next)[id.Slot];
        return true;
    }

    /// <summary>
    /// A listener must be conscious, free to move and outside combat, flight or urgent work.
    /// </summary>
    static bool Available(CharacterCold cold, in CharacterHot hot) =>
        cold.DiedTick < 0 && cold.Medical is not { Incapacitated: true } && !cold.InCombat && !cold.Fleeing && cold.CarriedBy.IsNone
        && (CharacterTask)hot.Task is CharacterTask.Idle or CharacterTask.Wander or CharacterTask.Follow or CharacterTask.GoTo;

    /// <summary>
    /// Interrupts the listener on a hit or manual instruction.
    /// </summary>
    /// <summary>
    /// Alias for <see cref="Give"/> granting a temporary dialogue pause to <paramref name="who"/> facing <paramref name="target"/>.
    /// </summary>
    public bool GiveTalkPause(CharacterId who, CharacterId target, int ticks) => Give(who, target, ticks);

    public void Cancel(CharacterId who) => _active.Remove(who);

    /// <summary>
    /// Alias for <see cref="Cancel"/> ending any active dialogue pause on <paramref name="who"/>.
    /// </summary>
    public void EndTalkPause(CharacterId who) => Cancel(who);

    /// <summary>
    /// Removes invalid or interrupted pauses before movement.
    /// </summary>
    public void Prune()
    {
        if (!Active) return;

        var table = world.Characters;
        for (int i = _active.Count - 1; i >= 0; i--)
            if (!StillAvailable(table, _active.Keys[i], _active.Values[i])) _active.RemoveAt(i);
    }

    /// <summary>
    /// Checks both sides of a dialogue pause against the current simulation state.
    /// </summary>
    bool StillAvailable(CharacterTable table, CharacterId who, Pause pause)
    {
        if (pause.Until <= world.Tick || world.StartProvenance.IsProtected(who)
            || !TryParticipant(table, who, out var listener, out var hot)
            || !TryParticipant(table, pause.Target, out var speaker, out _) || speaker.Medical is { Incapacitated: true }) return false;

        return Available(listener, hot) && !(hot.Health < pause.Health);
    }

    /// <summary>
    /// Applies standing and facing in this listener's own movement partition, using the other slot's immutable position.
    /// </summary>
    public bool Hold(int slot, in CharacterHot previous, ref CharacterHot next, CharacterCold cold)
    {
        if (!Active || !_active.TryGetValue(new(slot, previous.Generation), out var pause) || !Available(cold, next)) return false;

        var table = world.Characters;
        if (!table.IsAlive(pause.Target)) return false;

        var direction = table.Previous[pause.Target.Slot].Position - previous.Position;
        cold.AgentSpeed = 0;
        next.Velocity = Vector3.Zero;
        next.Animation = 0;
        next.AnimationTime = previous.Animation == 0 ? previous.AnimationTime + world.StepSeconds(slot) : 0;
        if (direction.X != 0 || direction.Z != 0) next.Yaw = StrictMathF.Atan2(direction.X, direction.Z);
        return true;
    }

    /// <summary>
    /// Hash every remaining movement-affecting pause.
    /// </summary>
    public void Hash(ref StateHasher hash)
    {
        foreach (var (id, pause) in _active)
        {
            hash.Add(id);
            hash.Add(pause.Target);
            hash.Add(pause.Until);
            hash.Add(pause.Health);
        }
    }
}
