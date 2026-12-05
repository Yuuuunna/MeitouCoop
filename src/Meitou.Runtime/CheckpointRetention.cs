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
        var ordered = Directory.EnumerateDirectories(snapshots)
            .Select(path => Inspect(root, path, current))
            .OfType<Snapshot>()
            .OrderBy(s => s.WrittenUtc)
            .ThenBy(s => s.Current)
            .ThenBy(s => s.Path, StringComparer.Ordinal)
            .ToArray();
        if (!ordered.Any(s => s.Current)) throw new InvalidDataException("Current checkpoint is missing from history.");

        long total = ordered.Sum(s => s.Bytes);
        if (total <= maxBytes) return;

        var keep = ordered.Where(s => s.Published)
            .GroupBy(s => s.WrittenUtc.ToLocalTime().Date)
            .Select(day => day.Last().Path)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var snapshot in ordered)
        {
            if (total <= maxBytes) break;
            if (snapshot.Current || keep.Contains(snapshot.Path)) continue;

            Directory.Delete(snapshot.Path, recursive: true);
            File.Delete(CheckpointStore.TemporaryPointerPath(root, snapshot.Id));
            total -= snapshot.Bytes;
            Console.WriteLine($"Removed old checkpoint {Path.GetFileName(snapshot.Path)} ({snapshot.Bytes:N0} bytes).");
        }

        if (total > maxBytes)
            Console.Error.WriteLine($"Checkpoint history is still over its size target ({total:N0} / {maxBytes:N0} bytes): " +
                "the current and daily checkpoints are protected.");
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
        bool published = !pending && sealedUtc.HasValue && (isCurrent || !File.Exists(CheckpointStore.TemporaryPointerPath(root, id)));
        return new(path, id, bytes, sealedUtc ?? Directory.GetCreationTimeUtc(path), published, isCurrent);
    }
}
