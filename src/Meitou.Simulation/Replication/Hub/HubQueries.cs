using System.Diagnostics;
using Meitou.Simulation.Population;
using Meitou.Simulation.Replication.Protocol;

namespace Meitou.Simulation.Replication.Hub;

/// <summary>
/// Answers a client's queries (docs/replication.md "Replica session"): what the interface asks of the live world that no snapshot member carries.
/// Runs on the tick thread, between ticks, so it reads the world as the host's own interface does.
/// </summary>
sealed class HubQueries(HubReplies replies, HubHost host)
{
    /// <summary>
    /// Builds each answer.
    /// </summary>
    readonly WireWriter _writer = new(1024);

    /// <summary>
    /// Answers query <paramref name="id"/> of <paramref name="kind"/> from <paramref name="client"/>; a kind this server does not know is not answered.
    /// </summary>
    public void Answer(World world, HubClient client, IReadOnlyList<HubClient> clients, uint id, QueryKind kind, WireReader payload)
    {
        if (client.Seat is not { } seat) return;

        _writer.Reset();
        HubProtocol.WriteReplyHeader(_writer, id, kind);
        switch (kind)
        {
            case QueryKind.FactionInfo:
                WriteFactionInfo(world, seat);
                break;
            case QueryKind.AlliedMap:
                if (!WriteAlliedMap(world, client, clients, seat)) return;
                break;
            case QueryKind.ServerRulePages:
                ServerRulePages.WritePages(_writer, world.Epoch, host.Actions?.ServerSettingsPages() ?? []);
                break;
            case QueryKind.EditServerRulePage:
                _writer.WriteByte((byte)EditServerRulePage(world, client, payload));
                break;
            default:
                if (!host.Answer(world, client, clients, kind, _writer)) return;
                break;
        }

        replies.Send(client, _writer.Written);
    }

    /// <summary>
    /// Applies only an authenticated admin's edit to the same live world.
    /// </summary>
    HostResult EditServerRulePage(World world, HubClient client, WireReader payload)
    {
        if (client.Phase != ClientPhase.Active || !client.Connection.IsOpen || !client.IsAdmin) return HostResult.NotAdmin;
        if (ServerRulePages.ReadEdit(payload) is not { } edit) return HostResult.BadText;
        if (edit.WorldEpoch != world.Epoch) return HostResult.SettingsChanged;

        return host.Actions?.SetServerSettingsPage(edit, client.PlayerName ?? client.PlayerId ?? "admin") ?? HostResult.Off;
    }

    /// <summary>
    /// Bounds work from repeated requests, then checks the live seat again before writing the scoped reply.
    /// </summary>
    bool WriteAlliedMap(World world, HubClient client, IReadOnlyList<HubClient> clients, Player.PlayerSeat seat)
    {
        if (client.Phase != ClientPhase.Active || !client.Connection.IsOpen) return false;

        long now = Stopwatch.GetTimestamp();
        if (client.LastAlliedMapAsk != 0 && Stopwatch.GetElapsedTime(client.LastAlliedMapAsk, now).TotalMilliseconds < 500) return false;
        client.LastAlliedMapAsk = now;
        var connected = new HashSet<Player.PlayerSeat>();
        foreach (var connection in clients)
            if (connection is { Phase: ClientPhase.Active, Seat: { } held } && connection.Connection.IsOpen) connected.Add(held);

        if (AlliedMapAnswer.Of(world, seat, connected) is not { } view) return false;

        AlliedMapAnswers.Write(_writer, view);
        return true;
    }

    /// <summary>
    /// The Faction tab's contracts and events for the seat's faction, and the Thieves Guild membership.
    /// </summary>
    void WriteFactionInfo(World world, Player.PlayerSeat seat)
    {
        var population = world.SystemOf<PopulationSystem>();
        Func<int, string?> name = faction => FactionName(world, population?.Data, faction);
        var contracts = world.ActiveContracts(name, seat.Faction);
        var events = population?.UpcomingEvents(world, name, seat.Faction.Index) ?? [];
        bool thievesGuild = population?.Data.ThievesGuildMember(seat.Faction.Index) ?? false;
        QueryAnswers.WriteFactionInfo(_writer, contracts, events, thievesGuild);
    }

    /// <summary>
    /// A faction's name: a human faction's as its players renamed it, else the data's.
    /// </summary>
    static string? FactionName(World world, PopulationData? data, int faction)
    {
        foreach (var human in world.Players.Factions)
        {
            if (human.Index == faction && human.FactionName is { } renamed) return renamed;
        }

        return data is { } d && d.Relations.Knows(faction) ? d.FactionRecord(faction).Name : null;
    }
}
