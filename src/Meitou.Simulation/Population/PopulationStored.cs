using System.Globalization;
using System.Numerics;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Kidnap;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Saving;

namespace Meitou.Simulation.Population;

/// <summary>
/// Town squads kept as their characters (docs/simulation.md "Population"): when a town unloads, each squad it made becomes a pinned
/// <see cref="Platoon"/> holding a <see cref="StoredSquad"/>, and when the town loads again the platoon is made of those same characters (name, look,
/// body, kit, bounties, place), never rolled anew.
/// </summary>
public sealed partial class PopulationSystem
{
    /// <summary>
    /// Takes the squad's characters out of the world into <paramref name="stored"/> (serial phase): each living member's cold state, cleared of what
    /// referred to the world, with its place; the dead are kept too, apart (<see cref="StoredSquad.Dead"/>), and their bodies leave the world with
    /// the others. A carry a member is in is let go, its link kept for when both are back (<see cref="Carrying.CarrySystem.DropForUnload"/>).
    /// Returns where the leader (else the first member) stood.
    /// </summary>
    static Vector2 Store(World world, Squad squad, StoredSquad stored)
    {
        var table = world.Characters;
        var carry = world.SystemOf<Carrying.CarrySystem>();
        var at = new Vector2(squad.Position.X, squad.Position.Z);
        bool placed = false;
        stored.Members.Clear();
        stored.Dead.Clear();
        foreach (var id in squad.Members)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) continue;

            var hot = table.Previous[slot];
            bool dead = cold.DiedTick >= 0 || cold.Medical is { Dead: true };

            // Its carry is let go and the link kept (FUN_1404ff410 writes it, then FUN_1404feed0's destroy unlinks).
            if (hot.Alive) carry?.DropForUnload(world, slot);
            if (!dead && hot.Alive)
            {
                Detach(world, slot, cold);
                bool leads = id == squad.Leader;
                stored.Members.Add(new StoredMember(cold, hot.Position, hot.Yaw, leads));
                if (leads || !placed) at = new Vector2(hot.Position.X, hot.Position.Z);
                placed |= leads;
            }
            else if (hot.Alive)
            {
                // FUN_1404ff410 writes the whole list, the dead with it; FUN_1404feed0 then destroys every member.
                Detach(world, slot, cold);
                stored.Dead.Add(new StoredMember(cold, hot.Position, hot.Yaw, false));
            }

