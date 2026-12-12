using System.Numerics;

namespace Meitou.Simulation;

/// <summary>
/// A player-issued party operation.
/// </summary>
public enum PartyAction
{
    /// <summary>
    /// Offers membership to another player.
    /// </summary>
    Invite,
    /// <summary>
    /// Joins the sender of an outstanding invitation.
    /// </summary>
    Accept,
    /// <summary>
    /// Dismisses the sender's invitation.
    /// </summary>
    Decline,
    /// <summary>
    /// Removes the issuer from their party.
    /// </summary>
    Leave,
    /// <summary>
    /// Removes a member at the leader's request.
    /// </summary>
    Kick,
    /// <summary>
    /// Transfers leadership to another member.
    /// </summary>
    Promote,
}

/// <summary>
/// A party request attributed by the authority gateway.
/// </summary>
public sealed record PartyCommand(PartyAction Action, PlayerId Target = default) : SimCommand;

/// <summary>
/// The leader followed by members in succession order.
/// </summary>
public sealed record SavedParty(PlayerId[] Members);

/// <summary>
/// Checkpoint party memberships. Invitations last only for the current connections.
/// </summary>
public sealed record PartyState(int Version, SavedParty[] Parties)
{
    /// <summary>
    /// Hashes ordered persistent rosters only when at least one party exists.
    /// </summary>
    internal static void Hash(SortedDictionary<ulong, PlayerId[]> parties, ref StateHasher h)
    {
        h.Add(parties.Count);
        foreach (var members in parties.Values)
        {
            h.Add(members.Length);
            foreach (var member in members) h.Add(member.Value);
        }
    }

    /// <summary>
    /// Validates party membership before the checkpoint changes world state.
    /// </summary>
    internal void Validate(IEnumerable<PlayerId> players)
    {
        if (Version != 1 || Parties is null) throw new InvalidDataException("Unsupported party state.");

        var remaining = players.ToHashSet();
        foreach (var party in Parties)
        {
            if (party?.Members is not { Length: >= 2 and <= WorldParties.MaxMembers })
                throw new InvalidDataException("A party must have between two and thirty-two members.");
            if (party.Members.Any(member => member.IsNone || !remaining.Remove(member)))
                throw new InvalidDataException("Unknown or duplicate party member.");
        }
    }
}

/// <summary>
/// Public account and faction labels with current connection availability.
/// </summary>
public readonly record struct PartyPlayerEntry(PlayerId Id, string Name, string Faction, bool Online);

/// <summary>
/// Rescue priority in ascending order. No alert is not proof of good health.
/// </summary>
public enum PartyDistress : byte
{
    /// <summary>
    /// No reported emergency, including roles in storage.
    /// </summary>
    None,
    /// <summary>
    /// The role is unconscious.
    /// </summary>
    Unconscious,
    /// <summary>
    /// A vital part meets the medical system's probable death criterion.
    /// </summary>
    Critical,
}

/// <summary>
/// A teammate's map position and optional currently visible character.
/// </summary>
public readonly record struct PartyMemberMarker(EntityId Entity, CharacterId Character, PlayerId Owner, string Name, Vector2 Position)
{
    /// <summary>
    /// Coarse rescue signal sampled alongside the position, without the patient's medical record.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public PartyDistress Distress { get; init; }
}

/// <summary>
/// A recipient's party directory, membership, invitations and teammate markers.
/// </summary>
public sealed record PartyView(IReadOnlyList<PartyPlayerEntry> Players, IReadOnlyList<PlayerId> Members, IReadOnlyList<PlayerId> IncomingInvites,
    IReadOnlyList<PlayerId> OutgoingInvites, IReadOnlyList<PartyMemberMarker> Markers);
