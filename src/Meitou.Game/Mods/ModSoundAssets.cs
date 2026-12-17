using Meitou.Content;
using Meitou.Simulation.Replication;

namespace Meitou.Modding;

/// <summary>
/// Names the loose sound files of loaded code mods and enabled data/session mods for the wire (<see cref="IModSoundAssets"/>):
/// <c>mod id or name/path under the mod's folder</c>, with forward slashes, so a replica with the same mod installed (including mods synced
/// into an isolated server-mods session directory or data mods referenced by a server-only code mod) finds its own copy and no server filesystem
/// path crosses the wire.
/// </summary>
public sealed class ModSoundAssets : IModSoundAssets
{
    /// <summary>
    /// The separator between a mod's id/name and the file's path.
    /// </summary>
    const char IdSeparator = '/';

    /// <summary>
    /// Loaded code mods provider.
    /// </summary>
    readonly Func<IReadOnlyList<LoadedMod>> _mods;

    /// <summary>
    /// Optional enabled mod folders provider (<c>(Name, Folder)</c>) for resolving loose WAV assets in data/synced mods without a client C# DLL.
    /// </summary>
    readonly Func<IReadOnlyList<(string Name, string Folder)>>? _folders;

    /// <summary>
    /// Resolves loose sounds across loaded <paramref name="mods"/> and optional enabled mod <paramref name="folders"/>.
    /// </summary>
    /// <summary>
    /// Forwarding 1-argument constructor preserving binary compatibility with <c>Meitou.References</c>.
    /// </summary>
    public ModSoundAssets(Func<IReadOnlyList<LoadedMod>> mods) : this(mods, null)
    {
    }

    /// <summary>
    /// Resolves loose sounds across loaded <paramref name="mods"/> and optional enabled mod <paramref name="folders"/>.
    /// </summary>
    public ModSoundAssets(Func<IReadOnlyList<LoadedMod>> mods, Func<IReadOnlyList<(string Name, string Folder)>>? folders)
    {
        _mods = mods;
        _folders = folders;
    }

    /// <inheritdoc />
    public string? IdOf(string path)
    {
        string full = Path.GetFullPath(path);
        foreach (var mod in _mods())
        {
            string folder = FolderOf(mod.Info.Folder);
            if (!full.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;

            string relative = Path.GetRelativePath(folder, full).Replace(Path.DirectorySeparatorChar, IdSeparator);
            return mod.Manifest.Id + IdSeparator + relative;
        }

        if (_folders is null) return null;

        foreach (var (name, rawFolder) in _folders())
        {
            string folder = FolderOf(rawFolder);
            if (!full.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;

            string relative = Path.GetRelativePath(folder, full).Replace(Path.DirectorySeparatorChar, IdSeparator);
            return name + IdSeparator + relative;
        }

        return null;
    }

    /// <inheritdoc />
    public string? PathOf(string id)
    {
        int cut = id.IndexOf(IdSeparator);
        if (cut <= 0) return null;

        string wanted = id[..cut];
        string rel = id[(cut + 1)..];
        if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal)) return null;

        foreach (var mod in _mods())
        {
            if (mod.Manifest.Id != wanted && !string.Equals(mod.Info.Name, wanted, StringComparison.OrdinalIgnoreCase)) continue;

            if (InsideFolder(mod.Info.Folder, rel) is { } found) return found;
        }

        if (_folders is null) return null;

        foreach (var (name, folder) in _folders())
        {
            if (!string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) continue;

            if (InsideFolder(folder, rel) is { } found) return found;
        }

        return null;
    }

    /// <summary>
    /// Resolves <paramref name="rel"/> safely inside <paramref name="modFolder"/>; null when escaping or missing on disk.
    /// </summary>
    static string? InsideFolder(string modFolder, string rel)
    {
        string folder = FolderOf(modFolder);
        string full = Path.GetFullPath(rel.Replace(IdSeparator, Path.DirectorySeparatorChar), folder);
        return full.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    /// <summary>
    /// The mod's folder as a full path ending in a separator, so a prefix test cannot match a sibling folder.
    /// </summary>
    static string FolderOf(string folder) => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
}
