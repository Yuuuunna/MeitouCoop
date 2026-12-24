using System.Globalization;
using System.Text;

namespace Meitou.Data.Save;

/// <summary>
/// Metadata and on-disk footprint of one compressed archive inside an archive store directory.
/// </summary>
public sealed record SaveArchiveInfo(
    string DirectoryPath,
    string FolderName,
    SaveArchiveManifest Manifest,
    long CompressedBytes,
    long UncompressedBytes);

/// <summary>
/// The archive dropdown and retention policy share these fields. Full file entries belong to pack, verify and restore.
/// </summary>
public sealed record SaveArchiveListing(string DirectoryPath, string SaveName, DateTimeOffset CreatedUtc,
    SaveArchiveSummary? Summary, long CompressedBytes)
{
    public string FolderName => Path.GetFileName(DirectoryPath);
    internal (long Length, DateTime Modified) Stamp { get; init; }
}

/// <summary>
/// Manages timestamped Brotli save archives under an <c>archivesRoot</c> folder (<c>&lt;archivesRoot&gt;/&lt;timestamp&gt;-&lt;saveName&gt;/</c>).
/// </summary>
public sealed class SaveArchiveStore(string archivesRoot)
{
    List<SaveArchiveListing> _archives = [];
    public string Root { get; } = Path.GetFullPath(archivesRoot);
    public IReadOnlyList<SaveArchiveListing> Archives => _archives;
    public long TotalBytes { get; private set; }

