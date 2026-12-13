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
    Place = 65536,
    Technology = 131072,
    All = View | Deposit | Withdraw | Arrange | Settings | Haul | Operate | Research | Queue | Build | Repair | Upgrade | Demolish
        | Enter | Doors | Bed | Place | Technology
}

/// <summary>
/// One switch or named set of rights from the manager's current party and site views.
/// </summary>
public sealed record SiteChange(string Site, ulong SiteRevision, ulong Revision, SiteRight Right, bool Enable)
{
    /// <summary>
    /// Scope a bulk edit to the displayed outpost and the instances in the manager's view.
    /// </summary>
    public int Town { get; init; }

    /// <summary>
    /// Explicit instance versions prevent changes to new, replaced or unseen sites.
    /// </summary>
    public SiteTarget[]? Batch { get; init; }

    /// <summary>
    /// Changes only the lifetime of existing permissions. It cannot introduce any new rights.
    /// </summary>
    public bool DurationOnly { get; init; }

    /// <summary>
    /// Routine joint work excludes storage administration, upgrades, demolition and the owner's catalogue.
    /// </summary>
    public const SiteRight Cooperation = SiteRight.Build | SiteRight.Repair | SiteRight.Enter | SiteRight.Doors | SiteRight.Bed
        | SiteRight.View | SiteRight.Deposit | SiteRight.Withdraw | SiteRight.Haul | SiteRight.Operate | SiteRight.Queue | SiteRight.Research;

    /// <summary>
    /// A catalogue is usable only together with permission to place its plans.
    /// </summary>
    public const SiteRight Blueprints = SiteRight.Place | SiteRight.Technology;

    /// <summary>
    /// Only individual switches, the two explicit presets and revocation of all rights are valid.
    /// </summary>
    public bool Valid() => Site is { Length: > 0 and <= 4096 } && SiteRevision != 0 && Revision != 0
        && ValidRights()
        && ValidScope();

    /// <summary>
    /// Never accept arbitrary combinations from a client.
    /// </summary>
    bool ValidRights()
    {
        if (DurationOnly) return Right == SiteRight.None;
        if (Right == SiteRight.All) return !Enable;
        if (Right is Cooperation or Blueprints) return true;
        return BitOperations.IsPow2((uint)Right) && (Right & ~SiteRight.All) == 0;
    }

    /// <summary>
    /// Demolition cannot be granted in bulk. A bulk catalogue grant always includes placement.
    /// </summary>
    bool ValidScope()
    {
        if (Batch is null) return Town == 0;
        if (Town <= 0 || Batch.Length is < 1 or > 2048 || Right is SiteRight.Demolish or SiteRight.Place or SiteRight.Technology) return false;
        return Batch.All(s => s.Site is { Length: > 0 and <= 4096 } && s.Revision > 0);
    }
}

/// <summary>
/// A displayed building in an explicit batch.
/// </summary>
public readonly record struct SiteTarget(string Site, ulong Revision);

/// <summary>
/// A faction's build menu is visible only through a grant of both placement and technology.
/// </summary>
public sealed record SharedBlueprints(int Faction, string[] Buildings);

/// <summary>
/// Only the manager and recipient see this binding. A change replaces the revision, even for identical re-grants.
/// </summary>
public sealed record SiteGrant(PlayerId Manager, PlayerId Recipient, string Site, SiteRight Rights, ulong Revision)
{
    /// <summary>
    /// Explicit opt-in for this building, until revoked or either endpoint leaves the party.
    /// </summary>
    public bool Persistent { get; init; }
}

/// <summary>
/// Checkpoint identity for an enduring grant. Runtime instance stamps are reissued after load.
/// </summary>
public sealed record SavedSiteGrant(PlayerId Manager, PlayerId Recipient, string Site, string Record, int Owner, ulong Membership, SiteRight Rights);

/// <summary>
/// Building grants by recipient and canonical building. Never stored on a machine, controller or faction.
/// </summary>
internal sealed class PartyAssets(World world)
{
    /// <summary>
    /// The manager's own authority and the physical asset bound at the time of consent.
    /// </summary>
    sealed record Binding(SiteGrant Grant, BuildSite Site, int Owner, ulong Membership, ulong Version, int Town)
    {
        /// <summary>
        /// Read-only even in parallel work queries.
        /// </summary>
        internal bool Current(World world) => Site.Owner == Owner && Site.Town == Town && world.Buildings.Find(Site.Id) == Site
            && world.MatchesBuildingRevision(Site, Version)
            && world.Players.Find(Grant.Manager)?.DirectRevision(Owner) == Membership;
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
    /// A full grant must never reuse a revision held by an individual job or inventory window.
    /// </summary>
    internal ulong NextRevision() => checked(++_sequence);

