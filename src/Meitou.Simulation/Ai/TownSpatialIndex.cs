using System.Numerics;
using System.Runtime.InteropServices;
using Meitou.Data.Gameplay;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Ai;

/// <summary>
/// Unified 2D spatial index for placed towns, player-owned placed towns, player outposts and placed nests. Each category is stored as an immutable
/// flat 2D KD-tree rebuilt only when its lifecycle revision or source array changes, so parallel steps query it lock-free with zero allocations while
/// preserving exact nearest-town-first semantics and tie-breaking.
/// </summary>
internal sealed class TownSpatialIndex
{
    #region Snapshots

    /// <summary>
    /// Immutable snapshot of placed town sites (excluding nest markers and null towns).
    /// </summary>
    sealed class SiteSnapshot(long revision, KdTree tree)
    {
        /// <summary>
        /// <see cref="PopulationData.SiteFactionRevision"/> when built.
        /// </summary>
        public readonly long Revision = revision;

        /// <summary>
        /// The spatial tree of placed town sites.
        /// </summary>
        public readonly KdTree Tree = tree;
    }

    /// <summary>
    /// Immutable snapshot of placed town sites owned by a player faction.
    /// </summary>
    sealed class PlayerOwnedSnapshot(long siteRevision, long ownerRevision, int playerFaction, bool explicitControl, KdTree tree)
    {
        /// <summary>
        /// <see cref="PopulationData.SiteFactionRevision"/> when built.
        /// </summary>
        public readonly long SiteRevision = siteRevision;

        /// <summary>
        /// <see cref="FactionStates.OwnershipRevision"/> when built.
        /// </summary>
        public readonly long OwnerRevision = ownerRevision;

        /// <summary>
        /// <see cref="Player.PlayerState.Faction"/> when built.
        /// </summary>
        public readonly int PlayerFaction = playerFaction;

        /// <summary>
        /// <see cref="WorldPlayers.RequiresExplicitControl"/> when built.
        /// </summary>
        public readonly bool ExplicitControl = explicitControl;

        /// <summary>
        /// The spatial tree of player-owned placed town sites.
        /// </summary>
        public readonly KdTree Tree = tree;

        /// <summary>
        /// Whether this snapshot matches the world's current ownership state.
        /// </summary>
        public bool Matches(PopulationData data, World world) =>
            SiteRevision == data.SiteFactionRevision
            && OwnerRevision == world.Factions.OwnershipRevision
            && PlayerFaction == world.Player.Faction
            && ExplicitControl == world.Players.RequiresExplicitControl;
    }

    /// <summary>
    /// Immutable snapshot of player-built towns.
    /// </summary>
    internal sealed class PlayerTownSnapshot(long revision, PlayerTown[] towns, KdTree tree)
    {
        /// <summary>
        /// <see cref="BuildingRegistry.TownLayoutRevision"/> when built.
        /// </summary>
        public readonly long Revision = revision;

        /// <summary>
        /// Live player town references indexed by build order for current radius lookups.
        /// </summary>
        public readonly PlayerTown[] Towns = towns;

        /// <summary>
        /// The spatial tree of player towns.
        /// </summary>
        public readonly KdTree Tree = tree;
    }

    /// <summary>
    /// Immutable snapshot of placed wild nests.
    /// </summary>
    sealed class NestSnapshot(PlacedNest[] source, KdTree tree)
    {
        /// <summary>
        /// Reference to the <see cref="PopulationSystem.PlacedNests"/> array this tree indexes.
        /// </summary>
        public readonly PlacedNest[] Source = source;

        /// <summary>
        /// The spatial tree of placed nests.
        /// </summary>
        public readonly KdTree Tree = tree;
    }

    /// <summary>
    /// Pre-resolved snapshots for batch queries such as <c>ArrestSystem.UpdateStatusTowns</c>.
    /// </summary>
    internal readonly struct QueryContext
    {
        /// <summary>
        /// The population data owning the static sites.
        /// </summary>
        readonly PopulationData _data;

        /// <summary>
        /// The world being queried.
        /// </summary>
        readonly World _world;

        /// <summary>
        /// Gate regions for gate-reach fallback checks.
        /// </summary>
        readonly IGateRegions? _regions;

        /// <summary>
        /// Snapshot of all placed town sites.
        /// </summary>
        readonly KdTree _sites;

        /// <summary>
        /// Snapshot of player-owned placed town sites.
        /// </summary>
        readonly KdTree _playerOwned;

        /// <summary>
        /// Snapshot of player towns.
        /// </summary>
        readonly PlayerTownSnapshot _playerTowns;

        /// <summary>
        /// Snapshot of placed nests.
        /// </summary>
        readonly KdTree _nests;

        /// <summary>
        /// Creates a batch query context from resolved snapshots.
        /// </summary>
        internal QueryContext(
            PopulationData data,
            World world,
            IGateRegions? regions,
            KdTree sites,
            KdTree playerOwned,
            PlayerTownSnapshot playerTowns,
            KdTree nests)
        {
            _data = data;
            _world = world;
            _regions = regions;
            _sites = sites;
            _playerOwned = playerOwned;
            _playerTowns = playerTowns;
            _nests = nests;
        }

        /// <summary>
        /// Status town lookup using the pre-resolved snapshots (exact nearest-town-first semantics).
        /// </summary>
        internal CampaignTown StatusTownAt(Vector3 p, CampaignTown current) =>
            QueryStatusTown(_data, _world, _regions, _sites, _playerOwned, _playerTowns, _nests, p, current);
    }

