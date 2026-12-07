using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Perception;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation.Construction;

namespace Meitou.Simulation.Production;
/// <summary>
/// Natural sites (docs/simulation.md "Production"; the original's rocks are ProductionBuildings with "is foliage", docs/game/buildings-production.md
/// "Resources"): a rock the foliage system places is worked like a player's mine. It is no BuildSite of the registry: its site is made from its id, a
/// pure function of the rock's BUILDING and position, so orders and perma-jobs name it and a saved job finds it again. Its machine lives in
/// World.Machines like any other and is saved as Meitou-only keys (Saving/RockMachineSave; no rock state was seen in the original's saves).
/// </summary>
public sealed partial class ProductionSystem
{
    /// <summary>
    /// The prefix of a rock's site id.
    /// </summary>
    const string NaturalPrefix = "natural:";

    /// <summary>
    /// How near (X/Z) its rock's footprint an operator works it, twice that once stopped (<see cref="SiteReach.Within"/>). Engine choice (#587): the
    /// original takes the rock's bounds box scaled 1.2 or its <c>use range</c> (50 iron, 100 copper) of its position marker.
    /// </summary>
    const float RockReach = 10;
    /// <summary>
    /// How far from a rock's position toward the walker its walk aims (<c>getPosWithinChoppingRange</c> <c>FUN_14059bf30</c>, the foliage branch:
    /// 65 at <c>DAT_1416f0010</c>, <b>Verified</b>).
    /// </summary>
    const float RockApproach = 65;
    /// <summary>
    /// The navmesh query that puts a rock's walk aim on the mesh (<see cref="RefitSnap"/>, <b>Verified</b> <c>FUN_14059bf30</c>): the
    /// half size of its search cube (150, <c>DAT_1416cf06c</c>) and its clearance extent (10, <c>DAT_14167fad4</c>).
    /// </summary>
    const float RockSnapReach = 150, RockSnapExtent = 10;

    /// <summary>
    /// The rocks' sites by id, made on first use (null: the id names no rock).
    /// </summary>
    readonly Dictionary<string, BuildSite?> _naturalSites = new(StringComparer.Ordinal);

    /// <summary>
    /// The sites of rocks a save restored before the host's rock source placed them, by id: <see cref="Natural"/> takes one when its rock appears.
    /// </summary>
    readonly Dictionary<string, BuildSite> _restoredRocks = new(StringComparer.Ordinal);
    /// <summary>
    /// A rock site's centre and bounds radius from the host's rock source, with its mesh's footprint as the instance places it
    /// (<see cref="RockShape.Footprint"/>) when the source has the mesh: an operator at the footprint has reached the rock (<see cref="RockReach"/>).
    /// </summary>
    readonly record struct RockBounds(Vector3 Centre, float Radius, Vector2[]? Footprint, RockShape? Shape = null, Matrix4x4 Transform = default)
    {
        /// <summary>
        /// The rock's centre on the ground plane (X, Z).
        /// </summary>
        public Vector2 Flat => new(Centre.X, Centre.Z);

        /// <summary>
        /// Whether <paramref name="rock"/> keeps these bounds unchanged so its mesh footprint can be reused.
        /// </summary>
        public bool Matches(in ResourceNode rock) =>
            (rock.Centre ?? rock.Position) == Centre
            && rock.Radius == Radius
            && ReferenceEquals(rock.Shape, Shape)
            && rock.Transform == Transform;

        /// <summary>
        /// The X/Z gap from <paramref name="from"/> to the rock: to its footprint, else to its bounds circle. The footprint, not the bounds box: a
        /// long or scattered rock's box reached far past the stone, and miners mined from 20 m off (#332).
        /// </summary>
        public float Gap(Vector3 from)
        {
            var at = new Vector2(from.X, from.Z);
            if (Footprint is not { Length: > 0 } hull) return MathF.Max(0, Vector2.Distance(at, Flat) - Radius);
            return Vector2.Distance(at, RockShape.Nearest(hull, at));
        }
    }

    /// <summary>
    /// The rocks' bounds by site id, from the host's rock source.
    /// </summary>
    readonly Dictionary<string, RockBounds> _naturalBounds = new(StringComparer.Ordinal);

    /// <summary>
    /// Cached per-revision rock presence from <see cref="FoliageResourceNodes"/> so repeated <see cref="Natural"/> lookups avoid zone scans.
    /// </summary>
    readonly Dictionary<string, (int Revision, bool Available)> _naturalAvailability = new(StringComparer.Ordinal);

