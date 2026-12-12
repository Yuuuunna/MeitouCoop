using System.Collections.Frozen;
using System.Numerics;
using Meitou.Content;

namespace Meitou.Data.World;
/// <summary>
/// Everything the foliage placer reads, opened once, so a zone's foliage is one <see cref = "Zone"/> call
/// (docs/formats/foliage.md): the FOLIAGE catalog, the heightmap (its own handle), the blend file's per-zone biome list,
/// <c>biomemap.png</c>, the overlay tiles (cached) and the towns with their <c>no-foliage range</c>. The rules read the ground as the world was made;
/// under a terrain patch the placed foliage then follows the patched ground (<see cref="Terrain"/>, docs/game/terrain-patches.md).
/// Not thread-safe: use one instance per worker thread.
/// </summary>
public sealed class FoliageWorld : IDisposable
{
    /// <summary>
    /// The game install the maps are read from.
    /// </summary>
    readonly GameInstall _install;
    /// <summary>
    /// The layout cache; null places every zone.
    /// </summary>
    readonly FoliageLayoutCache? _cache;
    /// <summary>
    /// The heightmap as the world was made, without terrain patches. It and the three below are opened on the first zone that is actually placed (or
    /// that a patch touches): a zone read from the layout cache needs none of them.
    /// </summary>
    TerrainHeightmap? _map;
    /// <summary>
    /// The heightmap under the patches of <see cref="_patchedLayer"/>, opened when a patch first touches a zone.
    /// </summary>
    TerrainHeightmap? _patched;
    /// <summary>
    /// The terrain patches of the zone being followed (<see cref="FollowGround(ZoneCoordinate)"/>): one snapshot of <see cref="Terrain"/> per zone.
    /// </summary>
    readonly TerrainEditLayer _patchedLayer = new();
    /// <summary>
    /// The blend info file (the zone's biome list).
    /// </summary>
    BlendInfoFile? _blend;
    /// <summary>
    /// The biome map.
    /// </summary>
    FoliageBiomeMap? _biomes;
    /// <summary>
    /// The towns that keep foliage away.
    /// </summary>
    readonly List<FoliageTown> _towns;
    /// <summary>
    /// The overlay tiles read, by tile (at most four kept) when no shared cache is given.
    /// </summary>
    readonly Dictionary<(int, int), byte[]> _tiles = [];
    /// <summary>
    /// The overlay tiles shared between workers, by tile; null keeps a cache of this instance's own.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), Lazy<byte[]>>? _sharedTiles;
    /// <summary>
    /// Level resource placements grouped by their actual world zone, refreshed after a level edit.
    /// </summary>
    Dictionary<ZoneCoordinate, BuildingPlacement[]>? _resourceBuildings;
    /// <summary>
    /// The edit revision used for <see cref="_resourceBuildings"/>.
    /// </summary>
    int _resourceRevision = -1;

    /// <summary>
    /// The FOLIAGE catalog the zones are placed from.
    /// </summary>
    public FoliageCatalog Catalog { get; }

    /// <summary>
    /// The level edit revision that invalidates cached resource nodes.
    /// </summary>
    internal int LevelRevision => _source.EditRevision;

    /// <summary>
    /// Resource BUILDING placements of a zone, using the same absolute heights and destruction flags as the rendered level.
    /// </summary>
    internal IEnumerable<ResolvedBuilding> ResourceBuildings(ZoneCoordinate zone)
    {
        if (_resourceBuildings is null || _resourceRevision != _source.EditRevision)
        {
            _resourceBuildings = _source.Buildings()
                .Where(b => _database.Find(b.BuildingId)?.GetBool("is foliage") == true)
                .GroupBy(b => WorldLayout.ZoneOf(b.Position.X, b.Position.Z))
                .ToDictionary(g => g.Key, g => g.ToArray());
            _resourceRevision = _source.EditRevision;
        }

        Open();
        foreach (var building in _resourceBuildings.GetValueOrDefault(zone) ?? [])
            if (BuildingPlacements.Resolve(building, _database, _source, _map!.HeightAt) is { Destroyed: false } resolved)
                yield return resolved;
    }

    /// <summary>
    /// Towns beside the level's that keep foliage away: the player's outposts at their current centre (set by the caller before a zone is placed;
    /// the nearest town of both lists decides). Empty for none.
    /// </summary>
    public IReadOnlyList<FoliageTown> ExtraTowns { get; set; } = [];

