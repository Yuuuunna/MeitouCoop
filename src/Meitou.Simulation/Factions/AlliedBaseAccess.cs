using Meitou.Data.Gameplay;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Factions;

/// <summary>
/// The owning clan grants or revokes operational access to its holdings. The issuing clan is stamped explicitly so a delayed input cannot
/// edit the new clan after a member changes sides.
/// </summary>
public sealed record ShareBaseWithAlliesCommand(int Faction, bool Enabled) : SimCommand;

/// <summary>
/// Delegated property operations, not faction membership. A current treaty and the actual owner's switch are both required on every use.
/// </summary>
internal sealed class AlliedBaseAccess(World world)
{
    /// <summary>
    /// The list sent to a seat, retained by reference while unchanged so it adds no idle deltas.
    /// </summary>
    readonly Dictionary<int, IReadOnlyList<int>> _published = [];

    /// <summary>
    /// True only for a distinct human beneficiary of an active human owner's donation. No transitive grants, NPC treaties, or seat roles
    /// are implied.
    /// </summary>
    internal bool Allows(int visitor, int owner)
    {
        if (visitor == owner || visitor < 0 || owner < 0 || world.Players.Mode != PlayerMode.FreeClans) return false;
        return world.Players.Of(owner) is { Dissolved: false, ShareBaseWithAllies: true }
            && world.Players.Of(visitor) is { Dissolved: false }
            && world.SystemOf<PopulationSystem>()?.Data.Relations is { } relations
            && relations.IsHuman(visitor) && relations.IsHuman(owner)
            && relations.Treaty(visitor, owner) == FactionTreaty.Allied;
    }

    /// <summary>
    /// A native owner or a current allied delegate. Use only for assets, never for characters, roles, purses or title.
    /// </summary>
    internal bool CanManage(int visitor, int owner) => visitor == owner || Allows(visitor, owner);

    /// <summary>
    /// The donor's controlling owner alone may change the flag. The dedicated world seat has no grant simply for being seat zero.
    /// </summary>
    internal bool CanSet(PlayerSeat seat) =>
        world.Players.Mode == PlayerMode.FreeClans && ClanMembership.IsPlayed(world, seat)
        && seat.Faction is { Exists: true, Dissolved: false, InCreation: false }
        && (seat.Faction.Roles.Owner == seat.MemberKey || seat.Id == 0 && seat.Faction.Roles.Owner is null);

    /// <summary>
    /// Applies the owner's explicitly scoped setting before facility systems execute this batch, even during pause.
    /// </summary>
    internal void Apply(IReadOnlyList<SimCommand> commands)
    {
        foreach (var command in commands)
        {
            if (command is not ShareBaseWithAlliesCommand change || world.Players.SeatOf(change) is not { } seat
                || change.Faction != seat.Faction.Index || !CanSet(seat)) continue;

            seat.Faction.ShareBaseWithAllies = change.Enabled;
        }
    }

    /// <summary>
    /// Donor factions authorized for this viewer; not sent to other factions. Made on the publishing thread.
    /// </summary>
    internal IReadOnlyList<int> OwnersOf(int visitor)
    {
        if (world.Players.Mode != PlayerMode.FreeClans || visitor < 0) return [];

        List<int>? found = null;
        foreach (var faction in world.Players.Factions)
        {
            if (!Allows(visitor, faction.Index)) continue;
            (found ??= []).Add(faction.Index);
        }

        if (found is null)
        {
            _published.Remove(visitor);
            return [];
        }

        if (_published.TryGetValue(visitor, out var prior) && found.SequenceEqual(prior)) return prior;

        return _published[visitor] = found.AsReadOnly();
    }
}
