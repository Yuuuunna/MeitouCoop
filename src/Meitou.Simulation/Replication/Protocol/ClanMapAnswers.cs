using System.Numerics;

namespace Meitou.Simulation.Replication.Protocol;

/// <summary>
/// One connected clan mate's representative character and ground position, not an entity snapshot.
/// </summary>
internal readonly record struct ClanMapMate(int Seat, CharacterId Character, Vector2 Position);

/// <summary>
/// A clan-map response scoped to the requesting seat's faction at the time the server answered.
/// </summary>
internal sealed record ClanMapView(int Seat, int Faction, IReadOnlyList<ClanMapMate> Mates);

/// <summary>
/// Additive wire reply for the world map, separate from the full character and administrator map protocols.
/// </summary>
internal static class ClanMapAnswers
{
    /// <summary>
    /// Maximum entries in a reply.
    /// </summary>
    public const int MaxMates = 200;

    /// <summary>
    /// Encodes the recipient scope followed by compact seat, identity and X/Z rows.
    /// </summary>
    public static void Write(WireWriter writer, ClanMapView view)
    {
        writer.WriteVarUInt((ulong)view.Seat);
        writer.WriteVarUInt((ulong)view.Faction);
        int count = Math.Min(view.Mates.Count, MaxMates);
        writer.WriteVarUInt((ulong)count);
        for (int i = 0; i < count; i++)
        {
            var mate = view.Mates[i];
            writer.WriteVarUInt((ulong)mate.Seat);
            writer.WriteCharacterId(mate.Character);
            writer.WriteVector2(mate.Position);
        }
    }

    /// <summary>
    /// Reads a fully validated response; malformed or excessive replies never become map markers.
    /// </summary>
    public static ClanMapView Read(WireReader reader)
    {
        int seat = ReadIndex(reader);
        int faction = ReadIndex(reader);
        int count = ReadIndex(reader);
        if (count > MaxMates) throw new WireException("Too many clan map markers.");

        var mates = new ClanMapMate[count];
        var seen = new HashSet<int>();
        for (int i = 0; i < mates.Length; i++)
        {
            int other = ReadIndex(reader);
            var character = reader.ReadCharacterId();
            var position = reader.ReadVector2();
            if (other == seat || !seen.Add(other) || character.IsNone || !float.IsFinite(position.X) || !float.IsFinite(position.Y))
                throw new WireException("Invalid clan map marker.");

            mates[i] = new(other, character, position);
        }
        if (!reader.IsAtEnd) throw new WireException("Trailing clan map marker data.");

        return new(seat, faction, mates);
    }

    /// <summary>
    /// Reads an unsigned, bounded seat, faction or count.
    /// </summary>
    static int ReadIndex(WireReader reader)
    {
        ulong value = reader.ReadVarUInt();
        if (value > int.MaxValue) throw new WireException("Invalid clan map index.");

        return (int)value;
    }
}
