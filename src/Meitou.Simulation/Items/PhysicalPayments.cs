namespace Meitou.Simulation.Items;

/// <summary>
/// Native wallet transfers. Human and NPC faction treasuries settle via <see cref="World.FactionMoney"/>; individual NPCs pay and receive the
/// database's physical coin denominations.
/// </summary>
internal static class PhysicalPayments
{
    internal sealed class PreviewAccount(int faction, long money)
    {
        public int Faction { get; } = faction;
        public long Money { get; set; } = money;
    }

    internal readonly record struct Purse(World? OwnerWorld, int Faction, Inventory? Grid, bool MainClosed = false, PreviewAccount? Preview = null)
    {
        public Purse(World ownerWorld, int faction)
            : this(ownerWorld, faction, null, false, null)
        {
        }

        public bool HasAccount => Preview is not null || (OwnerWorld is not null && Faction >= 0);

        public int AccountIndex => Preview?.Faction ?? Faction;

        public long AccountMoney => Preview?.Money ?? (OwnerWorld is not null && Faction >= 0 ? OwnerWorld.FactionMoney(Faction) : 0);

        public bool TryAddAccountMoney(long delta)
        {
            if (Preview is not null)
            {
                long next = Preview.Money + delta;
                if (next < 0) return false;
                Preview.Money = next;
                return true;
            }
            return OwnerWorld is not null && Faction >= 0 && OwnerWorld.TryAddFactionMoney(Faction, delta);
        }

        internal static Purse Of(World world, CharacterCold owner, Inventory? grid = null, bool preview = false)
        {
            if (!owner.IsPlayer) return new(null, -1, grid ?? owner.Inventory, InventoryCommands.MainClosed(owner));
            return preview
                ? new(null, owner.Faction, null, false, new PreviewAccount(owner.Faction, world.FactionMoney(owner.Faction)))
                : new(world, owner.Faction);
        }
    }

    /// <summary>
    /// Counts the value of the inventory's spendable coins.
    /// </summary>
    internal static long Balance(ItemFactory? factory, Inventory? grid) =>
        factory is null || grid is null
            ? 0
            : grid.All().Sum(item => (long)CoinValue(factory, item) * item.Quantity);

    internal static bool Transfer(ItemFactory? factory, Purse from, Purse to, int amount)
    {
        if (amount <= 0 || (!from.HasAccount && from.Grid is null) || (!to.HasAccount && to.Grid is null))
            return false;
        if (from.HasAccount && (from.AccountMoney < amount || (to.HasAccount && from.AccountIndex == to.AccountIndex)))
            return false;
        if (to.HasAccount && (to.AccountMoney < 0 || to.AccountMoney > long.MaxValue - amount))
            return false;
        if ((from.Grid is not null || to.Grid is not null) && factory is null)
            return false;

        List<(ItemInstance Item, int Count)> tender = [];
        int change = 0;
        if (from.Grid is not null && !PrepareDebit(factory!, from, amount, tender, out change)) return false;
        if (to.Grid is not null && !Deposit(factory!, to.MainClosed, to.Grid.Copy(), amount)) return false;

        if (from.HasAccount)
        {
            if (!from.TryAddAccountMoney(-amount)) return false;
        }
        else
        {
            foreach (var (item, count) in tender) Withdraw(from.Grid!, item, count);
            Deposit(factory!, from.MainClosed, from.Grid!, change);
        }

        if (to.HasAccount)
        {
            to.TryAddAccountMoney(amount);
        }
        else
        {
            Deposit(factory!, to.MainClosed, to.Grid!, amount);
        }
        return true;
    }

    static bool PrepareDebit(ItemFactory factory, Purse payer, int amount, List<(ItemInstance Item, int Count)> tender, out int change)
    {
        change = 0;
        if (payer.Grid is not { } grid) return false;
        var trial = grid.Copy();
        var copies = trial.All().ToArray();
        long remaining = amount;
        var candidates = grid.All().Select((item, index) => (Item: item, Index: index, Value: CoinValue(factory, item)))
            .Where(c => c.Value > 0).OrderByDescending(c => c.Value).ThenBy(c => c.Index).ToArray();
        foreach (var (item, index, value) in candidates)
        {
            int count = (int)Math.Min(remaining / value, item.Quantity);
            if (count <= 0) continue;
            tender.Add((item, count));
            Withdraw(trial, copies[index], count);
            remaining -= (long)value * count;
            if (remaining == 0) return true;
        }
        foreach (var (item, index, value) in candidates.Reverse())
        {
            if (value <= remaining || !trial.All().Contains(copies[index])) continue;
            Withdraw(trial, copies[index], 1);
            tender.Add((item, 1));
            change = value - (int)remaining;
            return Deposit(factory, payer.MainClosed, trial, change);
        }
        return false;
    }

    static int CoinValue(ItemFactory factory, ItemInstance item) =>
        item.ItemFunction == Player.PlayerSystem.MoneyFunction &&
        item.ModTag.Length == 0 && !item.LockedOn && !item.Death && item.Contents is null
            ? Math.Max(0, factory.Db.Find(item.Record)?.GetInt("value") ?? 0)
            : 0;

    static void Withdraw(Inventory grid, ItemInstance item, int count)
    {
        if (item.Quantity == count) grid.Remove(item);
        else item.Quantity -= count;
    }

    static bool Deposit(ItemFactory factory, bool mainClosed, Inventory grid, int amount)
    {
        long placed = 0;
        foreach (var stack in factory.EnumerateMoney(amount))
        {
            placed += (long)CoinValue(factory, stack) * stack.Quantity;
            if (!grid.Add(stack, mainClosed)) return false;
        }
        return placed == amount;
    }
}