    /// <summary>
    /// Updates <see cref="_naturalBounds"/> for <paramref name="id"/> when the rock is new or its bounds changed.
    /// </summary>
    void SetNaturalBounds(string id, in ResourceNode rock)
    {
        if (_naturalBounds.TryGetValue(id, out var known) && known.Matches(in rock)) return;
        _naturalBounds[id] = new RockBounds(rock.Centre ?? rock.Position, rock.Radius, rock.Shape?.Footprint(rock.Transform), rock.Shape, rock.Transform);
    }

    /// <summary>
    /// The site id of the rock of BUILDING <paramref name="record"/> at <paramref name="at"/>.
    /// </summary>
    public static string NaturalId(string record, Vector3 at) =>
        string.Create(CultureInfo.InvariantCulture, $"{NaturalPrefix}{record}@{at.X:R},{at.Y:R},{at.Z:R}");

    /// <summary>
    /// Whether a site id names a rock (<see cref="NaturalId"/>).
    /// </summary>
    public static bool IsNatural(string id) => id.StartsWith(NaturalPrefix, StringComparison.Ordinal);
    /// <summary>
    /// The BUILDING of the rock a natural id names (<see cref="NaturalId"/>); null for any other id.
    /// </summary>
    public static string? NaturalRecord(string id)
    {
        int at = id.LastIndexOf('@');
        return IsNatural(id) && at > NaturalPrefix.Length ? id[NaturalPrefix.Length..at] : null;
    }

    /// <summary>
    /// A player site of the registry, else the rock a natural id names, else a town seat or training dummy; null for none.
    /// </summary>
    BuildSite? Site(World world, string id) => world.Buildings.Find(id) ?? Seat(world, id) ?? Natural(world, id) ?? TownDummy(world, id) ?? TownMachineSite(world, id);
    /// <summary>
    /// Resolves observable natural and level work targets from the world's trusted data, without starting production or claiming resources.
    /// </summary>
    public IReadOnlyList<WorkSiteView> WorkSites(World world, IReadOnlyList<Vector3> anchors, float radius, Func<Vector3, bool> visible)
    {
        var sites = new Dictionary<string, WorkSiteView>(StringComparer.Ordinal);
        if (_nodes is not null)
            foreach (var anchor in anchors)
                foreach (var node in _nodes.Near(0, anchor.X, anchor.Z, radius))
                {
                    if (!visible(node.Position) || node.Record.Length == 0) continue;
                    string id = NaturalId(node.Record, node.Position);
                    if (!sites.ContainsKey(id) && Natural(world, id) is { } rock)
                        sites[id] = View(rock);
                }

        if (TownBuildingIndex(world)?.Buildings is { } buildings)
            foreach (var (building, _, _) in buildings.Values)
            {
                if (world.Fixtures.IsDestroyed(building)) continue;
                if (visible(building.Position) && Data(building.BuildingId) is not null && TownMachineSite(world, building.Key) is { } site)
                    sites[site.Id] = View(site);
                foreach (var piece in building.Pieces)
                    if (visible(piece.Position) && Data(piece.RecordId) is not null
                        && world.Fixtures.GetTownPieceMachineSite(world, building, piece) is { } part)
                        sites[part.Id] = View(part);
            }
        return sites.Values.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();

        WorkSiteView View(BuildSite site) => new(site.Id, site.Position, site.Owner, world.BuildingRevision(site))
        {
            Record = site.Record,
            Name = site.Name.Length > 0 ? site.Name : _db.Find(site.Record)?.Name ?? site.Record,
            Kind = WorkSiteViews.KindOf(world, site.Id, site),
        };
    }

    /// <summary>
    /// The training dummies' sites by id, made on first use.
    /// </summary>
    readonly Dictionary<string, (Locks.Fixture Source, BuildSite Site)> _dummySites = new(StringComparer.Ordinal);
    /// <summary>
    /// A town training dummy (<see cref = "Locks.FixtureKind.Training"/>, docs/simulation.md "Production"): like a rock, no BuildSite of the registry,
    /// so it is neither drawn, saved nor built again; a complete site of the town building's owner, made from the fixture once its town has
    /// registered. Its machine lives in World.Machines and is not saved.
    /// </summary>
    BuildSite? TownDummy(World world, string id)
    {
        if (world.Fixtures.Find(id)is not { Kind: Locks.FixtureKind.Training } f || _db.Find(f.RecordId)is not { Type: FcsRecordType.Building } building)
            return null;
        if (_dummySites.TryGetValue(id, out var known) && ReferenceEquals(known.Source, f) && known.Site.Owner == f.Owner)
            return known.Site;
        var site = new BuildSite
        {
            Id = id,
            Record = f.RecordId,
            Name = building.Name,
            Position = f.Position,
            Rotation = SimRotation.AroundAxis(Vector3.UnitY, f.Yaw),
            Owner = f.Owner,
            Materials = [],
            Complete = true,
        };
        _dummySites[id] = (f, site);
        return site;
    }

