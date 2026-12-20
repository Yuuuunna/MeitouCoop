using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using Meitou.Content;
using Meitou.Data.Parity;
using Meitou.Data.World;
using Meitou.Game.Host;
using Meitou.Modding;
using Meitou.ModSync;
using Meitou.Simulation;
using Meitou.Simulation.Replication;
using Meitou.Simulation.Replication.Protocol;
using Meitou.Simulation.Session;

namespace Meitou.Tests.Replication;

/// <summary>
/// End-to-end verification tests for Pillar C:
/// 1) <c>MountCombat</c> <see cref="CharacterSnapshot"/> replication (<c>UpperBodyTechniques</c>, <c>StretchedWindupTicks</c>,
///    <c>SwingWindupFactor</c>, <c>TransientSpeechPreview</c>) with 0-byte idle deltas;
/// 2) <c>WorldContinuity</c> &amp; multiplayer mod bridges (<see cref="ModClientInput"/> wire key 6002 &amp; <see cref="CommandGate"/> validation,
///    per-seat isolated <see cref="PlayerModViews"/> &amp; private speech previews with 0-byte unchanged deltas, and authority
///    <see cref="ModVisuals"/> + anchored/loose mod audio wire events);
/// 3) Server-only code mods (<see cref="CodeModManifest.ServerOnly"/> &amp; <c>--server-only-mods</c>) parity exemption and direct
///    server-to-client mod sync (<see cref="ServerModPackage"/>, <see cref="DirectModTcpClient"/>, <see cref="ServerModLibrary"/>,
///    <see cref="TrustedServerModSets"/>) into isolated session folders without touching local <c>mods/</c> or <c>data/mods.cfg</c>;
/// 4) DM online <c>ModSettings</c> persistence &amp; live replication (<see cref="ServerDmSettings"/>, <see cref="HostAnswers"/>,
///    <see cref="WorldRules.ModSettings"/>) and dedicated server XP options (<c>--squad-xp</c>, <c>--others-xp</c>, <c>--squad-skill-xp</c>,
///    <see cref="GameOptions.ShareMods"/>) in both CLI and <c>meitou.server.json</c>.
/// </summary>
public class PillarCReplicationTests
{
    [Fact]
    public void MountCombat_character_fields_round_trip_and_cost_zero_delta_bytes_when_unchanged()
    {
        var tables = new WireTables();
        var id = new CharacterId(7, 1);

        var baseline = new CharacterSnapshot { Id = id, Name = "Hero", Position = new Vector3(10, 0, 20) };
        var encoded0 = CharSetEncoder.Encode(PublicUnits.Table, tables, [baseline]);
        var encoded0Again = CharSetEncoder.Encode(PublicUnits.Table, tables, [baseline.Copy()]);
        Assert.Empty(CharSetCodec.WriteDelta(encoded0, encoded0Again));

        var active = baseline.Copy();
        active.UpperBodyTechniques = true;
        active.StretchedWindupTicks = 18;
        active.SwingWindupFactor = 0.425f;
        active.TransientSpeechPreview = new SpeechPreview("Hold the flank...", new CharacterId(8, 1));

        var encoded1 = CharSetEncoder.Encode(PublicUnits.Table, tables, [active]);
        var encoded1Again = CharSetEncoder.Encode(PublicUnits.Table, tables, [active.Copy()]);
        Assert.Empty(CharSetCodec.WriteDelta(encoded1, encoded1Again));

        var decoded = new Dictionary<CharacterId, CharacterSnapshot>();
        var reader = new WireReader();
        reader.Reset(CharSetCodec.WriteKeyframe(encoded0));
        CharSetCodec.Apply(reader, PublicUnits.Table, tables, decoded);
        Assert.False(decoded[id].UpperBodyTechniques);
        Assert.Equal((ushort)0, decoded[id].StretchedWindupTicks);
        Assert.Equal(1f, decoded[id].SwingWindupFactor);
        Assert.Null(decoded[id].TransientSpeechPreview);

        reader.Reset(CharSetCodec.WriteDelta(encoded0, encoded1));
        CharSetCodec.Apply(reader, PublicUnits.Table, tables, decoded);
        Assert.True(decoded[id].UpperBodyTechniques);
        Assert.Equal((ushort)18, decoded[id].StretchedWindupTicks);
        Assert.Equal(0.425f, decoded[id].SwingWindupFactor);
        Assert.Equal(new SpeechPreview("Hold the flank...", new CharacterId(8, 1)), decoded[id].TransientSpeechPreview);

        // Clearing back to default round-trips cleanly.
        reader.Reset(CharSetCodec.WriteDelta(encoded1, encoded0Again));
        CharSetCodec.Apply(reader, PublicUnits.Table, tables, decoded);
        Assert.False(decoded[id].UpperBodyTechniques);
        Assert.Equal((ushort)0, decoded[id].StretchedWindupTicks);
        Assert.Equal(1f, decoded[id].SwingWindupFactor);
        Assert.Null(decoded[id].TransientSpeechPreview);
    }

