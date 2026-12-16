using Meitou.Simulation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meitou.Data.Save;

namespace Meitou.Runtime;
public enum CheckpointStage
{
    DataWritten,
    Sealed
}

public sealed record StoredCheckpoint(Guid Id, SaveGame World, byte[] Metadata) : IDisposable
{
    /// <summary>
    /// A private extraction for direct callers. Restored worlds own independent folders.
    /// </summary>
    Lazy<string>? _folder;

    /// <summary>
    /// Immutable compressed source for on-demand access to original world files.
    /// </summary>
    internal CheckpointArchive? Archive { get; init; }

    /// <summary>
    /// Local directory for tools. Dispose the checkpoint after using an extracted copy.
    /// </summary>
    public string? SaveFolder
    {
        get => field ?? (Archive is null ? null : LazyInitializer.EnsureInitialized(ref _folder, () => new Lazy<string>(Archive.Extract)).Value);
        init
        {
            field = value;
            Archive = null;
            _folder = null;
        }
    }

    /// <summary>
    /// The mod callback directory lives until the restored world is released.
    /// </summary>
    internal WorldStart Start => Archive is null
        ? new(WorldStartKind.Load, SaveFolder)
        : new(WorldStartKind.Load) { ExtractedFolder = new(Archive.Extract) };

    /// <summary>
    /// Releases only a temporary copy created by this reader.
    /// </summary>
    public void Dispose() => DeleteExtracted(Interlocked.Exchange(ref _folder, null));

    /// <summary>
    /// External and legacy save directories never have an extraction owner.
    /// </summary>
    internal static void DeleteExtracted(Lazy<string>? folder)
    {
        if (folder is { IsValueCreated: true }) Directory.Delete(folder.Value, recursive: true);
    }
}
/// <summary>
/// Immutable checkpoint directories and one atomically replaced current pointer. Commits and optional retention share the
/// filesystem writer lock. Ordinary readers do not take that lock; coordinate external readers separately when retention is enabled.
/// </summary>
public sealed class CheckpointStore
{
    const int PointerFormat = 1, LooseFormat = 1, PackedFormat = 2;
    const int ManifestLimit = 16 * 1024 * 1024, MetadataLimit = 128 * 1024 * 1024;
    const string PointerName = "current.json";
    internal const string MetadataName = "multiplayer.json";
    internal const string ManifestName = "manifest.json", PendingPrefix = ".pending-";
    readonly string _root;
    readonly long _maxBytes;

    /// <summary>
    /// Opens a store without automatic retention.
    /// </summary>
    public CheckpointStore(string root) : this(root, 0) { }

    /// <summary>
    /// Sets a checkpoint size target in bytes; zero disables pruning.
    /// </summary>
    public CheckpointStore(string root, long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        _root = Path.GetFullPath(root);
        _maxBytes = maxBytes;
    }
    sealed record Pointer(int Version, Guid Id, string ManifestHash);
    sealed record Manifest(int Version, Guid Id, CheckpointEntry[] Files, string? ArchiveSha256 = null, string? LayoutSha256 = null);

