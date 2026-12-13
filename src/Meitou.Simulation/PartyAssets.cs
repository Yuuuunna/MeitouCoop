using System.Collections.Frozen;
using System.Numerics;

namespace Meitou.Simulation;

/// <summary>
/// Legacy site flags retained for checkpoint validation and existing mods.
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
/// Legacy editor payload. Party commands reject individual changes.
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
/// Faction property is shared by party membership. Only roster and membership changes rebuild this index.
/// </summary>
internal sealed class PartyAssets(World world)
{
    /// <summary>
    /// Transient stamps cannot collide with ordinary low-valued membership revisions or change the saved player sequence.
    /// </summary>
    ulong _sequence = 1UL << 63;

    /// <summary>
    /// Unrelated roster edits keep the existing binding for work already in progress.
    /// </summary>
    internal void Refresh(PlayerId[] members)
    {
        if (members.Length == 0) return;
        var managers = new SortedDictionary<int, WorldPlayer>();
        foreach (var member in members.OrderBy(id => id.Value))
        {
            var player = world.Players.Find(member)!;
            foreach (int owner in player.ManagedFactions) managers.TryAdd(owner, player);
        }
        foreach (var member in members) Refresh(world.Players.Find(member)!, managers);
    }

    /// <summary>
    /// Only direct managers contribute owners. A member's own management never depends on a teammate.
    /// </summary>
    void Refresh(WorldPlayer player, SortedDictionary<int, WorldPlayer> managers)
    {
        var access = new Dictionary<int, PartyAccess>();
        foreach (var (owner, manager) in managers)
        {
            if (player.DirectPermission(owner, FactionPermission.ManageAssets)) continue;
            ulong membership = manager.DirectRevision(owner);
            var old = player.OpenFactions.GetValueOrDefault(owner);
            access.Add(owner, old?.Manager == manager.Id && old.Membership == membership ? old
                : new(manager.Id, player.Id, owner, checked(++_sequence)) { Membership = membership });
        }
        player.OpenFactions = access.Count == 0 ? FrozenDictionary<int, PartyAccess>.Empty : access;
    }

    /// <summary>
    /// Dissolution or departure immediately invalidates outstanding commands and tasks.
    /// </summary>
    internal void Clear(PlayerId id) => world.Players.Find(id)!.OpenFactions = FrozenDictionary<int, PartyAccess>.Empty;

    /// <summary>
    /// Candidate owners for a controlled worker, excluding unrelated factions.
    /// </summary>
    internal IReadOnlyDictionary<int, PartyAccess>? Shared(CharacterCold worker) =>
        worker.IsPlayer && world.Players.RequiresExplicitControl && world.Players.KnownControl(worker.Entity) is { } grant
        && world.Players.Validate(grant) ? world.Players.Find(grant.Player)!.OpenFactions : null;

    /// <summary>
    /// A party member can use the same owner checks as the site's faction.
    /// </summary>
    internal bool Shares(CharacterCold worker, int owner) => Shared(worker)?.ContainsKey(owner) == true;

    /// <summary>
    /// In-world owner checks include the character's own property and shared outposts.
    /// </summary>
    internal bool Owns(CharacterCold worker, int owner) => worker.Faction == owner || Shares(worker, owner);

    /// <summary>
    /// Only property of a current teammate permits private entry.
    /// </summary>
    internal bool SharedBuilding(CharacterCold worker, string id) =>
        Shared(worker) is { Count: > 0 } owners && owners.ContainsKey(Owner(id));

    /// <summary>
    /// Building, fixture and purchased-property identities resolve to the same faction.
    /// </summary>
    int Owner(string id) => world.Buildings.Find(id)?.Owner ?? world.Fixtures.Find(id)?.Owner ?? world.Fixtures.PropertyOwner(id) ?? -1;

    /// <summary>
    /// Snapshot a delegated operation so a replacement grant or controller cannot resume the old work.
    /// </summary>
    internal WorkAccess Bind(CharacterCold worker, string site) =>
        Shared(worker) is { Count: > 0 } owners && owners.TryGetValue(Owner(site), out var access)
            ? new(world.Players.KnownControl(worker.Entity), access.Revision) : default;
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
        Revision == 0 || this == world.Parties.Assets.Bind(worker, site);
}
