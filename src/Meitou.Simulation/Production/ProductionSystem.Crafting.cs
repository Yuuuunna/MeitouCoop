using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Perception;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation.Items;

namespace Meitou.Simulation.Production;
/// <summary>
/// Crafting benches (docs/game/buildings-production.md "Crafting", docs/simulation.md "Production"): a queue per bench, worked by its operators; each
/// craft binds the bench's input sections to its ingredients, draws them as the work goes, and puts the finished item into the bench's output.
/// </summary>
public sealed partial class ProductionSystem
{
    /// <summary>
    /// How many crafts a bench's queue holds (engine choice; the original's limit is Unknown).
    /// </summary>
    public const int MaxCraftQueue = 20;

    /// <summary>
    /// The cache of <see cref="EverEnabled"/>.
    /// </summary>
    HashSet<(CraftKind, string)>? _everEnabled;

    /// <summary>
    /// The benches' published craft options (<see cref="CraftsView"/>).
    /// </summary>
    readonly CraftOptionsCache _craftOptions;

    /// <summary>
    /// The benches' published smiths (<see cref="SmithsView"/>).
    /// </summary>
    readonly SmithViewCache _smiths;

    /// <summary>
    /// The crafting stations last published (<see cref="CraftStationsView"/>), handed out again while unchanged.
    /// </summary>
    readonly Dictionary<int, IReadOnlyList<CraftStationView>> _craftStationViews = [];

    /// <summary>
    /// The crafts some research can unlock; a record no research enables is never offered (<see cref="EverOffered"/>).
    /// </summary>
    HashSet<(CraftKind, string)> EverEnabled()
    {
        if (_everEnabled is not null) return _everEnabled;
        _allResearch ??= ResearchData.LoadAll(_db);
        return _everEnabled = [.. _allResearch.SelectMany(r => r.EnableCrafts.Select(e => (e.Kind, e.Id)))];
    }

    /// <summary>
    /// Whether the player can queue an option now: its record (and a weapon's model) unlocked, and its level within the bench's tech level.
    /// </summary>
    public bool CanCraft(World world, CraftBench bench, CraftOption option) => CanCraft(world, bench, option, world.Player.Faction);

    /// <summary>
    /// Whether a finished research has enabled the weapon type or model <paramref name="id"/>.
    /// </summary>
    bool Researched(World world, string id, int faction) => ResearchFor(world, faction).UnlockedCrafts.Contains((CraftKind.Weapon, id));

    /// <summary>
    /// Whether some research could enable the option: its record (a weapon's type and model each) is in a research's enable lists. The original's
    /// bench never lists one that cannot be (<see cref="CanCraft"/>), so the Craft tab leaves it out.
    /// </summary>
    bool EverOffered(CraftOption option) =>
        EverEnabled().Contains((option.Kind, option.Item))
            && (option.Model is null || EverEnabled().Contains((CraftKind.Weapon, option.Model)));

    /// <summary>
    /// The recipe of a bench option on the machine.
    /// </summary>
    CraftRecipe RecipeOf(Machine m, CraftOption option) => m.Data.Craft!.Recipe(_db, _constants, option, m.Data.Inputs);
    /// <summary>
    /// Queues a craft (its count, up to <see cref = "MaxCraftQueue"/>) when the bench offers it and the player can craft it, and binds the sections to
    /// the first job.
    /// </summary>
    void QueueCraft(World world, QueueCraft order)
    {
        if (!MayControlMachine(world, order, order.Site) || order.Issuer is not null && (order.Count <= 0 || order.Count > MaxCraftQueue))
            return;
        if (world.Machines.Find(order.Site) is not { Craft: { } state, Data.Craft: { } bench } m)
            return;
        if (Site(world, order.Site) is not { Owner: >= 0 } site)
            return;
        if (bench.Options.FirstOrDefault(o => o.Key == order.Option) is not { } option || !CanCraft(world, bench, option, site.Owner))
            return;
        for (int i = 0; i < Math.Max(1, order.Count) && state.Queue.Count < MaxCraftQueue; i++)
            state.Queue.Add(new CraftJob(RecipeOf(m, option)));
        state.QueueRevision++;
        Bind(world, m, state, state.Queue[0]);
        world.Machines.Touch();
    }

    /// <summary>
    /// Takes a craft off a bench's queue and binds the sections to the new first job.
    /// </summary>
    void CancelCraft(World world, CancelCraft order)
    {
        if (!MayControlMachine(world, order, order.Site))
            return;
        if (world.Machines.Find(order.Site)is not { Craft: { } state } m || order.Index < 0 || order.Index >= state.Queue.Count)
            return;
        state.Queue.RemoveAt(order.Index);
        state.QueueRevision++;
        if (state.Queue.Count > 0) Bind(world, m, state, state.Queue[0]);
        world.Machines.Touch();
    }

    /// <summary>
    /// Moves the existing job, retaining its progress and critical roll. A craft finishing between the press and drop can invalidate the row indices.
    /// </summary>
    void MoveCraft(World world, MoveCraft order)
    {
        if (!MayControlMachine(world, order, order.Site)) return;
        if (order.Issuer is not null && (order.ExpectedRevision is null || order.Expected.Count > MaxCraftQueue)) return;
        if (world.Machines.Find(order.Site) is not { Craft: { } state } machine) return;
        if (order.ExpectedRevision is { } revision && state.QueueRevision != revision) return;

        var queue = state.Queue;
        bool inRange = (uint)order.From < (uint)queue.Count && (uint)order.To < (uint)queue.Count;
        if (order.From == order.To || !inRange || !queue.Select(job => job.Option.Key).SequenceEqual(order.Expected)) return;

        var job = queue[order.From];
        queue.RemoveAt(order.From);
        queue.Insert(order.To, job);
        state.QueueRevision++;
        Bind(world, machine, state, queue[0]);
        world.Machines.Touch();
    }

    /// <summary>
    /// Units of the first finished stack the output already holds of this option (it stops the bench at the option's store).
    /// </summary>
    static int Held(CraftState state, CraftOption option) => state.Done.Where(d => d.Record == option.Item).Sum(d => d.Quantity);

    /// <summary>
    /// Whether the bench's output takes no more of this option: the option's store is held, or the output holds an item and no stack of the option's
    /// item with room. <b>Observed</b> with the harness (cooking stove, Dried Gristle Flaps, stackable 1): one finished item makes it "Output full" and
    /// the cook stops until it is taken (<c>FUN_1402bcac0</c> adds the item only while the <c>out</c> section holds less than its minimum stack, 1).
    /// </summary>
    internal static bool OutputFull(CraftState state, CraftOption option)
    {
        if (Held(state, option) >= option.Store) return true;

        return state.Done.Count > 0 && !state.Done.Any(d => d.Record == option.Item && d.Quantity < d.StackLimit);
    }

    /// <summary>
    /// Sets the input sections for the first craft (<b>Verified</b>, <c>CraftingBuilding::setProductionItem</c> <c>FUN_1402bb470</c>): section k
    /// takes ingredient k at its per-item amount; sections it does not use draw nothing. Done when the first craft changes (queued, cancelled,
    /// finished). The sections keep their items: only the two-section swap (<see cref="SwapCrossed"/>) moves any, and items of another record than
    /// the new ingredient stay as leftovers (<see cref="InputSlot.Strays"/>). Each section's level moves with its item: all sections store their
    /// level under their old item first, then a section taking an item gets the level stored for it (0 when none), so switching to another recipe
    /// and back returns the partly drawn ingredient.
    /// </summary>
    void Bind(World world, Machine m, CraftState state, CraftJob job)
    {
        if (state.Bound == job.Option.Key) return;

        foreach (var held in m.Inputs) Remember(state, held.Item, held.Level);
        var contents = TakeContents(m);
        SwapCrossed(world, m, job, contents);
        Apply(m, state, job);
        PutContents(m, contents);
        for (int k = 0; k < job.Recipe.Inputs.Count && k < m.Inputs.Length; k++)
        {
            if (state.Partial.Remove(m.Inputs[k].Item, out float level)) m.Inputs[k].Level = level;
            else m.Inputs[k].Level = 0;
        }
    }

    /// <summary>
    /// Empties each section into a list of its stacks, oldest first: its leftovers, then its own item.
    /// </summary>
    static List<(string Item, int Count)>[] TakeContents(Machine m)
    {
        var contents = new List<(string Item, int Count)>[m.Inputs.Length];
        for (int k = 0; k < m.Inputs.Length; k++)
        {
            var slot = m.Inputs[k];
            contents[k] = [.. slot.Strays.Select(s => (s.Item, s.Count))];
            if (slot.Count > 0) contents[k].Add((slot.Item, slot.Count));

            slot.Strays.Clear();
            slot.Count = 0;
            slot.Level = 0;
        }

        return contents;
    }

