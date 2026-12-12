using System.Numerics;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Construction;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using Meitou.Simulation.Production;

namespace Meitou.Simulation;

/// <summary>
/// Directional, session-only permission to consume supplies. No inventory view, transfer or general access to the source is granted.
/// </summary>
internal sealed class PartySupplies(World world)
{
    /// <summary>
    /// An explicitly nominated storage building, bound to its instance and to the manager's membership at the time of the grant.
    /// </summary>
    sealed record Depot(BuildSite Site, Machine Machine, int Faction, ulong Membership, ulong Revision)
    {
        /// <summary>
        /// A new building, control grant or membership never inherits the old binding.
        /// </summary>
        internal bool Current(World world, PlayerId donor) => Site.Owner == Faction
            && world.Players.Find(donor)?.MembershipRevision(Faction) == Membership
            && world.Buildings.Find(Site.Id) == Site && world.Machines.Find(Site.Id) == Machine
            && world.MatchesBuildingRevision(Site, Revision);
    }

    /// <summary>
    /// One donor's offer to one recipient.
    /// </summary>
    readonly record struct Offer(PartySupply Flags, Depot? Storage);

    /// <summary>
    /// Only donors to this recipient are candidates. Numeric account order breaks distance ties between depots.
    /// </summary>
    readonly Dictionary<PlayerId, SortedDictionary<ulong, Offer>> _sources = [];

    /// <summary>
    /// Derived union of each recipient's permissions. Avoids searching nearby packs for categories nobody supplies.
    /// </summary>
    readonly Dictionary<PlayerId, PartySupply> _available = [];

    /// <summary>
    /// Previously displayed buttons expire when either account leaves, reconnects or changes the roster.
    /// </summary>
    readonly Dictionary<PlayerId, ulong> _revisions = [];

    /// <summary>
    /// World-local revision issuer.
    /// </summary>
    ulong _sequence;

    /// <summary>
    /// The outgoing permission editor's current revision.
    /// </summary>
    internal ulong Revision(PlayerId player) => _revisions.GetValueOrDefault(player);

    /// <summary>
    /// Forgets the superseded roster before installing the replacement.
    /// </summary>
    internal void ForgetRoster(PlayerId[] members)
    {
        foreach (var id in members) _revisions.Remove(id);
    }

    /// <summary>
    /// Invalidates outstanding changes, keeping existing grants between continuing members.
    /// </summary>
    internal void RefreshRoster(PlayerId[] members)
    {
        foreach (var id in members) _revisions[id] = checked(++_sequence);
    }

    /// <summary>
    /// Drops both directions, even when the persistent party survives a disconnect.
    /// </summary>
    internal void Revoke(PlayerId player, PlayerId[] members)
    {
        _sources.Remove(player);
        _available.Remove(player);
        foreach (var recipient in members)
            if (_sources.TryGetValue(recipient, out var donors) && donors.Remove(player.Value)) Index(recipient, donors);
        RefreshRoster(members);
    }

    /// <summary>
    /// Maintains the category index only when grants change, never per job or per tick.
    /// </summary>
    void Index(PlayerId recipient, SortedDictionary<ulong, Offer> donors)
    {
        if (donors.Count == 0)
        {
            _sources.Remove(recipient);
            _available.Remove(recipient);
            return;
        }
        var flags = PartySupply.None;
        foreach (var offer in donors.Values) flags |= offer.Flags;
        _available[recipient] = flags;
    }

    /// <summary>
    /// Exposes only the pair's permissions, never another member's pack contents or depot location.
    /// </summary>
    internal PartySupply Permissions(PlayerId from, PlayerId to)
    {
        if (!_sources.TryGetValue(to, out var donors) || !donors.TryGetValue(from.Value, out var offer)) return PartySupply.None;
        return offer.Storage?.Current(world, from) == false ? offer.Flags & ~PartySupply.Depot : offer.Flags;
    }

    /// <summary>
    /// Called only after the party authority has validated both accounts and the single operation.
    /// </summary>
    internal void Change(PlayerId from, PlayerId to, PartySupplyChange change)
    {
        if (Revision(from) != change.Revision) return;
        _sources.TryGetValue(to, out var donors);
        var previous = donors?.GetValueOrDefault(from.Value) ?? default;
        var current = Permissions(from, to);
        var flags = change.Enable ? current | change.Kind : current & ~change.Kind;
        if (flags == current) return;

        var depot = (current & PartySupply.Depot) != 0 ? previous.Storage : null;
        if (change.Kind == PartySupply.Depot)
        {
            depot = change.Enable ? Bind(from, change.Site!, change.SiteRevision) : null;
            if (change.Enable && depot is null) return;
        }

        if (donors is null) _sources.Add(to, donors = []);
        if (flags == PartySupply.None) donors.Remove(from.Value);
        else donors[from.Value] = new(flags, depot);
        Index(to, donors);
        _revisions[from] = checked(++_sequence);
    }

    /// <summary>
    /// Only the manager of a displayed, completed storage building can nominate it. No shops, crafting grids or borrowed containers.
    /// </summary>
    Depot? Bind(PlayerId from, string id, ulong revision)
    {
        if (world.Players.Find(from) is not { } manager || !manager.State.ShownMachines.Contains(id)) return null;
        if (world.Buildings.Find(id) is not { Complete: true, Owner: >= 0 } site || world.BuildingRevision(site) != revision) return null;
        if (!manager.HasPermission(site.Owner, FactionPermission.ManageAssets)) return null;
        if (world.Machines.Find(id) is not { Data.IsStorageBuilding: true, Storage: not null } machine) return null;
        if (world.SystemOf<ProductionSystem>()?.MayAccessMachine(world, from, id) != true) return null;
        return new(site, machine, site.Owner, manager.MembershipRevision(site.Owner), revision);
    }