    /// <summary>
    /// The site a natural id describes, whether or not a rock stands there yet: a BUILDING whose machine is operable, whatever its <c>world
    /// resource mining</c> (0: yield 1). The placer makes the rock building natural (+0xc0) whether or not it has <c>is foliage</c> (<b>Verified</b>,
    /// <c>FUN_1406d2410</c> passes the factory <c>FUN_14057cc70</c> the flag that sets it). Owned by no faction (-1: the original's <c>nofac</c> of
    /// its town NO_TOWN) until a player character works it; complete. Null for an id naming no such BUILDING.
    /// </summary>
    BuildSite? ParseNatural(string id)
    {
        int at = id.LastIndexOf('@');
        var parts = at > 0 ? id[(at + 1)..].Split(',') : [];
        if (parts.Length != 3 || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
            return null;

        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return null;

        string record = id[NaturalPrefix.Length..at];
        if (_db.Find(record) is not { Type: FcsRecordType.Building } building) return null;
        if (Data(record) is not { Operable: true }) return null;

        return new BuildSite { Id = id, Record = record, Name = building.Name, Position = new Vector3(x, y, z), Owner = -1, Materials = [],
            Complete = true };
    }

    /// <summary>
    /// The machine of a worked rock read from a save (docs/formats/save.md "Rock machines"): made empty with the given owner and player town, for
    /// the caller to fill. Null for an id naming no rock, or one that already has a machine.
    /// </summary>
    public Machine? RestoreRock(World world, string id, int owner, int town)
    {
        if (!IsNatural(id) || world.Machines.Find(id) is not null || ParseNatural(id) is not { } site) return null;
        site.Owner = owner;
        site.Town = town;
        ApplyNaturalClaim(world, site);
        if (Create(world, site) is not { } m) return null;

        _restoredRocks[id] = site;
        _naturalSites.Remove(id);
        _naturalAvailability.Remove(id);

        world.Machines.Add(m);
        return m;
    }

    /// <summary>
    /// The owner and player town of a worked rock's site, including a restored rock awaiting placement; (-1, 0) for an unknown site.
    /// </summary>
    public (int Owner, int Town) RockClaim(string id) =>
        (_naturalSites.GetValueOrDefault(id) ?? _restoredRocks.GetValueOrDefault(id)) is { } site ? (site.Owner, site.Town) : (-1, 0);

    /// <summary>
    /// Whether a saved or previously available rock waits for its authoritative source: its inventory is kept, without allowing work.
    /// </summary>
    bool RockAwaited(string id) => _restoredRocks.ContainsKey(id) || _naturalSites.GetValueOrDefault(id) is { Complete: false };

    /// <summary>
    /// The rocks' resource yields by building instance, read from the resource map on first use.
    /// </summary>
    readonly Dictionary<string, float> _naturalYields = new(StringComparer.Ordinal);
    /// <summary>
    /// The richness line of the building <paramref name = "instance"/> names (<c>ProductionBuilding::getGUIFertility</c>, function 1 or 27 with a
    /// resource): a machine's yield, or a rock's before it has been mined (no machine yet); null for anything else.
    /// </summary>
    public RichnessView? RichnessOf(World world, string? instance)
    {
        if (instance is null)
            return null;
        if (world.Machines.Find(instance)is { } m)
            return m.Data is { Function: MachineData.MineFunction or MachineData.NaturalMineFunction, Resource: not 0 and var r } ? new(instance, r, m.Yield)
            {
                SiteRevision = WorkSiteRevision(world, instance),
                Owner = Natural(world, instance)?.Owner ?? -1,
                TownName = TownNameOf(world, Natural(world, instance))
            }

            : null;
        if (Natural(world, instance)is not { } site || Data(site.Record)is not { Resource: not 0 and var resource } data)
            return null;
        if (!_naturalYields.TryGetValue(instance, out float y))
            _naturalYields[instance] = y = _resources.NodeYield(resource, site.Position);
        return new(instance, resource, y)
        {
            SiteRevision = world.BuildingRevision(site),
            Owner = site.Owner,
            TownName = TownNameOf(world, site),
            Efficiency = new(0, data.PowerOperators, 1, 1, data.IsConsumer, data.OutputRate * (site.Owner >= 0 ? ResearchFor(world, site.Owner).Upgrade(data.Id).ProductionMult : 1), y)
        };
    }

    /// <summary>
    /// The name of the player town a worked rock joined as the mods' text sources show it (null: none, the original's NO_TOWN, which the panel's
    /// <c>Town:</c> line leaves out).
    /// </summary>
    static string? TownNameOf(World world, BuildSite? site) =>
        site is { Town: not 0 and var number } && world.Buildings.Towns.FirstOrDefault(t => t.Number == number) is { } town
            ? world.ShownName(town)
            : null;
}
