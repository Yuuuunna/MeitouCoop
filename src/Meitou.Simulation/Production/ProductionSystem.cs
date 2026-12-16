using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Perception;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Production;
/// <summary>
/// The numbers of <see cref = "ProductionSystem"/>; the engine choices say so (docs/simulation.md "Production").
/// </summary>
public sealed class ProductionSettings
{
    /// <summary>
    /// The <i>Production speed</i> option (multiplies production work); its default is Unknown, 1 is neutral.
    /// </summary>
    public float ProductionOption { get; init; } = 1;
    /// <summary>
    /// The <i>Research speed</i> option (divides research hours); its default is Unknown, 1 is neutral.
    /// </summary>
    public float ResearchOption { get; init; } = 1;
    /// <summary>
    /// The footprint radius of a BUILDING record (the host knows it); null: 0.
    /// </summary>
    public Func<string, float>? Footprint { get; init; }
    /// <summary>
    /// The X/Z gap from a point to a site's footprint hull, 0 inside; null, or a null answer: the gap to its position (<see cref="SiteReach"/>).
    /// </summary>
    public Func<BuildSite, Vector2, float?>? EdgeGap { get; init; }
    /// <summary>
    /// A character gives or takes items from within this far (X/Z) of a building's footprint when the move is flagged (<see cref="Near"/>), else
    /// "Out of trading range." (the original: the building's bounds radius + 40 from its position for an item out of it, 60 for one out of a
    /// character's inventory, docs/game/economy.md "Trading range"; engine choice: 40 from the footprint both ways, or 60 from the position,
    /// <see cref="ContainerAccess.TradingRange"/>).
    /// </summary>
    public float TransferReach { get; init; } = 40;
    /// <summary>
    /// Operators empty a full output into storages and fill empty inputs from them (docs/simulation.md "Production"; engine option: the original's
    /// wording "put any excess materials ... into storage" is the Ditch items squad AI option's, <see cref="SquadAi.Ditch"/>).
    /// </summary>
    public bool AutoHaul { get; init; } = true;
    /// <summary>
    /// Farms, automatic machines and generators work in unloaded zones too (Meitou default); false: they stop there and farms catch up when their
    /// zone loads again, as the game does (docs/game/buildings-production.md "Unloaded zones").
    /// </summary>
    public bool UnloadedProduction { get; init; } = true;
}

/// <summary>
/// Production, farming and research of the player's complete buildings (docs/simulation.md "Production"; the original's rules in
/// docs/game/buildings-production.md "Production", "Farming", "Research").
/// <list type="bullet">
/// <item><b>Machines</b> (<see cref = "World.Machines"/>): one per complete player building that works or stores, made when the site completes, dropped
/// (its items on the ground) with it.</item>
/// <item><b>Operators</b>: <see cref = "OperateOrder"/> sets <see cref = "CharacterTask.Operate"/>; <c>Schedule</c> walks the character there,
/// <c>SlowWorld</c> applies its work each tick with the skill factor <c>lerp(stat/100, 0.5, 1.4)</c> and the operating XP.</item>
/// <item><b>Farms</b> grow every tick, whether anyone is there; operators harvest ripe crops and clear dead ones. <b>Research</b> benches feed the
/// first queued research with the 0.6 falloff.</item>
/// </list>
/// Placed after construction and before combat; everything here is serial and reads only the world's state and the command order.
/// </summary>
public sealed partial class ProductionSystem : ITickSystem, ITaskOwner, ITaskHandler, IOrderOwner, IDecisionOwner, IGoalSource
{

    /// <summary>
    /// The game data: the machines' and research records.
    /// </summary>
    readonly GameDatabase _db;

    /// <summary>
    /// The game's constants.
    /// </summary>
    readonly GameConstants _constants;

    /// <summary>
    /// Makes the items a machine puts out.
    /// </summary>
    readonly ItemFactory _items;

    /// <summary>
    /// The XP operating and training gain.
    /// </summary>
    readonly XpService _xp;

    /// <summary>
    /// The ground's resources, for the mines and prospecting.
    /// </summary>
    readonly ResourceField _resources;

    /// <summary>
    /// The world's resource nodes (null: none).
    /// </summary>
    readonly IResourceNodes? _nodes;

    /// <summary>
    /// The machine facts of each record, by record id (null: not a machine); derived from the data. Concurrent: the think phase's power checks fill
    /// it from every worker (<see cref="MachinePowered"/>).
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, MachineData?> _machineData = new(StringComparer.Ordinal);

    /// <summary>
    /// Some character may still hold a machine that is gone.
    /// </summary>
    bool _sweep;

    /// <summary>
    /// A production system on the game data (the resource nodes, when given, for the mines).
    /// </summary>
    public ProductionSystem(GameDatabase db, GameConstants constants, BodyOptions options, ItemFactory items, BiomeMap? biomes,
        ProductionSettings? settings = null, IResourceNodes? nodes = null)
    {
        this._db = db;
        this._constants = constants;
        this._items = items;
        Settings = settings ?? new ProductionSettings();
        _xp = new XpService(constants, options);
        _resources = new ResourceField(db, biomes, nodes);
        this._nodes = nodes;
        _craftOptions = new CraftOptionsCache(BuildCraftOptions);
        _smiths = new SmithViewCache(db);
        _seatBeds = new SeatBeds(db);
        UnloadedProduction = Settings.UnloadedProduction;
    }

    /// <summary>
    /// A production system on the population's data.
    /// </summary>
    public ProductionSystem(PopulationData data, ProductionSettings? settings = null)
        : this(data.Db, data.Bodies.Constants, data.BodyOptions, data.Items, data.Biomes, settings, data.ResourceNodes)
    {
        _towns = data;
    }

    /// <summary>
    /// The settings (the defaults when none were given).
    /// </summary>
    public ProductionSettings Settings { get; }

    /// <summary>
    /// See <see cref="ProductionSettings.UnloadedProduction"/>; the host sets it live.
    /// </summary>
    public bool UnloadedProduction { get; set; }

    /// <summary>
    /// Makes the items a machine puts out.
    /// </summary>
    public ItemFactory Items => _items;

    /// <summary>
    /// The construction system the engineer job (125) builds through; null: the job never runs.
    /// </summary>
    public ConstructionSystem? Construction { get; init; }

    /// <summary>
    /// Re-dresses a character that put on something taken out of a storage or container (null: not re-dressed).
    /// </summary>
    internal CharacterAssembly? Assembly { get; set; }

    /// <summary>
    /// The beds the "Sleep when injured" option lies in (null: the option does nothing).
    /// </summary>
    public Locks.BedSystem? Beds { get; set; }

    /// <summary>
    /// What a BUILDING does once built (null for one that neither works nor stores); read once.
    /// </summary>
    public MachineData? Data(string record) =>
        _machineData.GetOrAdd(record, static (id, db) => db.Find(id) is { Type: FcsRecordType.Building } r ? MachineData.From(db, r) : null, _db);

    /// <summary>
    /// Makes the machine of a complete site (empty, a farm freshly planted) unless it has one; <paramref name = "world"/> seeds the planting.
    /// </summary>
    public Machine? Ensure(World world, BuildSite site)
    {
        if (world.Machines.Find(site.Id)is { } existing)
            return existing;
        if (Create(world, site)is not { } m)
            return null;
        if (site.LevelMachine && world.Buildings.Find(site.Id) is null) world.Buildings.Add(site);
        world.Machines.Add(m);
        if (site.LevelMachine && m.Farm is { } farm)
            farm.Growth = Rng.Float(Rng.Hash(world.Seed, Rng.StableHash(site.Id), RngPurpose.Farm, RandomStart));
        world.SavedMachines?.Apply(world, this, site, m);
        if (site.LevelMachine && m.Farm is { } loadedFarm) SpreadPlants(world, site.Id, loadedFarm);
        return m;
    }

    /// <summary>
    /// A new machine of the site's record (null: the record is no machine): empty, a farm freshly planted.
    /// </summary>
    Machine? Create(World world, BuildSite site)
    {
        if (Data(site.Record)is not { } data)
            return null;
        Inventory? shared = site.LevelMachine && FixtureRegistry.TownMachineParent(site) is not null
            && world.Fixtures.Find(site.Id) is { Contents: not null } fixture && fixture.RecordId == site.Record ? fixture.Contents : null;
        var m = new Machine
        {
            Site = site.Id,
            Data = data,
            Position = site.Position,
            WindRotor = data.IsWind && _db.Find(site.Record)is { } record ? Meitou.Data.World.WorldObjectLayout.WindRotor(_db, record, site.Position) : null,
            Inputs = [..data.Inputs.Select(i => new InputSlot(i))],
            Output = data.Output is { } o ? new OutputSlot(o) : null,
            Storage = data.HasInventory ? shared ?? new Inventory(data.StorageWidth, data.StorageHeight)
            {
                StackBonusMult = data.StackBonusMult,
                Limited = data.StorageLimit.Count > 0
            }

            : data.IsFurnace ? shared ?? FurnaceGrid() : null,
            Farm = data.Farm is { } fd ? new FarmState(FarmLayout.Count(fd)) : null,
            Craft = data.IsCrafting ? new CraftState() : null,
            PowerOn = site.Complete,
            Status = (byte)(data.IsProducer ? 2 : 0),
        };
        var p = site.Position;
        if (data.Farm is { } farm)
        {
            // Every farm alike (FUN_1400e8420 -> FUN_1400e82a0 -> ProductionBuilding::setupResources FUN_14029c670): a non-player farm gets
            // ProductionBuilding's 0 -> 0.5 fallback before FertilityFactor (FUN_1400e4320), the fertility effect 0 of a hydroponic one makes the
            // ground matter only at or below the minimum, the biome's water usage applies, and the crop match is the biome's unless the farm stands
            // inside a building.
            float fertility = _resources.Value(MachineData.GroundResource, p.X, p.Y, p.Z);
            if (fertility == 0 && !world.IsPlayerFaction(site.Owner)) fertility = 0.5f;
            m.Yield = farm.FertilityFactor(fertility);
            m.Indoors = IsIndoors(data, site);
            m.CropMatch = _resources.CropMatch(farm, p.X, p.Z, m.Indoors);
            m.WaterRate = farm.ConsumptionRate / MachineData.DaySeconds * _resources.WaterUsage(p.X, p.Z);
            Replant(world, m);
            // Native machine keys, when present, are applied after creation and replace this level farm's unsaved start.
            if (site.LevelMachine && m.Farm is { } planted)
                planted.Growth = Rng.Float(Rng.Hash(world.Seed, Rng.StableHash(site.Id), RngPurpose.Farm, RandomStart));
        }
        else if (data.Resource != 0)
        {
            m.Yield = IsNatural(site.Id) ? _resources.NodeYield(data.Resource, p) : _resources.Yield(data.Resource, p);
            if (!IsNatural(site.Id) && m.Yield == 0 && !world.IsPlayerFaction(site.Owner))
                m.Yield = 0.5f;
        }

        return m;
    }

    /// <summary>
    /// Machines follow the sites: a complete player site gets one, and so does an unfinished fuel generator or battery (<see cref="Unfinished"/>);
    /// a gone site loses its own (items dropped where it stood).
    /// </summary>
    void Sync(World world)
    {
        var reg = world.Buildings;
        foreach (var site in reg.All)
        {
            if (!site.LevelMachine && world.IsPlayerFaction(site.Owner) && site.WallParent is null && world.Machines.Find(site.Id) is null
                && Data(site.Record) is { } data)
            {
                if (site.Complete) Ensure(world, site);
                else if (PanelsUnfinished(data)) Unfinished(world, site);
            }
        }

        if (world.Machines.Count == 0)
            return;
        List<(Machine, BuildSite)>? swapped = null;
        foreach (var m in world.Machines.All)
            if (Site(world, m.Site)is { } s && s.Record != m.Data.Id && !IsNatural(s.Id))
                (swapped ??= []).Add((m, s));
        if (swapped is not null)
            foreach (var(m, s)in swapped)
                Rebuild(world, m, s);
        List<Machine>? gone = null;
        foreach (var m in world.Machines.All)
            if (Site(world, m.Site) is null && !RockAwaited(m.Site)) (gone ??= []).Add(m);
        if (gone is null) return;
        foreach (var m in gone)
        {
            DropAll(world, m);
            world.Machines.Remove(m.Site);
            _sweep = true;
        }
    }

    /// <summary>
    /// Whether a site of <paramref name="data"/> gets its machine before it is finished: a fuel generator or battery, whose panel draws its power rows,
    /// Workers, Efficiency and Power switch with no completion test (GeneratorBuilding slot 40 <c>FUN_1402ffeb0</c>, <b>Verified</b>).
    /// </summary>
    static bool PanelsUnfinished(MachineData data) => data.IsBattery || data.IsGenerator && !data.IsWind;

    /// <summary>
    /// Makes the machine of an unfinished site, switched off: the UseableStuff constructor leaves <c>power on</c> 0 and only completion (slot 72
    /// <c>FUN_140562340</c>), the switch and loading write it (slot 99 <c>FUN_1402973f0</c>, <b>Verified</b>); completion switches it on
    /// (<see cref="Construction.ConstructionSystem"/>).
    /// </summary>
    void Unfinished(World world, BuildSite site) => Ensure(world, site);

    /// <summary>
    /// The machine of a building upgraded or downgraded in place (docs/game/buildings-production.md "Upgrades"; engine reading: the original keeps
    /// the one object and its inventory) is made anew for its new record and keeps what the old one held: input and output stock of the same items,
    /// the storage's items (what no longer fits drops at the building), a farm's growth state (plants by index; the new layout's extra plants as
    /// replanted), a bench's queue and finished items, and the power settings. The rest drops on the ground.
    /// </summary>
    void Rebuild(World world, Machine old, BuildSite site)
    {
        if (Create(world, site) is not { } m)
        {
            DropAll(world, old);
            world.Machines.Remove(old.Site);
            _sweep = true;
            return;
        }

        var at = old.Position;
        void Drop(ItemInstance? item) { if (item is not null) world.GroundItems.Drop(item, at, 0); }
        foreach (var i in old.Inputs)
        {
            foreach (var stray in i.Strays) Drop(_items.Create(stray.Item, stray.Count));
            if (i.Count <= 0) continue;
            if (Array.Find(m.Inputs, n => n.Item == i.Item) is { } into) { into.Count += i.Count; into.Level = Math.Max(into.Level, i.Level); }
            else Drop(_items.Create(i.Item, i.Count));
        }

        if (old.Output is { Count: > 0 } o)
        {
            if (m.Output is { } no && no.Recipe.Item == o.Recipe.Item) { no.Count = o.Count; no.Progress = o.Progress; }
            else Drop(_items.Create(o.Recipe.Item, o.Count));
        }

        if (old.Storage is { } store)
        {
            foreach (var item in store.Items.ToList())
                if (m.Storage is not { } into || !into.Add(item)) Drop(item);
        }

        if (old.Farm is { } of && m.Farm is { } nf)
        {
            for (int i = 0; i < Math.Min(of.Plants.Length, nf.Plants.Length); i++) nf.Plants[i] = of.Plants[i];
            (nf.Growth, nf.Death, nf.Start, nf.Harvested, nf.HarvestProgress, nf.ClearProgress, nf.Status, nf.Plantings, nf.Rolls)
                = (of.Growth, of.Death, of.Start, Math.Min(of.Harvested, nf.Plants.Length), of.HarvestProgress, of.ClearProgress, of.Status,
                    of.Plantings, of.Rolls);
        }

        if (old.Craft is { } oc)
        {
            if (m.Craft is { } nc)
            {
                nc.Queue.AddRange(oc.Queue);
                nc.QueueRevision = oc.QueueRevision + 1;
                nc.Done.AddRange(oc.Done);
                (nc.Repeat, nc.Bound, nc.Rolls) = (oc.Repeat, oc.Bound, oc.Rolls);
            }
            else foreach (var item in oc.Done) Drop(item);
        }

        (m.PowerOn, m.GetsBattery, m.Charge, m.Broken) = (old.PowerOn, old.GetsBattery, old.Charge, old.Broken);
        if (m.Data.IsStorage) (m.PutPriority, m.TakePriority) = (old.PutPriority, old.TakePriority);
        world.Machines.Replace(m);
        _sweep = true;
    }

    /// <summary>
    /// Puts what a removed machine held on the ground at its last position (engine choice: the original's dismantle leaves items too, the details are
    /// Unknown).
    /// </summary>
    void DropAll(World world, Machine m, bool includeStorage = true)
    {
        var at = m.Position;
        void Drop(ItemInstance? item) { if (item is not null) world.GroundItems.Drop(item, at, 0); }
        foreach (var i in m.Inputs)
        {
            foreach (var stray in i.Strays) Drop(_items.Create(stray.Item, stray.Count));
            if (i.Count > 0) Drop(_items.Create(i.Item, i.Count));
        }

        if (m.Output is { Count: > 0 } o) Drop(_items.Create(o.Recipe.Item, o.Count));
        if (includeStorage && m.Storage is { } s) foreach (var item in s.Items.ToList()) Drop(item);
        if (m.Craft is { } c) foreach (var item in c.Done) Drop(item);
    }

    #region Work sites

    /// <summary>
    /// The work site lists last handed out (<see cref="WorkSitesView"/>).
    /// </summary>
    readonly WorkSiteViews _workSites = new();

    /// <summary>
    /// Every site a job of a living player character names (its perma-job list), once each in the order first named: player buildings, natural
    /// resource nodes, town machines, dummies and seats; a site that no longer resolves is left out. The same list while unchanged. Serial (the
    /// publish).
    /// </summary>
    public IReadOnlyList<WorkSiteSnapshot> WorkSitesView(World world)
    {
        ArgumentNullException.ThrowIfNull(world);

        return _workSites.Of(world, this);
    }

    /// <summary>The local presentation maps job metadata to the same revisioned shape used by authorized remote views.</summary>
    public IReadOnlyList<WorkSiteView> LocalWorkSitesView(World world)
    {
        ArgumentNullException.ThrowIfNull(world);

        return _workSites.Local(world, this);
    }

    /// <summary>
    /// The snapshot of the work site <paramref name="id"/>; null when it does not resolve.
    /// </summary>
    internal WorkSiteSnapshot? WorkSiteOf(World world, string id, WorkSiteSnapshot? previous)
    {
        if (Site(world, id) is not { } site) return null;

        string name = site.Name.Length > 0 ? site.Name : _db.Find(site.Record)?.Name ?? site.Record;
        var kind = WorkSiteViews.KindOf(world, id, site);
        ulong revision = world.BuildingRevision(site);
        if (previous is not null && SameWorkSite(previous, id, site, name, kind, revision)) return previous;

        return new WorkSiteSnapshot(id, site.Record, name, kind, site.Owner, site.Position) { SiteRevision = revision };
    }

