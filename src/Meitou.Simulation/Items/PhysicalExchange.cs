using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;
using Meitou.Simulation.Trading;

namespace Meitou.Simulation.Items;

/// <summary>
/// The frozen terms of a consensual exchange. Positive cats are paid by the player; negative cats are paid by the NPC.
/// </summary>
/// <summary>
/// One item stack offer in a <see cref="PhysicalExchangeTerms"/> trade proposal.
/// </summary>
/// <param name="Item">Token identifying the offered stack in the participant's inventory or stock.</param>
/// <param name="Count">Number of units offered from that stack.</param>
public sealed record PlayerTradeItemOffer(InventoryItemToken Item, int Count);

public sealed record PhysicalExchangeTerms(IReadOnlyList<PlayerTradeItemOffer> Give, IReadOnlyList<PlayerTradeItemOffer> Receive,
    ulong PlayerRevision, ulong NpcRevision, int Cats, int? JoinSquad = null);

/// <summary>
/// A gameplay refusal during exchange planning, before anything is moved.
/// </summary>
public enum PhysicalExchangeFailure : byte { None, Unavailable, Permission, StaleGoods, PlayerSpace, NpcSpace, Payment, Roster }

/// <summary>
/// The refusal and, for a merchandise placement failure, the name of the item that could not fit.
/// </summary>
public readonly record struct PhysicalExchangeResult(PhysicalExchangeFailure Failure, string? Item = null);

/// <summary>
/// Uses native placement and payment rules on private inventory copies, then applies the plan while retaining live stack identities.
/// </summary>
internal static class PhysicalExchange
{
    /// <summary>
    /// A source grid and its trial, with pairs in the original token order.
    /// </summary>
    sealed record Grid(Inventory Live, Inventory Trial, StockBox? Box = null)
    {
        /// <summary>
        /// Whether the grid is a participant's personal inventory.
        /// </summary>
        public bool IsPersonal => Box is null;

        /// <summary>
        /// Whether the trial moved any goods into or out of the grid.
        /// </summary>
        public bool Changed;

        /// <summary>
        /// Live items paired with their trial copies before any moves.
        /// </summary>
        public readonly (ItemInstance Live, ItemInstance Trial)[] Items = Live.All().Zip(Trial.All()).ToArray();

        /// <summary>
        /// Places as much of the stack as fits, keeping partial placements in the trial.
        /// </summary>
        public bool Place(ItemInstance item, bool mainClosed)
        {
            int count = item.Quantity;
            bool placed = IsPersonal ? Trial.Add(item, mainClosed) : Trial.AddTo("main", item);
            Changed |= placed || item.Quantity != count;
            return placed;
        }
    }

    /// <summary>
    /// Plans both sides of the exchange on one serial world boundary, and optionally commits the result.
    /// </summary>
    internal static PhysicalExchangeResult Run(World world, ItemFactory? factory, PlayerSeat? issuer, CharacterId player, CharacterCold actor,
        CharacterId npc, CharacterCold partner, PhysicalExchangeTerms terms, bool commit, Action refreshNpc)
    {
        if (actor.Inventory is not { } a || partner.Inventory is not { } b || ReferenceEquals(a, b))
            return new(PhysicalExchangeFailure.Unavailable);
        if (actor.InCombat || partner.InCombat) return new(PhysicalExchangeFailure.Unavailable);
        if (!DialogueSystem.Awake(world.Characters, player.Slot) || !DialogueSystem.Talkable(world.Characters, npc.Slot) ||
            !DialogueSystem.InTalkRange(world, player.Slot, npc.Slot)) return new(PhysicalExchangeFailure.Unavailable);
        if (!Permitted(world, issuer, player, actor.Faction, terms.Cats))
            return new(PhysicalExchangeFailure.Permission);

        Action? recruit = null;
        if (terms.JoinSquad is { } squad)
        {
            recruit = world.SystemOf<DialogueSystem>()?.PrepareNegotiatedRecruit(world, issuer, npc, player, squad);
            if (recruit is null) return new(PhysicalExchangeFailure.Roster);
        }

        var shop = TradeSystem.ShopOf(world, npc);
        var trade = world.SystemOf<TradeSystem>();
        Grid first = new(a, a.Copy()), second = new(b, b.Copy());
        var stock = StockGrids(world, trade, shop);
        var give = Withdraw(world, [first], terms.Give, terms.PlayerRevision, npc: false, out _);
        var receive = Withdraw(world, [second, .. stock], terms.Receive, terms.NpcRevision, npc: true, out bool npcWornChanged);
        if (give is null || receive is null) return new(PhysicalExchangeFailure.StaleGoods);

        long playerMoney = world.FactionMoney(actor.Faction);
        var npcSquad = world.Squads.Find(partner.SquadId);
        bool personalCash = npcSquad?.Shop is not null && shop is null;
        if (!personalCash && !CanPay(world, actor.Faction, playerMoney, npcSquad, terms.Cats)) return new(PhysicalExchangeFailure.Payment);
        if (personalCash && terms.Cats < 0 && !PayPersonal(factory, second, partner, actor.Faction, playerMoney, terms.Cats))
            return new(PhysicalExchangeFailure.Payment);
        if (Place(first, actor, receive, []) is { } yourItem) return new(PhysicalExchangeFailure.PlayerSpace, yourItem);
        if (Place(second, partner, give, stock) is { } theirItem) return new(PhysicalExchangeFailure.NpcSpace, theirItem);
        if (personalCash && terms.Cats > 0 && !PayPersonal(factory, second, partner, actor.Faction, playerMoney, terms.Cats))
            return new(PhysicalExchangeFailure.Payment);
        if (!commit) return default;

        CommitGrids(world, [first, second, .. stock]);
        if (terms.Cats != 0)
        {
            world.TryAddFactionMoney(actor.Faction, -terms.Cats);
            if (!personalCash) npcSquad!.Money += terms.Cats;
        }
        if (npcWornChanged) refreshNpc();
        if (shop is not null) trade?.SettleView(world, shop);
        recruit?.Invoke();
        return default;
    }

