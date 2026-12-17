namespace Meitou.Content;

/// <summary>
/// Meitou's own data folder (docs/launcher.md "Data folder"): its saves, photo presets, camera shots and every derived-data cache. By default
/// <c>%LocalAppData%/Meitou</c> (<c>~/.local/share/Meitou</c>, <c>~/Library/Application Support/Meitou</c>); <c>MEITOU_DATA_DIR</c> moves it, which
/// the launcher sets to its install folder when the player chose one. The game's settings file is in its working directory, which the launcher
/// starts it in.
/// </summary>
public static class DataFolder
{
    /// <summary>
    /// The variable naming the data folder; ignored unless it is a fully qualified path (a Linux path seen by the Windows build under Proton is not).
    /// </summary>
    public const string EnvironmentVariable = "MEITOU_DATA_DIR";

    /// <summary>
    /// The variable naming an isolated session mod directory materialized from direct server-to-client mod sync, keeping the player's local
    /// <c>mods/</c> folder untouched.
    /// </summary>
    public const string ModsDirectoryVariable = "MEITOU_MODS_DIRECTORY";

    /// <summary>
    /// The folder <see cref="Use"/> chose or the variable named, once read; null before.
    /// </summary>
    static string? s_root;

    /// <summary>
    /// Optional explicit session mod root set in-process (<see cref="UseSessionModsDirectory"/>); null falls back to
    /// <see cref="ModsDirectoryVariable"/>.
    /// </summary>
    static string? s_sessionModsRoot;

    /// <summary>
    /// Whether <see cref="s_sessionModsRoot"/> was explicitly set in-process rather than left to the environment variable.
    /// </summary>
    static bool s_sessionModsSet;

    /// <summary>
    /// The data folder when nothing moves it (the per-user folder made when missing: a fresh Linux account may have no <c>~/.local/share</c>, and
    /// the lookup is empty then).
    /// </summary>
    public static string Default { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Meitou");

    /// <summary>
    /// The data folder: the one <see cref="Use"/> chose, else <see cref="EnvironmentVariable"/>'s, else <see cref="Default"/>.
    /// </summary>
    public static string Root => s_root ??= FromEnvironment(EnvironmentVariable) ?? Default;

    /// <summary>
    /// The active isolated session mod directory (<c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;</c>), if any, searched with highest
    /// precedence by <see cref="ModList.Discover(GameInstall, IReadOnlySet{ulong}?)"/> so local <c>mods/</c> is never overwritten.
    /// </summary>
    public static string? SessionModsRoot => s_sessionModsSet ? s_sessionModsRoot : FromEnvironment(ModsDirectoryVariable);

    /// <summary>
    /// The content-addressed library root for mods downloaded directly from multiplayer servers (<c>&lt;data&gt;/server-mods/library</c>).
    /// </summary>
    public static string ServerModsLibrary => Folder("server-mods", "library");

    /// <summary>
    /// The materialized per-session mod folders root (<c>&lt;data&gt;/server-mods/sessions</c>).
    /// </summary>
    public static string ServerModsSessions => Folder("server-mods", "sessions");

    /// <summary>
    /// The multiplayer session load-order folder (<c>&lt;data&gt;/mp-session</c>) holding <c>mods.cfg</c>.
    /// </summary>
    public static string MpSessionDirectory => Folder("mp-session");

    /// <summary>
    /// <paramref name="parts"/> under <see cref="Root"/>.
    /// </summary>
    public static string Folder(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>
    /// Makes <paramref name="folder"/> the data folder of this process and of the processes it starts (the variable is set for them).
    /// </summary>
    public static void Use(string folder)
    {
        s_root = Path.GetFullPath(folder);
        Environment.SetEnvironmentVariable(EnvironmentVariable, s_root);
    }

    /// <summary>
    /// Sets or clears the isolated session mod directory for this process without altering <c>MEITOU_DATA_DIR</c> or the Kenshi install.
    /// </summary>
    public static void UseSessionModsDirectory(string? folder)
    {
        s_sessionModsRoot = string.IsNullOrWhiteSpace(folder) ? null : Path.GetFullPath(folder);
        s_sessionModsSet = true;
    }

    /// <summary>
    /// Resets any in-process override of <see cref="SessionModsRoot"/> back to reading <see cref="ModsDirectoryVariable"/>.
    /// </summary>
    public static void ClearSessionModsDirectory() => (s_sessionModsRoot, s_sessionModsSet) = (null, false);

    /// <summary>
    /// <paramref name="variable"/>'s folder, or null when it is unset or not a fully qualified path.
    /// </summary>
    static string? FromEnvironment(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable)?.Trim();
        return string.IsNullOrEmpty(value) || !Path.IsPathFullyQualified(value) ? null : Path.GetFullPath(value);
    }
}
