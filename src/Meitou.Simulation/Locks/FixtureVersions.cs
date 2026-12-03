using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Locks;

/// <summary>Client-observed fixture identity, independent of opening/lockpick progress.</summary>
public abstract record FixtureCommand : OrderCommand
{
    public ulong ExpectedFixtureRevision { get; init; }
}

public sealed partial class FixtureRegistry
{
    sealed class Version
    {
        /// <summary>
        /// The revision issued for these fixture fields.
        /// </summary>
        public ulong Revision;

        /// <summary>
        /// Ownership, record and position observed when the revision was issued.
        /// </summary>
        public (int Owner, string Record, Vector3 Position) State;
    }
    readonly ConditionalWeakTable<Fixture, Version> _fixtureVersions = new();
    ulong _fixtureRevision;

    /// <summary>
    /// Scratch group revisions compared against the immutable published map.
    /// </summary>
    readonly Dictionary<string, ulong> _nextDoorGroupRevisions = new(StringComparer.Ordinal);

    /// <summary>
    /// The last published group revisions, shared while the groups agree.
    /// </summary>
    IReadOnlyDictionary<string, ulong> _doorGroupRevisions = new Dictionary<string, ulong>(StringComparer.Ordinal);

    /// <summary>
    /// Reads a live fixture's identity revision, including mutable fixture fields.
    /// </summary>
    public ulong RevisionOf(Fixture fixture)
    {
        var version = _fixtureVersions.GetOrCreateValue(fixture);
        var state = (fixture.Owner, fixture.RecordId, fixture.Position);
        if (version.Revision != 0 && version.State == state) return version.Revision;
        if (_fixtureRevision == ulong.MaxValue) throw new InvalidOperationException("Fixture revisions exhausted.");

        version.State = state;
        return version.Revision = ++_fixtureRevision;
    }

    public bool Matches(FixtureCommand command, Fixture fixture) => command.Issuer is null && command.ExpectedFixtureRevision == 0
        || command.ExpectedFixtureRevision != 0 && command.ExpectedFixtureRevision == RevisionOf(fixture);

    /// <summary>Invalidates a queued panel toggle if any door identity/owner changes.</summary>
    public ulong DoorGroupRevision(string building)
    {
        ulong revision = 0;
        var fixtures = OfBuilding(building);
        for (int i = 0; i < fixtures.Count; i++)
        {
            var fixture = fixtures[i];
            if (fixture.Kind == FixtureKind.Door) revision = Rng.Mix(revision ^ RevisionOf(fixture));
        }

        return revision;
    }

    /// <summary>
    /// Builds one immutable map only when an individual door group's stamp changes.
    /// </summary>
    internal IReadOnlyDictionary<string, ulong> PublishedDoorGroupRevisions()
    {
        _nextDoorGroupRevisions.Clear();
        var picks = DoorPicks;
        bool changed = false;
        for (int i = 0; i < picks.Count; i++)
        {
            string building = picks[i].Building;
            if (_nextDoorGroupRevisions.ContainsKey(building)) continue;

            ulong revision = DoorGroupRevision(building);
            _nextDoorGroupRevisions.Add(building, revision);
            changed |= !_doorGroupRevisions.TryGetValue(building, out ulong previous) || previous != revision;
        }

        if (changed || _doorGroupRevisions.Count != _nextDoorGroupRevisions.Count)
            _doorGroupRevisions = new Dictionary<string, ulong>(_nextDoorGroupRevisions, StringComparer.Ordinal);

        return _doorGroupRevisions;
    }
}