    /// <summary>
    /// Checks control of the player and permission to spend faction funds.
    /// </summary>
    static bool Permitted(World world, PlayerSeat? issuer, CharacterId player, int faction, int cats)
    {
        _ = cats;
        if (world.Players.Of(faction) is null) return false;
        return issuer is null || issuer.MayOrder(world.Characters, player);
    }

    /// <summary>
    /// Copies the squad stock or the loaded building stock grids in container order.
    /// </summary>
    static Grid[] StockGrids(World world, TradeSystem? trade, Shop? shop)
    {
        if (shop is null) return [];

        var boxes = trade?.BoxesOf(world, shop, out _) ?? (shop.Building is null
            ? [new StockBox(shop.Stock)]
            : [.. shop.Containers.Select(id => world.Fixtures.Find(id)?.Contents).OfType<Inventory>().Select(grid => new StockBox(grid))]);
        return [.. boxes.DistinctBy(box => box.Grid).Select(box => new Grid(box.Grid, box.Grid.Copy(), box))];
    }

    /// <summary>
    /// Removes the outgoing stacks from the trial, preserving the order used by all submitted tokens.
    /// </summary>
    static ItemInstance[]? Withdraw(World world, Grid[] pool, IReadOnlyList<PlayerTradeItemOffer> terms, ulong revision, bool npc, out bool worn)
    {
        worn = false;
        if (terms.Count == 0) return [];
        if (terms.Count > 16) return null;

        var seen = new HashSet<ItemInstance>();
        var withdrawn = new ItemInstance[terms.Count];
        for (int index = 0; index < terms.Count; index++)
        {
            var row = terms[index];
            if (row.Item is not { } token || Resolve(world, pool, token, revision, npc) is not { } slot || !seen.Add(slot.Live)) return null;
            var (grid, item, copy) = slot;
            if (!HeldItems.Matches(item, token) || !Movable(grid, item, row.Count, npc)) return null;

            if (copy.Quantity == row.Count) grid.Trial.Remove(copy);
            withdrawn[index] = HeldItems.Part(copy, row.Count);
            withdrawn[index].Buyback = null;
            grid.Changed = true;
            worn |= npc && grid.IsPersonal && InventoryCommands.IsEquipmentSection(item.Section);
        }
        return withdrawn;
    }

    /// <summary>
    /// Resolves an NPC reference across all grids, or uses the personal grid's indexed token and revision.
    /// </summary>
    static (Grid Grid, ItemInstance Live, ItemInstance Trial)? Resolve(World world, Grid[] pool, InventoryItemToken token, ulong revision, bool npc)
    {
        if (npc && token.ReferenceStamp != 0)
        {
            foreach (var slot in pool.SelectMany(grid => grid.Items, (grid, pair) => (grid, pair.Live, pair.Trial)))
                if (world.MatchesReference(slot.Live, token.ReferenceStamp)) return slot;
            return null;
        }

        var personal = pool[0];
        if (revision == 0 || (uint)token.Index >= (uint)personal.Items.Length || world.InventoryRevision(personal.Live) != revision) return null;

        var (live, trial) = personal.Items[token.Index];
        return (personal, live, trial);
    }

