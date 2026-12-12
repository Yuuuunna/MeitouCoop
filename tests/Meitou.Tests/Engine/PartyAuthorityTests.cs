using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Game.Ui;
using Meitou.Networking;
using Meitou.Networking.VNext;
using Meitou.Simulation;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Perception;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using Meitou.Tests.Bodies;
using Meitou.Tests.Combat;
using Meitou.Tests.Simulation;
using SimWorld = Meitou.Simulation.World;

namespace Meitou.Tests.Engine;

/// <summary>
/// Exercises cross-faction parties through the authority, checkpoints and recipient wire views.
/// </summary>
public sealed class PartyAuthorityTests
{
    /// <summary>
    /// Offers are explicit, and only the leader can remove members or pass leadership.
    /// </summary>
    [Fact]
    public async Task InvitationsLeadershipAndDissolution()
    {
        using var s = new Scene();
        var (a, b, c) = (s.Players[0], s.Players[1], s.Players[2]);
        await s.Send(a, PartyAction.Invite, b);
        Assert.Equal(b.Player, Assert.Single(s.Party(a).OutgoingInvites));
        Assert.Equal(a.Player, Assert.Single(s.Party(b).IncomingInvites));
        Assert.Empty(s.Party(c).IncomingInvites);
        await s.Send(b, PartyAction.Decline, a);
        await s.Send(b, PartyAction.Accept, a);
        Assert.Empty(s.Party(a).OutgoingInvites);
        Assert.Empty(s.Party(b).Members);

        await s.Join(a, b);
        await s.Send(b, PartyAction.Kick, a);
        await s.Send(b, PartyAction.Invite, c);
        Assert.Empty(s.Party(c).IncomingInvites);
        Assert.Equal([a.Player, b.Player], s.Party(a).Members);
        await s.Join(a, c);
        await s.Send(a, PartyAction.Promote, c);
        Assert.Equal([c.Player, a.Player, b.Player], s.Party(a).Members);
        await s.Send(c, PartyAction.Leave);
        Assert.Equal([a.Player, b.Player], s.Party(a).Members);
        await s.Send(a, PartyAction.Kick, b);
        Assert.Empty(s.Party(a).Members);
        Assert.Empty(s.Party(b).Members);

        await s.Send(a, PartyAction.Invite, c);
        await s.Send(c, PartyAction.Invite, a);
        Assert.Equal([a.Player, c.Player], s.Party(c).Members);
        await s.Send(c, PartyAction.Leave);
        Assert.Empty(s.Party(a).Members);
    }

    /// <summary>
    /// Pending offers are bounded, disconnect clears them from both sides, and the established roster survives.
    /// </summary>
    [Fact]
    public async Task OfferLimitAndDisconnect()
    {
        using var s = new Scene(18);
        var leader = s.Players[0];
        foreach (var target in s.Players.Skip(1)) await s.Send(leader, PartyAction.Invite, target);

        Assert.Equal(16, s.Party(leader).OutgoingInvites.Count);
        Assert.Empty(s.Party(s.Players[^1]).IncomingInvites);
        await s.Send(s.Players[1], PartyAction.Accept, leader);
        s.World.ReleasePlayerConnection(s.Players[2]);
        Assert.DoesNotContain(s.Players[2].Player, s.Party(leader).OutgoingInvites);
        s.World.ReleasePlayerConnection(leader);
        var party = s.Party(s.Players[1]);
        Assert.Equal([leader.Player, s.Players[1].Player], party.Members);
        Assert.False(party.Players.Single(p => p.Id == leader.Player).Online);
        Assert.Empty(s.Party(s.Players[3]).IncomingInvites);
    }

    /// <summary>
    /// Parties stop growing at thirty-two members, drop remaining offers once full, and reject oversized wire rosters.
    /// </summary>
    [Fact]
    public async Task MemberCapRejectsExtraInvitesAndWirePayloads()
    {
        using var s = new Scene(WorldParties.MaxMembers + 1);
        var leader = s.Players[0];
        var extra = s.Players[^1];
        for (int i = 1; i < WorldParties.MaxMembers - 1; i++) await s.Join(leader, s.Players[i]);
        await s.Send(leader, PartyAction.Invite, extra);
        await s.Join(leader, s.Players[WorldParties.MaxMembers - 1]);

        var full = s.View(leader);
        Assert.Equal(WorldParties.MaxMembers, full.Snapshot.Party!.Members.Count);
        Assert.Empty(full.Snapshot.Party.OutgoingInvites);
        Assert.Empty(s.Party(extra).IncomingInvites);

        await s.Send(extra, PartyAction.Accept, leader);
        await s.Send(leader, PartyAction.Invite, extra);
        Assert.Equal(WorldParties.MaxMembers, s.Party(leader).Members.Count);
        Assert.Empty(s.Party(leader).OutgoingInvites);
        Assert.Empty(s.Party(extra).Members);

        var oversized = full.Snapshot.Party with { Members = [.. full.Snapshot.Party.Members, extra.Player] };
        Assert.Throws<InvalidDataException>(() =>
            new WorldViewCodec(s.Data.Db).Encode(full with { Snapshot = full.Snapshot with { Party = oversized } }));
    }