    /// <summary>
    /// The two-section swap of <c>FUN_1402bb470</c> (<b>Verified</b>, decompile): when neither of the first two sections' first stack is its new
    /// ingredient, the first stacks trade sections if one is the other section's new ingredient, or if section 2 gets no ingredient, holds nothing
    /// and section 1 holds something. A stack its new section has no room for falls on the ground at the bench (the building's drop,
    /// <c>FUN_14054e630</c>).
    /// </summary>
    void SwapCrossed(World world, Machine m, CraftJob job, List<(string Item, int Count)>[] contents)
    {
        if (m.Inputs.Length < 2) return;

        string? new0 = job.Recipe.Inputs.Count > 0 ? job.Recipe.Inputs[0].Item : null;
        string? new1 = job.Recipe.Inputs.Count > 1 ? job.Recipe.Inputs[1].Item : null;
        var first0 = contents[0].Count > 0 ? contents[0][0] : ((string Item, int Count)?)null;
        var first1 = contents[1].Count > 0 ? contents[1][0] : ((string Item, int Count)?)null;
        if (first0?.Item == new0 && new0 is not null || first1?.Item == new1 && new1 is not null) return;

        bool crossed = first0 is { } a && a.Item == new1 || first1 is { } b && b.Item == new0;
        bool intoSpare = new1 is null && first0 is not null && first1 is null;
        if (!crossed && !intoSpare) return;

        if (first0 is not null) contents[0].RemoveAt(0);
        if (first1 is not null) contents[1].RemoveAt(0);
        if (first1 is { } to0) MoveInto(world, m, contents, 0, to0);
        if (first0 is { } to1) MoveInto(world, m, contents, 1, to1);
    }

    /// <summary>
    /// Puts a swapped stack after section <paramref name="k"/>'s stacks, or on the ground at the bench when the section has no room for it.
    /// </summary>
    void MoveInto(World world, Machine m, List<(string Item, int Count)>[] contents, int k, (string Item, int Count) stack)
    {
        int capacity = m.Inputs[k].Recipe.Capacity;
        int held = contents[k].Sum(s => s.Count);
        if (capacity <= 0 || held + stack.Count <= capacity)
        {
            contents[k].Add(stack);
            return;
        }

        if (_items.Create(stack.Item, stack.Count) is { } dropped) world.GroundItems.Drop(dropped, m.Position, 0);
    }

    /// <summary>
    /// Puts the sections' stacks back after the craft's items are set: a section's own ingredient as its items, anything else (and all an unused
    /// section holds) as leftovers.
    /// </summary>
    static void PutContents(Machine m, List<(string Item, int Count)>[] contents)
    {
        for (int k = 0; k < m.Inputs.Length; k++)
        {
            var slot = m.Inputs[k];
            foreach (var (item, count) in contents[k])
            {
                if (!slot.Idle && item == slot.Item) slot.Count += count;
                else slot.AddStray(item, count);
            }
        }
    }

    /// <summary>
    /// Stores a section's level under its item (a level of 0 forgets it).
    /// </summary>
    static void Remember(CraftState state, string item, float level)
    {
        if (level > 0) state.Partial[item] = level;
        else state.Partial.Remove(item);
    }

    /// <summary>
    /// A remembered level read from a save (an item that is not in the game is dropped).
    /// </summary>
    internal void RestorePartial(Machine m, string item, float level)
    {
        if (m.Craft is { } state && level > 0 && _items.Info(item) is not null) state.Partial[item] = level;
    }

    /// <summary>
    /// The item of section <paramref name="k"/> for a craft: the recipe's ingredient, else the section's own item.
    /// </summary>
    static string ItemOf(Machine m, CraftJob job, int k) => k < job.Recipe.Inputs.Count ? job.Recipe.Inputs[k].Item : m.Inputs[k].Recipe.Item;

    /// <summary>
    /// Sets the sections' items and rates for a craft (also on load, before the saved section items are read back).
    /// </summary>
    static void Apply(Machine m, CraftState state, CraftJob job)
    {
        state.Bound = job.Option.Key;
        for (int k = 0; k < m.Inputs.Length; k++)
        {
            m.Inputs[k].Item = ItemOf(m, job, k);
            m.Inputs[k].Rate = k < job.Recipe.Inputs.Count ? job.Recipe.Inputs[k].PerItem : 0;
            m.Inputs[k].Idle = k >= job.Recipe.Inputs.Count;
        }
    }

    /// <summary>
    /// Each bench whose first queued craft a code mod holds gets its first craft whose item is free moved to the front of the queue and its sections
    /// bound to it (docs/modding.md "Production holds"); nothing without a hold, while the front craft is free, or when every queued item is held.
    /// </summary>
    void FrontUnheld(World world)
    {
        if (!world.ProductionHolds.Active) return;

        foreach (var m in world.Machines.All)
        {
            if (m.Craft is not { Queue.Count: > 1 } state || !Held(world, m, state.Queue[0].Option.Item)) continue;

            int k = state.Queue.FindIndex(j => !Held(world, m, j.Option.Item));
            if (k <= 0) continue;

            var job = state.Queue[k];
            state.Queue.RemoveAt(k);
            state.Queue.Insert(0, job);
            Bind(world, m, state, job);
            world.Machines.Touch();
        }
    }

    /// <summary>
    /// One operator's work on a bench (<b>Observed</b>, <c>CraftingBuilding::vfunc_150</c>): <c>rate x s x option x P x dt / seconds</c> of the first
    /// craft, clamped to the inputs; the critical is rolled when the craft first gets work; at 0.999 the item is made.
    /// </summary>
    bool CraftStep(World world, Machine m, float skill, float s, float dt)
    {
        var state = m.Craft!;
        if (state.Queue.Count == 0)
        {
            m.Status = 0;
            return false;
        }

        var job = state.Queue[0];

        // Every queued item held (FrontUnheld brought any other forward): the bench waits (a code mod's production hold).
        if (Held(world, m, job.Option.Item)) return false;

        if (OutputFull(state, job.Option))
        {
            m.Status = 1;
            return false;
        }

        Bind(world, m, state, job);

        // Leftovers in a drawn section stop the bench (CraftingBuilding::update FUN_1402b5680, Verified: status 2 becomes 0) until taken.
        if (Array.Exists(m.Inputs, i => i.Invalid))
        {
            m.Status = 0;
            return false;
        }

        if (job.Critical == 2)
        {
            float chance = CraftBench.CriticalChance(Math.Max(0, skill), m.Data.Stat, job.Option.Level);
            float roll = Rng.Float(Rng.Hash(world.Seed, Rng.StableHash(m.Site), RngPurpose.Craft, (ulong)(uint)state.Rolls++));
            job.Critical = (byte)(roll < chance ? 1 : 0);
        }

        float amount = m.Data.Rate * WorkFactor(world, m) * s * Settings.ProductionOption * _constants.ProductionSpeed * dt
            / MathF.Max(1e-3f, job.Seconds);
        foreach (var input in m.Inputs)
            if (input.Rate > 0 && input.Level + input.Count < input.Rate * amount) amount = (input.Level + input.Count) / input.Rate;
        amount = MathF.Min(amount, 1 - job.Progress);
        if (amount <= 1e-9f)
        {
            m.Status = 0;
            return false;
        }

        m.Status = 2;
        foreach (var input in m.Inputs)
        {
            if (input.Rate <= 0) continue;
            float need = input.Rate * amount;
            while (input.Level < need && input.Count > 0) TakeInput(world, m, input);
            input.Level = MathF.Max(0, input.Level - need);
        }

        job.Progress += amount;
        if (job.Progress >= 0.999f) Finish(world, m, state, job, skill);
        return true;
    }

