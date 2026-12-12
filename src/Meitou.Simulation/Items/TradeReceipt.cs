namespace Meitou.Simulation.Items;

/// <summary>
/// Transient trade-window lifetime; closing it invalidates even receipts on moved items. Never saved.
/// </summary>
internal sealed class TradeSession
{
    /// <summary>
    /// Whether the trade window is still open (receipts of a closed one no longer count).
    /// </summary>
    public bool Active { get; set; } = true;
}

/// <summary>
/// Exact paid coins for the first <see cref="Units"/> units in a stack. Sell is the direction that undoes the trade.
/// </summary>
internal sealed record TradeReceipt(TradeSession Session, bool Sell, long[] Coins)
{
    /// <summary>
    /// The number of units covered by the receipt.
    /// </summary>
    public int Units => Coins.Length;

    /// <summary>
    /// The coins paid for the first <paramref name="units"/> units.
    /// </summary>
    public long Price(int units) => Coins.Take(units).Sum();
    /// <summary>
    /// The receipt of the first <paramref name="units"/> units (a split's).
    /// </summary>
    public TradeReceipt? Take(int units) => units <= 0 ? null : units >= Units ? this : this with { Coins = Coins[..units] };
    /// <summary>
    /// The receipt without the first <paramref name="units"/> units.
    /// </summary>
    public TradeReceipt? Skip(int units) => units <= 0 ? this : units >= Units ? null : this with { Coins = Coins[units..] };
    /// <summary>
    /// Whether the receipts can share a stack. Separate active windows keep their own receipts in shared stock.
    /// </summary>
    public static bool Compatible(TradeReceipt? kept, TradeReceipt? coming) => kept is null || coming is null
        || ReferenceEquals(kept.Session, coming.Session) && kept.Sell == coming.Sell;

    /// <summary>
    /// Combines compatible receipts with the kept stack's coins first.
    /// </summary>
    public static TradeReceipt? Join(TradeReceipt? kept, TradeReceipt? coming)
    {
        if (kept is null) return coming;
        if (coming is null) return kept;
        if (!Compatible(kept, coming)) throw new InvalidOperationException("Incompatible trade receipts.");

        return kept with { Coins = [.. kept.Coins, .. coming.Coins] };
    }
}