    /// <summary>
    /// Paused and running ticks both take attributed party commands.
    /// </summary>
    [Fact]
    public void BothInputPhasesRoutePartyCommands()
    {
        using var s = new Scene(2);
        var (a, b) = (s.Players[0], s.Players[1]);
        s.World.Commands.Enqueue(a.Player, new PartyCommand(PartyAction.Invite, b.Player) { Tick = 0 });
        s.World.ApplyPausedInterfaceCommands();
        Assert.Equal(a.Player, Assert.Single(s.Party(b).IncomingInvites));
        s.World.Commands.Enqueue(b.Player, new PartyCommand(PartyAction.Accept, a.Player) { Tick = 0 });
        s.World.RunTick();
        Assert.Equal([a.Player, b.Player], s.Party(b).Members);
    }

    /// <summary>
    /// An ally can receive aid without becoming an enemy or generating assault, and loot still belongs to its owner.
    /// </summary>
    [Fact]
    public async Task FriendshipPerceptionAndCrimeKeepFactionPropertySeparate()
    {
        using var s = new Scene(2);
        var (a, b) = (s.Roles[0], s.Roles[1]);
        var (ac, bc) = (s.World.Characters.Cold(a.Slot)!, s.World.Characters.Cold(b.Slot)!);
        s.Data.Relations.Set(ac.Faction, bc.Faction, -80);
        Assert.False(s.Dialogue.RegardsFriendly(s.World, a, ac, b, bc));
        Assert.True(CharacterFacts.RegardsEnemy(s.World, null, s.Data.Relations, a.Slot, ac, b.Slot, bc));

        await s.Join(s.Players[0], s.Players[1]);
        Assert.True(s.Dialogue.RegardsFriendly(s.World, a, ac, b, bc));
        Assert.False(CharacterFacts.RegardsEnemy(s.World, null, s.Data.Relations, a.Slot, ac, b.Slot, bc));
        s.World.RunTicks(30);
        var sensed = Assert.Single(s.Aggro.SensesOf(a.Slot)!.Entries, e => e.Target == b.Slot);
        Assert.True(sensed.Tags.HasFlag(SenseTag.Ally));
        Assert.False(sensed.Tags.HasFlag(SenseTag.Enemy));

        s.Crime.Assault(s.World, a.Slot, b.Slot, victimFighting: false, markOrdered: true);
        Assert.Null(ac.Pending);
        Assert.False(ac.Ordered);
        Assert.True(CrimeSystem.MarksTheft(s.World, ac, bc));
        s.Crime.Loot(s.World, a.Slot, b.Slot);
        Assert.Equal(CrimeCode.Looting, ac.Pending?.Code);
        Assert.False(s.View(s.Players[0]).Snapshot.Characters.Single(c => c.Id == b).HostileToPlayer);
    }

    /// <summary>
    /// Only teammate roles enter expanded observation, and their distant positions stay quantized between samples.
    /// </summary>
    [Fact]
    public async Task NeighborhoodAndDistanceExpandOnlyTeammateVisibility()
    {
        using var s = new Scene(2);
        var (a, b) = (s.Players[0], s.Players[1]);
        var teammate = s.Roles[1];
        var edge = new Vector3(9215, 300, 9215);
        s.World.Characters.Place(teammate.Slot, edge, 0);
        var npc = s.World.Characters.Spawn(new CharacterHot { Position = edge }, new CharacterCold { Faction = 0 }, 0);
        Assert.DoesNotContain(s.View(a).Snapshot.Characters, c => c.Id == teammate);

        await s.Join(a, b);
        var seen = s.View(a);
        Assert.DoesNotContain(seen.Snapshot.Characters, c => c.Id == npc);
        var ally = Assert.Single(seen.Snapshot.Characters, c => c.Id == teammate);
        Assert.False(ally.IsPlayer);
        Assert.Null(ally.ItemGrid);
        Assert.Equal(b.Player, ally.Controller);
        Assert.Equal(teammate, Assert.Single(seen.Snapshot.Party!.Markers).Character);
        var filtered = s.View(a, new([WorldLayout.ZoneOf(1, 1)]));
        Assert.DoesNotContain(filtered.Snapshot.Characters, c => c.Id == teammate);
        Assert.Equal(CharacterId.None, Assert.Single(filtered.Snapshot.Party!.Markers).Character);

        s.World.Characters.Place(teammate.Slot, new(9500, 300, 1), 0);
        Assert.Contains(s.View(a).Snapshot.Characters, c => c.Id == teammate);
        s.World.Characters.Place(teammate.Slot, new(50000.4f, 300, 40000.6f), 0);
        var cached = Assert.Single(s.Party(a).Markers);
        Assert.Equal(CharacterId.None, cached.Character);
        Assert.Equal(new Vector2(edge.X, edge.Z), cached.Position);

        s.NextSample();
        Assert.Equal(new Vector2(50000, 40001), Assert.Single(s.Party(a).Markers).Position);
    }

