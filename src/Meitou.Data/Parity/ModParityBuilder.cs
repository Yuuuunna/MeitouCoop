using Meitou.Content;
using Meitou.Data.World;

namespace Meitou.Data.Parity;

/// <summary>
/// Makes the <see cref="ModParityManifest"/> of an install's loaded data (docs/replication.md "Mod parity"): the files of the load order in order, then
/// the enabled mods whose data did not load, each as its <see cref="ModParityEntry"/>, from the folders they are in. Server-only code mods
/// (<see cref="CodeModManifest.ServerOnly"/> or <c>--server-only-mods</c>) that add no client-required data records are omitted so clients do not need
/// them installed to join.
/// </summary>
public static class ModParityBuilder
{
    /// <summary>
    /// The config key of the ground heightmap repair (<see cref="HeightmapRepair.IsOn"/>): it moves the ground every placement stands on.
    /// </summary>
    public const string FixGroundKey = "fix-ground";

    /// <summary>
    /// Classification of a server-only code mod during parity construction.
    /// </summary>
    enum ServerOnlyDisposition
    {
        /// <summary>
        /// Regular client+server mod: keep its full entry and code digests.
        /// </summary>
        Full,

        /// <summary>
        /// Pure server-only code mod (zero FCS records, no leveldata/collision/Lua, no data-phase <c>CodeEdits</c>): omit completely from parity.
        /// </summary>
        OmitEntirely,

        /// <summary>
        /// Hybrid mod with client-visible FCS/leveldata/asset files and server-only C# assemblies (no data-phase <c>CodeEdits</c>): keep data digests
        /// while omitting C# DLLs and <c>meitou.json</c>.
        /// </summary>
        DataOnlyStripCode,
    }

    /// <summary>
    /// The manifest of <paramref name="files"/> (a loaded database's <see cref="GameDatabase.Files"/>: file names in load order) of
    /// <paramref name="install"/>, with the given build, settings and code edits (<see cref="GameDatabase.CodeEdits"/>). Kept for API compatibility.
    /// </summary>
    public static ModParityManifest Build(
        GameInstall install, IReadOnlyList<string> files, IReadOnlyList<string> codeEdits, string engine, IReadOnlyDictionary<string, string> config) =>
        Build(install, files, codeEdits, engine, config, null);

    /// <summary>
    /// The manifest of <paramref name="files"/> of <paramref name="install"/>, omitting pure server-only code mods (declared via
    /// <c>"serverOnly": true</c> in <c>meitou.json</c> or listed in <paramref name="extraServerOnlyMods"/>) provided they produced no data-phase
    /// <paramref name="codeEdits"/> or client-required data records, and stripping code digests from hybrid data + server-only code mods.
    /// </summary>
    public static ModParityManifest Build(
        GameInstall install,
        IReadOnlyList<string> files,
        IReadOnlyList<string> codeEdits,
        string engine,
        IReadOnlyDictionary<string, string> config,
        IReadOnlySet<string>? extraServerOnlyMods)
    {
        var mods = ModList.Discover(install).ToDictionary(m => m.Name, StringComparer.Ordinal);
        string[] rawNames = [.. files, .. EnabledBeyond(install, files, mods)];

        var kept = new List<(string FileName, bool IncludeCode)>(rawNames.Length);
        foreach (string file in rawNames)
        {
            if (LoadOrder.BaseFiles.Contains(file))
            {
                kept.Add((file, true));
                continue;
            }

            string modName = Path.GetFileNameWithoutExtension(file);
            if (!mods.TryGetValue(modName, out var mod))
            {
                kept.Add((file, true));
                continue;
            }

            switch (ClassifyServerOnly(mod, codeEdits, extraServerOnlyMods))
            {
                case ServerOnlyDisposition.OmitEntirely:
                    break;
                case ServerOnlyDisposition.DataOnlyStripCode:
                    kept.Add((file, false));
                    break;
                default:
                    kept.Add((file, true));
                    break;
            }
        }

        var entries = new ModParityEntry[kept.Count];
        Parallel.For(0, kept.Count, i => entries[i] = EntryOf(install, kept[i].FileName, mods, kept[i].IncludeCode));
        return new ModParityManifest(engine, config, entries, codeEdits);
    }

    /// <summary>
    /// Computes the exact client-required enabled mod list (omitting pure server-only code mods) and the subset of hybrid mods whose server-only C#
    /// binaries must be stripped when building a <see cref="ModSync.ServerModPackage"/>.
    /// </summary>
    public static (IReadOnlyList<string> ClientEnabledMods, IReadOnlySet<string> StripServerOnlyCodeMods) PlanClientRequiredMods(
        GameInstall install,
        IReadOnlyList<string> codeEdits,
        IReadOnlySet<string>? extraServerOnlyMods = null)
    {
        var mods = ModList.Discover(install).ToDictionary(m => m.Name, StringComparer.Ordinal);
        var clientMods = new List<string>();
        var stripCode = new HashSet<string>(StringComparer.Ordinal);

        foreach (string modName in ModList.ReadEnabled(install))
        {
            if (!mods.TryGetValue(modName, out var mod)) continue;

            switch (ClassifyServerOnly(mod, codeEdits, extraServerOnlyMods))
            {
                case ServerOnlyDisposition.OmitEntirely:
                    break;
                case ServerOnlyDisposition.DataOnlyStripCode:
                    clientMods.Add(modName);
                    stripCode.Add(modName);
                    break;
                default:
                    clientMods.Add(modName);
                    break;
            }
        }

        return (clientMods, stripCode);
    }