    #endregion

    #region Index

    /// <summary>
    /// The population data whose static sites this index serves.
    /// </summary>
    readonly PopulationData _data;

    /// <summary>
    /// Serializes rare snapshot rebuilds on revision change while queries remain lock-free.
    /// </summary>
    readonly object _rebuildLock = new();

    /// <summary>
    /// Current snapshot of all non-marker placed sites.
    /// </summary>
    SiteSnapshot _sites;

    /// <summary>
    /// Current snapshot of player-owned placed sites.
    /// </summary>
    PlayerOwnedSnapshot? _playerOwned;

    /// <summary>
    /// Current snapshot of player towns.
    /// </summary>
    PlayerTownSnapshot? _playerTowns;

    /// <summary>
    /// Current snapshot of placed nests.
    /// </summary>
    NestSnapshot? _nests;

    /// <summary>
    /// Builds the initial static-site index for <paramref name="data"/>.
    /// </summary>
    internal TownSpatialIndex(PopulationData data)
    {
        _data = data;
        _sites = BuildSites(data);
    }

    /// <summary>
    /// Captures all current snapshots once for a batch of <see cref="StatusTownAt"/> queries.
    /// </summary>
    internal QueryContext BeginQuery(World world, IGateRegions? regions) =>
        new(_data, world, regions, SitesTree(), PlayerOwnedTree(world), PlayerTownsSnapshot(world), NestsTree(world));

    /// <summary>
    /// Nearest placed or player town containing <paramref name="p"/> (exact <see cref="AiSystem.TownAt"/> semantics).
    /// </summary>
    internal CampaignTown TownAt(World world, Vector3 p)
    {
        var at = new Vector2(p.X, p.Z);
        var sites = SitesTree();
        var playerTowns = PlayerTownsSnapshot(world);

        bool hasSite = sites.TryFindNearest(at, out var siteHit);
        bool hasBuilt = playerTowns.Tree.TryFindNearest(at, out var builtHit);
        if (!hasSite && !hasBuilt) return CampaignTown.None;

        if (hasBuilt && (!hasSite || builtHit.DistanceSquared < siteHit.DistanceSquared))
        {
            float builtR = playerTowns.Towns[builtHit.Order].Radius;
            return builtHit.DistanceSquared <= builtR * builtR ? CampaignTown.OfPlayer(builtHit.Id) : CampaignTown.None;
        }

        float siteR = _data.Sites[siteHit.Id].Town.Radius;
        return siteHit.DistanceSquared <= siteR * siteR ? CampaignTown.OfSite(siteHit.Id) : CampaignTown.None;
    }

    /// <summary>
    /// Status town lookup (exact <see cref="AiSystem.StatusTownAt"/> semantics: player-owned site priority, current-town hysteresis, nearest site,
    /// nearest player town, gate reach, nearest nest).
    /// </summary>
    internal CampaignTown StatusTownAt(World world, IGateRegions? regions, Vector3 p, CampaignTown current) =>
        QueryStatusTown(_data, world, regions, SitesTree(), PlayerOwnedTree(world), PlayerTownsSnapshot(world), NestsTree(world), p, current);

