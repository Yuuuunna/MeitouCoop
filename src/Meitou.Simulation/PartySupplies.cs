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
/// Directional, session-only offers. Individual supply switches allow consumption only; full sharing also covers managed sites.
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
            && world.Players.Find(donor)?.DirectRevision(Faction) == Membership
            && world.Buildings.Find(Site.Id) == Site && world.Machines.Find(Site.Id) == Machine
            && world.MatchesBuildingRevision(Site, Revision);
    }

    /// <summary>
    /// One donor's offer to one recipient.
    /// </summary>
    readonly record struct Offer(PartySupply Flags, Depot? Storage, ulong Session = 0, PartyAccess[]? Access = null)
    {
        /// <summary>
        /// Keep individual settings intact while sharing everything.
        /// </summary>
        internal PartySupply Effective => Access is null ? Flags : PartySupply.All;
    }

    /// <summary>
    /// Recipients with shared owners, to skip all ownership resolution in ordinary worlds.
    /// </summary>
    readonly HashSet<PlayerId> _access = [];

    /// <summary>
    /// Skip controller and owner resolution in worlds without shared factions.
    /// </summary>
    internal bool HasAccess => _access.Count != 0;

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
        Clear(player);
        foreach (var recipient in members)
            if (_sources.TryGetValue(recipient, out var donors) && donors.Remove(player.Value)) Index(recipient, donors);
        RefreshRoster(members);
    }

    /// <summary>
    /// Invalidate both projections together; never mutate a previously published view.
    /// </summary>
    void Clear(PlayerId recipient)
    {
        if (!_access.Remove(recipient)) return;
        var player = world.Players.Find(recipient)!;
        player.OpenFactions = System.Collections.Frozen.FrozenDictionary<int, PartyAccess>.Empty;
        player.OpenPlayers = System.Collections.Frozen.FrozenDictionary<PlayerId, ulong>.Empty;
    }

    /// <summary>
    /// Losing ownership invalidates the derived index immediately, not on each subsequent interaction.
    /// </summary>
    internal void RefreshOwner(PlayerId donor)
    {
        if (_access.Count == 0) return;
        foreach (var recipient in world.Parties.Members(donor))
            if (SharingAll(donor, recipient)) Index(recipient, _sources[recipient]);
    }

    /// <summary>
    /// Maintains the category index only when grants change, never per job or per tick.
    /// </summary>
    void Index(PlayerId recipient, SortedDictionary<ulong, Offer> donors)
    {
        Clear(recipient);
        if (donors.Count == 0)
        {
            _sources.Remove(recipient);
            _available.Remove(recipient);
            return;
        }
        var flags = PartySupply.None;
        foreach (var offer in donors.Values) flags |= offer.Effective;
        _available[recipient] = flags;
        if (!donors.Values.Any(o => o.Session != 0)) return;

        var player = world.Players.Find(recipient)!;
        var owners = new Dictionary<int, PartyAccess>();
        foreach (var access in donors.Values.SelectMany(o => o.Access ?? []))
            if (world.Players.Find(access.Manager)!.DirectRevision(access.Owner) == access.Membership) owners.TryAdd(access.Owner, access);
        player.OpenFactions = owners;
        player.OpenPlayers = donors.Where(pair => pair.Value.Session != 0).ToDictionary(pair => new PlayerId(pair.Key), pair => pair.Value.Session);
        _access.Add(recipient);
    }

    /// <summary>
    /// Capture only the donor's own management memberships, never permissions delegated by another player.
    /// </summary>
    internal void ShareAll(PlayerId from, PlayerId to, PartyCommand command)
    {
        if (Revision(from) != command.TrustRevision) return;
        bool enable = command.Action == PartyAction.GrantAll;
        if (SharingAll(from, to) == enable) return;
        var manager = world.Players.Find(from)!;
        var access = enable ? manager.ManagedFactions
            .Select(owner => new PartyAccess(from, to, owner, world.Parties.Assets.NextRevision()) { Membership = manager.DirectRevision(owner) })
            .ToArray() : null;
        var offer = _sources.GetValueOrDefault(to)?.GetValueOrDefault(from.Value) ?? default;
        Set(from, to, offer with { Access = access, Session = enable ? world.Players.NextRevision() : 0 });
    }

    /// <summary>
    /// Sharing packs does not require owning a building.
    /// </summary>
    internal bool SharingAll(PlayerId from, PlayerId to) =>
        _sources.TryGetValue(to, out var donors) && donors.TryGetValue(from.Value, out var offer) && offer.Access is not null;

    /// <summary>
    /// Resolve by owner, not site, including buildings created after consent.
    /// </summary>
    internal PartyAccess? Access(PlayerId recipient, int owner) => _access.Contains(recipient)
        ? world.Players.Find(recipient)!.OpenFactions.GetValueOrDefault(owner) : null;

    /// <summary>
    /// Publish only the effective manager of each shared faction.
    /// </summary>
    internal IReadOnlyDictionary<int, PartyAccess> Publish(PlayerId recipient) => world.Players.Find(recipient)!.OpenFactions;

    /// <summary>
    /// Exposes only the pair's permissions, never another member's pack contents or depot location.
    /// </summary>
    internal PartySupply Permissions(PlayerId from, PlayerId to)
    {
        if (!_sources.TryGetValue(to, out var donors) || !donors.TryGetValue(from.Value, out var offer)) return PartySupply.None;
        if (offer.Access is not null) return PartySupply.All;
        return offer.Storage?.Current(world, from) == false ? offer.Flags & ~PartySupply.Depot : offer.Flags;
    }

    /// <summary>
    /// Called only after the party authority has validated both accounts and the single operation.
    /// </summary>
    internal void Change(PlayerId from, PlayerId to, PartySupplyChange change)
    {
        if (Revision(from) != change.Revision || SharingAll(from, to)) return;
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

        Set(from, to, new(flags, depot));
    }

    /// <summary>
    /// Commit a single outgoing change and invalidate the displayed editor.
    /// </summary>
    void Set(PlayerId from, PlayerId to, Offer offer)
    {
        if (!_sources.TryGetValue(to, out var donors)) _sources.Add(to, donors = []);
        if (offer.Effective == PartySupply.None) donors.Remove(from.Value);
        else donors[from.Value] = offer;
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
        if (!manager.DirectPermission(site.Owner, FactionPermission.ManageAssets)) return null;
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
        if (search.Result is null && (available & PartySupply.Depot) != 0) search.CheckDepots(grant.Player, this);
        return search.Result;
    }

    /// <summary>
    /// Refreshes the machine view only when a shared consumption actually changed a depot's stock.
    /// </summary>
    internal void Consumed(CharacterCold user, Inventory owner)
    {
        if (world.Players.ControlOf(user.Id) is not { } grant || !_sources.TryGetValue(grant.Player, out var donors)) return;
        if (donors.Values.Any(source => source.Storage?.Machine.Storage == owner)) world.Machines.Touch();
        else if (_access.Contains(grant.Player) && world.Machines.Sources(world.Characters.Current[user.Id.Slot].Position).Any(m => m.Storage == owner))
            world.Machines.Touch();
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
            if ((source.Effective & kind) == 0 || CharacterFacts.Animal(donor) && (source.Effective & PartySupply.PackAnimals) == 0) return;
            if (source.Access is null && kind == PartySupply.Food && (world.SquadOptions(donor) & SquadAi.Share) == 0) return;
            Consider(pack, table.Current[slot].Position, FeedSystem.ShareReach, null);
        }

        /// <summary>
        /// Only the recipient's nominated sources are visited. Replacing, locking or changing ownership of a site invalidates access.
        /// </summary>
        internal void CheckDepots(PlayerId recipient, PartySupplies supplies)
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
            if (!supplies._access.Contains(recipient)) return;
            foreach (var machine in world.Machines.Sources(At))
            {
                if (!machine.Data.IsStorageBuilding || machine.Storage is not { } grid) continue;
                if (world.Buildings.Find(machine.Site) is not { Complete: true } site || supplies.Access(recipient, site.Owner) is null) continue;
                if (ProductionSystem.WorkSiteOpen(world, site)) Consider(grid, site.Position, production.Settings.TransferReach, site.Id);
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