    /// <summary>
    /// A stationary patient changes only the medical signal. The same live replica must receive both escalations and recovery.
    /// </summary>
    [Fact]
    public async Task RemoteDistressChangesAndRecoveryReachTheSameReplica()
    {
        using var s = new Scene(2);
        var (a, b) = (s.Players[0], s.Players[1]);
        var patient = s.Roles[1];
        s.World.Characters.Place(patient.Slot, new(50000, 300, 40000), 0);
        await s.Join(a, b);
        var medical = s.World.Characters.Cold(patient.Slot)!.Medical!;
        var head = medical.Parts[BodyFixtures.HeadIx];
        var codec = new WorldViewCodec(s.Data.Db);
        var publisher = new GameStatePublisher(codec, id => (ulong)id.Slot + 1, 11, 22);
        var replica = new GameStateReplica(codec, 11, 22);

        Check(PartyDistress.None);
        medical.KnockOut(1000);
        Assert.Equal(PartyDistress.None, Assert.Single(s.Party(a).Markers).Distress);
        s.NextSample();
        Check(PartyDistress.Unconscious);
        head.Flesh = -10;
        s.NextSample();
        Check(PartyDistress.Critical);
        head.Flesh = head.MaxHp;
        Assert.True(medical.WakeUp());
        s.NextSample();
        Check(PartyDistress.None);

        void Check(PartyDistress expected)
        {
            var view = WithoutAnimations(s.View(a));
            Assert.DoesNotContain(view.Snapshot.Characters, c => c.Id == patient);
            var marker = Assert.Single(codec.Decode(codec.Encode(view)).Snapshot.Party!.Markers);
            Assert.Equal(expected, marker.Distress);
            Assert.Equal(CharacterId.None, marker.Character);
            var publication = publisher.Capture(view);
            Assert.Contains((ushort)1084, publication.ComponentBytes.Keys);
            foreach (var frame in publication.Frames) replica.Apply(frame);
            Assert.Equal(marker, Assert.Single(replica.View!.Snapshot.Party!.Markers));
        }
    }

    /// <summary>
    /// A dead patient disappears from rescue navigation without removing other patients or the owner's membership.
    /// </summary>
    [Fact]
    public async Task DeathRemovesOnlyTheAffectedReport()
    {
        using var s = new Scene();
        var (a, b, c) = (s.Players[0], s.Players[1], s.Players[2]);
        await s.Join(a, b);
        await s.Join(a, c);
        var patient = s.World.Characters.Cold(s.Roles[1].Slot)!.Medical!;
        patient.KnockOut(1000);
        s.World.Characters.Cold(s.Roles[2].Slot)!.Medical!.KnockOut(1000);
        var strip = new PartyRescue();
        strip.Refresh(s.Party(a).Markers);
        Assert.Equal(2, strip.Count);
        Assert.Equal(b.Player, strip.Current.Owner);

        patient.Kill();
        s.NextSample();
        var party = s.Party(a);
        Assert.Contains(b.Player, party.Members);
        Assert.Equal(c.Player, Assert.Single(party.Markers).Owner);
        strip.Refresh(party.Markers);
        Assert.Equal(1, strip.Count);
        Assert.Equal(c.Player, strip.Current.Owner);
    }

    /// <summary>
    /// A populated sampling cache cannot leak an alert to outsiders or keep publishing it after a membership change.
    /// </summary>
    [Theory]
    [InlineData(PartyAction.Leave)]
    [InlineData(PartyAction.Kick)]
    public async Task DistressIsPrivateAndRevokedInTheSameTick(PartyAction action)
    {
        using var s = new Scene(4);
        var (a, b, c, outsider) = (s.Players[0], s.Players[1], s.Players[2], s.Players[3]);
        await s.Join(a, b);
        await s.Join(a, c);
        var patient = s.World.Characters.Cold(s.Roles[1].Slot)!;
        patient.Medical!.KnockOut(1000);
        Assert.Contains(s.Party(a).Markers, m => m.Entity == patient.Entity && m.Distress == PartyDistress.Unconscious);
        Assert.DoesNotContain(s.Party(b).Markers, m => m.Owner == b.Player);
        Assert.Empty(s.Party(outsider).Markers);

        long tick = s.World.Tick;
        if (action == PartyAction.Leave) await s.Send(b, action);
        else await s.Send(a, action, b);
        Assert.Equal(tick, s.World.Tick);
        Assert.Equal(c.Player, Assert.Single(s.Party(a).Markers).Owner);
        Assert.Equal(a.Player, Assert.Single(s.Party(c).Markers).Owner);
        Assert.Empty(s.Party(b).Markers);
    }

    /// <summary>
    /// Rescue navigation prioritises critical roles, retains a paged-to patient through movement and drops stale reports.
    /// </summary>
    [Fact]
    public void RescueStripFollowsPatientsNotOldListOffsets()
    {
        var strip = new PartyRescue();
        var down = new PartyMemberMarker(new(1), CharacterId.None, new(2), "A", Vector2.Zero) { Distress = PartyDistress.Unconscious };
        var critical = down with { Entity = new(2), Name = "B", Distress = PartyDistress.Critical };
        var healthy = down with { Entity = new(3), Name = "C", Distress = PartyDistress.None };
        strip.Refresh([down, healthy, critical]);
        Assert.Equal(2, strip.Count);
        Assert.Equal(critical, strip.Current);
        strip.Step(-1);
        Assert.Equal(down, strip.Current);
        var moved = down with { Position = Vector2.One };
        strip.Refresh([healthy with { Distress = PartyDistress.Unconscious }, moved, critical]);
        Assert.Equal(moved, strip.Current);
        Assert.Equal(PartyDistress.Critical, strip.Highest);
        strip.Refresh([healthy, critical]);
        Assert.Equal(critical, strip.Current);
        strip.Refresh([]);
        Assert.Equal(0, strip.Count);
    }

