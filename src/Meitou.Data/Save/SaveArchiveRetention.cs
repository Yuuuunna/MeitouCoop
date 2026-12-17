namespace Meitou.Data.Save;

/// <summary>
/// Summary of a retention pruning pass over a save archive directory.
/// </summary>
public sealed record SaveArchivePruneResult(
    int KeptCount,
    int DeletedCount,
    long KeptBytes,
    long FreedBytes,
    IReadOnlyList<string> DeletedDirectories);

/// <summary>
/// Prunes managed Brotli save archives in <c>archivesRoot</c> down to a size target in GiB while always preserving
/// the newest archive overall and the newest archive of each local calendar date.
/// </summary>
public static class SaveArchiveRetention
{
    /// <summary>
    /// Default retention budget in GiB (2.0 GiB). Setting <c>0</c> disables automatic pruning.
    /// </summary>
    public const double DefaultMaxSizeGiB = 2.0;

    const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;

    /// <summary>
    /// Prunes managed archives in <paramref name="archivesRoot"/> to <paramref name="maxSizeGiB"/> (0 or negative disables pruning).
    /// </summary>
    public static SaveArchivePruneResult Prune(string archivesRoot, double maxSizeGiB = DefaultMaxSizeGiB, TimeZoneInfo? localTimeZone = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivesRoot);
        if (double.IsNaN(maxSizeGiB) || double.IsInfinity(maxSizeGiB))
            throw new ArgumentOutOfRangeException(nameof(maxSizeGiB), "Archive retention size must be a finite number.");

        var archives = SaveArchiveStore.ListArchives(archivesRoot);
        long totalBytes = 0;
        foreach (var item in archives) totalBytes += item.CompressedBytes;

        if (maxSizeGiB <= 0 || archives.Count <= 1)
            return new SaveArchivePruneResult(archives.Count, 0, totalBytes, 0, []);

        long maxBytes = (long)Math.Round(maxSizeGiB * BytesPerGiB);
        if (totalBytes <= maxBytes)
            return new SaveArchivePruneResult(archives.Count, 0, totalBytes, 0, []);

        TimeZoneInfo zone = localTimeZone ?? TimeZoneInfo.Local;
        var protectedPaths = SelectProtectedPaths(archives, zone);

        // Delete unprotected archives oldest-first until remaining bytes <= maxBytes.
        var deleted = new List<string>();
        long freedBytes = 0;
        long remainingBytes = totalBytes;

        for (int i = archives.Count - 1; i >= 0 && remainingBytes > maxBytes; i--)
        {
            var candidate = archives[i];
            if (protectedPaths.Contains(candidate.DirectoryPath))
                continue;

            Directory.Delete(candidate.DirectoryPath, recursive: true);
            deleted.Add(candidate.DirectoryPath);
            freedBytes += candidate.CompressedBytes;
            remainingBytes -= candidate.CompressedBytes;
        }

        return new SaveArchivePruneResult(
            archives.Count - deleted.Count,
            deleted.Count,
            remainingBytes,
            freedBytes,
            deleted);
    }

    /// <summary>
    /// Marks the newest archive overall and the newest archive on each local calendar date as protected.
    /// Expects <paramref name="newestFirst"/> sorted descending by <see cref="SaveArchiveManifest.CreatedUtc"/>.
    /// </summary>
    static HashSet<string> SelectProtectedPaths(IReadOnlyList<SaveArchiveInfo> newestFirst, TimeZoneInfo zone)
    {
        var protectedPaths = new HashSet<string>(StringComparer.Ordinal);
        var seenDates = new HashSet<DateOnly>();

        for (int i = 0; i < newestFirst.Count; i++)
        {
            var archive = newestFirst[i];
            if (i == 0) protectedPaths.Add(archive.DirectoryPath);

            DateTimeOffset local = TimeZoneInfo.ConvertTime(archive.Manifest.CreatedUtc, zone);
            var day = DateOnly.FromDateTime(local.DateTime);
            if (seenDates.Add(day))
                protectedPaths.Add(archive.DirectoryPath);
        }

        return protectedPaths;
    }
}
