using Meitou.Simulation.Player;

namespace Meitou.Simulation.Replication.Hub;

/// <summary>
/// Logs to the server's event log when a player joins or leaves (<b>engine</b>, multiplayer; docs/replication.md "Host and join"), and holds the
/// localised join/leave strings shown in clients' chats from the seat list (<c>SeatPresence</c>). Does not post a top-center HUD notice banner,
/// since join/leave lines are already shown in chat.
/// </summary>
public static class SeatAnnouncer
{
    /// <summary>
    /// The event log category for seat changes.
    /// </summary>
    const string Category = "players";

    /// <summary>
    /// The event log column followed by the start of its game-time stamp.
    /// </summary>
    static readonly string LogPrefix = $"{Category,-10}day ";

    /// <summary>
    /// The action in a seat's arrival line.
    /// </summary>
    const string Arrival = " joined";

    /// <summary>
    /// The action in a seat's departure line.
    /// </summary>
    const string Departure = " left";

    /// <summary>
    /// The start of the seat and identity suffix in either event.
    /// </summary>
    const string SeatSuffix = " (seat ";

    /// <summary>
    /// What chat shows when <paramref name="name"/> joins.
    /// </summary>
    public static string JoinedText(string name) => Loc.Tr("{1} joined the game.", name);

    /// <summary>
    /// What chat shows when <paramref name="name"/> leaves.
    /// </summary>
    public static string LeftText(string name) => Loc.Tr("{1} left the game.", name);

    /// <summary>
    /// The player of <paramref name="seat"/> joined: a new player, or one back after leaving.
    /// </summary>
    internal static void Joined(World world, PlayerSeat seat) =>
        Write(world, seat, Arrival);

    /// <summary>
    /// The player of <paramref name="seat"/> left: its connection closed, stalled, went quiet or was kicked.
    /// </summary>
    internal static void Left(World world, PlayerSeat seat) =>
        Write(world, seat, Departure);

    /// <summary>
    /// Reads one seat change from the hosted server's event output. The action is after the free-form player name.
    /// </summary>
    public static int ReadPresenceChange(string line)
    {
        if (!line.StartsWith(LogPrefix, StringComparison.Ordinal) || !line.EndsWith(')')) return 0;

        int suffix = line.LastIndexOf(SeatSuffix, StringComparison.Ordinal);
        if (suffix < 0) return 0;

        var head = line.AsSpan(0, suffix);
        if (head.EndsWith(Arrival, StringComparison.Ordinal)) return 1;
        return head.EndsWith(Departure, StringComparison.Ordinal) ? -1 : 0;
    }

    /// <summary>
    /// Writes the same seat event for the console and event log.
    /// </summary>
    static void Write(World world, PlayerSeat seat, string action) =>
        world.Events.Line(world, Category, $"{seat.Name}{action}{SeatSuffix}{seat.Id}, {Who(seat)})");

    /// <summary>
    /// The short form of the seat's identity for the server's log.
    /// </summary>
    static string Who(PlayerSeat seat) => seat.PlayerId is { } id ? Protocol.JoinProof.Short(id) : "no identity";
}