    /// <summary>
    /// Two independent factions, one medic with a kit and one unconscious wounded patient.
    /// </summary>
    static Scene RescueScene(out ItemInstance kit, out HealthPart wound)
    {
        var items = new ItemFactory(FirstAidTests.KitDatabase(), BodyFixtures.BaseGame);
        var aid = new FirstAidSystem(BodyFixtures.BaseGame, BodyOptions.Default, items);
        var carry = new CarrySystem(BodyFixtures.BaseGame, BodyOptions.Default, 1);
        var s = new Scene(2, new MovementSystem(new PathService(new OpenGroundWalkability(SyntheticTown.Ground), true)),
            aid, new BodySystem(BodyFixtures.BaseGame, BodyOptions.Default), carry);
        aid.Relations = carry.Relations = s.Data.Relations;
        var helper = s.World.Characters.Cold(s.Roles[0].Slot)!;
        var injured = s.World.Characters.Cold(s.Roles[1].Slot)!;
        kit = items.Create("72-t")!;
        helper.Inventory = new Inventory();
        helper.Inventory.Add(kit);
        helper.Stats![StatsEnumerated.Medic] = 50;
        injured.Race = BodyFixtures.Human with { Carriable = true };
        injured.Medical!.KnockOut(1000);
        wound = injured.Medical.Parts[BodyFixtures.RLeg];
        wound.Flesh = 30;
        return s;
    }

    /// <summary>
    /// A medic job without a named target follows the helper's ally policy, not the patient's policy.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MedicJobNeedsPartyAndHelperConsent(bool grouped, bool healAllies)
    {
        using var s = RescueScene(out var kit, out var wound);
        var (a, b) = (s.Players[0], s.Players[1]);
        if (grouped) await s.Join(a, b);
        s.World.Players.Find(a.Player)!.State.SquadAi = healAllies ? SquadAi.Heal : 0;
        s.World.Players.Find(b.Player)!.State.SquadAi = healAllies ? 0 : SquadAi.Heal;
        float charges = kit.Charges;
        var medic = s.Roles[0];
        Assert.Equal(AuthorityStatus.Evaluated, await s.Order(a, medic, new MedicJobCommand([medic]) { Tick = s.World.Tick }));
        s.World.RunTicks(180);
        Assert.Equal(grouped && healAllies, wound.Bandage > 0);
        Assert.Equal(grouped && healAllies, kit.Charges < charges);
    }

    /// <summary>
    /// Receiving a rescue signal neither authorizes control of the patient nor allows treatment from outside sight range.
    /// </summary>
    [Fact]
    public async Task RescuerMustApproachAndUseTheirOwnKitWithoutTakingControl()
    {
        using var s = RescueScene(out var kit, out var wound);
        var (a, b) = (s.Players[0], s.Players[1]);
        var (medic, patient) = (s.Roles[0], s.Roles[1]);
        var helper = s.World.Characters.Cold(medic.Slot)!;
        var injured = s.World.Characters.Cold(patient.Slot)!;
        float charges = kit.Charges;
        s.World.Characters.Place(patient.Slot, new(1600, 300, 1), 0);
        await s.Join(a, b);
        Assert.Equal(PartyDistress.Unconscious, Assert.Single(s.Party(a).Markers).Distress);
        Assert.Equal(AuthorityStatus.StaleAuthority, await s.Order(a, patient, new MoveOrder([patient], Vector3.Zero) { Tick = 0 }));
        Assert.Equal(AuthorityStatus.Evaluated, await s.Order(a, medic, new TreatOrder([medic], patient) { Tick = 0 }));
        s.World.RunTicks(10);
        Assert.NotEqual(CharacterTask.Treat, (CharacterTask)s.World.Characters.Current[medic.Slot].Task);
        Assert.Equal(0, wound.Bandage);
        Assert.Equal(charges, kit.Charges);

        var destination = Assert.Single(s.Party(a).Markers).Position;
        var move = new MoveOrder([medic], new(destination.X, 300, destination.Y)) { Tick = s.World.Tick };
        Assert.Equal(AuthorityStatus.Evaluated, await s.Order(a, medic, move));
        for (int tick = 0; tick < 3000 && DistanceToPatient() > 10; tick++) s.World.RunTick();
        Assert.InRange(DistanceToPatient(), 0, 10);
        Assert.Equal(0, wound.Bandage);
        Assert.Equal(charges, kit.Charges);

        Assert.Equal(AuthorityStatus.Evaluated, await s.Order(a, medic, new TreatOrder([medic], patient) { Tick = s.World.Tick }));
        s.World.RunTicks(30);
        Assert.True(wound.Bandage > 0);
        Assert.True(kit.Charges < charges);
        Assert.Equal(AuthorityStatus.Evaluated, await s.Order(a, medic, new PickUpOrder([medic], patient) { Tick = s.World.Tick }));
        s.World.RunTicks(90);
        Assert.Equal(medic, injured.CarriedBy);
        Assert.Equal(patient, helper.Carrying);
        Assert.True(s.World.Players.CanControl(b.Player, patient));
        Assert.False(s.World.Players.CanControl(a.Player, patient));
        Assert.Null(helper.Pending);

        float DistanceToPatient() => Vector3.Distance(s.World.Characters.Current[medic.Slot].Position, move.Target);
    }

