using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meitou.Data.Save;

/// <summary>
/// Windows reports access denied on the parent when an open file prevents the save directory swap.
/// Query only the failed slot. A process with an open handle is a candidate, not proof of a sharing violation.
/// </summary>
internal static partial class WindowsSaveHandles
{
    /// <summary>
    /// Only wait for handles actually observed at the failed swap. Keep the completed save on the writer thread for at most
    /// two seconds of waiting. A persistent conflict or an inconclusive query leaves the original rename error in charge.
    /// </summary>
    internal static bool WaitForRelease(string folder, string old, int error)
    {
        Console.Error.WriteLine($"save      rename failed 0x{error:X8}: {folder} -> {old}");
        try
        {
            var open = OpenPaths(folder);
            if (open.Count == 0)
            {
                // Ask only for the access used by rename. OPEN_EXISTING with no delete-on-close flag changes nothing.
                using var slot = CreateFileW(folder, 0x10000, 7, 0, 3, 0x02000000, 0);
                int code = slot.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
                Console.Error.WriteLine($"save      no open handles observed, slot DELETE access query Win32={code}");
                return false;
            }

            long start = Stopwatch.GetTimestamp();
            while (open.Exists(path => InUse(path, null)))
            {
                if (Stopwatch.GetElapsedTime(start).TotalSeconds >= 2) return false;
                Thread.Sleep(100);
            }
            Console.Error.WriteLine("save      observed handles released, resuming directory swap");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine($"save      handle query incomplete: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Log one path per process and keep only open paths for subsequent queries. Close directory enumeration handles before inspecting them.
    /// </summary>
    static List<string> OpenPaths(string folder)
    {
        var seen = new HashSet<int>();
        var paths = new List<string>();
        if (InUse(folder, seen)) paths.Add(folder);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        foreach (string path in Directory.GetFileSystemEntries(folder, "*", options))
            if (InUse(path, seen)) paths.Add(path);

        return paths;
    }

    /// <summary>
    /// FILE_READ_ATTRIBUTES, sharing read/write/delete, OPEN_EXISTING and FILE_FLAG_BACKUP_SEMANTICS for directory handles.
    /// FileProcessIdsUsingFileInformation returns a ULONG count followed by pointer-aligned process IDs.
    /// </summary>
    static bool InUse(string path, HashSet<int>? seen)
    {
        using var file = CreateFileW(path, 0x80, 7, 0, 3, 0x02000000, 0);
        if (file.IsInvalid) throw new IOException($"Cannot query '{path}' (Win32 {Marshal.GetLastPInvokeError()}).");

        Span<nuint> ids = stackalloc nuint[65];
        int status = NtQueryInformationFile(file, stackalloc nuint[2], ids, ids.Length * IntPtr.Size, 47);
        if (status != 0) throw new IOException($"FileProcessIdsUsingFileInformation returned 0x{status:X8} for '{path}'.");

        int count = (int)ids[0];
        if (seen is null) return count > 0;
        for (int i = 1; i <= count; i++)
        {
            int pid = (int)ids[i];
            if (seen.Add(pid)) Console.Error.WriteLine($"save      open handle: pid={pid} process={Name(pid)} path={path}");
        }
        return count > 0;
    }

    /// <summary>
    /// Keep the PID and path even when the process exits between the two queries.
    /// </summary>
    static string Name(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"unavailable ({e.Message})";
        }
    }

    /// <summary>
    /// Opens a file or directory for an attribute query.
    /// </summary>
    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint mode, uint flags, nint template);

    /// <summary>
    /// Queries the file object. IO_STATUS_BLOCK holds two pointer-sized fields.
    /// </summary>
    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationFile(SafeFileHandle file, Span<nuint> ioStatus, Span<nuint> data, int length, int informationClass);
}