    /// <summary>
    /// Removes both directions before the party or active connection changes.
    /// </summary>
    internal void Revoke(PlayerId player, bool disconnect = false)
    {
        if (_incoming.TryGetValue(player, out var received))
            foreach (var entry in received.Values.ToArray()) Drop(entry);
        if (_outgoing.TryGetValue(player, out var given))
            foreach (var key in given.ToArray()) Drop(_incoming[key.Recipient][key.Site]);

        void Drop(Binding entry)
        {
            if (disconnect && entry.Grant.Persistent && entry.Current(world)) return;
            Remove(entry.Grant);
        }
    }

    /// <summary>
    /// Remove both index entries together.
    /// </summary>
    void Remove(SiteGrant grant)
    {
        var received = _incoming[grant.Recipient];
        var given = _outgoing[grant.Manager];
        received.Remove(grant.Site);
        given.Remove((grant.Recipient, grant.Site));
        if (received.Count == 0) _incoming.Remove(grant.Recipient);
        if (given.Count == 0) _outgoing.Remove(grant.Manager);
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
        if (!world.MatchesBuildingRevision(site, change.SiteRevision) || world.Players.Find(from) is not { } manager) return;
        if (!manager.DirectPermission(site.Owner, FactionPermission.ManageAssets) || manager.DirectRevision(site.Owner) != command.FactionGrantRevision) return;
        if (change.Batch is null) Edit(from, to, site, command.FactionGrantRevision, change);
        else ApplyBatch(from, to, site, command.FactionGrantRevision, change);
        roster.RefreshRoster([from]);
    }

    /// <summary>
    /// Validate the entire displayed batch before mutating any grant. Authorization never propagates to later additions.
    /// </summary>
    void ApplyBatch(PlayerId from, PlayerId to, BuildSite anchor, ulong membership, SiteChange change)
    {
        if (anchor.Town != change.Town || world.Buildings.FindTown(change.Town)?.Owner != anchor.Owner) return;
        var targets = new List<BuildSite>(change.Batch!.Length);
        foreach (var entry in change.Batch)
        {
            if (world.Buildings.Find(entry.Site) is not { } site || site.Owner != anchor.Owner || site.Town != change.Town) return;
            if (!world.MatchesBuildingRevision(site, entry.Revision)) return;
            targets.Add(site);
        }
        foreach (var target in targets) Edit(from, to, target, membership, change);
    }

    /// <summary>
    /// A single edit and a bulk edit write the same rows. Each switch can subsequently be overridden on an individual site.
    /// </summary>
    void Edit(PlayerId from, PlayerId to, BuildSite site, ulong membership, SiteChange change)
    {
        var mask = change.Enable ? Supported(site, change.Right) : change.Right;
        if (!change.DurationOnly && mask == SiteRight.None) return;
        var old = _incoming.GetValueOrDefault(to)?.GetValueOrDefault(site.Id);
        var current = old?.Current(world) == true ? old.Grant : null;
        if (current is not null && current.Manager != from) return;

        var flags = current?.Rights ?? SiteRight.None;
        if (!change.Enable && mask == SiteChange.Blueprints && (flags & SiteRight.Technology) == 0) return;
        var rights = change.Enable ? flags | mask : flags & ~mask;
        bool persistent = change.DurationOnly ? change.Enable : current?.Persistent == true;
        if (persistent && ((rights & SiteRight.Demolish) != 0 || site.LevelPlacement is not null)) return;
        if (rights == flags && persistent == (current?.Persistent == true)) return;
        if (old is not null) Remove(old.Grant);
        if (rights != SiteRight.None) Install(from, to, site, membership, rights, persistent);
    }

    /// <summary>
    /// Shared by the permission editor and validated checkpoint restore.
    /// </summary>
    void Install(PlayerId from, PlayerId to, BuildSite site, ulong membership, SiteRight rights, bool persistent)
    {
        if (!_incoming.TryGetValue(to, out var grants)) _incoming.Add(to, grants = []);
        if (!_outgoing.TryGetValue(from, out var keys)) _outgoing.Add(from, keys = []);
        var grant = new SiteGrant(from, to, site.Id, rights, NextRevision()) { Persistent = persistent };
        grants.Add(site.Id, new(grant, site, site.Owner, membership, world.BuildingRevision(site), site.Town));
        keys.Add((to, site.Id));
    }

    /// <summary>
    /// Serialize only current durable permissions, in stable order independent of edit history.
    /// </summary>
    internal SavedSiteGrant[] Capture() => _incoming.Values.SelectMany(grants => grants.Values)
        .Where(b => b.Grant.Persistent && b.Current(world))
        .OrderBy(b => b.Grant.Recipient.Value).ThenBy(b => b.Site.Id, StringComparer.Ordinal)
        .Select(b => new SavedSiteGrant(b.Grant.Manager, b.Grant.Recipient, b.Site.Id, b.Site.Record, b.Owner, b.Membership, b.Grant.Rights))
        .ToArray();