    /// <summary>
    /// Version ten restores party order and named accounts, publishes unloaded roles, and rejects parties in older metadata.
    /// </summary>
    [Fact]
    public async Task CheckpointAndWireRoundTripWithAnUnloadedTeammate()
    {
        using var s = new Scene(2);
        var (a, b) = (s.Players[0], s.Players[1]);
        s.World.Players.SetDisplayName(b.Player, "Kite");
        s.World.Players.SetDisplayName(b.Player, "device-fake");
        s.World.Players.SetDisplayName(b.Player, "invalid\tname");
        s.World.Players.SetDisplayName(b.Player, new string('x', 65));
        s.World.Characters.Place(s.Roles[1].Slot, new(50000.4f, 300, 40000.6f), 0);
        await s.Join(a, b);
        await s.Send(a, PartyAction.Promote, b);

        var save = SaveCapture.Capture(s.World, s.Data, new SaveClock(1, 12, 0));
        byte[] metadata = PlayerRegistrySave.Capture(s.World, s.Data);
        var json = JsonNode.Parse(metadata)!;
        Assert.Equal(11, json["Version"]!.GetValue<int>());
        Assert.Equal(4, json["Authority"]!["Version"]!.GetValue<int>());

        using var restored = NewWorld(s.Data);
        SaveLoader.Load(restored, save.Clone(), s.Data, new SaveLoadOptions { MultiplayerMetadata = metadata, DeferPlayerRoles = true });
        PlayerRegistrySave.Restore(restored, s.Data, metadata);
        var ownRole = Assert.Single(restored.Players.KnownRoles(a.Player));
        var otherRole = Assert.Single(restored.Players.KnownRoles(b.Player));
        Assert.True(restored.StoredPlayerRoles!.Restore(ownRole.Entity, _ => true));
        Assert.Equal(PlayerRoleAvailability.Stored, restored.Players.LocateRole(b.Player, otherRole.Entity)!.Availability);
        Assert.Equal("Kite", restored.Players.DescribeName(b.Player));

        var connected = Connect(restored, a.Player);
        var view = restored.Authority.CaptureView(connected, new(), new(100))!;
        var codec = new WorldViewCodec(s.Data.Db);
        var party = codec.Decode(codec.Encode(view)).Snapshot.Party!;
        Assert.Equal([b.Player, a.Player], party.Members);
        var marker = Assert.Single(party.Markers);
        Assert.Equal(new PartyMemberMarker(otherRole.Entity, CharacterId.None, b.Player, "role-1", new(50000, 40001)), marker);
        Assert.False(party.Players.Single(p => p.Id == b.Player).Online);
        VerifyComponentRoundTrip(view, codec, marker);

        json["Version"] = 9;
        json.AsObject().Remove("PlayerMaps");
        Assert.Throws<InvalidDataException>(() => PlayerRegistrySave.PrepareCatalogue(s.Data, JsonSerializer.SerializeToUtf8Bytes(json)));
        json.AsObject().Remove("Parties");
        byte[] legacy = JsonSerializer.SerializeToUtf8Bytes(json);
        using var migrated = NewWorld(s.Data);
        SaveLoader.Load(migrated, save.Clone(), s.Data, new SaveLoadOptions { MultiplayerMetadata = legacy });
        PlayerRegistrySave.Restore(migrated, s.Data, legacy);
        Assert.Empty(migrated.Parties.Capture().Parties);
    }

    /// <summary>
    /// Only the two participants see a grant, and an old request cannot resurrect it after rejoining.
    /// </summary>
    [Fact]
    public async Task SupplyGrantsAreDirectionalPrivateAndBoundToTheSession()
    {
        using var s = new Scene();
        var (a, b, c) = (s.Players[0], s.Players[1], s.Players[2]);
        await s.Join(a, b);
        await s.Join(a, c);
        var change = new PartySupplyChange(PartySupply.Food, true, s.Party(a).SupplyRevision);
        await s.Share(a, b, change);
        var codec = new WorldViewCodec(s.Data.Db);
        var receiving = codec.Decode(codec.Encode(s.View(b))).Snapshot.Party!.Players.Single(p => p.Id == a.Player);
        Assert.Equal(PartySupply.Food, receiving.Receiving);
        Assert.Equal(PartySupply.None, receiving.Giving);
        Assert.Equal(PartySupply.Food, s.Party(a).Players.Single(p => p.Id == b.Player).Giving);
        Assert.All(s.Party(c).Players, p => Assert.Equal(PartySupply.None, p.Giving | p.Receiving));

        var stale = change with { Revision = s.Party(a).SupplyRevision };
        await s.Send(a, PartyAction.Kick, b);
        await s.Join(a, b);
        await s.Share(a, b, stale);
        Assert.Equal(PartySupply.None, s.Party(b).Players.Single(p => p.Id == a.Player).Receiving);
        await s.Share(a, b, change with { Revision = s.Party(a).SupplyRevision });
        Assert.Equal(PartySupply.Food, s.Party(b).Players.Single(p => p.Id == a.Player).Receiving);
        s.World.ReleasePlayerConnection(a);
        Assert.Equal(PartySupply.None, s.Party(b).Players.Single(p => p.Id == a.Player).Receiving);
    }

