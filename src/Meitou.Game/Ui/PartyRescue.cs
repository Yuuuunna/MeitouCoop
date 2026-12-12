using System.Numerics;
using Meitou.Localisation;
using Meitou.Simulation;

namespace Meitou.Game.Ui;

/// <summary>
/// Rescue strip candidates derived once per replacement of the replicated marker list.
/// </summary>
sealed class PartyRescue
{
    /// <summary>
    /// Last indexed markers, in roster order.
    /// </summary>
    IReadOnlyList<PartyMemberMarker>? _source;

    /// <summary>
    /// The two priority buckets retain roster order without sorting the entire party.
    /// </summary>
    readonly List<PartyMemberMarker> _critical = [], _down = [];

    /// <summary>
    /// Selected report across both buckets.
    /// </summary>
    internal int Index { get; private set; }

    /// <summary>
    /// Number of reported casualties, not accounts.
    /// </summary>
    internal int Count => _critical.Count + _down.Count;

    /// <summary>
    /// Highest urgency for the toolbar, independent of the displayed report.
    /// </summary>
    internal PartyDistress Highest => _critical.Count > 0 ? PartyDistress.Critical : PartyDistress.Unconscious;

    /// <summary>
    /// Current casualty, with critical reports first.
    /// </summary>
    internal PartyMemberMarker Current => Index < _critical.Count ? _critical[Index] : _down[Index - _critical.Count];

    /// <summary>
    /// Cycles through available reports.
    /// </summary>
    internal void Step(int delta) => Index = (Index + delta + Count) % Count;

    /// <summary>
    /// Preserves an explicitly paged-to role across movement updates, not its old list position.
    /// </summary>
    internal void Refresh(IReadOnlyList<PartyMemberMarker> markers)
    {
        if (ReferenceEquals(_source, markers)) return;

        _source = markers;
        var keep = Index > 0 ? Current.Entity : default;
        _critical.Clear();
        _down.Clear();
        Index = 0;
        int down = -1;
        foreach (var marker in markers)
        {
            if (marker.Distress == PartyDistress.None) continue;
            var bucket = marker.Distress == PartyDistress.Critical ? _critical : _down;
            bucket.Add(marker);
            if (marker.Entity != keep) continue;
            if (marker.Distress == PartyDistress.Critical) Index = _critical.Count - 1;
            else down = _down.Count - 1;
        }
        if (down >= 0) Index = _critical.Count + down;
    }

    /// <summary>
    /// Localised status for a rescue report or map cluster.
    /// </summary>
    internal static string Caption(PartyDistress level) => level == PartyDistress.Critical ? Loc.Tr("Critical") : Loc.Tr("Unconscious");

    /// <summary>
    /// Shared urgency colours; the caption also conveys the status without colour.
    /// </summary>
    internal static Vector4 Colour(PartyDistress level) => level == PartyDistress.Critical ? new(1, .42f, .33f, 1) : new(1, .8f, .36f, 1);
}
