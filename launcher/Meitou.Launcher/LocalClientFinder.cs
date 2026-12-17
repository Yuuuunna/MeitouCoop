namespace Meitou.Launcher;

/// <summary>
/// Locates and validates a local <c>MeitouClient</c> build (from a source checkout or user-specified path) so local developers and modders can run
/// their custom client without GitHub release overwrites.
/// </summary>
static class LocalClientFinder
{
    const string SolutionFileName = "MeitouClient.slnx";

    /// <summary>
    /// Whether the launcher binary itself is running inside a repository source checkout.
    /// </summary>
    public static bool IsRunningFromCheckout() => FindCheckoutRootFrom(AppContext.BaseDirectory) is not null;

    /// <summary>
    /// Searches upward from the launcher's base directory and current working directory for the repository root containing <c>MeitouClient.slnx</c>.
    /// </summary>
    public static string? FindCheckoutRoot() =>
        FindCheckoutRootFrom(AppContext.BaseDirectory) ?? FindCheckoutRootFrom(Environment.CurrentDirectory);

    /// <summary>
    /// Resolves a configured path (either an executable file or a build directory) into an existing <c>MeitouClient</c> executable path; null if missing.
    /// </summary>
    public static string? ResolveExecutable(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return null;

        string trimmed = configuredPath.Trim().Trim('"');
        if (File.Exists(trimmed)) return Path.GetFullPath(trimmed);
        if (Directory.Exists(trimmed))
        {
            if (Releases.FindGame(trimmed) is { } direct) return Path.GetFullPath(direct);
            if (FindInCheckoutBuildTree(trimmed) is { } inTree) return inTree;
        }

        return null;
    }

    /// <summary>
    /// Searches the local checkout (starting from <paramref name="hintPath"/>, <see cref="AppContext.BaseDirectory"/>, and <see cref="Environment.CurrentDirectory"/>)
    /// for the most recently built <c>src/Meitou.Game/bin/**/MeitouClient</c> executable.
    /// </summary>
    public static string? FindCheckoutBuild(string? hintPath = null)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(hintPath))
        {
            string fullHint = Path.GetFullPath(hintPath.Trim().Trim('"'));
            if (FindCheckoutRootFrom(fullHint) is { } r1) roots.Add(r1);
            if (Directory.Exists(fullHint)) roots.Add(fullHint);
        }

        if (FindCheckoutRootFrom(Environment.CurrentDirectory) is { } r2 && !roots.Contains(r2, StringComparer.Ordinal))
            roots.Add(r2);
        if (FindCheckoutRootFrom(AppContext.BaseDirectory) is { } r3 && !roots.Contains(r3, StringComparer.Ordinal))
            roots.Add(r3);

        foreach (string root in roots)
        {
            if (FindInCheckoutBuildTree(root) is { } exe)
                return exe;
        }

        return null;
    }

    static string? FindCheckoutRootFrom(string startPath)
    {
        try
        {
            string dirPath = File.Exists(startPath) ? Path.GetDirectoryName(startPath)! : startPath;
            for (var dir = new DirectoryInfo(dirPath); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, SolutionFileName))
                    || Directory.Exists(Path.Combine(dir.FullName, "src", "Meitou.Game")))
                {
                    return dir.FullName;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return null;
    }

    static string? FindInCheckoutBuildTree(string rootDirectory)
    {
        string gameBin = Path.Combine(rootDirectory, "src", "Meitou.Game", "bin");
        if (!Directory.Exists(gameBin))
            return Releases.FindGame(rootDirectory);

        var candidates = new List<(string Path, DateTime LastWriteUtc)>();
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(gameBin, "*", SearchOption.AllDirectories))
            {
                if (dir.Contains(Path.DirectorySeparatorChar + "ref", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Releases.FindGame(dir) is { } exe)
                    candidates.Add((Path.GetFullPath(exe), File.GetLastWriteTimeUtc(exe)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return candidates
            .OrderByDescending(c => c.LastWriteUtc)
            .Select(c => c.Path)
            .FirstOrDefault();
    }
}