    /// <summary>
    /// Cross-faction feeding consumes only an authorized nearby pack and respects the consumer's food setting.
    /// </summary>
    [Fact]
    public async Task PartyFoodRequiresAPackInReachAndSharingEnabled()
    {
        using var s = new Scene(2);
        var (a, b) = (s.Players[0], s.Players[1]);
        await s.Join(a, b);
        var food = new ItemInstance { Record = "food", ItemFunction = FeedSystem.FoodFunction, Charges = 150, MaxCharges = 150 };
        PutInPack(s.World.Characters.Cold(s.Roles[0].Slot)!, food);
        var hungry = s.World.Characters.Cold(s.Roles[1].Slot)!;
        hungry.Inventory = new Inventory();
        hungry.Medical!.Hunger = 2;
        var feeding = new FeedSystem(new ItemFactory(s.Data.Db, BodyFixtures.BaseGame), new FeedSettings { CheckEveryTicks = 1 });
        s.World.RunTicks(2);
        feeding.SlowWorld(s.World);
        Assert.Equal(150, food.Charges);
        await s.Share(a, b, new(PartySupply.Food, true, s.Party(a).SupplyRevision));
        s.World.Players.Find(b.Player)!.State.SquadAi &= ~SquadAi.Share;
        feeding.SlowWorld(s.World);
        Assert.Equal(150, food.Charges);
        s.World.Players.Find(b.Player)!.State.SquadAi |= SquadAi.Share;
        s.World.Characters.Place(s.Roles[0].Slot, new(1000, 300, 1), 0);
        feeding.SlowWorld(s.World);
        Assert.Equal(150, food.Charges);
        s.World.Characters.Place(s.Roles[0].Slot, new(1, 300, 1), 0);
        s.World.RunTicks(2);
        feeding.SlowWorld(s.World);
        Assert.Equal(100, food.Charges);
        Assert.Equal(.5f, hungry.Medical.Fed);
        Assert.Empty(hungry.Inventory.Items);
    }

    /// <summary>
    /// The patient can lend a kit without transferring it; withdrawing consent stops further drain by an already running order.
    /// </summary>
    [Fact]
    public async Task BorrowedKitIsRecheckedWhileTreating()
    {
        using var s = RescueScene(out var kit, out var wound);
        var (a, b) = (s.Players[0], s.Players[1]);
        var (medic, patient) = (s.Roles[0], s.Roles[1]);
        var helper = s.World.Characters.Cold(medic.Slot)!;
        helper.Inventory!.Items.Remove(kit);
        var bag = PutInPack(s.World.Characters.Cold(patient.Slot)!, kit);
        await s.Join(a, b);
        s.World.RunTicks(2);
        await s.Share(b, a, new(PartySupply.Medicine, true, s.Party(b).SupplyRevision));
        float initial = kit.Charges;
        Assert.Equal(AuthorityStatus.Evaluated, await s.Order(a, medic, new TreatOrder([medic], patient) { Tick = s.World.Tick }));
        s.World.RunTicks(60);
        Assert.True(wound.Bandage > 0);
        Assert.True(kit.Charges < initial);
        Assert.Same(kit, Assert.Single(bag.Items));
        Assert.Empty(helper.Inventory.Items);
        Assert.Null(helper.TreatKit);
        await s.Share(b, a, new(PartySupply.Medicine, false, s.Party(b).SupplyRevision));
        float remaining = kit.Charges;
        s.World.RunTicks(60);
        Assert.Equal(remaining, kit.Charges);
    }

    /// <summary>
    /// Supplies are drawn from the worn bag, never from equipment or the donor's main grid.
    /// </summary>
    static Inventory PutInPack(CharacterCold donor, ItemInstance item)
    {
        var bag = new Inventory();
        bag.Items.Add(item);
        donor.Inventory = new Inventory();
        donor.Inventory.Items.Add(new ItemInstance { Record = "bag", Section = "backpack_attach", Contents = bag });
        return bag;
    }