    /// <summary>
    /// Compares all fields of a previously projected work site.
    /// </summary>
    static bool SameWorkSite(WorkSiteSnapshot previous, string id, BuildSite site, string name, WorkSiteKind kind, ulong revision) =>
        (previous.Id, previous.Record, previous.Name, previous.Kind, previous.Owner, previous.Position, previous.SiteRevision)
        == (id, site.Record, name, kind, site.Owner, site.Position, revision);

    #endregion

    #region Orders and the operators' walk

    /// <summary>
    /// The gunner spots of the player's turrets, as their walks found them, with each turret's marker (its usage node), <c>use range</c> and
    /// whether the spot was found on the stand-in of a zone whose navmesh was not loaded (<see cref="IWalkability.AwaitsMesh"/>; derived from the
    /// site and the ground; not saved, not hashed).
    /// </summary>
    readonly Dictionary<string, (Vector3 Spot, Meitou.Data.World.TurretPost Post, bool Provisional)> _turretSpots = [];

    /// <summary>
    /// The seats that play a bed's clip, lain on at their use nodes with <see cref="World.SeatBedFix"/>.
    /// </summary>
    readonly SeatBeds _seatBeds;

    /// <summary>
    /// The clip a turret's gunner holds.
    /// </summary>
    public const string TurretClip = "combatstance";

    /// <summary>
    /// Each building record's use nodes in its own frame (<see cref="Locks.FixtureRegistry.UseNodes"/>), none for a record without them
    /// (<see cref="UseNodeMarker"/>; read from the game data, not saved, not hashed).
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Vector3[]> _useNodes = new(StringComparer.Ordinal);

    /// <summary>
    /// How far from a point <see cref="SameRoom"/> looks for the walkable face under it (engine choice: a worker or a node stands on one).
    /// </summary>
    const float RoomFaceReach = 10;

    /// <summary>
    /// The characters an order names, else the player's selection.
    /// </summary>
    static IReadOnlyList<CharacterId> Who(World world, IReadOnlyList<CharacterId> ids) => ids.Count > 0 ? ids : world.Player.Selection.ToArray();

