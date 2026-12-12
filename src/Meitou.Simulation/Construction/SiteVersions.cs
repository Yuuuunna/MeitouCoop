using System.Runtime.CompilerServices;

namespace Meitou.Simulation.Construction;

/// <summary>
/// Revisions for an instance's ownership and shape, independent of construction progress.
/// </summary>
internal sealed class SiteVersions
{
    /// <summary>
    /// Fields used to authorize an operation on a work site.
    /// </summary>
    readonly record struct State(int Owner, string Record, bool Complete, bool Destroyed, bool Upgrading, bool Paused, bool Public,
        string? Parent, string? WallParent, string? CustomName);

    /// <summary>
    /// Last observed state of a live site.
    /// </summary>
    sealed class Stamp
    {
        /// <summary>
        /// Fields of the site at publication.
        /// </summary>
        public State State;

        /// <summary>
        /// The issued work target revision.
        /// </summary>
        public ulong Revision;
    }

    /// <summary>
    /// Stamps by site identity so replacing a site never reuses its revision.
    /// </summary>
    readonly ConditionalWeakTable<BuildSite, Stamp> _stamps = new();

    /// <summary>
    /// Last issued work target revision.
    /// </summary>
    ulong _revision;

    /// <summary>
    /// The fields shared by serial stamping and parallel permission checks.
    /// </summary>
    static State Describe(BuildSite site) => new(site.Owner, site.Record, site.Complete, site.Destroyed, site.Upgrading, site.Paused, site.Public,
        site.Parent, site.WallParent, site.CustomName);

    /// <summary>
    /// Validates an existing site binding without allocating a new revision in a read-only query.
    /// </summary>
    internal bool Matches(BuildSite site, ulong revision) =>
        _stamps.TryGetValue(site, out var stamp) && stamp.Revision == revision && stamp.State == Describe(site);

    /// <summary>
    /// Reads live fields to detect direct writes as well as registry edits.
    /// </summary>
    public ulong Read(BuildSite site)
    {
        var stamp = _stamps.GetOrCreateValue(site);
        var state = Describe(site);
        if (stamp.Revision != 0 && stamp.State == state) return stamp.Revision;

        stamp.State = state;
        return stamp.Revision = _revision = checked(_revision + 1);
    }

    /// <summary>
    /// Advances the site's authoritative revision after an explicit relocation (<see cref="MoveBuilding"/>).
    /// </summary>
    public void Touch(BuildSite site)
    {
        var stamp = _stamps.GetOrCreateValue(site);
        stamp.State = new State(site.Owner, site.Record, site.Complete, site.Destroyed, site.Upgrading, site.Paused, site.Public,
            site.Parent, site.WallParent, site.CustomName);
        stamp.Revision = _revision = checked(_revision + 1);
    }
}