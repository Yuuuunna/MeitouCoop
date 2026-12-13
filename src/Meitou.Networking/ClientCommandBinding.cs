using Meitou.Simulation.Player;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.FirstAid;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Production;
using Meitou.Simulation.Dialogue;

namespace Meitou.Networking;
public sealed record BoundPlayerCommand(SimCommand Command, ExpectedCommandAuthority Expected);
/// <summary>
/// Freezes UI intent against the displayed authorized view; never reads or mutates a World.
/// </summary>
public static class ClientCommandBinding
{
    public static BoundPlayerCommand Bind(PlayerWorldView view, SimCommand intent, IReadOnlyList<CharacterId> selection, int activeFaction)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(selection);
        if (!CommandProtocol.Supports(intent))
            throw new InvalidOperationException("This operation is not exposed by the remote command protocol.");
        if (intent is PointedCommand { Target.IsNone: false } pointed && !view.Snapshot.Characters.Any(c => c.Id == pointed.Target))
            throw new InvalidOperationException("The pointer target is outside the current view.");
        if (intent is CageClickOrder cageClick && !view.Snapshot.Characters.Any(c => c.Id == cageClick.Occupant))
            throw new InvalidOperationException("The cage occupant is outside the current view.");
        CharacterId[] Selected() => selection.Distinct().ToArray();
        CharacterId Buyer() => selection.Count > 0 ? selection[0] : throw new InvalidOperationException("Select a buyer first.");
        var command = intent switch
        {
            AreaArrival c => c with
            {
                SquadId = c.SquadId < 0 ? view.Snapshot.ActiveSquad : c.SquadId,
                Leader = c.Leader.IsNone ? view.Snapshot.PlayerSquads.FirstOrDefault(s => s.Id == (c.SquadId < 0 ? view.Snapshot.ActiveSquad : c.SquadId))?.Members.FirstOrDefault(CharacterId.None) ?? CharacterId.None : c.Leader,
            },
            MoveOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            FollowOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            StopCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            AttackOrder c when c.Attackers.Count == 0 => c with
            {
                Attackers = Selected()
            },
            ShootAtOrder c when c.Gunners.Count == 0 => c with
            {
                Gunners = Selected()
            },
            OrdersCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            RunSpeedCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            ManoeuvreCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            DoorLockOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            StandUpCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            TreatOrder c when c.Medics.Count == 0 => c with
            {
                Medics = Selected()
            },
            SplintOrder c when c.Medics.Count == 0 => c with
            {
                Medics = Selected()
            },
            RestOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            MedicJobCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            PickUpOrder c when c.Carriers.Count == 0 => c with
            {
                Carriers = Selected()
            },
            PutDownOrder c when c.Carriers.Count == 0 => c with
            {
                Carriers = Selected()
            },
            LootOrder c when c.Looters.Count == 0 => c with
            {
                Looters = Selected()
            },
            OpenLootOrder c when c.Looters.Count == 0 => c with
            {
                Looters = Selected()
            },
            StealthKoOrder c when c.Attackers.Count == 0 => c with
            {
                Attackers = Selected()
            },
            RescueJobCommand c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            PickLockOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            GetOutOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            DoorOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            SetFreeOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            GetInCageOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            CageClickOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            ForceLockOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            ShackleOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            PutShacklesOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            UseBedOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            PutInBedOrder c when c.Carriers.Count == 0 => c with
            {
                Carriers = Selected()
            },
            PickUpItemOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            DisposeCorpseOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            PutInCageOrder c when c.Carriers.Count == 0 => c with
            {
                Carriers = Selected()
            },
            PayBailOrder c when c.Payer.IsNone => c with
            {
                Payer = Buyer()
            },
            OpenContainerOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            AddOrderJob c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            OperateOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            UseTurretOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            AddJob c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            BuildOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            DismantleOrder c when c.Characters.Count == 0 => c with
            {
                Characters = Selected()
            },
            BuyBuilding c when c.Buyer.IsNone => c with
            {
                Buyer = Buyer()
            },
            _ => intent,
        };
        if (command is Meitou.Simulation.Factions.SquadShapeCommand { Faction: < 0 } shape
            && view.Factions.FirstOrDefault(f => f.Squads.Any(s => s.Id == shape.Squad)) is { } squadFaction)
        {
            command = shape with { Faction = squadFaction.Faction };
        }
        if (command is FactionCommand { Faction: < 0 } faction)
        {
            if (activeFaction < 0)
                throw new InvalidOperationException("No active faction is selected.");
            command = faction with
            {
                Faction = activeFaction
            };
        }

