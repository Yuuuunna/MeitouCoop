using System.Numerics;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meitou.Data.Save;
using Meitou.Runtime;
using Meitou.Tests.Save;

namespace Meitou.Tests.Engine;

public class CheckpointStoreTests
{
    sealed class Scratch : IDisposable
    {
        public string Path { get; } = SaveSamples.Temp("checkpoint");
        public CheckpointStore Store => new(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
    static SaveGame World(int money)
    {
        var builder = new SaveBuilder(7);
        builder.AddFaction("player", "Player", true, 1000);
        builder.AddEmptyWorldState();
        var platoon = builder.AddPlatoon("Player_0", "Player", "player", "squad", Vector3.Zero);
        builder.AddCharacter(platoon, "character", "Role", "player", Vector3.One, Quaternion.Identity, true);
        builder.Game.Camera.PlayerMoney = money;
        builder.Game.UpdateDerived();
        return builder.Game;
    }
    static byte[] Metadata(int money) => Encoding.UTF8.GetBytes($"{{\"Version\":1,\"Money\":{money}}}");
    static void Check(StoredCheckpoint checkpoint, int money)
    {
        Assert.Equal(money, checkpoint.World.Camera.PlayerMoney);
        Assert.Equal(Metadata(money), checkpoint.Metadata);
        Assert.Equal("Role", Assert.Single(Assert.Single(checkpoint.World.Platoons).Characters).Name);
    }

    [Fact]
    public void WholeBundleRoundTripsAndReadersCanRetainThePreviousCheckpoint()
    {
        using var scratch = new Scratch();
        Assert.Null(scratch.Store.LoadCurrent());
        var first = scratch.Store.Commit(World(100), Metadata(100));
        var loaded = Assert.IsType<StoredCheckpoint>(scratch.Store.LoadCurrent());
        Assert.Equal(first, loaded.Id);
        Check(loaded, 100);
        var second = scratch.Store.Commit(World(200), Metadata(200));
        Assert.NotEqual(first, second);
        Check(Assert.IsType<StoredCheckpoint>(scratch.Store.LoadCurrent()), 200);
        Check(loaded, 100);
        Assert.True(Directory.Exists(System.IO.Path.Combine(scratch.Path, "checkpoints", first.ToString("N"))));
    }

    [Theory]
    [InlineData(CheckpointStage.DataWritten)]
    [InlineData(CheckpointStage.Sealed)]
    public void InterruptedCommitLeavesThePreviousWorldAndMetadataTogether(CheckpointStage failure)
    {
        using var scratch = new Scratch();
        var first = scratch.Store.Commit(World(100), Metadata(100));
        Assert.Throws<IOException>(() => scratch.Store.Commit(World(200), Metadata(200), stage =>
        {
            if (stage == failure) throw new IOException("Injected process boundary failure");
        }));
        // Reopening uses only the pointer; pending/sealed orphan directories never become current by directory order.
        var reopened = Assert.IsType<StoredCheckpoint>(new CheckpointStore(scratch.Path).LoadCurrent());
        Assert.Equal(first, reopened.Id);
        Check(reopened, 100);
        scratch.Store.Commit(World(300), Metadata(300));
        Check(Assert.IsType<StoredCheckpoint>(scratch.Store.LoadCurrent()), 300);
    }

    [Fact]
    public void InterruptedFirstCommitIsNotMistakenForACommittedWorld()
    {
        using var scratch = new Scratch();
        Assert.Throws<IOException>(() => scratch.Store.Commit(World(100), Metadata(100), stage =>
        {
            if (stage == CheckpointStage.Sealed) throw new IOException("Injected first commit failure");
        }));
        Assert.Null(scratch.Store.LoadCurrent());
    }

    [Theory]
    [InlineData("snapshot.br")]
    [InlineData("manifest.json")]
    public void CorruptionIsReportedInsteadOfSilentlyRevertingToAnOlderSuccessfulCheckpoint(string file)
    {
        using var scratch = new Scratch();
        scratch.Store.Commit(World(100), Metadata(100));
        var id = scratch.Store.Commit(World(200), Metadata(200));
        var path = System.IO.Path.Combine(scratch.Path, "checkpoints", id.ToString("N"), file.Replace('/', System.IO.Path.DirectorySeparatorChar));
        File.AppendAllText(path, "corruption");
        Assert.Throws<InvalidDataException>(() => scratch.Store.LoadCurrent());
    }

    [Fact]
    public void ExtraFilesCannotBecomeUnverifiedWorldContent()
    {
        using var scratch = new Scratch();
        var id = scratch.Store.Commit(World(100), Metadata(100));
        var extra = System.IO.Path.Combine(scratch.Path, "checkpoints", id.ToString("N"), "unexpected.save");
        File.WriteAllText(extra, "unverified");
        Assert.Throws<InvalidDataException>(() => scratch.Store.LoadCurrent());
    }

    static string Bundle(Scratch scratch, Guid id) => Path.Combine(scratch.Path, "checkpoints", id.ToString("N"));

    [Fact]
    public void PackedCheckpointPreservesOpaqueBytesAndOnlyExtractsOnDemand()
    {
        using var scratch = new Scratch();
        var world = World(200);
        world.ModData["empty"] = [];
        world.ModData["history"] = new byte[1024 * 1024];
        world.ModData["history"][1234] = 255;
        world.Portraits = [0, 255, 7];
        var id = scratch.Store.Commit(world, Metadata(200));
        var folder = Bundle(scratch, id);
        Assert.Equal(["manifest.json", "snapshot.br"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).Order());
        Assert.True(new FileInfo(Path.Combine(folder, "snapshot.br")).Length < 65536);
        string extracted;
        using (var loaded = scratch.Store.LoadCurrent()!)
        {
            Check(loaded, 200);
            Assert.Equal(world.Portraits, loaded.World.Portraits);
            Assert.Empty(loaded.World.ModData["empty"]);
            Assert.Equal(world.ModData["history"], loaded.World.ModData["history"]);
            extracted = loaded.SaveFolder!;
            Assert.Equal(world.ModData["history"], File.ReadAllBytes(Path.Combine(extracted, "meitou-mods", "history.dat")));
            Assert.Equal(world.Quick.ToBytes(), File.ReadAllBytes(Path.Combine(extracted, "quick.save")));
        }
        Assert.False(Directory.Exists(extracted));
    }

    [Fact]
    public void LooseHistoryAndPackedHistoryCanEachBecomeCurrentWithoutRewritingOldFiles()
    {
        using var scratch = new Scratch();
        Guid id = Guid.NewGuid();
        string folder = Bundle(scratch, id);
        Directory.CreateDirectory(folder);
        new SaveWriter(World(100)).Write(Path.Combine(folder, "world"));
        File.WriteAllBytes(Path.Combine(folder, "multiplayer.json"), Metadata(100));
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(path => new
        {
            Name = Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/'),
            Bytes = new FileInfo(path).Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        }).ToArray();
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Id = id, Files = files });
        File.WriteAllBytes(Path.Combine(folder, "manifest.json"), manifest);
        var packed = scratch.Store.Commit(World(200), Metadata(200));
        scratch.Store.RestorePublished(id, old => { Check(old, 100); return old.Id; });
        using (var old = scratch.Store.LoadCurrent()!) Assert.Equal(Path.Combine(folder, "world"), old.SaveFolder);
        scratch.Store.RestorePublished(packed, next => { Check(next, 200); return next.Id; });
        Assert.Equal(packed, scratch.Store.LoadCurrent()!.Id);
        Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(folder, "manifest.json")));
        File.AppendAllText(Path.Combine(folder, "world", "quick.save"), "corrupt");
        Assert.Throws<InvalidDataException>(() => scratch.Store.RestorePublished(id, c => c.Id));
        Assert.Equal(packed, scratch.Store.LoadCurrent()!.Id);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("appended")]
    [InlineData("tampered")]
    [InlineData("wrong-entry-hash")]
    [InlineData("wrong-length")]
    [InlineData("unsafe-name")]
    [InlineData("renamed-mod")]
    [InlineData("duplicate-path")]
    public void CorruptHistoryCannotReachRestoreCallbackOrChangePointer(string damage)
    {
        using var scratch = new Scratch();
        var world = World(100);
        world.ModData["history"] = [1, 2, 3];
        var id = scratch.Store.Commit(world, Metadata(100));
        var current = scratch.Store.Commit(World(200), Metadata(200));
        string archive = Path.Combine(Bundle(scratch, id), "snapshot.br");
        string manifest = Path.Combine(Bundle(scratch, id), "manifest.json");
        var doc = JsonNode.Parse(File.ReadAllBytes(manifest))!;
        byte[] bytes = File.ReadAllBytes(archive);
        var first = doc["Files"]![0]!;
        switch (damage)
        {
            case "truncated": bytes = bytes[..^1]; break;
            case "appended": bytes = [.. bytes, 0]; break;
            case "tampered": bytes[bytes.Length / 2] ^= 128; break;
            case "wrong-entry-hash": first["Sha256"] = new string('0', 64); break;
            case "wrong-length": first["Bytes"] = first["Bytes"]!.GetValue<int>() - 1; break;
            case "unsafe-name": first["Name"] = "world/../other"; break;
            case "duplicate-path": first["Name"] = "world/QUICK.save"; break;
            case "renamed-mod":
                var mod = doc["Files"]!.AsArray().Single(e => e!["Name"]!.GetValue<string>() == "world/meitou-mods/history.dat");
                mod!["Name"] = "world/meitou-mods/other.dat";
                break;
        }
        File.WriteAllBytes(archive, bytes);
        // Exercise stream boundaries even when the compressed hash is correct.
        if (damage != "tampered") doc["ArchiveSha256"] = Convert.ToHexString(SHA256.HashData(bytes));
        File.WriteAllText(manifest, doc.ToJsonString());
        Assert.Throws<InvalidDataException>(() => scratch.Store.RestorePublished<Guid>(id, _ => throw new InvalidOperationException()));
        Assert.Equal(current, scratch.Store.LoadCurrent()!.Id);
    }

    [Fact]
    public void WriterVerifiesStagedArchiveBeforePublishing()
    {
        using var scratch = new Scratch();
        Guid current = scratch.Store.Commit(World(100), Metadata(100));
        Assert.Throws<InvalidDataException>(() => scratch.Store.Commit(World(200), Metadata(200), stage =>
        {
            if (stage != CheckpointStage.DataWritten) return;
            var pending = Directory.GetDirectories(Path.Combine(scratch.Path, "checkpoints"), ".pending-*").Single();
            File.AppendAllText(Path.Combine(pending, "snapshot.br"), "corruption");
        }));
        Assert.Equal(current, scratch.Store.LoadCurrent()!.Id);
    }

    [Fact]
    public void RetentionCountsCompressedBytes()
    {
        using var scratch = new Scratch();
        var store = new CheckpointStore(scratch.Path, 65536);
        var world = World(100);
        world.ModData["history"] = new byte[1024 * 1024];
        store.Commit(world, Metadata(100));
        store.Commit(world, Metadata(100));
        Assert.Equal(2, store.ListHistory().Length);
    }

    [Fact]
    public void CompetingWriterCannotPublishWhileTheFirstOwnsTheLock()
    {
        using var scratch = new Scratch();
        scratch.Store.Commit(World(100), Metadata(100));
        scratch.Store.Commit(World(200), Metadata(200), stage =>
        {
            if (stage != CheckpointStage.DataWritten) return;
            Check(Assert.IsType<StoredCheckpoint>(scratch.Store.LoadCurrent()), 100);
            Assert.Throws<IOException>(() => new CheckpointStore(scratch.Path).Commit(World(300), Metadata(300)));
        });
        Check(Assert.IsType<StoredCheckpoint>(scratch.Store.LoadCurrent()), 200);
    }

    [Fact]
    public void InvalidWorldPathsAndMetadataCannotReplaceTheCurrentCheckpoint()
    {
        using var scratch = new Scratch();
        scratch.Store.Commit(World(100), Metadata(100));
        var invalid = World(200);
        invalid.Platoons[0].ContentFile = "../../escaped.platoon";
        Assert.Throws<InvalidDataException>(() => scratch.Store.Commit(invalid, Metadata(200)));
        foreach (string json in new[] { "[]", "{}", "{\"Version\":\"one\"}", "{\"Version\":0}" })
            Assert.Throws<InvalidDataException>(() => scratch.Store.Commit(World(200), Encoding.UTF8.GetBytes(json)));
        Check(Assert.IsType<StoredCheckpoint>(scratch.Store.LoadCurrent()), 100);
    }
}
