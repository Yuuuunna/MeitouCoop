using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Player;
using Meitou.Simulation.Trading;

namespace Meitou.Simulation.Items;

/// <summary>
/// The frozen terms of a consensual exchange. Positive cats are paid by the player; negative cats are paid by the NPC.
/// </summary>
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
    /// A participant's live bag, trial bag and the native state from which payment is sourced.
    /// </summary>
    sealed record Side(CharacterCold Body, Inventory Live, Inventory Trial, PhysicalPayments.Purse Account, PhysicalPayments.Purse Purse);

    /// <summary>
    /// Plans both sides of the exchange on one serial world boundary, and optionally commits the result.
    /// </summary>
    internal static PhysicalExchangeResult Run(World world, ItemFactory? factory, PlayerId issuer, CharacterId player, CharacterCold actor,
        CharacterId npc, CharacterCold partner, PhysicalExchangeTerms terms, bool commit)
    {
        if (!DialogueSystem.Awake(world.Characters, player.Slot) || !DialogueSystem.Talkable(world.Characters, npc.Slot) ||
            !DialogueSystem.InTalkRange(world, player.Slot, npc.Slot) || actor.InCombat || partner.InCombat ||
            actor.Inventory is not { } a || partner.Inventory is not { } b || ReferenceEquals(a, b)) return new(PhysicalExchangeFailure.Unavailable);

        if (!world.Players.RequiresExplicitControl && actor.Faction != world.Player.Faction) return new(PhysicalExchangeFailure.Permission);
        if (world.Players.RequiresExplicitControl && (!world.Players.CanControl(issuer, player) || terms.Cats > 0 &&
            world.Players.Find(issuer)?.HasPermission(actor.Faction, FactionPermission.SpendFunds) != true))
            return new(PhysicalExchangeFailure.Permission);

        Action? recruit = null;
        if (terms.JoinSquad is { } squad)
        {
            recruit = world.SystemOf<DialogueSystem>()?.PrepareNegotiatedRecruit(world, issuer, npc, player, squad);
            if (recruit is null) return new(PhysicalExchangeFailure.Roster);
        }

        var first = PrepareSide(world, actor, a);
        var second = PrepareSide(world, partner, b);
        var originals = Track(first).Concat(Track(second)).ToDictionary(pair => pair.Trial, pair => pair.Live);
        var give = Withdraw(world, first, terms.Give, terms.PlayerRevision);
        var receive = Withdraw(world, second, terms.Receive, terms.NpcRevision);
        if (give is null || receive is null) return new(PhysicalExchangeFailure.StaleGoods);
        if (!Pay(factory, terms.Cats, first, second)) return new(PhysicalExchangeFailure.Payment);
        if (Place(first, receive) is { } yourItem) return new(PhysicalExchangeFailure.PlayerSpace, yourItem);
        if (Place(second, give) is { } theirItem) return new(PhysicalExchangeFailure.NpcSpace, theirItem);
        if (!commit) return default;

        Apply(first.Live, first.Trial, originals);
        Apply(second.Live, second.Trial, originals);
        if (first.Account.Account is { } account && first.Purse.Account is { } trial) account.Money = trial.Money;
        recruit?.Invoke();
        world.InventoryRevision(first.Live);
        world.InventoryRevision(second.Live);
        return default;
    }

    /// <summary>
    /// Copies one side's inventory and wallet without changing their live records.
    /// </summary>
    static Side PrepareSide(World world, CharacterCold body, Inventory grid)
    {
        var trial = grid.Copy();
        return new(body, grid, trial, PhysicalPayments.Purse.Of(world, body), PhysicalPayments.Purse.Of(world, body, trial, preview: true));
    }

    /// <summary>
    /// Resolves each copied stack to its original while the trial still has source order.
    /// </summary>
    static IEnumerable<(ItemInstance Live, ItemInstance Trial)> Track(Side side) => side.Live.All().Zip(side.Trial.All());

    /// <summary>
    /// Removes the outgoing stacks from the trial, preserving the order used by all submitted tokens.
    /// </summary>
    static ItemInstance[]? Withdraw(World world, Side side, IReadOnlyList<PlayerTradeItemOffer> terms, ulong revision)
    {
        if (terms.Count == 0) return [];
        if (terms.Count > 16 || revision == 0 || world.InventoryRevision(side.Live) != revision) return null;

        var live = side.Live.All().ToArray();
        var trial = side.Trial.All().ToArray();
        var seen = new HashSet<int>();
        var withdrawn = new ItemInstance[terms.Count];
        for (int index = 0; index < terms.Count; index++)
        {
            var row = terms[index];
            if (row.Item is not { Index: >= 0 } token || token.Index >= live.Length || !seen.Add(token.Index)) return null;
            var item = live[token.Index];
            if (!HeldItems.Matches(item, token) || !Movable(side.Live, item, row.Count)) return null;

            var copy = trial[token.Index];
            if (copy.Quantity == row.Count) side.Trial.Remove(copy);
            withdrawn[index] = HeldItems.Part(copy, row.Count);
            withdrawn[index].Buyback = null;
        }
        return withdrawn;
    }

    /// <summary>
    /// Permits only native loose inventory items, not worn or locked gear or pieces of a filled container.
    /// </summary>
    static bool Movable(Inventory grid, ItemInstance item, int count) => count > 0 && count <= item.Quantity && !item.Death &&
        item.Lock is null && item.Width > 0 && item.Height > 0 && (count == item.Quantity || item.Contents is null) &&
        (item.Section == "main" && grid.Items.Contains(item) || item.Section == "backpack_content" && grid.Backpack?.Contents?.Items.Contains(item) == true);

    /// <summary>
    /// Places the native money, including change, after outgoing goods have vacated their cells.
    /// </summary>
    static bool Pay(ItemFactory? factory, int cats, Side player, Side npc) => cats switch
    {
        0 => true,
        > 0 => PhysicalPayments.Transfer(factory, player.Purse, npc.Purse, cats),
        int.MinValue => false,
        _ => PhysicalPayments.Transfer(factory, npc.Purse, player.Purse, -cats)
    };

    /// <summary>
    /// Plans each incoming stack with native grid and stacking rules, reporting the first item that cannot fit.
    /// </summary>
    static string? Place(Side receiver, ItemInstance[] incoming) =>
        incoming.FirstOrDefault(item => !receiver.Trial.Add(item, InventoryCommands.MainClosed(receiver.Body)))?.Name;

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