    /// <summary>
    /// A finished craft (<b>Observed</b>, <c>FUN_1402bcac0</c>): armour of the crafter's tier (one better on a critical), whatever the bench's
    /// tech level (<b>Verified</b>, disassembly: no bench field reaches the factory), and a robotic limb or crossbow of that grade as its level;
    /// a weapon of the next model up on a critical, else of the queued model, or when the crafter's skill is below its level, of the best model of
    /// the bench at or below the skill (<see cref="WeaponModel"/>); other items as they are. The craft leaves the queue, and with repeat on goes back to
    /// its end.
    /// </summary>
    void Finish(World world, Machine m, CraftState state, CraftJob job, float skill)
    {
        var option = job.Option;
        var bench = m.Data.Craft!;
        bool critical = job.Critical == 1;
        ItemInstance? made;
        switch (option.Kind)
        {
            case CraftKind.Armour:
                // the factory gives an armour piece its level from that quality
                made = _items.Create(option.Item, 1, CraftBench.ArmourQuality(skill, critical));
                break;
            case CraftKind.Robotics or CraftKind.Crossbow:
                made = _items.Create(option.Item, 1);
                if (made is not null) made.Level = CraftBench.ArmourQuality(skill, critical);
                break;
            case CraftKind.Weapon:
                var model = WeaponModel(bench, option, skill, critical);
                made = _items.Create(option.Item, 1);
                if (made is not null)
                {
                    made.Level = model.Level;
                    made.MaterialId = model.Model ?? "";
                    made.CompanyId = CraftBench.PlayerWeapons;
                }

                break;
            default:
                made = _items.Create(option.Item, 1);
                break;
        }

        state.Queue.RemoveAt(0);
        state.QueueRevision++;
        if (made is not null)
        {
            ItemCreatedObservers.Report(world, ItemCreatedKind.Crafted, made, m.Smith);
            made.Section = "out";
            if (state.Done.FirstOrDefault(d => d.Record == made.Record && d.Quality == made.Quality && d.MaterialId == made.MaterialId
                && d.Quantity < d.StackLimit) is { } stack)
                stack.Quantity++;
            else state.Done.Add(made);
        }

        if (state.Repeat) state.Queue.Add(new CraftJob(RecipeOf(m, option)));
        world.Machines.Touch();
    }

    /// <summary>
    /// The model a weapon craft comes out as (<b>Verified</b>, <c>FUN_1402bcac0</c>): on a critical the next model up (<see cref="CraftBench.CriticalModel"/>);
    /// otherwise the queued one, or below the crafter's skill the best model of the bench at or below the skill (else its lowest).
    /// </summary>
    internal static CraftOption WeaponModel(CraftBench bench, CraftOption option, float skill, bool critical)
    {
        if (critical)
        {
            var up = bench.CriticalModel(option.Level, skill);
            return option with { Model = up.ModelStringId, Level = up.Level };
        }

        if (skill >= option.Level) return option;
        return bench.Options.Where(o => o.Kind == CraftKind.Weapon && o.Item == option.Item && o.Level <= skill)
                .OrderByDescending(o => o.Level)
                .FirstOrDefault()
            ?? bench.Options.Where(o => o.Kind == CraftKind.Weapon && o.Item == option.Item).OrderBy(o => o.Level).First();
    }

    /// <summary>
    /// The Craft tab's Current Smith per bench: his name, effective level of the bench's stat and its multiplier's penalty, and for each queued craft
    /// what he would make (<see cref="CraftPrediction"/>). A bench's view is made again when its smith, his level or penalty, or its queue changed
    /// (<see cref="SmithViewCache"/>).
    /// </summary>
    public IReadOnlyDictionary<string, CraftSmithView> SmithsView(World world) => _smiths.Of(world);

    /// <summary>
    /// Every crafting bench's options by site: one list per bench record, made again when research unlocks change (<see cref="CraftOptionsCache"/>).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<CraftOptionView>> CraftsView(World world) => _craftOptions.Of(world);

    /// <summary>
    /// What a bench can craft, for its Craft tab: every option with its recipe and whether it can be queued now.
    /// </summary>
    public IReadOnlyList<CraftOptionView> CraftOptions(World world, string site) => _craftOptions.Of(world, site);

    /// <summary>
    /// The crafting stations the overview's Craft tab lists, in the machines' order: the original's STATIONS (<c>FUN_1402bed80</c>, <b>Verified</b>,
    /// decompile) collects the loaded buildings of crafting functionality whose faction is the player's or an ally of it (<c>FUN_1406b2630</c>), so a
    /// town's bench of another faction is left out (#1445). The same list while unchanged.
    /// </summary>
    public IReadOnlyList<CraftStationView> CraftStationsView(World world) => CraftStationsView(world, world.Player.Faction);

    /// <summary>
    /// The station list for an explicit viewing faction; callers still apply the recipient's asset permissions and observation scope.
    /// </summary>
    public IReadOnlyList<CraftStationView> CraftStationsView(World world, int faction)
    {
        var fresh = world.Machines.All
            .Where(m => m.Craft is not null)
            .Select(m => CraftStationOf(world, m, faction))
            .OfType<CraftStationView>()
            .ToArray();
        if (_craftStationViews.TryGetValue(faction, out var previous) && fresh.SequenceEqual(previous)) return previous;

        return _craftStationViews[faction] = fresh;
    }

    /// <summary>
    /// A crafting machine's station when its site stands and is the player's faction's or an ally's, named by its site, else its record; null for
    /// any other.
    /// </summary>
    CraftStationView? CraftStationOf(World world, Machine m, int faction)
    {
        if (Site(world, m.Site) is not { } site || !PlayerOrAlly(faction, site.Owner)) return null;
        if (TownBuildingOf(world, m.Site) is { } found && world.Fixtures.IsDestroyed(found.Building))
            return null;

        return new CraftStationView(m.Site, site.Name.Length > 0 ? site.Name : RecordName(site.Record));
    }

    /// <summary>
    /// A record's shown name; its id when it is missing.
    /// </summary>
    string RecordName(string record) => _db.Find(record) is { } r ? ShownText.Record(record, r.Name) : record;

    /// <summary>
    /// Whether <paramref name="owner"/> is the player's faction or one it regards as an ally (relation 50 or more, <c>FUN_1406b2630</c>).
    /// </summary>
    bool PlayerOrAlly(int player, int owner)
    {
        if (player < 0 || owner < 0) return false;
        if (owner == player) return true;

        return _towns?.Relations is { } r && r.Contains(player) && r.Contains(owner) && r.IsAlly(player, owner);
    }

    /// <summary>
    /// Every option of a crafting machine's bench with its recipe, whether it can be queued now and whether the ITEMS list shows it
    /// (<see cref="ListedModels"/>; <see cref="CraftOptionsCache"/> keeps them), in the ITEMS list's order (<c>FUN_1402bbd20</c>, <b>Verified</b>,
    /// decompile and disassembly of <c>FUN_1402ca390</c>): the kinds' blocks (<see cref="CraftBench.ListBlock"/>), the other kinds' records in their
    /// bench list's order, each weapon type's models best first. The original takes the weapon types in the order of the research manager's
    /// unlocked list, which it fills by walking a hash set of record addresses (<c>FUN_1408333b0</c>), so no data gives it; Meitou sorts them by name.
    /// </summary>
    IReadOnlyList<CraftOptionView> BuildCraftOptions(World world, Machine m)
    {
        if (m.Data.Craft is not { } bench) return [];

        int faction = Site(world, m.Site)?.Owner ?? world.Player.Faction;
        var listed = ListedModels(world, bench, faction);
        return [.. bench.Options
            .Where(EverOffered)
            .OrderBy(o => CraftBench.ListBlock(o.Kind))
            .ThenBy(o => o.Kind == CraftKind.Weapon ? RecordName(o.Item) : "", StringComparer.Ordinal)
            .ThenByDescending(o => o.Kind == CraftKind.Weapon ? o.Level : 0)
            .Select(o => OptionView(world, m, bench, o) with
            {
                Listed = Unlocked(world, o.Kind, o.Item, faction) && (o.Model is null || listed.Contains(o.Model)),
            })];
    }

    /// <summary>
    /// The weapon models a bench's ITEMS list shows (<c>FUN_1402bbd20</c>, <b>Verified</b>, decompile): of the models its <c>weapon crafts</c> hold
    /// that research has unlocked, the one scored highest (<c>FUN_1402b82a0</c>: its <c>PLAYER_WEAPONS</c> <c>weapon models</c> val0 plus that
    /// maker's <c>overall level</c>, the same for every model) and every one whose record has <c>craft list fixed</c>. Meitou takes the first in the
    /// maker's list of models tied for the highest.
    /// </summary>
    HashSet<string> ListedModels(World world, CraftBench bench, int faction)
    {
        var unlocked = bench.Options
            .Where(o => o.Kind == CraftKind.Weapon && o.Model is not null && Researched(world, o.Model, faction))
            .DistinctBy(o => o.Model)
            .ToList();
        var listed = unlocked
            .Where(o => _db.Find(o.Model!)?.GetBool("craft list fixed") == true)
            .Select(o => o.Model!)
            .ToHashSet(StringComparer.Ordinal);

        if (unlocked.MaxBy(o => o.Level) is { Model: { } best }) listed.Add(best);
        return listed;
    }

