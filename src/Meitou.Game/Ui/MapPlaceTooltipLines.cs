using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Simulation;

namespace Meitou.Game.Ui;

/// <summary>
/// A line an extension adds to a world map place's tooltip (<see cref="UiRegistration.AddMapPlaceTooltipLines"/>): <paramref name="Label"/> in the
/// tooltip's label column, <paramref name="Value"/> (null or blank: none) in its value column.
/// </summary>
public sealed record UiMapPlaceTooltipLine(string Label, string? Value = null);

/// <summary>
/// What an extension's world map place tooltip lines get: the place's control name (<c>map-town-&lt;n&gt;</c>, <c>map-camp-&lt;site&gt;</c>,
/// <c>map-outpost-&lt;n&gt;</c>), its town type, its shown name, its faction id (null: none), its world point (X, Z), whether it is explored, the
/// snapshot the map is drawn from and its zoom level (0, the whole map, to 2).
/// </summary>
public sealed class UiMapPlaceTooltipContext(string name, TownType type, string shownName, string? factionId, Vector2 at, bool explored,
    WorldSnapshot snapshot, int level)
{
    /// <summary>
    /// The place's map control name (<c>map-town-&lt;n&gt;</c>, <c>map-camp-&lt;site&gt;</c>, <c>map-outpost-&lt;n&gt;</c>).
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// The place's town type.
    /// </summary>
    public TownType Type { get; } = type;

    /// <summary>
    /// The name shown for the place on the map.
    /// </summary>
    public string ShownName { get; } = shownName;

    /// <summary>
    /// The place's faction record id, or null when unknown or unowned.
    /// </summary>
    public string? FactionId { get; } = factionId;

    /// <summary>
    /// The place's world point (X, Z).
    /// </summary>
    public Vector2 At { get; } = at;

    /// <summary>
    /// Whether the player has explored the place (unexplored places have no native tooltip unless an extension adds lines).
    /// </summary>
    public bool Explored { get; } = explored;

    /// <summary>
    /// The snapshot the map is drawn from (the one on screen).
    /// </summary>
    public WorldSnapshot Snapshot { get; } = snapshot;

    /// <summary>
    /// The map's zoom level: 0 shows the whole map, 2 is the closest.
    /// </summary>
    public int Level { get; } = level;

    /// <summary>
    /// The placed town's index in <see cref="WorldSnapshot.Towns"/>; -1 for camps and non-twin outposts.
    /// </summary>
    public int TownIndex { get; init; } = -1;

    /// <summary>
    /// The placed town's level instance id (or the camp's site id); empty for non-twin outposts.
    /// </summary>
    public string InstanceId { get; init; } = "";

    /// <summary>
    /// The place's TOWN record string id; empty when unavailable.
    /// </summary>
    public string Record { get; init; } = "";

    /// <summary>
    /// The player outpost number for an outpost or a placed town's twin; 0 otherwise.
    /// </summary>
    public int OutpostNumber { get; init; }
}

/// <summary>
/// The extensions' world map place tooltip line sources (docs/modding.md "Map place tooltip lines"), asked for each shown place while the map is
/// drawn.
/// </summary>
sealed class MapPlaceTooltipLines
{
    /// <summary>
    /// The most lines the extensions together add to one place's tooltip.
    /// </summary>
    public const int MaxLines = 8;

    /// <summary>
    /// The most characters a line's label or value keeps.
    /// </summary>
    public const int MaxText = 80;

    /// <summary>
    /// Diagnostic texts for map place tooltip lines.
    /// </summary>
    static readonly UiHookDiagnostic LinesDiagnostic = new("map place tooltip lines")
    {
        Invalid = static () => new InvalidOperationException("A map place tooltip line needs a label."),
        Cut = static () =>
            new InvalidOperationException($"A map place tooltip holds {MaxLines} lines of all extensions together; the rest are left out."),
    };

    /// <summary>
    /// The sources, with their owners, in registration order.
    /// </summary>
    readonly List<(string Owner, Func<UiMapPlaceTooltipContext, IEnumerable<UiMapPlaceTooltipLine>> Lines)> _sources = [];

    /// <summary>
    /// The extensions whose lines were left out past <see cref="MaxLines"/>, each reported once.
    /// </summary>
    readonly HashSet<(string Owner, string What)> _cut = [];

    /// <summary>
    /// Whether any extension adds lines.
    /// </summary>
    public bool Any => _sources.Count > 0;

    /// <summary>
    /// Adds <paramref name="owner"/>'s source.
    /// </summary>
    public void Add(string owner, Func<UiMapPlaceTooltipContext, IEnumerable<UiMapPlaceTooltipLine>> lines) => _sources.Add((owner, lines));

    /// <summary>
    /// Removes <paramref name="owner"/>'s sources.
    /// </summary>
    public void Remove(string owner) => _sources.RemoveAll(s => s.Owner == owner);

    /// <summary>
    /// The lines for <paramref name="place"/>, in registration order, at most <see cref="MaxLines"/> of all sources together (a copy of the sources is
    /// walked). Labels and values are put on one line without tabs and cut to <see cref="MaxText"/>; a blank value is none. A source that throws, or
    /// names a line without a label, is reported once through <paramref name="report"/> and dropped; one whose lines pass the limit keeps those that
    /// fit, the rest left out and reported once.
    /// </summary>
    public IReadOnlyList<UiMapPlaceTooltipLine> For(UiMapPlaceTooltipContext place, Action<UiDiagnostic>? report) =>
        UiHookSources.Collect(_sources, place, MaxLines, LinesDiagnostic,
            static l => l is not null && !string.IsNullOrWhiteSpace(l.Label),
            static (_, l) => Shown(l), _cut, report);

    /// <summary>
    /// A line as the tooltip shows it: label and value on one line without tabs and cut, a blank value none.
    /// </summary>
    static UiMapPlaceTooltipLine Shown(UiMapPlaceTooltipLine line) =>
        new(Text(line.Label), string.IsNullOrWhiteSpace(line.Value) ? null : Text(line.Value));

    /// <summary>
    /// <paramref name="text"/> cut to <see cref="MaxText"/> characters, put on one line and stripped of tabs.
    /// </summary>
    static string Text(string text)
    {
        string cut = text.Length > MaxText ? text[..MaxText] : text;
        return cut.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
    }
}
