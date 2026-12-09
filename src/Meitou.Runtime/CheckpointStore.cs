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
/// filesystem writer lock. Readers do not take that lock; coordinate external readers separately when retention is enabled.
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
        var snapshots = Path.Combine(_root, "checkpoints");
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
        if (pointer is null) return null;

        string snapshot = Path.Combine(_root, "checkpoints", pointer.Id.ToString("N"));
        RejectLink(snapshot);
        byte[] manifestBytes = ReadBounded(Path.Combine(snapshot, ManifestName), 16 * 1024 * 1024);
        if (Hash(manifestBytes) != pointer.ManifestHash)
            throw new InvalidDataException("Checkpoint manifest checksum differs.");
        var manifest = Decode<Manifest>(manifestBytes);
        if (manifest.Version != Format || manifest.Id != pointer.Id || manifest.Files is null)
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
        return new StoredCheckpoint(pointer.Id, world, metadata) { SaveFolder = Path.Combine(snapshot, "world") };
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
