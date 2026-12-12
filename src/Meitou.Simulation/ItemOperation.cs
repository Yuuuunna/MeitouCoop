using Meitou.Simulation.Items;

namespace Meitou.Simulation;

/// <summary>
/// A gameplay decision, distinct from successful command dispatch.
/// </summary>
public enum ItemOutcome { Moved, Full, Changed, Denied, Refused }

/// <summary>
/// Quantity actually committed. A refused operation transfers nothing.
/// </summary>
public sealed record ItemResult(ItemOutcome Outcome, int Units);

/// <summary>
/// One serial input. The authority keeps its outcome in the existing idempotent request ledger.
/// </summary>
internal sealed class ItemOperation
{
    /// <summary>
    /// Outcome set by the handler that owns the transfer.
    /// </summary>
    ItemResult? _result;

    /// <summary>
    /// Only the stack this command actually decremented can continue a burst of one-unit clicks.
    /// </summary>
    internal Action<int>? Committed { get; set; }

    /// <summary>
    /// Only commands with a gameplay result carry this extension.
    /// </summary>
    internal static bool Tracked(SimCommand command) =>
        command is Production.StorageTransferCommand or Carrying.LootTransferCommand or QuickMoveItem or HeldCommand
            or Trading.BuyItem or Trading.SellItem or ReadMapItem;

    /// <summary>
    /// Creates a private result slot for the new request, never reused across submissions.
    /// </summary>
    internal static ItemOperation? For(SimCommand command) => Tracked(command) ? new() : null;

    /// <summary>
    /// Called after the native operation has either committed or refused.
    /// </summary>
    internal void Report(ItemOutcome outcome, int units)
    {
        _result = new(outcome, units);
        if (outcome == ItemOutcome.Moved && units > 0) Committed?.Invoke(units);
        Committed = null;
    }

    /// <summary>
    /// A handler that did not accept an operation cannot imply success.
    /// </summary>
    internal ItemResult ResultFor(AuthorityStatus status) => status == AuthorityStatus.Evaluated
        ? _result ?? new(ItemOutcome.Refused, 0)
        : new(ItemOutcome.Denied, 0);
}
