using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Meitou.Data.Save;

namespace Meitou.Runtime;

/// <summary>
/// One original file in stream order. Offsets are implicit in the uncompressed lengths.
/// </summary>
internal sealed record CheckpointEntry(string Name, long Bytes, string Sha256);

/// <summary>
/// One Brotli stream for the complete detached checkpoint. Only the compressed bytes survive for lazy mod folder access.
/// </summary>
internal sealed class CheckpointArchive(byte[] packed, CheckpointEntry[] entries)
{
    /// <summary>
    /// Physical payload alongside the versioned manifest.
    /// </summary>
    internal const string Name = "snapshot.br";

    /// <summary>
    /// Serializes one file at a time so the writer never needs a contiguous uncompressed world.
    /// </summary>
    internal static (CheckpointEntry[] Files, string Hash) Write(string path, SaveGame world, ReadOnlyMemory<byte> metadata)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072);
        using var hash = SHA256.Create();
        using var hashed = new CryptoStream(file, hash, CryptoStreamMode.Write, leaveOpen: true);
        List<CheckpointEntry> files = [];
        using (var encoder = new BrotliStream(hashed, new BrotliCompressionOptions { Quality = 6 }, leaveOpen: true))
            WriteFiles(world, metadata, encoder, files);

        hashed.FlushFinalBlock();
        file.Flush(flushToDisk: true);
        return (files.ToArray(), Convert.ToHexString(hash.Hash!));
    }

    /// <summary>
    /// Keeps related records adjacent and preserves all original file bytes including opaque mod data.
    /// </summary>
    static void WriteFiles(SaveGame world, ReadOnlyMemory<byte> metadata, Stream encoder, List<CheckpointEntry> files)
    {
        using var buffer = new MemoryStream();
        foreach (var (name, file) in world.AllFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            buffer.SetLength(0);
            file.Write(buffer);
            Add(name, buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
        }

        if (world.Portraits is not null) Add(SaveFolder.PortraitName, world.Portraits);
        foreach (var (mod, bytes) in world.ModData) Add(SaveFolder.ModDataName(mod), bytes);
        if (world.ModEnvironment is not null) Add(SaveFolder.ModEnvironmentName, world.ModEnvironment);
        if (world.LastingIds is not null) Add(SaveFolder.LastingIdsName, world.LastingIds);
        if (world.WeaponBlood is not null) Add(SaveFolder.WeaponBloodName, world.WeaponBlood);
        if (world.TerrainPatches is not null) Add(SaveFolder.TerrainPatchesName, world.TerrainPatches);
        if (world.MapPatches is not null) Add(SaveFolder.MapPatchesName, world.MapPatches);
        foreach (var (zone, bytes) in world.LevelEdits) Add(SaveFolder.LevelEditsName(zone), bytes);
        Write(CheckpointStore.MetadataName, metadata.Span);

        void Add(string name, ReadOnlySpan<byte> bytes) => Write("world/" + CheckpointStore.SafeName(name), bytes);

        void Write(string name, ReadOnlySpan<byte> bytes)
        {
            files.Add(new(name, bytes.Length, CheckpointStore.Hash(bytes)));
            encoder.Write(bytes);
        }
    }

    /// <summary>
    /// Validates every original byte before handing the in-memory folder to the regular save reader.
    /// </summary>
    internal StoredCheckpoint Read(Guid id)
    {
        var folder = new SaveFolder();
        byte[] metadata = Decode(folder.Add);
        var world = SaveGame.Load(folder);
        return new StoredCheckpoint(id, world, metadata) { Archive = this };
    }

    /// <summary>
    /// Each caller owns its extracted folder. Replaying the verified bytes also works after pruning the source checkpoint.
    /// </summary>
    internal string Extract()
    {
        var folder = Directory.CreateTempSubdirectory("meitou-checkpoint-");
        try
        {
            Decode(WriteFile);
            return folder.FullName;
        }
        catch
        {
            folder.Delete(recursive: true);
            throw;
        }

        void WriteFile(string name, byte[] bytes)
        {
            string path = Path.Combine(folder.FullName, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
        }
    }

    /// <summary>
    /// Decode exactly the declared files. Require a complete final block and no trailing compressed or plaintext bytes.
    /// </summary>
    byte[] Decode(Action<string, byte[]> accept)
    {
        byte[]? metadata = null;
        using var decoder = new BrotliDecoder();
        ReadOnlySpan<byte> input = packed;
        var status = OperationStatus.DestinationTooSmall;
        foreach (var entry in entries)
        {
            byte[] bytes = GC.AllocateUninitializedArray<byte>(checked((int)entry.Bytes));
            if (bytes.Length > 0)
            {
                status = decoder.Decompress(input, bytes, out int consumed, out int written);
                if (written != bytes.Length || status is OperationStatus.InvalidData or OperationStatus.NeedMoreData)
                    throw new InvalidDataException($"Incomplete checkpoint stream at {entry.Name}.");
                input = input[consumed..];
            }

            if (CheckpointStore.Hash(bytes) != entry.Sha256) throw new InvalidDataException($"Checkpoint checksum differs: {entry.Name}.");
            if (entry.Name == CheckpointStore.MetadataName) metadata = bytes;
            else accept(entry.Name["world/".Length..], bytes);
        }

        if (status != OperationStatus.Done)
        {
            status = decoder.Decompress(input, stackalloc byte[1], out int consumed, out int written);
            if (written != 0) throw new InvalidDataException("Unexpected checkpoint payload.");
            input = input[consumed..];
        }
        if (status != OperationStatus.Done || !input.IsEmpty) throw new InvalidDataException("Invalid checkpoint stream boundary.");
        return metadata ?? throw new InvalidDataException("Missing checkpoint metadata.");
    }
}