    /// <summary>
    /// Historical restores have no pointer hash. Bind names and lengths in stream order before allocating any entry.
    /// SafeName excludes line breaks. Each UTF-8 line is a decimal byte count, a space and the relative path.
    /// </summary>
    static string LayoutHash(CheckpointEntry[] files)
    {
        var lines = files.Select(file => FormattableString.Invariant($"{file.Bytes} {file.Name}"));
        return Hash(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
    }

    /// <summary>
    /// SaveCapture and metadata capture must come from the same serialized world boundary. The caller owns both detached inputs
    /// until this returns. Observer callbacks run before publication only; throwing leaves the current checkpoint unchanged.
    /// </summary>
    public Guid Commit(SaveGame world, ReadOnlyMemory<byte> metadata, Action<CheckpointStage>? observer = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ValidateMetadata(metadata);
        Directory.CreateDirectory(_root);
        using var writer = OpenWriter();
        var snapshots = SnapshotsPath;
        Directory.CreateDirectory(snapshots);
        Guid id = Guid.NewGuid();
        string stage = Path.Combine(snapshots, PendingPrefix + id.ToString("N"));
        string sealedPath = Path.Combine(snapshots, id.ToString("N"));
        Directory.CreateDirectory(stage);
        var archive = CheckpointArchive.Write(Path.Combine(stage, CheckpointArchive.Name), world, metadata);
        var manifest = new Manifest(PackedFormat, id, archive.Files, archive.Hash, LayoutHash(archive.Files));
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (manifestBytes.Length > ManifestLimit) throw new InvalidDataException("Checkpoint manifest is too large.");
        WriteNew(Path.Combine(stage, ManifestName), manifestBytes);
        observer?.Invoke(CheckpointStage.DataWritten);

        // Reopen the exact persisted bytes through the restore path before publishing anything.
        ReadBundle(stage, id, Hash(manifestBytes), out var current).Dispose();
        byte[] pointer = JsonSerializer.SerializeToUtf8Bytes(current);
        string next = TemporaryPointerPath(_root, id);
        // Write the temporary pointer before sealing. Until publication consumes it, this bundle is not daily history.
        WriteNew(next, pointer);
        Directory.Move(stage, sealedPath);
        observer?.Invoke(CheckpointStage.Sealed);

        // Same-directory rename: at every observable boundary current names either the old or the complete new bundle.
        File.Move(next, Path.Combine(_root, PointerName), overwrite: true);
        if (_maxBytes > 0) CheckpointRetention.Apply(_root, id, _maxBytes);
        return id;
    }

    /// <summary>
    /// Trims existing history after a successful startup restore. A changed pointer leaves cleanup to the next writer.
    /// </summary>
    public void PruneAfterRestore(StoredCheckpoint restored)
    {
        if (_maxBytes == 0) return;

        try
        {
            using var writer = OpenWriter();
            if (ReadCurrentPointer()?.Id == restored.Id) CheckpointRetention.Apply(_root, restored.Id, _maxBytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine("Checkpoint retention could not start: " + error.Message);
        }
    }

    /// <summary>
    /// Opens the same exclusive writer lock for publication and startup pruning.
    /// </summary>
    FileStream OpenWriter() => new(Path.Combine(_root, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>
    /// Returns the temporary pointer path that exists until publication atomically consumes it.
    /// </summary>
    internal static string TemporaryPointerPath(string root, Guid id) => Path.Combine(root, "current-" + id.ToString("N") + ".tmp");

    /// <summary>
    /// The directory containing all sealed snapshots for this world.
    /// </summary>
    string SnapshotsPath => Path.Combine(_root, "checkpoints");

    /// <summary>
    /// A previous writer published this sealed checkpoint if no temporary pointer remains.
    /// The active pointer also establishes publication for the current snapshot.
    /// </summary>
    internal static bool IsPublished(string root, Guid id, Guid? current) =>
        id == current || !File.Exists(TemporaryPointerPath(root, id));

    /// <summary>
    /// Reads and validates the current pointer without opening any snapshot files.
    /// </summary>
    Pointer? ReadCurrentPointer()
    {
        byte[] pointerBytes;
        try
        {
            pointerBytes = ReadBounded(Path.Combine(_root, PointerName), 4096, sharing: FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        var pointer = Decode<Pointer>(pointerBytes);
        if (pointer.Version != PointerFormat || pointer.Id == Guid.Empty || !ValidHash(pointer.ManifestHash))
            throw new InvalidDataException("Invalid checkpoint pointer.");
        return pointer;
    }

    /// <summary>
    /// No pointer means no committed checkpoint. Corruption is an error; never silently roll back a successful creation.
    /// </summary>
    public StoredCheckpoint? LoadCurrent()
    {
        var pointer = ReadCurrentPointer();
        return pointer is null ? null : Load(pointer.Id, pointer.ManifestHash, out _);
    }

    /// <summary>
    /// Lists published checkpoints by manifest write time, without opening world files.
    /// </summary>
    public ServerCheckpointInfo[] ListHistory()
    {
        try
        {
            RejectLink(SnapshotsPath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }

        using var writer = OpenWriter();
        Guid? current = ReadCurrentPointer()?.Id;
        return Directory.EnumerateDirectories(SnapshotsPath)
            .Select(path => Describe(path, current))
            .OfType<ServerCheckpointInfo>()
            .OrderByDescending(checkpoint => checkpoint.SavedAt)
            .ThenBy(checkpoint => checkpoint.Id)
            .ToArray();
    }

    /// <summary>
    /// Identifies sealed, published snapshots using the same publication marker as retention.
    /// </summary>
    ServerCheckpointInfo? Describe(string path, Guid? current)
    {
        if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id) || id == Guid.Empty || !IsPublished(_root, id, current)) return null;

        RejectLink(path);
        var manifest = new FileInfo(Path.Combine(path, ManifestName));
        if (!manifest.Exists) return null;

        RejectLink(manifest.FullName);
        return new(id, manifest.LastWriteTimeUtc, id == current);
    }

    /// <summary>
    /// Restores an explicitly chosen published bundle and atomically makes it current after the world accepts it.
    /// </summary>
    public T RestorePublished<T>(Guid id, Func<StoredCheckpoint, T> restore)
    {
        ArgumentNullException.ThrowIfNull(restore);
        if (id == Guid.Empty) throw new ArgumentException("Choose a checkpoint ID.", nameof(id));

        using var writer = OpenWriter();
        var current = ReadCurrentPointer();
        if (!IsPublished(_root, id, current?.Id)) throw new InvalidDataException("The selected checkpoint was never published.");

        var checkpoint = Load(id, id == current?.Id ? current.ManifestHash : null, out var pointer);
        T restored = restore(checkpoint);
        if (id != current?.Id) PublishRestoredPointer(pointer);
        return restored;
    }

    /// <summary>
    /// Publishes an existing snapshot without using its commit marker as temporary storage.
    /// </summary>
    void PublishRestoredPointer(Pointer pointer)
    {
        string next = Path.Combine(_root, "restore.tmp");
        File.Delete(next);
        WriteNew(next, JsonSerializer.SerializeToUtf8Bytes(pointer));
        File.Move(next, Path.Combine(_root, PointerName), overwrite: true);
    }

    /// <summary>
    /// Verifies the full bundle before decoding the world and multiplayer metadata.
    /// </summary>
    StoredCheckpoint Load(Guid id, string? expectedManifestHash, out Pointer pointer)
    {
        RejectLink(SnapshotsPath);
        string snapshot = Path.Combine(SnapshotsPath, id.ToString("N"));
        RejectLink(snapshot);
        return ReadBundle(snapshot, id, expectedManifestHash, out pointer);
    }

    /// <summary>
    /// Shares integrity checks between the writer, ordinary startup and explicitly selected history.
    /// </summary>
    static StoredCheckpoint ReadBundle(string snapshot, Guid id, string? expectedManifestHash, out Pointer pointer)
    {
        string manifestPath = Path.Combine(snapshot, ManifestName);
        RejectLink(manifestPath);
        byte[] manifestBytes = ReadBounded(manifestPath, ManifestLimit);
        pointer = new(PointerFormat, id, Hash(manifestBytes));
        if (expectedManifestHash is not null && pointer.ManifestHash != expectedManifestHash)
            throw new InvalidDataException("Checkpoint manifest checksum differs.");

        var manifest = Decode<Manifest>(manifestBytes);
        if (manifest.Id != id || manifest.Files is null) throw new InvalidDataException("Invalid checkpoint identity.");
        var expected = ValidateEntries(manifest.Files);
        var checkpoint = manifest.Version switch
        {
            PackedFormat => ReadArchive(snapshot, manifest),
            LooseFormat => ReadLoose(snapshot, manifest, expected),
            _ => throw new InvalidDataException("Unsupported checkpoint format.")
        };

        ValidateMetadata(checkpoint.Metadata);
        ValidateWorld(checkpoint.World);
        return checkpoint;
    }

    /// <summary>
    /// Logical paths obey the same rules in either physical layout.
    /// </summary>
    static HashSet<string> ValidateEntries(CheckpointEntry[] files)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in files)
        {
            if (entry is null || SafeName(entry.Name) != entry.Name || !expected.Add(entry.Name))
                throw new InvalidDataException("Invalid checkpoint path or duplicate entry.");
            if (entry.Bytes < 0 || entry.Bytes > Array.MaxLength || !ValidHash(entry.Sha256))
                throw new InvalidDataException("Invalid checkpoint size or checksum.");
            if (entry.Name == MetadataName ? entry.Bytes > MetadataLimit : !entry.Name.StartsWith("world/", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid checkpoint manifest entry.");
        }

        if (!expected.TryGetValue(MetadataName, out var metadata) || metadata != MetadataName)
            throw new InvalidDataException("Checkpoint is missing multiplayer metadata.");
        if (!expected.TryGetValue("world/quick.save", out var quick) || quick != "world/quick.save")
            throw new InvalidDataException("Checkpoint is missing required files.");
        return expected;
    }

    /// <summary>
    /// Exact file set and compressed SHA-256 guard the stream before any decompression.
    /// </summary>
    static StoredCheckpoint ReadArchive(string snapshot, Manifest manifest)
    {
        RequireFiles(snapshot, [ManifestName, CheckpointArchive.Name]);
        if (LayoutHash(manifest.Files) != manifest.LayoutSha256) throw new InvalidDataException("Checkpoint file layout differs.");
        byte[] packed = ReadBounded(Path.Combine(snapshot, CheckpointArchive.Name), Array.MaxLength);
        if (Hash(packed) != manifest.ArchiveSha256) throw new InvalidDataException("Checkpoint archive checksum differs.");
        return new CheckpointArchive(packed, manifest.Files).Read(manifest.Id);
    }

    /// <summary>
    /// Version one snapshots stay untouched and can still be made current.
    /// </summary>
    static StoredCheckpoint ReadLoose(string snapshot, Manifest manifest, HashSet<string> expected)
    {
        expected.Add(ManifestName);
        RequireFiles(snapshot, expected);
        foreach (var entry in manifest.Files)
        {
            using var stream = File.OpenRead(Path.Combine(snapshot, entry.Name));
            if (stream.Length != entry.Bytes || Convert.ToHexString(SHA256.HashData(stream)) != entry.Sha256)
                throw new InvalidDataException($"Checkpoint checksum differs: {entry.Name}.");
        }

        byte[] metadata = ReadBounded(Path.Combine(snapshot, MetadataName), MetadataLimit);
        string folder = Path.Combine(snapshot, "world");
        return new StoredCheckpoint(manifest.Id, SaveGame.Load(folder), metadata) { SaveFolder = folder };
    }

    /// <summary>
    /// No extra files, missing files, alternate spellings or links.
    /// </summary>
    static void RequireFiles(string snapshot, IReadOnlyCollection<string> expected)
    {
        var actual = EnumerateFiles(snapshot).ToArray();
        if (actual.Length != expected.Count || !actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new InvalidDataException("Checkpoint files are missing or unexpected.");
    }

    /// <summary>
    /// The same SHA-256 encoding for files, the compressed stream and the manifest pointer.
    /// </summary>
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    static void ValidateWorld(SaveGame world)
    {
        if (world.Problems.Count != 0)
            throw new InvalidDataException("Checkpoint world is incomplete: " + string.Join("; ", world.Problems));
    }

    static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    static T Decode<T>(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Empty checkpoint document.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Malformed checkpoint document.", e);
        }
    }

    static void ValidateMetadata(ReadOnlyMemory<byte> metadata)
    {
        if (metadata.Length > MetadataLimit)
            throw new InvalidDataException("Checkpoint metadata is too large.");
        try
        {
            using var document = JsonDocument.Parse(metadata);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int value) || value < 1)
                throw new InvalidDataException("Checkpoint metadata needs a schema version.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Malformed checkpoint metadata.", e);
        }
    }

    /// <summary>
    /// Validates a relative path before it can reach a manifest or a temporary extraction.
    /// </summary>
    internal static string SafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || Path.IsPathRooted(name))
            throw new InvalidDataException("Invalid checkpoint path.");
        string normalized = name.Replace('\\', '/');
        if (normalized.Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c))))
            throw new InvalidDataException("Invalid checkpoint path.");
        return normalized;
    }

    /// <summary>
    /// Rejects reparse points before opening or pruning a checkpoint directory.
    /// </summary>
    internal static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Checkpoint links are not supported.");
    }

    /// <summary>
    /// Enumerates relative regular file paths without following links or opening file contents.
    /// </summary>
    internal static IEnumerable<string> EnumerateFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                RejectLink(path);
                if (Directory.Exists(path))
                    pending.Push(path);
                else
                    yield return Path.GetRelativePath(root, path).Replace('\\', '/');
            }
    }

    static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    static byte[] ReadBounded(string path, int maximum, FileShare sharing = FileShare.Read)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
        if (stream.Length > maximum)
            throw new InvalidDataException("Checkpoint document is too large.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