    /// <summary>
    /// The player registry and buildings must be from the same checkpoint. Never restore a grant against a replacement.
    /// </summary>
    internal void Restore(SavedSiteGrant[] grants)
    {
        foreach (var grant in grants)
        {
            var manager = world.Players.Find(grant.Manager);
            if (manager?.MembershipRevision(grant.Owner) != grant.Membership || !manager.DirectPermission(grant.Owner, FactionPermission.ManageAssets))
                throw new InvalidDataException("Building grant has no current asset manager.");
            if (world.Buildings.Find(grant.Site) is not { LevelPlacement: null } site || site.Record != grant.Record || site.Owner != grant.Owner)
                throw new InvalidDataException("Building grant does not match its saved site.");
            Install(grant.Manager, grant.Recipient, site, grant.Membership, grant.Rights, true);
        }
    }

    /// <summary>
    /// One authorized catalogue per owner regardless of how many sites were selected.
    /// </summary>
    internal SharedBlueprints[] Blueprints(PlayerId recipient, SiteGrant[] grants, IEnumerable<int> owners)
    {
        const SiteRight required = SiteChange.Blueprints;
        return grants.Where(g => g.Recipient == recipient && (g.Rights & required) == required)
            .Select(g => _incoming[recipient][g.Site].Owner).Union(owners)
            .Select(owner => new SharedBlueprints(owner, [.. world.Factions.Find(owner)!.Research.Unlocked])).ToArray();
    }

    /// <summary>
    /// Filter a preset once per target before writing a single grant revision.
    /// </summary>
    SiteRight Supported(BuildSite site, SiteRight requested)
    {
        var result = SiteRight.None;
        for (uint bits = (uint)requested; bits != 0; bits &= bits - 1)
        {
            var right = (SiteRight)(1u << BitOperations.TrailingZeroCount(bits));
            if (Supports(site, right)) result |= right;
        }
        return result;
    }

    /// <summary>
    /// The server derives the permitted switches from the actual registered device.
    /// </summary>
    bool Supports(BuildSite site, SiteRight right)
    {
        if (site.WallParent is not null) return false;
        if (right is SiteRight.Place or SiteRight.Technology)
            return site.Town > 0 && world.Buildings.FindTown(site.Town)?.Owner == site.Owner;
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
    internal Access? For(CharacterCold worker, string site) =>
        (_incoming.Count != 0 || world.Parties.Supplies.HasAccess) && worker.IsPlayer
            && world.Players.KnownControl(worker.Entity) is { } grant && world.Players.Validate(grant)
            ? Find(grant.Player, site) : null;

    /// <summary>
    /// Automatic access needs both the automation switch and the direction of the transfer.
    /// </summary>
    internal bool Allows(CharacterCold worker, string site, SiteRight rights) =>
        For(worker, site) is { } grant && (grant.Full || (grant.Rights & rights) == rights);

    /// <summary>
    /// Snapshot a delegated operation so a replacement grant or controller cannot resume the old work.
    /// </summary>
    internal WorkAccess Bind(CharacterCold worker, string site) =>
        For(worker, site) is { } grant ? new(world.Players.KnownControl(worker.Entity), grant.Revision) : default;

    /// <summary>
    /// Allocation-free effective access for work searches and inventory sessions.
    /// </summary>
    internal readonly record struct Access(SiteRight Rights, ulong Revision, bool Full);

    /// <summary>
    /// Full access bypasses the individual building and operation switches, not the physical target's identity.
    /// </summary>
    internal Access? Find(PlayerId player, string id)
    {
        var supplies = world.Parties.Supplies;
        if (!supplies.HasAccess && _incoming.Count == 0) return null;
        if (world.Fixtures.Find(id) is { Kind: Locks.FixtureKind.Door } door) id = door.Building;
        if (supplies.HasAccess && world.Buildings.Find(id) is { } site && supplies.Access(player, site.Owner) is { } all)
            return new(SiteRight.None, all.Revision, true);
        if (!_incoming.TryGetValue(player, out var grants) || !grants.TryGetValue(id, out var binding) || !binding.Current(world)) return null;
        return new(binding.Grant.Rights, binding.Grant.Revision, false);
    }

    /// <summary>
    /// A full session grant substitutes for the owner check, without giving the issuer any faction membership.
    /// </summary>
    internal bool Unrestricted(SimCommand command, int owner) => command.AccessRevision != 0 && command.Issuer is { } issuer
        && world.Parties.Supplies.Access(issuer, owner)?.Revision == command.AccessRevision;

    /// <summary>
    /// A stale client cannot borrow a newly issued grant to finish an earlier action.
    /// </summary>
    internal bool Allows(SimCommand command, string id, SiteRight rights) =>
        command.Issuer is { } player && command.AccessRevision != 0 && Find(player, id) is { } grant
        && command.AccessRevision == grant.Revision && (grant.Full || (grant.Rights & rights) == rights);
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