    /// <summary>
    /// Applies the player's commands: operating, turret and prospecting orders, the job lists, putting into and taking out of machines, research,
    /// crafts, power and furnaces, the camera focus.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        foreach (var command in commands)
        {
            switch (command)
            {
                case InspectBuildingCommand { Instance: { } instance }:
                    if (Site(world, instance) is { Complete: true } inspected) Ensure(world, inspected);
                    break;
                case OperateOrder order:
                {
                    var site = Site(world, order.Site) ?? TownMachineSite(world, order.Site);
                    if (site is not { Complete: true } || !MayStartWork(world, order, site) || (Ensure(world, site)is not { } machine))
                        break;
                    var table = world.Characters;
                    if (machine.Data.IsStorage && !machine.Data.Operable)
                    {
                        foreach (var id in world.CommandCharacters(order, order.Characters))
                            if (table.TryResolveNext(id, out int hauler))
                                PlayerOrders.Give(world, hauler, Clicked(world, TaskType.OperateStorage, site, order), order.Queued);
                        break;
                    }

                    if (!(machine.Data.Operable || machine.Data.IsTraining || IsSeat(machine)))
                        break;
                    var row = OperateRow(machine);
                    foreach (var id in world.CommandCharacters(order, order.Characters))
                        if (table.TryResolveNext(id, out int slot) && PlayerOrders.Give(world, slot, Clicked(world, row, site, order), order.Queued)is { Posted: true })
                            break;
                    break;
                }

                case UseTurretOrder turret:
                    UseTurret(world, turret);
                    break;
                case ProspectOrder prospect:
                    ProspectBegin(world, prospect);
                    break;
                case AddJob add:
                    AddJobs(world, add);
                    break;
                case AddOrderJob add:
                    AddOrderJobs(world, add);
                    break;
                case DisposeCorpseOrder dispose:
                    GiveDisposal(world, dispose);
                    break;
                case RemoveJob remove:
                    RemoveJobAt(world, remove);
                    break;
                case MoveJob move:
                    MoveJobTo(world, move);
                    break;
                case PutInMachine put:
                    Put(world, put);
                    break;
                case TakeFromMachine take:
                    Take(world, take);
                    break;
                case ArrangeMachine arrange:
                    Arrange(world, arrange);
                    break;
                case FocusCommand look:
                    _focuses[look.Issuer ?? PlayerId.Local] = look.Position;
                    break;
                case QueueResearch queue when CommandResearch(world, queue) is { } faction:
                    Queue(world, queue.Research, faction.Index, queue.Issuer);
                    break;
                case CancelResearch cancel when CommandResearch(world, cancel) is { } faction:
                    CancelQueuedResearch(faction.Research, cancel.Research);
                    break;
                case MoveResearch move:
                    MoveResearchTo(world, move);
                    break;
                case QueueCraft craft:
                    QueueCraft(world, craft);
                    break;
                case CancelCraft cancel:
                    CancelCraft(world, cancel);
                    break;
                case MoveCraft moveCraft:
                    MoveCraft(world, moveCraft);
                    break;
                case RepeatCrafts repeat:
                    if (MayControlMachine(world, repeat, repeat.Site) && world.Machines.Find(repeat.Site)?.Craft is { } state)
                    {
                        state.Repeat = repeat.Repeat;
                        world.Machines.Touch();
                    }

                    break;
                case SetMachinePower set when MayControlMachine(world, set, set.Site) && world.Machines.Find(set.Site)is { } powered:
                    if (set.PowerOn is { } on)
                        powered.PowerOn = on;
                    if (set.GetsBattery is { } battery && powered.Data.IsConsumer)
                        powered.GetsBattery = battery;
                    world.Machines.Touch();
                    break;
                case SetStoragePriority set:
                    SetStoragePriority(world, set);
                    break;
                case IncinerateFurnace burn when MayControlMachine(world, burn, burn.Site) && world.Machines.Find(burn.Site)is { Data.IsFurnace: true } furnace:
                    Incinerate(furnace);
                    world.Machines.Touch();
                    break;
            }
        }
    }

    /// <summary>
    /// The order a quick Use gives on machine <paramref name="m"/>: 97 on a training dummy, 152 Auto-Haul on an automatic machine (raw
    /// <c>max operators</c> 0, docs/game/ui-input.md "Building picking and selection"), else 87.
    /// </summary>
    static TaskType OperateRow(Machine m)
    {
        if (m.Data.IsTraining) return TaskType.UseTrainingDummy;

        return m.Data.IsAutomatic && m.Data.Operable ? TaskType.OperateAutomaticMachinery : TaskType.OperateMachinery;
    }

    /// <summary>
    /// The nearest able one of the order's characters mans the turret, the player's or a town's (<see cref="TownMachineSite"/>; the original's
    /// <c>Task_UseTurret</c>): it operates it, walking to its gunner spot (engine choice: one gunner, the original's pick among several is Unknown);
    /// someone else at it already: "is already in use".
    /// </summary>
    void UseTurret(World world, UseTurretOrder order)
    {
        if (Site(world, order.Site)is not { Complete: true } site || !MayStartWork(world, order, site) || TurretPostOf(world, site) is not { } post || Ensure(world, site)is not { } m)
            return;
        var spot = Ai.AiSystem.TurretSpot(world, post);
        var table = world.Characters;
        int best = -1;
        float bestGap = float.MaxValue;
        foreach (var id in world.CommandCharacters(order, order.Characters))
            if (table.TryResolveNext(id, out int slot) && table.Cold(slot)is { } cold && AbleToMan(cold) && TaskStart.Eligible(world, cold, TaskType.UseTurret) && MayWork(world, cold, site) && Gap(table.Next[slot].Position, spot)is var gap && gap < bestGap)
                (best, bestGap) = (slot, gap);
        if (best >= 0) PlayerOrders.Give(world, best, Clicked(world, TaskType.UseTurret, site, order), order.Queued);
    }

    /// <summary>
    /// The <paramref name="row"/> order on <paramref name="site"/> that <paramref name="order"/> gives, made at the site on the terrain when it came
    /// from a right click on it (<see cref="OrderEntry.AtBuilding"/>).
    /// </summary>
    OrderEntry Clicked(World world, TaskType row, BuildSite site, OrderCommand order) =>
        world.BindOrder(order, new OrderEntry(row, this) { Site = site.Id, TaskPoint = OrderEntry.AtBuilding(world, order, site.Position) });

    /// <summary>
    /// The orders of machines (operate 87, training 97, turret gunner 146, a haul trip to a storage 124) and prospecting (150), anyone's (the order
    /// giver and the tasks test no faction: a worked bench counts for the player's research only when the player owns it, the storages are the
    /// worker's faction's, <see cref="StoresFor"/>, and a prospect's result goes to the Prospecting window, <c>Task_Prospecting</c>): on a complete
    /// site that has its machine (or a turret's post), else the order is gone (<see cref="OrderVerdict.Gone"/>); a growing watered farm needs no
    /// work (<see cref="FarmNeedsNoWork"/>, state 73 blocked with no failure line); one already working that machine needs nothing more; the
    /// character must be able to work (<see cref="Able"/>; a gunner <see cref="AbleToMan"/>), the machine have a free operator place ("is already in
    /// use", posted) and, to operate or man it (rows 87 and 146), power (state 93, <see cref="Powered"/>; its text "It needs electricity." said); a
    /// prospector must not swim.
    /// </summary>
    OrderCheck IOrderOwner.CanRun(World world, int slot, OrderEntry order)
    {
        var cold = world.Characters.Cold(slot)!;
        if (!world.ValidOrderOrQuery(slot, order))
            return OrderCheck.Gone;
        if (order.Row == TaskType.Prospecting)
            return Able(cold) && cold.WaterState != 3 ? OrderCheck.Run : OrderCheck.Blocked();
        if (order.Site is not { } id || Site(world, id) is not { Complete: true } site || world.Machines.Find(id) is not { } m || order.Row == TaskType.UseTurret && TurretPostOf(world, site) is null)
            return OrderCheck.Gone;
        if (!MayWork(world, cold, site) || order.SourceCommand is SiteWorkCommand command && !MayStartWork(world, command, site))
            return OrderCheck.Gone;
        if (order.Row == TaskType.OperateStorage)
        {
            if (!m.Data.IsStorage || m.Storage is null) return OrderCheck.Gone;
            return Able(cold) ? OrderCheck.Run : OrderCheck.Blocked();
        }
        if (order.Row == TaskType.OperateMachinery && FarmNeedsNoWork(m)) return OrderCheck.Blocked();
        if (order.Row == TaskType.OperateMachinery && EmptyUnfilled(world, site, m, cold))
            return OrderCheck.Blocked(LocText.Tr(StateFailureLines.Of(StateType.MachineHasEmptyInputs)!));
        if (cold.OperateSite == id) return OrderCheck.Run;
        if (order.Row == TaskType.UseTurret ? !AbleToMan(cold) : !Able(cold)) return OrderCheck.Blocked();
        if ((IsSeat(m) && SeatOccupied(world, site)) || OperatorsOf(world, id) >= m.Data.MaxOperators)
            return OrderCheck.Blocked($"{world.ShownName("place", site.Record, site.Name)} is already in use.", posted: true);

        return Unpowered(world, order, site, m) ? OrderCheck.Blocked(LocText.Tr("It needs electricity.")) : OrderCheck.Run;
    }

    /// <summary>
    /// Row 87's <c>!62</c> (<c>machineHasEmptyInputs</c>, building slot 149: <c>FUN_140298b70</c> for the production family, crafting benches
    /// included, <b>Verified</b> by the vtables; a farm's is its own) that the operator cannot meet: an input is empty (<see cref="Machine.HasEmptyInputs"/>)
    /// and it neither carries the item nor, with AutoHaul, can fetch it (<see cref="Supplied"/>, the engine reading of the plan's 93 Filling
    /// machine). The plan step ends a running 87 when its list B fails (row 87 has no <c>+0x16</c>; docs/game/buildings-production.md "Blocked output").
    /// </summary>
    bool EmptyUnfilled(World world, BuildSite site, Machine m, CharacterCold cold) =>
        m.Farm is null && m.HasEmptyInputs && !Supplied(world, site, m, cold);

    /// <summary>
    /// Whether the order operates or mans a machine (rows 87 and 146, which need state 93) that has no power (<see cref="Powered"/>).
    /// </summary>
    bool Unpowered(World world, OrderEntry order, BuildSite site, Machine m) =>
        order.Row is TaskType.OperateMachinery or TaskType.UseTurret && !Powered(world, site, m);

    /// <summary>
    /// A loaded order's missing machine is made as the live order makes it (<see cref="Inputs"/>): an older save may lack a rock's machine,
    /// and town dummies and seats are made on demand. Without it <see cref="IOrderOwner.CanRun"/> drops the order (#598).
    /// </summary>
    void IOrderOwner.Restored(World world, OrderEntry order)
    {
        if (order.Site is { } id && Site(world, id) is { Complete: true } site) Ensure(world, site);
    }

    /// <summary>
    /// Starts the order's task (prospecting, a storage haul, operating a machine).
    /// </summary>
    void IOrderOwner.Start(World world, int slot, OrderEntry order)
    {
        if (!world.ValidOrder(slot, order))
            return;
        if (!((IOrderOwner)this).CanRun(world, slot, order).CanRun)
            return;
        var table = world.Characters;
        switch (order.Row)
        {
            case TaskType.Prospecting:
                if (table.Next[slot].Task != (byte)CharacterTask.Prospect)
                    TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Prospect, TaskType.Prospecting, TaskSource.Order)); // one at it keeps its progress
                break;
            case TaskType.OperateStorage:
                TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Haul, TaskType.OperateStorage, TaskSource.Order) { Site = order.Site });
                break;
            default:
                if (table.Cold(slot)!.OperateSite != order.Site)
                    TaskStart.Start(world, slot, new TaskRequest(CharacterTask.Operate, order.Row, TaskSource.Order) { Site = order.Site });
                break;
        }
    }

    /// <summary>
    /// A turret site's post (its functionality's <c>use range</c> and <c>gun turret</c>): a town turret's own (its level state's floor and mount,
    /// which its <c>townwork:</c> site lacks), else the placed building's; null for a building that is no turret.
    /// </summary>
    Meitou.Data.World.TurretPost? TurretPostOf(World world, BuildSite site)
    {
        if (site.LevelMachine && TownBuildingOf(world, site.Id) is { Building.Turret: { } town }) return town;

        return PlacedTurrets.PostOf(_db, site);
    }

    /// <summary>
    /// Where a character at <paramref name="from"/> walks to for a machine, and the height of the floor it walks on: a turret's gunner spot
    /// (<see cref="Ai.AiSystem.TurretSpot"/>); a rock's walk point on the walker's side (<see cref="RockGoal"/>); else the spot on the machine's
    /// floor within its use range nearest the walker (<see cref="SiteReach.WorkSpot"/>), which <see cref="AtSite"/> then passes: furniture cuts a
    /// hole in the floor's navmesh, and a walk to the place itself could end on a stair beside it, short of the height test.
    /// </summary>
    Vector3 GoalOf(World world, BuildSite site, Machine m, Vector3 from)
    {
        if (m.Data.Function == Meitou.Data.World.ObjectRanges.TurretFunction && TurretPostOf(world, site) is { } post)
        {
            var spot = AiSystem.TurretSpot(world, post);
            _turretSpots[site.Id] = (spot, post, world.Walkability.AwaitsMesh(post.Position.X, post.Position.Z));
            return spot;
        }

        if (_naturalBounds.ContainsKey(site.Id)) return RockGoal(world.Walkability, site.Position, from);

        float limit = SiteReach.HeightLimit(world.Fixtures.DoorsByBuilding[site.Id].Any(), SiteReach.InBuilding(site));
        if (UseNodeMarker(world, site, from, limit) is { } node) return node;

        bool InRoom(Vector3 at) => world.Sight.InRoomOfSite(site, world.Sight.PlaceAt(at));
        return SiteReach.WorkSpot(world.Walkability, Settings.EdgeGap, site, site.Position.Y, limit, m.Data.UseRange, from, InRoom);
    }

    /// <summary>
    /// A machine's position marker (<c>Building::getPositionMarker</c>, docs/game/buildings-production.md "Work distance"): of two or more use nodes,
    /// the one nearest <paramref name="from"/> that a worker can stand on at the machine's floor (within <paramref name="heightLimit"/> of it); null
    /// with fewer than two (the original takes the construction position) or when none can be stood on (engine choice, for the original's bad-node
    /// map, which skips a node a walk to which proved impossible), and the footprint's rule then stands. Asked by <see cref="AtSite"/> for each
    /// operator every tick and by <see cref="GoalOf"/>: a few node transforms and usually one surface test, nothing allocated.
    /// </summary>
    Vector3? UseNodeMarker(World world, BuildSite site, Vector3 from, float heightLimit)
    {
        var nodes = _useNodes.GetOrAdd(site.Record, ReadUseNodes, _db);
        if (nodes.Length < 2) return null;

        Span<bool> refused = stackalloc bool[nodes.Length];
        for (int tries = 0; tries < nodes.Length; tries++)
        {
            int best = -1;
            float bestD = float.MaxValue;
            for (int k = 0; k < nodes.Length; k++)
            {
                if (refused[k]) continue;
                float d = Vector3.DistanceSquared(site.Position + Vector3.Transform(nodes[k], site.Rotation), from);
                if (d < bestD) (best, bestD) = (k, d);
            }

            // None left (or every distance NaN, a broken position).
            if (best < 0) return null;

            var at = site.Position + Vector3.Transform(nodes[best], site.Rotation);
            if (SiteReach.OnFloor(world.Walkability, at.X, at.Z, site.Position.Y, heightLimit, out float y))
                return new Vector3(at.X, y, at.Z);
            refused[best] = true;
        }

        return null;
    }

    /// <summary>
    /// The use nodes of building record <paramref name="id"/> in its own frame, none for a record without them (<see cref="_useNodes"/>).
    /// </summary>
    static Vector3[] ReadUseNodes(string id, GameDatabase db) =>
        db.Find(id) is { } record && Locks.FixtureRegistry.UseNodes(db, record) is { } nodes ? [.. nodes.Select(u => u.At)] : [];

    /// <summary>
    /// Whether <paramref name="a"/> and <paramref name="b"/> stand on the same building's interior navmesh, or both outside any
    /// (<see cref="IWalkability.InteriorNear"/>). Two closest-face queries, asked by <see cref="AtSite"/> only for a machine inside a building once
    /// the worker is within its reach.
    /// </summary>
    static bool SameRoom(IWalkability walk, Vector3 a, Vector3 b) =>
        string.Equals(walk.InteriorNear(a, RoomFaceReach), walk.InteriorNear(b, RoomFaceReach), StringComparison.Ordinal);

    /// <summary>
    /// Where a rock's operator at <paramref name="from"/> walks to (<c>getPosWithinChoppingRange</c> <c>FUN_14059bf30</c>, the foliage branch,
    /// <b>Verified</b>): <see cref="RockApproach"/> from the rock's position <paramref name="origin"/> toward the walker, put on the navmesh
    /// (<see cref="RockSnap"/>), at the height found there; the rock's position when no surface lies within reach. The rock's middle or position is
    /// no goal: a large rock's lies inside its pile, off the mesh, and no path led there (#1391). The interface's Loot walks there too (#1715).
    /// </summary>
    public static Vector3 RockGoal(IWalkability walk, Vector3 origin, Vector3 from)
    {
        var toward = from - origin;
        var aim = toward.LengthSquared() > 1e-6f ? origin + Vector3.Normalize(toward) * RockApproach : origin;
        return RockSnap(walk, aim) ?? origin;
    }

    /// <summary>
    /// The original's closest navmesh point to a rock's walk aim (<c>FUN_1403a3ac0</c> with the cube <see cref="RockSnapReach"/> and the extent
    /// <see cref="RockSnapExtent"/>, <see cref="RefitSnap"/>) where the walkability knows its faces, else the closest walkable point in
    /// X/Z (<see cref="WalkableSpots.Closest"/>); null when there is none. The faces are taken out to the cube plus the clearance step's largest box
    /// and its edge reach (5 extents), which may lie round a point found at the cube's side.
    /// </summary>
    static Vector3? RockSnap(IWalkability walk, Vector3 aim)
    {
        if (walk.SurfaceFaces(aim, RockSnapReach + 5 * RockSnapExtent) is { } faces)
            return RefitSnap.Snap(faces, aim, RockSnapReach, RockSnapExtent);
        if (!WalkableSpots.Closest(walk, new Vector2(aim.X, aim.Z), RockSnapReach, out var spot)) return null;

        return new Vector3(spot.X, walk.GroundHeight(spot.X, spot.Y, aim.Y), spot.Y);
    }

    /// <summary>
    /// Sends an operator towards <paramref name="goal"/> (<see cref="GoalOf"/>) on the goal's floor (a turret's gunner spot's own).
    /// </summary>
    void WalkToSite(ref CharacterHot n, CharacterCold cold, BuildSite site, Vector3 goal)
    {
        cold.PathFailed = false;   // a failure from before is not this walk's
        n.Goal = new Vector2(goal.X, goal.Z);
        n.Flags |= (ushort)MoveFlags.NeedPath;
        (cold.GoalHeight, cold.GoalHeightAt) = (goal.Y, n.Goal);
    }

    /// <summary>
    /// A character that can work: awake, not carried. Carrying someone is no gate: no production row but 146 Turret gunner has
    /// IS_CARRYING_SOMETHING 47 in list B, and <c>Task_OperateMachine</c> reads no carrying (docs/game/carry-loot.md "A carrier in a fight"; #915).
    /// A fight is no gate: an order's new task ends it (<see cref="TaskStart.Start"/>; docs/game/combat.md "Fight lifecycle and orders"), and a
    /// fight that starts ends the work the same way. Nor is a cage: no production row registers the imprisoned or chained repertoire
    /// (<see cref="TaskStart.Eligible"/>), and a caging ends the task (<see cref="Locks.FixtureRegistry.Imprison"/>).
    /// </summary>
    static bool Able(CharacterCold cold) =>
        cold.Medical is not { Incapacitated: true } && cold.CarriedBy.IsNone;

    /// <summary>
    /// <see cref="Able"/> for a turret: 146 Turret gunner's list B has !47, so a carrier mans none.
    /// </summary>
    static bool AbleToMan(CharacterCold cold) => Able(cold) && cold.Carrying.IsNone;

    /// <summary>
    /// <see cref="Able"/> for a list job of <paramref name="type"/>: a carrier takes up none while its lift or put-down plays on past the order
    /// (the lift order leaves the queue at the attach) or while it delivers on an errand, nor 234 Turret guard (planned through 146).
    /// </summary>
    static bool AbleFor(CharacterCold cold, TaskType type, CharacterTask task, bool onErrand) =>
        Able(cold) && (cold.Carrying.IsNone || !onErrand && task is not (CharacterTask.PickUp or CharacterTask.PutDown)
            && type != TaskType.ManATurretPlayerJob);

    /// <summary>
    /// The characters operating the site; at a town training dummy also the residents pretend-operating it (row 221, <see cref="PretendsAt"/>),
    /// users of the same machine as its trainees are (<c>Task_OperateMachine</c> treats a dummy as any machine, #996).
    /// </summary>
    static int OperatorsOf(World world, string site)
    {
        var table = world.Characters;
        var dummy = DummyAt(world, site);
        int n = 0;
        for (int i = 0; i < table.HighWater; i++)
        {
            if (table.Next[i].Alive && table.Cold(i) is { } cold && Operates(in table.Next[i], cold, site, dummy)) n++;
        }

        return n;
    }

    /// <summary>
    /// The town training dummy that <paramref name="site"/> is, whose pretend-users count as its operators (<see cref="OperatorsOf"/>); null for
    /// any other site.
    /// </summary>
    static Locks.Fixture? DummyAt(World world, string site) =>
        world.Fixtures.Find(site) is { Kind: Locks.FixtureKind.Training } f ? f : null;

    /// <summary>
    /// Whether a living character counts as an operator of <paramref name="site"/> (<see cref="OperatorsOf"/>): on the operate task for it, posted
    /// there, or pretend-operating <paramref name="dummy"/> (<see cref="DummyAt"/>).
    /// </summary>
    static bool Operates(in CharacterHot n, CharacterCold cold, string site, Locks.Fixture? dummy)
    {
        bool job = n.Task == (byte)CharacterTask.Operate && cold.OperateSite == site;
        return job || cold.Ai?.WorkPost?.RuntimeKey == site || dummy is not null && PretendsAt(in n, cold, dummy);
    }

    /// <summary>
    /// Whether a resident stands at training dummy <paramref name="dummy"/> pretend-operating it (<see cref="Ai.AiMind.PretendAt"/>, there as
    /// <see cref="HomePretenders"/> has it).
    /// </summary>
    static bool PretendsAt(in CharacterHot n, CharacterCold cold, Locks.Fixture dummy) =>
        cold.Ai is { PretendAt: { Kind: Meitou.Data.World.HomeSpotKind.Training } spot, Behaviour: Ai.AiBehaviour.Sit }
        && (CharacterTask)n.Task == CharacterTask.Idle && spot.Position == dummy.Position;

    /// <summary>
    /// The characters operating machine <paramref name="site"/> on a job (task Operate).
    /// </summary>
    internal static int JobOperatorsOf(World world, string site)
    {
        var table = world.Characters;
        int n = 0;
        for (int i = 0; i < table.HighWater; i++)
            if (table.Next[i].Alive && table.Next[i].Task == (byte)CharacterTask.Operate && table.Cold(i)?.OperateSite == site) n++;
        return n;
    }

    /// <summary>
    /// Whether the player-built machine <paramref name="site"/> has power, as its operator needs (<see cref="Powered(World, BuildSite, Machine)"/>);
    /// false for one that is not there.
    /// </summary>
    internal bool Powered(World world, string site) =>
        world.Buildings.Find(site) is { } built && world.Machines.Find(site) is { } m && Powered(world, built, m);

    /// <summary>
    /// The ground distance between two points.
    /// </summary>
    static float Gap(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X, dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>
    /// Building slot 59 (<c>isIndoors</c>, <b>Verified</b>): a machine whose record is interior furniture and which stands in a building. One rule
    /// for the power tick, a light's work and a farm's crop match and rain.
    /// </summary>
    static bool IsIndoors(MachineData data, BuildSite? site) => data.InteriorFurniture && site is { Parent: not null, Outside: false };

    /// <summary>
    /// Whether the operator is at the machine: a turret's gunner at its spot or within the turret's reach (<see cref="TurretReach"/>), a rock's
    /// within <see cref="RockReach"/> of its footprint or stopped at its walk's end (<see cref="AtRockWalkEnd"/>), else within reach of the site; a
    /// gunner also on the turret's floor, a machine's operator at the site's height.
    /// </summary>
    bool AtSite(World world, in CharacterHot n, BuildSite site, Machine m)
    {
        // Stowed in a carrier's closed space (Meitou, docs/modding.md "Carriers"): only a turret is used, manned from within its use range
        // of where it stands now and on the deck's floor (a floor's height limit: with the open ground's, a gunner standing on the ground under
        // the deck manned it); the other machines wait for the deck to open.
        if (site.Stowed)
        {
            if (m.Data.Function != Meitou.Data.World.ObjectRanges.TurretFunction || TurretPostOf(world, site) is not { } carried) return false;

            return SiteReach.Within(n, Gap(n.Position, site.Position), carried.UseRange)
                && MathF.Abs(n.Position.Y - site.Position.Y) < SiteReach.HeightLimit(door: false, inBuilding: true);
        }

        // A turret's gunner walks to its spot (once its walk has found it) and mans the turret from its spot or from within the turret's reach
        // (TurretReach: its use range of the marker, doubled when stopped, on the turret's floor; AI::isWithinChoppingRange has no settle slack, and
        // a 150 slack let gunners man turrets from 15 m off, #580).
        if (_turretSpots.TryGetValue(site.Id, out var turret))
        {
            bool stopped = (n.Flags & (ushort)MoveFlags.AnyPath) == 0;
            bool atSpot = Gap(n.Position, turret.Spot) <= AiSystem.TurretSlack && TurretReach.OnFloor(world, n.Position, turret.Post);
            return atSpot || TurretReach.Within(world, n.Position, turret.Post, stopped);
        }

        // A rock: at its footprint (engine choice, #587: the original's use range of the position marker, doubled when stopped, has a copper
        // rock mined from 100 to 200 off its middle), or stopped where its walk ends (RockGoal): a small rock's walk point stands off its footprint,
        // where the original's iron miner arrives by that use range (50, doubled once stopped).
        if (_naturalBounds.TryGetValue(site.Id, out var rock))
            return SiteReach.Within(n, rock.Gap(n.Position), RockReach) || AtRockWalkEnd(n, site);

        // The machine's use range (UseableStuff::getReachRange): from its position marker when it has use nodes (FUN_14059c6d0: the X/Z distance to
        // getPositionMarker), and for one inside a building from the same building's floor as that node (engine choice: the original's worker
        // pressed against the outside of a wall walked round through the door to a bench against the wall's inside, though within reach of its
        // node, #1180); else from its footprint, which stands in for the original's touching the building.
        bool door = world.Fixtures.DoorsByBuilding[site.Id].Any(), inside = SiteReach.InBuilding(site);
        if (UseNodeMarker(world, site, n.Position, SiteReach.HeightLimit(door, inside)) is { } marker)
        {
            return SiteReach.Within(n, Gap(n.Position, marker), m.Data.UseRange) && SiteReach.AtHeight(n, site, door)
                && (!inside || SameRoom(world.Walkability, n.Position, marker));
        }

        // The footprint hull only from the site's room (Perception.SightMap.InRoomOfSite, #2038).
        bool inRoom = world.Sight.InRoomOfSite(site, world.Sight.PlaceAt(n.Position));
        float gap = inRoom ? GapTo(site, n.Position) : SiteReach.Gap(null, site, n.Position);
        if (!SiteReach.Within(n, gap, m.Data.UseRange)) return false;
        return SiteReach.AtHeight(n, site, door) || OffFloor(world, n, site);
    }

    /// <summary>
    /// Whether a rock's operator stands stopped within <see cref="RockApproach"/> of the rock's position in X/Z, plus <see cref="RockReach"/> for the
    /// snap's clearance step (engine choice): there its walk to the point <see cref="RockGoal"/> aims at has ended.
    /// </summary>
    static bool AtRockWalkEnd(in CharacterHot n, BuildSite site) =>
        (n.Flags & (ushort)MoveFlags.AnyPath) == 0 && Gap(n.Position, site.Position) <= RockApproach + RockReach;

    /// <summary>
    /// Whether the character is at the player machine of site <paramref name="siteId"/> (<see cref="AtSite"/>); false when there is none.
    /// </summary>
    internal bool AtMachine(World world, in CharacterHot n, string siteId) =>
        world.Machines.Find(siteId) is { } m && Site(world, siteId) is { } site && AtSite(world, n, site, m);

    /// <summary>
    /// Whether the character reaches machine <paramref name="siteId"/> to open its inventory (the loot order 26): its operators' test
    /// (<see cref="AtSite"/>); for a site stowed in a carrier's closed space, whose machine waits but whose storage is still used (docs/modding.md
    /// "Carriers"), where its items move (<see cref="InTradingReach"/>).
    /// </summary>
    internal bool AtInventory(World world, in CharacterHot n, string siteId)
    {
        if (world.Machines.Find(siteId) is not { } m || Site(world, siteId) is not { } site) return false;

        return site.Stowed ? InTradingReach(site, n.Position) : AtSite(world, n, site, m);
    }

    /// <summary>
    /// The complete site of machine <paramref name="siteId"/> (a player's, a rock's or a town's), whose inventory the loot order (26) opens; null
    /// when there is no such machine.
    /// </summary>
    internal BuildSite? MachineSite(World world, string siteId) =>
        world.Machines.Find(siteId) is not null && Site(world, siteId) is { Complete: true } site ? site : null;

    /// <summary>
    /// Where a character at <paramref name="from"/> walks to reach machine <paramref name="siteId"/>, as its operators do (<see cref="GoalOf"/>); null
    /// when there is no such machine.
    /// </summary>
    internal Vector3? MachineGoal(World world, string siteId, Vector3 from) =>
        world.Machines.Find(siteId) is { } m && Site(world, siteId) is { } site ? GoalOf(world, site, m, from) : null;

    /// <summary>
    /// A character stopped within reach of a site whose height has no floor (furniture placed on an upper storey the navmesh lacks, #388: a Hub
    /// house's storages): its walk gets no nearer, so it counts as there (engine choice; the original's floor test passes on the same floor only).
    /// </summary>
    static bool OffFloor(World world, in CharacterHot n, BuildSite site) =>
        (n.Flags & (ushort)MoveFlags.AnyPath) == 0
        && world.Walkability.FloorNear(site.Position.X, site.Position.Z, site.Position.Y, MovementSystem.FloorSlack) is null;

    /// <summary>
    /// The X/Z gap from <paramref name="from"/> to a site (<see cref="SiteReach.Gap"/>). A rock's BUILDING footprint is not scaled like the rock, so
    /// a rock is measured to its mesh's footprint as placed (engine choice; a circle of its longest half-extent left miners standing off a long
    /// rock's side), else to its position.
    /// </summary>
    float GapTo(BuildSite site, Vector3 from)
    {
        if (!IsNatural(site.Id)) return SiteReach.Gap(Settings.EdgeGap, site, from);
        return _naturalBounds.TryGetValue(site.Id, out var rock) ? rock.Gap(from) : SiteReach.Gap(null, site, from);
    }

    /// <summary>
    /// The yaw from <paramref name="n"/> to a site: a rock's bounds centre (engine choice, as <see cref="GapTo"/>: a rock's origin can lie off its
    /// pile, so facing it turned miners away), else its position.
    /// </summary>
    float FacingTo(in CharacterHot n, BuildSite site)
    {
        var at = _naturalBounds.TryGetValue(site.Id, out var rock) ? rock.Flat : new Vector2(site.Position.X, site.Position.Z);
        return StrictMathF.Atan2(at.X - n.Position.X, at.Y - n.Position.Z);
    }

    /// <summary>
    /// Registers the operate, haul and prospect tasks with the task step, and the walk of order 136 (<see cref="CorpseOrders"/>).
    /// </summary>
    public void RegisterTasks(TaskHandlers tasks)
    {
        tasks.Register(CharacterTask.Operate, this);
        tasks.Register(CharacterTask.Haul, this);
        tasks.Register(CharacterTask.Prospect, this);
        tasks.Register(TaskType.FeedCorpseIntoMachine, (ITaskHandler)CorpseOrders);
    }

    void ITaskHandler.Start(World world, int slot, in TaskRequest request)
    {
        if (request.Task == CharacterTask.Prospect)
        {
            ProspectStart(world, slot);
            return;
        }

        var site = Site(world, request.Site!)!;
        var m = Ensure(world, site)!;
        if (request.Task == CharacterTask.Haul)
            StartHaulTrip(world, slot, site, m, ditch: request.Row == TaskType.DitchAllResources);
        else
            Begin(world, slot, site, m);
    }

    /// <summary>
    /// An operator, hauler or prospector that another task replaces or the Stop order ends lets go of its machine, trip or progress (the task it goes
    /// back to is the new start's).
    /// </summary>
    void ITaskHandler.End(World world, int slot, CharacterTask task, TaskEnd reason)
    {
        var cold = world.Characters.Cold(slot)!;
        if (task == CharacterTask.Prospect)
        {
            cold.Prospecting = null;
            cold.ProspectControl = null;
            return;
        }

        cold.OperateSite = null;
        cold.HaulSite = null;
        cold.HaulFetch = null;
        cold.Operating = false;
        cold.HaulTo = null;
        cold.HaulItem = null;
    }

    /// <summary>
    /// Starts the operate task at the site: the character stands, takes the task and walks to the machine.
    /// </summary>
    void Begin(World world, int slot, BuildSite site, Machine m)
    {
        var table = world.Characters;
        var cold = table.Cold(slot)!;
        if (!MayWork(world, cold, site))
            return;
        ref var n = ref table.Next[slot];
        TaskStart.Stand(table, slot);
        n.Task = (byte)CharacterTask.Operate;
        n.Mode = MoveStart.Start(cold);
        n.TaskTime = 0;
        cold.OperateSite = site.Id;
        cold.WorkAccess = world.Parties.Assets.Bind(cold, site.Id);
        // A gunner holds "combatstance" (Verified, Task_UseTurret FUN_1403474f0), not its functionality's clip.
        cold.OperateClip = m.Data.Function == Meitou.Data.World.ObjectRanges.TurretFunction ? TurretClip : m.Data.Animation;
        cold.OperateTool = m.Data.Tool;
        cold.OperateToolHeld = false;
        cold.OperateFunctionality = m.Data.Function == Meitou.Data.World.ObjectRanges.TurretFunction ? null : m.Data.Functionality;
        cold.OperateHungerRate = m.Data.HungerRate;
        cold.OperateStat = m.Data.Stat;
        cold.HaulSite = null;
        cold.HaulFetch = null;
        cold.Operating = false;
        cold.HaulTo = null;
        cold.HaulItem = null;

        // Row 152's plan is 93 (Task_FillMachine) into the target storage or machine: when the hauler already carries output that a target takes
        // (state 67 already met), go straight there instead of walking back to the automatic machine to take more (#1812).
        bool autoHaul = cold.Running is { Row: TaskType.OperateAutomaticMachinery } && !AutoHaulDropped(cold, site.Id);
        if (autoHaul && OutputStorage(world, site, m, cold, n.Position) is { } carryInto) Go(world, cold, carryInto, null);
        else if (!AtSite(world, n, site, m)) WalkToSite(ref n, cold, site, GoalOf(world, site, m, n.Position));

        _sweep = true;
    }

    /// <summary>
    /// Ends the task of a job, an operator's or a haul trip by itself (serial phases; <see cref="TaskEnd.Done"/>): the character stands idle and the
    /// decision step decides it again. A follow job's follow ends with it (its <see cref="CharacterCold.FollowOrder"/> is dropped).
    /// </summary>
    static void End(World world, int slot)
    {
        var table = world.Characters;
        var cold = table.Cold(slot)!;
        var task = (CharacterTask)table.Next[slot].Task;
        bool followJob = PermaJobs.ListJob(cold, task) is { } job && PermaJobs.Follows(job.Row);
        if (followJob) cold.FollowOrder = CharacterId.None;
        if (followJob || task is CharacterTask.Operate or CharacterTask.Haul or CharacterTask.Sleep) TaskStart.End(world, slot, TaskEnd.Done);
        cold.OperateSite = null;
        cold.BedCommitUntil = 0;
        cold.HaulSite = null;
        cold.HaulFetch = null;
        cold.Operating = false;
        cold.HaulTo = null;
        cold.HaulItem = null;
    }

    /// <summary>
    /// A hauler's walk: to the loose item it fetches, else to its leg's machine; the trip ends when that is gone or the hauler cannot work.
    /// </summary>
    void HaulWalk(World world, int slot, ref CharacterHot n, CharacterCold cold, float dt)
    {
        if (!Able(cold) || cold.HaulTo is not { } destination || Site(world, destination) is not { Complete: true } storage
            || !MayWork(world, cold, storage)) { End(world, slot); return; }
        if (cold.HaulItem is { } item)
        {
            ApproachLoose(world, slot, ref n, cold, item, dt);
            return;
        }

        if (Lingers(cold)) return;
        if (cold.HaulSite is { } to && Site(world, to) is { Complete: true } leg
            && (to == destination || HaulLeg(world, cold, leg)) && world.Machines.Find(to) is { } legMachine)
            Approach(world, slot, ref n, cold, leg, legMachine, dt);
        else End(world, slot);
    }

    /// <summary>
    /// The per-tick walk of the operators to their machines (the job ends for one whose machine is gone).
    /// </summary>
    public void Schedule(World world)
    {
        // The jobs are the decision step's (RegisterSources); with no machine a sleeper of the "Sleep when injured" option still lets go of its bed
        // here once up.
        if (world.Machines.Count == 0 && !_sweep && !(Beds is not null && world.Fixtures.Count > 0 && SquadAiRules.AnyFollow(world, SquadAi.Sleep)))
            return;
        var table = world.Characters;
        float dt = world.TickSeconds;
        for (int i = 0; i < table.HighWater; i++)
        {
            ref var n = ref table.Next[i];
            if (!n.Alive)
                continue;
            var cold = table.Cold(i)!;
            if (n.Task == (byte)CharacterTask.Haul)
            {
                HaulWalk(world, i, ref n, cold, dt);
                continue;
            }

            if (n.Task == (byte)CharacterTask.Sleep)
                continue; // the bed of the "Sleep when injured" option, in OperateSite (BedSystem walks it)
            if (cold.OperateSite is not { } id)
            {
                // A hauler an order took off its job.
                if (cold.HaulSite is not null)
                {
                    cold.HaulSite = null;
                    cold.HaulFetch = null;
                }

                continue;
            }

            if (n.Task != (byte)CharacterTask.Operate)
            {
                cold.OperateSite = null;
                cold.HaulSite = null;
                cold.HaulFetch = null;
                cold.Operating = false;
                if (cold.StaggeredUntil > world.Tick)
                    continue; // a stagger interrupts the work
                continue;
            }

            var site = Site(world, id);
            var m = world.Machines.Find(id);
            if (site is not { Complete: true } || m is null || !Able(cold) || !MayWork(world, cold, site))
            {
                End(world, i);
                continue;
            }

            // A hauling operator walks to its storage instead.
            if (Hauling(world, cold) is { } haul) (site, m) = haul;
            Approach(world, i, ref n, cold, site, m, dt);
        }

        if (world.Machines.Count == 0)
            _sweep = false;
    }

    /// <summary>
    /// Walks a character to a building: at it, its path is dropped; else a path is asked for, again every <see cref="PursuitSystem.RepathSeconds"/>
    /// while it has none. A walk with no way there is the task's end (<see cref="Impossible"/>).
    /// </summary>
    void Approach(World world, int i, ref CharacterHot n, CharacterCold cold, BuildSite site, Machine m, float dt)
    {
        const ushort path = (ushort)MoveFlags.AnyPath;
        if (m.Data.Function == Meitou.Data.World.ObjectRanges.TurretFunction) FindTurretSpot(world, ref n, cold, site, m);
        if (AtSite(world, n, site, m))
        {
            StopWalk(ref n, cold);
            return;
        }

        if ((n.Flags & path) != 0) return;
        if (cold.PathFailed)
        {
            Impossible(world, i, cold, site);
            return;
        }

        n.TaskTime -= dt;
        if (n.TaskTime > 0) return;
        WalkToSite(ref n, cold, site, GoalOf(world, site, m, n.Position));
        n.Mode = MoveStart.Start(cold);
        n.TaskTime = PursuitSystem.RepathSeconds;
    }

    /// <summary>
    /// Finds a turret's gunner spot for its operator's walk the first time, and again while the one found lay on the open-ground stand-in of a zone
    /// whose navmesh was not loaded yet (#1422: such a spot was on the terrain under a wall's turret, and the gunner walked there and manned it from
    /// the foot of the wall); a walk under way to the old spot is sent to the new one.
    /// </summary>
    void FindTurretSpot(World world, ref CharacterHot n, CharacterCold cold, BuildSite site, Machine m)
    {
        bool known = _turretSpots.TryGetValue(site.Id, out var old);
        if (known && !old.Provisional) return;

        var spot = GoalOf(world, site, m, n.Position);
        if (known && spot != old.Spot && (n.Flags & (ushort)MoveFlags.AnyPath) != 0) WalkToSite(ref n, cold, site, spot);
    }

    /// <summary>
    /// "Task impossible: X can't get to Y" (<c>AI::isWithinChoppingRange</c> <c>FUN_14059c6d0</c> -> <c>FUN_140796ed0</c>, <b>Verified</b>,
    /// docs/game/buildings-production.md "Arrival"): the walk ended with no way to the building, so the building is ignored for
    /// <see cref="ConstructionSystem.UnreachableSeconds"/> and the task ends (the AI's re-think flag, <c>FUN_14001953d</c>); the job is tried again
    /// later.
    /// </summary>
    void Impossible(World world, int i, CharacterCold cold, BuildSite site)
    {
        cold.PathFailed = false;
        cold.NoteUnreachable(site.Id, world.Tick + (long)MathF.Ceiling(ConstructionSystem.UnreachableSeconds / world.TickSeconds));
        End(world, i);
    }

    /// <summary>
    /// The beat a worker stands at the end of a leg (a pick-up, a fill, a drop-off) before it sets off on the next: a walk left to end by itself
    /// set the idle wait of a finished path (5 to 10 s), and none at all looked mechanical.
    /// </summary>
    internal const float StepPauseSeconds = 0.5f;

    /// <summary>
    /// Stops a worker's walk where it stands (its path and any pending request dropped) and sets its wait to <see cref="StepPauseSeconds"/>, so its
    /// next leg starts after that beat.
    /// </summary>
    static void StopWalk(ref CharacterHot n, CharacterCold cold)
    {
        cold.NavigationWaiting = false;
        cold.NavigationRetryTick = 0;
        const ushort path = (ushort)MoveFlags.AnyPath;
        if ((n.Flags & path) != 0)
        {
            n.Flags = (ushort)(n.Flags & ~path);
            n.PathCursor = 0;
            cold.PathRequest = 0;
        }

        n.TaskTime = StepPauseSeconds;
    }

    #endregion

    #region The tick

    /// <summary>
    /// The number of the nearest town of <paramref name="cold"/>'s faction whose radius holds <paramref name="at"/>, 0 for none. A method of its own:
    /// lambdas capturing the operator in the loop over every character made a closure per character each tick.
    /// </summary>
    static int NearestOwnTown(World world, CharacterCold cold, Vector2 at)
    {
        int best = 0;
        float bestD2 = float.MaxValue;
        foreach (var t in world.Buildings.Towns)
        {
            var centre = new Vector2(t.Position.X, t.Position.Z);
            float d2 = Vector2.DistanceSquared(centre, at);
            if (d2 > t.Radius * t.Radius || d2 >= bestD2) continue;
            if (!world.Parties.Assets.Owns(cold, t.Owner)) continue;
            (best, bestD2) = (t.Number, d2);
        }

        return best;
    }

    /// <summary>
    /// The serial step: prospecting, the sync and the errands, the operator counts and the research bench, the town workers and obedient slaves; then
    /// the farms, the machines' own work and every operator's step, the power, and the work count (<see cref="MachineRegistry.Worked"/>).
    /// </summary>
    public void SlowWorld(World world)
    {
        ProspectStep(world);
        Sync(world);
        Errands(world);
        _researchBenches.Clear();
        _researchContributions.Clear();
        ResetOperators(world);
        TownMachines(world);
        foreach (var faction in world.Factions.All)
        {
            var research = faction.Research;
            research.Rate = 0;
            int bench = _researchBenches.GetValueOrDefault(faction.Index);
            research.BenchLevel = Math.Max(bench, research.BenchLevel);
        }

        TownWorkers(world, world.TickSeconds);
        HomePretenders(world, world.TickSeconds);
        if (world.Machines.Count == 0)
            return;
        float dt = world.TickSeconds;
        FrontUnheld(world);
        FarmsStep(world, dt);
        ClearBlocked(world);
        UnattendedStep(world, dt);
        OperatorsStep(world, dt);
        PowerTick(world, dt);
        foreach (var faction in world.Factions.All)
            if (faction.Research.Queue.Count > 0 && _researchContributions.GetValueOrDefault(faction.Index) > 0)
                faction.Research.Touch();
        world.Machines.Work();
    }

    /// <summary>
    /// Moves each machine's operator count to last tick's and clears it; returns the best tech level of a complete research bench of the player.
    /// </summary>
    int ResetOperators(World world)
    {
        int bench = 0;
        foreach (var m in world.Machines.All)
        {
            m.LastOperators = m.Operators;
            m.Operators = 0;
            m.FarmerSkillTotal = 0;
            if (m.Data.IsResearch && Site(world, m.Site)is { Complete: true } site && site.Owner >= 0)
            {
                world.Factions.GetOrCreate(site.Owner);
                _researchBenches[site.Owner] = Math.Max(_researchBenches.GetValueOrDefault(site.Owner), m.Data.TechLevel);
                bench = Math.Max(bench, m.Data.TechLevel);
            }
        }

        return bench;
    }

    /// <summary>
    /// Each live farm of a complete building grows; one back in a loaded zone after over an hour first catches up.
    /// </summary>
    void FarmsStep(World world, float dt)
    {
        foreach (var m in world.Machines.All)
        {
            if (m.Farm is not { } farm || Site(world, m.Site) is not { Complete: true } site || !Live(world, m)) continue;

            // A farm back in a loaded zone after over an hour catches up (Verified, FarmBuilding::loadFromSerialise FUN_1400e3de0).
            if (!UnloadedProduction && world.GameHours - farm.LiveHours > 1)
                TimeSkip(world, m, (float)(world.GameHours - farm.LiveHours), !world.IsPlayerFaction(site.Owner));

            farm.LiveHours = world.GameHours;
            FarmTick(world, m, dt, WateredFarAway(world, m, site));
        }
    }

    /// <summary>
    /// Whether a farm grows as if watered: with <see cref="UnloadedProduction"/>, an NPC farm outside the active zones, as the original's catch-up
    /// treats one there (<c>timeSkip</c> with ignoreWater for a farm the player does not own), so a dry town farm grows while the player is away.
    /// </summary>
    bool WateredFarAway(World world, Machine m, BuildSite site) =>
        UnloadedProduction && !world.IsPlayerFaction(site.Owner) && !InActiveZone(world, m);

    /// <summary>
    /// A machine that takes operators clears its blocked status by itself (Verified, ProductionBuilding::vfunc_28 FUN_14029ad90, when +0x3a9 is
    /// set): output full (1) goes back to 2 once the output has room, nothing to work with (0) once no input is empty. An operator's step below
    /// sets it again the same tick if it is still blocked.
    /// </summary>
    void ClearBlocked(World world)
    {
        foreach (var m in world.Machines.All)
        {
            if (!m.Data.IsProducer || m.Data.Unattended || m.Output is not { } held || Site(world, m.Site) is not { Complete: true } || !Live(world, m))
                continue;

            if (m.Status == 1 && !held.Full) m.Status = 2;
            if (m.Status == 0 && !m.HasEmptyInputs) m.Status = 2;
        }
    }

    /// <summary>
    /// An unattended machine (max operators 0, or both records negative) works with nobody at it, at skill factor 1 (Verified,
    /// ProductionBuilding::vfunc_28 calls slot 150 with no operator when +0x3a9 is clear); a furnace burns and its metal is kept current.
    /// </summary>
    void UnattendedStep(World world, float dt)
    {
        foreach (var m in world.Machines.All)
        {
            if (m.Data.Unattended && m.Data.IsProducer && Site(world, m.Site) is { Complete: true } && Live(world, m))
            {
                ProduceStep(world, m, 1, dt);
            }
            else if (m.Data.IsFurnace && m.Storage is { } grid)
            {
                if (m.Burning && Site(world, m.Site) is { Complete: true } && Live(world, m)) FurnaceStep(world, m, dt);

                float metal = FurnaceMetal(grid);
                if (metal != m.Metal)
                {
                    m.Metal = metal;
                    world.Machines.Touch();
                }
            }
        }
    }

    /// <summary>
    /// Every hauler's and operator's step, in slot order; returns the research contributions made.
    /// </summary>
    int OperatorsStep(World world, float dt)
    {
        var table = world.Characters;
        int contributions = _townResearch;
        for (int i = 0; i < table.HighWater; i++)
        {
            ref var n = ref table.Next[i];
            if (!n.Alive) continue;
            if (n.Task == (byte)CharacterTask.Haul)
            {
                HaulStep(world, i);
                continue;
            }

            if (n.Task == (byte)CharacterTask.Operate) Operate(world, i, ref n, dt, ref contributions);
        }

        return contributions;
    }

    /// <summary>
    /// One operator's step: the job ends without its machine or when it can't work; a haul under way goes on; at the machine, a rock becomes the
    /// faction's, then the turret, dummy, seat or automatic machine is used, else the machine is worked.
    /// </summary>
    void Operate(World world, int i, ref CharacterHot n, float dt, ref int contributions)
    {
        var cold = world.Characters.Cold(i)!;
        if (cold.OperateSite is not { } id || Site(world, id)is not { Complete: true } site || world.Machines.Find(id)is not { } m || !Able(cold) || !MayWork(world, cold, site))
        {
            End(world, i);
            return;
        }

        cold.Operating = false;
        if (Hauling(world, cold)is { } haul)
        {
            cold.OperateToolHeld = false;
            if (cold.HaulFetch is not null && FarmNeedsNoWork(m))
            {
                End(world, i);
                return;
            }

            if (!AtSite(world, n, haul.Site, haul.Machine)) return;

            // The walk stops at the storage, as a hauler's does (StopWalk), so the walk back starts after the beat.
            HaulAt(world, cold, n.Position, m, haul.Machine);
            StopWalk(ref n, cold);
            return;
        }

        if (!AtSite(world, n, site, m))
        {
            if (FarmNeedsNoWork(m)) End(world, i);
            return;
        }

        // Task_OperateMachine's start (slot 1, FUN_14035b430) attaches the special tool, its end (slot 3, FUN_140347350) takes it off.
        cold.OperateToolHeld = true;

        // A rock (an "is foliage" building) becomes the operator's faction's once a player character works it, and joins a player town whose area
        // holds it (Task_OperateMachine slot 1, FUN_14035b430; the town by its radius here).
        if (cold.IsPlayer && world.IsPlayerFaction(cold.Faction) && IsNatural(site.Id) && (site.Owner < 0 || !world.Players.RequiresExplicitControl && site.Owner != cold.Faction))
        {
            ClaimNatural(world, cold, site);
        }

        if (UseSpecial(world, i, ref n, cold, site, m, dt)) return;
        if (Settings.AutoHaul && StartHaul(world, cold, n.Position, site, m)) return;

        // An empty input nobody can fill ends the operating (the plan step on 87's !62): the order leaves, a job is blocked (#2084).
        if (FarmNeedsNoWork(m) || EmptyUnfilled(world, site, m, cold))
        {
            End(world, i);
            return;
        }

        WorkMachine(world, i, ref n, cold, site, m, dt, ref contributions);
    }

    /// <summary>
    /// Claims a real resource and advances only the accepted group order which caused this ownership transition.
    /// Competing orders keep their old revision and must be issued again against the new owner.
    /// </summary>
    static void ClaimNatural(World world, CharacterCold worker, BuildSite site)
    {
        var source = worker.Running is { Source: TaskSource.Order }
            && worker.OrderQueue.Front is { Started: true } front && front.Site == site.Id
            ? front.SourceCommand as SiteWorkCommand : null;
        ulong before = world.BuildingRevision(site);
        site.Owner = worker.Faction;
        site.Town = NearestOwnTown(world, worker, new Vector2(site.Position.X, site.Position.Z));
        if (source is not { Issuer: { } issuer } || source.SiteRevision != before
            || world.Players.Find(issuer) is not { } player || !player.HasPermission(site.Owner, FactionPermission.ManageAssets)) return;

        var continued = source with
        {
            SiteRevision = world.BuildingRevision(site),
            FactionGrantRevision = player.MembershipRevision(site.Owner),
        };
        for (int slot = 0; slot < world.Characters.HighWater; slot++)
            if (world.Characters.Cold(slot) is { } cold)
                foreach (var order in cold.OrderQueue)
                    if (order.Site == site.Id && ReferenceEquals(order.SourceCommand, source)) order.SourceCommand = continued;
    }

    /// <summary>
    /// The use of a machine that is not worked for output (a turret, a training dummy, a seat, an automatic machine); false for any other.
    /// </summary>
    bool UseSpecial(World world, int i, ref CharacterHot n, CharacterCold cold, BuildSite site, Machine m, float dt)
    {
        // A turret: manned, facing it; the combat system fires it (docs/simulation.md "Combat", turrets). Its gunner counts as an operator, so it
        // draws its power.
        if (m.Data.Function == Meitou.Data.World.ObjectRanges.TurretFunction)
        {
            // A broken turret makes manning impossible (Task_UseTurret FUN_1403474f0 -> AITaskSytem::taskImpossible): the job ends.
            if (m.Broken)
            {
                End(world, i);
                return true;
            }

            if (n.Velocity.X == 0 && n.Velocity.Z == 0) n.Yaw = FacingTo(n, site);
            m.Operators++;
            cold.Operating = true;
            cold.UseSkill(StatsEnumerated.Turrets, world.Tick);
            return true;
        }

        // A training dummy: the user trains the building's stat (docs/game/ai-tasks.md "Finders of the jobs").
        if (m.Data.IsTraining)
        {
            cold.UseSkill((StatsEnumerated)m.Data.Stat, world.Tick);
            Train(ref n, cold, site, m, dt);
            return true;
        }

        // A chair or throne (an order or an implicit job): sat on, no work; its stat used trains as at any machine (mods' gym seats).
        if (!m.Data.Operable)
        {
            if (IsSeat(m) && SeatOccupied(world, site))
            {
                End(world, i);
                return true;
            }

            Settle(world, ref n, cold, site, m);
            OperatingXp(world, cold, m.Data.Stat, dt);
            return true;
        }

        // An automatic machine (152): its hauler fills its inputs and carries its output away; the machine works by itself.
        if (!m.Data.IsAutomatic) return false;

        Haul(world, i, ref n, cold, site, m);
        return true;
    }

    /// <summary>
    /// The hauler of an automatic machine between trips: it puts in what it carries and sets off on the next trip, on 152 (order or job) with any
    /// output (<see cref="StartHaul"/>). A one-shot 152 order, once the
    /// order step has dropped it (<see cref="AutoHaulFinder"/>), ends the act-out here instead, after the trip it was on (the original's desire pop
    /// leaves the running plan step to its end).
    /// </summary>
    void Haul(World world, int i, ref CharacterHot n, CharacterCold cold, BuildSite site, Machine m)
    {
        if (AutoHaulDropped(cold, site.Id))
        {
            if (cold.Inventory is { } inv && CanMove(world, cold, site) && PutCarried(inv, m)) world.Machines.Touch();
            End(world, i);
            return;
        }

        bool autoHaul = cold.Running is { Row: TaskType.OperateAutomaticMachinery };
        if (!StartHaul(world, cold, n.Position, site, m, autoHaul) && n.Velocity.X == 0 && n.Velocity.Z == 0) n.Yaw = FacingTo(n, site);
    }

    /// <summary>
    /// Whether the character runs a 152 order on <paramref name="site"/> that is no longer the started front of its queue.
    /// </summary>
    static bool AutoHaulDropped(CharacterCold cold, string site)
    {
        if (cold.Running is not { Source: TaskSource.Order, Row: TaskType.OperateAutomaticMachinery }) return false;

        return cold.OrderQueue.Front is not { Started: true, Row: TaskType.OperateAutomaticMachinery } front || front.Site != site;
    }

    /// <summary>
    /// Works the machine at the operator's skill (<see cref="WorkStep"/>); then the operating XP (at a farm, only while harvesting or clearing).
    /// </summary>
    void WorkMachine(World world, int i, ref CharacterHot n, CharacterCold cold, BuildSite site, Machine m, float dt, ref int contributions)
    {
        if (n.Velocity.X == 0 && n.Velocity.Z == 0)
            n.Yaw = FacingTo(n, site);
        m.Operators++;
        cold.Operating = WorkStep(world, i, cold, m, dt, ref contributions);
        if (m.Farm is null || cold.Operating) OperatingXp(world, cold, m.Data.Stat, dt);
    }

    /// <summary>
    /// The building's work step (<c>Task_OperateMachine</c>'s update calls the building's slot <c>0x4b0</c> once <c>tryOperate</c> passes,
    /// <c>FUN_14035bc90</c>, <b>Verified</b>) at the operator's skill: research, crafting, a farm's harvest or clearing, else production; true when
    /// it worked.
    /// </summary>
    bool WorkStep(World world, int i, CharacterCold cold, Machine m, float dt, ref int contributions)
    {
        var stat = (StatsEnumerated)m.Data.Stat;
        float skill = m.Data.Stat > 0 ? Effective(cold, stat) : -1;
        // No clamp on s: a stat above 100 lifts it past 1.4 (Verified, FUN_1408852a0 hands the lerp straight to the work slot in FUN_14035bc90).
        float s = skill < 0 ? 1 : Lerp(0.5f, 1.4f, skill / 100);
        if (m.Data.IsResearch)
        {
            if (Site(world, m.Site) is not { } site || !world.IsPlayerFaction(site.Owner)) return false;
            int factionContributions = _researchContributions.GetValueOrDefault(site.Owner);
            bool worked = ResearchStep(world, m, s, dt, ref factionContributions);
            _researchContributions[site.Owner] = factionContributions;
            return worked;
        }
        if (m.Data.IsCrafting)
        {
            m.Smith = world.Characters.IdOf(i);
            return CraftStep(world, m, skill, s, dt);
        }

        if (m.Farm is null) return ProduceStep(world, m, s, dt);

        m.FarmerSkillTotal += Effective(cold, StatsEnumerated.Farming) / 100;
        return HarvestStep(world, i, m, skill, s, dt);
    }

    /// <summary>
    /// Operating trains <paramref name="stat"/> (<c>stat used</c>; none at 0) every frame at the machine: <c>Task_OperateMachine</c>'s update
    /// (<c>FUN_14035bc90</c>, <b>Verified</b>) calls <c>FUN_1408c7250</c> for every function but BF_TRAINING, seats included (<b>Observed</b>
    /// amounts, <see cref="OperateXp"/>, through the continuous entry).
    /// </summary>
    void OperatingXp(World world, CharacterCold cold, int stat, float dt)
    {
        if (stat <= 0) return;
        cold.UseSkill((StatsEnumerated)stat, world.Tick);
        if (cold.Stats is { } stats && cold.Race is { } race)
            _xp.Continuous(stats, race, (StatsEnumerated)stat, dt, OperateXp(stat), ExperienceSource.Work);
    }

    /// <summary>
    /// The operating XP amount of a stat (<b>Observed</b>, <c>FUN_1408c7250</c>): 0.5, stats 10 and 37 0.1, 11 1, 24 3, 35 1.2 (0.8 falling into the
    /// farming case), 12 (farming) 0.75.
    /// </summary>
    static float OperateXp(int stat) => stat switch { 10 or 37 => 0.1f, 11 => 1, 24 => 3, 35 => 1.2f, 12 => 0.75f, _ => 0.5f };

    /// <summary>
    /// The stat's level, with the medical multiplier.
    /// </summary>
    internal static float Effective(CharacterCold cold, StatsEnumerated stat) => (cold.Stats?[stat] ?? 0) * (cold.Medical?.StatMultiplier(stat) ?? 1);

    /// <summary>
    /// The linear blend of <paramref name="a"/> and <paramref name="b"/> at <paramref name="t"/>.
    /// </summary>
    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>
    /// Whether a code mod's hold pauses production of <paramref name="item"/> at <paramref name="m"/> (<see cref="IProductionHold"/>); false
    /// without an item or a hold. Any thread.
    /// </summary>
    static bool Held(World world, Machine m, string? item) =>
        item is not null && world.ProductionHolds.Active && world.ProductionHolds.Holds(world, m.Site, item);

    /// <summary>
    /// One operator's work on a producer (<b>Observed</b>, <c>FUN_140298700</c>): <c>yield x rate x dt x P x s x option</c>, clamped to what the
    /// inputs hold and the output has room for (<c>vfunc_185</c>); the inputs are drawn and each 0.999 of progress makes one output item.
    /// </summary>
    bool ProduceStep(World world, Machine m, float s, float dt)
    {
        if (m.Output is not { } output) return false;

        // A held item is not made: the machine waits as it is (a code mod's production hold).
        if (Held(world, m, output.Recipe.Item)) return false;

        float amount = m.Yield * m.Data.Rate * WorkFactor(world, m) * dt * _constants.ProductionSpeed * s * Settings.ProductionOption;
        foreach (var input in m.Inputs)
        {
            float rate = input.Rate;
            if (rate == 0) continue;
            float available = input.Level + input.Count;
            if (available < rate * amount) amount = available / rate;
        }

        amount = MathF.Min(amount, output.Recipe.Capacity - output.Count - output.Progress);
        if (amount <= 0)
        {
            m.Status = (byte)(output.Full ? 1 : 0);
            return false;
        }

        m.Status = 2;
        foreach (var input in m.Inputs)
        {
            float need = input.Rate * amount;
            while (input.Level < need && input.Count > 0) TakeInput(world, m, input);
            input.Level = MathF.Max(0, input.Level - need);
        }

        output.Progress += amount;
        while (output.Progress >= 0.999f && !output.Full)
        {
            output.Count++;
            output.Progress = MathF.Max(0, output.Progress - 1);
        }

        if (output.Full) output.Progress = 0;
        return true;
    }

    /// <summary>
    /// The factor of the rain's water (the exe's constant at <c>14168a254</c>, <b>Verified</b>).
    /// </summary>
    const float RainWaterFactor = 3;

    /// <summary>
    /// Replants (<b>Observed</b>, <c>FUN_1400e48e0</c>): each plant's growth -0.2 x U[0, 1), the farm's the lowest of them, nothing harvested, no
    /// death.
    /// </summary>
    static void Replant(World world, Machine m)
    {
        var f = m.Farm!;
        ulong key = Rng.StableHash(m.Site);
        float start = 0;
        for (int i = 0; i < f.Plants.Length; i++)
        {
            float g = -0.2f * Rng.Float(Rng.Hash(world.Seed, key, RngPurpose.Farm, (ulong)f.Plantings * 4096 + (ulong)i));
            f.Plants[i] = g;
            start = MathF.Min(start, g);
        }

        f.Plantings++;
        f.Start = start;
        f.Growth = start;
        f.Harvested = 0;
        f.Death = 0;
        f.ClearProgress = 0;
        f.HarvestProgress = 0;
    }

    /// <summary>
    /// Whether a machine updates: always with <see cref="UnloadedProduction"/>, else only in an active zone (Verified, ZoneManager updates the
    /// buildings of its active zones only).
    /// </summary>
    bool Live(World world, Machine m) => UnloadedProduction || InActiveZone(world, m);

    /// <summary>
    /// Whether a machine stands in an active zone (every zone counts as active when the world tracks none).
    /// </summary>
    static bool InActiveZone(World world, Machine m) =>
        world.ActiveZones is not { } active || active.Contains(Meitou.Data.World.WorldLayout.ZoneOf(m.Position.X, m.Position.Z));

    /// <summary>
    /// A farm's catch-up for <paramref name="h"/> unloaded game hours (<b>Verified</b>, <c>FarmBuilding::timeSkip</c> <c>FUN_1400df6e0</c>,
    /// docs/game/buildings-production.md "Unloaded zones"): the crop advances along its cycle (growth G, harvest H, death D) for the watered hours;
    /// an NPC farm ignores water. A finished cycle only wraps (nothing is harvested, nothing replants); the hours short of water stretch only the
    /// growth phase (G / drought multiplier) and add to the death that was already there.
    /// </summary>
    internal void TimeSkip(World world, Machine m, float h, bool ignoreWater)
    {
        var f = m.Farm!;
        var fd = m.Data.Farm!;
        float g = fd.GrowthTime / MathF.Max(m.Yield, 1e-6f), cycle = g + fd.HarvestTime + fd.DeathTime;
        if (cycle <= 0) return;
        float p = f.Growth < 1
            ? MathF.Max(f.Growth, 0) * g
            : f.Growth < 2 ? g + (f.Growth - 1) * fd.HarvestTime : g + fd.HarvestTime + f.Death * fd.DeathTime;
        float rate = m.WaterRate, water = float.MaxValue;
        foreach (var input in m.Inputs) water = MathF.Min(water, input.Level + input.Count);

        // The watered share mixes the per-second water rate with the skipped game hours and divides by h as well, as the game writes
        // it (FUN_1400df6e0).
        float w = m.Inputs.Length == 0 ? float.MaxValue : rate > 0 ? water / (rate * h) : h;
        float death, growthLength = g;
        if (ignoreWater || h <= w)
        {
            p += h;
            death = 0;
            if (p > cycle)
            {
                f.Harvested = 0;
                p -= MathF.Floor(p / cycle) * cycle;
            }
        }
        else (p, death, growthLength) = DroughtSkip(f, fd, p, g, w, h, cycle);
        float harvest = MathF.Max(fd.HarvestTime, 1e-6f);
        float growth = p < growthLength ? p / growthLength : p < growthLength + fd.HarvestTime ? 1 + (p - growthLength) / harvest : 2;
        if (growth >= 2) death += (p - growthLength - fd.HarvestTime) / MathF.Max(fd.DeathTime, 1e-6f);

        // the plants' own growth is not touched: while below 1 the next tick sets the growth to the lowest plant again (FUN_1400e5580)
        f.Growth = growth;
        f.Death = death;
        if (ignoreWater) return;
        foreach (var input in m.Inputs)
        {
            float need = w * rate * input.Rate - input.Level;
            input.Level = 0;
            if (need <= 0) continue;
            int before = input.Count;
            if (input.Count <= need) input.Count = 0;
            else
            {
                float whole = MathF.Floor(need);
                input.Count -= (int)whole;
                input.Level = 1 - (need - whole);
            }

            if (before > input.Count)
                ItemUseObservers.Report(world, ItemUseKind.MachineInput, input.Item, CharacterId.None, m.Site, before - input.Count, true);
        }
    }

    /// <summary>
    /// The short-of-water branch of <see cref="TimeSkip"/> (<c>FUN_1400df6e0</c>, <b>Verified</b>): the position after the <paramref name="w"/>
    /// watered hours wraps on the normal cycle, the other hours move it unstretched; the death time adds (h - w) / drought death time to the death
    /// already there, and past 1 nothing is harvested, the death keeps its fraction and the position becomes that fraction of the drought death time;
    /// the position then wraps on the drought cycle (growth G / drought multiplier, 1e8 when that is 0). Returns the position, the death and the
    /// growth length.
    /// </summary>
    static (float P, float Death, float GrowthLength) DroughtSkip(FarmState f, FarmData fd, float p, float g, float w, float h, float cycle)
    {
        p += w;
        p -= MathF.Floor(p / cycle) * cycle;
        float growthLength = fd.DroughtMultiplier != 0 ? g / fd.DroughtMultiplier : 1e8f;
        float droughtCycle = growthLength + fd.HarvestTime + fd.DeathTime;
        p += h - w;
        float death = f.Death;
        if (fd.DroughtDeathTime > 0)
        {
            death += (h - w) / fd.DroughtDeathTime;
            if (death > 1)
            {
                f.Harvested = 0;
                death -= MathF.Floor(death);
                p = death * fd.DroughtDeathTime;
            }
        }

        p -= MathF.Floor(p / droughtCycle) * droughtCycle;
        return (p, death, growthLength);
    }

    /// <summary>
    /// The water draw (<b>Observed</b>, <c>FUN_1400df4c0</c>): each input needs <c>amount</c>; one below it takes an item from its section, or the
    /// draw fails (its level 0).
    /// </summary>
    static bool DrawWater(World world, Machine m, float amount)
    {
        foreach (var input in m.Inputs)
        {
            if ((input.Level < amount || input.Level <= 0) && input.Count == 0)
            {
                input.Level = 0;
                return false;
            }
        }

        foreach (var input in m.Inputs)
        {
            if (input.Level < amount && input.Count > 0) TakeInput(world, m, input);
            input.Level -= amount;
        }

        return true;
    }

    /// <summary>
    /// One unit of a machine's input stock goes into its level (production, crafting, fuel and water draw it this way); observers hear it
    /// (<see cref="ItemUseKind.MachineInput"/>: the machine's site, no user).
    /// </summary>
    static void TakeInput(World world, Machine m, InputSlot input)
    {
        input.Count--;
        input.Level += 1;
        ItemUseObservers.Report(world, ItemUseKind.MachineInput, input.Item, CharacterId.None, m.Site, 1, true);
    }

    /// <summary>
    /// The farm tick (<b>Observed</b>, <c>FarmBuilding::vfunc_28</c>), every tick whether anyone is there. A farm not inside a building
    /// (<see cref="Machine.Indoors"/>, slot 59; its own indoor flag, fertility effect 0, is not read) has its first input rained on first: level +=
    /// wetness x water rate x rate x dt x 3, at most 1 (<b>Verified</b>, <c>FUN_1400e5580</c>). An <paramref name="ignoreWater"/> farm draws none and
    /// counts as watered (<see cref="WateredFarAway"/>).
    /// </summary>
    void FarmTick(World world, Machine m, float dt, bool ignoreWater)
    {
        var f = m.Farm!;
        var fd = m.Data.Farm!;
        float h = dt / (MachineData.DaySeconds / 24);
        if (m.Inputs.Length > 0 && !m.Indoors && world.Weather?.At(m.Position.X, m.Position.Z) is { Wetness: > 0 } rain)
            m.Inputs[0].Level = MathF.Min(1, m.Inputs[0].Level + rain.Wetness * m.WaterRate * m.Inputs[0].Rate * dt * RainWaterFactor);

        bool watered = ignoreWater || m.Inputs.Length == 0 || DrawWater(world, m, dt * m.WaterRate);
        float inc = h * m.Yield / fd.GrowthTime;
        if (Rated(world, m) != 0) inc *= m.Health * m.Power;   // slot 109 only for a farm that uses power (FUN_1402976a0)
        if (!watered) inc *= fd.DroughtMultiplier;
        bool changed = false;
        if (f.Growth >= 1)
        {
            if (f.Growth >= 2)
            {
                f.Death += h / fd.DeathTime;
                changed = true;
            }
            else f.Growth += h / fd.HarvestTime;
        }
        else if (inc > 0)
        {
            changed = true;
            float lowest = 1;
            for (int i = 0; i < f.Plants.Length; i++)
            {
                if (f.Plants[i] < 1 && f.Plants[i] >= -1)
                {
                    f.Plants[i] += inc;
                    lowest = MathF.Min(lowest, f.Plants[i]);
                }
            }

            f.Growth = lowest;
        }

        if (fd.DroughtDeathTime > 0 && f.Growth > 0 && f.Growth < 1)
        {
            if (!watered) f.Death += h / fd.DroughtDeathTime;
            else if (f.Death > 0 && f.Death < 0.6f) f.Death -= h / fd.DroughtDeathTime;   // no floor: one step can overshoot below 0 (FUN_1400e5580)
            if (f.Death > 0) changed = true;
        }

        // A farm whose crop a code mod holds is not replanted until the hold lets go; the harvest itself goes on.
        if ((f.Death >= 1 || f.Harvested >= f.Plants.Length) && !Held(world, m, m.Output?.Recipe.Item)) Replant(world, m);
        _ = changed;
        bool harvestable = f.Growth >= 1 && f.Death < fd.DeathThreshold && f.Harvested < f.Plants.Length;
        if (harvestable) f.Status = f.Status == FarmStatus.OutputFull && m.Output is { Full: true } ? FarmStatus.OutputFull : FarmStatus.Harvest;
        else if (f.Death > fd.DeathThreshold) f.Status = FarmStatus.Harvest;
        else f.Status = watered ? FarmStatus.Growing : FarmStatus.NoWater;
    }

    /// <summary>
    /// One operator's work on a farm (<b>Observed</b>, <c>FarmBuilding::vfunc_150</c>): a ripe crop is harvested plant by plant (<c>health x powerSat
    /// x P x dt x s x harvest rate</c>; when the progress completes the output's room is tested, else status 1 keeps the progress; then
    /// ceil(<c>output per plant</c>) rolls against the efficiency and the fraction once), a dead one cleared (<c>clear rate</c>, the same factors;
    /// slot 109, <b>Verified</b> <c>FUN_1400e59e0</c>). A plant that gives nothing floats "Failed" over the operator <paramref name="worker"/>.
    /// </summary>
    bool HarvestStep(World world, int worker, Machine m, float farming, float s, float dt)
    {
        var f = m.Farm!;
        var fd = m.Data.Farm!;
        float work = m.Health * m.Power * _constants.ProductionSpeed * dt * s;
        if (f.Growth >= 1 && f.Death < fd.DeathThreshold && f.Harvested < f.Plants.Length)
        {
            // status 1: the work function does nothing (FUN_1400e59e0)
            if (m.Output is not { } output || f.Status == FarmStatus.OutputFull) return false;
            f.HarvestProgress += work * fd.HarvestRate / MachineData.DaySeconds;
            if (f.HarvestProgress < 1) return true;
            if (output.Full)
            {
                f.Status = FarmStatus.OutputFull;   // the progress is kept; the tick lets go of it once there is room
                return false;
            }

            int made = PlantYield(world, m, farming);
            output.Count = Math.Min(output.Recipe.Capacity, output.Count + made);
            f.HarvestProgress = 0;
            NextPlant(f);
            if (made == 0) HarvestFailed(world, worker);
            return true;
        }

        if (f.Death >= fd.DeathThreshold && f.Harvested < f.Plants.Length)
        {
            f.ClearProgress += work * fd.ClearRate / MachineData.DaySeconds;
            if (f.ClearProgress >= 1)
            {
                f.ClearProgress = 0;
                NextPlant(f);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// The items one harvested plant gives (<c>FUN_1400e59e0</c>): ceil(<c>output per plant</c>) rolls against the efficiency e, then the fraction
    /// rolled once against itself (a do-while on a positive output).
    /// </summary>
    static int PlantYield(World world, Machine m, float farming)
    {
        var f = m.Farm!;
        var fd = m.Data.Farm!;
        float skill = farming < 0 ? 0.01f : farming * 0.01f;
        float e = Math.Clamp(Lerp(0.5f, 2, skill), 0, 1) * m.CropMatch * m.Yield;
        ulong key = Rng.StableHash(m.Site);
        int made = 0;

        for (float u = 0; u < fd.OutputPerPlant; u++)
            if (Rng.Float(Rng.Hash(world.Seed, key, RngPurpose.Farm, (1UL << 40) | (uint)f.Rolls++)) < e) made++;

        float frac = fd.OutputPerPlant - (int)fd.OutputPerPlant;
        if (frac > 0 && Rng.Float(Rng.Hash(world.Seed, key, RngPurpose.Farm, (1UL << 40) | (uint)f.Rolls++)) < frac) made++;
        return made;
    }

    /// <summary>
    /// A harvested plant that gave nothing floats "Failed" over its operator, any operator (<c>FUN_1400e59e0</c>, <b>Verified</b>).
    /// </summary>
    static void HarvestFailed(World world, int worker)
    {
        if (!world.HasFloaterSink) return;
        var at = world.Characters.Next[worker].Position;
        world.EmitFloater(Floater.HarvestFailed(world.Characters.IdOf(worker), at, LocText.Tr("Failed")));
    }

    /// <summary>
    /// <c>FarmBuilding::dontNeedWorkRightNow</c> (vfunc <c>0x4e8</c>, <c>FUN_1400f6e00</c>, <b>Verified</b>): a farm with no plants left to harvest
    /// or clear and no empty water input (a growing watered crop, or one whose last plant was just finished before the next tick replants it).
    /// </summary>
    internal static bool FarmNeedsNoWork(Machine m)
    {
        if (m.Farm is not { } f) return false;
        if (f.Harvested < f.Plants.Length && (f.Death >= m.Data.Farm!.DeathThreshold || f.Growth >= 1)) return false;

        return !m.HasEmptyInputs;
    }

    /// <summary>
    /// <c>FarmBuilding::eat</c> (<c>FUN_1400e5e60</c>, docs/game/ai-tasks.md "Eating crops"): adds <paramref name="amount"/> (the eater's age, 1, x
    /// the game seconds) to the eat accumulator; past 1 a plant is destroyed as a harvest takes it (<see cref="NextPlant"/>) and the accumulator
    /// restarts. False once no plant is left.
    /// </summary>
    public static bool EatCrop(FarmState f, float amount)
    {
        f.EatProgress += amount;
        if (f.EatProgress <= 1) return f.Harvested < f.Plants.Length;
        f.EatProgress = 0;
        if (f.Harvested >= f.Plants.Length) return false;
        NextPlant(f);
        return true;
    }

    /// <summary>
    /// Whether animals may eat a farm (<c>AI::farmHasFood</c> <c>FUN_1408ca350</c>): grown past 0.4, dead under 0.9.
    /// </summary>
    public static bool HasFood(FarmState f) => f.Growth > 0.4f && f.Death < 0.9f && f.Harvested < f.Plants.Length;

    /// <summary>
    /// A plant is done (<b>Observed</b>, <c>FUN_1400e4800</c>): its growth -10, one more harvested.
    /// </summary>
    static void NextPlant(FarmState f)
    {
        if (f.Harvested >= f.Plants.Length) return;
        f.Plants[f.Harvested] = -10;
        f.Harvested++;
    }

    /// <summary>
    /// The research falloff per earlier contribution in the same tick (<b>Observed</b>, <c>FUN_140836b70</c>).
    /// </summary>
    public const float ResearchFalloff = 0.6f;

    /// <summary>
    /// The research facts of each record, by record id (null: not research); derived from the data.
    /// </summary>
    readonly Dictionary<string, ResearchData?> _researchData = new(StringComparer.Ordinal);

    /// <summary>
    /// Every research record's facts (built on first use).
    /// </summary>
    List<ResearchData>? _allResearch;

    /// <summary>
    /// The last publication per observer and faction. ResearchState replaces Unlocked on every completion or load.
    /// </summary>
    readonly Dictionary<(PlayerId Viewer, int Faction), ResearchPublication> _researchViews = [];

    /// <summary>
    /// Inputs to the available options. Queue progress and worker activity can change without changing this catalogue.
    /// </summary>
    sealed record ResearchPublication(ResearchSnapshot View, IReadOnlySet<string> Unlocked, int Text, long Tick, ZoneCoordinate? Zone,
        long Version, long Machines, long Worked, Dictionary<string, int> Stock)
    {
        /// <summary>
        /// Completions, queue edits, bench upgrades and text changes always take effect immediately.
        /// </summary>
        public bool Matches(ResearchState state) =>
            ReferenceEquals(Unlocked, state.Unlocked) && Text == ShownText.Revision
            && View.QueueRevision == state.QueueRevision && View.BenchLevel == state.BenchLevel;

        /// <summary>
        /// Progress and stock use the existing refresh interval, except for edits while paused.
        /// </summary>
        public bool Current(World world, ResearchState state, ZoneCoordinate? zone) =>
            (ulong)(world.Tick - Tick) is > 0 and < ResearchRefreshTicks
            || Zone == zone && Version == state.Version && (Machines, Worked) == (world.Machines.Version, world.Machines.Worked);
    }

    /// <summary>
    /// How often the research view is built again while nothing changed, in ticks.
    /// </summary>
    const int ResearchRefreshTicks = 30;

    /// <summary>
    /// The research facts of the record <paramref name="id"/> (null: not research), cached.
    /// </summary>
    ResearchData? Research(string id)
    {
        if (!_researchData.TryGetValue(id, out var data))
            _researchData[id] = data = _db.Find(id) is { Type: FcsRecordType.Research } r ? ResearchData.From(r) : null;

        return data;
    }

    /// <summary>
    /// Applies a research queue drop between two entries still in the queue.
    /// </summary>
    void MoveResearchTo(World world, MoveResearch move)
    {
        if (CommandResearch(world, move) is not { } faction) return;
        var state = faction.Research;
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < state.Queue.Count; i++) positions.Add(state.Queue[i].Id, i);

        if (!positions.TryGetValue(move.Research, out int from) || !positions.TryGetValue(move.Target, out int to) || from == to) return;
        if (!CanMoveResearch(state, positions, from, to, world.ResearchOrderFix)) return;

        state.Move(from, to);
    }

    /// <summary>
    /// Whether a drop is allowed. The game's check (<see cref="OriginalDropCheck"/>) is used as it is; with the Fixes setting
    /// (<see cref="World.ResearchOrderFix"/>) the drop is judged by the order it makes (<see cref="KeepsQueuedOrder"/>).
    /// </summary>
    bool CanMoveResearch(ResearchState state, Dictionary<string, int> positions, int from, int to, bool fixOrder) =>
        fixOrder ? KeepsQueuedOrder(state, positions, from, to) : OriginalDropCheck(state, positions, from, to);

    /// <summary>
    /// The original drop check (<c>FUN_14049f320</c>): look up prerequisites with the endpoints swapped and compare against each dependent's
    /// original index. An unmet prerequisite not in the queue refuses every drop there, and so does a queue that already has a research ahead of
    /// a queued prerequisite of its own (the check allows a drop that puts a research ahead of one it needs, as the move is not the swap it tests).
    /// </summary>
    bool OriginalDropCheck(ResearchState state, Dictionary<string, int> positions, int from, int to)
    {
        var queue = state.Queue;
        for (int i = 0; i < queue.Count; i++)
        {
            if (Research(queue[i].Id) is not { } data) continue;

            foreach (string id in data.Requirements)
            {
                if (_db.Find(id) is not { } record || RequirementMet(state, record)) continue;
                if (!positions.TryGetValue(id, out int index)) return false;

                int swapped = index == from ? to
                    : index == to ? from
                    : index;
                if (swapped >= i) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The Fixes setting's drop check (<see cref="World.ResearchOrderFix"/>): the drop is refused only when the order it makes puts a research ahead
    /// of a queued prerequisite it had behind it. An unmet prerequisite that is not queued, or a queue already out of order (the game's check lets a
    /// research be dragged ahead of its prerequisite), no longer blocks a drop, which may also put such a queue right.
    /// </summary>
    bool KeepsQueuedOrder(ResearchState state, Dictionary<string, int> positions, int from, int to)
    {
        var queue = state.Queue;
        for (int i = 0; i < queue.Count; i++)
        {
            if (Research(queue[i].Id) is not { } data) continue;

            foreach (string id in data.Requirements)
            {
                if (_db.Find(id) is not { } record || RequirementMet(state, record)) continue;
                if (!positions.TryGetValue(id, out int index) || index >= i) continue;

                if (IndexAfterMove(index, from, to) >= IndexAfterMove(i, from, to)) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Where the queue entry at <paramref name="index"/> stands after the entry at <paramref name="from"/> is taken out and put back at
    /// <paramref name="to"/> (<see cref="ResearchState.Move"/>).
    /// </summary>
    static int IndexAfterMove(int index, int from, int to)
    {
        if (index == from) return to;
        if (from < to && index > from && index <= to) return index - 1;
        if (from > to && index >= to && index < from) return index + 1;

        return index;
    }

    /// <summary>
    /// Sets power and battery-draw switches on a validated machine.
    /// </summary>
    internal static bool SetMachinePowerTrusted(World world, Machine machine, bool? powerOn, bool? getsBattery)
    {
        if (powerOn is { } on) machine.PowerOn = on;
        if (getsBattery is { } battery && machine.Data.IsConsumer) machine.GetsBattery = battery;
        world.Machines.Touch();
        return true;
    }

    /// <summary>
    /// Sets storage priority on a validated storage machine.
    /// </summary>
    internal static bool SetStoragePriorityTrusted(World world, Machine machine, StorageUse use, StoragePriority level)
    {
        if (!Enum.IsDefined(level) || !Enum.IsDefined(use) || !machine.Data.IsStorage || machine.Storage is null) return false;
        world.Machines.SetPriority(machine, use, level);
        return true;
    }

    /// <summary>
    /// Fires a validated item furnace.
    /// </summary>
    internal static bool IncinerateFurnaceTrusted(World world, Machine machine)
    {
        if (!machine.Data.IsFurnace) return false;
        Incinerate(machine);
        world.Machines.Touch();
        return true;
    }

    /// <summary>
    /// A complete owned research bench counts for its owning faction regardless of town association.
    /// </summary>
    bool CanResearch(World world, Machine machine) => Site(world, machine.Site) is { Complete: true, Owner: >= 0 };

    /// <summary>
    /// One operator's work at a research bench (<b>Observed</b>, <c>FUN_14029b8d0</c> and <c>FUN_140836b70</c>): <c>rate x s</c>, x 0.6 for each
    /// earlier contribution this tick, adds that x dt seconds to the first queued research, which completes past <c>hours x G/24</c>.
    /// </summary>
    bool ResearchStep(World world, Machine m, float s, float dt, ref int k)
    {
        var research = ResearchFor(world, m);
        float c = m.Data.Rate * WorkFactor(world, m) * s;
        for (int i = 0; i < k; i++)
            c *= ResearchFalloff;
        k++;
        research.Rate += c;
        if (research.Queue.Count == 0)
            return false;
        var item = research.Queue[0];
        item.Seconds += c * dt;
        if (Research(item.Id)is not { } data)
        {
            CancelQueuedResearch(research, item.Id);
            return false;
        }

        int times = research.Times(data.Id);
        if (item.Seconds > data.Hours(_constants, Settings.ResearchOption, times) * (MachineData.DaySeconds / 24))
        {
            research.Complete(_db, item.Id);
            world.PostFaction(Site(world, m.Site)?.Owner ?? -1, LocText.Tr("Research complete: {1}", ShownResearchNameLoc(data, times)));
        }

        return true;
    }

    /// <summary>
    /// A blueprint read (<b>Verified</b>, <c>BlueprintItem::learnResearch</c> <c>FUN_1402b65d0</c>): its research's requirements unmet
    /// (<c>checkRequirements</c> without the level or cost test) or the research already finished once posts a message and keeps the blueprint
    /// (false); otherwise the research completes as at a bench and the caller uses the blueprint up.
    /// </summary>
    public bool Learn(World world, string id) => Learn(world, id, world.Player.Faction);
    /// <summary>
    /// <see cref = "Learn(World, string)"/> for a blueprint item (false for any other item).
    /// </summary>
    public bool Learn(World world, ItemInstance blueprint) => Learn(world, blueprint, world.Player.Faction);
    /// <summary>
    /// The research the player may queue now (<b>Observed</b>, <c>FUN_1408333b0</c>): not blueprint-only, not exhausted (every repetition done) or
    /// queued, <c>level</c> within the tech level, requirements met, no unmet requirement blueprint-only.
    /// </summary>
    public bool Available(World world, ResearchData r) => Available(world, r, world.Player.Faction);
    /// <summary>
    /// The name of item record <paramref name="record"/> as the mods' text sources show it (the record id when it is not an item), for the views
    /// the host shows.
    /// </summary>
    string ShownItemName(string record) => _items.Info(record) is { } info ? ShownText.Record(record, info.Name) : record;

    /// <summary>
    /// The name of research <paramref name="r"/>'s repetition <paramref name="times"/> as the mods' text sources show it (<see cref="ResearchData.NameAt"/>).
    /// </summary>
    static string ShownResearchName(ResearchData r, int times) => ResearchData.NameAt(ShownText.Record(r.Id, r.Name), times);

    static LocText ShownResearchNameLoc(ResearchData r, int times)
    {
        var record = World.RecordLoc(r.Id, r.Name);
        string suffix = ResearchData.NameAt("", times);
        return suffix.Length > 0 ? LocText.Raw("{1}{2}", record, LocText.Plain(suffix)) : record;
    }

    /// <summary>
    /// A queued research as the host shows it: its id, name (as the mods' text sources show it), the share done and its hours at the current
    /// repeat (0 for one the data lost).
    /// </summary>
    (string Id, string Name, float Progress, float Hours) QueueEntry(ResearchState state, string id, float seconds)
    {
        if (Research(id) is not { } d) return (id, id, 0, 0);

        int times = state.Times(id);
        float hours = d.Hours(_constants, Settings.ResearchOption, times);
        return (id, ShownResearchName(d, times), Math.Clamp(seconds / (hours * (MachineData.DaySeconds / 24)), 0, 1), hours);
    }

    /// <summary>
    /// The research state for the host (rebuilt when it or the machines changed).
    /// </summary>
    public ResearchSnapshot ResearchView(World world) => ResearchView(world, world.Player.Faction);

    /// <summary>
    /// Research <paramref name="r"/> as the host offers it: its level and hours at the current repeat, whether the benches hold its cost, its progress
    /// and its texts as the mods' text sources show them.
    /// </summary>
    ResearchOption ResearchOptionOf(ResearchState state, ResearchData r, IReadOnlyDictionary<string, int> stock)
    {
        int times = state.Times(r.Id);
        int level = r.LevelAt(times);
        float hours = r.Hours(_constants, Settings.ResearchOption, times);
        float progress = state.Partial.TryGetValue(r.Id, out float done) ? Math.Clamp(done / (hours * (MachineData.DaySeconds / 24)), 0, 1) : 0;
        bool paid = state.Paid.Contains(r.Id, StringComparer.Ordinal);
        string name = ShownResearchName(r, times);
        string category = ShownText.Record(r.Id, r.Category, "category");

        var cost = paid ? [] : ResearchCost(r, times, stock);
        return new ResearchOption(r.Id, name, category, level, hours, cost.All(c => c.Held), level > state.BenchLevel, progress)
        {
            Description = ShownText.Record(r.Id, r.Description, "description"),
            Paid = paid,
            Cost = cost,
            Requirements = ResearchRequirements(state, r, times),
            RequirementsUnmet = !MetForQueue(state, r),
            Unlocks = [.. r.UnlocksAt(times).Select(u => (u.Field, Name: _db.Find(u.Id)?.ShownName()))
                .Where(u => u.Name is not null)
                .Select(u => (u.Field, u.Name!))],
        };
    }

    /// <summary>
    /// The requirements research <paramref name="r"/>'s description lists at repeat <paramref name="times"/>: its RESEARCH requirements only
    /// (<c>FUN_140495e00</c> looks them up as type 21), then for a repetition past the first the one before it, finished (the loader adds it to each
    /// copy's <c>requirements</c>, <b>Verified</b>, <c>FUN_140834b70</c>).
    /// </summary>
    (string Name, bool Finished, bool Queued)[] ResearchRequirements(ResearchState state, ResearchData r, int times)
    {
        var requirements = r.Requirements.Select(_db.Find)
            .Where(q => q is { Type: FcsRecordType.Research })
            .Select(q => (q!.ShownName(), state.IsDone(q.StringId), state.IsQueued(q.StringId)));
        if (times < 1) return [.. requirements];

        return [.. requirements, (ShownResearchName(r, times - 1), true, false)];
    }

    /// <summary>
    /// The items research <paramref name="r"/> costs at repeat <paramref name="times"/>, each with its shown name, count and whether the benches
    /// hold that count.
    /// </summary>
    (string Name, int Count, bool Held)[] ResearchCost(ResearchData r, int times, IReadOnlyDictionary<string, int> stock) =>
        [.. r.CostAt(times).Select(c => (ShownItemName(c.Item), c.Count, stock.GetValueOrDefault(c.Item) >= c.Count))];

    /// <summary>Whether a research prerequisite is completed or unlocked in its owning faction.</summary>
    static bool RequirementMet(ResearchState state, GameRecord record) =>
        record.Type == FcsRecordType.Research ? state.IsDone(record.StringId) : state.IsUnlocked(record.StringId);


    /// <summary>
    /// The one test of a flagged item move's reach of a site (<see cref="Near"/>, and the loot order at a stowed storage, <see cref="AtInventory"/>):
    /// <paramref name="at"/> within <see cref="ProductionSettings.TransferReach"/> of the footprint or <see cref="ContainerAccess.TradingRange"/> of
    /// the position on the X/Z plane.
    /// </summary>
    bool InTradingReach(BuildSite site, Vector3 at)
    {
        float centre = Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(site.Position.X, site.Position.Z));
        return GapTo(site, at) <= Settings.TransferReach || centre <= ContainerAccess.TradingRange;
    }

    /// <summary>
    /// Puts a carried item into a reachable container, including a shop's stock container. Returning stolen goods clears their mark only on the
    /// units actually transferred; a worn item refreshes the character's equipment after moving.
    /// </summary>
    void PutInContainer(World world, Locks.Fixture container, CharacterCold cold, PutInMachine put)
    {
        var root = cold.Inventory!;
        if (!ResolveDeposit(world, put, root, container.Contents, put.StorageRevision, out var item)) return;
        if (item.LockedOn || !InventoryCommands.IsMovableSection(item.Section) || item.Section == "backpack_attach") return;
        if (GroundBags.IsKey(container.Id) && !InventoryCommands.FitsInBag(item)) return;
        int moved = PutInContainer(world, container, cold, root, item, put.Count, put.X, put.Y);
        put.Report(moved > 0 ? ItemOutcome.Moved : ItemOutcome.Full, moved);
    }

    /// <summary>
    /// Explicit cells must still describe the displayed layout. Automatic placement resolves the item against live capacity.
    /// </summary>
    static bool ResolveDeposit(World world, PutInMachine put, Inventory root, Inventory? storage, ulong revision, out ItemInstance item)
    {
        item = null!;
        if (put.X >= 0 && storage is not null && (!world.InventoryMatches(put, root)
            || (put.Issuer is not null || revision != 0) && world.InventoryRevision(storage) != revision))
        {
            put.Report(ItemOutcome.Changed);
            return false;
        }
        return world.ResolveClick(put, root, put.InventoryRevision, put.Item, storage, revision, out _, out item);
    }

    /// <summary>
    /// Applies the shared placement, ownership mark and equipment update once the caller has admitted the transfer.
    /// </summary>
    static int PutInContainer(World world, Fixture container, CharacterCold cold, Inventory root, ItemInstance item, int count, int x, int y)
    {
        var owner = root.Items.Contains(item) ? root : root.Backpack?.Contents;
        if (owner is null || item.LockedOn || !InventoryCommands.IsMovableSection(item.Section)
            || item.Contents is not null && item.Section == "backpack_attach") return 0;

        string section = GroundBags.GridSection(container.Id);
        if (section == "backpack_content" && !InventoryCommands.FitsInBag(item)) return 0;
        bool worn = InventoryCommands.IsEquipmentSection(item.Section);
        int before = item.Quantity;
        if (!PutInGrid(owner, item, container.Contents!, count, x, y, Player.HeldItemTheft.PutMark(item, container.Owner), section)) return 0;

        world.Machines.Touch();
        if (worn) world.SystemOf<ProductionSystem>()?.Assembly?.RefreshEquipment(cold);
        return owner.Items.Contains(item) ? before - item.Quantity : before;
    }

    /// <summary>
    /// Moves an item from <paramref name="owner"/> into a storage grid: with X below 0 where it first fits (<see cref="PutInMachine.Count"/>
    /// units), else at the free cell asked for. False when nothing moved. The units put in take the stolen mark <paramref name="arriving"/>
    /// (<see cref="Player.HeldItemTheft.PutMark"/>, <see cref="Player.HeldItemTheft.StoreMark"/>) before they stack; what stays keeps its mark.
    /// </summary>
    static bool PutInGrid(Inventory owner, ItemInstance item, Inventory storage, int count, int x, int y, StolenMark arriving, string section = "main")
    {
        var mark = item.Mark;
        item.Mark = arriving;
        bool moved = x < 0 ? InventoryCommands.MoveUnits(owner, item, InventoryCommands.ClickCount(item, count), storage, section) > 0
            : PutAt(owner, item, count, storage, x, y, section);
        if (owner.Items.Contains(item)) item.Mark = mark;   // what stayed keeps its mark
        return moved;
    }

    /// <summary>
    /// Take an item (<see cref="TakeFromMachine.Count"/> units) out of a container into the character's inventory
    /// (<see cref="InventoryCommands.MoveInto"/>); what does not fit stays in the container. Taken from another faction's container it is stolen from
    /// its resident (<see cref="Crime.CrimeSystem.GoodsMark"/>; unmarked with nobody living there): a Theft and the steal roll
    /// (<see cref="Crime.CrimeSystem.Steal"/>), caught, nothing moves.
    /// </summary>
    void TakeFromContainer(World world, Locks.Fixture container, CharacterCold cold, TakeFromMachine take)
    {
        var storage = container.Contents!;
        if (!ResolveWithdrawal(world, take, storage, take.StorageRevision, cold.Inventory!, out int index)) return;

        var item = storage.Items[index];
        if (ContainerSections.Find(world, container.Id, item.Section) is not null) return;
        var result = TakeFromContainer(world, container, cold, take.Character, item, take.Count, BagFirst(world, cold, take), take.Issuer);
        var failure = result.Error == "caught_stealing" ? ItemOutcome.Denied : ItemOutcome.Full;
        take.Report(result.Units > 0 ? ItemOutcome.Moved : failure, result.Units);
    }

    /// <summary>
    /// An indexed take is strict. A stamped take follows the same stack if earlier clicks only shifted its list index.
    /// </summary>
    static bool ResolveWithdrawal(World world, TakeFromMachine take, Inventory storage, ulong revision, Inventory root, out int index)
    {
        index = take.Index;
        if (take.Item is not { } token)
        {
            bool exact = take.Issuer is null && revision == 0 || world.InventoryRevision(storage) == revision;
            if (exact && world.InventoryMatches(take, root) && (uint)index < storage.Items.Count) return true;
            take.Report(ItemOutcome.Changed);
            return false;
        }
        if (token.Index != index || token.Section != "main") return false;
        if (!world.ResolveClick(take, storage, revision, token, root, take.InventoryRevision, out var current, out _, site: true)) return false;
        index = current.Index;
        return true;
    }

    /// <summary>
    /// Resolves capacity and theft before moving units from the container.
    /// </summary>
    static ContainerTransferResult TakeFromContainer(World world, Fixture container, CharacterCold cold, CharacterId actor,
        ItemInstance item, int count, bool bagFirst, PlayerId? issuer)
    {
        var storage = container.Contents!;
        bool authorized = issuer is { } owner && world.Players.Find(owner)?.HasPermission(container.Owner, FactionPermission.ManageAssets) == true;
        var mark = item.Mark;
        if (!authorized && container.Owner >= 0 && container.Owner != cold.Faction && Crime.CrimeSystem.IsStealing(world, container) && mark == StolenMark.None)
            item.Mark = Crime.CrimeSystem.GoodsMark(world, Crime.StealSource.Of(container));

        int wanted = InventoryCommands.ClickCount(item, count);
        wanted = wanted == 0 ? item.Quantity : Math.Min(wanted, item.Quantity);
        bool room = InventoryCommands.HasRoomFor(cold.Inventory!, item, bagFirst, cold);
        if (Caught(world, container, actor, room, authorized))
        {
            item.Mark = mark;
            Crime.GoodsTakenObservers.Report(world, actor, container.Owner, CharacterId.None, container.Id, item.Record, wanted, caught: true);
            return new(0, room ? "caught_stealing" : "item_transfer_refused");
        }

        string record = item.Record;
        int moved = InventoryCommands.MoveInto(storage, item, wanted, cold.Inventory!, bagFirst, out bool worn, cold);
        Crime.GoodsTakenObservers.Report(world, actor, container.Owner, CharacterId.None, container.Id, record, moved, caught: false);
        if (storage.Items.Contains(item)) item.Mark = mark;   // what stayed keeps its mark
        if (worn) world.SystemOf<ProductionSystem>()?.Assembly?.RefreshEquipment(cold);
        if (moved > 0) world.Machines.Touch();
        return moved > 0 ? new(moved) : new(0, "item_transfer_refused");
    }

    /// <summary>
    /// Transfers units for a serial world action without opening an inventory window. The caller admits the fixture and its visibility.
    /// </summary>
    internal static ContainerTransferResult TransferContainer(World world, CharacterId actor, Fixture container, string record, int count, bool take, PlayerId? issuer)
    {
        world.Physical.RequireSerial();
        if (count < 1 || container.Contents is not { } storage || container.Lock is { EffectivelyLocked: true }
            || !world.Characters.TryResolveNext(actor, out int slot) || world.Characters.Cold(slot) is not { Inventory: { } root } cold)
            return new(0, "container_unavailable");
        if (cold.IsPlayer && world.Players.RequiresExplicitControl && (issuer is not { } player || !world.Players.CanControl(player, actor)))
            return new(0, "inventory_authority");

        var item = (take ? storage.Items : root.All()).FirstOrDefault(item => item.Record == record && !item.Death && !item.LockedOn);
        if (item is null) return new(0, "item_unavailable");
        return TransferContainerValidated(world, actor, container, cold, root, item, count, take, issuer);
    }

    /// <summary>
    /// Transfers units of a specific <see cref="ItemInstance"/> to or from a reachable container fixture without substituting another stack,
    /// preserving native reach, lock, theft and witness rules.
    /// </summary>
    internal static ContainerTransferResult TransferContainerItem(World world, CharacterId actor, Fixture container, ItemInstance item, int count,
        bool take, PlayerId? issuer)
    {
        world.Physical.RequireSerial();
        ArgumentNullException.ThrowIfNull(item);
        if (count < 1 || container.Contents is not { } storage || container.Lock is { EffectivelyLocked: true }
            || !world.Characters.TryResolveNext(actor, out int slot) || world.Characters.Cold(slot) is not { Inventory: { } root } cold
            || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone)
            return new(0, "container_unavailable");
        if (cold.IsPlayer && world.Players.RequiresExplicitControl && (issuer is not { } player || !world.Players.CanControl(player, actor)))
            return new(0, "inventory_authority");
        if (!ContainerAccess.InTradingRange(world, slot, container)) return new(0, "out_of_range");
        if (item.Death || item.LockedOn || (take ? !storage.Items.Contains(item) || ContainerSections.Find(world, container.Id, item.Section) is not null
            : Player.HeldItems.HolderOf(root, item) is null || !InventoryCommands.IsMovableSection(item.Section)))
            return new(0, "item_unavailable");

        return TransferContainerValidated(world, actor, container, cold, root, item, count, take, issuer);
    }

    /// <summary>
    /// Commits a validated container transfer in either direction using native theft and mark rules.
    /// </summary>
    static ContainerTransferResult TransferContainerValidated(World world, CharacterId actor, Fixture container, CharacterCold cold, Inventory root,
        ItemInstance item, int count, bool take, PlayerId? issuer)
    {
        if (take)
            return TakeFromContainer(world, container, cold, actor, item, count, cold.IsPlayer && world.TakeIntoBackpack, cold.IsPlayer ? issuer : null);

        int moved = PutInContainer(world, container, cold, root, item, count, x: -1, y: 0);
        return moved > 0 ? new(moved) : new(0, "item_transfer_refused");
    }

    /// <summary>
    /// Transfers items to or from a machine storage grid (<paramref name="slot"/> = -1), output/crafted slot (-2) or recipe input slot (&gt;= 0),
    /// preserving native reach, storage filtering, theft and witness rules.
    /// </summary>
    internal static ContainerTransferResult TransferMachineSlot(World world, CharacterId actor, string siteId, int slot, ItemInstance? item, int count,
        bool take, PlayerId? issuer)
    {
        world.Physical.RequireSerial();
        if (count < 1 || string.IsNullOrEmpty(siteId) || world.SystemOf<ProductionSystem>() is not { } prod
            || !world.Characters.TryResolveNext(actor, out int actorSlot)
            || world.Characters.Cold(actorSlot) is not { Inventory: { } root } cold
            || cold.Medical is { Incapacitated: true } || cold.IsImprisoned || !cold.CarriedBy.IsNone)
            return new(0, "machine_unavailable");
        if (cold.IsPlayer && world.Players.RequiresExplicitControl && (issuer is not { } player || !world.Players.CanControl(player, actor)))
            return new(0, "inventory_authority");
        if (prod.Site(world, siteId) is not { Complete: true } site || prod.Ensure(world, site) is not { Closed: false } machine)
            return new(0, "machine_unavailable");
        if (!prod.InTradingReach(site, world.Characters.Next[actorSlot].Position)) return new(0, "out_of_range");

        return take
            ? prod.TakeFromMachineSlot(world, actor, cold, site, machine, slot, item, count, cold.IsPlayer ? issuer : null)
            : prod.PutInMachineSlot(world, cold, root, site, machine, slot, item, count);
    }

    /// <summary>
    /// Takes from a machine's storage, crafted output, resource output or recipe input using native theft and capacity checks.
    /// </summary>
    ContainerTransferResult TakeFromMachineSlot(World world, CharacterId actor, CharacterCold cold, BuildSite site, Machine machine, int slot,
        ItemInstance? item, int count, PlayerId? issuer)
    {
        bool bagFirst = cold.IsPlayer && world.TakeIntoBackpack || InventoryCommands.MainClosed(cold);
        int index = -1;
        string record;
        int wanted;
        if (slot == -1)
        {
            if (machine.Storage is not { } storage || item is null || item.Death || item.LockedOn
                || (index = storage.Items.IndexOf(item)) < 0)
                return new(0, "item_unavailable");
            int click = InventoryCommands.ClickCount(item, count);
            (record, wanted) = (item.Record, click == 0 ? item.Quantity : Math.Min(click, item.Quantity));
        }
        else if (slot == -2 && machine.Craft is { } craft)
        {
            if (item is null || item.Death || item.LockedOn || (index = craft.Done.IndexOf(item)) < 0)
                return new(0, "item_unavailable");
            (record, wanted) = (item.Record, Math.Min(count, item.Quantity));
        }
        else if (slot == -2)
        {
            if (machine.Output is not { Count: > 0 } output) return new(0, "item_unavailable");
            (record, wanted) = (output.Recipe.Item, Math.Min(count, output.Count));
        }
        else if (slot >= 0 && slot < machine.Inputs.Length)
        {
            var held = InputHeld(machine.Inputs[slot]);
            if (held.Count <= 0) return new(0, "item_unavailable");
            (record, wanted) = (held.Item, Math.Min(count, held.Count));
        }
        else return new(0, "slot_unavailable");

        var goods = TownGoods(world, site.Id);
        int owner = goods?.Owner ?? site.Owner;
        var take = new TakeFromMachine(actor, site.Id, slot, index, count) { Tick = world.Tick, BagFirst = bagFirst, Issuer = issuer };
        bool room = true;
        if (CaughtTaking(world, goods, actor, cold, with => room = RoomFor(world, machine, cold, take, with), out var mark, issuer))
        {
            if (owner >= 0) Crime.GoodsTakenObservers.Report(world, actor, owner, CharacterId.None, site.Id, record, wanted, true);
            return new(0, room ? "caught_stealing" : "no_inventory_space");
        }

        int moved = TakeOut(world, machine, cold, take, mark);
        if (owner >= 0) Crime.GoodsTakenObservers.Report(world, actor, owner, CharacterId.None, site.Id, record, moved, caught: false);
        return moved > 0 ? new(moved) : new(0, "no_inventory_space");
    }

    /// <summary>
    /// Deposits an actor's specific <see cref="ItemInstance"/> into a machine storage grid or recipe input slot.
    /// </summary>
    ContainerTransferResult PutInMachineSlot(World world, CharacterCold cold, Inventory root, BuildSite site, Machine machine, int slot,
        ItemInstance? item, int count)
    {
        if (slot < -1 || slot >= machine.Inputs.Length) return new(0, "slot_unavailable");
        if (item is null || item.Death || item.LockedOn || !InventoryCommands.IsMovableSection(item.Section)
            || Player.HeldItems.HolderOf(root, item) is not { } owner)
            return new(0, "item_unavailable");

        bool worn = InventoryCommands.IsEquipmentSection(item.Section);
        int before = item.Quantity;
        int moved;
        if (slot >= 0)
        {
            var input = machine.Inputs[slot];
            if (!input.Takes(item.Record)) return new(0, "item_transfer_refused");
            int room = input.Recipe.Capacity - input.Count;
            moved = Math.Min(room, Math.Min(count, item.Quantity));
            if (moved <= 0) return new(0, "no_inventory_space");
            input.Count += moved;
            item.Quantity -= moved;
            if (item.Quantity == 0) owner.Remove(item);
        }
        else
        {
            if (machine.Storage is not { } storage || item.Contents is not null && item.Section == "backpack_attach")
                return new(0, "slot_unavailable");
            if (machine.Data.IsStorage && !machine.Data.TakesByHand(item.Record, item.Type))
                return new(0, "item_transfer_refused");
            var mark = Player.HeldItemTheft.StoreMark(world, site.Id, item);
            if (!PutInGrid(owner, item, storage, count, -1, 0, mark)) return new(0, "no_inventory_space");
            moved = owner.Items.Contains(item) ? before - item.Quantity : before;
        }

        world.Machines.Touch();
        if (worn) Assembly?.RefreshEquipment(cold);
        return moved > 0 ? new(moved) : new(0, "item_transfer_refused");
    }

    /// <summary>
    /// The crime side of a take out of <paramref name="container"/>: the Theft and the steal roll (<see cref="Crime.CrimeSystem.Steal"/>), or the
    /// Theft alone when the taker has no <paramref name="room"/> (<see cref="Crime.CrimeSystem.PendSteal"/>: no roll, no thievery XP, #796). True:
    /// caught or no room, nothing moves.
    /// </summary>
    static bool Caught(World world, Locks.Fixture container, CharacterId taker, bool room, bool authorized = false)
    {
        if (authorized || world.SystemOf<Crime.CrimeSystem>() is not { } crimes || !world.Characters.TryResolveNext(taker, out int thief)) return !room;

        if (!room) crimes.PendSteal(world, thief, container, Crime.CrimeSystem.TakeKind.RightClick);
        return !room || crimes.Steal(world, thief, container, Crime.CrimeSystem.TakeKind.RightClick);
    }

    /// <summary>
    /// The complete machine at <paramref name="site"/> when <paramref name="who"/> (one of the player's characters) may move items in and out of it
    /// from where it stands, the site's or the character's being the source (<paramref name="fromSite"/>); posts "Out of trading range." when it is
    /// too far. For the held item (<see cref="PlayerState.Held"/>).
    /// </summary>
    internal Machine? Reach(World world, CharacterId who, string site, bool fromSite, out CharacterCold? cold)
    {
        cold = null;
        if (Site(world, site) is not { Complete: true } built || Ensure(world, built) is not { } m || !Near(world, who, built, fromSite, out var c))
            return null;

        cold = c;
        return m;
    }

    /// <summary>
    /// Puts the player's item into the machine (or the container) named.
    /// </summary>
    void Put(World world, PutInMachine put)
    {
        if (put.Count < 0 || put.Slot < -1 || !world.MayOrder(put, put.Character)) return;
        if (put.ContainerSessionId != 0 || world.Machines.Find(put.Site) is null)
        {
            var container = ContainerAccess.ContainerFor(world, put.Site, put.Character, out var holder, put, put.ContainerSessionId);
            if (container is not null && holder is not null && put.Slot == -1)
            {
                PutInContainer(world, container, holder, put);
                return;
            }
            if (container is not null || put.ContainerSessionId != 0)
            {
                put.Report(ItemOutcome.Denied);
                return;
            }
        }

        if (Site(world, put.Site) is not { Complete: true } site || !MayTransferMachine(world, put, site)
            || Ensure(world, site) is not { Closed: false } m || !Near(world, put.Character, site, fromSite: false, out var cold, put.Issuer))
        {
            put.Report(ItemOutcome.Denied);
            return;
        }
        if (!MachineGrid(world, put, m, put.Slot, cold.Inventory!, out var storage, out ulong revision)) return;

        var root = cold.Inventory!;
        if (!ResolveDeposit(world, put, root, storage, revision, out var item)) return;
        if (item.LockedOn || !InventoryCommands.IsMovableSection(item.Section)) return;
        var owner = Player.HeldItems.HolderOf(root, item);
        if (owner is null) return;

        // A worn item re-dresses the character, so a weapon put away leaves its hand (#761).
        bool worn = InventoryCommands.IsEquipmentSection(item.Section);
        int before = item.Quantity;
        bool moved = put.Slot >= 0 ? PutInInput(m, owner, item, put) : PutInStorage(world, m, owner, item, put);
        if (!moved) return;

        world.Machines.Touch();
        if (worn) Assembly?.RefreshEquipment(cold);
        if (put.Slot >= 0) RememberSlot(world, put, m, root);
        put.Report(ItemOutcome.Moved, owner.Items.Contains(item) ? before - item.Quantity : before);
    }

    /// <summary>
    /// Consecutive one-unit inputs from the same display can consume their own change to a recipe slot.
    /// Exact before and after revisions exclude intervening work, another user, or a different character.
    /// </summary>
    sealed record SlotChange(CharacterControl Grant, int Slot, bool Take, ulong MachineBefore, ulong InventoryBefore,
        ulong MachineAfter, ulong InventoryAfter);

    /// <summary>
    /// One latest successful recipe operation per live machine. Stock grids use their individual stack identities.
    /// </summary>
    readonly ConditionalWeakTable<Machine, SlotChange> _slotChanges = new();

    /// <summary>
    /// Finished crafts and strays are ordered lists. They always require a fresh display when a stack disappears.
    /// </summary>
    static int? RepeatableSlot(StorageTransferCommand command, Machine machine) => command switch
    {
        TakeFromMachine { Count: 1, Slot: -2, Item: not null } when machine.Craft is null => -2,
        TakeFromMachine { Count: 1, Slot: var slot, Item: not null } when (uint)slot < machine.Inputs.Length
            && machine.Inputs[slot].Strays.Count == 0 => slot,
        PutInMachine { Count: 1, Slot: >= 0, X: < 0, Item.ReferenceStamp: > 0 } put => put.Slot,
        _ => null
    };

    /// <summary>
    /// Track only successful moves of a remote, granted actor, including the inventory that received or supplied the unit.
    /// </summary>
    void RememberSlot(World world, StorageTransferCommand command, Machine machine, Inventory inventory)
    {
        if (command.Issuer is null || command.ControlGrants is not [var grant] || RepeatableSlot(command, machine) is not { } slot) return;
        _slotChanges.AddOrUpdate(machine, new(grant, slot, command is TakeFromMachine, command.StorageRevision, command.InventoryRevision,
            world.MachineRevision(machine), world.InventoryRevision(inventory)));
    }

    /// <summary>
    /// The original click and both current revisions must describe a single uninterrupted sequence.
    /// </summary>
    bool OwnSlotChange(World world, StorageTransferCommand command, Machine machine, Inventory inventory, ulong live) =>
        command.ControlGrants is [var grant] && _slotChanges.TryGetValue(machine, out var last)
        && last.Grant == grant && last.Take == (command is TakeFromMachine) && last.Slot == RepeatableSlot(command, machine)
        && last.MachineBefore == command.StorageRevision && last.InventoryBefore == command.InventoryRevision
        && last.MachineAfter == live && last.InventoryAfter == world.InventoryRevision(inventory);

    /// <summary>
    /// A stale explicit placement cannot be rebound. Stamped storage clicks validate the corresponding grid and stack.
    /// </summary>
    bool MachineGrid(World world, StorageTransferCommand command, Machine machine, int slot, Inventory inventory,
        out Inventory? grid, out ulong revision)
    {
        grid = slot == -1 ? machine.Storage : null;
        revision = 0;
        if (slot == -1 && grid is null) return false;
        if (command.Issuer is null && command.StorageRevision == 0) return world.InventoryMatches(command, inventory);

        bool automatic = command is TakeFromMachine { Item.ReferenceStamp: > 0 } or PutInMachine { X: < 0, Item.ReferenceStamp: > 0 };
        ulong live = world.MachineRevision(machine);
        if (grid is null)
        {
            if (live == command.StorageRevision && world.InventoryMatches(command, inventory)) return true;
            if (command.Issuer is not null && OwnSlotChange(world, command, machine, inventory, live)) return true;
            command.Report(ItemOutcome.Changed);
            return false;
        }
        if (live != command.StorageRevision && (!automatic || command.Issuer is null))
        {
            command.Report(ItemOutcome.Changed);
            return false;
        }
        revision = world.StorageRevision(machine, command.StorageRevision);
        if (revision != 0) return true;
        command.Report(ItemOutcome.Changed);
        return false;
    }

    /// <summary>
    /// Puts units of an item into the machine's input slot of its record, as many as it has room for. False when nothing moved.
    /// </summary>
    static bool PutInInput(Machine m, Inventory owner, ItemInstance item, PutInMachine put)
    {
        if (put.Slot >= m.Inputs.Length || m.Inputs[put.Slot] is not { } input || !input.Takes(item.Record)) return false;
        int room = input.Recipe.Capacity - input.Count;
        int n = Math.Min(room, put.Count > 0 ? Math.Min(put.Count, item.Quantity) : item.Quantity);
        if (n <= 0)
        {
            put.Report(ItemOutcome.Full);
            return false;
        }

        input.Count += n;
        item.Quantity -= n;
        if (item.Quantity == 0) owner.Remove(item);
        return true;
    }

    /// <summary>
    /// Puts an item into the machine's storage grid (<see cref="PutInGrid"/>); a storage refuses what it does not take by hand. False when nothing
    /// moved.
    /// </summary>
    static bool PutInStorage(World world, Machine m, Inventory owner, ItemInstance item, PutInMachine put)
    {
        if (m.Storage is not { } storage || m.Closed || item.Contents is not null && item.Section == "backpack_attach") return false;
        if (m.Data.IsStorage && !m.Data.TakesByHand(item.Record, item.Type))
        {
            world.Post(put.Issuer ?? PlayerId.Local, $"{ShownText.Record(m.Data.Id, m.Data.Name)} does not take {item.ShownName()}.");
            return false;
        }

        var mark = Player.HeldItemTheft.StoreMark(world, put.Site, item);
        if (PutInGrid(owner, item, storage, put.Count, put.X, put.Y, mark)) return true;
        put.Report(ItemOutcome.Full);
        return false;
    }

    /// <summary>
    /// Takes an item out of the machine (or the container) named.
    /// </summary>
    void Take(World world, TakeFromMachine take)
    {
        if (take.Count < 0 || !world.MayOrder(take, take.Character)) return;
        if (take.ContainerSessionId != 0 || world.Machines.Find(take.Site) is null)
        {
            var container = ContainerAccess.ContainerFor(world, take.Site, take.Character, out var holder, take, take.ContainerSessionId);
            if (container is not null && holder is not null && take.Slot == -1) TakeFromContainer(world, container, holder, take);
            else take.Report(ItemOutcome.Denied);
            return;
        }

        if (Site(world, take.Site) is not { Complete: true } site || !MayTransferMachine(world, take, site)
            || world.Machines.Find(take.Site) is not { Closed: false } m || !Near(world, take.Character, site, fromSite: true, out var cold, take.Issuer))
        {
            take.Report(ItemOutcome.Denied);
            return;
        }

        if (!MachineGrid(world, take, m, take.Slot, cold.Inventory!, out var storage, out ulong revision)) return;
        if (storage is not null)
        {
            if (!ResolveWithdrawal(world, take, storage, revision, cold.Inventory!, out int index)) return;
            take = take with { Index = index };
        }
        TakeGoods(world, m, site, cold, take);
    }

    /// <summary>
    /// Resolve theft and capacity for the same stack that passed the version checks.
    /// </summary>
    void TakeGoods(World world, Machine m, BuildSite site, CharacterCold cold, TakeFromMachine take)
    {
        var goods = TownGoods(world, take.Site);
        int owner = goods?.Owner ?? site.Owner;
        var (record, wanted) = Wanted(m, take);
        if (wanted <= 0 || take.Slot != -1 && take.Item is { } token && token.Record != record)
        {
            take.Report(ItemOutcome.Changed);
            return;
        }
        bool room = true;
        if (CaughtTaking(world, goods, take.Character, cold, with => room = RoomFor(world, m, cold, take, with), out var mark, take.Issuer))
        {
            if (owner >= 0) Crime.GoodsTakenObservers.Report(world, take.Character, owner, CharacterId.None, take.Site, record, wanted, true);
            take.Report(room ? ItemOutcome.Denied : ItemOutcome.Full);
            return;
        }

        int moved = TakeOut(world, m, cold, take, mark);
        if (moved > 0 && take.Slot != -1) RememberSlot(world, take, m, cold.Inventory!);
        if (owner >= 0) Crime.GoodsTakenObservers.Report(world, take.Character, owner, CharacterId.None, take.Site, record, moved, caught: false);
        take.Report(moved > 0 ? ItemOutcome.Moved : ItemOutcome.Full, moved);
    }

    /// <summary>
    /// What a take out of machine <paramref name="m"/> asks for: the item record and the units (a stored item's click count, a crafted item, the
    /// output's or an input's units); none for a bad slot or index.
    /// </summary>
    static (string Record, int Units) Wanted(Machine m, TakeFromMachine take)
    {
        int Clamp(int count) => take.Count > 0 ? Math.Min(count, take.Count) : count;

        if (take.Slot == -1)
        {
            if (m.Storage is not { } storage || (uint)take.Index >= storage.Items.Count) return ("", 0);

            var item = storage.Items[take.Index];
            int count = InventoryCommands.ClickCount(item, take.Count);
            return (item.Record, count == 0 ? item.Quantity : Math.Min(count, item.Quantity));
        }

        if (take.Slot == -2 && m.Craft is { } craft)
        {
            if (take.Index < 0 || take.Index >= craft.Done.Count) return ("", 0);

            var made = craft.Done[take.Index];
            return (made.Record, Clamp(made.Quantity));
        }
        if (take.Slot == -2) return m.Output is { } output ? (output.Recipe.Item, Clamp(output.Count)) : ("", 0);

        if (take.Slot < 0 || take.Slot >= m.Inputs.Length) return ("", 0);

        var (record, units) = InputHeld(m.Inputs[take.Slot]);
        return (record, Clamp(units));
    }

    /// <summary>
    /// What a take out of an input section gets: its first leftover stack (<see cref="InputSlot.Strays"/>), else its own items.
    /// </summary>
    static (string Item, int Count) InputHeld(InputSlot input) =>
        input.Strays is [var first, ..] ? (first.Item, first.Count) : (input.Item, input.Count);

    /// <summary>
    /// The take itself, once it is not caught: a stored item, a crafted one, or units of the output or an input.
    /// </summary>
    int TakeOut(World world, Machine m, CharacterCold cold, TakeFromMachine take, StolenMark mark)
    {
        if (take.Slot == -1) return TakeStored(world, m, cold, take, mark);
        if (take.Slot == -2 && m.Craft is { } craft)
            return TakeCrafted(world, craft, cold, take.Index, take.Count, mark, BagFirst(world, cold, take));

        (string Item, int Count) held = take.Slot == -2
            ? (m.Output?.Recipe.Item ?? "", m.Output?.Count ?? 0)
            : take.Slot >= 0 && take.Slot < m.Inputs.Length ? InputHeld(m.Inputs[take.Slot]) : ("", 0);
        if (take.Count > 0) held.Count = Math.Min(held.Count, take.Count);
        if (held.Count <= 0 || _items.Create(held.Item, held.Count) is not { } made) return 0;
        made.Mark = mark;
        int moved = Placed(cold, made, BagFirst(world, cold, take));
        if (moved <= 0) return 0;
        if (take.Slot == -2) m.Output!.Count -= moved;
        else if (m.Inputs[take.Slot].Strays.Count > 0) m.Inputs[take.Slot].TakeStray(held.Item, moved);
        else m.Inputs[take.Slot].Count -= moved;
        world.Machines.Touch();
        return moved;
    }

    /// <summary>
    /// Whether a take puts into the taker's bag first: its bag window is open, "Loot into backpack" is on or its main grid is shut.
    /// </summary>
    static bool BagFirst(World world, CharacterCold cold, TakeFromMachine take) => take.BagFirst || cold.IsPlayer && world.TakeIntoBackpack
        || InventoryCommands.MainClosed(cold);

    /// <summary>
    /// Whether the take out of town machine <paramref name="m"/> finds room for one unit with the stolen mark <paramref name="mark"/> (a dry run): a
    /// stored item as <see cref="TakeStored"/> moves it, an output or input unit as <see cref="Placed"/> adds it. A take that moves nothing for other
    /// reasons (a bad index, a crafted item) counts as room, so its own refusal stands.
    /// </summary>
    bool RoomFor(World world, Machine m, CharacterCold cold, TakeFromMachine take, StolenMark mark)
    {
        if (take.Slot == -1)
        {
            if (m.Storage is not { } storage || take.Index < 0 || take.Index >= storage.Items.Count) return true;

            var item = storage.Items[take.Index];
            var kept = item.Mark;
            if (mark != StolenMark.None && kept == StolenMark.None) item.Mark = mark;
            bool room = InventoryCommands.HasRoomFor(cold.Inventory!, item, BagFirst(world, cold, take), cold);
            item.Mark = kept;
            return room;
        }
        if (take.Slot == -2 && m.Craft is not null) return true;

        string record = take.Slot == -2 ? m.Output?.Recipe.Item ?? ""
            : take.Slot >= 0 && take.Slot < m.Inputs.Length ? InputHeld(m.Inputs[take.Slot]).Item
            : "";
        if (_items.Create(record, 1) is not { } unit) return true;

        unit.Mark = mark;
        return cold.Inventory!.HasRoomFor(unit, InventoryCommands.MainClosed(cold));
    }

    /// <summary>
    /// Takes an item out of a machine's storage grid into the character's inventory (what does not fit stays in the storage); the units taken get
    /// <paramref name="mark"/> when it is a theft (<see cref="CaughtTaking"/>).
    /// </summary>
    int TakeStored(World world, Machine m, CharacterCold cold, TakeFromMachine take, StolenMark mark)
    {
        if (m.Storage is not { } storage || m.Closed || take.Index < 0 || take.Index >= storage.Items.Count) return 0;

        var item = storage.Items[take.Index];
        var kept = item.Mark;
        if (mark != StolenMark.None && kept == StolenMark.None) item.Mark = mark;

        int moved = InventoryCommands.MoveInto(storage, item, InventoryCommands.ClickCount(item, take.Count), cold.Inventory!,
            BagFirst(world, cold, take), out bool worn, cold);
        if (storage.Items.Contains(item)) item.Mark = kept;   // what stayed keeps its mark
        if (moved > 0) world.Machines.Touch();
        if (worn) Assembly?.RefreshEquipment(cold);
        return moved;
    }

    #endregion

}