    /// <summary>
    /// One option of a bench as its Craft tab shows it.
    /// </summary>
    CraftOptionView OptionView(World world, Machine m, CraftBench bench, CraftOption option)
    {
        var recipe = RecipeOf(m, option);
        var inputs = recipe.Inputs.Select(i => (ShownItemName(i.Item), i.PerItem)).ToArray();
        bool can = CanCraft(world, bench, option, Site(world, m.Site)?.Owner ?? -1);
        var view = new CraftOptionView(option.Key, recipe.ShownName(_db), option.Kind, option.Level, recipe.Hours, inputs, can)
        {
            Product = Product(option) is { } made ? InventoryItemView.Of(0, made) : null,
        };

        return option.Kind switch
        {
            CraftKind.Armour => ArmourCosts(view, option),
            CraftKind.Weapon => view with { MaterialCost = _items.Db.Find(option.Item)?.GetInt("material cost", 4) ?? 4 },
            _ => view,
        };
    }

    /// <summary>
    /// The item a hovered ITEMS row describes (<b>Verified</b>, <c>FUN_1402b79b0</c>): the item factory's item of the option's record, armour at the
    /// quality <c>FUN_14082e6b0</c> gives level 40 with no critical, the other kinds at 0, a weapon of the option's model from the player's
    /// manufacturer.
    /// </summary>
    ItemInstance? Product(CraftOption option)
    {
        float quality = option.Kind == CraftKind.Armour ? CraftBench.ArmourQuality(40, false) : 0;
        var made = _items.Create(option.Item, 1, quality);
        if (made is null || option.Kind != CraftKind.Weapon) return made;

        made.Level = option.Level;
        made.MaterialId = option.Model ?? "";
        made.CompanyId = CraftBench.PlayerWeapons;
        return made;
    }

    /// <summary>
    /// An armour row's costs (<b>Verified</b>, <c>FUN_1402b79b0</c> and <c>FUN_1402b7800</c>): <c>total coverage</c> x 0.01, and that x the
    /// record's <c>fabrics amount</c>.
    /// </summary>
    CraftOptionView ArmourCosts(CraftOptionView view, CraftOption option)
    {
        var record = _items.Db.Find(option.Item);
        float materials = CraftBench.TotalCoverage(record) * 0.01f;
        return view with { MaterialCost = materials, FabricsCost = materials * (record?.GetFloat("fabrics amount", 0.2f) ?? 0.2f) };
    }

    /// <summary>
    /// A queued craft read from a save (dropped when the bench no longer offers it).
    /// </summary>
    internal void RestoreCraft(Machine m, string item, string? model, float progress, byte critical)
    {
        string key = model is null ? item : item + "|" + model;
        if (m.Craft is not { } state || m.Data.Craft?.Options.FirstOrDefault(o => o.Key == key) is not { } option) return;
        state.Queue.Add(new CraftJob(RecipeOf(m, option)) { Progress = Math.Clamp(progress, 0, 1), Critical = critical });
        state.QueueRevision++;
        if (state.Queue.Count == 1) Apply(m, state, state.Queue[0]);
    }

    /// <summary>
    /// A finished item (at most <paramref name="count"/> units, 0: all) taken from a bench's output into a character's inventory, its bag first with
    /// <paramref name="bagFirst"/> (what does not fit stays).
    /// </summary>
    void TakeCrafted(World world, Machine m, CraftState state, Inventory root, int index, int count, StolenMark mark, bool bagFirst = false)
    {
        if (index < 0 || index >= state.Done.Count) return;
        var item = state.Done[index];
        if (count > 0 && count < item.Quantity)
        {
            var unit = item.WithQuantity(count);
            if (unit.Mark == StolenMark.None) unit.Mark = mark;
            item.Quantity -= Placed(root, unit, bagFirst);
            world.Machines.Touch();
            return;
        }

        var previous = item.Mark;
        if (previous == StolenMark.None) item.Mark = mark;
        int units = item.Quantity;
        state.Done.RemoveAt(index);
        if (Placed(root, item, bagFirst) < units && item.Quantity > 0)
        {
            item.Mark = previous;
            state.Done.Insert(index, item);
        }
        world.Machines.Touch();
    }

    bool Unlocked(World world, CraftKind kind, string id, int faction) => ResearchFor(world, faction).UnlockedCrafts.Contains((kind, id));
    public bool CanCraft(World world, CraftBench bench, CraftOption option, int faction) => option.Level <= bench.TechLevel
        && (option.Kind == CraftKind.Weapon
            ? Researched(world, option.Item, faction) && (option.Model is null || Researched(world, option.Model, faction))
            : Unlocked(world, option.Kind, option.Item, faction));
    /// <summary>Where the camera looks (the last <see cref = "FocusCommand"/>; null: not told, as in headless runs): research costs are counted round it. Derived from the commands, not saved or hashed.</summary>
    readonly Dictionary<PlayerId, Vector3> _focuses = [];
    PlayerId _researchViewer = PlayerId.Local;
    /// <summary>
    /// Operating <see cref = "TaskRequest.Site"/> (rows 87, 97, 146, the jobs 152 and 234, the implicit sitting 275), a haul trip to the storage <see cref = "TaskRequest.Site"/> (124, the implicit
    /// ditching 242), or prospecting where the character stands (150).
    /// </summary>
    bool ITaskHandler.Runs(World world, int slot, RunningTask running) => running.Row == TaskType.FeedCorpseIntoMachine ? _errands.ContainsKey(world.Characters.IdOf(slot)) && (CharacterTask)world.Characters.Next[slot].Task is CharacterTask.Idle or CharacterTask.GoTo : running.Runs((CharacterTask)world.Characters.Next[slot].Task);
    bool ITaskHandler.Done(World world, int slot, CharacterTask task) => world.Characters.Cold(slot)!.Running is { Row: TaskType.FeedCorpseIntoMachine } ? !_errands.ContainsKey(world.Characters.IdOf(slot)) : world.Characters.Next[slot].Task != (byte)task;
    readonly Dictionary<int, int> _researchBenches = [];
    readonly Dictionary<int, int> _researchContributions = [];
    // ------------------------------------------------------------------ research
    ResearchState ResearchFor(World world, int faction) => faction < 0 ? world.Research : world.Factions.GetOrCreate(faction).Research;
    ResearchState ResearchFor(World world, Machine machine) => ResearchFor(world, Site(world, machine.Site)?.Owner ?? -1);
    int _publishedResearchFaction = int.MinValue;
    public bool Learn(World world, string id, int faction, PlayerId? recipient = null)
    {
        if (Research(id)is not { } data)
            return false;
        if (!Met(world, data, faction))
        {
            world.Post(recipient ?? PlayerId.Local, Loc.Tr("Failed to learn from blueprint: Technology requirements not met"));
            return false;
        }

        if (ResearchFor(world, faction).IsDone(id))
        {
            world.Post(recipient ?? PlayerId.Local, Loc.Tr("Research already known"));
            return false;
        }

        ResearchFor(world, faction).Complete(_db, id);
        _publishedResearch = null;
        world.Post(recipient ?? PlayerId.Local, Loc.Tr("Research complete: {1}", ShownText.Record(data.Id, data.Name)));
        return true;
    }

    public bool Learn(World world, ItemInstance blueprint, int faction, PlayerId? recipient = null) => _items.ResearchOf(blueprint)is { } research && Learn(world, research.StringId, faction, recipient);
    public bool Available(World world, ResearchData r, int faction) => !r.BlueprintOnly && !ResearchFor(world, faction).Exhausted(_db, r.Id) && !ResearchFor(world, faction).IsQueued(r.Id) && r.LevelAt(ResearchFor(world, faction).Times(r.Id)) <= ResearchFor(world, faction).TechLevel && Met(world, r.Requirements, faction, lenient: true) && !AwaitsBlueprint(world, r.Requirements, faction);

    bool AwaitsBlueprint(World world, IEnumerable<string> requirements, int faction)
    {
        var state = ResearchFor(world, faction);
        foreach (var req in requirements)
        {
            if (_db.Find(req) is not { } record) continue;
            bool met = record.Type == FcsRecordType.Research ? state.IsDone(record.StringId) : state.IsUnlocked(record.StringId);
            if (!met && record.GetBool("blueprint only")) return true;
        }
        return false;
    }
    bool Met(World world, ResearchData r, int faction) => Met(world, r.Requirements, faction, false);
    bool Met(World world, IEnumerable<string> requirements, int faction, bool lenient)
    {
        foreach (var req in requirements)
        {
            var record = _db.Find(req);
            if (record is null)
                continue;
            if (record.Type == FcsRecordType.Research ? ResearchFor(world, faction).IsDone(req) : ResearchFor(world, faction).IsUnlocked(req))
                continue;
            if (!lenient || !Met(world, record.GetReferences("requirements").Select(link => link.TargetStringId), faction, false))
                return false;
        }

        return true;
    }

