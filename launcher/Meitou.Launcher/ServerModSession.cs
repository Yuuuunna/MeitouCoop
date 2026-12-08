using System.Diagnostics;
using System.Globalization;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// Owns one materialized mod selection until launch is abandoned or the child process exits.
/// </summary>
sealed class ServerModSession(string directory) : IDisposable
{
    /// <summary>
    /// Identifies an active game's selection even if the launcher closes before the game.
    /// </summary>
    const string OwnerFile = "game-owner";

    /// <summary>
    /// The child process now owns this directory and its exit handler will release it.
    /// </summary>
    bool _attached;

    /// <summary>
    /// Supplies the isolated mods and configuration to the child, never the version library itself.
    /// </summary>
    public void Configure(ProcessStartInfo start) => ServerModSync.Configure(start, directory);

    /// <summary>
    /// Transfers cleanup to this exact process before exit notifications are enabled.
    /// </summary>
    public void Attach(Process child)
    {
        child.Exited += (_, _) => Delete(directory);
        _attached = true;
        try
        {
            string owner = FormattableString.Invariant($"{child.Id} {child.StartTime.ToUniversalTime().Ticks}");
            AtomicFile.WriteAllText(Path.Combine(directory, OwnerFile), owner);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("Could not record the server mod session owner: " + error.Message);
        }
    }

    /// <summary>
    /// Reaps game-owned directories left behind after the launcher closed. Unclaimed preparations are not touched.
    /// </summary>
    public static void ReapExited(string root)
    {
        string sessions = Path.Combine(root, "sessions");
        if (!Directory.Exists(sessions) || File.GetAttributes(sessions).HasFlag(FileAttributes.ReparsePoint)) return;

        foreach (var session in new DirectoryInfo(sessions).EnumerateDirectories())
        {
            if (!Guid.TryParseExact(session.Name, "N", out _) || session.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (ReadOwner(session.FullName) is { } owner && HasExited(owner.Id, owner.Start)) Delete(session.FullName);
        }
    }

    /// <summary>
    /// A missing owner belongs to a pending preparation or a session removed by another launcher.
    /// </summary>
    static (int Id, long Start)? ReadOwner(string path)
    {
        try
        {
            string[] owner = File.ReadAllText(Path.Combine(path, OwnerFile)).Split(' ');
            if (owner is not [var pid, var ticks] || !int.TryParse(pid, CultureInfo.InvariantCulture, out int id) || id <= 0
                || !long.TryParse(ticks, CultureInfo.InvariantCulture, out long start) || start <= 0)
                throw new InvalidDataException("Invalid server mod session owner: " + path);

            return (id, start);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// PID reuse does not keep an exited game's session alive.
    /// </summary>
    static bool HasExited(int id, long start)
    {
        try
        {
            using var game = Process.GetProcessById(id);
            return game.HasExited || game.StartTime.ToUniversalTime().Ticks != start;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// Removes an unused launch selection without deleting versions in the library.
    /// </summary>
    public void Dispose()
    {
        if (!_attached) Delete(directory);
    }

    /// <summary>
    /// Reports a filesystem cleanup failure; an exited game cannot be made to retry it.
    /// </summary>
    static void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not remove server mod session " + path + ": " + error.Message);
        }
    }
}