    /// <summary>
    /// A valid marker owner and position cannot conceal an undefined emergency code.
    /// </summary>
    [Fact]
    public async Task WireRejectsUnknownDistress()
    {
        using var s = new Scene(2);
        await s.Join(s.Players[0], s.Players[1]);
        var view = s.View(s.Players[0]);
        var party = view.Snapshot.Party!;
        var marker = Assert.Single(party.Markers) with { Distress = (PartyDistress)255 };
        var invalid = view with { Snapshot = view.Snapshot with { Party = party with { Markers = [marker] } } };
        var codec = new WorldViewCodec(s.Data.Db);
        Assert.Throws<InvalidDataException>(() => codec.Encode(invalid));
    }

    /// <summary>
    /// Serialize site operations without weakening the separate demolition and lifetime switches.
    /// </summary>
    [Fact]
    public void SiteGrantWireKeepsOperationVersionsAndRejectsCombinedRights()
    {
        var world = Guid.NewGuid();
        var expected = new ExpectedCommandAuthority([], 2, 4);
        var change = new SiteChange("warehouse", 9, 6, SiteRight.Deposit, true);
        var command = new PartyCommand(PartyAction.SetAsset, new(3)) { Tick = 0, Asset = change };
        var wire = CommandProtocol.Encode(world, 1, command, expected);
        Assert.Equal(command, Assert.IsType<PartyCommand>(CommandProtocol.Decode(wire).Command));
        var mixed = change with { Right = SiteRight.Deposit | SiteRight.Withdraw };
        var batch = change with { Right = SiteRight.Demolish, Town = 1, Batch = [new("warehouse", 9)] };
        Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(world, 2, command with { Asset = mixed }, expected));
        Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(world, 3, command with { Asset = batch }, expected));
        var arrange = new Meitou.Simulation.Production.ArrangeMachine("warehouse")
        {
            Tick = 0, AccessRevision = 7, StorageRevision = 9, ControlRevision = 12
        };
        var operation = CommandProtocol.Decode(CommandProtocol.Encode(world, 4, arrange, new([], 2, 0))).Command;
        Assert.Equal(arrange, Assert.IsType<Meitou.Simulation.Production.ArrangeMachine>(operation));
    }

    /// <summary>
    /// Party command and snapshot fields reject unsupported actions and malformed marker positions.
    /// </summary>
    [Fact]
    public void WireRejectsInvalidActionsAndPositions()
    {
        var world = Guid.NewGuid();
        var command = new PartyCommand(PartyAction.Invite, new(2)) { Tick = 0 };
        var expected = new ExpectedCommandAuthority([], -1, 0);
        Assert.Equal(command, Assert.IsType<PartyCommand>(CommandProtocol.Decode(CommandProtocol.Encode(world, 1, command, expected)).Command));
        Assert.Throws<InvalidDataException>(() => CommandProtocol.Encode(world, 2, command with { Action = (PartyAction)99 }, expected));

        using var s = new Scene(2);
        var view = s.View(s.Players[0]);
        var players = s.Players.Select(p => p.Player).ToArray();
        var invalid = view.Snapshot.Party! with
        {
            Members = players,
            Markers = [new(new(1), CharacterId.None, players[1], "role", new(float.NaN, 0))],
        };
        var codec = new WorldViewCodec(s.Data.Db);
        Assert.Throws<InvalidDataException>(() => codec.Encode(view with { Snapshot = view.Snapshot with { Party = invalid } }));
    }

    /// <summary>
    /// Drops synthetic animation layers without a network playback definition.
    /// </summary>
    static PlayerWorldView WithoutAnimations(PlayerWorldView view) =>
        view with { Snapshot = view.Snapshot with { Characters = [.. view.Snapshot.Characters.Select(c => c with { Animations = [] })] } };

    /// <summary>
    /// Verifies the live delta protocol as well as the standalone view codec.
    /// </summary>
    static void VerifyComponentRoundTrip(PlayerWorldView view, WorldViewCodec codec, PartyMemberMarker marker)
    {
        view = WithoutAnimations(view);
        var publisher = new GameStatePublisher(codec, id => (ulong)id.Slot + 1, 11, 22);
        var baseline = publisher.Capture(view);
        Assert.Contains((ushort)1084, baseline.ComponentBytes.Keys);
        var replica = new GameStateReplica(codec, 11, 22);
        foreach (var frame in baseline.Frames) replica.Apply(frame);
        Assert.Equal(marker, Assert.Single(replica.View!.Snapshot.Party!.Markers));
    }

    /// <summary>
    /// Opens an active test session with a living controlled role.
    /// </summary>
    static AuthorityConnection Connect(SimWorld world, PlayerId player)
    {
        var connection = world.Authority.Open(player);
        Assert.True(world.Authority.BeginSynchronization(connection));
        Assert.True(world.Authority.Activate(connection));
        return connection;
    }

    /// <summary>
    /// Constructs a world suitable for synthetic role simulation and save loading.
    /// </summary>
    static SimWorld NewWorld(PopulationData data, params ITickSystem[] systems) =>
        new(new WorldSettings { PublishSnapshots = false, Threads = 2 }, new OpenGroundWalkability(SyntheticTown.Ground),
            [new PlayerSystem(data), .. systems]);

    /// <summary>
    /// A world of independently controlled players with their own factions and squads.
    /// </summary>
    sealed class Scene : IDisposable
    {
        /// <summary>
        /// Increasing command requests shared by the test sessions.
        /// </summary>
        ulong _request;
        /// <summary>
        /// Synthetic faction and character records.
        /// </summary>
        public PopulationData Data { get; } = SyntheticTown.Data(SyntheticTown.Database(anatomy: true));
        /// <summary>
        /// Authority world.
        /// </summary>
        public SimWorld World { get; }
        /// <summary>
        /// Dialogue friendship rules.
        /// </summary>
        public DialogueSystem Dialogue { get; }
        /// <summary>
        /// Perception and combat stance.
        /// </summary>
        public AggroSystem Aggro { get; }
        /// <summary>
        /// Assault and loot crime rules.
        /// </summary>
        public CrimeSystem Crime { get; }
        /// <summary>
        /// Active player sessions in registration order.
        /// </summary>
        public AuthorityConnection[] Players { get; }
        /// <summary>
        /// One controlled role per player in registration order.
        /// </summary>
        public CharacterId[] Roles { get; }
        /// <summary>
        /// Spawns one living role and opens one connection per account.
        /// </summary>
        public Scene(int players = 3, params ITickSystem[] systems)
        {
            Dialogue = new(Data);
            Aggro = new(Data.Relations, new AggroSettings { AttackOnSight = false });
            Crime = new(Data.Relations);
            World = NewWorld(Data, [Dialogue, Aggro, Crime, .. systems]);
            Roles = new CharacterId[players];
            Players = new AuthorityConnection[players];
            for (int i = 0; i < players; i++)
            {
                var player = World.Players.Register(new((ulong)i + 2));
                int faction = Data.RegisterFaction($"runtime:party-test-{i}", $"Faction {i}", Data.PlayerFaction);
                var position = new Vector3(1, 300, 1 + i * 20);
                World.Players.SetMembership(player.Id, faction, FactionPermission.All);
                var squad = SquadManagement.NewSquad(World, Data.Db, position, $"Squad {i}", faction);
                var cold = new Combatant { Name = $"role-{i}" }.MakeCold();
                (cold.IsPlayer, cold.Faction, cold.SquadId, cold.RecordId) = (true, faction, squad.Id, "2-t");
                var id = World.Characters.Spawn(new CharacterHot { Position = position, Health = 100 }, cold, World.Tick);
                squad.Leader = id;
                squad.Members.Add(id);
                World.Players.AssignInitial(player.Id, id);
                Roles[i] = id;
                Players[i] = Connect(World, player.Id);
            }
        }
        /// <summary>
        /// Advances one full marker sampling interval.
        /// </summary>
        public void NextSample() => World.RunTicks((int)Math.Max(1, (long)(1 / World.TickSeconds)));

        /// <summary>
        /// Submits one attributed role order with its actual control grant.
        /// </summary>
        public async Task<AuthorityStatus> Order(AuthorityConnection connection, CharacterId actor, SimCommand command)
        {
            var grant = World.Players.ControlOf(actor)!.Value;
            var sent = World.Authority.Submit(connection, ++_request, command, new([grant]));
            World.Authority.ProcessPending();
            return (await sent).Status;
        }

        /// <summary>
        /// Submits a party command with a character-free and faction-free authority context.
        /// </summary>
        public Task Send(AuthorityConnection connection, PartyAction action, AuthorityConnection? target = null) =>
            Submit(connection, new PartyCommand(action, target?.Player ?? default) { Tick = World.Tick });

        /// <summary>
        /// Uses the network payload rather than changing the permission table directly.
        /// </summary>
        public Task Share(AuthorityConnection donor, AuthorityConnection recipient, PartySupplyChange change)
        {
            var command = new PartyCommand(PartyAction.SetSupply, recipient.Player) { Tick = World.Tick, Supply = change };
            var wire = CommandProtocol.Encode(Guid.NewGuid(), _request + 1, command, new([], -1, 0));
            return Submit(donor, Assert.IsType<PartyCommand>(CommandProtocol.Decode(wire).Command));
        }

        /// <summary>
        /// Routes the party operation through the authenticated gateway.
        /// </summary>
        async Task Submit(AuthorityConnection connection, PartyCommand command)
        {
            var sent = World.Authority.Submit(connection, ++_request, command, new([]));
            World.Authority.ProcessPending();
            Assert.Equal(AuthorityStatus.Evaluated, (await sent).Status);
        }
        /// <summary>
        /// Joins two accounts using an invitation and its acceptance.
        /// </summary>
        public async Task Join(AuthorityConnection a, AuthorityConnection b)
        {
            await Send(a, PartyAction.Invite, b);
            await Send(b, PartyAction.Accept, a);
        }
        /// <summary>
        /// Captures observation with a deliberately short ordinary visibility radius.
        /// </summary>
        public PlayerWorldView View(AuthorityConnection player, PlayerViewRequest? request = null) =>
            World.Authority.CaptureView(player, request ?? new(), new(100))!;
        /// <summary>
        /// Captures the current recipient party information.
        /// </summary>
        public PartyView Party(AuthorityConnection player) => View(player).Snapshot.Party!;
        /// <summary>
        /// Releases the test world and its workers.
        /// </summary>
        public void Dispose() => World.Dispose();
    }
}