    /// <summary>
    /// The <c>no-foliage range</c> of an outpost the player founded: its TOWN template's (<c>player_town_template</c>, 1000), 2000 without the
    /// record (the field's default).
    /// </summary>
    public static float OutpostRange(GameDatabase db) =>
        db.Find("player_town_template") is { } record ? record.GetFloat("no-foliage range", 2000) : 2000;

    /// <summary>
    /// A town's key in <see cref="Ownership"/>: its X/Z rounded to whole units.
    /// </summary>
    public static (int X, int Z) TownKey(float x, float z) => ((int)MathF.Round(x), (int)MathF.Round(z));
    /// <summary>
    /// Opens the files the placer reads (the first time a zone is placed).
    /// </summary>
    void Open()
    {
        if (_blend is not null) return;
        _blend = BlendInfoFile.Open(_install);
        _biomes = FoliageBiomeMap.Open(_install);
        _map ??= TerrainHeightmap.OpenBase(TerrainHeightmap.PathOf(_install));
    }


    /// <summary>
    /// The biome colours of a zone, in blend slot order: the slots with weight anywhere in the zone's box.
    /// </summary>
    public List<uint> ZoneBiomes(ZoneCoordinate zone) => ZoneBiomes(zone, null);

    /// <summary>
    /// <see cref="ZoneBiomes(ZoneCoordinate)"/> as the biome patches of <paramref name="land"/> paint them (docs/game/map-patches.md); the files'
    /// with none.
    /// </summary>
    List<uint> ZoneBiomes(ZoneCoordinate zone, BiomeLand? land)
    {
        Open();
        var (x0, z0) = WorldLayout.ZoneOrigin(zone);
        var (cx, cz) = _blend!.CellOf(x0 + WorldLayout.ZoneSize / 2.0, z0 + WorldLayout.ZoneSize / 2.0);
        double size = _blend.CellSize;
        double u0 = (x0 + WorldLayout.HalfWorldSize - cx * size) / size, v0 = (z0 + WorldLayout.HalfWorldSize - cz * size) / size;
        double du = WorldLayout.ZoneSize / size;
        const double inset = 0.001;
        byte mask = land?.SlotMask(cx, cz, u0 + inset, v0 + inset, u0 + du - inset, v0 + du - inset)
            ?? _blend.SlotMask(cx, cz, u0 + inset, v0 + inset, u0 + du - inset, v0 + du - inset);
        var list = new List<uint>();
        for (int s = 0; s < BlendInfoFile.SlotsPerCell; s++)
        {
            uint c = land?.Slot(cx, cz, s) ?? _blend.Slot(cx, cz, s);
            if ((BlendInfoFile.MaskSlots(mask) & (1 << s)) != 0 && c != 0 && !list.Contains(c)) list.Add(c);
        }

        return list;
    }

    /// <summary>
    /// The town nearest to (<paramref name = "x"/>, <paramref name = "z"/>); null when there is none.
    /// </summary>
    FoliageTown? NearestTown(float x, float z)
    {
        var at = new Vector2(x, z);
        FoliageTown? best = null;
        float bestDistance = float.MaxValue;
        foreach (var t in _towns) Consider(t);
        foreach (var t in ExtraTowns) Consider(t);
        return best;

        void Consider(FoliageTown t)
        {
            float d = Vector2.DistanceSquared(t.At, at);
            if (d < bestDistance)
                (bestDistance, best) = (d, t);
        }
    }

    /// <summary>
    /// The foliage of one zone: placed meshes and grass patches. Zones outside the grid are empty.
    /// </summary>
    public FoliageZone Zone(ZoneCoordinate zone) => Load(zone).Zone;

    /// <summary>
    /// The foliage of one zone and the ground it was placed on (for grass blades); null ground outside the grid.
    /// <paramref name="farOnly"/>: only the far layers when that is exact (<see cref="FoliageLayout.Place"/>).
    /// With a layout cache a zone placed before (same data and code) is read back instead.
    /// </summary>
    public (FoliageZone Zone, FoliageGround? Ground) Load(ZoneCoordinate zone, bool farOnly = false) => LoadZone(zone, farOnly, null);

