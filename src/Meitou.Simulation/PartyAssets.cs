using System.Numerics;
using Meitou.Simulation.Construction;

namespace Meitou.Simulation;

/// <summary>
/// Independent operations on a named player building. No operation grants faction membership.
/// </summary>
[Flags]
public enum SiteRight
{
    None = 0,
    View = 1,
    Deposit = 2,
    Withdraw = 4,
    Arrange = 8,
    Settings = 16,
    Haul = 32,
    Operate = 64,
    Research = 128,
    Queue = 256,
    Build = 512,
    Repair = 1024,
    Upgrade = 2048,
    Demolish = 4096,
    Enter = 8192,
    Doors = 16384,
    Bed = 32768,
    All = View | Deposit | Withdraw | Arrange | Settings | Haul | Operate | Research | Queue | Build | Repair | Upgrade | Demolish | Enter | Doors | Bed
}

/// <summary>
/// One switch from the manager's current party and site views.
/// </summary>
public sealed record SiteChange(string Site, ulong SiteRevision, ulong Revision, SiteRight Right, bool Enable)
{
    /// <summary>
    /// Only a single known bit can be changed at once.
    /// </summary>
    public bool Valid() => Site is { Length: > 0 and <= 4096 } && SiteRevision != 0 && Revision != 0
        && BitOperations.IsPow2((uint)Right) && (Right & ~SiteRight.All) == 0;
}

/// <summary>
/// Only the manager and recipient see this binding. A change replaces the revision, even for identical re-grants.
/// </summary>
public sealed record SiteGrant(PlayerId Manager, PlayerId Recipient, string Site, SiteRight Rights, ulong Revision);

/// <summary>
/// Session grants by recipient and canonical building. Never stored on a machine, controller or faction.
/// </summary>
internal sealed class PartyAssets(World world)
{
    /// <summary>
    /// The manager's own authority and the physical asset bound at the time of consent.
    /// </summary>
    sealed record Binding(SiteGrant Grant, BuildSite Site, int Owner, ulong Membership, ulong Version)
    {
        /// <summary>
        /// Read-only even in parallel work queries.
        /// </summary>
        internal bool Current(World world) => Site.Owner == Owner && world.Buildings.Find(Site.Id) == Site
            && world.MatchesBuildingRevision(Site, Version)
            && world.Players.Find(Grant.Manager)?.MembershipRevision(Owner) == Membership;
    }

    /// <summary>
    /// The sole active grant per recipient and building. An authorized replacement invalidates outstanding operations.
    /// </summary>
    readonly Dictionary<PlayerId, Dictionary<string, Binding>> _incoming = [];

    /// <summary>
    /// Reverse index for private publication and disconnect cleanup.
    /// </summary>
    readonly Dictionary<PlayerId, HashSet<(PlayerId Recipient, string Site)>> _outgoing = [];

    /// <summary>
    /// Monotonic for the lifetime of this world.
    /// </summary>
    ulong _sequence;

    /// <summary>
    /// Removes both directions before the party or active connection changes.
    /// </summary>
    internal void Revoke(PlayerId player)
    {
        if (_incoming.Remove(player, out var received))
            foreach (var binding in received.Values) _outgoing[binding.Grant.Manager].Remove((player, binding.Site.Id));
        if (!_outgoing.Remove(player, out var given)) return;
        foreach (var key in given) _incoming[key.Recipient].Remove(key.Site);
    }

    /// <summary>
    /// Project only the endpoints' live grants.
    /// </summary>
    internal SiteGrant[] Publish(PlayerId player)
    {
        var result = new List<SiteGrant>();
        if (_incoming.TryGetValue(player, out var received))
            foreach (var binding in received.Values) Add(binding);
        if (_outgoing.TryGetValue(player, out var given))
            foreach (var key in given) Add(_incoming[key.Recipient][key.Site]);
        return [.. result];

        void Add(Binding binding)
        {
            if (binding.Current(world)) result.Add(binding.Grant);
        }
    }

