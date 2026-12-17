using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Save;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using Meitou.Tests.Simulation;
using static Meitou.Tests.Save.SaveSamples;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Save;

/// <summary>
/// End-to-end verification tests for Brotli save archiving/pruning, <see cref="CoopCheckpointMigrator"/> conversion of legacy
/// <c>MeitouCoop</c> v2 Brotli checkpoints into upstream <see cref="PlayerMode.FreeClans"/> saves, and <c>MountCombat</c>/<c>WorldContinuity</c>
/// simulation Mod APIs.
/// </summary>
public class CoopMigrationAndArchiveTests
{
    sealed class SerialProbeSystem : ITickSystem
    {
        public Action<SimWorld>? NextSerial;

        public void Inputs(SimWorld world, IReadOnlyList<SimCommand> commands)
        {
            if (NextSerial is { } action)
            {
                NextSerial = null;
                action(world);
            }
        }
    }

    [Fact]
    public void Brotli_save_archive_packs_verifies_detects_corruption_restores_and_prunes_by_calendar_day()
    {
        var db = SyntheticTown.Database(items: true);
        var data = SyntheticTown.Data(db);
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var systems = SyntheticTown.Standard(
            data,
            walk,
            StandardParts.Population | StandardParts.Player | StandardParts.Movement,
            new PopulationSettings { CheckEveryTicks = 1 });
        using var world = new SimWorld(new WorldSettings { Seed = 17, PublishSnapshots = false }, walk, systems.Systems);
        var squad = systems.Population!.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));
        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = 0 });
        world.RunTicks(3);

        var leaderCold = world.Characters.Cold(squad.Leader.Slot)!;
        var ration = data.Items.Create("70-t", 2)!;
        ration.ModTag = "note:hello";
        leaderCold.Inventory = new Inventory();
        leaderCold.Inventory.Items.Add(ration);

        string root = Temp("brotli-archive");
        try
        {
            string saveRoot = Path.Combine(root, "saves");
            string sourceSave = Path.Combine(saveRoot, "campaign");
            string archivesRoot = Path.Combine(root, "archives");

            var captured = SaveCapture.Capture(world, data, new SaveClock(3, 14, 30));
            captured.ModData["worldcontinuity"] = [0x4D, 0x54, 0x4D, 0x44, 1, 2, 3, 4];
            captured.Write(sourceSave);

            // 1. Pack & verify checksums, then restore to a new save slot and verify byte-exact sidecars and inventory tags.
            var info1 = SaveArchiveStore.CreateArchive(
                sourceSave,
                archivesRoot,
                "campaign",
                new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
            Assert.True(File.Exists(Path.Combine(info1.DirectoryPath, SaveArchive.ManifestFileName)));
            Assert.True(File.Exists(Path.Combine(info1.DirectoryPath, SaveArchive.PayloadFileName)));
            SaveArchive.VerifyArchive(info1.DirectoryPath);

            string restoredPath = SaveArchiveStore.RestoreToSaveRoot(info1.DirectoryPath, saveRoot, "campaign_restored");
            var reloaded = SaveGame.Load(restoredPath);
            Assert.Equal([0x4D, 0x54, 0x4D, 0x44, 1, 2, 3, 4], reloaded.ModData["worldcontinuity"]);

            using var world2 = new SimWorld(new WorldSettings { Seed = 17, PublishSnapshots = false }, walk, [new PlayerSystem()]);
            SaveLoader.Load(world2, reloaded, data);
            var restoredSquad = world2.Squads.Find(world2.Player.Squad)!;
            var restoredItem = Assert.Single(world2.Characters.Cold(restoredSquad.Leader.Slot)!.Inventory!.Items);
            Assert.Equal("note:hello", restoredItem.ModTag);

            // 2. Retention pruning preserves newest overall + newest per calendar day while deleting older intra-day archives when over budget.
            var info1Late = SaveArchiveStore.CreateArchive(
                sourceSave,
                archivesRoot,
                "campaign",
                new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero));
            var info2Early = SaveArchiveStore.CreateArchive(
                sourceSave,
                archivesRoot,
                "campaign",
                new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
            var info2Latest = SaveArchiveStore.CreateArchive(
                sourceSave,
                archivesRoot,
                "campaign",
                new DateTimeOffset(2026, 12, 16, 21, 0, 0, TimeSpan.Zero));

            Assert.Equal(4, SaveArchiveStore.ListArchives(archivesRoot).Count);
            var prune = SaveArchiveRetention.Prune(archivesRoot, maxSizeGiB: 1e-9, TimeZoneInfo.Utc);
            Assert.Equal(2, prune.DeletedCount);
            Assert.False(Directory.Exists(info1.DirectoryPath));
            Assert.True(Directory.Exists(info1Late.DirectoryPath));
            Assert.False(Directory.Exists(info2Early.DirectoryPath));
            Assert.True(Directory.Exists(info2Latest.DirectoryPath));

            // 3. Corrupting snapshot.br fails verification cleanly.
            string brPath = Path.Combine(info2Latest.DirectoryPath, SaveArchive.PayloadFileName);
            byte[] brBytes = File.ReadAllBytes(brPath);
            brBytes[^1] ^= 0xFF;
            File.WriteAllBytes(brPath, brBytes);
            Assert.ThrowsAny<InvalidDataException>(() => SaveArchive.VerifyArchive(info2Latest.DirectoryPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CoopCheckpointMigrator_converts_packed_Brotli_Coop_checkpoint_into_playable_FreeClans_save()
    {
        var db = SyntheticTown.Database(items: true);
        var data = SyntheticTown.Data(db);
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var probe = new SerialProbeSystem();
        var baseSystems = SyntheticTown.Standard(
            data,
            walk,
            StandardParts.Population | StandardParts.Player | StandardParts.Movement,
            new PopulationSettings { CheckEveryTicks = 1 });
        using var world = new SimWorld(new WorldSettings { Seed = 29, PublishSnapshots = false }, walk, [.. baseSystems.Systems, probe]);
        var squad = baseSystems.Population!.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));

        // Register a WorldContinuity runtime NPC faction on the serial tick thread before capture so FactionCatalogueSave persists it.
        int runtimeNpcIdx = -1;
        probe.NextSerial = w =>
        {
            runtimeNpcIdx = w.Physical.RegisterNpcFaction("worldcontinuity:merchant_guild", "Merchant Guild", data.FactionIndex("20-t"));
        };
        world.RunTicks(1);
        Assert.True(runtimeNpcIdx >= 0);

        // Assign lasting IDs to squad members [0] (host Yunna) and [1] (friend Bob) so character-ids.json tracks them.
        var hostChar = squad.Members[0];
        var friendChar = squad.Members[1];
        ulong hostLasting = world.LastingIds.GetOrGive(hostChar).Value;
        ulong friendLasting = world.LastingIds.GetOrGive(friendChar).Value;
        string hostName = world.Characters.Cold(hostChar.Slot)!.Name;
        string friendName = world.Characters.Cold(friendChar.Slot)!.Name;

        string root = Temp("coop-migrate");
        try
        {
            string rawWorldDir = Path.Combine(root, "raw_world");
            var captured = SaveCapture.Capture(world, data, new SaveClock(5, 9, 15));

            // Inject legacy Coop CAMERA markers and character entity keys so the source mirrors a MeitouCoop checkpoint.
            captured.Camera.Record.Ints["meitou multiplayer"] = 1;
            captured.Camera.Record.Ints["meitou next squad"] = 9;
            var playerPlatoon = captured.Platoons.First(p => p.FactionId == FactionData.PlayerId);
            playerPlatoon.Record.Bools["meitou player squad"] = true;
            playerPlatoon.Characters[0].GameState!.Strings["meitou entity"] = "101";
            playerPlatoon.Characters[1].GameState!.Strings["meitou entity"] = "202";
            _ = (hostName, friendName);

            byte[] modSidecar = [0x4D, 0x54, 0x4D, 0x44, 9, 8, 7, 6];
            captured.ModData["worldcontinuity"] = modSidecar;
            captured.Write(rawWorldDir);

            // Build a legacy MeitouCoop Schema 11 metadata.json with two accounts in a Coop party:
            // Player 1 ("Yunna", faction index 0 = 204-gamedata.base, 15000 cats, entity 101)
            // Player 2 ("Bob", runtime Coop player faction index 2 = "coop-player-2", 9200 cats, entity 202)
            string basePlayerId = FactionData.PlayerId;
            int hostFactionIdx = world.Player.Faction;
            int contentCount = data.Relations.ContentCount;
            int bobOldFactionIdx = contentCount + 1;
            var staticFactionRows = Enumerable.Range(0, contentCount)
                .Select(i => JsonSerializer.Serialize(new { Id = data.Factions[i].Id, Name = data.Factions[i].Name, Template = data.FactionTemplate(i) }));
            string staticJsonRows = string.Join(",\n                  ", staticFactionRows);
            string metadataJson = $$"""
            {
              "Version": 11,
              "Catalogue": {
                "Version": 1,
                "ContentCount": {{contentCount}},
                "Factions": [
                  {{staticJsonRows}},
                  { "Id": "worldcontinuity:merchant_guild", "Name": "Merchant Guild", "Template": "20-t" },
                  { "Id": "coop-player-2", "Name": "Bob Vanguard", "Template": "{{basePlayerId}}" }
                ]
              },
              "Authority": {
                "Players": [
                  {
                    "Id": { "Value": 1 },
                    "ViewedFaction": {{hostFactionIdx}},
                    "Account": { "Provider": "token", "Subject": "Yunna" },
                    "DisplayName": "Yunna",
                    "Memberships": [{ "Faction": {{hostFactionIdx}}, "Permissions": 255 }]
                  },
                  {
                    "Id": { "Value": 2 },
                    "ViewedFaction": {{bobOldFactionIdx}},
                    "Account": { "Provider": "token", "Subject": "Bob" },
                    "DisplayName": "Bob",
                    "Memberships": [{ "Faction": {{bobOldFactionIdx}}, "Permissions": 255 }]
                  }
                ],
                "Controls": [
                  { "Player": { "Value": 1 }, "Entity": { "Value": 101 }, "Faction": {{hostFactionIdx}} },
                  { "Player": { "Value": 2 }, "Entity": { "Value": 202 }, "Faction": {{bobOldFactionIdx}} }
                ],
                "PlayerOwnedFactions": [{{hostFactionIdx}}, {{bobOldFactionIdx}}]
              },
              "Resources": [
                { "Faction": {{hostFactionIdx}}, "Money": 15000, "Name": "Yunna Corps" },
                { "Faction": {{bobOldFactionIdx}}, "Money": 9200, "Name": "Bob Vanguard" }
              ],
              "Parties": {
                "Parties": [
                  { "Id": 1, "Leader": { "Value": 1 }, "Members": [{ "Value": 1 }, { "Value": 2 }] }
                ]
              }
            }
            """;

            string checkpointDir = Path.Combine(root, "checkpoint-v2");
            Directory.CreateDirectory(checkpointDir);
            PackMockV2CoopCheckpoint(rawWorldDir, Encoding.UTF8.GetBytes(metadataJson), checkpointDir);

            string migratedSaveDir = Path.Combine(root, "migrated_freeclans");
            const string bobKeyId = "key_0123456789abcdef0123456789abcdef";
            var report = CoopCheckpointMigrator.Migrate(
                checkpointDir,
                migratedSaveDir,
                new CoopMigrationOptions
                {
                    HostAccount = "Yunna",
                    AccountBindings = new Dictionary<string, string> { ["Bob"] = bobKeyId }
                });

            Assert.Equal("Yunna Corps", report.HostDisplayName);
            var migratedClan = Assert.Single(report.Clans);
            Assert.Equal("clan_1", migratedClan.ClanId);
            Assert.Equal(9200, migratedClan.Money);
            Assert.True(File.Exists(Path.Combine(migratedSaveDir, CoopCheckpointMigrator.MigrationReportFileName)));

            var migratedSave = SaveGame.Load(migratedSaveDir);
            Assert.False(migratedSave.Camera.Record.Ints.ContainsKey("meitou multiplayer"));
            Assert.True(migratedSave.Camera.Record.Strings.ContainsKey("meitou faction catalogue"));
            Assert.Equal(modSidecar, migratedSave.ModData["worldcontinuity"]);
            Assert.NotNull(migratedSave.Clans);
            Assert.Equal(1, migratedSave.Clans!.Mode);

            // Load the migrated FreeClans save into a fresh upstream World and verify both factions, money, alliance treaty, binding, and lasting IDs!
            var freshData = SyntheticTown.Data(SyntheticTown.Database(items: true));
            var freshSystems = SyntheticTown.Standard(
                freshData,
                walk,
                StandardParts.Population | StandardParts.Player | StandardParts.Movement,
                new PopulationSettings { CheckEveryTicks = 1 });
            using var loadedWorld = new SimWorld(new WorldSettings { Seed = 29, PublishSnapshots = false }, walk, freshSystems.Systems);
            SaveLoader.Load(loadedWorld, migratedSave, freshData);

            Assert.Equal(PlayerMode.FreeClans, loadedWorld.Players.Mode);
            Assert.Equal(15000, loadedWorld.Player.Money);
            Assert.Equal("Yunna Corps", loadedWorld.Player.FactionName);

            var bobPlayedFaction = loadedWorld.Players.FactionOfPlayer(bobKeyId);
            Assert.NotNull(bobPlayedFaction);
            Assert.Equal(9200, bobPlayedFaction.Money);
            Assert.Equal("Bob Vanguard", bobPlayedFaction.FactionName);
            Assert.Equal(FactionTreaty.Allied, freshData.Relations.Treaty(loadedWorld.Player.Faction, bobPlayedFaction.Index));

            Assert.True(freshData.Relations.IndexOf("worldcontinuity:merchant_guild") >= 0);
            Assert.Equal(-1, freshData.Relations.IndexOf("coop-player-2"));

            var bobSquad = Assert.Single(loadedWorld.Squads.All, s => s.Faction == bobPlayedFaction.Index && !s.Dead);
            var loadedBobChar = Assert.Single(bobSquad.Members);
            Assert.Equal(friendLasting, loadedWorld.LastingIds.GetOrGive(loadedBobChar).Value);
            _ = hostLasting;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MountCombat_and_WorldContinuity_simulation_primitives_operate_cleanly_on_upstream_world()
    {
        var db = SyntheticTown.Database(items: true);
        var data = SyntheticTown.Data(db);
        var walk = new OpenGroundWalkability(SyntheticTown.Ground);
        var probe = new SerialProbeSystem();
        var systems = SyntheticTown.Standard(
            data,
            walk,
            StandardParts.Population | StandardParts.Player | StandardParts.Movement | StandardParts.Combat | StandardParts.Dialogue,
            new PopulationSettings { CheckEveryTicks = 1 });
        using var world = new SimWorld(new WorldSettings { Seed = 41, PublishSnapshots = true }, walk, [.. systems.Systems, probe]);
        var squad = systems.Population!.StartPlayer(world, NewGameStart.From(db.Find("40-t")!));
        world.Commands.Enqueue(new FocusCommand(SyntheticTown.Centre) { Tick = 0 });
        world.RunTicks(3);

        var actor = squad.Leader;
        var partner = squad.Members[1];
        var cold = world.Characters.Cold(actor.Slot)!;
        cold.Inventory ??= new Inventory();

        int newNpcFaction = -1;
        long startMoney = world.Player.Money;
        bool spawned = false;
        bool transferred = false;
        bool authorizedOrder = false;

        probe.NextSerial = w =>
        {
            cold.DirectMotion = new DirectMotionState
            {
                Active = true,
                Velocity = new Vector2(12f, 0f),
                Facing = 0.5f,
                KeepCombatStance = true,
                UpperBodyTechniques = true,
            };
            spawned = w.Physical.SpawnItem(actor, "70-t", "contract:signed", 1);
            newNpcFaction = w.Physical.RegisterNpcFaction("testmod:enclave", "The Enclave", data.FactionIndex("20-t"));
            transferred = w.Physical.TransferCats(w.Player.Faction, newNpcFaction, 100);
            var moveEntry = w.CreateOrder(actor, TaskType.MoveCusOrdered, new OrderOptions { Point = new Vector3(10, 0, 10) });
            if (moveEntry is { } entry)
                authorizedOrder = w.AuthorizeOrder(actor, entry);
        };

        world.RunTicks(1);

        var actorSnap = world.Snapshot.Characters.First(c => c.Id == actor);
        Assert.True(actorSnap.UpperBodyTechniques);
        Assert.True(spawned);
        Assert.Contains(cold.Inventory.Items, it => it.Record == "70-t" && it.ModTag == "contract:signed");
        Assert.True(newNpcFaction >= 0);
        Assert.True(transferred);
        Assert.Equal(startMoney - 100, world.Player.Money);
        Assert.Equal(100L, world.FactionMoney(newNpcFaction));
        Assert.True(authorizedOrder);

        Assert.True(world.SetSpeechPreview(actor, partner, "Thinking...", TestContext.Current.CancellationToken));
        Assert.False(world.GiveTalkPause(partner, actor, 15)); // starters are protected from TalkPause holds
        var townNpc = world.Squads.All.Where(sq => sq.Faction != world.Player.Faction).SelectMany(sq => sq.Members).First();
        Assert.True(world.GiveTalkPause(townNpc, actor, 15));
        world.EndTalkPause(townNpc);
        Assert.True(world.PostSpeechBubble(actor, "Move out!", SpeechStyle.Shout));
        Assert.Equal(SpeechStyle.Shout, world.LastSpeechStyleOf(actor));
        world.EndTalkPause(partner);
    }

    static void PackMockV2CoopCheckpoint(string worldDir, byte[] metadataBytes, string checkpointDir)
    {
        string brPath = Path.Combine(checkpointDir, SaveArchive.PayloadFileName);
        var entries = new List<object>();
        var layoutLines = new List<string>();

        using var fs = new FileStream(brPath, FileMode.Create, FileAccess.Write);
        using var archiveSha = SHA256.Create();
        using var hashed = new CryptoStream(fs, archiveSha, CryptoStreamMode.Write, leaveOpen: true);
        using (var brotli = new BrotliStream(hashed, new BrotliCompressionOptions { Quality = 6 }, leaveOpen: true))
        {
            foreach (string file in Directory.GetFiles(worldDir, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
            {
                string rel = "world/" + Path.GetRelativePath(worldDir, file).Replace('\\', '/');
                byte[] bytes = File.ReadAllBytes(file);
                string sha = Convert.ToHexString(SHA256.HashData(bytes));
                brotli.Write(bytes);
                entries.Add(new { Name = rel, Bytes = (long)bytes.Length, Sha256 = sha });
                layoutLines.Add($"{bytes.Length} {rel}");
            }

            string metaSha = Convert.ToHexString(SHA256.HashData(metadataBytes));
            brotli.Write(metadataBytes);
            entries.Add(new { Name = "multiplayer.json", Bytes = (long)metadataBytes.Length, Sha256 = metaSha });
            layoutLines.Add($"{metadataBytes.Length} multiplayer.json");
        }

        hashed.FlushFinalBlock();
        string archiveHash = Convert.ToHexString(archiveSha.Hash!);
        string layoutHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', layoutLines))));

        var manifest = new
        {
            Version = 2,
            Id = Guid.NewGuid().ToString("N"),
            CreatedUtc = DateTimeOffset.UtcNow,
            ArchiveSha256 = archiveHash,
            LayoutSha256 = layoutHash,
            Files = entries
        };
        File.WriteAllText(
            Path.Combine(checkpointDir, SaveArchive.ManifestFileName),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }
}
