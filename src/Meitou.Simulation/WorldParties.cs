using System.Numerics;
using Meitou.Data.World;

namespace Meitou.Simulation;

/// <summary>
/// World-owned party rosters, derived indexes, transient offers and map position cache.
/// </summary>
public sealed class WorldParties(World world)
{
    /// <summary>
    /// Maximum members allowed in one party roster.
    /// </summary>
    public const int MaxMembers = 32;

    /// <summary>
    /// Maximum concurrent outgoing invitations per sender.
    /// </summary>
    public const int MaxInvites = 16;

    /// <summary>
    /// Overhead character label squared range in world units.
    /// </summary>
    public const float TagRangeSquared = 1.2e8f;

    /// <summary>
    /// Revocable, connection-scoped supply permissions, separate from durable party membership.
    /// </summary>
    internal PartySupplies Supplies { get; } = new(world);

    /// <summary>
    /// Scoped building operations for current party members.
    /// </summary>
    internal PartyAssets Assets { get; } = new(world);

    /// <summary>
    /// Rosters keyed by their lowest player ID, with the leader first in each roster.
    /// </summary>
    readonly SortedDictionary<ulong, PlayerId[]> _parties = [];

    /// <summary>
    /// Party keys by member.
    /// </summary>
    readonly Dictionary<PlayerId, ulong> _byPlayer = [];

    /// <summary>
    /// Party keys by persistent role, read by parallel simulation phases.
    /// </summary>
    readonly Dictionary<EntityId, ulong> _byEntity = [];

    /// <summary>
    /// Outstanding invitation recipients keyed by sender.
    /// </summary>
    readonly Dictionary<PlayerId, HashSet<PlayerId>> _offers = [];

    /// <summary>
    /// Teammate map markers sampled once per teammate for the current tick bucket.
    /// </summary>
    readonly Dictionary<PlayerId, PartyMemberMarker[]> _positions = [];

    /// <summary>
    /// Active accounts reused at each publication boundary.
    /// </summary>
    readonly HashSet<PlayerId> _online = [];

    /// <summary>
    /// Start bucket of the most recent position sample.
    /// </summary>
    long _bucket = -1;

    /// <summary>
    /// Whether both characters are player roles in the same party.
    /// </summary>
    public bool AreTeammates(CharacterCold? a, CharacterCold? b)
    {
        if (a is not { IsPlayer: true } || b is not { IsPlayer: true }) return false;
        return _byEntity.TryGetValue(a.Entity, out ulong party) && _byEntity.GetValueOrDefault(b.Entity) == party;
    }

    /// <summary>
    /// Whether a player role shares the viewer's party.
    /// </summary>
    public bool IsTeammateOf(PlayerId? viewer, CharacterCold? target)
    {
        if (viewer is not { } id || target is not { IsPlayer: true }) return false;
        return _byPlayer.TryGetValue(id, out ulong party) && _byEntity.GetValueOrDefault(target.Entity) == party;
    }

    /// <summary>
    /// Precomputes the union of each living local role's 3 by 3 zone neighborhood.
    /// </summary>
    internal static HashSet<ZoneCoordinate> NeighborZones(IReadOnlyList<Vector3> anchors)
    {
        var zones = new HashSet<ZoneCoordinate>();
        foreach (var zone in anchors.Select(at => WorldLayout.ZoneOf(at.X, at.Z)).Distinct())
            for (int n = 0; n < 9; n++)
                zones.Add(new(zone.X + n % 3 - 1, zone.Y + n / 3 - 1));

        return zones;
    }

    /// <summary>
    /// Updates the role index after a grant is added or transferred.
    /// </summary>
    internal void SyncEntity(CharacterControl grant)
    {
        if (!_byPlayer.TryGetValue(grant.Player, out ulong party))
        {
            RemoveEntity(grant.Entity);
            return;
        }
        _byEntity[grant.Entity] = party;
        _positions.Clear();
    }

    /// <summary>
    /// Drops a role when its grant is revoked or the role is retired.
    /// </summary>
    internal void RemoveEntity(EntityId entity)
    {
        if (_byEntity.Remove(entity)) _positions.Clear();
    }

