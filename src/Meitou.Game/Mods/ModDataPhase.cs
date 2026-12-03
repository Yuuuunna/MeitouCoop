using Meitou.Content;
using Meitou.Data;

namespace Meitou.Modding;

/// <summary>
/// The game data as a session reads it, with the code mods' data phase (docs/modding.md "Data phase"): when an enabled code mod's entry type
/// declares <see cref="IModDataPhase"/> (<see cref="ModDataScan"/>), every enabled code mod's code is loaded while the data is read, each such mod
/// changes the merged records in load order before the loader's own passes, and <see cref="ModHost.Start"/> later initializes the mods loaded
/// here. When none declares it, nothing is loaded here and the data and the mods load as before. It also reads the session's code mods once for
/// the warm-up, the data phase and the start.
/// </summary>
/// <param name="install">The game install for this world.</param>
/// <param name="allowed">The permitted code mod names, or null to use the enabled load list for local play.</param>
/// <param name="gameVersion">The game version used for compatibility checks.</param>
public sealed class ModDataPhase(GameInstall install, IReadOnlySet<string>? allowed, CodeModVersion? gameVersion = null)
{
    /// <summary>
    /// The code mods on disk (<see cref="ModHost.CodeMods(GameInstall)"/>), read once on first use.
    /// </summary>
    readonly Lazy<(List<ModInfo> Enabled, List<ModInfo> Disabled)> _codeMods = new(() => ModHost.CodeMods(install));

    /// <summary>
    /// The code mods whose code was loaded for the data phase, not yet initialized; null when no enabled code mod has a data phase (or the data was
    /// not read through <see cref="LoadData"/>).
    /// </summary>
    public ModHost? Mods { get; private set; }

    /// <summary>
    /// The enabled code mods <see cref="Mods"/> was loaded from, in order (the covered ones left out); empty when <see cref="Mods"/> is null.
    /// </summary>
    public IReadOnlyList<ModInfo> Enabled { get; private set; } = [];

    /// <summary>
    /// Fresh copies of the code mods on disk, enabled in <c>mods.cfg</c> order and disabled, as <see cref="ModHost.CodeMods(GameInstall)"/> gives
    /// them; read from disk once per session.
    /// </summary>
    public (List<ModInfo> Enabled, List<ModInfo> Disabled) CodeMods() => ([.. _codeMods.Value.Enabled], [.. _codeMods.Value.Disabled]);

    /// <summary>
    /// Reads the install's game data (<see cref="GameDatabase.Load"/>) with the data phase between the translations and the loader's passes.
    /// </summary>
    public GameDatabase LoadData() => _database ??= GameDatabase.Load(LoadOrder.FromInstall(install), Edit);

    /// <summary>The session reads and edits its database once, shared by codecs, rendering and simulation.</summary>
    GameDatabase? _database;

    /// <summary>
    /// The data phase on the merged records, when an enabled code mod that is not built in has one.
    /// </summary>
    void Edit(GameDatabase data)
    {
        var enabledOnDisk = _codeMods.Value.Enabled;
        if (enabledOnDisk.Count == 0) return;

        var loadable = allowed ?? enabledOnDisk.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var phased = enabledOnDisk
            .Where(m => loadable.Contains(m.Name) && !BuiltInMods.IsCovered(m))
            .Where(ModDataScan.HasDataPhase)
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (phased.Count == 0) return;

        var (enabled, disabled) = CodeMods();
        BuiltInMods.SkipCovered(enabled, disabled);
        Console.WriteLine($"mods      data phase: the code of {enabled.Count} code mod(s) loads with the game data");
        Enabled = enabled;
        Mods = ModHost.Prepare(enabled, loadable, disabled, gameVersion);
        Mods.EditData(data, phased);
        if (Mods.Refused.Keys.Any(loadable.Contains))
            throw new InvalidDataException("A code mod failed during the data phase; its database cannot be used.");
    }
}