    /// <summary>
    /// Use an existing full layout or place only layers needed for resource discovery.
    /// </summary>
    internal FoliageZone ResourceZone(ZoneCoordinate zone, Func<FoliageLayer, bool> include) => LoadZone(zone, false, include).Zone;

    /// <summary>
    /// All consumers follow the same patch and ownership rules. A resource-only placement never enters the renderer's cache.
    /// </summary>
    (FoliageZone Zone, FoliageGround? Ground) LoadZone(ZoneCoordinate zone, bool farOnly, Func<FoliageLayer, bool>? include)
    {
        if (!zone.IsInsideGrid) return (new FoliageZone { Zone = zone }, null);
        var owned = Ownership;
        var maps = Terrain?.Maps ?? GroundMaps.Empty;
        bool cached = !ExtraTownsReach(zone) && !FoliageMapReach.Reaches(maps, zone);
        if (cached && _cache?.TryLoad(zone, farOnly, owned) is { } hit) return FollowGround(hit.Zone, hit.Ground);
        if (include is null) return FollowGround(Place(zone, farOnly, maps, cached, owned));

        return FollowGround(FoliageLayout.PlaceLayers(PlacementInput(zone, maps), Catalog, include), null);
    }

    /// <summary>
    /// <see cref="Load"/> with the instances grouped for the renderer (<see cref="GroupedFoliageZone"/>, whose zone has no instance list): a layout
    /// read back from the cache is grouped straight from the file's records, a placed one from its list (which is then emptied).
    /// </summary>
    public GroupedFoliageZone LoadGrouped(ZoneCoordinate zone, bool farOnly = false)
    {
        if (!zone.IsInsideGrid) return FoliageGrouping.Group(new FoliageZone { Zone = zone }, null);
        var owned = Ownership;
        var maps = Terrain?.Maps ?? GroundMaps.Empty;
        bool cached = !ExtraTownsReach(zone) && !FoliageMapReach.Reaches(maps, zone);
        if (cached && _cache?.TryLoadGrouped(zone, farOnly, owned) is { } hit) return FollowGround(hit);

        var (laid, ground) = FollowGround(Place(zone, farOnly, maps, cached, owned));
        var grouped = FoliageGrouping.Group(laid, ground);
        laid.Instances.Clear();
        laid.Instances.TrimExcess();
        return grouped;
    }

    /// <summary>
    /// Whether an extra town can change the zone's placement: it lies within the larger of its own range and the level towns' largest range of the
    /// zone's box (a new town can become the nearest one for a point a level town's range covered). Such a layout is neither read from nor saved to
    /// the layout cache, whose key knows only the level's towns.
    /// </summary>
    bool ExtraTownsReach(ZoneCoordinate zone)
    {
        if (ExtraTowns.Count == 0) return false;

        float levelRange = _towns.Select(t => t.Range).DefaultIfEmpty(0).Max();
        var (x0, z0) = WorldLayout.ZoneOrigin(zone);
        foreach (var t in ExtraTowns)
        {
            float dx = MathF.Max(MathF.Max((float)x0 - t.At.X, t.At.X - (float)(x0 + WorldLayout.ZoneSize)), 0);
            float dz = MathF.Max(MathF.Max((float)z0 - t.At.Y, t.At.Y - (float)(z0 + WorldLayout.ZoneSize)), 0);
            float reach = MathF.Max(t.Range, levelRange);
            if (dx * dx + dz * dz <= reach * reach) return true;
        }

        return false;
    }