    /// <summary>
    /// Evaluates <see cref="AiSystem.StatusTownAt"/> against resolved immutable spatial snapshots.
    /// </summary>
    static CampaignTown QueryStatusTown(
        PopulationData data,
        World world,
        IGateRegions? regions,
        KdTree sites,
        KdTree playerOwned,
        PlayerTownSnapshot playerTowns,
        KdTree nests,
        Vector3 p,
        CampaignTown current)
    {
        var at = new Vector2(p.X, p.Z);
        if (NearestSite(data, playerOwned, at) is { } own && AiSystem.Reaches(at, own, AiSystem.PlayerTownReach)) return own.Town;

        float reach = current.IsNone ? AiSystem.EnterReach : AiSystem.StayReach;
        var held = current.IsNone ? NearestSite(data, sites, at) : AiSystem.TownPlace(data, world, current);
        if (held is { } town && (AiSystem.Reaches(at, town, reach) || TownExit.NearGate(world, data, regions, town.Town, p))) return town.Town;

        if (NearestPlayerTown(playerTowns, at) is { } built
            && (AiSystem.Reaches(at, built, reach) || TownExit.NearGate(world, data, regions, built.Town, p)))
            return built.Town;

        return NearestNest(nests, at) is { } nest && AiSystem.Reaches(at, nest, reach) ? nest.Town : CampaignTown.None;
    }

    /// <summary>
    /// Nearest placed site in <paramref name="tree"/> with its live radius from <paramref name="data"/>.
    /// </summary>
    static AiSystem.PlacedTown? NearestSite(PopulationData data, KdTree tree, Vector2 at) =>
        tree.TryFindNearest(at, out var hit)
            ? new AiSystem.PlacedTown(CampaignTown.OfSite(hit.Id), hit.Centre, data.Sites[hit.Id].Town.Radius)
            : null;

    /// <summary>
    /// Nearest player town in <paramref name="snapshot"/> with its live radius.
    /// </summary>
    static AiSystem.PlacedTown? NearestPlayerTown(PlayerTownSnapshot snapshot, Vector2 at) =>
        snapshot.Tree.TryFindNearest(at, out var hit)
            ? new AiSystem.PlacedTown(CampaignTown.OfPlayer(hit.Id), hit.Centre, snapshot.Towns[hit.Order].Radius)
            : null;

    /// <summary>
    /// Nearest placed nest in <paramref name="tree"/>.
    /// </summary>
    static AiSystem.PlacedTown? NearestNest(KdTree tree, Vector2 at) =>
        tree.TryFindNearest(at, out var hit)
            ? new AiSystem.PlacedTown(CampaignTown.OfNest(hit.Id), hit.Centre, AiSystem.NestTownRadius)
            : null;

    /// <summary>
    /// Current static-sites tree, rebuilt only if <see cref="PopulationData.SiteFactionRevision"/> changed.
    /// </summary>
    KdTree SitesTree()
    {
        var snap = Volatile.Read(ref _sites);
        if (snap.Revision == _data.SiteFactionRevision) return snap.Tree;

        lock (_rebuildLock)
        {
            if (_sites.Revision == _data.SiteFactionRevision) return _sites.Tree;

            var next = BuildSites(_data);
            Volatile.Write(ref _sites, next);
            return next.Tree;
        }
    }

    /// <summary>
    /// Current player-owned placed-sites tree, rebuilt only when town or faction ownership changes.
    /// </summary>
    KdTree PlayerOwnedTree(World world)
    {
        var snap = Volatile.Read(ref _playerOwned);
        if (snap is not null && snap.Matches(_data, world)) return snap.Tree;

        lock (_rebuildLock)
        {
            if (_playerOwned is { } current && current.Matches(_data, world)) return current.Tree;

            var next = BuildPlayerOwned(_data, world);
            Volatile.Write(ref _playerOwned, next);
            return next.Tree;
        }
    }

    /// <summary>
    /// Current player-towns snapshot, rebuilt only when <see cref="BuildingRegistry.TownLayoutRevision"/> changes.
    /// </summary>
    PlayerTownSnapshot PlayerTownsSnapshot(World world)
    {
        long rev = world.Buildings.TownLayoutRevision;
        var snap = Volatile.Read(ref _playerTowns);
        if (snap is not null && snap.Revision == rev) return snap;

        lock (_rebuildLock)
        {
            if (_playerTowns is { } current && current.Revision == rev) return current;

            var next = BuildPlayerTowns(world, rev);
            Volatile.Write(ref _playerTowns, next);
            return next;
        }
    }

    /// <summary>
    /// Current placed-nests tree, rebuilt only when <see cref="PopulationSystem.PlacedNests"/> publishes a new array.
    /// </summary>
    KdTree NestsTree(World world)
    {
        if (world.SystemOf<PopulationSystem>() is not { } population) return KdTree.Empty;

        var nests = population.PlacedNests;
        if (nests.Length == 0) return KdTree.Empty;

        var snap = Volatile.Read(ref _nests);
        if (snap is not null && ReferenceEquals(snap.Source, nests)) return snap.Tree;

        lock (_rebuildLock)
        {
            if (_nests is { } current && ReferenceEquals(current.Source, nests)) return current.Tree;

            var next = BuildNests(nests);
            Volatile.Write(ref _nests, next);
            return next.Tree;
        }
    }