        PlayerFactionView? ManagedFaction(int factionId) => view.Factions.FirstOrDefault(f => f.Faction == factionId
            && f.MembershipRevision != 0 && (f.Permissions & FactionPermission.ManageAssets) != 0);
        // Existing mod APIs may omit new view versions. Bind only missing versions from authorized, visible state;
        // an explicitly supplied old version remains old and is rejected by the authority.
        command = command switch
        {
            ResearchQueueCommand { QueueRevision: 0 } research when ManagedFaction(research.Faction) is { } researchOwner =>
                research with { QueueRevision = researchOwner.Research.QueueRevision },
            RenameSite rename when (rename.SiteRevision == 0 || rename.RootRevision == 0)
                && view.Snapshot.Buildings.FirstOrDefault(b => b.Id == rename.Site) is { LevelPlacement: null } named
                && ManagedFaction(named.Owner) is not null && ManagedFaction(named.AuthorityFaction) is not null =>
                rename with { SiteRevision = rename.SiteRevision == 0 ? named.SiteRevision : rename.SiteRevision,
                    RootRevision = rename.RootRevision == 0 ? named.RootRevision : rename.RootRevision },
            MoveBuilding moveBuilding when (moveBuilding.SiteRevision == 0 || moveBuilding.RootRevision == 0)
                && view.Snapshot.Buildings.FirstOrDefault(b => b.Id == moveBuilding.Site) is { LevelPlacement: null } movedSite
                && ManagedFaction(movedSite.Owner) is not null && ManagedFaction(movedSite.AuthorityFaction) is not null =>
                moveBuilding with { SiteRevision = moveBuilding.SiteRevision == 0 ? movedSite.SiteRevision : moveBuilding.SiteRevision,
                    RootRevision = moveBuilding.RootRevision == 0 ? movedSite.RootRevision : moveBuilding.RootRevision },
            MoveCraft { ControlRevision: 0 } moveCraft
                when view.Snapshot.Machines.FirstOrDefault(m => m.Site == moveCraft.Site) is { } craftMachine
                && ManagedFaction(craftMachine.AuthorityFaction) is not null =>
                moveCraft with { ControlRevision = craftMachine.ControlRevision },
            SetStoragePriority { ControlRevision: 0 } storage
                when view.Snapshot.Machines.FirstOrDefault(m => m.Site == storage.Site) is { IsStorage: true } machine
                && ManagedFaction(machine.AuthorityFaction) is not null =>
                storage with { ControlRevision = machine.ControlRevision },
            LiftItem { From.Holder: ItemHolder.Site, InventoryRevision: 0 } liftSection
                when !InventoryCommands.IsGridSection(liftSection.Item.Section)
                && view.Snapshot.ContainerSections.FirstOrDefault(c => c.Site == liftSection.From.Site) is { Revision: not 0 } sectionContainer =>
                liftSection with { InventoryRevision = sectionContainer.Revision },
            PlaceHeld { Into.Holder: ItemHolder.Site, DestinationRevision: 0 } placeSection
                when !InventoryCommands.IsGridSection(placeSection.Section)
                && view.Snapshot.ContainerSections.FirstOrDefault(c => c.Site == placeSection.Into.Site) is { Revision: not 0 } sectionContainer =>
                placeSection with { DestinationRevision = sectionContainer.Revision },
            _ => command,
        };

