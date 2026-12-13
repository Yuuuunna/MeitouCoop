using System.Numerics;
using System.Text.Json.Serialization;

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
    /// <summary>
    /// Changes one outgoing supply permission on the current party roster.
    /// </summary>
    SetSupply,
    /// <summary>
    /// Change an individual building permission.
    /// </summary>
    SetAsset,
    /// <summary>
    /// Share all managed sites and supplies with this teammate for the session.
    /// </summary>
    GrantAll,
    /// <summary>
    /// Return to this teammate's individual settings.
    /// </summary>
    RevokeAll,
}

/// <summary>
/// A party request attributed by the authority gateway.
/// </summary>
public sealed record PartyCommand(PartyAction Action, PlayerId Target = default) : SimCommand
{
    /// <summary>
    /// Only present for a supply change; the authority derives the donor from the connection.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PartySupplyChange? Supply { get; init; }

    /// <summary>
    /// The displayed roster revision for a one-click grant or revocation.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong TrustRevision { get; init; }

    /// <summary>
    /// Validates the operation and the shape of its optional payload.
    /// </summary>
    public bool ValidAction() => Action switch
    {
        PartyAction.GrantAll or PartyAction.RevokeAll => TrustRevision != 0 && Supply is null && Asset is null,
        _ when TrustRevision != 0 => false,
        PartyAction.SetSupply => Supply?.Valid() == true && Asset is null,
        PartyAction.SetAsset => Asset?.Valid() == true && Supply is null,
        _ => Enum.IsDefined(Action) && Supply is null && Asset is null
    };

    /// <summary>
    /// Optional site editor payload.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SiteChange? Asset { get; init; }
}

/// <summary>
/// Food and medical supplies are consumables; animals and storage extend the allowed sources, not the types.
/// </summary>
[Flags]
public enum PartySupply : byte
{
    /// <summary>
    /// No access.
    /// </summary>
    None = 0,
    /// <summary>
    /// Consume food.
    /// </summary>
    Food = 1,
    /// <summary>
    /// Spend treatment, repair and splint kit charges.
    /// </summary>
    Medicine = 2,
    /// <summary>
    /// Include worn animal packs.
    /// </summary>
    PackAnimals = 4,
    /// <summary>
    /// Include one explicitly selected storage building.
    /// </summary>
    Depot = 8,
    /// <summary>
    /// All supported flags for view validation.
    /// </summary>
    All = Food | Medicine | PackAnimals | Depot,
}

/// <summary>
/// A single explicit change based on the displayed donor revision. Opening a depot also binds the displayed site.
/// </summary>
public sealed record PartySupplyChange(PartySupply Kind, bool Enable, ulong Revision, string? Site = null, ulong SiteRevision = 0)
{
    /// <summary>
    /// Rejects combined or unknown operations and unrelated site fields.
    /// </summary>
    public bool Valid()
    {
        if (Revision == 0 || Kind is not (PartySupply.Food or PartySupply.Medicine or PartySupply.PackAnimals or PartySupply.Depot)) return false;
        if (Kind == PartySupply.Depot && Enable) return Site is { Length: > 0 and <= 4096 } && SiteRevision != 0;
        return Site is null && SiteRevision == 0;
    }
}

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
    /// Version one had no building access. Version two requires an explicit list, including the empty one.
    /// </summary>
    public SavedSiteGrant[]? Buildings { get; init; }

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
        if (Version is not (1 or 2) || Parties is null || (Version == 2) != (Buildings is not null))
            throw new InvalidDataException("Unsupported party state.");

        var remaining = players.ToHashSet();
        foreach (var party in Parties)
        {
            if (party?.Members is not { Length: >= 2 and <= WorldParties.MaxMembers })
                throw new InvalidDataException("A party must have between two and thirty-two members.");
            if (party.Members.Any(member => member.IsNone || !remaining.Remove(member)))
                throw new InvalidDataException("Unknown or duplicate party member.");
        }
        if (Buildings is not { Length: > 0 }) return;
        var rosters = Parties.SelectMany(p => p.Members.Select(m => (m, p))).ToDictionary(pair => pair.m, pair => pair.p);
        var keys = new HashSet<(PlayerId, string)>();
        foreach (var grant in Buildings)
        {
            if (grant is null || grant.Site is not { Length: > 0 and <= 4096 } || string.IsNullOrEmpty(grant.Record))
                throw new InvalidDataException("Invalid saved building.");
            if (grant.Manager == grant.Recipient || !rosters.TryGetValue(grant.Manager, out var roster) || !roster.Members.Contains(grant.Recipient))
                throw new InvalidDataException("A saved grant requires two members of the same party.");
            if (grant.Owner < 0 || grant.Membership == 0 || !keys.Add((grant.Recipient, grant.Site)))
                throw new InvalidDataException("Missing owner or duplicate building grant.");
            if (grant.Rights == 0 || (grant.Rights & (~SiteRight.All | SiteRight.Demolish)) != 0)
                throw new InvalidDataException("Invalid permanent building permission.");
        }
    }
}