    /// <summary>
    /// Rebuilds derived role keys after membership or checkpoint changes.
    /// </summary>
    internal void RebuildIndices()
    {
        _byEntity.Clear();
        if (_byPlayer.Count == 0) return;

        foreach (var (player, party) in _byPlayer)
            foreach (var grant in world.Players.PartyGrants(player)) _byEntity.Add(grant.Entity, party);
    }

    /// <summary>
    /// Removes transient offers involving the disconnected player.
    /// </summary>
    internal void Disconnect(PlayerId id)
    {
        _offers.Remove(id);
        CancelIncoming(id);
        Assets.Revoke(id, disconnect: true);
        Supplies.Revoke(id, Members(id));
    }

    /// <summary>
    /// Applies attributed party commands during serial inputs.
    /// </summary>
    internal void Inputs(World world, IReadOnlyList<SimCommand> due)
    {
        if (!world.Players.RequiresExplicitControl) return;

        foreach (var command in due)
            if (command is PartyCommand { Issuer: { } actor } party && party.ValidAction() && world.Authority.IsActive(actor)) Apply(actor, party);
    }

    /// <summary>
    /// The current roster, or an empty roster for a solo player.
    /// </summary>
    internal PlayerId[] Members(PlayerId id) => _byPlayer.TryGetValue(id, out ulong party) ? _parties[party] : [];

    /// <summary>
    /// Projects public party state and one-second teammate positions for an explicit-control recipient.
    /// </summary>
    internal PartyView? Publish(World world, PlayerId recipient, IReadOnlySet<CharacterId> visible)
    {
        if (!world.Players.RequiresExplicitControl) return null;

        world.Authority.CopyActivePlayers(_online);
        var members = Members(recipient);
        var incoming = IncomingOffers(recipient);
        var outgoing = OutgoingOffers(recipient);
        var directory = new HashSet<PlayerId>(_online) { recipient };
        directory.UnionWith(members);
        directory.UnionWith(incoming);
        directory.UnionWith(outgoing);
        foreach (var id in visible)
            if (world.Players.ControlOf(id) is { } grant) directory.Add(grant.Player);

        var entries = directory.OrderBy(id => id.Value)
            .Select(id => new PartyPlayerEntry(id, world.Players.DescribeName(id), world.Players.FactionLabel(id), _online.Contains(id))
            {
                Giving = Supplies.Permissions(recipient, id),
                Receiving = Supplies.Permissions(id, recipient),
                GivingAll = Supplies.SharingAll(recipient, id),
                ReceivingAll = Supplies.SharingAll(id, recipient)
            }).ToArray();
        var grants = Assets.Publish(recipient);
        var access = Supplies.Publish(recipient);
        return new(entries, Array.AsReadOnly(members), incoming, outgoing, Markers(world, recipient, members, visible))
        {
            SupplyRevision = Supplies.Revision(recipient),
            Assets = grants,
            FullAccess = access,
            Blueprints = Assets.Blueprints(recipient, grants, access.Keys),
            ManagedFactions = members.Length == 0 ? [] : world.Players.Find(recipient)!.ManagedFactions.ToArray()
        };
    }

    /// <summary>
    /// Copies the persistent rosters in party key order.
    /// </summary>
    internal PartyState Capture() => new(2, [.. _parties.Values.Select(members => new SavedParty([.. members]))])
    {
        Buildings = Assets.Capture()
    };

    /// <summary>
    /// Installs validated checkpoint rosters and reconstructs their indexes.
    /// </summary>
    internal void Restore(PartyState state)
    {
        foreach (var party in state.Parties) Add([.. party.Members]);
        Assets.Restore(state.Buildings ?? []);
        RebuildIndices();
    }

