using System.Runtime.CompilerServices;

namespace Meitou.Simulation.Construction;

/// <summary>
/// Revisions for the configurable controls of live towns.
/// </summary>
internal sealed class TownVersions
{
    /// <summary>
    /// Last observed fields of one town.
    /// </summary>
    sealed class Stamp
    {
        /// <summary>
        /// Name and public access at publication.
        /// </summary>
        public (string Name, bool Public) State;

        /// <summary>
        /// The issued town revision.
        /// </summary>
        public ulong Revision;
    }

    /// <summary>
    /// Town revisions by object identity.
    /// </summary>
    readonly ConditionalWeakTable<PlayerTown, Stamp> _stamps = new();

    /// <summary>
    /// Last issued town revision.
    /// </summary>
    ulong _revision;

    /// <summary>
    /// Reads the live town panel fields and updates the revision when one changes.
    /// </summary>
    public ulong Read(PlayerTown town)
    {
        var stamp = _stamps.GetOrCreateValue(town);
        var state = (town.Name, town.Public);
        if (stamp.Revision != 0 && stamp.State == state) return stamp.Revision;

        stamp.State = state;
        return stamp.Revision = _revision = checked(_revision + 1);
    }
}