    Meitou.Data.World.ZoneCoordinate? FocusZone(PlayerId viewer) => _focuses.TryGetValue(viewer, out var at) ? Meitou.Data.World.WorldLayout.ZoneOf(at.X, at.Z) : null;
    /// <summary>The items of the player's research benches (where costs are paid from; engine: every bench, the original takes the benches near the player).</summary>
    IEnumerable<(string Site, Inventory Storage)> Benches(World world, int faction, PlayerId? viewer = null)
    {
        var near = FocusZone(viewer ?? PlayerId.Local);
        foreach (var m in world.Machines.All)
        {
            if (!m.Data.IsResearch || m.Storage is not { } storage || Site(world, m.Site)is not { Complete: true } site || site.Owner != faction)
                continue;
            if (near is { } zone && Meitou.Data.World.WorldLayout.ZoneOf(m.Position.X, m.Position.Z)is var at && (Math.Abs(at.X - zone.X) > 1 || Math.Abs(at.Y - zone.Y) > 1))
                continue;
            yield return (m.Site, storage);
        }
    }

    int CountInBenches(World world, string item, int faction, PlayerId? viewer = null)
    {
        int n = 0;
        foreach (var (_, s) in Benches(world, faction, viewer))
            foreach (var i in s.Items)
                if (i.Record == item)
                    n += i.Quantity;
        return n;
    }

    bool Affordable(World world, ResearchData r, int faction, PlayerId? viewer = null)
    {
        if (ResearchFor(world, faction).Paid.Contains(r.Id, StringComparer.Ordinal))
            return true;
        foreach (var(item, count)in r.CostAt(ResearchFor(world, faction).Times(r.Id)))
            if (CountInBenches(world, item, faction, viewer) < count)
                return false;
        return true;
    }

    void Queue(World world, string id, int faction, PlayerId? recipient)
    {
        if (Research(id)is not { } r || !Available(world, r, faction))
            return;
        int level = r.LevelAt(ResearchFor(world, faction).Times(id));
        if (level > ResearchFor(world, faction).BenchLevel)
        {
            world.Post(recipient ?? PlayerId.Local, ResearchFor(world, faction).BenchLevel == 0 ? "Research needs a research bench." : $"{ShownText.Record(r.Id, r.Name)} needs a level {level} research bench.");
            return;
        }

        var state = ResearchFor(world, faction);
        int times = state.Times(id);
        if (!Affordable(world, r, faction, recipient))
        {
            world.Post(recipient ?? PlayerId.Local, $"Not enough materials in the research benches for {ShownResearchName(r, times)}.");
            return;
        }

        if (!MetForQueue(state, r))
        {
            world.Post(recipient ?? PlayerId.Local, Loc.Tr("Cannot research '{1}'. Requirements not met.", ShownResearchName(r, times)));
            return;
        }

        if (!state.Paid.Contains(id, StringComparer.Ordinal))
            foreach (var(item, count)in r.CostAt(ResearchFor(world, faction).Times(id)))
            {
                int left = count;
                foreach (var (site, s) in Benches(world, faction, recipient))
                    foreach (var i in s.Items.Where(i => i.Record == item).ToList())
                    {
                        int take = Math.Min(left, i.Quantity);
                        i.Quantity -= take;
                        if (i.Quantity == 0)
                            s.Items.Remove(i);
                        left -= take;
                        if (take > 0) ItemUseObservers.Report(world, ItemUseKind.Research, item, CharacterId.None, site, take, true);
                        if (left == 0)
                            break;
                    }
            }

        state.Enqueue(id);
        PruneUnmetQueue(state);
        world.Machines.Touch();
    }

    bool MetForQueue(ResearchState state, ResearchData r)
    {
        foreach (var req in r.Requirements)
        {
            var record = _db.Find(req);
            if (record is null) continue;
            if (RequirementMet(state, record)) continue;
            if (record.Type == FcsRecordType.Research && state.IsQueued(record.StringId)) continue;
            return false;
        }

        return true;
    }

    void CancelQueuedResearch(ResearchState state, string id)
    {
        if (!state.Dequeue(id)) return;
        PruneUnmetQueue(state);
    }

    void PruneUnmetQueue(ResearchState state)
    {
        bool removed;
        do
        {
            removed = false;
            for (int i = 0; i < state.Queue.Count; i++)
            {
                var queuedId = state.Queue[i].Id;
                if (Research(queuedId) is { } r && !MetForQueue(state, r))
                {
                    state.Dequeue(queuedId);
                    removed = true;
                    break;
                }
            }
        }
        while (removed);
    }

    /// <summary>Validates a faction research queue command without binding it to per-tick progress.</summary>
    static FactionState? CommandResearch(World world, ResearchQueueCommand command)
    {
        if (world.CommandFaction(command, FactionPermission.ManageAssets) is not { } faction) return null;
        return command.Issuer is null && command.QueueRevision == 0
            || command.QueueRevision != 0 && command.QueueRevision == faction.Research.QueueRevision ? faction : null;
    }

    public ResearchSnapshot ResearchView(World world, int faction) => ResearchView(world, faction, PlayerId.Local);
    public ResearchSnapshot ResearchView(World world, int faction, PlayerId viewer)
    {
        var zone = FocusZone(viewer);
        var state = ResearchFor(world, faction);
        bool currentScope = _publishedResearch is not null && _publishedResearchFaction == faction && _researchViewer == viewer
            && _publishedResearch.QueueRevision == state.QueueRevision && _shownRevision == ShownText.Revision;
        if (currentScope && _researchVersion == state.Version && _machinesVersion == (world.Machines.Version, world.Machines.Worked)
            && _researchZone == zone) return _publishedResearch!;
        var lists = (state.Completed.Count, state.Queue.Count, state.Paid.Count, state.BenchLevel, state.Reorders);
        if (currentScope && _researchLists == lists && (ulong)(world.Tick - _researchBuilt) is > 0 and < ResearchRefreshTicks)
            return _publishedResearch!;
        _researchLists = lists;
        _researchBuilt = world.Tick;
        _researchZone = zone;
        _researchViewer = viewer;
        _publishedResearchFaction = faction;
        _researchVersion = state.Version;
        _machinesVersion = (world.Machines.Version, world.Machines.Worked);
        _shownRevision = ShownText.Revision;
        _allResearch ??= ResearchData.LoadAll(_db);
        var queue = state.Queue.Select(q => QueueEntry(state, q.Id, q.Seconds)).ToArray();
        var available = _allResearch.Where(r => Available(world, r, faction)).Select(r => ResearchOptionOf(world, state, r, faction, viewer)).ToArray();
        return _publishedResearch = new ResearchSnapshot(state.TechLevel, state.BenchLevel, queue, state.Rate, available)
        {
            QueueRevision = state.QueueRevision,
            Finished = state.Completed.Count,
            Known = state.Completed.ToHashSet(StringComparer.Ordinal),
            RequirementsMet = _allResearch.Where(r => Met(world, r, faction)).Select(r => r.Id).ToHashSet(StringComparer.Ordinal),
        };
    }