    /// <summary>
    /// Adds only established party memberships to the simulation hash.
    /// </summary>
    internal void Hash(ref StateHasher h)
    {
        if (_parties.Count == 0) return;
        PartyState.Hash(_parties, ref h);
        foreach (var grant in Assets.Capture())
        {
            h.Add(grant.Manager.Value);
            h.Add(grant.Recipient.Value);
            h.Add(Rng.StableHash(grant.Site));
            h.Add(grant.Owner);
            h.Add(grant.Membership);
            h.Add((int)grant.Rights);
        }
    }

    /// <summary>
    /// Authorizes each operation against current party membership.
    /// </summary>
    void Apply(PlayerId actor, PartyCommand command)
    {
        var target = command.Target;
        var members = Members(actor);
        bool leader = members.Length > 0 && members[0] == actor;

        switch (command.Action)
        {
            case PartyAction.Invite when target != actor && (leader || members.Length == 0):
                Invite(actor, target);
                break;
            case PartyAction.Accept when ReceiveOffer(target, actor):
                Join(target, actor);
                break;
            case PartyAction.Decline:
                ReceiveOffer(target, actor);
                break;
            case PartyAction.Leave when members.Length > 0:
                Assets.Revoke(actor);
                Disconnect(actor);
                Replace(members, [.. members.Where(id => id != actor)]);
                break;
            case PartyAction.GrantAll or PartyAction.RevokeAll when members.Length > 1 && SamePartyTarget(actor, target)
                && world.Authority.IsActive(target):
                Supplies.ShareAll(actor, target, command);
                break;
            case PartyAction.SetAsset when members.Length > 1 && SamePartyTarget(actor, target)
                && (!command.Asset!.Enable || world.Authority.IsActive(target)):
                Assets.Change(actor, target, command);
                break;
            case PartyAction.SetSupply when members.Length > 1 && SamePartyTarget(actor, target) && world.Authority.IsActive(target):
                Supplies.Change(actor, target, command.Supply!);
                break;
            case PartyAction.Kick when leader && SamePartyTarget(actor, target):
                Assets.Revoke(target);
                Supplies.Revoke(target, members);
                Replace(members, [.. members.Where(id => id != target)]);
                break;
            case PartyAction.Promote when leader && SamePartyTarget(actor, target):
                _offers.Remove(actor);
                Replace(members, [target, .. members.Where(id => id != target)]);
                break;
        }
    }

    /// <summary>
    /// Whether the target is a distinct member of the actor's party.
    /// </summary>
    bool SamePartyTarget(PlayerId actor, PlayerId target) => target != actor && _byPlayer.GetValueOrDefault(target) == _byPlayer[actor];

    /// <summary>
    /// Records up to sixteen offers, or joins a player who already offered membership.
    /// </summary>
    void Invite(PlayerId actor, PlayerId target)
    {
        if (_byPlayer.ContainsKey(target) || !world.Authority.IsActive(target) || Members(actor).Length >= MaxMembers) return;
        if (ReceiveOffer(target, actor)) Join(target, actor);
        else SendOffer(actor, target);
    }

    /// <summary>
    /// Adds an ungrouped recipient to the inviter's roster while enforcing the party size limit.
    /// </summary>
    void Join(PlayerId sender, PlayerId recipient)
    {
        var members = Members(sender);
        if (_byPlayer.ContainsKey(recipient) || !world.Authority.IsActive(sender) || members.Length >= MaxMembers) return;

        Disconnect(recipient);
        CancelIncoming(sender);
        Replace(members, members.Length == 0 ? [sender, recipient] : [.. members, recipient]);
    }

    /// <summary>
    /// Replaces a roster and dissolves it when fewer than two members remain.
    /// </summary>
    void Replace(PlayerId[] previous, PlayerId[] next)
    {
        if (previous.Length > 0) _parties.Remove(_byPlayer[previous[0]]);
        foreach (var member in previous) _byPlayer.Remove(member);
        Supplies.ForgetRoster(previous);
        if (next.Length >= 2)
        {
            Add(next);
            if (next.Length >= MaxMembers) _offers.Remove(next[0]);
        }
        else if (previous.Length > 0) _offers.Remove(previous[0]);

        _positions.Clear();
        RebuildIndices();
    }