    [Fact]
    public void ModClientInput_wire_codec_and_CommandGate_enforce_identifier_payload_and_seat_ownership_limits()
    {
        using var scene = new ReplicaScene();
        var wire = new CommandWire();
        var gate = new CommandGate(wire);

        var ownActor = scene.Sneaker;
        var rivalActor = scene.Looker;

        // 1. Valid owned actor command round-trips on wire key 6002 and stamps Seat + Tick.
        Assert.Equal(6002, CommandWire.EntryOf(typeof(ModClientInput))!.Key);
        var payload = Encoding.UTF8.GetBytes("{\"choice\":2}");
        var cmd = new ModClientInput("worldcontinuity", "dialogue.reply", ownActor, payload) { Tick = scene.World.Tick };
        using var writer = new WireWriter();
        wire.Encode(writer, cmd);
        byte[] raw = writer.ToArray();

        var checkKeyReader = new WireReader();
        checkKeyReader.Reset(raw);
        Assert.Equal(6002UL, checkKeyReader.ReadVarUInt());

        var reader = new WireReader();
        reader.Reset(raw);
        Assert.True(wire.TryDecode(reader, scene.First.Id, out var decoded, out _));
        Assert.Equal(CommandVerdict.Accepted, gate.Admit(scene.World, decoded!, admin: false, out var accepted));
        var typed = Assert.IsType<ModClientInput>(accepted);
        Assert.Equal("worldcontinuity", typed.ModId);
        Assert.Equal("dialogue.reply", typed.Action);
        Assert.Equal(ownActor, typed.Actor);
        Assert.Equal(payload, typed.PayloadBytes);
        Assert.Equal(scene.First.Id, typed.Seat);

        // 2. UI-only command (CharacterId.None) is permitted for any seated player.
        writer.Reset();
        wire.Encode(writer, new ModClientInput("worldcontinuity", "panel.open", CharacterId.None, [1, 2, 3]) { Tick = scene.World.Tick });
        reader.Reset(writer.ToArray());
        Assert.True(wire.TryDecode(reader, scene.First.Id, out var decodedUi, out _));
        Assert.Equal(CommandVerdict.Accepted, gate.Admit(scene.World, decodedUi!, admin: false, out var uiCmd));
        Assert.Equal(CharacterId.None, Assert.IsType<ModClientInput>(uiCmd).Actor);

        // 3. Ordering another clan's character is strictly rejected by CommandGate!
        writer.Reset();
        wire.Encode(writer, new ModClientInput("worldcontinuity", "dialogue.reply", rivalActor, payload) { Tick = scene.World.Tick });
        reader.Reset(writer.ToArray());
        Assert.True(wire.TryDecode(reader, scene.First.Id, out var decodedRival, out _));
        Assert.Equal(CommandVerdict.Refused, gate.Admit(scene.World, decodedRival!, admin: false, out _));

        // 4. Oversized identifier (>48 chars), invalid ASCII characters, and oversized payload (>1024 bytes) are rejected by CommandGuards too.
        var badIdCmd = new ModClientInput(new string('a', 49), "act", CharacterId.None, []) { Tick = scene.World.Tick, Seat = scene.First.Id };
        var badCharCmd = new ModClientInput("bad space", "act", CharacterId.None, []) { Tick = scene.World.Tick, Seat = scene.First.Id };
        var badPayloadCmd = new ModClientInput("worldcontinuity", "act", CharacterId.None, new byte[1025]) { Tick = scene.World.Tick, Seat = scene.First.Id };
        Assert.False(badIdCmd.IsValidShape());
        Assert.False(badCharCmd.IsValidShape());
        Assert.False(badPayloadCmd.IsValidShape());
        Assert.Equal(CommandVerdict.Refused, gate.Admit(scene.World, badIdCmd, admin: false, out _));
        Assert.Equal(CommandVerdict.Refused, gate.Admit(scene.World, badCharCmd, admin: false, out _));
        Assert.Equal(CommandVerdict.Refused, gate.Admit(scene.World, badPayloadCmd, admin: false, out _));
    }