    /// <summary>
    /// Selects from an authorized worn bag first, then a depot. Always called again at consumption; the result is never retained by a job.
    /// </summary>
    internal (ItemInstance Item, Inventory Owner)? Find(int slot, int function)
    {
        if (_sources.Count == 0 || world.Characters.Cold(slot) is not { IsPlayer: true, IsImprisoned: false } user) return null;
        if (world.Players.ControlOf(user.Id) is not { } grant || !_available.TryGetValue(grant.Player, out var available)) return null;
        var kind = function switch
        {
            FeedSystem.FoodFunction => PartySupply.Food,
            ItemInfo.FirstAidKitFunction or ItemInfo.RobotKitFunction or ItemInfo.SplintKitFunction => PartySupply.Medicine,
            _ => throw new ArgumentOutOfRangeException(nameof(function))
        };
        if ((available & kind) == 0) return null;
        var search = new Search(world, user, _sources[grant.Player], function, kind, world.Characters.Current[slot].Position);
        world.Grid.Query(search.At.X, search.At.Z, FeedSystem.ShareReach, ref search, Search.Visit);
        if (search.Result is null && (available & PartySupply.Depot) != 0) search.CheckDepots();
        return search.Result;
    }

    /// <summary>
    /// Refreshes the machine view only when a shared consumption actually changed a depot's stock.
    /// </summary>
    internal void Consumed(CharacterCold user, Inventory owner)
    {
        if (world.Players.ControlOf(user.Id) is not { } grant || !_sources.TryGetValue(grant.Player, out var donors)) return;
        foreach (var source in donors.Values)
        {
            if (source.Storage?.Machine.Storage != owner) continue;
            world.Machines.Touch();
            return;
        }
    }

    /// <summary>
    /// Per-query state so concurrent reads of job desires and selected characters never share scratch buffers.
    /// </summary>
    struct Search(World world, CharacterCold user, SortedDictionary<ulong, Offer> sources, int function, PartySupply kind, Vector3 origin)
    {
        /// <summary>
        /// Current origin rather than the position at grant time.
        /// </summary>
        internal readonly Vector3 At = origin;

        /// <summary>
        /// Nearest usable item and the grid that owns it.
        /// </summary>
        internal (ItemInstance Item, Inventory Owner)? Result;

        /// <summary>
        /// Distance to the best eligible source so far.
        /// </summary>
        float _best = float.PositiveInfinity;

        /// <summary>
        /// Spatial query visitor, in stable cell and slot order.
        /// </summary>
        internal static void Visit(int slot, ref Search search) => search.CheckPack(slot);

        /// <summary>
        /// Checks current control rather than the faction or the recipient's knowledge of the role.
        /// </summary>
        void CheckPack(int slot)
        {
            var table = world.Characters;
            if (table.Cold(slot) is not { IsPlayer: true, IsImprisoned: false, CarriedBy.IsNone: true, Inventory.Backpack.Contents: { } pack } donor) return;
            if (world.Players.ControlOf(donor.Id) is not { } owner || !sources.TryGetValue(owner.Player.Value, out var source)) return;
            if ((source.Flags & kind) == 0 || CharacterFacts.Animal(donor) && (source.Flags & PartySupply.PackAnimals) == 0) return;
            if (kind == PartySupply.Food && (world.SquadOptions(donor) & SquadAi.Share) == 0) return;
            Consider(pack, table.Current[slot].Position, FeedSystem.ShareReach, null);
        }

        /// <summary>
        /// Only the recipient's nominated sources are visited. Replacing, locking or changing ownership of a site invalidates access.
        /// </summary>
        internal void CheckDepots()
        {
            if (world.SystemOf<ProductionSystem>() is not { } production) return;
            foreach (var (owner, offer) in sources)
            {
                if ((offer.Flags & kind) == 0 || offer.Storage is not { } depot) continue;
                var id = depot.Site.Id;
                var player = new PlayerId(owner);
                if (!depot.Current(world, player) || !production.MayAccessMachine(world, player, id)) continue;
                Consider(depot.Machine.Storage!, depot.Site.Position, production.Settings.TransferReach, id);
            }
        }

        /// <summary>
        /// Shared supplies must be reachable on the same floor. Storage priorities and item-specific filters still apply.
        /// </summary>
        void Consider(Inventory grid, Vector3 position, float reach, string? site)
        {
            float distance = Vector3.DistanceSquared(At, position);
            if (!(distance < _best && distance <= reach * reach) || MathF.Abs(At.Y - position.Y) > ContainerAccess.ContainerFloorSlack) return;
            if (world.Sight.PlaceAt(position) != world.Sight.PlaceAt(At) || world.SystemOf<LockSystem>()?.NotBlocked(world, At, position) == false) return;
            var item = kind == PartySupply.Food
                ? FeedSystem.Best(grid.Items, user.Race!, user.Medical is { HasStatsObject: false })
                : FirstAidSystem.Fewest(grid.Items, function);
            if (item is null || item.Death || item.LockedOn || item.Charges <= 0) return;
            if (site is not null && !world.StorageAllows(user, site, StorageUse.Take, item.Record)) return;
            Result = (item, grid);
            _best = distance;
        }
    }
}