            world.Uniques.Left(id);
            RemoveMember(world, id);
        }

        stored.SquadId = squad.Id;
        stored.Anchor = at;
        stored.StoredTick = world.Tick;
        stored.StoredHours = world.GameHours;
        return at;
    }

    /// <summary>
    /// A squad's member leaves the world with its squad, the dead too: the unload destroys every member of the active platoon with no dead test
    /// (<c>FUN_1404feed0</c>, docs/game/character-stats.md "Corpses"). A squad that stays keeps its corpses to the 12 hour rule
    /// (<see cref="BodySystem"/>).
    /// </summary>
    static void RemoveMember(World world, CharacterId id) => world.Characters.Remove(id);

    /// <summary>
    /// Clears what a character's cold state holds only while it is in the world: paths, AI, carrying, treatment, combat and stealth state, a pending
    /// crime (reported as lapsed, <see cref="Crime.CrimeSystem.DropPending"/>), and runtime job targets (or the whole job list when
    /// <paramref name="clearJobs"/> is set).
    /// </summary>
    internal static void Detach(World world, int slot, CharacterCold c, bool clearJobs = true)
    {
        c.Path = [];
        c.PathExact = int.MaxValue;
        c.PathRequest = 0;
        c.PathApplied = 0;
        c.OrderQueue.Clear();
        c.GoalHeight = float.NaN;
        c.Animation = null;
        c.DrawnWeapon = default;
        c.ModeOverride = null;
        c.SpeedOverride = 0;
        Bodies.TopSpeedDelay.Forget(c);
        c.PaceCap = null;
        c.Ordered = false;
        c.InCombat = false;
        c.Fleeing = false;
        c.Watchers = null;
        c.StealthExposure = default;
        c.StealthExposureTick = long.MinValue;
        c.TreatTarget = CharacterId.None;
        c.TreatSplint = false;
        c.TreatKit = null;
        if (clearJobs) c.Jobs.Clear();
        else
        {
            for (int j = 0; j < c.Jobs.Count; j++)
                if (!c.Jobs[j].Character.IsNone) c.Jobs[j] = c.Jobs[j] with { Character = CharacterId.None };
        }
        c.Running = null;
        c.Carrying = CharacterId.None;
        c.CarriedBy = CharacterId.None;
        c.CarryTarget = CharacterId.None;
        c.LiftTime = -1;
        Crime.CrimeSystem.DropPending(world, slot, c);
        c.Ai = null;
        c.PickingLock = null;
        c.BuildSite = null;
        c.BuildBar = 0;
        c.FetchSite = null;
        c.FetchItem = null;
        c.FetchRecord = null;
        c.SquadId = -1;
    }

    /// <summary>
    /// The stored characters into the world as the squad of <paramref name="p"/> (serial phase), each where it stood, the leader wandering round the
    /// town and the rest following it (a roaming one waits for its orders), moved along with a stand-in that travelled; the stored list is emptied
    /// (the characters are the world's again). Null when no one is left. One with no town (a prisoner split off a save's wild platoon keeps its
    /// <see cref="Platoon.Origin"/> -1) is homed round where it stands, as a homeless wild one is.
    /// </summary>
    Squad? SpawnStored(World world, Platoon p, StoredSquad stored)
    {
        if (stored.Members.Count == 0) return null;

        if (p.Origin < 0 || p.Origin >= _data.Sites.Count)
            return SpawnStoredWithoutTown(world, p, stored);

        var site = _data.Sites[p.Origin];
        float radius = site.Town.SizeRadius * site.Town.TownRadiusMult;
        bool resume = ResidentSchedule && stored.Pinned && world.GameHours - stored.StoredHours >= ScheduleAfterHours;
        var squad = SpawnKept(
            world, stored, p.TemplateId, p.Faction, p.Origin, p.Id, p.Position, new Vector2(site.Position.X, site.Position.Z),
            Math.Max(radius * 0.8f, 40), p.Size);
        if (squad is not null) squad.Resume = resume;
        return squad;
    }

    /// <summary>
    /// Restores a stored platoon with no placed town, preserving a saved wild one's nest home and its full AI rather than a roaming routine.
    /// </summary>
    Squad? SpawnStoredWithoutTown(World world, Platoon platoon, StoredSquad stored)
    {
        var (centre, radius, nest) = platoon.Saved is { Wild: not null } saved
            ? WildHome(saved, platoon.Position)
            : (platoon.Position, _settings.HomelessHomeRadius, null);
        var squad = SpawnKept(world, stored, platoon.TemplateId, platoon.Faction, -1, platoon.Id, platoon.Position, centre, radius, platoon.Size,
            wild: platoon.Wild);
        BindNest(squad, nest, platoon.Saved?.WildSite ?? -1);
        return squad;
    }

    /// <summary>
    /// A stored dead member back in the world as a corpse of <paramref name="squad"/> where it lay (moved along with the squad's stand-in, as the
    /// living are), still counted on the squad's list.
    /// </summary>
    void SpawnCorpse(World world, Squad squad, StoredMember m, Vector2 delta, bool moved, Vector2 position)
    {
        var at = moved ? WalkableSpots.Moved(world.Walkability, m.Position, delta, position) : m.Position;
        m.Cold.SquadId = squad.Id;
        var hot = new CharacterHot
        {
            Position = at,
            Yaw = m.Yaw,
            Health = 100,
            Task = (byte)CharacterTask.Idle,
            Mode = SpeedMode.Walk,
            MaxSpeed = CharacterAssembly.StandInMaxSpeed,
            WalkSpeed = m.Cold.Race?.WalkSpeed ?? 15,
        };
        squad.Members.Add(world.Characters.Spawn(hot, m.Cold, world.Tick));
    }

    /// <summary>
    /// Stored characters into the world as a squad of <paramref name="town"/> (-1: a wild one) homed at the given circle, moved along when
    /// <paramref name="position"/> is not where they were stored.
    /// </summary>
    Squad? SpawnKept(World world, StoredSquad stored, string templateId, int faction, int town, int platoonId, Vector2 position, Vector2 homeCentre,
        float homeRadius, int size, bool wild = false)
    {
        if (stored.Members.Count == 0) return null;

        var table = world.Characters;
        var squad = new Squad
        {
            Id = world.Squads.NextId(),
            TemplateId = templateId,
            Name = stored.Name,
            Faction = faction,
            Town = town,
            PlatoonId = platoonId,
            Pinned = stored.Pinned && town >= 0,
            Wild = wild,
            Restored = true,
            Position = new Vector3(position.X, world.Walkability.GroundHeight(position.X, position.Y), position.Y),
            HomeCentre = homeCentre,
            HomeRadius = homeRadius,
            HomeBuilding = stored.HomeBuilding,
            Shop = stored.Shop,
            SavedAi = stored.Ai,
            LeftPackage = stored.Package,
            HomeFilled = stored.HomeFilled,
        };

        // A stand-in that travelled since takes its members along, each on walkable ground (else at the stand-in).
        var delta = position - stored.Anchor;
        bool moved = delta.LengthSquared() > 1;
        bool hasLeader = stored.Members.Any(m => m.Leader);

        // Without one the first member that is not an animal leads (SquadRegistry.Successor).
        var successor = hasLeader ? null : stored.Members.FirstOrDefault(m => !SquadRegistry.IsAnimal(m.Cold)) ?? stored.Members.FirstOrDefault();
        foreach (var m in stored.Members)
            SpawnKeptMember(world, squad, stored, m, successor, delta, moved, position);

        squad.SpawnSize = Math.Max(size, squad.Members.Count);
        foreach (var m in stored.Dead) SpawnCorpse(world, squad, m, delta, moved, position);

        stored.Members.Clear();
        stored.Dead.Clear();
        if (squad.Leader.IsNone) squad.Leader = SquadRegistry.Successor(squad.Members, table);
        world.Squads.Add(squad);
        Memory?.Restore(squad.Id, stored.Memory);
        stored.Memory = null;
        RepointSlaves(world, stored.SquadId, squad.Id);

        // A resident in its bed takes it again.
        world.Fixtures.Bind(world);
        return squad;
    }

    /// <summary>
    /// The slaves that obeyed squad <paramref name="from"/>, in the world or stored with another platoon, saved platoon or wild site, obey
    /// <paramref name="to"/>, the squad the same characters came back as (<see cref="StoredSquad.SquadId"/>).
    /// </summary>
    void RepointSlaves(World world, int from, int to)
    {
        if (from < 0) return;

        var table = world.Characters;
        for (int s = 0; s < table.HighWater; s++)
            if (table.Cold(s) is { } c && c.SlaveMaster == from) c.SlaveMaster = to;

        foreach (var stored in StoredSquads(world)) RepointStored(stored, from, to);

        foreach (var sp in world.Saved?.Platoons ?? [])
            foreach (var m in sp.Members)
                if (m.Cold is { } left && left.SlaveMaster == from) left.SlaveMaster = to;
    }

    /// <summary>
    /// Every squad kept out of the world as its characters: each platoon's stored squad, then the kept wild sites'. The one walk of them, for a
    /// mark that must reach a character wherever it is kept.
    /// </summary>
    internal IEnumerable<StoredSquad> StoredSquads(World world)
    {
        foreach (var p in world.Platoons.All)
            if (p.Stored is { } stored) yield return stored;

        foreach (var site in _keptWild.Values)
            foreach (var k in site) yield return k.Stored;
    }

    /// <summary>
    /// <see cref="RepointSlaves"/> for the members of one stored squad.
    /// </summary>
    static void RepointStored(StoredSquad stored, int from, int to)
    {
        foreach (var m in stored.Members)
            if (m.Cold.SlaveMaster == from) m.Cold.SlaveMaster = to;
    }

    /// <summary>
    /// One stored member back in the world as a member of <paramref name="squad"/>: the leader (or the successor) wanders when its squad is pinned,
    /// the rest follow it.
    /// </summary>
    void SpawnKeptMember(World world, Squad squad, StoredSquad stored, StoredMember m, StoredMember? successor, Vector2 delta, bool moved,
        Vector2 position)
    {
        var walk = world.Walkability;
        var cold = m.Cold;
        bool leads = m.Leader || ReferenceEquals(m, successor);
        cold.SquadId = squad.Id;
        RefreshStoredBeforeSpawn(world, squad, cold);
        var at = moved ? WalkableSpots.Moved(walk, m.Position, delta, position) : m.Position;

        var hot = new CharacterHot
        {
            Position = at,
            Yaw = m.Yaw,
            Health = 100,
            Task = (byte)(leads ? (stored.Pinned ? CharacterTask.Wander : CharacterTask.Idle) : CharacterTask.Follow),
            Mode = SpeedMode.Walk,
            MaxSpeed = ComputeStoredRunSpeed(cold),
            WalkSpeed = cold.Race?.WalkSpeed ?? 15,
            TaskTime = 0.5f + Rng.Float(Rng.Hash(world.Seed, (ulong)squad.Id << 8 | (uint)squad.Members.Count, RngPurpose.Think)) * 3,
        };
        var id = world.Characters.Spawn(hot, cold, world.Tick);
        if (!cold.FormerUnique && UniqueCharacters.IsUnique(_data.Db.Find(cold.RecordId))) world.Uniques.Bind(cold.RecordId, id);

        squad.Members.Add(id);
        if (leads && squad.Leader.IsNone) squad.Leader = id;
    }

    /// <summary>
    /// Rolls a deferred appearance if needed and refreshes fighter/equipment/look state when off-screen gear or prosthetics changed, without
    /// regenerating or mutating inventory items.
    /// </summary>
    void RefreshStoredBeforeSpawn(World world, Squad squad, CharacterCold cold)
    {
        bool rolledLook = false;
        if (cold.Appearance is null && _data.Appearances is not null)
        {
            RollDeferredAppearance(world, squad, cold);
            rolledLook = cold.Appearance is not null;
        }

        bool needsEquipment = cold.EquipmentDirty || (cold.Fighter is null && cold.Inventory is not null);
        if (needsEquipment)
        {
            _assembly.RefreshEquipment(cold);
            _assembly.MatchShave(cold);
            cold.EquipmentDirty = false;
            return;
        }

        if (!rolledLook) return;

        _assembly.RefreshLook(cold);
        _assembly.MatchShave(cold);
    }

    /// <summary>
    /// Deterministically builds the deferred <see cref="CharacterCold.Appearance"/> on first materialization into the live world, locked to the
    /// stored member's already-assembled <see cref="CharacterCold.Race"/> and rolled gender.
    /// </summary>
    void RollDeferredAppearance(World world, Squad squad, CharacterCold cold)
    {
        bool isAnimal = cold.Animal is not null || _data.Db.Find(cold.RecordId)?.Type == FcsRecordType.AnimalCharacter;
        if (isAnimal)
        {
            cold.Appearance = _data.Appearances?.CreateAnimal(cold.RecordId, cold.Inventory?.Backpack?.Record)
                ?? CreateLook(cold.RecordId, null, cold.Faction, 0, squad.TemplateId, squad.Town, cold.IsPlayer, true,
                    options: null, customizers: null, world.Tick, out _);
            return;
        }

        int lookSeed = cold.DeferredLookSeed != 0
            ? cold.DeferredLookSeed
            : (int)(Rng.Hash(world.Seed, (ulong)squad.Id << 8 | (uint)squad.Members.Count, RngPurpose.Spawn, SeedSalts.MemberLook) & 0x7FFFFFFF);
        string? factionId = (uint)cold.Faction < (uint)_data.Factions.Count ? _data.FactionRecord(cold.Faction).Id : null;
        SpawnOptions? lookOptions = BuildDeferredLookOptions(cold);
        cold.Appearance = CreateLook(cold.RecordId, factionId, cold.Faction, lookSeed, squad.TemplateId, squad.Town, cold.IsPlayer, false,
            options: lookOptions, customizers: null, world.Tick, out _);
    }

    /// <summary>
    /// Builds <see cref="SpawnOptions"/> locking deferred visual appearance generation to <paramref name="cold"/>'s existing race and gender.
    /// </summary>
    static SpawnOptions? BuildDeferredLookOptions(CharacterCold cold)
    {
        string? raceId = cold.Race?.StringId;
        if (string.IsNullOrEmpty(raceId) && cold.DeferredFemale is null) return null;

        return new SpawnOptions
        {
            RaceOverrides = string.IsNullOrEmpty(raceId) ? null : [new RaceWeight(raceId, 1)],
            Female = cold.DeferredFemale,
        };
    }

    /// <summary>
    /// Computes the live top run speed of a stored member after any equipment or prosthetic refresh.
    /// </summary>
    static float ComputeStoredRunSpeed(CharacterCold cold) =>
        cold.Race is { } race && cold.Stats is { } stats && cold.Medical is { } medical
            ? Speed.Run(race, stats, medical, 1, statsFactor: cold.Fighter?.AthleticsFactor ?? 1)
            : CharacterAssembly.StandInMaxSpeed;

    #region Off-screen materialization

    /// <summary>
    /// Materializes an unloaded NPC platoon directly into <see cref="Platoon.Stored"/> without allocating <see cref="CharacterTable"/> slots, 3D
    /// assets or NavMesh zones. Idempotent when <see cref="Platoon.Stored"/> already exists. Serial phases and <c>IWorldReady</c> only.
    /// </summary>
    public bool EnsurePlatoonStored(World world, int platoonId, bool rollLook = false)
    {
        RequireSerial(world);
        world.Uniques.SeedPrisoners(_data.Db);
        if (world.Platoons.Find(platoonId) is not { State: PlatoonState.Unloaded, Dead: false } p) return false;
        if (p.Stored is not null) return true;
        if (p.Saved is null && p.Faction >= 0 && _data.IsPlayerFaction(world, p.Faction)) return false;

        if (p.Saved is { } saved && !p.Unmade) return UnpackSavedPlatoonStored(world, p, saved, rollLook);
        return BuildFreshPlatoonStored(world, p, rollLook);
    }

    /// <summary>
    /// Unpacks a loaded save's <see cref="SavedPlatoon"/> into <see cref="Platoon.Stored"/> off-screen with zero live character slots.
    /// </summary>
    bool UnpackSavedPlatoonStored(World world, Platoon p, SavedPlatoon saved, bool rollLook)
    {
        if (world.Saved is not { } context) return false;

        var appearances = rollLook ? context.Appearances : null;
        var prepared = SavedCharacters.Prepare(saved, _data, appearances, context);
        if (prepared.Count == 0) return false;

        var home = saved.Pinned && (uint)p.Origin < (uint)_data.Sites.Count
            ? SavedCharacters.SavedHome(world, saved, _data.Sites[p.Origin])
            : null;
        var stored = new StoredSquad
        {
            Name = _data.Db.Find(p.TemplateId)?.Name ?? saved.Name,
            Pinned = saved.Pinned,
            RetainMemberRecords = true,
            HomeBuilding = home,
            HomeFilled = true,
            Package = p.Package,
            Ai = saved.Ai,
            SquadId = saved.SquadId,
            Anchor = p.Position,
            StoredTick = world.Tick,
            StoredHours = world.GameHours,
            Shop = OldShop(world, p, home),
        };
        UnpackSavedMembers(world, p, saved, context, prepared, stored);
        if (stored.Members.Count == 0 && stored.Dead.Count == 0) return false;

        EnsureStoredLeader(stored);
        p.Stored = stored;
        p.Size = stored.Members.Count;
        return true;
    }

    /// <summary>
    /// Converts prepared saved members into <see cref="StoredMember"/> entries on <paramref name="stored"/>.
    /// </summary>
    void UnpackSavedMembers(World world, Platoon p, SavedPlatoon saved, SavedPopulation context,
        List<(SavedMember Member, SavedParts Parts)> prepared, StoredSquad stored)
    {
        var delta = p.Position - saved.Anchor;
        bool moved = delta.LengthSquared() > 1;
        foreach (var (m, parts) in prepared)
        {
            var at = m.Position ?? parts.Source.Position;
            if (moved) at = WalkableSpots.Moved(world.Walkability, at, delta, p.Position);

            float yaw = m.Position is null ? SaveRotation.YawOf(parts.Source.Rotation) : m.Yaw;
            bool hadCold = m.Cold is not null;
            var cold = m.Cold ?? SavedCharacters.BuildCold(world, parts, saved.Name, -1, p.Faction, context.PlayerFaction, false, at, yaw,
                CharacterTask.Idle, SpeedMode.Walk, _data, _assembly, context, m.Bounties, null, out _);
            m.Cold = null;
            cold.SquadId = -1;

            bool corpse = cold.DiedTick >= 0 || cold.Medical is { Dead: true };
            bool leads = !corpse && (hadCold ? m.Leader : parts.Source.IsLeader);
            var entry = new StoredMember(cold, at, yaw, leads);
            if (corpse) stored.Dead.Add(entry);
            else stored.Members.Add(entry);
        }
    }

    /// <summary>
    /// Builds a fresh or unmade platoon directly into <see cref="Platoon.Stored"/> off-screen without live character slots.
    /// </summary>
    bool BuildFreshPlatoonStored(World world, Platoon p, bool rollLook)
    {
        var built = BuildRoamer(p.TemplateId, p.Faction, p.Key, world.Seed, p.Position, p.MemberCap, p.SpawnOverrides, p.Origin,
            CustomizersOf(world), world.Tick, rollLook);
        if (built is null) return false;

        TownSite? site = (uint)p.Origin < (uint)_data.Sites.Count ? _data.Sites[p.Origin] : null;
        var home = p.Unmade && p.Saved is { } unmade && site is not null ? SavedCharacters.SavedHome(world, unmade, site) : null;
        if (home is not null) built = built with { Home = home };

        var gated = GateUniques(world, built, p.Id, p.Origin, rollLooks: rollLook);
        if (gated.Count == 0) return false;

        bool pinned = p.Pinned;
        var stored = new StoredSquad
        {
            Name = built.Plan.Template.Name,
            Pinned = pinned,
            HomeBuilding = home,
            Package = p.Package,
            Anchor = p.Position,
            StoredTick = world.Tick,
            StoredHours = world.GameHours,
        };
        PopulateStoredMembers(world, built, gated, p.Id, p.Key, site, stored);
        EnsureStoredLeader(stored);

        p.Unmade = false;
        p.Regenerate = false;
        p.Stored = stored;
        p.Size = stored.Members.Count;
        world.SystemOf<Trading.TradeSystem>()?.InitializeStoredShop(world, p, stored, built.Plan.Template, initialCensus: false);
        return true;
    }

    /// <summary>
    /// Headlessly initializes a placed town off-screen with zero 3D assets, zero NavMesh and zero <see cref="CharacterTable"/> slots: registers
    /// site fixtures and item slots, distributes artifacts, materializes residents, bar squads, prisoners and slaves as pinned
    /// <see cref="Platoon.Stored"/> rosters, fills shops/homes once into real <see cref="World.Fixtures"/> containers, calls <c>MadeTown</c> and
    /// marks <see cref="World.VisitedZones"/> respecting <c>_centres</c>. Idempotent. Serial phases and <c>IWorldReady</c> only.
    /// </summary>
    public bool EnsureTownOffscreen(World world, int site, bool rollLooks = false)
    {
        RequireSerial(world);
        world.Uniques.SeedPrisoners(_data.Db);
        if ((uint)site >= (uint)_data.Sites.Count) return false;

        var state = _states[site];
        if (state.Status == SiteStatus.Loading) return false;
        if (state.Status == SiteStatus.Loaded) return true;

        EnsurePools(world);
        if (world.Fixtures.IsRegistered(site) && SiteStarted(world, site)) return true;

        var town = _data.Sites[site];
        world.Fixtures.RegisterSite(world, _data, site);
        world.ItemSlots.RegisterSite(world, _data, site);
        StandTownCamp(world, town);
        MarkVisitedTownZones(world, town);

        if (SiteStarted(world, site)) return true;

        DropUnmade(world, site);
        var builtTown = BuildTown(town, state.LoadId, world.Seed, world.Walkability, held: false, _data.PlayerOwnedIn(world, site),
            _data.ResidentAdmit(site, _data.PlayerFactionAt(world, site)), CustomizersOf(world), world.Tick, rollLooks);
        CommitTownOffscreen(world, town, state, builtTown, rollLooks);
        return true;
    }

    /// <summary>
    /// Writes a headless <see cref="BuiltTown"/> into real fixtures, shops, pinned <see cref="Platoon.Stored"/> rosters and town pools.
    /// </summary>
    void CommitTownOffscreen(World world, TownSite town, SiteState state, BuiltTown builtTown, bool rollLooks)
    {
        state.Repopulate = false;
        state.SwitchedAway = false;
        GiveArtifacts(world, builtTown);

        var trade = world.SystemOf<Trading.TradeSystem>();
        int townFaction = _data.FactionOfSite(town.Index);
        var stocked = builtTown.Squads.Where(s => s.Home is not null).Select(s => s.Home!.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (home, template) in builtTown.Homes)
        {
            world.Fixtures.NoteSetup(home.Key, template);
            world.Fixtures.NoteMade(home.Key, template);
            if (!stocked.Contains(home.Key)) trade?.StockEmptyHome(world, home, template, town.Index, townFaction);
        }

        var usedCages = new HashSet<string>(StringComparer.Ordinal);
        var residentSizes = new List<int>(builtTown.Squads.Count);
        foreach (var made in builtTown.Squads)
        {
            var platoon = MaterializeTownSquadOffscreen(world, town, made, trade, usedCages, rollLooks);
            if (platoon is not null && made.Home is not null) residentSizes.Add(platoon.Size);
        }

        MadeTown(world, town.Index, residentSizes);
    }

    /// <summary>
    /// Marks a town's zones as visited without claiming another town's centre zone (matching <c>Spawn</c>).
    /// </summary>
    void MarkVisitedTownZones(World world, TownSite town)
    {
        world.VisitedZones.Add(town.Zone);
        foreach (var b in town.Buildings)
            if (b.Zone == town.Zone || !_centres.Contains(b.Zone)) world.VisitedZones.Add(b.Zone);
    }

    /// <summary>
    /// Materializes one resident or bar squad of a town directly into a pinned <see cref="Platoon.Stored"/> along with its shop, prisoners and slaves.
    /// </summary>
    Platoon? MaterializeTownSquadOffscreen(World world, TownSite town, BuiltSquad made, Trading.TradeSystem? trade, HashSet<string> usedCages,
        bool rollLooks)
    {
        if (made.Home is { } residence)
        {
            world.Fixtures.NoteMade(residence.Key, made.Plan.Template);
            world.Fixtures.NoteAssigned(residence.Key, made.Plan.Template);
        }

        int platoonId = world.Platoons.NextId();
        var gated = GateUniques(world, made, platoonId, town.Index, rollLooks: rollLooks);
        if (gated.Count == 0) return null;

        ulong key = Rng.Mix(SeedSalts.ResidentHome ^ (ulong)town.Index << 40 ^ (uint)platoonId);
        var (package, job) = PlatoonJobs.For(_data.Ai, made.Plan.Template, _data.FactionId(made.Faction));
        var stored = new StoredSquad
        {
            Name = made.Plan.Template.Name,
            Pinned = true,
            HomeBuilding = made.Home,
            Package = package?.Id,
            Anchor = made.Position,
            StoredTick = world.Tick,
            StoredHours = world.GameHours,
        };
        PopulateStoredMembers(world, made, gated, platoonId, key, town, stored);
        EnsureStoredLeader(stored);

        var platoon = new Platoon
        {
            Id = platoonId,
            Origin = town.Index,
            TemplateId = made.Plan.Template.Id,
            Faction = made.Faction,
            Key = 0,
            Size = stored.Members.Count,
            Position = made.Position,
            Package = package?.Id,
            Job = job,
            Stored = stored,
            IntactFlag = true,
            CanRegenerate = true,
            BaseTown = TownIdOf(town),
        };
        world.Platoons.Add(platoon);
        trade?.InitializeStoredShop(world, platoon, stored, made.Plan.Template, initialCensus: true);

        MakePrisonersOffscreen(world, town, made, platoon.Faction, usedCages, rollLooks);
        MakeSlavesOffscreen(world, town, made, stored, platoon.Faction, usedCages, rollLooks);
        return platoon;
    }

    /// <summary>
    /// Materializes a housed town squad's initial <c>prisoners</c> directly into pinned <see cref="Platoon.Stored"/> rosters bound to free cages.
    /// </summary>
    void MakePrisonersOffscreen(World world, TownSite town, BuiltSquad owner, int ownerFaction, HashSet<string> usedCages, bool rollLooks)
    {
        var links = owner.Plan.Template.Prisoners;
        if (links.Count == 0 || owner.Home is not { } home) return;

        var cages = FreeBuildingCages(world, home, usedCages);
        ulong homeKey = Rng.StableHash(home.Key);
        int picks = 0;
        for (int e = 0; e < links.Count; e++)
        {
            if (_data.Db.Find(links[e].Id) is not { } record || !SquadFactory.IsTemplate(record)) continue;

            var faction = (uint)ownerFaction < (uint)_data.Factions.Count ? _data.FactionRecord(ownerFaction) : null;
            ulong key = Rng.Mix(SeedSalts.PrisonerSquad ^ homeKey ^ (ulong)e << 48);
            var built = BuildOne(SquadTemplate.From(record), ownerFaction, faction, key, world.Seed, owner.Position, siteIndex: town.Index,
                customizers: CustomizersOf(world), tick: world.Tick, rollLook: rollLooks);
            if (built is null) continue;

            CreateOffscreenPrisonerPlatoon(world, town, built, key, cages, usedCages, homeKey, rollLooks, ref picks);
        }
    }

    /// <summary>
    /// Creates one off-screen prisoner platoon and binds each member to a free cage (omitting the first uncaged member to match <c>MakePrisoners</c>).
    /// </summary>
    void CreateOffscreenPrisonerPlatoon(World world, TownSite town, BuiltSquad built, ulong key, List<Fixture> cages, HashSet<string> usedCages,
        ulong homeKey, bool rollLooks, ref int picks)
    {
        int platoonId = world.Platoons.NextId();
        var gated = GateUniques(world, built, platoonId, town.Index, rollLooks: rollLooks);
        int unmade = cages.Count;
        var stored = new StoredSquad
        {
            Name = built.Plan.Template.Name,
            Pinned = true,
            Anchor = built.Position,
            StoredTick = world.Tick,
            StoredHours = world.GameHours,
        };
        for (int i = 0; i < gated.Count; i++)
        {
            if (i == unmade) continue;

            var member = BuildStoredMember(world, built, gated[i], platoonId, key, i, town);
            if (cages.Count > 0)
            {
                int pick = Rng.Int(Rng.Hash(world.Seed, homeKey, RngPurpose.Spawn, SeedSalts.PrisonerCage + (ulong)picks++), cages.Count);
                member = BindStoredToCage(world, member, cages[pick], usedCages, SpawnSentence);
                cages.RemoveAt(pick);
            }
            stored.Members.Add(member);
        }

        if (stored.Members.Count == 0) return;

        EnsureStoredLeader(stored);
        world.Platoons.Add(new Platoon
        {
            Id = platoonId,
            Origin = town.Index,
            TemplateId = built.Plan.Template.Id,
            Faction = built.Faction,
            Key = 0,
            Size = stored.Members.Count,
            Position = built.Position,
            Stored = stored,
            Imprisoned = stored.Members.Any(m => m.Cold.IsImprisoned),
            IntactFlag = true,
            CanRegenerate = false,
            BaseTown = TownIdOf(town),
        });
    }

    /// <summary>
    /// Materializes a town squad's recursive <c>slaves</c> directly into pinned <see cref="Platoon.Stored"/> rosters bound to cages when available.
    /// </summary>
    void MakeSlavesOffscreen(World world, TownSite town, BuiltSquad owner, StoredSquad ownerStored, int ownerFaction, HashSet<string> usedCages,
        bool rollLooks)
    {
        if (owner.Plan.Slaves.Count == 0) return;

        if (ownerStored.SquadId < 0) ownerStored.SquadId = world.Squads.NextId();
        var cages = owner.Home is { } home ? FreeBuildingCages(world, home, usedCages) : [];
        ulong ownerKey = Rng.StableHash(owner.Home?.Key ?? ownerStored.SquadId.ToString(CultureInfo.InvariantCulture));
        int n = 0, picks = 0;
        foreach (var plan in owner.Plan.Slaves)
        {
            if (plan.Members.Count == 0) continue;

            CreateOffscreenSlavePlatoon(world, town, owner, ownerStored, ownerFaction, plan, ownerKey, cages, usedCages, rollLooks, ref n, ref picks);
        }
    }

    /// <summary>
    /// Creates one off-screen slave platoon, enslaving, shaving, chaining and caging its members into free home cages.
    /// </summary>
    void CreateOffscreenSlavePlatoon(World world, TownSite town, BuiltSquad owner, StoredSquad ownerStored, int ownerFaction, SquadPlan plan,
        ulong ownerKey, List<Fixture> cages, HashSet<string> usedCages, bool rollLooks, ref int lookCounter, ref int picks)
    {
        int faction = plan.Template.Faction is { } tf && _data.FactionIndex(tf) is var fi and >= 0 ? fi : ownerFaction;
        string? lookFaction = (uint)faction < (uint)_data.Factions.Count ? _data.FactionRecord(faction).Id : null;
        var customizers = CustomizersOf(world);
        var builtMembers = new List<BuiltMember>(plan.Members.Count);
        foreach (var m in plan.Members)
        {
            var initial = customizers is { Active: true } && m.IsAnimal && m.Age != 1 ? SpawnOptions.Default with { Age = m.Age } : null;
            int lookSeed = (int)(Rng.Hash(world.Seed, ownerKey, RngPurpose.Spawn, SeedSalts.SlaveLook + (ulong)lookCounter++) & 0x7FFFFFFF);
            builtMembers.Add(BuildMember(m, lookFaction, faction, lookSeed, plan.Template.Id, town.Index, initial, customizers, world.Tick, rollLooks));
        }

        int platoonId = world.Platoons.NextId();
        var slaveBuilt = new BuiltSquad(plan with { Slaves = [] }, owner.Position, faction, builtMembers, owner.NearY);
        var gated = GateUniques(world, slaveBuilt, platoonId, town.Index, rollLooks: rollLooks);
        if (gated.Count == 0) return;

        var stored = new StoredSquad
        {
            Name = plan.Template.Name,
            Pinned = true,
            Anchor = owner.Position,
            StoredTick = world.Tick,
            StoredHours = world.GameHours,
        };
        for (int i = 0; i < gated.Count; i++)
        {
            var member = BuildStoredMember(world, slaveBuilt, gated[i], platoonId, ownerKey, i, town);
            ApplyOffscreenSlaveState(world, member.Cold, ownerFaction, ownerStored.SquadId);
            if (cages.Count > 0)
            {
                int pick = Rng.Int(Rng.Hash(world.Seed, ownerKey, RngPurpose.Spawn, SeedSalts.SlaveCage + (ulong)picks++), cages.Count);
                member = BindStoredToCage(world, member, cages[pick], usedCages, sentence: 0);
                cages.RemoveAt(pick);
            }
            stored.Members.Add(member);
        }

        EnsureStoredLeader(stored);
        world.Platoons.Add(new Platoon
        {
            Id = platoonId,
            Origin = town.Index,
            TemplateId = plan.Template.Id,
            Faction = faction,
            Key = 0,
            Size = stored.Members.Count,
            Position = owner.Position,
            Stored = stored,
            Imprisoned = stored.Members.Any(m => m.Cold.IsImprisoned),
            IntactFlag = true,
            CanRegenerate = false,
            SlaveCreated = true,
            BaseTown = TownIdOf(town),
        });
    }

    /// <summary>
    /// Lists free cages of <paramref name="home"/> not already claimed in <paramref name="usedCages"/>.
    /// </summary>
    static List<Fixture> FreeBuildingCages(World world, TownBuilding home, HashSet<string> usedCages) =>
        world.Fixtures.OfBuilding(home.Key)
            .Where(f => f.Kind == FixtureKind.Cage && !usedCages.Contains(f.Id) && FixtureRegistry.IsFree(world.Characters, f))
            .ToList();

    /// <summary>
    /// Binds a stored captive's cold state to a cage fixture so <see cref="FixtureRegistry.Bind"/> seats it on load, and marks unique captives
    /// imprisoned in <see cref="World.Uniques"/>.
    /// </summary>
    StoredMember BindStoredToCage(World world, StoredMember member, Fixture cage, HashSet<string> usedCages, float sentence)
    {
        usedCages.Add(cage.Id);
        member.Cold.InSomething = HeldState.Imprisoned;
        member.Cold.InWhat = cage.Id;
        member.Cold.CageClips = cage.Clips;
        member.Cold.Escaped = false;
        if (sentence > 0) member.Cold.SentenceLength = sentence;
        if (cage.Lock is { } l && (!cage.Rack || cage.WantsLock))
        {
            l.Locked = true;
            l.PickTime = 0;
            l.NextRoll = LockState.FirstRoll;
        }

        if (UniqueCharacters.IsUnique(_data.Db.Find(member.Cold.RecordId)))
            world.Uniques.Captured(member.Cold.RecordId, cage.Owner >= 0 && world.Players.IsPlayed(cage.Owner));

        return member with { Position = cage.Position, Yaw = cage.Yaw };
    }

    /// <summary>
    /// Marks a stored member as a processed slave (shaved and chained) obeying <paramref name="masterSquadId"/>.
    /// </summary>
    void ApplyOffscreenSlaveState(World world, CharacterCold cold, int ownerFaction, int masterSquadId)
    {
        (cold.SlaveState, cold.SlaveOwner, cold.SlaveMaster, cold.Role) = (1, ownerFaction, masterSquadId, (int)SquadRole.Slave);
        ObedientSlave.StateChanged(world, cold, 1);
        if (cold.Fighter is not { IsAnimal: true }) cold.Shaved = true;
        _assembly.Chain(cold);
        _assembly.MatchShave(cold);
    }

    /// <summary>
    /// Populates <paramref name="stored"/> with assembled <see cref="StoredMember"/> records for each gated member in <paramref name="members"/>.
    /// </summary>
    void PopulateStoredMembers(World world, BuiltSquad built, List<BuiltMember> members, int platoonId, ulong platoonKey, TownSite? site,
        StoredSquad stored)
    {
        for (int i = 0; i < members.Count; i++)
            stored.Members.Add(BuildStoredMember(world, built, members[i], platoonId, platoonKey, i, site));
    }

    /// <summary>
    /// Assembles one <see cref="StoredMember"/> off-screen with deterministic RNG key and zero <see cref="CharacterTable"/> allocation.
    /// </summary>
    StoredMember BuildStoredMember(World world, BuiltSquad built, BuiltMember member, int platoonId, ulong platoonKey, int memberIndex,
        TownSite? site)
    {
        var plan = member.Plan;
        var record = _data.Db.Find(plan.RecordId);
        ulong memberKey = Rng.Hash(world.Seed, platoonKey, RngPurpose.Spawn, (ulong)memberIndex);
        int lookSeed = (int)(Rng.Hash(world.Seed, platoonKey, RngPurpose.Spawn, SeedSalts.MemberLook + (ulong)memberIndex) & 0x7FFFFFFF);
        var headless = member.Appearance is null ? RollHeadlessLoadout(built, member, record, lookSeed) : null;
        var race = headless?.Race ?? _assembly.RaceOf(plan.RecordId, member.Appearance);
        bool female = member.Appearance?.Female ?? headless?.Female ?? false;
        bool hasBodyFile = record?.GetPath("body") is { Length: > 0 };

        float x = built.Position.X + plan.Offset.X;
        float z = built.Position.Y + plan.Offset.Y;
        var pos = new Vector3(x, Ground(world.Walkability, x, z, built.NearY), z);
        var hot = new CharacterHot
        {
            Position = pos,
            Yaw = 0,
            Health = 100,
            Task = (byte)CharacterTask.Idle,
            Mode = SpeedMode.Walk,
            MaxSpeed = CharacterAssembly.StandInMaxSpeed,
            WalkSpeed = CharacterAssembly.WalkSpeed(race),
        };
        var cold = new CharacterCold
        {
            Name = SpawnName(world, record, female, platoonId, plan.Index) ?? record?.Name ?? plan.RecordId,
            Faction = built.Faction,
            Appearance = member.Appearance,
            DeferredLookSeed = lookSeed,
            DeferredFemale = member.Appearance is null ? (hasBodyFile ? member.Options?.Female : headless?.Female) : null,
            RecordId = plan.RecordId,
            SquadId = -1,
            Role = (int)plan.Role,
            IsPlayer = false,
            Orders = CharacterOrders.None,
            FootprintRadius = race?.GetFloat("pathfind footprint radius") ?? 0,
        };
        _assembly.AttachWithKey(memberKey, cold, ref hot, record, race, world.Seed, plan.Age, headless);

        if (record is { Type: FcsRecordType.AnimalCharacter } && cold.Inventory is { } carried)
            PackLoad.Fill(_data, world.VendorTables, carried, record, built.Plan.Template, built.Home is null, built.Faction, world.Seed, memberKey);

        if (plan.Malnourished && cold is { Race.IsRobot: false, Medical: { } medical }) medical.Hunger = 1.7f;
        ApplyRecordSlave(world, cold, record, site);
        cold.Bounties = SpawnBounties.RollWithKey(_data, record, world.Seed, memberKey, world.Tick);
        return new StoredMember(cold, pos, 0, plan.Role == SquadRole.Leader);
    }

    /// <summary>
    /// Rolls a lightweight data-only <see cref="Loadout"/> (race, gender and equipment) for an off-screen human character without reading
    /// <c>.bod2</c> body files or mesh appearance data.
    /// </summary>
    Loadout? RollHeadlessLoadout(BuiltSquad built, BuiltMember member, Data.GameRecord? record, int lookSeed)
    {
        if (record is not { Type: FcsRecordType.Character }) return null;

        Data.GameRecord? faction = (uint)built.Faction < (uint)_data.Factions.Count
            ? _data.Db.Find(_data.FactionRecord(built.Faction).Id)
            : null;
        var template = _data.Db.Find(built.Plan.Template.Id);
        var raceOverride = ResolveRaceOverride(member.Options, template);
        int crossbowLevels = SquadTemplate.CrossbowLevelsOf(template);
        return CharacterGenerator.TryGenerateHeadless(_data.Db, record, lookSeed, member.Options?.Female, faction, raceOverride,
            crossbowLevels, member.Options?.AllowedRaces);
    }

    /// <summary>
    /// Resolves effective race overrides from <paramref name="options"/> first, falling back to <paramref name="template"/>'s <c>race override</c>.
    /// </summary>
    static IReadOnlyList<Data.GameReference>? ResolveRaceOverride(SpawnOptions? options, Data.GameRecord? template)
    {
        if (options?.RaceOverrides is not { Count: > 0 } explicitRaces) return template?.GetReferences("race override");

        List<Data.GameReference>? refs = null;
        foreach (var rw in explicitRaces)
        {
            if (rw.Weight <= 0 || string.IsNullOrEmpty(rw.RaceId)) continue;
            refs ??= new List<Data.GameReference>(explicitRaces.Count);
            refs.Add(new Data.GameReference(rw.RaceId, new Data.ReferenceValues(rw.Weight, 0, 0)));
        }

        return refs ?? template?.GetReferences("race override");
    }

    /// <summary>
    /// Ensures a non-empty <see cref="StoredSquad"/> has exactly one designated living leader (preferring a non-animal).
    /// </summary>
    static void EnsureStoredLeader(StoredSquad stored)
    {
        if (stored.Members.Count == 0 || stored.Members.Any(m => m.Leader)) return;

        int pick = stored.Members.FindIndex(m => !SquadRegistry.IsAnimal(m.Cold));
        if (pick < 0) pick = 0;

        var chosen = stored.Members[pick];
        chosen.Cold.Role = (int)SquadRole.Leader;
        stored.Members[pick] = chosen with { Leader = true };
    }

    #endregion

    #region Stored member transfers and spawns

    /// <summary>
    /// Physically transfers an existing <see cref="StoredMember"/> (preserving body, stats, inventory and <see cref="CharacterCold.LastingId"/>)
    /// from an unloaded <paramref name="fromPlatoon"/> to <paramref name="toPlatoon"/> (unloaded <see cref="Platoon.Stored"/> or loaded
    /// <see cref="Squad"/>). Updates faction, road preference, role, position, leadership, sizes and cleans up an emptied source platoon.
    /// Serial phases and <c>IWorldReady</c> only.
    /// </summary>
    public bool TransferStoredMember(World world, int fromPlatoon, int memberIndex, int toPlatoon, bool asLeader = false)
    {
        RequireSerial(world);
        if (fromPlatoon == toPlatoon || memberIndex < 0) return false;
        if (world.Platoons.Find(fromPlatoon) is not { State: PlatoonState.Unloaded, Dead: false, Stored: { } fromStored } source) return false;
        if (memberIndex >= fromStored.Members.Count) return false;
        if (world.Platoons.Find(toPlatoon) is not { Dead: false } dest) return false;
        if (dest.Faction >= 0 && _data.IsPlayerFaction(world, dest.Faction)) return false;

        if (dest.State == PlatoonState.Unloaded)
            return TransferStoredToUnloaded(world, source, fromStored, memberIndex, dest, asLeader);

        return dest.State == PlatoonState.Loaded
            && TransferStoredToLoaded(world, source, fromStored, memberIndex, dest, asLeader);
    }

    /// <summary>
    /// Moves a stored member between two unloaded <see cref="Platoon.Stored"/> rosters.
    /// </summary>
    bool TransferStoredToUnloaded(World world, Platoon source, StoredSquad fromStored, int memberIndex, Platoon dest, bool asLeader)
    {
        if (dest.Stored is not { } toStored || toStored.Members.Count >= _data.Bodies.MaxSquadSize) return false;

        var member = fromStored.Members[memberIndex];
        fromStored.Members.RemoveAt(memberIndex);
        PrepareTransferredCold(world, member.Cold, dest.Faction);

        bool becomesLeader = asLeader || toStored.Members.Count == 0;
        if (becomesLeader) DemoteStoredLeaders(toStored);

        member.Cold.Role = (int)(becomesLeader ? SquadRole.Leader : SquadRole.Squad1);
        var newPos = new Vector3(dest.Position.X, world.Walkability.GroundHeight(dest.Position.X, dest.Position.Y), dest.Position.Y);
        toStored.Members.Add(member with { Position = newPos, Leader = becomesLeader });
        dest.Size = toStored.Members.Count;
        CleanupTransferredSource(world, source, fromStored, member.Leader);
        return true;
    }

    /// <summary>
    /// Moves a stored member from an unloaded platoon into a live loaded NPC platoon across the load boundary.
    /// </summary>
    bool TransferStoredToLoaded(World world, Platoon source, StoredSquad fromStored, int memberIndex, Platoon dest, bool asLeader)
    {
        if (world.Squads.Find(dest.SquadId) is not { } squad || squad.Members.Count >= _data.Bodies.MaxSquadSize) return false;

        dest.KeepCurrentRoster(squad);
        var member = fromStored.Members[memberIndex];
        fromStored.Members.RemoveAt(memberIndex);
        PrepareTransferredCold(world, member.Cold, squad.Faction);

        bool becomesLeader = asLeader || squad.Leader.IsNone;
        member.Cold.Role = (int)(becomesLeader ? SquadRole.Leader : SquadRole.Squad1);
        var spot = new Vector2(squad.Position.X, squad.Position.Z);
        var moved = member with { Position = squad.Position, Leader = false };
        var hostStored = dest.Stored ?? new StoredSquad { Name = squad.Name, Pinned = dest.Pinned };

        using var setup = world.BeginCharacterSetup();
        SpawnKeptMember(world, squad, hostStored, moved, successor: null, Vector2.Zero, moved: false, spot);
        var id = squad.Members[^1];
        if (becomesLeader) PromoteLiveLeader(world, squad, id, member.Cold);
        setup.Complete();

        dest.Size = squad.Members.Count;
        CleanupTransferredSource(world, source, fromStored, member.Leader);
        return true;
    }

    /// <summary>
    /// Detaches a transferred member's save link and updates its faction and road preference.
    /// </summary>
    void PrepareTransferredCold(World world, CharacterCold cold, int newFaction)
    {
        world.Saved?.Leave(cold);
        cold.Save = null;
        cold.SquadId = -1;
        cold.Faction = newFaction;
        cold.RoadPreference = _data.RoadPreferenceOf(newFaction);
    }

    /// <summary>
    /// Demotes any existing leader flags in <paramref name="stored"/> before promoting a new leader.
    /// </summary>
    static void DemoteStoredLeaders(StoredSquad stored)
    {
        for (int i = 0; i < stored.Members.Count; i++)
        {
            if (!stored.Members[i].Leader) continue;

            stored.Members[i].Cold.Role = (int)SquadRole.Squad1;
            stored.Members[i] = stored.Members[i] with { Leader = false };
        }
    }

    /// <summary>
    /// Sets <paramref name="id"/> as leader of live <paramref name="squad"/> and demotes the previous leader's role.
    /// </summary>
    static void PromoteLiveLeader(World world, Squad squad, CharacterId id, CharacterCold cold)
    {
        if (!squad.Leader.IsNone && world.Characters.TryResolveNext(squad.Leader, out int prevSlot)
            && world.Characters.Cold(prevSlot) is { } prevCold)
            prevCold.Role = (int)SquadRole.Squad1;

        squad.Leader = id;
        cold.Role = (int)SquadRole.Leader;
    }

    /// <summary>
    /// Updates source platoon size, elects a leader if the leader departed, and removes the platoon if completely empty.
    /// </summary>
    static void CleanupTransferredSource(World world, Platoon source, StoredSquad fromStored, bool leaderLeft)
    {
        source.Size = fromStored.Members.Count;
        if (fromStored.Members.Count > 0)
        {
            if (leaderLeft) EnsureStoredLeader(fromStored);
            return;
        }

        if (fromStored.Dead.Count > 0) return;

        if (fromStored.Shop is { } shop) Trading.TradeSystem.Settle(world, shop);
        if (source.Saved is { } saved)
        {
            saved.Despawned = true;
            saved.PlatoonId = -1;
        }
        world.Platoons.Remove(source.Id, PlatoonGone.NoMembers);
    }

    /// <summary>
    /// Spawns a new NPC or animal member from <paramref name="recordId"/> into a loaded or unloaded NPC platoon (up to <c>max squad size</c> unless
    /// <see cref="SpawnOptions.IgnoreCaps"/> is set). Returns the live <see cref="CharacterId"/> when the platoon is loaded, or
    /// <see cref="CharacterId.None"/> when spawned off-screen into <see cref="Platoon.Stored"/> or refused. Serial phases and <c>IWorldReady</c> only.
    /// </summary>
    public CharacterId SpawnMemberIntoPlatoon(World world, int platoonId, string recordId, Vector2? at = null, SpawnOptions? options = null)
    {
        TrySpawnMemberIntoPlatoon(world, platoonId, recordId, out var liveId, out _, at, options);
        return liveId;
    }

    /// <summary>
    /// As <see cref="SpawnMemberIntoPlatoon"/>, returning true whenever a member was added (live in <paramref name="liveId"/> or off-screen in
    /// <paramref name="storedMember"/>) so callers distinguish off-screen success from refusal. Serial phases and <c>IWorldReady</c> only.
    /// </summary>
    public bool TrySpawnMemberIntoPlatoon(World world, int platoonId, string recordId, out CharacterId liveId, out StoredMember? storedMember,
        Vector2? at = null, SpawnOptions? options = null)
    {
        RequireSerial(world);
        liveId = CharacterId.None;
        storedMember = null;
        if (!TryValidateMemberSpawn(world, platoonId, recordId, at, options, out var p, out var record, out var spot, out var effective))
            return false;

        if (p.State == PlatoonState.Loaded)
            return SpawnMemberIntoLoadedPlatoon(world, p, record, spot, effective, out liveId);

        return p.State == PlatoonState.Unloaded
            && SpawnMemberIntoStoredPlatoon(world, p, record, spot, effective, out storedMember);
    }

    /// <summary>
    /// Validates platoon, record, position and options for <see cref="TrySpawnMemberIntoPlatoon"/>.
    /// </summary>
    bool TryValidateMemberSpawn(World world, int platoonId, string recordId, Vector2? at, SpawnOptions? options, out Platoon platoon,
        out Data.GameRecord record, out Vector2 spot, out SpawnOptions effective)
    {
        platoon = null!;
        record = null!;
        spot = default;
        effective = options ?? SpawnOptions.Default;

        if (world.Platoons.Find(platoonId) is not { Dead: false, State: not PlatoonState.Activating } found) return false;
        if (found.Faction >= 0 && _data.IsPlayerFaction(world, found.Faction)) return false;
        if (_data.Db.Find(recordId) is not { Type: FcsRecordType.Character or FcsRecordType.AnimalCharacter } rec) return false;

        spot = at ?? found.Position;
        if (!float.IsFinite(spot.X) || !float.IsFinite(spot.Y)) return false;
        if (!float.IsFinite(effective.Age) || effective.Age < 0) return false;

        platoon = found;
        record = rec;
        return true;
    }

    /// <summary>
    /// Spawns a new member into a live loaded NPC platoon's <see cref="Squad"/>.
    /// </summary>
    bool SpawnMemberIntoLoadedPlatoon(World world, Platoon p, Data.GameRecord record, Vector2 spot, SpawnOptions options, out CharacterId liveId)
    {
        liveId = CharacterId.None;
        if (world.Squads.Find(p.SquadId) is not { } squad) return false;
        if (!options.IgnoreCaps && squad.Members.Count >= _data.Bodies.MaxSquadSize) return false;
        if (UniqueCharacters.IsUnique(record) && !world.Uniques.TryClaim(record.StringId)) return false;

        p.KeepCurrentRoster(squad);
        TownSite? site = (uint)p.Origin < (uint)_data.Sites.Count ? _data.Sites[p.Origin] : null;
        using var setup = world.BeginCharacterSetup();
        var built = BuildNpcAddition(world, squad, record, spot, options, site?.Index ?? -1);
        liveId = SpawnMember(world, built, squad, built.Members[0], !squad.Leader.IsNone, player: false, idle: false, yaw: 0, site);
        squad.Members.Add(liveId);
        if (squad.Leader.IsNone) squad.Leader = liveId;
        p.Size = squad.Members.Count;
        setup.Complete();
        return true;
    }

    /// <summary>
    /// Spawns a new member off-screen into an unloaded NPC platoon's <see cref="Platoon.Stored"/>.
    /// </summary>
    bool SpawnMemberIntoStoredPlatoon(World world, Platoon p, Data.GameRecord record, Vector2 spot, SpawnOptions options,
        out StoredMember? storedMember)
    {
        storedMember = null;
        if (p.Stored is null && !EnsurePlatoonStored(world, p.Id)) return false;

        var stored = p.Stored!;
        if (!options.IgnoreCaps && stored.Members.Count >= _data.Bodies.MaxSquadSize) return false;
        if (UniqueCharacters.IsUnique(record) && !world.Uniques.TryClaim(record.StringId)) return false;

        bool animal = record.Type == FcsRecordType.AnimalCharacter;
        var role = stored.Members.Count == 0 ? SquadRole.Leader : SquadRole.Squad1;
        var template = _data.Db.Find(p.TemplateId) is { } tr && SquadFactory.IsTemplate(tr)
            ? SquadTemplate.From(tr)
            : new SquadTemplate { Id = p.TemplateId, Name = stored.Name };
        var planMember = new MemberPlan(record.StringId, role, stored.Members.Count, default, animal, animal ? options.Age : 1);
        var built = new BuiltSquad(new SquadPlan(template, [planMember], [], []), spot, p.Faction, [new BuiltMember(planMember, null, options)]);
        ulong key = Rng.Mix(p.Key ^ (ulong)p.Id << 32 ^ (ulong)world.Tick << 16 ^ (uint)stored.Members.Count);
        TownSite? site = (uint)p.Origin < (uint)_data.Sites.Count ? _data.Sites[p.Origin] : null;

        storedMember = BuildStoredMember(world, built, built.Members[0], p.Id, key, stored.Members.Count, site);
        stored.Members.Add(storedMember);
        EnsureStoredLeader(stored);
        p.Size = stored.Members.Count;
        return true;
    }

    /// <summary>
    /// Builds a one-member <see cref="BuiltSquad"/> for a live NPC addition into <paramref name="squad"/>.
    /// </summary>
    BuiltSquad BuildNpcAddition(World world, Squad squad, Data.GameRecord record, Vector2 at, SpawnOptions options, int siteIndex)
    {
        var next = world.Characters.PeekNextId();
        bool animal = record.Type == FcsRecordType.AnimalCharacter;
        var role = squad.Leader.IsNone ? SquadRole.Leader : SquadRole.Squad1;
        ulong key = Rng.Mix(SeedSalts.ModMember ^ Rng.Key(next));
        int lookSeed = (int)(Rng.Hash(world.Seed, key, RngPurpose.Spawn, SeedSalts.MemberLook) & 0x7FFFFFFF);
        string? factionId = (uint)squad.Faction < (uint)_data.Factions.Count ? _data.FactionRecord(squad.Faction).Id : null;
        var look = CreateLook(record.StringId, factionId, squad.Faction, lookSeed, squad.TemplateId, siteIndex, isPlayer: false, isAnimal: animal,
            options, CustomizersOf(world), world.Tick, out var resolved);
        float age = animal ? (resolved?.Age ?? options.Age) : 1;
        var member = new MemberPlan(record.StringId, role, next.Slot, default, animal, age);
        var plan = new SquadPlan(TemplateOf(squad), [member], [], []);
        return new BuiltSquad(plan, at, squad.Faction, [new BuiltMember(member, look)], Grounded: true);
    }

    #endregion
}
