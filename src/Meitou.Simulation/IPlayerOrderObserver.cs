using Meitou.Simulation.Player;

namespace Meitou.Simulation;

/// <summary>
/// Observes authoritative character commands issued by a human player seat.
/// </summary>
public interface IPlayerOrderObserver
{
    /// <summary>
    /// Called when <paramref name="issuer"/> issues <paramref name="command"/> for <paramref name="character"/>.
    /// </summary>
    void OnPlayerOrder(World world, PlayerSeat issuer, CharacterId character, SimCommand command);
}
