using Meitou.Content;

namespace Meitou.Data.Parity;

/// <summary>
/// Checks, after Steam delivered a plan's Workshop items or direct server mod sync materialized a session mod root, that the files on disk are the
/// server's: each synced mod is found again and its digests compared with the server's entry. A code mod's DLLs only run after this passes and the
/// load order is switched to the server's.
/// </summary>
public static class ModSyncVerifier
{
    /// <summary>
    /// The mods of <paramref name="plan"/> whose folders do not now match <paramref name="server"/>'s entries, with why; empty when every one does.
    /// </summary>
    public static IReadOnlyList<(string Name, string Problem)> Verify(GameInstall install, ModParityManifest server, ModSyncPlan plan)
    {
        var mods = ModList.Discover(install).ToDictionary(m => m.Name, StringComparer.Ordinal);
        var problems = new List<(string Name, string Problem)>();
        var checkedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var download in plan.Downloads)
        {
            if (checkedNames.Add(download.Name) && Problem(server, download.Name, mods) is { } problem)
                problems.Add((download.Name, problem));
        }

        foreach (var direct in plan.DirectDownloads)
        {
            if (checkedNames.Add(direct.Name) && Problem(server, direct.Name, mods) is { } problem)
                problems.Add((direct.Name, problem));
        }

        return problems;
    }

    /// <summary>
    /// For <see cref="ModSyncPlan.For(IReadOnlyList{ModParityDifference}, Func{string, bool})"/>: whether the mod named is on the disk of
    /// <paramref name="install"/> with the files of <paramref name="server"/>'s entry of it. Reads a mod's folder only when asked about it.
    /// </summary>
    public static Func<string, bool> InstalledAsServer(GameInstall install, ModParityManifest server)
    {
        var mods = ModList.Discover(install).ToDictionary(m => m.Name, StringComparer.Ordinal);
        return name => mods.TryGetValue(name, out var mod)
            && server.Mods.FirstOrDefault(m => m.Name == name) is { } wanted
            && wanted.SameContent(ModParityBuilder.EntryOf(mod, includeCode: wanted.HasCode));
    }

    /// <summary>
    /// Why the mod <paramref name="modName"/> is not the server's, or null when it matches.
    /// </summary>
    static string? Problem(ModParityManifest server, string modName, Dictionary<string, ModInfo> mods)
    {
        if (!mods.TryGetValue(modName, out var mod)) return "not installed";

        var wanted = server.Mods.FirstOrDefault(m => m.Name == modName);
        if (wanted is null) return null;

        var own = ModParityBuilder.EntryOf(mod, includeCode: wanted.HasCode);
        return wanted.SameContent(own) ? null : string.Join(", ", wanted.PartsDifferingFrom(own).DefaultIfEmpty("differs"));
    }
}