    [Fact]
    public void Per_seat_PlayerModViews_and_SpeechPreviews_isolate_recipients_and_send_zero_delta_bytes_when_unchanged()
    {
        using var scene = new ReplicaScene();
        var seatA = scene.First;
        var seatB = scene.Second;
        var speaker = scene.Sneaker;

        // Join a 3rd seat with an explicit verified PlayerId so all three addressing modes (int SeatId, MemberKey "#2", and PlayerId) are verified!
        scene.World.Commands.Enqueue(new SeatJoinCommand("third-clan", "Third", "Test start")
        {
            PlayerId = "ed25519:player-c",
            Tick = scene.World.Tick,
        });
        scene.World.RunTicks(1);
        var seatC = scene.World.Players.Seats[^1];

        scene.World.ModViews.Publish(seatA.Id, "worldcontinuity.hud", "Seat A secret ledger");
        scene.World.ModViews.Publish(seatB.MemberKey, "worldcontinuity.hud", "Seat B private prompt");
        scene.World.ModViews.Publish("ed25519:player-c", "worldcontinuity.hud", "Seat C identity view");
        scene.World.SetSpeechPreview(speaker, CharacterId.None, "Private streaming whisper...", seatA.Id, TestContext.Current.CancellationToken);

        var send1 = scene.Tick();
        var decA = new StreamDecoder();
        var decB = new StreamDecoder();
        var decC = new StreamDecoder();
        decA.Seat(send1.SeatKeyframe(seatA.Id), keyframe: true);
        decB.Seat(send1.SeatKeyframe(seatB.Id), keyframe: true);
        decC.Seat(send1.SeatKeyframe(seatC.Id), keyframe: true);

        var modViewsMember = WorldMembers.Seat.Single(m => m.Name == nameof(WorldSnapshot.ModViews));
        var previewsMember = WorldMembers.Seat.Single(m => m.Name == nameof(WorldSnapshot.SpeechPreviews));

        var viewsA = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(decA.Values[modViewsMember.Index]);
        var viewsB = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(decB.Values[modViewsMember.Index]);
        var viewsC = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(decC.Values[modViewsMember.Index]);
        Assert.Equal("Seat A secret ledger", viewsA["worldcontinuity.hud"]);
        Assert.Equal("Seat B private prompt", viewsB["worldcontinuity.hud"]);
        Assert.Equal("Seat C identity view", viewsC["worldcontinuity.hud"]);
        Assert.DoesNotContain("Seat B", viewsA["worldcontinuity.hud"]);
        Assert.DoesNotContain("Seat C", viewsB["worldcontinuity.hud"]);

        var prevA = Assert.IsAssignableFrom<IReadOnlyDictionary<CharacterId, SpeechPreview>>(decA.Values[previewsMember.Index]);
        var prevB = Assert.IsAssignableFrom<IReadOnlyDictionary<CharacterId, SpeechPreview>>(decB.Values[previewsMember.Index]);
        Assert.True(prevA.ContainsKey(speaker));
        Assert.Empty(prevB);

        // Next tick with no changes to ModViews or SpeechPreviews produces an EMPTY per-seat delta (0 bytes!) when seat state is quiet.
        var send2 = scene.Tick();
        if (!send2.Seat(seatA.Id).IsEmpty) decA.Seat(send2.Seat(seatA.Id), keyframe: false);
        var send3 = scene.Tick();
        Assert.True(send3.Seat(seatA.Id).IsEmpty, "unchanged per-seat ModViews & SpeechPreviews must emit 0 delta bytes");
        Assert.True(send3.Seat(seatC.Id).IsEmpty, "unchanged PlayerId-keyed ModViews must emit 0 delta bytes");
    }

