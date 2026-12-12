namespace Meitou.Simulation.Items;

/// <summary>
/// Short history for the maximum unconfirmed client command window. Keys belong to a single live grid or machine.
/// </summary>
internal sealed class RecentRevisions<T>
{
    /// <summary>
    /// Values associated with revisions still eligible for item-level validation.
    /// </summary>
    readonly Dictionary<ulong, T> _values = [];

    /// <summary>
    /// Insertion order, independent of other inventories sharing the same revision counter.
    /// </summary>
    readonly Queue<ulong> _order = [];

    /// <summary>
    /// Record the previous version once as it is superseded.
    /// </summary>
    internal void Remember(ulong revision, T value)
    {
        if (_order.Count == 64) _values.Remove(_order.Dequeue());
        _values.Add(revision, value);
        _order.Enqueue(revision);
    }

    /// <summary>
    /// Whether this version came from this object, with the associated value still intact.
    /// </summary>
    internal bool TryGet(ulong revision, out T value) => _values.TryGetValue(revision, out value!);
}