    // ------------------------------------------------------------------ items in and out
    bool Near(World world, CharacterId who, BuildSite site, bool fromSite, out CharacterCold cold, PlayerId? actor = null)
    {
        cold = null!;
        var table = world.Characters;
        if (!table.TryResolveNext(who, out int slot) || table.Cold(slot) is not { IsPlayer: true } c || c.Inventory is null) return false;
        if (actor is not null && (c.Medical?.Incapacitated != false || c.IsImprisoned || !c.CarriedBy.IsNone)) return false;
        cold = c;
        var at = table.Next[slot].Position;
        float centre = Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(site.Position.X, site.Position.Z));
        bool flagged = site.Owner != c.Faction || c.InSomething == Locks.HeldState.Imprisoned
            || ItemMoveReach.Restricts(_towns, world, fromSite ? site.Position : at, c.Faction);
        bool near = flagged ? GapTo(site, at) <= Settings.TransferReach || centre <= ContainerAccess.TradingRange : centre <= ItemMoveReach.Range;
        if (near) return true;
        world.Post(actor ?? PlayerId.Local, "Out of trading range.");
        return false;
    }

    static bool PutAt(Inventory owner, ItemInstance item, int count, Inventory storage, int x, int y, string section = "main")
    {
        int n = count == 0 ? item.Quantity : Math.Min(count, item.Quantity);
        if (n <= 0 || item.Width <= 0 || item.Height <= 0 || x < 0 || y < 0 || x > storage.Width - item.Width || y > storage.Height - item.Height || n > storage.LimitOf(item) || !storage.IsFree(section, x, y, item.Width, item.Height) || !owner.Items.Contains(item) || n < item.Quantity && item.Contents is not null)
            return false;
        var unit = n == item.Quantity ? item : item.WithQuantity(n);
        if (ReferenceEquals(unit, item))
            owner.Items.Remove(item);
        else
        {
            item.Quantity -= n;
            if (unit.MaxCharges > 0)
                unit.Charges = unit.MaxCharges;
        }

        unit.Section = section;
        unit.X = x;
        unit.Y = y;
        unit.Death = false;
        storage.Items.Add(unit);
        return true;
    }

    static bool ContainerRevisionsMatch(World world, StorageTransferCommand command, CharacterCold actor, Locks.Fixture container) => world.InventoryMatches(command, actor.Inventory!) && (command.Issuer is null && command.StorageRevision == 0 || command.StorageRevision != 0 && world.InventoryRevision(container.Contents!) == command.StorageRevision);
    internal int StorageOwner(World world, string site) => world.Fixtures.Find(site)?.Owner ?? Site(world, site)?.Owner ?? Meitou.Simulation.Items.ContainerSources.Find(world, site)?.Owner ?? -1;
    internal BuildSite? SaveWorkSite(World world, string key) => Site(world, key);
    public ulong WorkSiteRevision(World world, string id) => Site(world, id)is { } site ? world.BuildingRevision(site) : 0;
    /// <summary>
    /// Town work does not confer ownership or machine configuration rights. Other players' assets keep their explicit grants.
    /// </summary>
    internal static bool PublicTownWork(World world, BuildSite site) => !world.IsPlayerFaction(site.Owner)
        && (site.LevelMachine || world.Fixtures.FindSeat(site.Id) is not null
            || world.Fixtures.Find(site.Id) is { Kind: Locks.FixtureKind.Training });

    /// <summary>
    /// A worker retains its valid character grant and can use its own assets or an ordinary NPC worksite.
    /// </summary>
    static bool MayWork(World world, CharacterCold worker, BuildSite site)
    {
        if (!world.Players.RequiresExplicitControl || !worker.IsPlayer) return true;
        if (!WorkSiteOpen(world, site)) return false;
        if ((worker.OperateSite == site.Id || worker.HaulTo == site.Id) && !worker.WorkAccess.Current(world, worker, site.Id)) return false;
        if (world.MayUseAssets(worker, site.Owner)) return true;
        if (PublicTownWork(world, site)) return world.MayUseAssets(worker, -1);
        return world.Parties.Assets.Allows(worker, site.Id, WorkRight(world, site));
    }

    /// <summary>
    /// A storage job delivers to it. A research bench contributes only to the owner's current research.
    /// </summary>
    static SiteRight WorkRight(World world, BuildSite site) => world.Machines.Find(site.Id)?.Data switch
    {
        { IsStorage: true } => SiteRight.Haul | SiteRight.Deposit,
        { IsResearch: true } => SiteRight.Research,
        _ => SiteRight.Operate
    };

    /// <summary>
    /// Only a role's own sources or explicitly shared sites participate in automatic searches.
    /// </summary>
    internal static bool MayHaul(World world, CharacterCold worker, BuildSite site, SiteRight direction)
    {
        if (world.Players.RequiresExplicitControl && !WorkSiteOpen(world, site)) return false;
        if (site.Owner == worker.Faction) return world.MayUseAssets(worker, site.Owner);
        return world.Parties.Assets.Allows(worker, site.Id, direction | SiteRight.Haul);
    }

    /// <summary>
    /// Check the specific grant captured when the worker left for this stop.
    /// </summary>
    static bool HaulLeg(World world, CharacterCold worker, BuildSite site, SiteRight direction) =>
        worker.HaulAccess.Current(world, worker, site.Id) && (MayHaul(world, worker, site, direction)
            || world.MayUseAssets(worker, site.Owner) && WorkSiteOpen(world, site));

    /// <summary>
    /// Closed, ruined, upgrading or locked machines cannot be used through an inventory or work order.
    /// </summary>
    internal static bool WorkSiteOpen(World world, BuildSite site) => !site.Destroyed && !site.Upgrading
        && world.Fixtures.CurrentTownMachine(site)
        && world.Fixtures.Find(site.Id)?.Lock is not { EffectivelyLocked: true }
        && world.Machines.Find(site.Id) is not { Closed: true };

    /// <summary>
    /// Validates the displayed work target independently of the permission to configure or dismantle its owner's assets.
    /// </summary>
    static bool MayStartWork(World world, SiteWorkCommand command, BuildSite site)
    {
        if (command.SiteRevision != 0 && world.BuildingRevision(site) != command.SiteRevision) return false;
        if (command.Issuer is not { } issuer) return true;
        if (command.SiteRevision == 0 || !WorkSiteOpen(world, site)) return false;
        if (command.AccessRevision != 0)
            return command is OperateOrder or AddJob && world.Parties.Assets.Allows(command, site.Id, WorkRight(world, site));
        return site.Owner < 0 || PublicTownWork(world, site)
            || command.FactionGrantRevision != 0 && world.Players.Find(issuer) is { } player
                && player.MembershipRevision(site.Owner) == command.FactionGrantRevision
                && player.HasPermission(site.Owner, FactionPermission.ManageAssets);
    }

    /// <summary>
    /// The current site's inventory access rule. NPC machine goods still pass the ordinary theft roll on removal.
    /// </summary>
    internal bool MayAccessMachine(World world, PlayerId player, string id) => Site(world, id) is { Complete: true } site
        && WorkSiteOpen(world, site) && (site.Owner < 0 || PublicTownWork(world, site)
            || world.Players.Find(player)?.HasPermission(site.Owner, FactionPermission.ManageAssets) == true);

    /// <summary>
    /// Reveals a non-owned machine's stock only to an authorized character close enough to perform the corresponding transaction.
    /// </summary>
    public bool CanInspectStock(World world, PlayerId player, string id) =>
        MayAccessMachine(world, player, id) && InStockRange(world, player, id, false)
        || world.Parties.Assets.Find(player, id) is { } grant && (grant.Rights & SiteRight.View) != 0 && InStockRange(world, player, id, true);

    /// <summary>
    /// Shared windows require a controlled, conscious character in the same accessible room.
    /// </summary>
    internal bool InStockRange(World world, PlayerId player, string id, bool shared)
    {
        if (Site(world, id) is not { Complete: true } site || !WorkSiteOpen(world, site)) return false;
        foreach (var grant in world.Players.KnownRoles(player))
            if (world.Players.Validate(grant) && world.Entities.TryResolve(grant.Entity, out var character)
                && world.Characters.Cold(character.Slot) is { Inventory: not null, Medical.Incapacitated: false } cold
                && !cold.IsImprisoned && cold.CarriedBy.IsNone && world.Characters.Current[character.Slot].Position is var at
                && GapTo(site, at) <= Settings.TransferReach && (!shared || SharedReach(world, site, at)))
                return true;
        return false;
    }

    /// <summary>
    /// Shared stock cannot cross floors, walls or a closed door.
    /// </summary>
    bool SharedReach(World world, BuildSite site, Vector3 at) =>
        MathF.Abs(at.Y - site.Position.Y) <= ContainerAccess.ContainerFloorSlack && GapTo(site, at) <= Settings.TransferReach
        && world.Sight.PlaceAt(at) == world.Sight.PlaceAt(site.Position)
        && world.SystemOf<Locks.LockSystem>()?.NotBlocked(world, at, site.Position) != false;

    /// <summary>
    /// Recheck the actual actor, separately from the window's nearest observer.
    /// </summary>
    internal bool SharedTransfer(World world, SimCommand command, BuildSite site, CharacterId actor, SiteRight right)
    {
        if (!world.Parties.Assets.Allows(command, site.Id, right)) return false;
        return SharedSourceValid(world, site.Id, actor);
    }

    /// <summary>
    /// A held stack remains in custody only while its actor can reach the original grid.
    /// </summary>
    internal bool SharedSourceValid(World world, string id, CharacterId actor)
    {
        if (Site(world, id) is not { Complete: true } site || !WorkSiteOpen(world, site)) return false;
        if (!world.Characters.TryResolveNext(actor, out int slot) || world.Characters.Cold(slot) is not
            { Medical.Incapacitated: false, IsImprisoned: false } cold || !cold.CarriedBy.IsNone) return false;
        return SharedReach(world, site, world.Characters.Next[slot].Position);
    }

    bool MayControlMachine(World world, MachineControlCommand command, string id)
    {
        if (Site(world, id)is not { Complete: true, Owner: >= 0 } site || world.Machines.Find(id)is not { } machine)
            return false;
        if (command.ControlRevision != 0 && world.MachineControlRevision(machine) != command.ControlRevision)
            return false;
        if (command.Issuer is not { } issuer) return true;
        if (command.ControlRevision == 0) return false;
        if (command.AccessRevision == 0) return command.FactionGrantRevision != 0 && world.Players.Find(issuer) is { } player
            && player.MembershipRevision(site.Owner) == command.FactionGrantRevision && player.HasPermission(site.Owner, FactionPermission.ManageAssets);

        var right = command switch
        {
            ArrangeMachine arrange when arrange.StorageRevision == world.MachineRevision(machine) => SiteRight.Arrange,
            SetStoragePriority _ => SiteRight.Settings,
            QueueCraft _ or CancelCraft _ or MoveCraft _ or RepeatCrafts => SiteRight.Queue | SiteRight.View,
            _ => SiteRight.None
        };
        return right != 0 && world.Parties.Assets.Allows(command, id, right) && InStockRange(world, issuer, id, true);
    }

    bool MayTransferMachine(World world, StorageTransferCommand command, BuildSite site)
    {
        if (command.Issuer is not { } issuer)
            return command.StorageRevision == 0 || world.Machines.Find(site.Id) is { } local && world.MachineRevision(local) == command.StorageRevision;
        if (world.Machines.Find(site.Id) is not { } machine
            || command.StorageRevision == 0 || world.MachineRevision(machine) != command.StorageRevision) return false;
        if (command.AccessRevision != 0) return command switch
        {
            PutInMachine put => SharedTransfer(world, put, site, put.Character, SiteRight.Deposit),
            TakeFromMachine take => SharedTransfer(world, take, site, take.Character, SiteRight.Withdraw | SiteRight.View),
            _ => false
        };
        if (!MayAccessMachine(world, issuer, site.Id)) return false;
        return site.Owner < 0 || PublicTownWork(world, site)
            || command.FactionGrantRevision != 0 && world.Players.Find(issuer)?.MembershipRevision(site.Owner) == command.FactionGrantRevision;
    }

    /// <summary>
    /// Arranges an owned machine's storage after validating its current control revision.
    /// </summary>
    void Arrange(World world, ArrangeMachine command)
    {
        if (command.ContainerSessionId != 0 || world.Machines.Find(command.Site) is null)
        {
            if (world.CommandPlayer(command) is not { } player || player.OpenContainer != command.Site
                || GroundBags.Find(world, command.Site) is not { Contents: not null } container) return;
            var storage = container.Contents!;
            if (command.Issuer is not null && (player.ContainerAccess is not { } access
                || access.Player != command.Issuer || access.Id != command.ContainerSessionId || access.Fixture != container
                || !access.Valid(world) || !access.InRange(world) || command.ControlRevision == 0)) return;
            if (command.ControlRevision != 0 && world.InventoryRevision(storage) != command.ControlRevision) return;
            string arrangedSection = GroundBags.IsKey(command.Site) ? "backpack_content" : "main";
            if (InventoryCommands.ArrangeSection(world, storage, arrangedSection, ItemOwner.AtSite(command.Site), InventoryArrangeReason.Button))
            {
                world.Fixtures.Touch(container);
                world.Machines.Touch();
            }
            return;
        }
        if (MayControlMachine(world, command, command.Site) && world.Machines.Find(command.Site) is { Storage: { } grid, Closed: false }
            && InventoryCommands.Arrange(world, grid, ItemOwner.AtSite(command.Site), InventoryArrangeReason.Button)) world.Machines.Touch();
    }

    void BindDisposal(World world, Errand errand, BuildSite site, Machine machine)
    {
        errand.Site = site.Id;
        errand.BoundSite = site;
        errand.BoundMachine = machine;
        errand.Owner = site.Owner;
        errand.SiteRevision = world.BuildingRevision(site);
        errand.MembershipRevision = errand.Control is { } grant ? world.Players.Find(grant.Player)?.MembershipRevision(site.Owner) ?? 0 : 0;
    }

    public void CloseCorpseErrands(World world, PlayerId player)
    {
        foreach (var(actor, errand)in _errands.ToArray())
        {
            if (errand.Control?.Player != player)
                continue;
            CancelErrand(world, actor, errand);
        }
    }

    void CancelErrand(World world, CharacterId actor, Errand errand)
    {
        var table = world.Characters;
        if (table.TryResolveNext(actor, out int slot))
        {
            var cold = table.Cold(slot)!;
            if (errand.Ordered && cold.Running is { Row: TaskType.FeedCorpseIntoMachine })
            {
                TaskStart.End(world, slot, TaskEnd.Stopped);
                return;
            }

            if (table.Next[slot].Task == (byte)CharacterTask.PickUp && cold.CarryTarget == errand.Body)
                Carry!.CancelInstruction(world, slot);
            else if (errand.Walking && table.Next[slot].Task == (byte)CharacterTask.GoTo)
                MovementSystem.Stop(table, slot);
        }

        _errands.Remove(actor);
    }

    void ValidateErrands(World world)
    {
        foreach (var(actor, errand)in _errands.ToArray())
        {
            var table = world.Characters;
            if (!table.TryResolveNext(actor, out int slot))
            {
                _errands.Remove(actor);
                continue;
            }

            var cold = table.Cold(slot)!;
            bool valid = errand.Order is { } order ? world.ValidOrder(slot, order)
                : !cold.IsPlayer || !world.Players.RequiresExplicitControl || errand.Control is { } grant && world.Players.Validate(grant);
            valid &= errand.Command is null || world.MayOrder(errand.Command, actor);
            if (valid && errand.BoundSite is { } site)
            {
                valid = ReferenceEquals(Site(world, site.Id), site) && ReferenceEquals(world.Machines.Find(site.Id), errand.BoundMachine) && site.Owner == errand.Owner && site.Complete && MayWork(world, cold, site) && world.BuildingRevision(site) == errand.SiteRevision;
                if (valid && errand.Control is { } control && site.Owner >= 0 && !PublicTownWork(world, site))
                    valid = world.Players.Find(control.Player)is { } player && player.HasPermission(site.Owner, FactionPermission.ManageAssets) && player.MembershipRevision(site.Owner) == errand.MembershipRevision;
            }

            if (valid && errand.Kind != ErrandKind.Corpse && !world.MayUseAssets(cold, cold.Faction))
                valid = false;
            if (valid && (!cold.Carrying.IsNone && cold.Carrying != errand.Body || cold.Medical is not { Incapacitated: false } || !cold.CarriedBy.IsNone))
                valid = false;
            if (valid)
                continue;
            // Losing authority cancels work; the existing carried entity and its items remain linked.
            CancelErrand(world, actor, errand);
        }
    }

    /// <summary>The player's town nearest to a point by centre, if its squared distance is within <paramref name = "reachSquared"/>.</summary>
    static PlayerTown? NearestPlayerTown(World world, Vector3 at, float reachSquared, int faction)
    {
        PlayerTown? best = null;
        float bestD = reachSquared;
        foreach (var town in world.Buildings.Towns)
        {
            float d = Vector3.DistanceSquared(town.Position, at);
            if (town.Owner == faction && d <= bestD)
                (best, bestD) = (town, d);
        }

        return best;
    }

    /// <summary>The player's town (of the player's faction) a point lies in: the nearest by centre within its radius, or null.</summary>
    static PlayerTown? PlayerTownAt(World world, Vector3 at, int faction)
    {
        PlayerTown? best = null;
        float bestD = float.MaxValue;
        foreach (var town in world.Buildings.Towns)
        {
            float d = Gap(town.Position, at);
            if (town.Owner == faction && d <= town.Radius && d < bestD)
                (best, bestD) = (town, d);
        }

        return best;
    }

    public bool InPlayerBuilding(World world, Vector3 at, int faction) => EnclosedAt(world, at, faction)is not null;
    /// <summary>The player's complete building with doors whose footprint holds a point (the nearest by origin), or null.</summary>
    BuildSite? EnclosedAt(World world, Vector3 at, int faction)
    {
        BuildSite? best = null;
        float bestGap = float.MaxValue;
        var sites = world.Buildings.All;
        for (int i = 0; i < sites.Count; i++) // indexed: asked per character in the publish, a boxed enumerator each time
        {
            var site = sites[i];
            float radius = Settings.Footprint?.Invoke(site.Record) ?? 0;
            if (!site.Complete || site.Owner != faction || radius <= 0)
                continue;
            float gap = Gap(site.Position, at);
            if (gap > radius || gap >= bestGap || !world.Fixtures.OfBuilding(site.Id).Any(f => f.Kind == FixtureKind.Door))
                continue;
            (best, bestGap) = (site, gap);
        }

        return best;
    }

    static bool MayEditJobs(World world, JobListCommand command, CharacterId character) => world.MayOrder(command, character) && (command.Issuer is null && command.JobsRevision == 0 || command.JobsRevision != 0 && world.JobsRevision(character) == command.JobsRevision);
    /// <summary>The player's complete building nearest <paramref name = "at"/> within <paramref name = "range"/> whose machine passes <paramref name = "ok"/> (ties: the lower site id).</summary>
    string? NearestSite(World world, Vector3 at, float range, Func<Machine, bool> kind, Func<BuildSite, Machine, bool> ok, int faction, CharacterCold? fetcher = null)
    {
        string? best = null;
        float bestGap = float.MaxValue;
        foreach (var m in world.Machines.Sources(at))
        {
            if (!kind(m) || Site(world, m.Site) is not { Complete: true } site) continue;
            if (fetcher is not null && !MayHaul(world, fetcher, site, SiteRight.Withdraw)) continue;
            if (fetcher is null && (site.Owner != faction || world.Players.RequiresExplicitControl && !WorkSiteOpen(world, site))) continue;
            float gap = Gap(site.Position, at);
            if (gap > range || gap > bestGap || (gap == bestGap && string.CompareOrdinal(m.Site, best) > 0) || !ok(site, m))
                continue;
            best = m.Site;
            bestGap = gap;
        }

        return best;
    }

    /// <summary>
    /// Saved faction claims awaiting a natural site's first resolution.
    /// </summary>
    readonly Dictionary<string, int> _naturalClaims = new(StringComparer.Ordinal);

    /// <summary>
    /// Every known rock owner, including saved machines whose foliage zone has not been placed yet.
    /// </summary>
    internal IEnumerable<(string Id, int Owner)> NaturalClaims => _naturalClaims
        .Concat(_restoredRocks.Where(pair => pair.Value.Owner >= 0).Select(pair => new KeyValuePair<string, int>(pair.Key, pair.Value.Owner)))
        .Concat(_naturalSites.Where(pair => pair.Value is { Owner: >= 0 }).Select(pair => new KeyValuePair<string, int>(pair.Key, pair.Value!.Owner)))
        .GroupBy(pair => pair.Key, StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => (group.Key, group.Last().Value));

    /// <summary>
    /// Restores the stable faction claim before any saved machine or queued order resolves the rock.
    /// </summary>
    internal void RestoreNaturalClaim(World world, string id, int owner)
    {
        if (owner >= 0 && IsNatural(id)) _naturalClaims.TryAdd(id, owner);
    }

    /// <summary>
    /// Applies the checkpoint's owner when the resource first becomes available.
    /// </summary>
    void ApplyNaturalClaim(World world, BuildSite site)
    {
        if (!_naturalClaims.TryGetValue(site.Id, out int owner) || !world.IsPlayerFaction(owner)) return;

        site.Owner = owner;
        _naturalClaims.Remove(site.Id);
    }

    /// <summary>
    /// The natural site after its rock source has placed the zone, retaining the saved owner, player town and work state.
    /// </summary>
    BuildSite? Natural(World world, string id)
    {
        if (!IsNatural(id)) return null;
        if (_naturalSites.TryGetValue(id, out var known))
        {
            if (known is null) return null;
            if (!NaturalSourceAvailable(world, known))
            {
                if (known.Complete)
                {
                    known.Complete = false;
                    world.BuildingRevision(known);
                }
                return null;
            }
            known.Complete = true;
            ApplyNaturalClaim(world, known);
            return known;
        }
        if (ParseNatural(id) is not { } site) return _naturalSites[id] = null;
        if (!NaturalSourceAvailable(world, site)) return null;

        if (_restoredRocks.Remove(id, out var restored)) site = restored;
        site.Complete = true;
        ApplyNaturalClaim(world, site);
        return _naturalSites[id] = site;
    }

    /// <summary>
    /// A live resource remains backed by the server's current nodes. Missing or unloaded data suspends work while retaining saved inventory.
    /// </summary>
    bool NaturalSourceAvailable(World world, BuildSite site)
    {
        if (_nodes is null) return !world.Players.RequiresExplicitControl;
        if (_nodes is FoliageResourceNodes foliage) return FoliageSourceAvailable(foliage, site);
        return GenericSourceAvailable(_nodes, site);
    }

    bool FoliageSourceAvailable(FoliageResourceNodes foliage, BuildSite site)
    {
        int revision = foliage.CurrentRevision();
        if (_naturalAvailability.TryGetValue(site.Id, out var cached) && cached.Revision == revision)
            return cached.Available;

        bool found = foliage.TryFind(site.Record, site.Position, out var rock, out revision);
        if (found) SetNaturalBounds(site.Id, in rock);
        _naturalAvailability[site.Id] = (revision, found);
        return found;
    }

    bool GenericSourceAvailable(IResourceNodes nodes, BuildSite site)
    {
        var near = nodes.Near(0, site.Position.X, site.Position.Z, 1);
        for (int i = 0; i < near.Count; i++)
        {
            var rock = near[i];
            if (rock.Record.Length == 0 || rock.Record != site.Record || rock.Position != site.Position) continue;
            SetNaturalBounds(site.Id, in rock);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Player grids remain faction-isolated; an NPC town supplies its visitors through one shared town grid.
    /// </summary>
    static (int Town, int Owner) GridKey(World world, int town, int owner) =>
        (town, world.Players.RequiresExplicitControl && town >= 0 ? owner : -1);

    /// <summary>
    /// The window's content for a finished prospecting (<b>Verified</b>/<b>Observed</b> per docs/game/ui-screens.md "Prospecting"), read from the ground at the prospector's feet; the wind is
    /// the spot's weather region's at this moment (<c>FUN_140785f50</c>, read once when the window fills).
    /// </summary>
    void PublishProspect(World world, PlayerState recipient, CharacterCold prospector, System.Numerics.Vector3 at)
    {
        float skill = prospector.Stats?[StatsEnumerated.Science] ?? 0;
        var environment = new List<ProspectLine>(3);
        var(green, arid, swamp) = _resources.Coverage(at.X, at.Z);
        if (green > 0)
            environment.Add(new("Green", green));
        if (arid > 0)
            environment.Add(new("Arid", arid));
        if (swamp > 0)
            environment.Add(new("Swamp", swamp));
        var found = new ProspectLine[ProspectResources.Length];
        for (int k = 0; k < found.Length; k++)
            found[k] = new(ProspectResources[k].Name, _resources.Yield(ProspectResources[k].Resource, at));
        recipient.Prospected = new ProspectReport(checked((recipient.Prospected?.Serial ?? 0) + 1), at,
            world.ShownName(prospector, ShownPlace.Window), (int)skill, _resources.ZoneName(at.X, at.Z) ?? "", (int)at.Y,
            (int)((skill * 0.01f * 6000 + 2000) * 0.2f), environment, found, SampleProspectMap(world, at, skill * 0.01f),
            world.Weather?.At(at.X, at.Z)?.WindSpeed ?? 0);
    }

    /// <summary>Lazily creates the machine of a registered town placement with its resolved owner.</summary>
    public Machine? TownWork(World world, TownBuilding building)
    {
        if (building.RuntimeKey is { } runtime) return world.Machines.Find(runtime);
        if (Data(building.BuildingId) is null) return null;
        var site = world.Buildings.Find(building.Key) ?? world.Fixtures.GetTownMachineSite(world, building);
        return site is { Complete: true, Destroyed: false } && site.Record == building.BuildingId ? Ensure(world, site) : null;
    }

    void PrepareTownWorkers(World world)
    {
        var table = world.Characters;
        for (int i = 0; i < table.HighWater; i++)
            if (table.Next[i].Alive && table.Cold(i)is { Ai: { Behaviour: Ai.AiBehaviour.Work } mind } cold && (mind.WorkOperate ?? mind.CollectFrom ?? mind.FillTo)is { } building && Able(cold) && Ai.AiSystem.Holds(table.Next[i], cold) && AtTownWork(table.Next[i], world.Buildings.Find(building.Key)?.Position ?? building.Position))
                TownWork(world, building);
    }

    bool AtTownWork(in CharacterHot n, Vector3 position)
    {
        float dx = n.Position.X - position.X, dz = n.Position.Z - position.Z;
        return dx * dx + dz * dz <= Ai.AiSystem.WorkReach * Ai.AiSystem.WorkReach * 1.5f * 1.5f && (CharacterTask)n.Task is CharacterTask.Idle or CharacterTask.Rest;
    }

    /// <summary>Room for one freshly produced unit in the character's main grid or worn backpack.</summary>
    internal static bool RoomForOutput(Inventory inventory, ItemInstance unit)
    {
        static bool Room(Inventory grid, ItemInstance item, string section)
        {
            int limit = grid.LimitOf(item);
            return limit > 1 && grid.Items.Any(other => other.Section is ("main" or "backpack_content") && other.Record == item.Record && other.Quality == item.Quality && other.StolenFrom == item.StolenFrom && other.Death == item.Death && other.Unique == item.Unique && other.Contents is null && other.Buyback is null && other.Quantity < limit) || grid.FindCell(section, item.Width, item.Height, out _, out _);
        }

        return Room(inventory, unit, "main") || inventory.Backpack?.Contents is { } bag && Room(bag, unit, "backpack_content");
    }
}