        if (command is HeldCommand held)
        {
            CharacterId actor = held is LiftItem lift ? lift.Actor : held.HolderActor.IsNone ? view.Snapshot.Held?.Actor ?? CharacterId.None : held.HolderActor;
            CharacterId target = held switch
            {
                LiftItem { From.Holder: ItemHolder.Character } c => c.From.Character,
                PlaceHeld { Into.Holder: ItemHolder.Character } c => c.Into.Character,
                GiveHeld c => c.Target,
                _ => CharacterId.None
            };
            command = held with
            {
                HolderActor = actor,
                ControlledCharacters = target != actor && view.Roles.Any(r => r.Character == target && r.Available && !r.Dead) ? [target] : []
            };
        }

        if (command is DisposeCorpseOrder { Bodies.Count: 0 } disposal)
            command = disposal with
            {
                Bodies = disposal.Characters.Select(id => view.Snapshot.Characters.FirstOrDefault(c => c.Id == id)?.Carrying ?? CharacterId.None).ToArray()
            };
        if (command is FixtureCommand fixture)
        {
            string? id = fixture switch
            {
                PickLockOrder c => c.Cage ?? view.Snapshot.Characters.FirstOrDefault(p => p.Id == c.Prisoner)?.Prison?.CageId,
                CageClickOrder c => view.Snapshot.Characters.FirstOrDefault(p => p.Id == c.Occupant)?.Prison?.CageId
                    ?? view.Snapshot.Cages.FirstOrDefault(cage => cage.Occupant == c.Occupant)?.Id,
                DoorOrder c => c.Door,
                DoorLockOrder c => c.Door,
                GetInCageOrder c => c.Cage,
                ForceLockOrder c => c.Fixture,
                UseBedOrder c => c.Bed,
                PutInBedOrder c => c.Bed,
                PutInCageOrder c => c.Cage,
                PayBailOrder c => view.Snapshot.Characters.FirstOrDefault(p => p.Id == c.Prisoner)?.Prison?.CageId,
                _ => null
            };
            if (id is not null && fixture.ExpectedFixtureRevision == 0)
                command = fixture with
                {
                    ExpectedFixtureRevision = FixtureRevision(id)
                };
        }

        command = command switch
        {
            AddJob c when c.SiteRevision == 0 && view.Snapshot.DoorPicks.FirstOrDefault(d => d.Id == c.Site) is { } door => c with
            {
                SiteRevision = door.Revision
            },
            ToggleDoorsOrder c when c.ExpectedDoorGroupRevision == 0 => c with
            {
                ExpectedDoorGroupRevision = view.Snapshot.DoorGroupRevisions.GetValueOrDefault(c.Building)
            },
            ToggleDoorLocksOrder c when c.ExpectedDoorGroupRevision == 0 => c with
            {
                ExpectedDoorGroupRevision = view.Snapshot.DoorGroupRevisions.GetValueOrDefault(c.Building)
            },
            _ => command,
        };
        var grants = new List<ExpectedRoleGrant>();
        foreach (var actor in PlayerCommandRouting.Characters(command).Distinct())
        {
            var role = view.Roles.FirstOrDefault(r => r.Character == actor && r.Available && !r.Dead);
            if (actor.IsNone || role is null || !view.Snapshot.Characters.Any(c => c.Id == actor))
                throw new InvalidOperationException("An acting character is not currently controlled and available.");
            grants.Add(new(role.Entity, role.Faction, role.Revision));
        }

