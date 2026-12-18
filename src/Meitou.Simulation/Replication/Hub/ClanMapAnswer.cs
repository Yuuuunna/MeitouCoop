using System.Numerics;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;
using Meitou.Simulation.Replication.Protocol;

namespace Meitou.Simulation.Replication.Hub;

/// <summary>
/// A seated player's map of its currently connected clan mates. The real seat sets the scope without accepting any client-supplied faction.
/// </summary>
static class ClanMapAnswer
{
    /// <summary>
    /// Finds one usable character per other present seat. Host seat zero counts only when somebody actually plays it.
    /// </summary>
    public static ClanMapView? Of(World world, PlayerSeat asking, IReadOnlySet<PlayerSeat> connected)
    {
        if (!connected.Contains(asking) || !Present(world, asking)) return null;

        List<Squad>? squads = null;
        var mates = new List<ClanMapMate>();
        foreach (var seat in world.Players.Seats)
        {
            if (seat == asking || seat.Faction != asking.Faction || !Present(world, seat)
                || (!connected.Contains(seat) && seat.Id != 0)) continue;
            squads ??= SquadManagement.PlayerSquads(world, asking.Faction);
            if (Representative(world, seat, squads) is not { } mate) continue;

            mates.Add(mate);
            if (mates.Count >= ClanMapAnswers.MaxMates) break;
        }

        return new(asking.Id, asking.Faction.Index, mates);
    }

    /// <summary>
    /// A real player seat currently in play, not reconnecting or still making its character.
    /// </summary>
    static bool Present(World world, PlayerSeat seat) =>
        seat.Faction is { Exists: true, Dissolved: false } && ClanMembership.IsPlayed(world, seat) && !OfflineProtection.Held(world, seat);

    /// <summary>
    /// Prefers the seat's first selected character, then its active squad, then another squad the seat can control.
    /// </summary>
    static ClanMapMate? Representative(World world, PlayerSeat seat, List<Squad> squads)
    {
        var table = world.Characters;
        foreach (var id in seat.Selection)
            if (Marker(table, seat, id) is { } selected) return selected;

        if (world.Squads.Find(seat.Squad) is { } active && InSquad(table, seat, active) is { } member) return member;
        foreach (var squad in squads)
            if (squad.Id != seat.Squad && InSquad(table, seat, squad) is { } fallback) return fallback;

        return null;
    }

    /// <summary>
    /// A squad's controllable living leader, or its first eligible member.
    /// </summary>
    static ClanMapMate? InSquad(CharacterTable table, PlayerSeat seat, Squad squad)
    {
        if (!seat.MayControl(squad.Id)) return null;
        if (Marker(table, seat, squad.Leader) is { } leader) return leader;
        foreach (var id in squad.Members)
            if (Marker(table, seat, id) is { } member) return member;

        return null;
    }

    /// <summary>
    /// Only a live, present, player-controlled character of the seat's exact faction can represent it.
    /// </summary>
    static ClanMapMate? Marker(CharacterTable table, PlayerSeat seat, CharacterId id)
    {
        if (!table.IsAlive(id) || table.Cold(id.Slot) is not { IsPlayer: true, Departed: false, DiedTick: < 0 } cold
            || cold.Faction != seat.Faction.Index || cold.Medical is { Dead: true } || !seat.MayControl(cold.SquadId)) return null;

        var at = table.Previous[id.Slot].Position;
        return float.IsFinite(at.X) && float.IsFinite(at.Z) ? new(seat.Id, id, new Vector2(at.X, at.Z)) : null;
    }
}