    /// <summary>
    /// Places one zone's foliage from the maps with the map patches <paramref name="maps"/> (docs/game/map-patches.md), and saves it to the layout
    /// cache when there is one and <paramref name="save"/> is set.
    /// </summary>
    (FoliageZone Zone, FoliageGround? Ground) Place(ZoneCoordinate zone, bool farOnly, GroundMaps maps, bool save, IReadOnlySet<(int X, int Z)>? owned)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var input = PlacementInput(zone, maps);
        var laid = FoliageLayout.Place(input, Catalog, farOnly);
        double took = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (save) _cache?.Save(zone, farOnly, laid, input.Ground, took, owned ?? Ownership);
        return (laid, input.Ground);
    }

    /// <summary>
    /// Renderer and resource placement use identical terrain, biome, overlay and town inputs.
    /// </summary>
    FoliageZoneInput PlacementInput(ZoneCoordinate zone, GroundMaps maps)
    {
        Open();
        int zonesPerTile = WorldLayout.ZoneCount / TerrainMaps.OverlayTiles;
        var key = (zone.X / zonesPerTile, zone.Y / zonesPerTile);
        byte[] tile;
        if (_sharedTiles is not null) tile = _sharedTiles.GetOrAdd(key, _ => new Lazy<byte[]>(() => FoliageOverlay.ReadTile(_install, zone))).Value;
        else if (!_tiles.TryGetValue(key, out tile!))
        {
            if (_tiles.Count >= 4) _tiles.Clear();
            _tiles[key] = tile = FoliageOverlay.ReadTile(_install, zone);
        }
        var ground = FoliageGround.Read(_map!, zone);
        var land = FoliageMapReach.ReachesBiomes(maps, zone) ? BiomeLand.Of(_install, _database, maps.Biome) : null;
        return new FoliageZoneInput
        {
            Zone = zone,
            Ground = ground,
            Overlay = new FoliageOverlay(zone, tile, maps.Paint),
            Biomes = ZoneBiomes(zone, land),
            BiomeAt = land is null ? _biomes!.At : land.BiomeAt,
            NearestTown = NearestTown,
        };
    }

    #region Terrain patches

    /// <summary>
    /// The terrain patches the placed foliage stands on (docs/game/terrain-patches.md) and the map patches it is placed with
    /// (docs/game/map-patches.md): the game's (<see cref="TerrainEditLayer.Shared"/>) by default; null: none. The placement and the layout cache know
    /// nothing of the terrain patches; a zone the map patches reach (<see cref="FoliageMapReach"/>) is placed with them and kept out of the layout
    /// cache.
    /// </summary>
    public TerrainEditLayer? Terrain { get; set; } = TerrainEditLayer.Shared;

    /// <summary>
    /// <paramref name="placed"/> on the patched ground (<see cref="FollowGround(ZoneCoordinate)"/>): each instance over a patch carried by the change
    /// of the ground under it, and the ground read again with the patches.
    /// </summary>
    (FoliageZone Zone, FoliageGround? Ground) FollowGround((FoliageZone Zone, FoliageGround? Ground) placed) =>
        FollowGround(placed.Zone, placed.Ground);

    /// <summary>
    /// <paramref name="zone"/> and <paramref name="ground"/> on the patched ground, as <see cref="FollowGround((FoliageZone, FoliageGround?))"/>.
    /// </summary>
    (FoliageZone Zone, FoliageGround? Ground) FollowGround(FoliageZone zone, FoliageGround? ground)
    {
        if (!FollowGround(zone.Zone)) return (zone, ground);

        var instances = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(zone.Instances);
        for (int i = 0; i < instances.Length; i++)
        {
            var p = instances[i].Position;
            if (GroundChange(p.X, p.Z) is { } change) instances[i] = instances[i] with { Position = p with { Y = p.Y + change } };
        }

        return (zone, ground is null ? null : FoliageGround.Read(_patched!, zone.Zone));
    }

    /// <summary>
    /// <paramref name="grouped"/> on the patched ground, as <see cref="FollowGround((FoliageZone, FoliageGround?))"/>: the records' translations and
    /// height range moved (their spheres are filled later, from the transforms).
    /// </summary>
    GroupedFoliageZone FollowGround(GroupedFoliageZone grouped)
    {
        if (!FollowGround(grouped.Zone.Zone)) return grouped;

        float minY = grouped.MinY, maxY = grouped.MaxY;
        foreach (var group in grouped.Groups)
        {
            for (int i = 0; i < group.Instances.Length; i++)
            {
                ref var r = ref group.Instances[i];
                if (GroundChange(r.Transform.M41, r.Transform.M43) is not { } change) continue;

                r.Transform.M42 += change;
                (minY, maxY) = (MathF.Min(minY, r.Transform.M42), MathF.Max(maxY, r.Transform.M42));
            }
        }

        var ground = grouped.Ground is null ? null : FoliageGround.Read(_patched!, grouped.Zone.Zone);
        return new GroupedFoliageZone
        {
            Zone = grouped.Zone,
            Ground = ground,
            Groups = grouped.Groups,
            InstanceCount = grouped.InstanceCount,
            MinY = minY,
            MaxY = maxY,
        };
    }

    /// <summary>
    /// Takes a snapshot of <see cref="Terrain"/>'s patches for <paramref name="zone"/>; whether one touches the zone or the sample past it (then the
    /// heightmaps are open).
    /// </summary>
    bool FollowGround(ZoneCoordinate zone)
    {
        var patches = Terrain?.Current ?? TerrainPatches.Empty;
        int column0 = zone.X * WorldLayout.SamplesPerZone - 1, row0 = zone.Y * WorldLayout.SamplesPerZone - 1;
        if (!patches.Touches(column0, row0, column0 + WorldLayout.SamplesPerZone + 3, row0 + WorldLayout.SamplesPerZone + 3)) return false;

        _patchedLayer.Publish(patches);
        _map ??= TerrainHeightmap.OpenBase(TerrainHeightmap.PathOf(_install));
        _patched ??= TerrainHeightmap.Open(TerrainHeightmap.PathOf(_install), _patchedLayer);
        return true;
    }

    /// <summary>
    /// How far a patch moved the ground at (<paramref name="x"/>, <paramref name="z"/>); null where none is near.
    /// </summary>
    float? GroundChange(float x, float z)
    {
        var (column, row) = WorldLayout.ToSample(x, z);
        int c = (int)Math.Floor(column), r = (int)Math.Floor(row);
        if (!_patchedLayer.Current.Touches(c, r, c + 2, r + 2)) return null;

        return _patched!.HeightAt(x, z) - _map!.HeightAt(x, z);
    }

    #endregion

    readonly GameDatabase _database;
    readonly WorldLevelData _source;
    /// <summary>
    /// The towns owned by player factions for foliage clearing.
    /// </summary>
    public FrozenSet<(int X, int Z)> Ownership { get; private set; }

    /// <summary>
    /// Creates a foliage placer over <paramref name="world"/>.
    /// </summary>
    public FoliageWorld(GameInstall install, GameDatabase db, WorldLevelData world, FoliageCatalog? catalog = null,
        System.Collections.Concurrent.ConcurrentDictionary<(int, int), Lazy<byte[]>>? sharedTiles = null,
        FoliageLayoutCache? cache = null, IEnumerable<(int X, int Z)>? ownedTowns = null)
    {
        this._sharedTiles = sharedTiles;
        this._install = install;
        _database = db;
        _source = world;
        var ownership = (ownedTowns ?? world.FoliageOwnership).ToFrozenSet();
        Ownership = ownership;
        _towns = ReadTowns(db, world, ownership);
        this._cache = cache;
        Catalog = catalog ?? FoliageCatalog.Load(db);
    }

    /// <summary>
    /// Refreshes derived placement inputs after the owning world's snapshot changes. Call while no placement worker uses this instance.
    /// </summary>
    public bool RefreshOwnership()
    {
        var next = _source.FoliageOwnership;
        if (ReferenceEquals(Ownership, next)) return false;
        if (Ownership.SetEquals(next))
        {
            Ownership = next;
            return false;
        }

        Ownership = next;
        _towns.Clear();
        _towns.AddRange(ReadTowns(_database, _source, next));
        return true;
    }

    /// <summary>
    /// The towns that keep foliage away (not nest markers): X/Z and <c>no-foliage range</c>.
    /// </summary>
    public static List<FoliageTown> ReadTowns(GameDatabase db, WorldLevelData world, IEnumerable<(int X, int Z)>? ownedTowns = null)
    {
        var ownership = (ownedTowns ?? world.FoliageOwnership).ToFrozenSet();
        var list = new List<FoliageTown>();
        foreach (var t in world.Towns())
        {
            if (db.Find(t.TownId) is { } record && record.GetInt("type") != BuildingTowns.NestMarkerType)
            {
                list.Add(new FoliageTown(new Vector2(t.Position.X, t.Position.Z), record.GetFloat("no-foliage range", 2000),
                    ownership.Contains(TownKey(t.Position.X, t.Position.Z))));
            }
        }

        return list;
    }

    /// <summary>
    /// Closes the heightmaps.
    /// </summary>
    public void Dispose()
    {
        _map?.Dispose();
        _patched?.Dispose();
    }
}
