namespace Meitou.Simulation.Player;

/// <summary>
/// A lifecycle transition of a queued order (<see cref="OrderEntry"/>) reported to <see cref="IOrderLifecycleObserver"/>.
/// </summary>
public enum OrderLifecycleKind : byte
{
    /// <summary>
    /// The order started running its task.
    /// </summary>
    Started,

    /// <summary>
    /// The order finished and left the queue.
    /// </summary>
    Completed,

    /// <summary>
    /// The order could not start, paused on an unmet condition or threat, or its walk failed.
    /// </summary>
    Blocked,

    /// <summary>
    /// The order's target, site, or character left the world or became invalid, so the order left the queue.
    /// </summary>
    Gone,

    /// <summary>
    /// The order was replaced by a new order or a task from another source.
    /// </summary>
    Replaced,

    /// <summary>
    /// The order was cancelled (stop, downed, carried, plan reset, authority revocation, or a dropped move chain).
    /// </summary>
    Cancelled,
}

/// <summary>
/// One lifecycle transition of an <see cref="OrderEntry"/> on <paramref name="Actor"/> (<see cref="IOrderLifecycleObserver"/>).
/// </summary>
public readonly record struct OrderLifecycleEvent(CharacterId Actor, OrderEntry Order, OrderLifecycleKind Kind, string? Reason = null);

/// <summary>
/// A system told whenever a character's queued order transitions (<see cref="OrderLifecycleEvent"/>). Called serially on the simulation thread:
/// transitions raised during parallel movement phases are buffered and flushed deterministically in slot order at commit. It may read the world
/// and update its own state, and must not mutate characters or order queues inside the callback. One that throws is disabled for that world, and
/// the fault enters the state hash.
/// </summary>
public interface IOrderLifecycleObserver : ITickSystem
{
    /// <summary>
    /// A character's queued order transitioned.
    /// </summary>
    void OrderLifecycle(World world, in OrderLifecycleEvent change);
}

/// <summary>
/// The world's systems observing queued order lifecycle transitions (<see cref="IOrderLifecycleObserver"/>). Zero cost when no observer is
/// registered; buffers transitions emitted in parallel phases and flushes them serially in deterministic slot order.
/// </summary>
sealed class OrderLifecycleObservers : IHookHolder
{
    readonly SerialHooks<IOrderLifecycleObserver> _hooks = new(0x4F52444C, "order lifecycle observer");
    readonly Lock _gate = new();
    readonly List<(int Slot, int Sequence, OrderLifecycleEvent Event)> _pending = [];
    Action<World, OrderLifecycleEvent>? _handlers;

    /// <summary>
    /// Whether any observer or direct event subscriber is currently enabled.
    /// </summary>
    internal bool Active => _hooks.Active || _handlers is not null;

    /// <summary>
    /// Adds a direct <see cref="World.OrderLifecycle"/> subscriber.
    /// </summary>
    internal void AddHandler(Action<World, OrderLifecycleEvent>? handler) => _handlers += handler;

    /// <summary>
    /// Removes a direct <see cref="World.OrderLifecycle"/> subscriber.
    /// </summary>
    internal void RemoveHandler(Action<World, OrderLifecycleEvent>? handler) => _handlers -= handler;

    /// <summary>
    /// Registers <paramref name="system"/> when it implements <see cref="IOrderLifecycleObserver"/>.
    /// </summary>
    public void Register(ITickSystem system, int systemIndex) => _hooks.Register(system, systemIndex);

    /// <summary>
    /// Adds disabled observers to the world's state hash; working observers add nothing.
    /// </summary>
    public void HashFaults(ref StateHasher hash) => _hooks.HashFaults(ref hash);

    /// <summary>
    /// Reports one transition for <paramref name="order"/> on the character in <paramref name="slot"/>. Delivers immediately in serial phases and
    /// buffers for deterministic slot-ordered flush during parallel phases.
    /// </summary>
    internal static void Report(World world, int slot, OrderEntry order, OrderLifecycleKind kind, string? reason = null)
    {
        var observers = world.OrderLifecycleObservers;
        if (!observers.Active) return;

        var actor = new CharacterId(slot, world.Characters.Next[slot].Generation);
        var change = new OrderLifecycleEvent(actor, order, kind, reason);
        if (world.Characters.Phase == TablePhase.Parallel)
        {
            lock (observers._gate)
                observers._pending.Add((slot, observers._pending.Count, change));
            return;
        }

        observers.Flush(world);
        observers.Deliver(world, change);
    }

    /// <summary>
    /// Clears <paramref name="queue"/> and reports every entry that was in it with <paramref name="kind"/> and <paramref name="reason"/>.
    /// </summary>
    internal static void ClearAndReport(World world, int slot, OrderQueue queue, OrderLifecycleKind kind, string? reason = null)
    {
        var observers = world.OrderLifecycleObservers;
        if (!observers.Active || queue.Count == 0)
        {
            queue.Clear();
            return;
        }

        var items = new OrderEntry[queue.Count];
        for (int i = 0; i < items.Length; i++) items[i] = queue[i];
        queue.Clear();
        for (int i = 0; i < items.Length; i++) Report(world, slot, items[i], kind, reason);
    }

    /// <summary>
    /// Clears <paramref name="queue"/> and reports the front entry with <paramref name="frontKind"/> and any trailing entries with
    /// <paramref name="tailKind"/>.
    /// </summary>
    internal static void ClearFrontAndTail(World world, int slot, OrderQueue queue, OrderLifecycleKind frontKind, string? frontReason,
        OrderLifecycleKind tailKind, string? tailReason)
    {
        var observers = world.OrderLifecycleObservers;
        if (!observers.Active || queue.Count == 0)
        {
            queue.Clear();
            return;
        }

        var items = new OrderEntry[queue.Count];
        for (int i = 0; i < items.Length; i++) items[i] = queue[i];
        queue.Clear();
        Report(world, slot, items[0], frontKind, frontReason);
        for (int i = 1; i < items.Length; i++) Report(world, slot, items[i], tailKind, tailReason);
    }

    /// <summary>
    /// Reports every entry currently in <paramref name="queue"/> without mutating it (for character removal).
    /// </summary>
    internal static void ReportRemaining(World world, int slot, OrderQueue queue, OrderLifecycleKind kind, string? reason = null)
    {
        var observers = world.OrderLifecycleObservers;
        if (!observers.Active || queue.Count == 0) return;

        for (int i = 0; i < queue.Count; i++) Report(world, slot, queue[i], kind, reason);
    }

    /// <summary>
    /// Flushes any parallel-phase transitions deterministically in slot order, preserving per-slot causal order. Serial phases only.
    /// </summary>
    internal void Flush(World world)
    {
        if (_pending.Count == 0) return;
        if (!Active)
        {
            _pending.Clear();
            return;
        }

        _pending.Sort(static (a, b) =>
        {
            int cmp = a.Slot.CompareTo(b.Slot);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });

        var batch = _pending.ToArray();
        _pending.Clear();
        for (int i = 0; i < batch.Length; i++) Deliver(world, batch[i].Event);
    }

    void Deliver(World world, in OrderLifecycleEvent change)
    {
        if (_hooks.Active) _hooks.Notify(world, change, static (hook, w, in value) => hook.OrderLifecycle(w, value));
        _handlers?.Invoke(world, change);
    }
}