/// <summary>
/// Public account and faction labels with current connection availability.
/// </summary>
public readonly record struct PartyPlayerEntry(PlayerId Id, string Name, string Faction, bool Online)
{
    /// <summary>
    /// Supplies the viewer offers to this member.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PartySupply Giving { get; init; }

    /// <summary>
    /// Supplies this member offers to the viewer.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PartySupply Receiving { get; init; }

    /// <summary>
    /// One-click sharing overrides but does not overwrite the individual switches.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GivingAll { get; init; }

    /// <summary>
    /// The other member has enabled one-click sharing with the viewer.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceivingAll { get; init; }
}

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PartyDistress Distress { get; init; }
}

/// <summary>
/// One manager's session grant covers current and future sites of this owner. The membership stamp stays on the authority.
/// </summary>
public sealed record PartyAccess(PlayerId Manager, PlayerId Recipient, int Owner, ulong Revision)
{
    /// <summary>
    /// Rejoining a faction cannot revive a former manager's consent.
    /// </summary>
    internal ulong Membership { get; init; }
}

/// <summary>
/// A recipient's party directory, membership, invitations and teammate markers.
/// </summary>
public sealed record PartyView(IReadOnlyList<PartyPlayerEntry> Players, IReadOnlyList<PlayerId> Members, IReadOnlyList<PlayerId> IncomingInvites,
    IReadOnlyList<PlayerId> OutgoingInvites, IReadOnlyList<PartyMemberMarker> Markers)
{
    /// <summary>
    /// Changes on roster, session or outgoing permission changes. Zero outside a party.
    /// </summary>
    public ulong SupplyRevision { get; init; }

    /// <summary>
    /// Current session only, filtered to the two participants.
    /// </summary>
    public IReadOnlyList<SiteGrant> Assets { get; init; } = [];

    /// <summary>
    /// Incoming session access, one entry per owner rather than per building.
    /// </summary>
    public IReadOnlyDictionary<int, PartyAccess> FullAccess { get; init; } = System.Collections.Frozen.FrozenDictionary<int, PartyAccess>.Empty;

    /// <summary>
    /// Resolve the displayed owner before considering individual permissions.
    /// </summary>
    public SiteGrant? Received(PlayerId viewer, string site, int owner)
    {
        if (FullAccess.TryGetValue(owner, out var access) && access.Recipient == viewer)
            return new(access.Manager, viewer, site, SiteRight.All, access.Revision);
        return Received(viewer, site);
    }

    /// <summary>
    /// Factions whose sites the viewer can share. Other members' memberships are never listed.
    /// </summary>
    public IReadOnlyList<int> ManagedFactions { get; init; } = [];

    /// <summary>
    /// Read-only catalogues. No queue, research progress or faction resource is transferred.
    /// </summary>
    public IReadOnlyList<SharedBlueprints> Blueprints { get; init; } = [];

    /// <summary>
    /// The local recipient's displayed permission for a specific site.
    /// </summary>
    public SiteGrant? Received(PlayerId viewer, string site) => Assets.Count == 0 ? null
        : GrantIndex.GetValue(this, static view => view.Assets.ToDictionary(g => (g.Recipient, g.Site))).GetValueOrDefault((viewer, site));

    /// <summary>
    /// Derived once per immutable view on first interaction. Never serialized or copied into a newer view.
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PartyView, Dictionary<(PlayerId, string), SiteGrant>> GrantIndex = new();
}