    /// <summary>
    /// Checks stack eligibility and the sections each side can offer.
    /// </summary>
    static bool Movable(Grid grid, ItemInstance item, int count, bool npc)
    {
        if (count <= 0 || count > item.Quantity || count != item.Quantity && item.Contents is not null) return false;
        if (item.Death || item.Lock is not null || item is not { Width: > 0, Height: > 0 }) return false;
        if (npc && item is { LockedOn: true } or { Contents.Items.Count: > 0 }) return false;
        if (item.Section == "main") return grid.Live.Items.Contains(item);
        if (!grid.IsPersonal) return false;
        if (item.Section == "backpack_content") return grid.Live.Backpack?.Contents?.Items.Contains(item) == true;

        return npc && !InventoryCommands.IsLimbSection(item.Section) && InventoryCommands.IsEquipmentSection(item.Section) &&
            grid.Live.Items.Contains(item);
    }

    /// <summary>
    /// Checks that the payer has sufficient funds and the recipient's balance can hold the transfer.
    /// </summary>
    static bool CanPay(World world, int playerFaction, long playerMoney, Squad? npc, int cats)
    {
        if (cats == 0) return true;
        if (world.Players.Of(playerFaction) is null || npc is null) return false;

        var (from, to, amount) = cats > 0 ? (playerMoney, npc.Money, (long)cats) : (npc.Money, playerMoney, -(long)cats);
        return from >= amount && to >= 0 && to <= long.MaxValue - amount;
    }

    /// <summary>
    /// Plans a coin payment against the NPC's trial inventory and a copy of the player account.
    /// </summary>
    static bool PayPersonal(ItemFactory? factory, Grid npc, CharacterCold partner, int playerFaction, long playerMoney, int cats)
    {
        if (playerFaction < 0 || cats == int.MinValue) return false;
        PhysicalPayments.Purse player = new(null, playerFaction, null, false, new PhysicalPayments.PreviewAccount(playerFaction, playerMoney));
        PhysicalPayments.Purse personal = new(null, -1, npc.Trial, InventoryCommands.MainClosed(partner));
        var (from, to) = cats > 0 ? (player, personal) : (personal, player);
        if (!PhysicalPayments.Transfer(factory, from, to, Math.Abs(cats))) return false;
        npc.Changed = true;
        return true;
    }

    /// <summary>
    /// Plans each incoming stack with native grid and stacking rules, reporting the first item that cannot fit.
    /// </summary>
    static string? Place(Grid personal, CharacterCold body, ItemInstance[] incoming, Grid[] stock)
    {
        bool mainClosed = InventoryCommands.MainClosed(body);
        foreach (var item in incoming)
        {
            var targets = stock.OrderBy(grid => grid.Box?.Data?.TakesByHand(item.Record, item.Type) == false).Append(personal);
            if (!targets.Any(grid => grid.Place(item, mainClosed))) return item.Name;
        }
        return null;
    }

    /// <summary>
    /// Restores the original identities in each changed grid and records its committed revision.
    /// </summary>
    static void CommitGrids(World world, Grid[] grids)
    {
        var originals = grids.SelectMany(grid => grid.Items).ToDictionary(pair => pair.Trial, pair => pair.Live);
        foreach (var grid in grids)
        {
            if (!grid.Changed) continue;
            Apply(grid.Live, grid.Trial, originals);
            world.InventoryRevision(grid.Live);
        }
    }

    /// <summary>
    /// Applies just the planned layout, quantities and charged stack state. Unchanged native item objects and bag objects retain identity.
    /// </summary>
    static void Apply(Inventory live, Inventory trial, Dictionary<ItemInstance, ItemInstance> originals)
    {
        live.Items.Clear();
        foreach (var plan in trial.Items)
        {
            var item = originals.GetValueOrDefault(plan, plan);
            if (!ReferenceEquals(item, plan)) CopyPlacement(item, plan, originals);
            live.Items.Add(item);
        }
    }

    /// <summary>
    /// Copies exactly the fields that native placement and stack merging can change.
    /// </summary>
    static void CopyPlacement(ItemInstance item, ItemInstance plan, Dictionary<ItemInstance, ItemInstance> originals)
    {
        item.Quantity = plan.Quantity;
        item.Charges = plan.Charges;
        item.Section = plan.Section;
        item.X = plan.X;
        item.Y = plan.Y;
        item.Buyback = plan.Buyback;
        if (item.Contents is { } bag && plan.Contents is { } planned) Apply(bag, planned, originals);
    }
}
