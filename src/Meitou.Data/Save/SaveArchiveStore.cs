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
/// Manages timestamped Brotli save archives under an <c>archivesRoot</c> folder (<c>&lt;archivesRoot&gt;/&lt;timestamp&gt;-&lt;saveName&gt;/</c>).
/// </summary>
public static class SaveArchiveStore
{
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
    public static IReadOnlyList<SaveArchiveInfo> ListArchives(string archivesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivesRoot);
        string fullRoot = Path.GetFullPath(archivesRoot);
        if (!Directory.Exists(fullRoot)) return [];

        var results = new List<SaveArchiveInfo>();
        foreach (string dir in Directory.EnumerateDirectories(fullRoot))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;

            string manifestPath = Path.Combine(dir, SaveArchive.ManifestFileName);
            string payloadPath = Path.Combine(dir, SaveArchive.PayloadFileName);
            if (!File.Exists(manifestPath) || !File.Exists(payloadPath)) continue;

            try
            {
                var manifest = SaveArchive.ReadManifest(dir);
                results.Add(InspectArchive(dir, manifest));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                // Skip unreadable or foreign directories when listing managed archives.
            }
        }

        results.Sort(static (a, b) =>
        {
            int cmp = b.Manifest.CreatedUtc.CompareTo(a.Manifest.CreatedUtc);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(b.FolderName, a.FolderName);
        });
        return results;
    }

    /// <summary>
    /// Verifies <paramref name="archiveDirectory"/> and atomically restores it to <c>&lt;saveRoot&gt;/&lt;targetSaveName&gt;</c>
    /// (defaulting to the manifest's original save name).
    /// </summary>
    public static string RestoreToSaveRoot(string archiveDirectory, string saveRoot, string? targetSaveName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(saveRoot);

        var manifest = SaveArchive.ReadManifest(archiveDirectory);
        string saveName = string.IsNullOrWhiteSpace(targetSaveName)
            ? manifest.SaveName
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

        long compressed = 0;
        foreach (string file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            compressed += new FileInfo(file).Length;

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
