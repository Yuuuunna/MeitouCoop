using System.Numerics;
using System.Runtime.InteropServices;

namespace Meitou.Simulation.Construction;

/// <summary>
/// Shares the immutable building projection while its live fields and authority revisions agree.
/// </summary>
internal sealed class BuildingViews
{
    /// <summary>
    /// The last list handed out to snapshot readers.
    /// </summary>
    BuildingSnapshot[] _published = [];

    /// <summary>
    /// Working list reused at each serial publication.
    /// </summary>
    readonly List<BuildingSnapshot> _next = [];

    /// <summary>
    /// Reads the displayable sites in registry order and reuses unchanged rows.
    /// </summary>
    public IReadOnlyList<BuildingSnapshot> Read(BuildingRegistry registry, Func<BuildSite, ulong>? revision)
    {
        _next.Clear();
        var sites = registry.All;
        for (int i = 0; i < sites.Count; i++)
        {
            var site = sites[i];
            if (site.LevelMachine) continue;

            var previous = _next.Count < _published.Length ? _published[_next.Count] : null;
            _next.Add(ReadSite(registry, site, revision, previous));
        }

        if (!CollectionsMarshal.AsSpan(_next).SequenceEqual(_published)) _published = _next.ToArray();
        return _published;
    }

    /// <summary>
    /// Resolves site, root and town fields without cloning an unchanged building.
    /// </summary>
    static BuildingSnapshot ReadSite(BuildingRegistry registry, BuildSite site, Func<BuildSite, ulong>? revision, BuildingSnapshot? previous)
    {
        ulong stamp = revision?.Invoke(site) ?? 0;
        ulong root = RootRevision(registry, site, revision, stamp);
        var townRoot = registry.TownRoot(site);
        string? town = townRoot.LevelTown?.Name ?? registry.FindTown(townRoot.Town)?.Name;
        string? townRecord = townRoot.LevelTown?.Id;
        var materials = ReadMaterials(site, previous?.Materials);
        if (previous is not null && ReferenceEquals(materials, previous.Materials) && Matches(previous, site, town, townRecord, stamp, root))
            return previous;

        return new(site.Id, site.Record, site.Position, site.Rotation, site.Floor, site.Parent, site.Owner, site.Progress, site.Target, materials,
            site.Complete, site.Paused)
        {
            SiteRevision = stamp, RootRevision = root, Dismantling = site.Dismantling, WallParent = site.WallParent,
            Public = site.Public, TownName = town, TownRecord = townRecord, LevelPlacement = site.LevelPlacement,
            Destroyed = site.Destroyed, Name = site.Name, CustomName = site.CustomName, Outside = site.Outside,
            Carrier = site.Carried?.Carrier, CarriedAt = site.Carried?.Local ?? default, CarriedTurn = site.Carried?.Turn ?? Quaternion.Identity,
            Stowed = site.Stowed
        };
    }

    /// <summary>
    /// Reads the root target's revision, sharing the site's revision when it is the root.
    /// </summary>
    static ulong RootRevision(BuildingRegistry registry, BuildSite site, Func<BuildSite, ulong>? revision, ulong stamp)
    {
        if (revision is null || ConstructionSystem.Root(registry, site) is not { } root) return 0;

        return ReferenceEquals(site, root) ? stamp : revision(root);
    }

    /// <summary>
    /// Checks the live projection against the old one, including fields code mods can set directly.
    /// </summary>
    static bool Matches(BuildingSnapshot view, BuildSite site, string? town, string? townRecord, ulong stamp, ulong root)
    {
        var geometry = (view.Id, view.Record, view.Position, view.Rotation, view.Floor, view.Parent, view.WallParent, view.LevelPlacement);
        if (geometry != (site.Id, site.Record, site.Position, site.Rotation, site.Floor, site.Parent, site.WallParent, site.LevelPlacement)) return false;

        var work = (view.Owner, view.Progress, view.Target, view.Complete, view.Paused, view.Dismantling, view.Public, view.Destroyed);
        if (work != (site.Owner, site.Progress, site.Target, site.Complete, site.Paused, site.Dismantling, site.Public, site.Destroyed)) return false;

        var names = (view.TownName, view.TownRecord, view.Name, view.CustomName, view.SiteRevision, view.RootRevision);
        if (names != (town, townRecord, site.Name, site.CustomName, stamp, root)) return false;

        return (view.Outside, view.Carrier, view.CarriedAt, view.CarriedTurn, view.Stowed)
            == (site.Outside, site.Carried?.Carrier, site.Carried?.Local ?? default, site.Carried?.Turn ?? Quaternion.Identity, site.Stowed);
    }

    /// <summary>
    /// Shares the material array until a displayed amount or material changes.
    /// </summary>
    static IReadOnlyList<MaterialView> ReadMaterials(BuildSite site, IReadOnlyList<MaterialView>? previous)
    {
        if (site.Materials.Length == 0) return Array.Empty<MaterialView>();
        if (previous is not null && MaterialsMatch(site, previous)) return previous;

        var materials = new MaterialView[site.Materials.Length];
        for (int i = 0; i < materials.Length; i++) materials[i] = MaterialOf(site, i);

        return materials;
    }

    /// <summary>
    /// Compares the current material fields without copying their entries.
    /// </summary>
    static bool MaterialsMatch(BuildSite site, IReadOnlyList<MaterialView> previous)
    {
        if (previous.Count != site.Materials.Length) return false;

        for (int i = 0; i < previous.Count; i++)
            if (previous[i] != MaterialOf(site, i)) return false;

        return true;
    }

    /// <summary>
    /// Reads the fields of one material row.
    /// </summary>
    static MaterialView MaterialOf(BuildSite site, int index)
    {
        var material = site.Materials[index];
        return new(material.Item, material.Required, material.Delivered);
    }
}
