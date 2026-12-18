using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Replication.Protocol;

namespace Meitou.Simulation.Replication.Hub;

/// <summary>
/// Map-only positions for the live allies of a seated player, scoped by the server's treaty and connection state.
/// </summary>
static class AlliedMapAnswer
{
    /// <summary>
    /// Returns one usable representative per online player of another human faction with an active alliance.
    /// </summary>
    public static AlliedMapView? Of(World world, PlayerSeat asking, IReadOnlySet<PlayerSeat> connected)
    {
        if (!connected.Contains(asking) || !Present(world, asking)) return null;

        int faction = asking.Faction.Index;
        var markers = new List<AlliedMapMarker>();
        if (world.Players.Mode == PlayerMode.FreeClans && world.SystemOf<PopulationSystem>() is { Data.Relations: var relations }
            && relations.IsHuman(faction))
        {
            foreach (var seat in world.Players.Seats)
            {
                int other = seat.Faction.Index;
                if (other == faction || !relations.IsHuman(other) || relations.Treaty(faction, other) != FactionTreaty.Allied) continue;
                if (!Present(world, seat) || (!connected.Contains(seat) && seat.Id != 0)) continue;
                if (Representative(world, seat) is not { } marker) continue;

                markers.Add(marker);
                if (markers.Count >= AlliedMapAnswers.Maximum) break;
            }
        }

        return new(world.Epoch, asking.Id, faction, markers);
    }

    /// <summary>
    /// A playable, present seat. Seat zero represents a local player only on a non-dedicated host.
    /// </summary>
    static bool Present(World world, PlayerSeat seat) =>
        seat.Faction is { Exists: true, Dissolved: false } && ClanMembership.IsPlayed(world, seat) && !OfflineProtection.Held(world, seat);

    /// <summary>
    /// Prefers the seat's first selected character, then its active squad, then another squad the seat can control.
    /// </summary>
    static AlliedMapMarker? Representative(World world, PlayerSeat seat)
    {
        var table = world.Characters;
        foreach (var id in seat.Selection)
            if (Marker(table, seat, id) is { } selected) return selected;

        if (world.Squads.Find(seat.Squad) is { } active && InSquad(table, seat, active) is { } member) return member;
        foreach (var squad in SquadManagement.PlayerSquads(world, seat.Faction))
            if (squad.Id != seat.Squad && InSquad(table, seat, squad) is { } fallback) return fallback;

        return null;
    }

    /// <summary>
    /// A squad's controllable living leader, or its first eligible member.
    /// </summary>
    static AlliedMapMarker? InSquad(CharacterTable table, PlayerSeat seat, Squad squad)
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
    static AlliedMapMarker? Marker(CharacterTable table, PlayerSeat seat, CharacterId id)
    {
        if (!table.IsAlive(id) || table.Cold(id.Slot) is not { IsPlayer: true, Departed: false, DiedTick: < 0 } cold
            || cold.Faction != seat.Faction.Index || cold.Medical is { Dead: true } || !seat.MayControl(cold.SquadId)) return null;

        var at = table.Previous[id.Slot].Position;
        return float.IsFinite(at.X) && float.IsFinite(at.Z) ? new(seat.Id, cold.Faction, id, new Vector2(at.X, at.Z)) : null;
    }
}
