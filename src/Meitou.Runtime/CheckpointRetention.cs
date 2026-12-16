namespace Meitou.Runtime;

/// <summary>
/// Reduces managed checkpoint history to a size target without reading snapshot file contents.
/// </summary>
internal static class CheckpointRetention
{
    /// <summary>
    /// A sealed bundle or abandoned write, sized from file metadata.
    /// </summary>
    sealed record Snapshot(string Path, Guid Id, long Bytes, DateTime WrittenUtc, bool Published, bool Current);

    /// <summary>
    /// Runs under the store's writer lock, after the current pointer was published or verified.
    /// Cleanup I/O failures are reported separately from the already successful save or restore.
    /// </summary>
    internal static void Apply(string root, Guid current, long maxBytes)
    {
        try
        {
            Trim(root, current, maxBytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine("Checkpoint retention stopped: " + error.Message);
        }
    }

    /// <summary>
    /// Protects the current bundle and the latest published bundle per local calendar date before removing any history.
    /// </summary>
    static void Trim(string root, Guid current, long maxBytes)
    {
        string snapshots = Path.Combine(root, "checkpoints");
        CheckpointStore.RejectLink(snapshots);
        var (ordered, sizeIncomplete) = InspectHistory(root, snapshots, current);
        if (!ordered.Any(s => s.Current))
            throw new InvalidDataException("Current checkpoint is missing or could not be inspected.");

        // This is a lower bound when an unreadable bundle remains. Do not delete more history based on a guessed size.
        long total = ordered.Sum(s => s.Bytes);
        if (total <= maxBytes && !sizeIncomplete) return;

        var keep = ordered.Where(s => s.Published)
            .GroupBy(s => s.WrittenUtc.ToLocalTime().Date)
            .Select(day => day.Last().Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var snapshot in ordered)
        {
            if (total <= maxBytes) break;
            if (snapshot.Current || keep.Contains(snapshot.Path)) continue;

            if (!Remove(root, snapshot)) continue;
            total -= snapshot.Bytes;
            Console.WriteLine($"Removed old checkpoint {Path.GetFileName(snapshot.Path)} ({snapshot.Bytes:N0} bytes).");
        }

        if (sizeIncomplete)
            Console.Error.WriteLine($"Checkpoint history size is incomplete ({total:N0} known / {maxBytes:N0} target bytes): " +
                "uninspected checkpoints were retained.");
        else if (total > maxBytes)
            Console.Error.WriteLine($"Checkpoint history is still over its size target ({total:N0} / {maxBytes:N0} bytes): " +
                "current, daily and inaccessible checkpoints remain.");
    }

    /// <summary>
    /// Skip only snapshots that cannot be inspected; a failure enumerating the history root still stops retention.
    /// </summary>
    static (Snapshot[] Ordered, bool SizeIncomplete) InspectHistory(string root, string snapshots, Guid current)
    {
        List<Snapshot> inspected = [];
        bool sizeIncomplete = false;
        foreach (string path in Directory.EnumerateDirectories(snapshots))
        {
            try
            {
                if (Inspect(root, path, current) is { } snapshot) inspected.Add(snapshot);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                sizeIncomplete = true;
                Console.Error.WriteLine($"Checkpoint retention skipped {Path.GetFileName(path)} during inspection " +
                    $"(code={error.HResult:X8}): {error.Message}");
            }
        }

        return (inspected.OrderBy(s => s.WrittenUtc)
            .ThenBy(s => s.Current)
            .ThenBy(s => s.Path, StringComparer.Ordinal)
            .ToArray(), sizeIncomplete);
    }

    /// <summary>
    /// Withdraw an expired bundle from the catalogue before deletion. A locked file leaves a pending bundle for the next cleanup.
    /// </summary>
    static bool Remove(string root, Snapshot snapshot)
    {
        string name = Path.GetFileName(snapshot.Path);
        string pending = Path.Combine(Path.GetDirectoryName(snapshot.Path)!, CheckpointStore.PendingPrefix + snapshot.Id.ToString("N"));
        try
        {
            if (!name.StartsWith(CheckpointStore.PendingPrefix, StringComparison.Ordinal))
                Directory.Move(snapshot.Path, pending);
            else pending = snapshot.Path;

            if (OperatingSystem.IsWindows()) ClearReadOnly(pending);
            Directory.Delete(pending, recursive: true);
            File.Delete(CheckpointStore.TemporaryPointerPath(root, snapshot.Id));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Checkpoint retention failed id={snapshot.Id:N} code={error.HResult:X8}: {error.Message}");
            return false;
        }
    }

    /// <summary>Windows refuses to delete read-only files in copied backups. Only clear this bit on expired, link-checked files.</summary>
    static void ClearReadOnly(string root)
    {
        CheckpointStore.RejectLink(root);
        foreach (string relative in CheckpointStore.EnumerateFiles(root))
        {
            string path = Path.Combine(root, relative);
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    /// <summary>
    /// Recognizes generated names only. The manifest's timestamp is the save time; a leftover temporary pointer marks an unpublished seal.
    /// </summary>
    static Snapshot? Inspect(string root, string path, Guid current)
    {
        string name = Path.GetFileName(path);
        bool pending = name.StartsWith(CheckpointStore.PendingPrefix, StringComparison.Ordinal);
        string idText = pending ? name[CheckpointStore.PendingPrefix.Length..] : name;
        if (!Guid.TryParseExact(idText, "N", out var id) || id == Guid.Empty) return null;

        CheckpointStore.RejectLink(path);
        long bytes = 0;
        DateTime? sealedUtc = null;
        foreach (var relative in CheckpointStore.EnumerateFiles(path))
        {
            var file = new FileInfo(Path.Combine(path, relative));
            bytes += file.Length;
            if (relative == CheckpointStore.ManifestName) sealedUtc = file.LastWriteTimeUtc;
        }

        bool isCurrent = !pending && id == current;
        bool published = !pending && sealedUtc.HasValue && CheckpointStore.IsPublished(root, id, current);
        return new(path, id, bytes, sealedUtc ?? Directory.GetCreationTimeUtc(path), published, isCurrent);
    }
}