    /// <summary>
    /// Adds one validated roster and its member keys.
    /// </summary>
    void Add(PlayerId[] members)
    {
        ulong key = members.Min(id => id.Value);
        _parties.Add(key, members);
        foreach (var member in members) _byPlayer.Add(member, key);
        Supplies.RefreshRoster(members);
    }

    /// <summary>
    /// Records an invitation within the sender's concurrent offer cap.
    /// </summary>
    void SendOffer(PlayerId sender, PlayerId recipient)
    {
        if (!_offers.TryGetValue(sender, out var recipients)) _offers.Add(sender, recipients = []);
        if (recipients.Count < MaxInvites) recipients.Add(recipient);
    }

    /// <summary>
    /// Consumes a specific pending offer.
    /// </summary>
    bool ReceiveOffer(PlayerId sender, PlayerId recipient) => _offers.TryGetValue(sender, out var recipients) && recipients.Remove(recipient);

    /// <summary>
    /// Cancels all offers targeting a player who joined a party or disconnected.
    /// </summary>
    void CancelIncoming(PlayerId id)
    {
        foreach (var recipients in _offers.Values) recipients.Remove(id);
    }

    /// <summary>
    /// Ordered senders with pending offers for the player.
    /// </summary>
    PlayerId[] IncomingOffers(PlayerId id) =>
        [.. _offers.Where(pair => pair.Value.Contains(id)).Select(pair => pair.Key).OrderBy(sender => sender.Value)];

    /// <summary>
    /// Ordered pending recipients sent by the player.
    /// </summary>
    PlayerId[] OutgoingOffers(PlayerId id) => _offers.GetValueOrDefault(id)?.OrderBy(recipient => recipient.Value).ToArray() ?? [];

    /// <summary>
    /// Projects cached teammate map positions and reveals live IDs only for currently visible roles.
    /// </summary>
    PartyMemberMarker[] Markers(World world, PlayerId recipient, PlayerId[] members, IReadOnlySet<CharacterId> visible)
    {
        if (members.Length == 0) return [];

        long bucket = world.Tick / Math.Max(1, (long)(1 / world.TickSeconds));
        if (_bucket != bucket)
        {
            _bucket = bucket;
            _positions.Clear();
        }

        var result = new List<PartyMemberMarker>();
        foreach (var member in members)
        {
            if (member == recipient) continue;
            if (!_positions.TryGetValue(member, out var markers)) _positions[member] = markers = [.. Sample(world, member)];

            foreach (var marker in markers)
                result.Add(world.Entities.TryResolve(marker.Entity, out var id) && visible.Contains(id) ? marker with { Character = id } : marker);
        }

        return [.. result];
    }

    /// <summary>
    /// Reports only a loaded patient's highest priority condition, independent of the recipient's sight range.
    /// </summary>
    static PartyDistress Distress(World world, EntityId entity)
    {
        if (!world.Entities.TryResolve(entity, out var id) || world.Characters.Cold(id.Slot)?.Medical is not { } med) return PartyDistress.None;
        if (med.ProbablyDying) return PartyDistress.Critical;
        return med.Unconscious ? PartyDistress.Unconscious : PartyDistress.None;
    }

    /// <summary>
    /// Samples living roles in loaded or stored regions without activating them.
    /// </summary>
    static IEnumerable<PartyMemberMarker> Sample(World world, PlayerId member)
    {
        foreach (var grant in world.Players.KnownRoles(member))
        {
            var role = world.Players.LocateRole(member, grant.Entity);
            if (role is null || role.Position is not { } pos) continue;
            if (role.Availability is not (PlayerRoleAvailability.Available or PlayerRoleAvailability.Stored)) continue;

            yield return new(grant.Entity, CharacterId.None, member, world.Players.DescribeRole(grant.Entity),
                new Vector2(MathF.Round(pos.X), MathF.Round(pos.Z)))
            {
                Distress = role.Availability == PlayerRoleAvailability.Available ? Distress(world, grant.Entity) : PartyDistress.None
            };
        }
    }
}