    /// <summary>
    /// Builds the static placed-sites snapshot.
    /// </summary>
    static SiteSnapshot BuildSites(PopulationData data)
    {
        var sites = data.Sites;
        var entries = new List<Entry>(sites.Count);
        for (int i = 0; i < sites.Count; i++)
        {
            var site = sites[i];
            if (site.Town.Type is TownType.NestMarker or TownType.Null) continue;

            entries.Add(new Entry(new Vector2(site.Position.X, site.Position.Z), site.Index, i));
        }

        return new SiteSnapshot(data.SiteFactionRevision, KdTree.Build(entries));
    }

    /// <summary>
    /// Builds the player-owned placed-sites snapshot.
    /// </summary>
    static PlayerOwnedSnapshot BuildPlayerOwned(PopulationData data, World world)
    {
        var sites = data.Sites;
        var factions = data.SiteFactions;
        var entries = new List<Entry>();
        for (int i = 0; i < sites.Count; i++)
        {
            var site = sites[i];
            if (site.Town.Type is TownType.NestMarker or TownType.Null) continue;
            if (site.Index >= factions.Count || !AiSystem.IsPlayerOwnedFaction(data, world, factions[site.Index])) continue;

            entries.Add(new Entry(new Vector2(site.Position.X, site.Position.Z), site.Index, i));
        }

        return new PlayerOwnedSnapshot(
            data.SiteFactionRevision,
            world.Factions.OwnershipRevision,
            world.Player.Faction,
            world.Players.RequiresExplicitControl,
            KdTree.Build(entries));
    }

    /// <summary>
    /// Builds the player-towns snapshot.
    /// </summary>
    static PlayerTownSnapshot BuildPlayerTowns(World world, long revision)
    {
        var towns = world.Buildings.Towns;
        if (towns.Count == 0) return new PlayerTownSnapshot(revision, [], KdTree.Empty);

        var copy = new PlayerTown[towns.Count];
        var entries = new List<Entry>(towns.Count);
        for (int i = 0; i < towns.Count; i++)
        {
            var town = towns[i];
            copy[i] = town;
            entries.Add(new Entry(new Vector2(town.Position.X, town.Position.Z), town.Number, i));
        }

        return new PlayerTownSnapshot(revision, copy, KdTree.Build(entries));
    }

    /// <summary>
    /// Builds the placed-nests snapshot.
    /// </summary>
    static NestSnapshot BuildNests(PlacedNest[] nests)
    {
        var entries = new List<Entry>(nests.Length);
        for (int i = 0; i < nests.Length; i++) entries.Add(new Entry(nests[i].Centre, nests[i].Site, i));

        return new NestSnapshot(nests, KdTree.Build(entries));
    }

    #endregion

    #region 2D KD-Tree

    /// <summary>
    /// One indexed 2D town centre with its identifier and original scan order for exact tie-breaking.
    /// </summary>
    internal readonly record struct Entry(Vector2 Centre, int Id, int Order);

    /// <summary>
    /// Nearest-neighbour query result.
    /// </summary>
    internal readonly record struct Hit(Vector2 Centre, int Id, int Order, float DistanceSquared);

    /// <summary>
    /// One node of the flat array-backed 2D KD-tree.
    /// </summary>
    readonly record struct Node(Vector2 Centre, int Id, int Order, int Left, int Right, byte Axis);

    /// <summary>
    /// Immutable array-backed 2D KD-tree supporting zero-allocation exact nearest-neighbour queries.
    /// </summary>
    internal sealed class KdTree
    {
        /// <summary>
        /// Maximum element count scanned linearly without tree traversal overhead.
        /// </summary>
        const int LinearThreshold = 8;

        /// <summary>
        /// Shared empty tree instance.
        /// </summary>
        public static readonly KdTree Empty = new([]);

        /// <summary>
        /// Flat array of nodes (root at index 0 when non-empty).
        /// </summary>
        readonly Node[] _nodes;

        /// <summary>
        /// Creates a tree wrapping <paramref name="nodes"/>.
        /// </summary>
        KdTree(Node[] nodes) => _nodes = nodes;

        /// <summary>
        /// Builds a balanced 2D KD-tree (or flat linear array for small counts) from <paramref name="entries"/>.
        /// </summary>
        public static KdTree Build(List<Entry> entries)
        {
            int count = entries.Count;
            if (count == 0) return Empty;

            var nodes = new Node[count];
            if (count <= LinearThreshold)
            {
                for (int i = 0; i < count; i++) nodes[i] = new Node(entries[i].Centre, entries[i].Id, entries[i].Order, -1, -1, 0);
                return new KdTree(nodes);
            }

            int next = 0;
            BuildNode(CollectionsMarshal.AsSpan(entries), 0, nodes, ref next);
            return new KdTree(nodes);
        }