    /// <summary>
    /// The party has checked both active connections. Only the actual asset manager can edit the grant.
    /// </summary>
    internal void Change(PlayerId from, PlayerId to, PartyCommand command)
    {
        var change = command.Asset!;
        var roster = world.Parties.Supplies;
        if (change.Revision != roster.Revision(from) || world.Buildings.Find(change.Site) is not { Owner: >= 0 } site) return;
        if (!world.MatchesBuildingRevision(site, change.SiteRevision) || !world.MayManage(command, site.Owner, FactionPermission.ManageAssets)) return;
        if (command.FactionGrantRevision == 0 || world.Players.Find(from)?.MembershipRevision(site.Owner) != command.FactionGrantRevision) return;
        if (change.Enable && !Supports(site, change.Right)) return;

        if (!_incoming.TryGetValue(to, out var grants)) _incoming.Add(to, grants = []);
        var old = grants.GetValueOrDefault(site.Id);
        var current = old?.Current(world) == true ? old.Grant.Rights : SiteRight.None;
        var rights = change.Enable ? current | change.Right : current & ~change.Right;
        if (rights == current || current != 0 && old!.Grant.Manager != from) return;

        if (grants.Remove(site.Id, out var replaced)) _outgoing[replaced.Grant.Manager].Remove((to, site.Id));
        if (rights != SiteRight.None)
        {
            var grant = new SiteGrant(from, to, site.Id, rights, checked(++_sequence));
            grants.Add(site.Id, new(grant, site, site.Owner, command.FactionGrantRevision, change.SiteRevision));
            if (!_outgoing.TryGetValue(from, out var keys)) _outgoing.Add(from, keys = []);
            keys.Add((to, site.Id));
        }
        roster.RefreshRoster([from]);
    }

    /// <summary>
    /// The server derives the permitted switches from the actual registered device.
    /// </summary>
    bool Supports(BuildSite site, SiteRight right)
    {
        if (site.WallParent is not null) return false;
        if (right is SiteRight.Build or SiteRight.Repair or SiteRight.Enter) return true;
        if (right == SiteRight.Doors) return world.Fixtures.OfBuilding(site.Id).Any(f => f.Kind == Locks.FixtureKind.Door);
        if (right == SiteRight.Bed) return world.Fixtures.Find(site.Id + "@bed0") is { Kind: Locks.FixtureKind.Bed };
        if (right is SiteRight.Upgrade or SiteRight.Demolish) return site.LevelPlacement is null;
        if (world.Machines.Find(site.Id) is not { } machine) return false;

        return right switch
        {
            SiteRight.Settings or SiteRight.Arrange => machine.Data.IsStorage,
            SiteRight.Queue => machine.Craft is not null,
            SiteRight.Research => machine.Data.IsResearch,
            SiteRight.Operate => !machine.Data.IsResearch && !machine.Data.IsStorage && machine.Data.Operable,
            _ => true
        };
    }

    /// <summary>
    /// Work follows the controlling account, never another member of its faction.
    /// </summary>
    internal SiteGrant? For(CharacterCold worker, string site) =>
        _incoming.Count != 0 && worker.IsPlayer && world.Players.KnownControl(worker.Entity) is { } grant && world.Players.Validate(grant)
            ? Find(grant.Player, site) : null;

    /// <summary>
    /// Automatic access needs both the automation switch and the direction of the transfer.
    /// </summary>
    internal bool Allows(CharacterCold worker, string site, SiteRight rights) =>
        For(worker, site) is { } grant && (grant.Rights & rights) == rights;

    /// <summary>
    /// Snapshot a delegated operation so a replacement grant or controller cannot resume the old work.
    /// </summary>
    internal WorkAccess Bind(CharacterCold worker, string site) =>
        For(worker, site) is { } grant ? new(world.Players.KnownControl(worker.Entity), grant.Revision) : default;

    /// <summary>
    /// Resolve one indexed candidate and check the manager's live membership and asset instance.
    /// </summary>
    internal SiteGrant? Find(PlayerId player, string id) =>
        _incoming.TryGetValue(player, out var grants) && grants.TryGetValue(id, out var binding) && binding.Current(world)
            ? binding.Grant : null;

    /// <summary>
    /// A stale client cannot borrow a newly issued grant to finish an earlier action.
    /// </summary>
    internal bool Allows(SimCommand command, string id, SiteRight rights) =>
        command.Issuer is { } player && command.AccessRevision != 0 && Find(player, id) is { } grant
        && command.AccessRevision == grant.Revision && (grant.Rights & rights) == rights;
}

/// <summary>
/// Transient authority for a long-lived job, active task or haul leg. Ordinary work keeps the existing faction checks.
/// </summary>
internal readonly record struct WorkAccess(CharacterControl? Control, ulong Revision)
{
    /// <summary>
    /// An old binding never follows an actor through control transfer or an account through re-grant.
    /// </summary>
    internal bool Current(World world, CharacterCold worker, string site) =>
        Revision == 0 || Control is { } grant && grant.Entity == worker.Entity && world.Players.Validate(grant)
            && world.Parties.Assets.Find(grant.Player, site)?.Revision == Revision;
}