    [Fact]
    public void Authority_ModVisuals_and_anchored_loose_mod_audio_replicate_cleanly()
    {
        using var scene = new ReplicaScene();
        var hero = scene.Sneaker;

        // Retained trail, glow, kept effect, and audio modulation replicate on Global snapshot and cost 0 bytes when unchanged.
        Assert.True(scene.World.ModVisuals.Play(scene.World, "mountcombat", "fx_dust", "DustBurst", EffectAnchor.Bone(hero, "Bip01 R Hand"),
            new Vector3(1f, 0.8f, 0.4f), 4f, kept: true));
        Assert.True(scene.World.ModVisuals.KeepTrail(scene.World, "mountcombat", EffectAnchor.Weapon(hero),
            new TrailStyle { Span = 8.5f, Width = 1.5f, Seconds = 0.25f }, 3f));
        Assert.True(scene.World.ModVisuals.Glow(scene.World, "mountcombat", GlowTarget.Weapon(hero), new Vector3(1f, 0.5f, 0.2f), 3f, 1.5f));
        scene.World.ModVisuals.SetAudio(scene.World, "mountcombat", new AudioModulation(0.85f, 0.5f, 1.1f, AffectMusic: true));

        var send1 = scene.Tick();
        var globalDec = new StreamDecoder();
        globalDec.Global(send1.GlobalKeyframe());

        var effectsMember = SpatialMembers.Global.Single(m => m.Name == nameof(WorldSnapshot.ModEffects));
        var trailsMember = SpatialMembers.Global.Single(m => m.Name == nameof(WorldSnapshot.ModTrails));
        var glowsMember = SpatialMembers.Global.Single(m => m.Name == nameof(WorldSnapshot.ModGlows));
        var audioMember = SpatialMembers.Global.Single(m => m.Name == nameof(WorldSnapshot.ModAudio));

        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ModEffectView>>(globalDec.Values[effectsMember.Index]));
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ModTrailView>>(globalDec.Values[trailsMember.Index]));
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ModGlowView>>(globalDec.Values[glowsMember.Index]));
        Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<ModAudioView>>(globalDec.Values[audioMember.Index]));

        // One-shot particle burst + anchored loose WAV sound event encode & decode through WorldEventEncoder/Decoder.
        var burst = new ModEffectView(99, "mountcombat", "fx_spark", "SparkSystem", EffectAnchor.At(new Vector3(12, 3, 45)),
            new Vector3(1, 1, 1), 1.0, 2.0, Kept: false);
        var burstEvent = new ModVisualWorldEvent(scene.World.Tick, new Vector3(12, 3, 45), burst);
        var soundStruct = new SoundEvent(SoundKind.Posted, hero, CharacterId.None, new Vector3(12, 3, 45))
        {
            Posted = new PostedSound("audio/clash.wav")
            {
                ModId = "mountcombat",
                Volume = 1.25f,
                Anchor = EffectAnchor.Weapon(hero),
            },
        };
        var soundEvent = new SoundWorldEvent(scene.World.Tick, EventAudience.Public, new Vector3(12, 3, 45), in soundStruct, handleId: 7);

        var fakeAssets = new StubSoundAssets("mountcombat/audio/clash.wav", "/client/mods/MyMod/audio/clash.wav");
        var eventSend = new WorldEventSend(scene.World.Tick, [burstEvent, soundEvent], fakeAssets);
        var viewer = EventViewer.Around(
            WorldLayout.ZoneOf(12f, 45f),
            scene.First.Faction.Index,
            scene.First.Id,
            EventStreams.Sounds | EventStreams.Notices);
        ReadOnlyMemory<byte> segment = eventSend.Segment(viewer);
        Assert.False(segment.IsEmpty);

        var decodedEvents = new WorldEventDecoder(fakeAssets).Decode(segment);
        Assert.Equal(2, decodedEvents.Count);
        var decodedBurst = Assert.IsType<ModVisualWorldEvent>(decodedEvents[0]);
        Assert.Equal("SparkSystem", decodedBurst.Effect.System);
        var decodedSound = Assert.IsType<SoundWorldEvent>(decodedEvents[1]);
        Assert.Equal("/client/mods/MyMod/audio/clash.wav", decodedSound.Sound.Posted!.Event);
        Assert.Equal(1.25f, decodedSound.Sound.Posted.Volume);
        Assert.Equal(EffectAnchor.Weapon(hero), decodedSound.Sound.Posted.Anchor);
    }

    [Fact]
    public async Task ServerOnly_mods_and_DirectModShare_sync_into_isolated_session_without_touching_local_mods()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "pillar_c_modsync_" + Guid.NewGuid().ToString("N"));
        string serverInstallDir = Path.Combine(tempRoot, "server_kenshi");
        string clientInstallDir = Path.Combine(tempRoot, "client_kenshi");
        string clientDataDir = Path.Combine(tempRoot, "client_data");
        string previousDataRoot = DataFolder.Root;

        try
        {
            Directory.CreateDirectory(Path.Combine(serverInstallDir, "data"));
            Directory.CreateDirectory(Path.Combine(serverInstallDir, "mods", "SharedPrivateMod", "textures"));
            Directory.CreateDirectory(Path.Combine(serverInstallDir, "mods", "PureServerDmMod"));
            Directory.CreateDirectory(Path.Combine(clientInstallDir, "data"));
            Directory.CreateDirectory(Path.Combine(clientInstallDir, "mods", "PlayerLocalMod"));
            Directory.CreateDirectory(clientDataDir);

            File.WriteAllBytes(Path.Combine(serverInstallDir, "data", "gamedata.base"), [0]);
            File.WriteAllBytes(Path.Combine(clientInstallDir, "data", "gamedata.base"), [0]);

            File.WriteAllText(Path.Combine(serverInstallDir, "data", "mods.cfg"), "SharedPrivateMod.mod\nPureServerDmMod.mod\n");
            File.WriteAllBytes(Path.Combine(serverInstallDir, "mods", "SharedPrivateMod", "SharedPrivateMod.mod"), [1, 2, 3, 4, 5, 6, 7, 8]);
            File.WriteAllText(Path.Combine(serverInstallDir, "mods", "SharedPrivateMod", "textures", "banner.dds"), "DDS_PAYLOAD_" + new string('X', 2048));
            File.WriteAllText(Path.Combine(serverInstallDir, "mods", "SharedPrivateMod", "meitou.json"),
                """{"id":"shared.private","apiVersion":1,"assemblies":["SharedPrivate.dll"],"entry":"Shared.Entry"}""");
            File.WriteAllBytes(Path.Combine(serverInstallDir, "mods", "SharedPrivateMod", "SharedPrivate.dll"), [0x4D, 0x5A, 0x90, 0x00]);

            // Pure server-only code mod (0-byte stub .mod, no FCS records, "serverOnly": true)
            File.WriteAllBytes(Path.Combine(serverInstallDir, "mods", "PureServerDmMod", "PureServerDmMod.mod"), []);
            File.WriteAllText(Path.Combine(serverInstallDir, "mods", "PureServerDmMod", "meitou.json"),
                """{"id":"server.dm","apiVersion":1,"serverOnly":true,"assemblies":["ServerDm.dll"],"entry":"Dm.Entry"}""");
            File.WriteAllBytes(Path.Combine(serverInstallDir, "mods", "PureServerDmMod", "ServerDm.dll"), [0x4D, 0x5A, 0x01, 0x02]);

            // Client has its own mods.cfg and local mod that MUST NOT be touched!
            string clientModsCfg = Path.Combine(clientInstallDir, "data", "mods.cfg");
            File.WriteAllText(clientModsCfg, "PlayerLocalMod.mod\n");
            File.WriteAllBytes(Path.Combine(clientInstallDir, "mods", "PlayerLocalMod", "PlayerLocalMod.mod"), [9, 9, 9]);

            var serverInstall = GameInstall.Open(serverInstallDir);
            var clientInstall = GameInstall.Open(clientInstallDir);
            DataFolder.Use(clientDataDir);

            // 1. ModParityBuilder omits PureServerDmMod ("serverOnly": true) while keeping SharedPrivateMod!
            var parity = ModParityBuilder.Build(
                serverInstall,
                ["SharedPrivateMod.mod", "PureServerDmMod.mod"],
                codeEdits: [],
                engine: "v0.33.0 test",
                config: new Dictionary<string, string>());
            Assert.Contains(parity.ModFiles, m => m.Name == "SharedPrivateMod");
            Assert.DoesNotContain(parity.ModFiles, m => m.Name == "PureServerDmMod");

            // 2. Package SharedPrivateMod via ServerModPackage and serve over a live loopback TCP listener to DirectModTcpClient!
            var pkg = ServerModPackage.Build(serverInstall, parity.Hash, [.. parity.ModFiles.Select(m => m.Name)]);
            Assert.True(pkg.Catalog.Available);
            Assert.Single(pkg.Catalog.Mods);
            Assert.Equal("SharedPrivateMod", pkg.Catalog.Mods[0].Name);
            Assert.True(pkg.Catalog.Mods[0].HasCode);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var token = cts.Token;
            var serverLoop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    TcpClient accepted;
                    try { accepted = await listener.AcceptTcpClientAsync(token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        using (accepted)
                        {
                            var stream = accepted.GetStream();
                            byte[] hdr = new byte[4];
                            while (true)
                            {
                                int got = await stream.ReadAsync(hdr.AsMemory(0, 4), token);
                                if (got == 0) break;
                                if (got < 4) await stream.ReadExactlyAsync(hdr.AsMemory(got, 4 - got), token);
                                int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(hdr);
                                byte[] msg = new byte[len];
                                await stream.ReadExactlyAsync(msg, token);
                                byte[] reply = msg[0] == DirectModWire.ClientQueryTag
                                    ? pkg.EncodedCatalog.ToArray()
                                    : DirectModWire.TryReadFileRequest(msg, out var req)
                                        ? pkg.ReadChunkMessage(req)
                                        : [];
                                byte[] outHdr = new byte[4];
                                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(outHdr, reply.Length);
                                await stream.WriteAsync(outHdr, token);
                                await stream.WriteAsync(reply, token);
                            }
                        }
                    }, token);
                }
            }, token);

            var queried = await DirectModTcpClient.QueryCatalogAsync("127.0.0.1", port, token);
            Assert.True(queried.Available);
            Assert.Equal(parity.Hash, queried.ManifestHash);

            // Explicit code-mod DLL trust tracking
            string codeDigest = TrustedServerModSets.ComputeCodeDigest(queried);
            Assert.NotEmpty(codeDigest);
            Assert.False(TrustedServerModSets.IsTrusted("127.0.0.1:" + port, queried.ManifestHash, codeDigest));
            TrustedServerModSets.RememberTrust("127.0.0.1:" + port, queried.ManifestHash, codeDigest, ["SharedPrivateMod"]);
            Assert.True(TrustedServerModSets.IsTrusted("127.0.0.1:" + port, queried.ManifestHash, codeDigest));

            var prepared1 = await DirectModTcpClient.SyncSessionAsync(clientInstall, "127.0.0.1", port, queried, cancellationToken: token);
            Assert.Equal(1, prepared1.DownloadedMods);
            Assert.Equal(0, prepared1.ReusedMods);
            Assert.True(File.Exists(Path.Combine(prepared1.SessionModsDirectory, "SharedPrivateMod", "SharedPrivate.dll")));

            // Second sync reuses the SHA-256 verified library version with 0 network downloads!
            var prepared2 = await DirectModTcpClient.SyncSessionAsync(clientInstall, "127.0.0.1", port, queried, cancellationToken: token);
            Assert.Equal(0, prepared2.DownloadedMods);
            Assert.Equal(1, prepared2.ReusedMods);

            // Player's own data/mods.cfg and local mods/ folder are 100% untouched!
            Assert.Equal("PlayerLocalMod.mod\n", File.ReadAllText(clientModsCfg));
            Assert.False(Directory.Exists(Path.Combine(clientInstallDir, "mods", "SharedPrivateMod")));

            cts.Cancel();
            listener.Stop();
            try { await serverLoop; } catch { }
        }
        finally
        {
            DataFolder.ClearSessionModsDirectory();
            DataFolder.Use(previousDataRoot);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ServerConfigFile_XP_options_and_ServerDmSettings_live_persistence_and_WorldRules_broadcast_work()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "pillar_c_dm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. ServerConfigFile + GameOptions.Split round-trip for all new CLI & camelCase JSON keys.
            string cfgPath = Path.Combine(tempDir, "meitou.server.json");
            File.WriteAllText(cfgPath, """
            {
                "listen": 27800,
                "squadXp": 2.5,
                "othersXp": 1.25,
                "squadSkillXp": "strength=4,attack=3.5",
                "shareMods": false,
                "serverOnlyMods": ["server.dm", "WorldContinuityServer"]
            }
            """);

            var fileArgs = ServerConfigFile.ReadFile(cfgPath, given: []);
            var (opts, _) = GameOptions.Split(["--server", .. fileArgs]);
            Assert.Equal(2.5f, opts.SquadXp);
            Assert.Equal(1.25f, opts.OthersXp);
            Assert.NotNull(opts.SquadSkillXp);
            Assert.Equal(4f, opts.SquadSkillXp!["strength"]);
            Assert.Equal(3.5f, opts.SquadSkillXp["attack"]);
            Assert.False(opts.ShareMods);
            Assert.Contains("server.dm", opts.ServerOnlyMods);
            Assert.Contains("WorldContinuityServer", opts.ServerOnlyMods);

            // 2. ServerDmSettings live update, persistence to mod-settings.json, and HostAnswers / WorldRules replication!
            string dmFile = Path.Combine(tempDir, "mod-settings.json");
            var dm = new ServerDmSettings(dmFile);
            var target = new SampleModSettings();
            var group = new ModSettingsGroup("worldcontinuity", "World Continuity", target);

            using var scene = new ReplicaScene();
            dm.Refresh([group], [], opts.ServerOnlyMods, scene.World);
            Assert.Single(scene.World.ServerModSettings);

            var res = dm.TrySet([group], [], opts.ServerOnlyMods, scene.World, "worldcontinuity", nameof(SampleModSettings.MaxTokens), "512", "admin",
                out string msg);
            Assert.Equal(HostResult.Ok, res);
            Assert.Equal(512, target.MaxTokens);
            Assert.Contains("512", msg);
            Assert.True(File.Exists(dmFile));

            // Reloading ServerDmSettings from disk restores persisted value!
            var dmReloaded = new ServerDmSettings(dmFile);
            Assert.Equal("512", dmReloaded.SavedFor("worldcontinuity")![nameof(SampleModSettings.MaxTokens)]);

            // HostAnswers wire round-trip
            using var writer = new WireWriter();
            HostAnswers.WriteModSettings(writer, scene.World.ServerModSettings);
            var reader = new WireReader();
            reader.Reset(writer.ToArray());
            var decodedGroups = HostAnswers.ReadModSettings(reader);
            Assert.Single(decodedGroups);
            Assert.Equal("512", decodedGroups[0].Entries.Single(e => e.Key == nameof(SampleModSettings.MaxTokens)).Value);

            // WorldRules replication round-trip on next tick
            var send = scene.Tick();
            var globalDec = new StreamDecoder();
            globalDec.Global(send.GlobalKeyframe());
            var rulesMember = SpatialMembers.Global.Single(m => m.Name == nameof(WorldSnapshot.Rules));
            var decodedRules = Assert.IsType<WorldRules>(globalDec.Values[rulesMember.Index]);
            Assert.Single(decodedRules.ModSettings);
            Assert.Equal("512", decodedRules.ModSettings[0].Entries.Single(e => e.Key == nameof(SampleModSettings.MaxTokens)).Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    sealed class SampleModSettings
    {
        [Setting("Enable AI", Hint = "Master switch")]
        public bool Enabled { get; set; } = true;

        [Setting("Max tokens", Min = 64, Max = 2048, Step = 64)]
        public int MaxTokens { get; set; } = 256;
    }

    sealed class StubSoundAssets(string wireId, string clientPath) : IModSoundAssets
    {
        public string? IdOf(string path) => wireId;

        public string? PathOf(string id) => id == wireId ? clientPath : null;
    }
}
