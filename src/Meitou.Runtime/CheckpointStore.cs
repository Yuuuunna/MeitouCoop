using Meitou.Simulation.Saving;
using System.Security.Cryptography;
using System.Text.Json;
using Meitou.Data.Save;

namespace Meitou.Runtime;
public enum CheckpointStage
{
    DataWritten,
    Sealed
}

public sealed record StoredCheckpoint(Guid Id, SaveGame World, byte[] Metadata)
{
    /// <summary>
    /// Local directory the verified world was loaded from, for world-ready mod callbacks; never part of network metadata.
    /// </summary>
    public string? SaveFolder { get; init; }
}
/// <summary>
/// Immutable checkpoint directories and one atomically replaced current pointer. Commits and optional retention share the
/// filesystem writer lock. Ordinary readers do not take that lock; coordinate external readers separately when retention is enabled.
/// </summary>
public sealed class CheckpointStore
{
    const int Format = 1;
    const string PointerName = "current.json", MetadataName = "multiplayer.json";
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
    sealed record Entry(string Name, long Bytes, string Sha256);
    sealed record Manifest(int Version, Guid Id, Entry[] Files);
    /// <summary>
    /// SaveCapture and metadata capture must come from the same serialized world boundary. The caller owns both detached inputs
    /// until this returns. Observer callbacks run before publication only; throwing leaves the current checkpoint unchanged.
    /// </summary>
    public Guid Commit(SaveGame world, ReadOnlyMemory<byte> metadata, Action<CheckpointStage>? observer = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ValidateMetadata(metadata);
        var files = world.AllFiles().Select(f => (Name: "world/" + SafeName(f.Name), f.File)).ToArray();
        if (files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            throw new InvalidDataException("Duplicate checkpoint file name.");
        Directory.CreateDirectory(_root);
        using var writer = OpenWriter();
        var snapshots = SnapshotsPath;
        Directory.CreateDirectory(snapshots);
        Guid id = Guid.NewGuid();
        string stage = Path.Combine(snapshots, PendingPrefix + id.ToString("N"));
        string sealedPath = Path.Combine(snapshots, id.ToString("N"));
        Directory.CreateDirectory(stage);
        List<Entry> entries = [];
        foreach (var(name, file)in files)
            Add(name, file.ToBytes());
        if (world.Portraits is not null)
            Add("world/" + SaveFolder.PortraitName, world.Portraits);
        foreach (var (mod, bytes) in world.ModData) Add("world/" + SaveFolder.ModDataName(mod), bytes);
        if (world.ModEnvironment is not null) Add("world/" + SaveFolder.ModEnvironmentName, world.ModEnvironment);
        if (world.LastingIds is not null) Add("world/" + SaveFolder.LastingIdsName, world.LastingIds);
        if (world.WeaponBlood is not null) Add("world/" + SaveFolder.WeaponBloodName, world.WeaponBlood);
        if (world.TerrainPatches is not null) Add("world/" + SaveFolder.TerrainPatchesName, world.TerrainPatches);
        if (world.MapPatches is not null) Add("world/" + SaveFolder.MapPatchesName, world.MapPatches);
        foreach (var (zone, bytes) in world.LevelEdits) Add("world/" + SaveFolder.LevelEditsName(zone), bytes);
        Add(MetadataName, metadata.Span);
        ValidateWorld(SaveGame.Load(Path.Combine(stage, "world")));
        observer?.Invoke(CheckpointStage.DataWritten);
        var manifest = new Manifest(Format, id, entries.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray());
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        WriteNew(Path.Combine(stage, ManifestName), manifestBytes);
        byte[] pointer = JsonSerializer.SerializeToUtf8Bytes(new Pointer(Format, id, Hash(manifestBytes)));
        string next = TemporaryPointerPath(_root, id);
        // Write the temporary pointer before sealing. Until publication consumes it, this bundle is not daily history.
        WriteNew(next, pointer);
        Directory.Move(stage, sealedPath);
        observer?.Invoke(CheckpointStage.Sealed);

        // Same-directory rename: at every observable boundary current names either the old or the complete new bundle.
        File.Move(next, Path.Combine(_root, PointerName), overwrite: true);
        if (_maxBytes > 0) CheckpointRetention.Apply(_root, id, _maxBytes);
        return id;
        void Add(string name, ReadOnlySpan<byte> bytes)
        {
            name = SafeName(name);
            string path = Path.Combine(stage, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteNew(path, bytes);
            entries.Add(new Entry(name, bytes.Length, Hash(bytes)));
        }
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
        if (pointer.Version != Format || pointer.Id == Guid.Empty || !ValidHash(pointer.ManifestHash))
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
        string manifestPath = Path.Combine(snapshot, ManifestName);
        RejectLink(manifestPath);
        byte[] manifestBytes = ReadBounded(manifestPath, 16 * 1024 * 1024);
        string manifestHash = Hash(manifestBytes);
        if (expectedManifestHash is not null && manifestHash != expectedManifestHash)
            throw new InvalidDataException("Checkpoint manifest checksum differs.");

        pointer = new(Format, id, manifestHash);
        var manifest = Decode<Manifest>(manifestBytes);
        if (manifest.Version != Format || manifest.Id != id || manifest.Files is null)
            throw new InvalidDataException("Checkpoint identity or format differs.");
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ManifestName
        };
        foreach (var entry in manifest.Files)
        {
            if (entry is null || SafeName(entry.Name) != entry.Name || !expected.Add(entry.Name) || entry.Bytes < 0 || !ValidHash(entry.Sha256) || entry.Name != MetadataName && !entry.Name.StartsWith("world/", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid checkpoint manifest entry.");
        }

        var actual = EnumerateFiles(snapshot).ToArray();
        if (actual.Length != expected.Count || !actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected) || !expected.Contains(MetadataName) || !expected.Contains("world/quick.save"))
            throw new InvalidDataException("Checkpoint files are missing or unexpected.");
        foreach (var entry in manifest.Files)
        {
            using var stream = File.OpenRead(Path.Combine(snapshot, entry.Name.Replace('/', Path.DirectorySeparatorChar)));
            if (stream.Length != entry.Bytes || Convert.ToHexString(SHA256.HashData(stream)) != entry.Sha256)
                throw new InvalidDataException($"Checkpoint checksum differs: {entry.Name}.");
        }

        byte[] metadata = ReadBounded(Path.Combine(snapshot, MetadataName), 128 * 1024 * 1024);
        ValidateMetadata(metadata);
        var world = SaveGame.Load(Path.Combine(snapshot, "world"));
        ValidateWorld(world);
        return new StoredCheckpoint(id, world, metadata) { SaveFolder = Path.Combine(snapshot, "world") };
    }

    static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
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
        if (metadata.Length > 128 * 1024 * 1024)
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

    static string SafeName(string name)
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