        var scope = PlayerCommandRouting.FactionScope(command);
        int owner = scope.Source switch
        {
            CommandFactionSource.None => -1,
            CommandFactionSource.Explicit => scope.Faction,
            CommandFactionSource.Character => view.Snapshot.Characters.FirstOrDefault(c => c.Id == scope.Character)?.Faction ?? throw Missing(),
            CommandFactionSource.ConstructionRoot => ConstructionOwner(scope.Site!),
            CommandFactionSource.Container or CommandFactionSource.WorkSite => WorkOwner(scope.Site!),
            _ => throw new InvalidOperationException("Unknown command authority source."),
        };
        if (command.AccessRevision == 0 && view.Snapshot.Party is { Assets.Count: > 0 } party)
        {
            var (site, accessOwner) = command switch
            {
                ToggleDoorsOrder doors => (doors.Building, owner),
                ToggleDoorLocksOrder locks => (locks.Building, owner),
                DoorLockOrder door => DoorAccess(door.Door),
                DoorOrder door => DoorAccess(door.Door),
                UseBedOrder bed => BedAccess(bed.Bed),
                PutInBedOrder { Bed: { } bed } => BedAccess(bed),
                BuildOrder build => DoorAccess(build.Site),
                AddJob add => DoorAccess(add.Site),
                _ => (scope.Site, owner)
            };
            if (site is not null && !party.FullAccess.ContainsKey(accessOwner) && party.Received(view.Player, site) is { } access)
                command = command with { AccessRevision = access.Revision };
        }
        var membership = view.Factions.FirstOrDefault(f => f.Faction == owner);
        var actorMemberships = PlayerCommandRouting.AdditionalActorFactions(command, grants.Select(g => g.Faction))
            .Select(f => new ActorMembership(f, view.Factions.First(m => m.Faction == f).MembershipRevision)).ToArray();
        return new(command, new(grants.ToArray(), owner, membership?.MembershipRevision ?? 0) { ActorMemberships = actorMemberships });

        // Fixture commands normally carry the acting character's faction, not the building's owner.
        (string, int) DoorAccess(string id) => view.Snapshot.DoorPicks.FirstOrDefault(d => d.Id == id) is { } door
            ? (door.Building, door.Owner) : (id, owner);

        (string?, int) BedAccess(string id) => id.EndsWith("@bed0", StringComparison.Ordinal)
            ? (id[..^5], view.Snapshot.Beds.FirstOrDefault(b => b.Id == id)?.Owner ?? -1) : (null, -1);

        int ConstructionOwner(string site) => view.Snapshot.DoorPicks.FirstOrDefault(d => d.Id == site)?.Owner
            ?? view.Snapshot.Buildings.FirstOrDefault(b => b.Id == site)?.AuthorityFaction
            ?? view.Snapshot.DoorPicks.FirstOrDefault(d => d.Building == site)?.Owner ?? throw Missing();

        int WorkOwner(string site)
        {
            if (view.Snapshot.Containers.FirstOrDefault(c => c.Id == site) is { } container)
                return container.Owner;
            if (view.Snapshot.Machines.FirstOrDefault(m => m.Site == site) is { } machine)
                return machine.AuthorityFaction;
            if (GroundBags.TryItemId(site, out int item)
                && view.Snapshot.GroundItems.FirstOrDefault(ground => ground.Id == item) is { HasInventory: true } bag)
                return bag.OwnedBy;
            if (view.Snapshot.Buildings.FirstOrDefault(b => b.Id == site)is { } building)
                return building.Owner;
            if (view.Snapshot.Dummies.FirstOrDefault(d => d.Id == site)is { } dummy)
                return dummy.Owner;
            if (view.Snapshot.Seats.FirstOrDefault(s => s.Id == site)is { } seat)
                return seat.Owner;
            if (view.Snapshot.DoorPicks.FirstOrDefault(d => d.Id == site) is { } door)
                return door.Owner;
            if (view.Snapshot.ContainerSections.FirstOrDefault(c => c.Site == site) is { } sectionContainer)
                return sectionContainer.Owner;
            foreach (var workSite in view.Snapshot.WorkSites)
                if (workSite.Id == site) return workSite.Owner;
            throw Missing();
        }

        static InvalidOperationException Missing() => new("The operation's target is outside the current view.");
        ulong FixtureRevision(string id) => view.Snapshot.DoorPicks.FirstOrDefault(d => d.Id == id)?.Revision ?? view.Snapshot.Beds.FirstOrDefault(b => b.Id == id)?.Revision ?? view.Snapshot.Cages.FirstOrDefault(c => c.Id == id)?.Revision ?? view.Snapshot.Containers.FirstOrDefault(c => c.Id == id)?.Revision ?? throw Missing();
    }
}