    /// <summary>
    /// Determines whether <paramref name="mod"/> is a server-only code mod and whether it can be omitted completely or stripped of C# assemblies.
    /// </summary>
    static ServerOnlyDisposition ClassifyServerOnly(ModInfo mod, IReadOnlyList<string> codeEdits, IReadOnlySet<string>? extraServerOnlyMods)
    {
        if (!mod.HasCode) return ServerOnlyDisposition.Full;

        var manifest = CodeModManifest.TryRead(mod.CodeManifestPath, out _);
        bool declaredServerOnly = manifest?.ServerOnly == true;
        bool configuredServerOnly = extraServerOnlyMods is not null
            && (extraServerOnlyMods.Contains(mod.Name)
                || (manifest is not null && extraServerOnlyMods.Contains(manifest.Id)));

        if (!declaredServerOnly && !configuredServerOnly) return ServerOnlyDisposition.Full;

        // If the mod mutated GameDatabase records during the data phase, clients need those mutations to keep identical simulation records.
        if (manifest is not null && HasDataPhaseEdits(manifest.Id, codeEdits))
            return ServerOnlyDisposition.Full;

        return ModFolderDigests.HasClientDataPayload(mod)
            ? ServerOnlyDisposition.DataOnlyStripCode
            : ServerOnlyDisposition.OmitEntirely;
    }

    /// <summary>
    /// Checks whether <paramref name="codeEdits"/> contains a <c>data phase &lt;modId&gt; &lt;sha&gt;</c> entry recorded for <paramref name="modId"/>.
    /// </summary>
    static bool HasDataPhaseEdits(string modId, IReadOnlyList<string> codeEdits)
    {
        if (codeEdits.Count == 0 || string.IsNullOrEmpty(modId)) return false;

        string prefix = "data phase " + modId + " ";
        foreach (string edit in codeEdits)
        {
            if (edit.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>
    /// The enabled mods on disk that <paramref name="files"/> does not name, in <c>mods.cfg</c> order, as <c>.mod</c> file names: a mod whose data file
    /// did not load still runs its Lua scripts and code (they are found from <c>mods.cfg</c>, not from the data), so its files are part of the manifest.
    /// </summary>
    static IEnumerable<string> EnabledBeyond(GameInstall install, IReadOnlyList<string> files, Dictionary<string, ModInfo> mods) =>
        ModList.ReadEnabled(install)
            .Where(name => mods.ContainsKey(name) && !files.Contains(name + ".mod", StringComparer.Ordinal))
            .Select(name => name + ".mod");

    /// <summary>
    /// The entry of one file of the load order: a core file by its path in <c>data</c>, a mod by name among <paramref name="mods"/>.
    /// </summary>
    static ModParityEntry EntryOf(GameInstall install, string file, Dictionary<string, ModInfo> mods, bool includeCode)
    {
        if (LoadOrder.BaseFiles.Contains(file)) return ModFolderDigests.ForCore(file, Path.Combine(install.DataDirectory, file));

        string name = Path.GetFileNameWithoutExtension(file);
        return mods.TryGetValue(name, out var mod) ? ModFolderDigests.ForMod(mod, includeCode) : Missing(name);
    }

    /// <summary>
    /// An entry for a file that is loaded but whose folder cannot be found now (a mod removed while the game runs): it matches no server's.
    /// </summary>
    static ModParityEntry Missing(string name) => new(name, ModParityKind.Mod, 0, false, "", ModFileGroup.None, ModFileGroup.None, [], []);

    /// <summary>
    /// The entry of <paramref name="mod"/> as its folder holds it now (<see cref="ModSyncVerifier"/> compares it with the server's); strips code
    /// digests automatically when the mod's <c>meitou.json</c> declares <c>"serverOnly": true</c>.
    /// </summary>
    public static ModParityEntry EntryOf(ModInfo mod)
    {
        bool includeCode = true;
        if (mod.HasCode && CodeModManifest.TryRead(mod.CodeManifestPath, out _) is { ServerOnly: true })
            includeCode = false;
        return ModFolderDigests.ForMod(mod, includeCode);
    }

    /// <summary>
    /// The entry of <paramref name="mod"/> with explicit <paramref name="includeCode"/> control when verifying against a server entry whose code was
    /// stripped via <c>--server-only-mods</c>.
    /// </summary>
    public static ModParityEntry EntryOf(ModInfo mod, bool includeCode) => ModFolderDigests.ForMod(mod, includeCode);

    /// <summary>
    /// The settings the replica's own data depends on, as this process runs: <see cref="FixGroundKey"/>, <c>on</c> or <c>off</c>. Other options of the
    /// server's simulation (attack slots, the fixes of combat, difficulty) are the server's alone: the replica never computes with them, so they are
    /// not compared. The name encoding (<c>--utf8-names</c>, UTF-8 on Linux and macOS whatever it says) is not one either: a name it reads differently
    /// shows as a mod that is missing, extra or changed.
    /// </summary>
    public static SortedDictionary<string, string> CurrentConfig() => new(StringComparer.Ordinal)
    {
        [FixGroundKey] = OnOff(HeightmapRepair.IsOn),
    };

    /// <summary>
    /// <c>on</c> or <c>off</c>.
    /// </summary>
    static string OnOff(bool value) => value ? "on" : "off";
}