        /// <summary>
        /// Finds the exact nearest entry to <paramref name="at"/>, breaking ties by lowest <see cref="Entry.Order"/>.
        /// </summary>
        public bool TryFindNearest(Vector2 at, out Hit hit)
        {
            if (_nodes.Length == 0 || float.IsNaN(at.X) || float.IsNaN(at.Y))
            {
                hit = default;
                return false;
            }

            if (_nodes.Length <= LinearThreshold) return TryFindLinear(at, out hit);

            return TryFindTree(at, out hit);
        }

        /// <summary>
        /// Linear scan for small collections (<see cref="LinearThreshold"/> or fewer).
        /// </summary>
        bool TryFindLinear(Vector2 at, out Hit hit)
        {
            float bestD = float.MaxValue;
            int bestIndex = -1;
            for (int i = 0; i < _nodes.Length; i++)
            {
                float d = Vector2.DistanceSquared(at, _nodes[i].Centre);
                if (d < bestD) (bestD, bestIndex) = (d, i);
            }

            if (bestIndex < 0)
            {
                hit = default;
                return false;
            }

            ref readonly var best = ref _nodes[bestIndex];
            hit = new Hit(best.Centre, best.Id, best.Order, bestD);
            return true;
        }

        /// <summary>
        /// Iterative stack-allocated KD-tree nearest-neighbour search with exact tie-breaking.
        /// </summary>
        bool TryFindTree(Vector2 at, out Hit hit)
        {
            Span<int> stack = stackalloc int[64];
            Span<float> bounds = stackalloc float[64];
            int sp = 0;
            stack[sp] = 0;
            bounds[sp] = 0;
            sp++;

            float bestD = float.MaxValue;
            int bestIndex = -1, bestOrder = int.MaxValue;
            while (sp > 0)
            {
                sp--;
                if (bounds[sp] > bestD) continue;

                int idx = stack[sp];
                ref readonly var n = ref _nodes[idx];
                float d = Vector2.DistanceSquared(at, n.Centre);
                if (d < bestD || bestIndex >= 0 && d == bestD && n.Order < bestOrder)
                    (bestD, bestIndex, bestOrder) = (d, idx, n.Order);

                float diff = n.Axis == 0 ? at.X - n.Centre.X : at.Y - n.Centre.Y;
                int near = diff <= 0 ? n.Left : n.Right;
                int far = diff <= 0 ? n.Right : n.Left;
                float plane2 = diff * diff;
                if (far >= 0 && plane2 <= bestD)
                {
                    stack[sp] = far;
                    bounds[sp] = plane2;
                    sp++;
                }

                if (near >= 0)
                {
                    stack[sp] = near;
                    bounds[sp] = 0;
                    sp++;
                }
            }

            if (bestIndex < 0)
            {
                hit = default;
                return false;
            }

            ref readonly var best = ref _nodes[bestIndex];
            hit = new Hit(best.Centre, best.Id, best.Order, bestD);
            return true;
        }

        /// <summary>
        /// Recursively partitions <paramref name="items"/> by alternating X/Z median into <paramref name="nodes"/>.
        /// </summary>
        static int BuildNode(Span<Entry> items, int depth, Node[] nodes, ref int next)
        {
            if (items.Length == 0) return -1;

            int axis = depth & 1;
            if (items.Length > 1) items.Sort(axis == 0 ? CompareX : CompareZ);

            int mid = items.Length >>> 1;
            int index = next++;
            var item = items[mid];
            int left = BuildNode(items[..mid], depth + 1, nodes, ref next);
            int right = BuildNode(items[(mid + 1)..], depth + 1, nodes, ref next);
            nodes[index] = new Node(item.Centre, item.Id, item.Order, left, right, (byte)axis);
            return index;
        }

        /// <summary>
        /// Compares entries by X coordinate, breaking ties by scan order.
        /// </summary>
        static int CompareX(Entry a, Entry b)
        {
            int cmp = a.Centre.X.CompareTo(b.Centre.X);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        }

        /// <summary>
        /// Compares entries by Z coordinate (Vector2.Y), breaking ties by scan order.
        /// </summary>
        static int CompareZ(Entry a, Entry b)
        {
            int cmp = a.Centre.Y.CompareTo(b.Centre.Y);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        }
    }

    #endregion
}
