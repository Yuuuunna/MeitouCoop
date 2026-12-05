using System.Runtime.CompilerServices;

namespace Meitou.Simulation.Production;

/// <summary>
/// Revisions for permanent job lists, including direct replacement of a job by a code mod.
/// </summary>
internal sealed class JobVersions
{
    /// <summary>
    /// The last job identities observed for a character.
    /// </summary>
    sealed class Stamp
    {
        /// <summary>
        /// Jobs in their published order.
        /// </summary>
        public PermaJob[] Jobs = [];

        /// <summary>
        /// The revision issued for this list.
        /// </summary>
        public ulong Revision;
    }

    /// <summary>
    /// Revisions owned by live character instances.
    /// </summary>
    readonly ConditionalWeakTable<CharacterCold, Stamp> _stamps = new();

    /// <summary>
    /// Last issued job list revision.
    /// </summary>
    ulong _revision;

    /// <summary>
    /// Returns the current job list revision, allocating a copy only when the list changes.
    /// </summary>
    public ulong Read(CharacterCold character)
    {
        var stamp = _stamps.GetOrCreateValue(character);
        var jobs = character.Jobs;
        if (stamp.Revision != 0 && Matches(stamp.Jobs, jobs)) return stamp.Revision;

        if (stamp.Jobs.Length != jobs.Count) stamp.Jobs = new PermaJob[jobs.Count];
        jobs.CopyTo(stamp.Jobs);
        return stamp.Revision = _revision = checked(_revision + 1);
    }

    /// <summary>
    /// Compares the ordered job objects by identity.
    /// </summary>
    static bool Matches(PermaJob[] saved, List<PermaJob> jobs)
    {
        if (saved.Length != jobs.Count) return false;

        for (int i = 0; i < saved.Length; i++)
            if (!ReferenceEquals(saved[i], jobs[i])) return false;

        return true;
    }
}