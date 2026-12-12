using System.Runtime.CompilerServices;
using Meitou.Simulation.Items;

namespace Meitou.Simulation.Production;

/// <summary>
/// World-session revisions for machine inventory and controls.
/// </summary>
internal sealed class MachineVersions
{
    /// <summary>
    /// Slot identity, bound item and available stock.
    /// </summary>
    readonly record struct InputState(InputSlot Slot, string Item, int Count, bool Idle, StrayState[] Strays)
    {
        /// <summary>
        /// Captures live section contents.
        /// </summary>
        public static InputState Of(InputSlot slot) => new(slot, slot.Item, slot.Count, slot.Idle, slot.Strays.Select(StrayState.Of).ToArray());

        /// <summary>
        /// Whether the input's type, capacity to accept items and displayed quantities are unchanged.
        /// </summary>
        public bool Matches(InputSlot slot)
        {
            if (Slot != slot || Item != slot.Item || Count != slot.Count || Idle != slot.Idle || Strays.Length != slot.Strays.Count) return false;

            for (int i = 0; i < Strays.Length; i++)
                if (Strays[i] != StrayState.Of(slot.Strays[i])) return false;

            return true;
        }
    }

    /// <summary>
    /// A leftover stack in an input slot and its available quantity.
    /// </summary>
    readonly record struct StrayState(StrayStack Stack, int Count)
    {
        /// <summary>
        /// Captures a live leftover's identity and count.
        /// </summary>
        public static StrayState Of(StrayStack stack) => new(stack, stack.Count);
    }

    /// <summary>
    /// Controls that invalidate a queued machine command when changed.
    /// </summary>
    readonly record struct Controls(bool Repeat, bool PowerOn, bool GetsBattery, bool Burning, StoragePriority Put, StoragePriority Take);

    /// <summary>
    /// Last observed state of one machine, with independent control and storage revisions.
    /// </summary>
    sealed class Stamp
    {
        /// <summary>
        /// Input sections in machine order.
        /// </summary>
        public InputState[] Inputs = [];

        /// <summary>
        /// The output section's remaining item count.
        /// </summary>
        public int OutputCount;

        /// <summary>
        /// Last storage revision, including finished crafts.
        /// </summary>
        public ulong Storage, Revision;

        /// <summary>
        /// A displayed machine revision maps to exactly one storage grid version, independent of its input and output counts.
        /// </summary>
        internal RecentRevisions<ulong>? Previous;

        /// <summary>
        /// Access to the machine's storage.
        /// </summary>
        public bool Closed;

        /// <summary>
        /// Finished crafts, captured directly from the craft list.
        /// </summary>
        public readonly InventoryVersions.Stamp Crafted = new();

        /// <summary>
        /// The queued craft identities and controls last issued to the client.
        /// </summary>
        public CraftJob[] Queue = [];

        /// <summary>
        /// Last observed machine controls.
        /// </summary>
        public Controls Control;

        /// <summary>
        /// Revision issued for the machine controls.
        /// </summary>
        public ulong ControlRevision;
    }

    /// <summary>
    /// Revisions owned by live machine instances.
    /// </summary>
    readonly ConditionalWeakTable<Machine, Stamp> _stamps = new();

    /// <summary>
    /// Last issued machine revision across both kinds of changes.
    /// </summary>
    ulong _revision;

    /// <summary>
    /// Reads controls and craft queue identities without copying an unchanged queue.
    /// </summary>
    public ulong ReadControl(Machine machine)
    {
        var stamp = _stamps.GetOrCreateValue(machine);
        var queue = machine.Craft?.Queue;
        var control = new Controls(machine.Craft?.Repeat ?? false, machine.PowerOn, machine.GetsBattery,
            machine.Burning, machine.PutPriority, machine.TakePriority);
        if (stamp.ControlRevision != 0 && stamp.Control == control && QueueMatches(stamp.Queue, queue)) return stamp.ControlRevision;

        int count = queue?.Count ?? 0;
        if (stamp.Queue.Length != count) stamp.Queue = new CraftJob[count];
        queue?.CopyTo(stamp.Queue);
        stamp.Control = control;
        return stamp.ControlRevision = _revision = checked(_revision + 1);
    }

    /// <summary>
    /// Compares the craft queue in the order presented to the player.
    /// </summary>
    static bool QueueMatches(CraftJob[] saved, List<CraftJob>? queue)
    {
        if (queue is null) return saved.Length == 0;
        if (saved.Length != queue.Count) return false;

        for (int i = 0; i < saved.Length; i++)
            if (!ReferenceEquals(saved[i], queue[i])) return false;

        return true;
    }

    /// <summary>
    /// Reads machine slots and live storage without copying unchanged contents.
    /// </summary>
    public ulong Read(InventoryVersions inventories, Machine machine)
    {
        var stamp = _stamps.GetOrCreateValue(machine);
        ulong storage = machine.Storage is { } grid ? inventories.Read(grid) : 0;
        ulong previousCrafted = stamp.Crafted.Revision;
        ulong crafted = inventories.Read(stamp.Crafted, machine.Craft?.Done);
        int output = machine.Output?.Count ?? 0;
        bool slotsMatch = stamp.OutputCount == output && InputsMatch(stamp.Inputs, machine.Inputs);
        bool inventoryMatches = stamp.Storage == storage && previousCrafted == crafted && stamp.Closed == machine.Closed;
        if (stamp.Revision != 0 && inventoryMatches && slotsMatch) return stamp.Revision;

        if (!slotsMatch) CaptureInputs(stamp, machine.Inputs, output);
        if (stamp.Closed || machine.Closed) stamp.Previous = null;
        else if (stamp.Revision != 0 && stamp.Storage != 0) (stamp.Previous ??= new()).Remember(stamp.Revision, stamp.Storage);
        stamp.Storage = storage;
        stamp.Closed = machine.Closed;
        return stamp.Revision = _revision = checked(_revision + 1);
    }

    /// <summary>
    /// Only a live machine and one of its own recently displayed revisions can resolve to a storage version.
    /// </summary>
    internal ulong StorageRevision(InventoryVersions inventories, Machine machine, ulong revision)
    {
        ulong current = Read(inventories, machine);
        var stamp = _stamps.GetOrCreateValue(machine);
        if (machine.Closed || revision == 0) return 0;
        if (revision == current) return stamp.Storage;
        return stamp.Previous?.TryGet(revision, out ulong storage) == true ? storage : 0;
    }

    /// <summary>
    /// Checks mutable input section fields against their last observed values.
    /// </summary>
    static bool InputsMatch(InputState[] saved, InputSlot[] inputs)
    {
        if (saved.Length != inputs.Length) return false;

        for (int i = 0; i < inputs.Length; i++)
            if (!saved[i].Matches(inputs[i])) return false;

        return true;
    }

    /// <summary>
    /// Updates the saved slot fields after a change, reusing the existing space.
    /// </summary>
    static void CaptureInputs(Stamp stamp, InputSlot[] inputs, int output)
    {
        if (stamp.Inputs.Length != inputs.Length) stamp.Inputs = new InputState[inputs.Length];

        for (int i = 0; i < inputs.Length; i++)
            stamp.Inputs[i] = InputState.Of(inputs[i]);

        stamp.OutputCount = output;
    }
}
