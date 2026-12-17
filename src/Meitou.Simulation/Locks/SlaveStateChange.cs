namespace Meitou.Simulation.Locks;

/// <summary>
/// A character's slave status, owning faction or master squad changing (<see cref="ISlaveStateObserver"/>): the tick, the character, its
/// <see cref="CharacterCold.SlaveState"/> before and after (0 free, 1 enslaved, 2 escaped), its <see cref="CharacterCold.SlaveOwner"/> faction
/// before and after, and its <see cref="CharacterCold.SlaveMaster"/> squad id after.
/// </summary>
public readonly record struct SlaveStateChange(
    long Tick,
    CharacterId Character,
    byte Before,
    byte After,
    int OwnerBefore,
    int OwnerAfter,
    int MasterSquad);

/// <summary>
/// A system told whenever a character's slave status, owning faction or master squad changes (docs/modding.md "Character observers"). Called
/// serially in slot order once per tick after the slow world, or as the character leaves the world. It may read the world and update its own
/// hashed state, and must not mutate characters or other world state. One that throws is disabled for that world, and the fault enters the state
/// hash. Engine API, not in the original.
/// </summary>
public interface ISlaveStateObserver : ITickSystem
{
    /// <summary>
    /// A character's slave state changed.
    /// </summary>
    void SlaveStateChanged(World world, in SlaveStateChange change);
}
