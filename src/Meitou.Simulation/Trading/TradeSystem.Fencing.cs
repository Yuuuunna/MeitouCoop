using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Trading;

/// <summary>Fencing (8.4, <c>FUN_140793490</c>): one rule for the trade window and for any other sale between two characters.</summary>
public sealed partial class TradeSystem
{
    /// <summary>The odds <c>FUN_140793490</c> answers for goods nobody looks for (<c>DAT_14169bb44</c>, <b>Verified</b>: 1.1).</summary>
    public const float NeverCaught = 1.1f;

    /// <summary>
    /// The chance a shop that is no fence lets a stolen item through: lerp(thievery / 100, 0.4, 1.25) of the seller, halved when the item was stolen from the
    /// shop's faction; 1 or more never gets caught. The roll is the seller's and the tick's.
    /// </summary>
    public static float FenceChance(float thievery, bool stolenFromShopFaction, bool stolenFromShopSquad = false)
    {
        float p = 0.4f + (1.25f - 0.4f) * (thievery / 100f);
        if (stolenFromShopFaction) p *= 0.5f;
        return stolenFromShopSquad ? p * 0.5f : p;
    }

    /// <summary>
    /// Pure static query for the pass odds of <paramref name="item"/> offered by <paramref name="seller"/> to <paramref name="trader"/>:
    /// null when it is not stolen for the seller; 1 or more is never caught. Works for any trader, with or without a squad/shop.
    /// </summary>
    public static float? FenceOdds(PopulationData data, World world, ItemInstance item, int seller, int trader)
    {
        var from = world.Characters.Cold(seller)!;
        if (!item.IsStolenFor(from.Faction, data)) return null;
        var (squad, faction, terms) = Counter(world, trader);
        return ComputeFenceOdds(data, world, from.Stats?[StatsEnumerated.Thieving] ?? 0, item, seller, trader, faction, squad?.Id ?? -1, terms);
    }

    /// <summary>
    /// The pass odds of <paramref name="item"/> offered by the character in <paramref name="seller"/> to the one in <paramref name="trader"/>: null when it is not
    /// stolen for the seller; 1 or more is never caught. A trader without a shop judges as a shop that buys no stolen goods.
    /// </summary>
    public float? FenceOdds(World world, ItemInstance item, int seller, int trader) =>
        FenceOdds(_data, world, item, seller, trader);

    /// <summary>
    /// Sells a stolen item past <paramref name="trader"/> outside the trade window: the same deterministic roll, thievery training, pending Fencing crime and
    /// booking as the window's sale. True when caught; an item that is not stolen for the seller always passes.
    /// </summary>
    public bool CaughtFencing(World world, ItemInstance item, int seller, int trader)
    {
        if (!item.IsStolenFor(world.Characters.Cold(seller)!.Faction, _data)) return false;
        var (squad, faction, terms) = Counter(world, trader);
        int squadId = squad?.Id ?? -1;
        if (!Fences(item, squadId, terms) || !Caught(world, seller, trader, item, faction, squadId, terms)) return false;
        var witness = world.Characters.IdOf(trader);
        if (Crimes is { } crimes && crimes.SetPending(world, seller, Crime.CrimeCode.Fencing, faction, witness, Crime.CrimeSystem.MinTimer, viaWrapper: true))
            crimes.Book(world, seller, faction, witness);
        return true;
    }

    static (Squad? Squad, int Faction, Trader Terms) Counter(World world, int trader)
    {
        var cold = world.Characters.Cold(trader)!;
        var squad = cold.SquadId >= 0 ? world.Squads.Find(cold.SquadId) : null;
        int faction = squad?.Faction ?? cold.Faction;
        return (squad, faction, ShopOf(world, trader)?.Terms ?? new Trader(-1, faction));
    }

    /// <summary>The faction the shop's squad sits in regards another as its own (the game's <c>FUN_1406b2630</c>: the same faction, or a relation of 50 or more).</summary>
    static bool Allied(PopulationData data, int a, int b) => a == b || data.Relations.Contains(a) && data.Relations.Contains(b) && data.Relations.IsAlly(a, b);

    static bool Fences(ItemInstance item, Squad shopSquad, Trader terms) => Fences(item, shopSquad.Id, terms);

    static bool Fences(ItemInstance item, int shopSquadId, Trader terms) =>
        !terms.BuysStolen || item.OwnerSquad >= 0 && item.OwnerSquad == shopSquadId;

    float FenceOdds(World world, float thievery, ItemInstance item, int seller, int trader, Squad shopSquad, Trader terms) =>
        ComputeFenceOdds(_data, world, thievery, item, seller, trader, shopSquad.Faction, shopSquad.Id, terms);

    /// <summary>
    /// The fencing probability (<b>Observed</b>): reads the current owner, its faction, squad and town. A missing owner or the seller's own squad is safe; a
    /// foreign owner is pursued by shops allied to it or in its town. Goods of the shop's own squad halve the chance again, including at a fence.
    /// </summary>
    static float ComputeFenceOdds(PopulationData data, World world, float thievery, ItemInstance item, int seller, int trader, int shopFaction, int shopSquadId, Trader terms)
    {
        if (shopFaction >= 0 && (world.IsPlayerFaction(shopFaction) || shopFaction == data.PlayerFaction)) return NeverCaught;
        var table = world.Characters;
        int from = item.StolenFrom;
        CampaignTown? home = null;
        if (item.Mark.KnowsOwner)
        {
            if (!table.TryResolveNext(item.Owner, out int o) || table.Cold(o) is not { } victim) return 1;
            if (item.OwnerSquad == table.Cold(seller)!.SquadId) return 1;
            from = victim.Faction;
            home = world.Squads.Find(victim.SquadId) is { Town: >= 0 } squad ? CampaignTown.OfSite(squad.Town) : CampaignTown.None;
        }
        if (from != shopFaction && from >= 0)
        {
            if (!Fences(item, shopSquadId, terms) || data.Relations.Factions[from].FundamentalType is FundamentalType.Bandit or FundamentalType.Adventurer)
                return 1;
            if (!Allied(data, shopFaction, from) && home != AiSystem.TownAt(data, world, table.Next[trader].Position))
                return NeverCaught;
        }
        return FenceChance(thievery, from == shopFaction, item.OwnerSquad >= 0 && item.OwnerSquad == shopSquadId);
    }

    bool Caught(World world, int seller, int trader, ItemInstance item, Squad shopSquad, Trader terms) =>
        Caught(world, seller, trader, item, shopSquad.Faction, shopSquad.Id, terms);

    bool Caught(World world, int seller, int trader, ItemInstance item, int shopFaction, int shopSquadId, Trader terms)
    {
        float p = ComputeFenceOdds(_data, world, world.Characters.Cold(seller)!.Stats?[StatsEnumerated.Thieving] ?? 0, item, seller, trader, shopFaction, shopSquadId, terms);
        ulong counter = Crimes?.DrawCounter(world) ?? (ulong)world.Tick;
        bool caught = p < 1 && Rng.Float(Rng.Hash(world.Seed, Rng.Key(world.Characters.IdOf(seller)), RngPurpose.Trade, counter)) >= p;
        // The seller trains thievery whenever the odds are below 0.98 (FUN_140793770): 5 x 2 for a fence that works, 20 x 2 for one that is caught.
        if (p < Crime.CrimeSystem.FenceXpBelow)
            Crimes?.TrainThievery(world, seller, caught ? Crime.CrimeSystem.FenceCaughtXp : Crime.CrimeSystem.FenceXp);
        return caught;
    }
}
