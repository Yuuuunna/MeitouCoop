using Meitou.Content;

namespace Meitou.Data.Parity;

/// <summary>
/// The process's own <see cref="ModParityManifest"/>, made once when a server starts listening or a client connects (it reads every mod's files, so
/// nothing makes it before). <see cref="Hash"/> is what a lobby publishes as <c>meitou_mods_hash</c>.
/// </summary>
public static class ModParity
{
    /// <summary>
    /// Guards <see cref="Ensure(GameInstall, GameDatabase, string)"/> and <see cref="s_serverOnlyMods"/>.
    /// </summary>
    static readonly Lock Gate = new();

    /// <summary>
    /// The manifest <see cref="Ensure(GameInstall, GameDatabase, string)"/> made; null before.
    /// </summary>
    static ModParityManifest? s_local;

    /// <summary>
    /// Optional server-configured server-only code mod names or ids (<c>--server-only-mods</c> / <c>serverOnlyMods</c>).
    /// </summary>
    static HashSet<string>? s_serverOnlyMods;

    /// <summary>
    /// The manifest of this process's loaded data; null until <see cref="Ensure(GameInstall, GameDatabase, string)"/> ran.
    /// </summary>
    public static ModParityManifest? Local => Volatile.Read(ref s_local);

    /// <summary>
    /// The combined hash of <see cref="Local"/> (64 lower-case hex characters, a lobby's <c>meitou_mods_hash</c>); null until
    /// <see cref="Ensure(GameInstall, GameDatabase, string)"/> ran.
    /// </summary>
    public static string? Hash => Local?.Hash;

    /// <summary>
    /// Currently configured server-only mod names or manifest ids from CLI / <c>meitou.server.json</c>.
    /// </summary>
    public static IReadOnlySet<string>? ServerOnlyMods
    {
        get
        {
            lock (Gate) return s_serverOnlyMods;
        }
    }

    /// <summary>
    /// Configures additional code mod names or manifest ids to treat as server-only when building <see cref="Local"/>, invalidating any cached
    /// manifest if the set changed.
    /// </summary>
    public static void ConfigureServerOnlyMods(IEnumerable<string>? modNamesOrIds)
    {
        lock (Gate)
        {
            var next = modNamesOrIds is null
                ? null
                : modNamesOrIds
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (next is { Count: 0 }) next = null;

            bool same = ReferenceEquals(s_serverOnlyMods, next)
                || (s_serverOnlyMods is not null && next is not null && s_serverOnlyMods.SetEquals(next));
            if (!same)
            {
                s_serverOnlyMods = next;
                s_local = null;
            }
        }
    }

    /// <summary>
    /// The manifest of <paramref name="install"/> with <paramref name="data"/> loaded (its files and code edits), made on the first call and the same
    /// after, whatever the arguments of a later one.
    /// </summary>
    public static ModParityManifest Ensure(GameInstall install, GameDatabase data, string engine)
    {
        lock (Gate)
        {
            return s_local ??= ModParityBuilder.Build(
                install, data.Files, data.CodeEdits, engine, ModParityBuilder.CurrentConfig(), s_serverOnlyMods);
        }
    }

    /// <summary>
    /// Configures <paramref name="serverOnlyMods"/> and builds (or returns) the process's <see cref="ModParityManifest"/>.
    /// </summary>
    public static ModParityManifest Ensure(GameInstall install, GameDatabase data, string engine, IEnumerable<string>? serverOnlyMods)
    {
        ConfigureServerOnlyMods(serverOnlyMods);
        return Ensure(install, data, engine);
    }

    /// <summary>
    /// Forgets <see cref="Local"/> (a test, or a load order that changed in the process).
    /// </summary>
    public static void Reset()
    {
        lock (Gate)
        {
            s_local = null;
            s_serverOnlyMods = null;
        }
    }
}
