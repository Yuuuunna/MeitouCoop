using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Saving;

/// <summary>
/// Private map knowledge for multiplayer profiles. The local profile uses the native world records.
/// </summary>
internal static class PlayerMapSave
{
    /// <summary>
    /// A placed town or a wild nest, keyed by its native instance ID.
    /// </summary>
    internal sealed record Place(string Instance, TownKnowledge Flags);

    /// <summary>
    /// One profile's checkpoint map. Factions use the checkpoint's stable faction catalogue.
    /// </summary>
    internal sealed record SavedMap(PlayerId Player, Place[] Towns, Place[] Camps, int[] Factions);

    /// <summary>
    /// A detached map with site references resolved against the loaded world's layout.
    /// </summary>
    internal sealed record RestoredMap(PlayerId Player, TownKnowledge[] Towns, CampView[] Camps, HashSet<int> Factions);

    /// <summary>
    /// Captures remote profiles after the native save has assigned IDs to newly placed nests.
    /// </summary>
    internal static SavedMap[] Capture(World world, PopulationData data)
    {
        var population = world.SystemOf<PopulationSystem>();
        return [.. world.Players.All.Where(p => p.Id != PlayerId.Local).Select(p => CaptureMap(p, data, population))];
    }

    /// <summary>
    /// Captures a single profile's knowledge with persistent place references.
    /// </summary>
    static SavedMap CaptureMap(WorldPlayer player, PopulationData data, PopulationSystem? population)
    {
        var state = player.State;
        var towns = new List<Place>();
        for (int site = 0; site < state.Towns.Length; site++)
        {
            var flags = state.Towns[site];
            if (flags == TownKnowledge.None) continue;
            if (site >= data.Sites.Count || data.Sites[site].InstanceId is not { Length: > 0 } instance)
                throw new InvalidDataException("Player map references a town without a saved instance.");
            towns.Add(new(instance, ValidFlags(flags)));
        }

        var camps = new List<Place>();
        foreach (var camp in state.Camps)
        {
            if (camp.Known == TownKnowledge.None) continue;
            if (population is null || !population.NestSaveId(camp.Site, out var nest))
                throw new InvalidDataException("Player map references a camp without a saved nest instance.");
            camps.Add(new(nest.Instance, ValidFlags(camp.Known)));
        }

        if (state.KnownFactions.Any(f => (uint)f >= (uint)data.Factions.Count))
            throw new InvalidDataException("Player map references an unknown faction.");
        return new(player.Id, [.. towns], [.. camps], [.. state.KnownFactions.Order()]);
    }

    /// <summary>
    /// The current schema describes every remote profile exactly once, including profiles with an empty map.
    /// </summary>
    internal static void ValidateIdentities(SavedMap[] maps, SavedPlayer[] players)
    {
        var required = players.Select(p => p.Id).Where(p => p != PlayerId.Local).ToHashSet();
        foreach (var map in maps)
            if (map is null || !required.Remove(map.Player) || map.Towns is null || map.Camps is null || map.Factions is null)
                throw new InvalidDataException("Invalid player map or duplicate profile.");
        if (required.Count != 0) throw new InvalidDataException("A multiplayer profile has no map record.");
    }

    /// <summary>
    /// Validates and resolves every map before installing the restored profiles.
    /// </summary>
    internal static RestoredMap[] PrepareRestore(World world, PopulationData data, SavedMap[] maps)
    {
        if (maps.Length == 0) return [];

        var sites = data.Sites.Where(site => site.InstanceId.Length > 0).ToDictionary(site => site.InstanceId, site => site.Index, StringComparer.Ordinal);
        var camps = maps.Any(map => map.Camps.Length > 0) ? SavedCamps(world) : new Dictionary<string, CampView>(StringComparer.Ordinal);
        return [.. maps.Select(map => ResolveMap(map, sites, camps, data))];
    }

    /// <summary>
    /// Rebuilds the index of persistent nest IDs against the saved world's current wild layout.
    /// </summary>
    static Dictionary<string, CampView> SavedCamps(World world)
    {
        var population = world.SystemOf<PopulationSystem>() ?? throw new InvalidDataException("Player camps require a wild population.");
        population.EnsureWild(world);
        var camps = new Dictionary<string, CampView>(StringComparer.Ordinal);
        foreach (var site in population.WildSites)
        {
            if (site.SaveInstance is not { } instance) continue;
            var centre = site.Spots[0];
            camps.Add(instance, population.MapCamp(site, new(centre.X, 0, centre.Y), TownKnowledge.None));
        }
        return camps;
    }

    /// <summary>
    /// Resolves one player's known locations and checks its faction references.
    /// </summary>
    static RestoredMap ResolveMap(SavedMap map, Dictionary<string, int> sites, Dictionary<string, CampView> camps, PopulationData data)
    {
        var towns = map.Towns.Length == 0 ? [] : new TownKnowledge[data.Sites.Count];
        int townCount = 0;
        foreach (var town in map.Towns)
        {
            if (town is null || !sites.TryGetValue(town.Instance, out int site) || towns[site] != TownKnowledge.None)
                throw new InvalidDataException("Invalid or duplicate town in player map.");
            towns[site] = ValidFlags(town.Flags);
            townCount = Math.Max(townCount, site + 1);
        }
        Array.Resize(ref towns, townCount);

        var knownCamps = new List<CampView>(map.Camps.Length);
        var campSites = new HashSet<int>();
        foreach (var place in map.Camps)
        {
            if (place is null || !camps.TryGetValue(place.Instance, out var camp) || !campSites.Add(camp.Site))
                throw new InvalidDataException("Invalid or duplicate camp in player map.");
            knownCamps.Add(camp with { Known = ValidFlags(place.Flags) });
        }

        var factions = map.Factions.ToHashSet();
        if (factions.Count != map.Factions.Length || factions.Any(f => (uint)f >= (uint)data.Factions.Count))
            throw new InvalidDataException("Invalid or duplicate faction in player map.");
        return new(map.Player, towns, [.. knownCamps], factions);
    }

    /// <summary>
    /// Each stored place has at least one known map flag.
    /// </summary>
    static TownKnowledge ValidFlags(TownKnowledge flags)
    {
        const TownKnowledge all = TownKnowledge.Discovered | TownKnowledge.Explored | TownKnowledge.Recent;
        if (flags == TownKnowledge.None || (flags & ~all) != 0) throw new InvalidDataException("Invalid player map flags.");
        return flags;
    }
}
