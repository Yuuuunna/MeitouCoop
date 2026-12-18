using System.Numerics;

namespace Meitou.Simulation.Replication.Protocol;

/// <summary>
/// One connected ally's representative character and ground position, not an entity snapshot.
/// </summary>
internal readonly record struct AlliedMapMarker(int Seat, int Faction, CharacterId Character, Vector2 Position);

/// <summary>
/// An allied-map response scoped to the requesting seat's faction at the time the server answered.
/// </summary>
internal sealed record AlliedMapView(long Epoch, int Seat, int Faction, IReadOnlyList<AlliedMapMarker> Markers);

/// <summary>
/// Additive wire reply for the world map, separate from the full character and administrator map protocols.
/// </summary>
internal static class AlliedMapAnswers
{
    /// <summary>
    /// Maximum entries in a reply.
    /// </summary>
    public const int Maximum = 200;

    /// <summary>
    /// Encodes the recipient scope followed by compact seat, faction, character and X/Z rows.
    /// </summary>
    public static void Write(WireWriter writer, AlliedMapView view)
    {
        writer.WriteVarUInt((ulong)view.Epoch);
        writer.WriteVarUInt((ulong)view.Seat);
        writer.WriteVarUInt((ulong)view.Faction);
        int count = Math.Min(view.Markers.Count, Maximum);
        writer.WriteVarUInt((ulong)count);
        for (int i = 0; i < count; i++)
        {
            var marker = view.Markers[i];
            writer.WriteVarUInt((ulong)marker.Seat);
            writer.WriteVarUInt((ulong)marker.Faction);
            writer.WriteCharacterId(marker.Character);
            writer.WriteVector2(marker.Position);
        }
    }

    /// <summary>
    /// Reads a fully validated response; malformed or excessive replies never become map markers.
    /// </summary>
    public static AlliedMapView Read(WireReader reader)
    {
        ulong epoch = reader.ReadVarUInt();
        int seat = ReadIndex(reader);
        int faction = ReadIndex(reader);
        int count = ReadIndex(reader);
        if (epoch is 0 or > long.MaxValue || count > Maximum) throw new WireException("Invalid allied map scope.");

        var markers = new AlliedMapMarker[count];
        var seen = new HashSet<int>();
        for (int i = 0; i < markers.Length; i++)
        {
            int other = ReadIndex(reader), otherFaction = ReadIndex(reader);
            var character = reader.ReadCharacterId();
            var position = reader.ReadVector2();
            if (other == seat || otherFaction == faction || !seen.Add(other) || character.IsNone
                || !float.IsFinite(position.X) || !float.IsFinite(position.Y))
                throw new WireException("Invalid allied map marker.");

            markers[i] = new(other, otherFaction, character, position);
        }
        if (!reader.IsAtEnd) throw new WireException("Trailing allied map marker data.");

        return new((long)epoch, seat, faction, markers);
    }

    /// <summary>
    /// Reads an unsigned, bounded seat, faction or count.
    /// </summary>
    static int ReadIndex(WireReader reader)
    {
        ulong value = reader.ReadVarUInt();
        if (value > int.MaxValue) throw new WireException("Invalid allied map index.");

        return (int)value;
    }
}
