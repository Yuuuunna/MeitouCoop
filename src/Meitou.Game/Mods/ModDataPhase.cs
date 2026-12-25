using Meitou.Content;
using Meitou.Data;

namespace Meitou.Modding;

/// <summary>
/// The game data as a session reads it, with the code mods' data phase (docs/modding.md "Data phase"): when an enabled code mod's entry type
/// declares <see cref="IModDataPhase"/> (<see cref="ModDataScan"/>), every enabled code mod's code is loaded while the data is read, each such mod
/// changes the merged records in load order before the loader's own passes, and <see cref="GameMods.StartMods"/> later initializes the mods loaded
/// here. When none declares it, nothing is loaded here and the data and the mods load as before. On a client run (without <c>--server</c>), code
/// mods whose <c>meitou.json</c> declares <c>"serverOnly": true</c> are skipped so shared Kenshi installs join cleanly without loading authority-only
/// DLLs on clients.
/// </summary>
sealed class ModDataPhase(GameInstall install, bool isServer = false)
{
    /// <summary>
    /// The code mods on disk (<see cref="ModHost.CodeMods(GameInstall)"/>), filtered for <c>serverOnly</c> when running as a client, read once.
    /// </summary>
    readonly Lazy<(List<ModInfo> Enabled, List<ModInfo> Disabled)> _codeMods = new(() => DiscoverForRole(install, isServer));

    /// <summary>
    /// The code mods whose code was loaded for the data phase, not yet initialized; null when no enabled code mod has a data phase (or the data was
    /// not read through <see cref="LoadData"/>).
    /// </summary>
    internal ModHost? Mods { get; private set; }

    /// <summary>
    /// The enabled code mods <see cref="Mods"/> was loaded from, in order (the covered ones left out); empty when <see cref="Mods"/> is null.
    /// </summary>
    internal IReadOnlyList<ModInfo> Enabled { get; private set; } = [];

    /// <summary>
    /// Fresh copies of the code mods on disk, enabled in <c>mods.cfg</c> order and disabled, as <see cref="ModHost.CodeMods(GameInstall)"/> gives
    /// them; read from disk once per session.
    /// </summary>
    internal (List<ModInfo> Enabled, List<ModInfo> Disabled) CodeMods() => ([.. _codeMods.Value.Enabled], [.. _codeMods.Value.Disabled]);

    /// <summary>
    /// Reads the install's game data (<see cref="GameDatabase.Load"/>) with the data phase between the translations and the loader's passes.
    /// </summary>
    internal GameDatabase LoadData() => GameDatabase.Load(LoadOrder.FromInstall(install), Edit);

    /// <summary>
    /// Discovers code mods on disk, moving <c>"serverOnly": true</c> mods out of the enabled list when <paramref name="isServer"/> is false.
    /// </summary>
    internal static (List<ModInfo> Enabled, List<ModInfo> Disabled) DiscoverForRole(GameInstall install, bool isServer)
    {
        var (enabled, disabled) = ModHost.CodeMods(install);
        if (isServer || enabled.Count == 0) return (enabled, disabled);

        for (int i = enabled.Count - 1; i >= 0; i--)
        {
            string manifestPath = Path.Combine(enabled[i].Folder, ModList.CodeManifestFile);
            if (CodeModManifest.TryRead(manifestPath, out _) is { ServerOnly: true })
            {
                disabled.Add(enabled[i]);
                enabled.RemoveAt(i);
            }
        }

        return (enabled, disabled);
    }

    /// <summary>
    /// The data phase on the merged records, when an enabled code mod that is not built in has one.
    /// </summary>
    void Edit(GameDatabase data)
    {
        if (_codeMods.Value.Enabled.Count == 0) return;

        var phased = _codeMods.Value.Enabled
            .Where(m => !BuiltInMods.IsCovered(m))
            .Where(ModDataScan.HasDataPhase)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (phased.Count == 0) return;

        var (enabled, disabled) = CodeMods();
        BuiltInMods.SkipCovered(enabled, disabled);
        Console.WriteLine($"mods      data phase: the code of {enabled.Count} code mod(s) loads with the game data");
        Enabled = enabled;
        Mods = ModHost.Prepare(enabled, disabled, GameMods.RunningVersion());
        Mods.EditData(data, phased, install);
    }
}