    static int NewestFirst(SaveArchiveListing a, SaveArchiveListing b)
    {
        int cmp = b.CreatedUtc.CompareTo(a.CreatedUtc);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.FolderName, a.FolderName);
    }

    /// <summary>
    /// Add the just-written archive from its in-memory header. No read of the old archives is needed.
    /// </summary>
    public SaveArchiveListing Add(string saveDirectory, string saveName)
    {
        var info = CreateArchive(saveDirectory, Root, saveName);
        var manifest = info.Manifest;
        var file = new FileInfo(Path.Combine(info.DirectoryPath, SaveArchive.ManifestFileName));
        var item = new SaveArchiveListing(info.DirectoryPath, manifest.SaveName, manifest.CreatedUtc, manifest.Summary,
            info.CompressedBytes) { Stamp = (file.Length, file.LastWriteTimeUtc) };
        int index = _archives.BinarySearch(item, NewestFirstComparer);
        _archives.Insert(~index, item);
        TotalBytes += item.CompressedBytes;
        return item;
    }

    static readonly IComparer<SaveArchiveListing> NewestFirstComparer = Comparer<SaveArchiveListing>.Create(NewestFirst);

    /// <summary>
    /// Update the index on each successful deletion, including when a later deletion fails.
    /// </summary>
    internal void DeleteAt(int index)
    {
        var item = _archives[index];
        Directory.Delete(item.DirectoryPath, recursive: true);
        TotalBytes -= item.CompressedBytes;
        _archives.RemoveAt(index);
    }

    /// <summary>
    /// Compresses <paramref name="saveDirectory"/> into a new timestamped archive folder under <paramref name="archivesRoot"/>.
    /// </summary>
    public static SaveArchiveInfo CreateArchive(
        string saveDirectory,
        string archivesRoot,
        string? saveName = null,
        DateTimeOffset? timestampUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(saveDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivesRoot);

        string fullSave = Path.GetFullPath(saveDirectory);
        string fullRoot = Path.GetFullPath(archivesRoot);
        Directory.CreateDirectory(fullRoot);

        string logicalName = string.IsNullOrWhiteSpace(saveName)
            ? new DirectoryInfo(fullSave).Name
            : saveName.Trim();
        DateTimeOffset nowUtc = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        string folderPath = AllocateUniqueArchiveFolder(fullRoot, logicalName, nowUtc);
        var manifest = SaveArchive.PackSaveDirectory(fullSave, folderPath, logicalName, nowUtc);
        return InspectArchive(folderPath, manifest);
    }

    /// <summary>
    /// Lists valid save archives inside <paramref name="archivesRoot"/>, ordered newest-first.
    /// </summary>
    public static IReadOnlyList<SaveArchiveListing> ListArchives(string archivesRoot)
    {
        var store = new SaveArchiveStore(archivesRoot);
        store.Refresh();
        return store.Archives;
    }

    /// <summary>
    /// Reconcile external additions and removals when opening the page or before pruning. Reuse unchanged headers.
    /// </summary>
    public void Refresh()
    {
        var known = _archives.ToDictionary(a => a.DirectoryPath, StringComparer.Ordinal);
        var next = new List<SaveArchiveListing>(known.Count);
        long total = 0;
        var root = new DirectoryInfo(Root);
        foreach (var dir in root.Exists ? root.EnumerateDirectories() : [])
        {
            if (dir.Name.StartsWith('.')) continue;
            var file = new FileInfo(Path.Combine(dir.FullName, SaveArchive.ManifestFileName));
            if (!file.Exists || !File.Exists(Path.Combine(dir.FullName, SaveArchive.PayloadFileName))) continue;

            try
            {
                var item = InspectListing(dir.FullName, file, known.GetValueOrDefault(dir.FullName));
                next.Add(item);
                total += item.CompressedBytes;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("Excluded archive {0}: {1}", dir.FullName, ex.Message);
            }
        }
        next.Sort(NewestFirstComparer);
        _archives = next;
        TotalBytes = total;
    }

    static SaveArchiveListing InspectListing(string path, FileInfo file, SaveArchiveListing? cached)
    {
        var stamp = (file.Length, file.LastWriteTimeUtc);
        long bytes = DiskBytes(path);
        if (cached is not null && cached.Stamp == stamp)
            return cached.CompressedBytes == bytes ? cached : cached with { CompressedBytes = bytes };

        var (name, created, summary) = SaveArchive.ReadHeader(file.FullName);
        return new SaveArchiveListing(path, name, created, summary, bytes) { Stamp = stamp };
    }

    static long DiskBytes(string path) =>
        new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    /// <summary>
    /// Verifies <paramref name="archiveDirectory"/> and atomically restores it to <c>&lt;saveRoot&gt;/&lt;targetSaveName&gt;</c>
    /// (defaulting to the manifest's original save name).
    /// </summary>
    public static string RestoreToSaveRoot(string archiveDirectory, string saveRoot, string? targetSaveName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveRoot);

        string saveName = string.IsNullOrWhiteSpace(targetSaveName)
            ? SaveArchive.ReadManifest(archiveDirectory).SaveName
            : targetSaveName.Trim();
        ValidateSaveFolderName(saveName);

        string fullSaveRoot = Path.GetFullPath(saveRoot);
        Directory.CreateDirectory(fullSaveRoot);
        string targetDir = Path.Combine(fullSaveRoot, saveName);
        SaveArchive.ExtractToSaveDirectory(archiveDirectory, targetDir);
        return targetDir;
    }

    /// <summary>
    /// Verifies <paramref name="archiveDirectory"/> and atomically extracts it directly to <paramref name="targetSaveDirectory"/>.
    /// </summary>
    public static SaveArchiveManifest ExtractToDirectory(string archiveDirectory, string targetSaveDirectory) =>
        SaveArchive.ExtractToSaveDirectory(archiveDirectory, targetSaveDirectory);

    /// <summary>
    /// Computes the on-disk footprint and uncompressed total of a single archive directory.
    /// </summary>
    public static SaveArchiveInfo InspectArchive(string archiveDirectory, SaveArchiveManifest? preloaded = null)
    {
        string full = Path.GetFullPath(archiveDirectory);
        var manifest = preloaded ?? SaveArchive.ReadManifest(full);

        long compressed = DiskBytes(full);

        long uncompressed = 0;
        foreach (var entry in manifest.Files)
            uncompressed += entry.Bytes;

        return new SaveArchiveInfo(full, new DirectoryInfo(full).Name, manifest, compressed, uncompressed);
    }

    static string AllocateUniqueArchiveFolder(string archivesRoot, string saveName, DateTimeOffset utc)
    {
        string stamp = utc.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        string slug = SanitizeFolderToken(saveName);
        string baseName = $"{stamp}-{slug}";
        string candidate = Path.Combine(archivesRoot, baseName);
        int suffix = 2;
        while (Directory.Exists(candidate))
        {
            candidate = Path.Combine(archivesRoot, $"{baseName}-{suffix.ToString(CultureInfo.InvariantCulture)}");
            suffix++;
        }

        return candidate;
    }

    static string SanitizeFolderToken(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (char ch in name.Trim())
        {
            if (ch is '/' or '\\' || Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch))
                builder.Append('_');
            else
                builder.Append(ch);
        }

        string cleaned = builder.ToString().Trim('.', ' ');
        return cleaned.Length == 0 ? "save" : cleaned;
    }

    static void ValidateSaveFolderName(string saveName)
    {
        if (string.IsNullOrWhiteSpace(saveName)
            || saveName is "." or ".."
            || saveName.Contains('/')
            || saveName.Contains('\\')
            || saveName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"Invalid target save folder name '{saveName}'.", nameof(saveName));
        }
    }
}
