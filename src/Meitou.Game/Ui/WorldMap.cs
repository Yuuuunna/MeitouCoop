using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Ui;
using Meitou.Game.Host.Input;
using Meitou.Localisation;
using Meitou.Simulation;
using Meitou.Simulation.Carrying;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Trading;

namespace Meitou.Game.Ui;

/// <summary>
/// How a town's faction stands to the player, for its map colour.
/// </summary>
public enum MapStanding
{
    /// <summary>
    /// Neither ally nor enemy (also an unexplored town).
    /// </summary>
    Neutral,

    /// <summary>
    /// An ally of the player's faction.
    /// </summary>
    Ally,

    /// <summary>
    /// Relations below -30.
    /// </summary>
    Enemy,

    /// <summary>
    /// The player's own faction.
    /// </summary>
    Player,
}

/// <summary>
/// A town's faction as the map shows it: its name, the player's relation to it, the standing and whether it is <c>not real</c> (wildlife: a nest, not
/// a camp).
/// </summary>
public readonly record struct MapFaction(string Name, float Relation, MapStanding Standing, bool Wildlife);

/// <summary>
/// The world map (Overview's MAP tab), after the original's MapScreen (docs/game/ui-screens.md "Map").
/// </summary>
sealed class WorldMap(PlayerInterface player)
{
    #region View and input

    /// <summary>
    /// The map image's pan and zoom inside the viewport (fits the whole map at the least zoom).
    /// </summary>
    readonly UiMapView _mapView = new() { FitWhole = true };

    /// <summary>
    /// The MapImage slot's visible rectangle on screen, from the last layout; empty while the overview has no map.
    /// </summary>
    UiRect _mapViewport;

    /// <summary>
    /// Where the pointer was at the last pan step while a button drags the map; null when not panning.
    /// </summary>
    internal Vector2? MapDrag;

    /// <summary>
    /// <see cref="MapRightPressed"/>: the right button went down over the map (a move order on release). <see cref="MapShown"/>: the Map tab was
    /// open last frame.
    /// </summary>
    internal bool MapRightPressed, MapShown;

    /// <summary>
    /// The world point of the last move order given on the map, where the movement marker stands.
    /// </summary>
    Vector3 _movementMarker;

    /// <summary>
    /// The <see cref="Stopwatch"/> timestamp the movement marker shows until (0: hidden).
    /// </summary>
    long _movementMarkerUntil;

    /// <summary>
    /// Where the left button went down on the map, for <see cref="MapPickUp"/>'s click test; null when not pressed.
    /// </summary>
    Vector2? _mapPickFrom;

    /// <summary>
    /// How far (pixels at UI scale 1) the pointer may move between press and release for a map pick to count as a click.
    /// </summary>
    const float MapPickSlop = 4;

    /// <summary>
    /// <see cref="MapExtent"/>: half the world's width in units. <see cref="MapCanvas"/>: the map canvas's size in pixels.
    /// <see cref="MovementMarkerSeconds"/>: how long the movement marker shows. <see cref="NestShowRange"/>: how near a player character must be
    /// for a nest to show (units).
    /// </summary>
    const float MapExtent = 147456, MapCanvas = 4096, MovementMarkerSeconds = 3, NestShowRange = 3258;

    /// <summary>
    /// Debug (the F10 tool "Teleport on map"): while set, a left click on the map (a press and release within <see cref="MapPickSlop"/> pixels,
    /// scaled up with the UI, so panning still works) calls it with the world point (X, Z; Y 0). With <see cref="MapPickSticky"/> (the menu's toggle)
    /// it stays set, whether the map is open or not; otherwise the click clears it, and closing the Map tab does too.
    /// </summary>
    public Action<Vector3>? MapPick { get; private set; }

    /// <summary>
    /// Whether <see cref="MapPick"/> stays armed after a click and while the map is closed (set by <see cref="ArmMapPick"/>).
    /// </summary>
    public bool MapPickSticky { get; private set; }

    /// <summary>
    /// The map image spans the world's 294912 units with world (0, 0) at its centre, +X right and +Z down (Verified: GUI_Map.dds against the placed
    /// towns). A world position's point on the map, 0..1 each way.
    /// </summary>
    static Vector2 MapPoint(Vector3 world) => new((world.X + MapExtent) / (2 * MapExtent), (world.Z + MapExtent) / (2 * MapExtent));

    /// <summary>
    /// A map point (0..1 each way) as a world position on the ground plane (y 0).
    /// </summary>
    static Vector3 MapWorld(Vector2 normalized) => new(normalized.X * 2 * MapExtent - MapExtent, 0, normalized.Y * 2 * MapExtent - MapExtent);

    /// <summary>
    /// The UI scale (<see cref="PlayerInterface.UiScale"/>).
    /// </summary>
    float UiScale => player.UiScale;

    /// <summary>
    /// Whether the overview shows its Map tab now (the F10 map-teleport hint reads it).
    /// </summary>
    public bool MapTabShown => MapTabOpen;

    /// <summary>
    /// The overview is open on its Map tab (tab 0) and the interface shows.
    /// </summary>
    bool MapTabOpen => player.UiVisible && player.FaithfulScreens.IsOpen("overview") && player.FaithfulScreens.GetTab("overview", "TabsMain") == 0;

    /// <summary>
    /// Whether <paramref name="p"/> is over the map viewport of the open Map tab, with no modal window up.
    /// </summary>
    bool OverMap(Vector2 p) => MapTabOpen && _mapViewport.Contains(p.X, p.Y) && !player.FaithfulScreens.HasModal;

    /// <summary>
    /// The original's map scale: on-screen pixels per pixel of the 4096 canvas. The least fits the whole map, the most is 1.5 x the UI scale.
    /// </summary>
    float MapScale => _mapView.Size(_mapViewport) / MapCanvas;

    /// <summary>
    /// The map scale at which the whole map fits the viewport.
    /// </summary>
    float MapMinScale => Math.Min(_mapViewport.Width, _mapViewport.Height) / MapCanvas;

    /// <summary>
    /// 0 below 0.4 x the UI scale (no characters or labels, small towns), 1 to 0.75 x, else 2.
    /// </summary>
    int MapZoomLevel => MapScale < 0.4f * UiScale ? 0 : MapScale <= 0.75f * UiScale ? 1 : 2;

    /// <summary>
    /// The map as last drawn for the code mods (<see cref="UiWorldMapView"/>); null while it does not show.
    /// </summary>
    internal UiWorldMapView? ModView { get; private set; }

    /// <summary>
    /// Left or middle button (<paramref name="button"/>): pans; a press on a code mod's control over the map is left to its screen, and a code mod
    /// may take the press first (<see cref="ModMapPress"/>).
    /// </summary>
    internal bool MapPointerDown(Vector2 p, MouseButton button)
    {
        if (!OverMap(p) || OverModControl(p)) return false;
        if (ModMapPress(p, button)) return true;

        MapDrag = p;
        _mapPickFrom = p;
        return true;
    }

    /// <summary>
    /// Arms <see cref="MapPick"/> without opening the map, for every click until <see cref="DisarmMapPick"/> (the toggle "Teleport on map").
    /// </summary>
    public void ArmMapPick(Action<Vector3> pick)
    {
        MapPick = pick;
        MapPickSticky = true;
    }

    /// <summary>
    /// Disarms <see cref="MapPick"/>.
    /// </summary>
    public void DisarmMapPick()
    {
        MapPick = null;
        MapPickSticky = false;
    }

    /// <summary>
    /// The left button up: a click on the map (not a pan) hands its world point to <see cref="MapPick"/>.
    /// </summary>
    internal void MapPickUp(Vector2 p)
    {
        var from = _mapPickFrom;
        _mapPickFrom = null;
        if (MapPick is not { } pick || from is not { } start || Vector2.Distance(start, p) > MapPickSlop * MathF.Max(1, UiScale) || !OverMap(p))
            return;
        if (!MapPickSticky) MapPick = null;

        pick(MapWorld(Vector2.Clamp(_mapView.At(_mapViewport, p), Vector2.Zero, Vector2.One)));
    }

    /// <summary>
    /// A pointer move while the map is dragged: pans it; false when no drag is under way.
    /// </summary>
    internal bool MapPointerMove(Vector2 p)
    {
        if (MapDrag is not { } previous) return false;

        _mapView.Pan(_mapViewport, p - previous);
        MapDrag = p;
        return true;
    }

    /// <summary>
    /// The right button does nothing until it comes up (<see cref="MapRightUp"/>).
    /// </summary>
    internal bool MapRightDown(Vector2 p)
    {
        if (!OverMap(p) || OverModControl(p)) return false;
        if (ModMapPress(p, MouseButton.Right)) return true;

        MapRightPressed = true;
        return true;
    }

    /// <summary>
    /// Whether a code mod's control (screen controls, <see cref="ScreenControls.OwnerProperty"/>) is under <paramref name="p"/>.
    /// </summary>
    bool OverModControl(Vector2 p) =>
        player.FaithfulScreens.HitTest(p) is { } hit && hit.Control.Properties.ContainsKey(ScreenControls.OwnerProperty);

    /// <summary>
    /// A press over the map handed to the code mods (<see cref="UiRegistration.AddMapInput"/>): true when one took it.
    /// </summary>
    bool ModMapPress(Vector2 p, MouseButton button)
    {
        if (!player.HasModMapInput || ModView is not { } view) return false;

        return player.ModMapInput(new UiMapInput(UiMapInputKind.Press, view, player.Session.CurrentSnapshot, () => player.Session.CommandTick,
            player.Say)
        {
            Button = button, Point = p, Shift = player.SlowModifier, Ctrl = player.CtrlHeld, Alt = player.AltHeld,
            Typing = player.FaithfulScreens.HasKeyboardFocus,
        });
    }

    /// <summary>
    /// A key while the map shows, handed to the code mods: true when one took it.
    /// </summary>
    internal bool ModMapKey(Key key, bool ctrl, bool shift)
    {
        if (!player.HasModMapInput || !MapTabOpen || ModView is not { } view) return false;

        return player.ModMapInput(new UiMapInput(UiMapInputKind.Key, view, player.Session.CurrentSnapshot, () => player.Session.CommandTick, player.Say)
        {
            Key = key, Point = player.Mouse, Shift = shift, Ctrl = ctrl, Alt = player.AltHeld, Typing = player.FaithfulScreens.HasKeyboardFocus,
        });
    }

    /// <summary>
    /// The map stopped showing: the code mods hear it.
    /// </summary>
    void ModMapClosed()
    {
        ModView = null;
        if (!player.HasModMapInput) return;

        player.ModMapInput(new UiMapInput(UiMapInputKind.Closed, null, player.Session.CurrentSnapshot, () => player.Session.CommandTick, player.Say));
    }

    /// <summary>
    /// A move order for the selection to the world point under the cursor (clamped to the map), its height the ground's but at least 100. Shift does
    /// not queue, as in the original; the movement marker shows for 3 s.
    /// </summary>
    internal bool MapRightUp(Vector2 p)
    {
        if (!MapRightPressed) return false;

        MapRightPressed = false;
        if (!OverMap(p)) return true;

        SendSelected(MapWorld(Vector2.Clamp(_mapView.At(_mapViewport, p), Vector2.Zero, Vector2.One)));
        return true;
    }

    /// <summary>
    /// Orders a normal ground move from either the map or the party rescue strip.
    /// </summary>
    internal void SendSelected(Vector3 at)
    {
        if (player.Selected().Count == 0) return;

        at.Y = MathF.Max(player.Ground(at.X, at.Z), 100);
        player.Move(at, queued: false);
        _movementMarker = at;
        _movementMarkerUntil = Stopwatch.GetTimestamp() + (long)(MovementMarkerSeconds * Stopwatch.Frequency);
    }

    /// <summary>
    /// Centres the map on a distant report without moving the world camera or requesting new observation.
    /// </summary>
    internal void Locate(Vector3 at)
    {
        player.FaithfulScreens.Open("overview");
        player.FaithfulScreens.SetTab("overview", "TabsMain", 0);
        UpdateMap();
        _mapView.CentreOn(MapPoint(at));
    }

    /// <summary>
    /// The wheel adds 0.075 to the scale per notch, about the cursor.
    /// </summary>
    internal bool MapWheel(Vector2 p, float steps)
    {
        if (!OverMap(p)) return false;

        MapScaleAt(p, MapScale + 0.075f * steps);
        return true;
    }

    /// <summary>
    /// Zooms the map about <paramref name="p"/> to <paramref name="scale"/>, at least the whole-map scale.
    /// </summary>
    void MapScaleAt(Vector2 p, float scale)
    {
        if (MapScale <= 0) return;

        _mapView.ZoomAt(_mapViewport, p, Math.Max(scale, MapMinScale) / MapScale);
    }

    /// <summary>
    /// A Map tab button: centre on the camera's target, or zoom in or out by the whole-map scale about the viewport's middle.
    /// </summary>
    internal void MapAction(string widget)
    {
        if (widget == "MapCenterButton") _mapView.CentreOn(MapPoint(player.Session.Camera.Current.Target));
        else if (widget is "MapZoomInButton" or "MapZoomOutButton")
        {
            MapScaleAt(new(_mapViewport.X + _mapViewport.Width / 2, _mapViewport.Y + _mapViewport.Height / 2),
                MapScale + (widget == "MapZoomInButton" ? MapMinScale : -MapMinScale));
        }
    }

    /// <summary>
    /// Once a frame: opening the map centres it on the camera and hides the movement marker; closing the overview on it marks the new discoveries
    /// seen.
    /// </summary>
    internal void UpdateMap()
    {
        bool shown = MapTabOpen;

        if (shown && !MapShown)
        {
            _mapView.CentreOn(MapPoint(player.Session.Camera.Current.Target));
            _movementMarkerUntil = 0;
        }

        if (!shown && MapShown && !player.FaithfulScreens.IsOpen("overview"))
        {
            var snapshot = player.Session.CurrentSnapshot;
            if (snapshot.Towns.Any(t => (t & TownKnowledge.Recent) != 0) || snapshot.Camps.Any(c => (c.Known & TownKnowledge.Recent) != 0))
                player.Say(new SeenDiscoveriesCommand { Tick = player.Session.CommandTick });
        }

        if (!shown && MapShown) ModMapClosed();

        if (!shown)
        {
            MapDrag = null;
            MapRightPressed = false;
            if (!MapPickSticky) MapPick = null;

            _mapPickFrom = null;
        }

        MapShown = shown;
    }

    #endregion

    #region Drawing

    /// <summary>
    /// Marker group to its image size in Kenshi_MapMarkers (<see cref="GroupSize"/>'s cache).
    /// </summary>
    readonly Dictionary<string, Vector2> _markerSizes = new(StringComparer.Ordinal);

    /// <summary>
    /// Marker group to whether Kenshi_MapMarkers has its image (<see cref="KnownGroup"/>'s cache).
    /// </summary>
    readonly Dictionary<string, bool> _knownGroups = new(StringComparer.Ordinal);

    /// <summary>
    /// The code mods' marker image files: their checks and texture lifetime (made on the first frame with code mod markers).
    /// </summary>
    ModMarkerImages? _modImages;

    /// <summary>
    /// Mod to how many of its map markers this frame has named so far (<see cref="AddModMarkers"/>).
    /// </summary>
    readonly Dictionary<string, int> _modMarkerCounts = new(StringComparer.Ordinal);

    /// <summary>
    /// The placed towns (the population's sites, in the order of <see cref="WorldSnapshot.Towns"/>); the host sets it.
    /// </summary>
    public Func<IReadOnlyList<TownSite>>? MapTowns { get; set; }

    /// <summary>
    /// A faction (by string id) as the map shows it, null when unknown; the host sets it.
    /// </summary>
    public Func<string?, MapFaction?>? MapFactionOf { get; set; }

    /// <summary>
    /// A faction's string id by its index (an outpost's owner), null when unknown; the host sets it.
    /// </summary>
    public Func<int, string?>? MapFactionId { get; set; }


    /// <summary>
    /// MarkerAlly, MarkerNeutral, MarkerEnemy, MarkerPlayer and MarkerMovement of data/gui/colours/kenshi_colours.xml; PlayerSelected is the game's
    /// built-in one (not in the file).
    /// </summary>
    static readonly Vector4 AllyColour = Rgb(0x5cb473), NeutralColour = Rgb(0xdfdfdf), EnemyColour = Rgb(0xe65139), PlayerColour = Rgb(0x8dcdff),
        MovementColour = Rgb(0x79b44b), SelectedColour = new(0.652f, 0.903f, 1, 1);

    /// <summary>
    /// Stable screen anchor, teammate count and the highest rescue priority inside the cluster.
    /// </summary>
    readonly record struct PartyCluster(PartyMemberMarker Marker, Vector2 At, int Count, PartyDistress Distress);

    /// <summary>
    /// Screen-space cell index to the single cluster representative inside each cell.
    /// </summary>
    readonly Dictionary<(PlayerId Owner, int X, int Y), int> _partyCells = [];

    /// <summary>
    /// Clustered teammate markers built for the current map frame.
    /// </summary>
    readonly List<PartyCluster> _partyClusters = [];

    /// <summary>
    /// Interpolated character snapshots reused across teammate map marker placement.
    /// </summary>
    readonly Dictionary<CharacterId, CharacterSnapshot> _partyCharacters = [];

    /// <summary>
    /// A <c>0xrrggbb</c> colour as an opaque RGBA vector.
    /// </summary>
    static Vector4 Rgb(int rgb) => new(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1);

    /// <summary>
    /// One frame's map drawing: the control list, the index of the last control inserted after the map image, the image's bounds, the UI scale,
    /// the zoom level and the player's characters.
    /// </summary>
    ref struct MapFrame
    {
        /// <summary>
        /// The overview's controls the markers are inserted into.
        /// </summary>
        public List<UiControl> Controls;

        /// <summary>
        /// The index of the control last inserted (the map image at first); each marker and label goes right after it.
        /// </summary>
        public int At;

        /// <summary>
        /// The map image's bounds on screen.
        /// </summary>
        public UiRect Bounds;

        /// <summary>
        /// The UI scale (<see cref="UiScale"/>).
        /// </summary>
        public float Ui;

        /// <summary>
        /// The zoom level (<see cref="MapZoomLevel"/>).
        /// </summary>
        public int Level;

        /// <summary>
        /// The player's characters.
        /// </summary>
        public List<CharacterSnapshot> Players;
    }

    /// <summary>
    /// Fits the map image into the overview's MapImage slot and adds the places, the player's characters, the movement marker and the camera over it.
    /// </summary>
    internal void AddMapContent(string id, List<UiControl> controls)
    {
        if (id != "overview") return;

        int imageIndex = controls.FindIndex(c => c.Name == "MapImage");

        ModView = null;
        if (imageIndex < 0)
        {
            _mapViewport = default;
            return;
        }

        var image = controls[imageIndex];
        _mapViewport = image.Bounds.Intersect(image.Clip ?? image.Bounds);
        if (_mapViewport.Width <= 0 || _mapViewport.Height <= 0) return;

        float ui = UiScale;
        _mapView.MaxZoom = 1.5f * ui / MapMinScale;
        var bounds = _mapView.ImageBounds(_mapViewport);
        controls[imageIndex] = image with { Bounds = bounds, Clip = _mapViewport, Pickable = true };
        int level = MapZoomLevel;
        if (MapTabOpen) ModView = new(bounds, _mapViewport, level, ui);

        // Towns, camps and nests: discovered ones only; which zoom levels show each kind, its size, label and tooltip (docs/game/ui-screens.md
        // "Map").
        var snapshot = player.Session.CurrentSnapshot;
        var players = snapshot.Characters.Where(c => c.IsPlayer).ToList();
        var frame = new MapFrame { Controls = controls, At = imageIndex, Bounds = bounds, Ui = ui, Level = level, Players = players };
        AddPlaces(ref frame, snapshot);
        AddModMarkers(ref frame, snapshot);

        // The tracked squads and, over them, the player's characters; all hidden at the least zoom level.
        if (level > 0)
        {
            AddSquadMarkers(ref frame, snapshot.MapSquads);
            AddCharacterMarkers(ref frame);
        }
        AddTeammateMarkers(ref frame, snapshot);

        // The movement marker stands on the ordered point (its bottom centre) for 3 s.
        if (Stopwatch.GetTimestamp() < _movementMarkerUntil)
        {
            var size = GroupSize("Movement") * ui;
            var at = MapScreen(ref frame, _movementMarker);
            AddMarker(ref frame, "map-movement", "Movement", new(at.X - size.X / 2, at.Y - size.Y, size.X, size.Y), MovementColour);
        }

        AddCameraMarker(ref frame);
    }

    /// <summary>
    /// Draws teammate roles at any zoom, grouping nearby roles owned by the same player.
    /// </summary>
    void AddTeammateMarkers(ref MapFrame frame, WorldSnapshot snapshot)
    {
        if (snapshot.Party is not { Markers.Count: > 0 } party) return;

        _partyCells.Clear();
        _partyClusters.Clear();
        _partyCharacters.Clear();
        foreach (var c in snapshot.Characters) _partyCharacters[c.Id] = c;

        var size = GroupSize("Character") * frame.Ui * (frame.Level == 0 ? .85f : 1);
        float range = 28 * frame.Ui;
        foreach (var marker in party.Markers)
        {
            var worldAt = _partyCharacters.TryGetValue(marker.Character, out var c)
                ? player.Where(c) : new Vector3(marker.Position.X, 0, marker.Position.Y);
            var at = MapScreen(ref frame, worldAt);
            if (_mapViewport.Contains(at.X, at.Y)) PlacePartyMarker(marker, at, range);
        }

        foreach (var (marker, at, count, distress) in _partyClusters)
        {
            string owner = player.StealthView.OwnerName(marker.Owner);
            string label = count > 1 ? Loc.Tr("{1} ({2,num})", owner, count) : Loc.Tr("{1} · {2}", owner, marker.Name);
            string name = $"map-party-{marker.Entity.Value}";
            var box = new UiRect(at.X - size.X / 2, at.Y - size.Y / 2, size.X, size.Y);
            var colour = AllyColour;
            if (distress != PartyDistress.None)
            {
                label = Loc.Tr("{1} · {2}", label, PartyRescue.Caption(distress));
                colour = PartyRescue.Colour(distress);
            }
            AddMarker(ref frame, name, "Character", box, colour, tooltip: label);
            AddLabel(ref frame, name + "-label", label, new(at.X, box.Y + box.Height + 3.2f * frame.Ui), colour);
        }
    }

    /// <summary>
    /// Assigns a teammate map marker to a nearby same-owner cluster or starts a new cluster.
    /// </summary>
    void PlacePartyMarker(PartyMemberMarker marker, Vector2 at, float range)
    {
        float cell = range * .7f;
        int cx = (int)MathF.Floor(at.X / cell), cy = (int)MathF.Floor(at.Y / cell);
        if (FindPartyCluster(marker.Owner, cx, cy, at, range * range) is { } hit)
        {
            var existing = _partyClusters[hit];
            _partyClusters[hit] = existing with
            {
                Count = existing.Count + 1,
                Distress = marker.Distress > existing.Distress ? marker.Distress : existing.Distress
            };
            return;
        }

        _partyCells[(marker.Owner, cx, cy)] = _partyClusters.Count;
        _partyClusters.Add(new(marker, at, 1, marker.Distress));
    }

    /// <summary>
    /// Finds an existing same-owner cluster within clustering distance in neighboring screen cells.
    /// </summary>
    int? FindPartyCluster(PlayerId owner, int cx, int cy, Vector2 at, float rangeSquared)
    {
        for (int n = 0; n < 25; n++)
        {
            var key = (owner, cx + n % 5 - 2, cy + n / 5 - 2);
            if (_partyCells.TryGetValue(key, out int index) && Vector2.DistanceSquared(at, _partyClusters[index].At) < rangeSquared)
                return index;
        }

        return null;
    }

    /// <summary>
    /// A world point's place on the map image.
    /// </summary>
    static Vector2 MapScreen(ref MapFrame frame, Vector3 world)
    {
        var n = MapPoint(world);
        return new(frame.Bounds.X + n.X * frame.Bounds.Width, frame.Bounds.Y + n.Y * frame.Bounds.Height);
    }

    /// <summary>
    /// A marker group's image size in Kenshi_MapMarkers (32 when unknown), cached.
    /// </summary>
    Vector2 GroupSize(string group)
    {
        if (_markerSizes.TryGetValue(group, out var known)) return known;

        var props = new Dictionary<string, string> { ["ImageResource"] = "Kenshi_MapMarkers", ["ImageGroup"] = group, ["ImageName"] = group };
        return _markerSizes[group] = MyGuiImages.Resolve(player.UiResources, props) is { } i ? new(i.Source.Width, i.Source.Height) : new(32);
    }

    /// <summary>
    /// Whether Kenshi_MapMarkers has an image for <paramref name="group"/>, cached (a code mod's marker must name one).
    /// </summary>
    bool KnownGroup(string group)
    {
        if (_knownGroups.TryGetValue(group, out bool known)) return known;

        var props = new Dictionary<string, string> { ["ImageResource"] = "Kenshi_MapMarkers", ["ImageGroup"] = group, ["ImageName"] = group };
        return _knownGroups[group] = MyGuiImages.Resolve(player.UiResources, props) is not null;
    }

    /// <summary>
    /// A map marker of <paramref name="group"/> (or the image file <paramref name="image"/>, a code mod's), tinted and turned, with a place's
    /// tooltip; skipped when it lies outside the viewport.
    /// </summary>
    void AddMarker(ref MapFrame frame, string name, string group, UiRect box, Vector4 colour, float angle = 0, string? tooltip = null,
        string? image = null)
    {
        if (box.Intersect(_mapViewport).Width <= 0 || box.Intersect(_mapViewport).Height <= 0) return;

        var props = image is null
            ? new Dictionary<string, string> { ["ImageResource"] = "Kenshi_MapMarkers", ["ImageGroup"] = group, ["ImageName"] = group }
            : new Dictionary<string, string> { ["ImageTexture"] = Rendering.Ui.UiPainter.IconTexture(image) };
        props["Colour"] = FormattableString.Invariant($"{colour.X} {colour.Y} {colour.Z} {colour.W}");
        if (angle != 0) props["ImageAngle"] = angle.ToString(CultureInfo.InvariantCulture);

        // Type 4, a map place (the original's "hand" payload, FUN_140922e60): rows of the data, a tab between a row's label and value.
        if (tooltip is not null)
        {
            props[UiTooltips.Type] = "4";
            props[UiTooltips.Data] = tooltip;
        }

        frame.Controls.Insert(++frame.At, new(name, "ImageBox", box, "", "", "", true, props, default, Pickable: tooltip is not null,
            Clip: _mapViewport));
    }

    /// <summary>
    /// A place's name under its marker, centred on <paramref name="topCentre"/>, over its shadow.
    /// </summary>
    void AddLabel(ref MapFrame frame, string name, string text, Vector2 topCentre, Vector4 colour)
    {
        float width = 400 * frame.Ui, height = 24 * frame.Ui;
        var props = new Dictionary<string, string> { ["FontName"] = "Kenshi_StandardFont_Medium", ["TextAlign"] = "HCenter Top" };

        // MyGUI's text shadow: the text again in black, a pixel down and right, under it.
        frame.Controls.Insert(++frame.At, new(name + "-shadow", "TextBox", new(topCentre.X - width / 2 + 1, topCentre.Y + 1, width, height), text, "",
            "", true, props, default, new Vector4(0, 0, 0, colour.W), Pickable: false, TextScale: frame.Ui, Clip: _mapViewport));
        frame.Controls.Insert(++frame.At, new(name, "TextBox", new(topCentre.X - width / 2, topCentre.Y, width, height), text, "", "", true, props,
            default, colour, Pickable: false, TextScale: frame.Ui, Clip: _mapViewport));
    }

    /// <summary>
    /// The discovered towns, the known camps and nests, and the player's outposts.
    /// </summary>
    void AddPlaces(ref MapFrame frame, WorldSnapshot snapshot)
    {
        if (MapTowns?.Invoke() is { } towns)
        {
            for (int i = 0; i < towns.Count && i < snapshot.Towns.Count; i++)
            {
                if ((snapshot.Towns[i] & TownKnowledge.Discovered) != 0 && towns[i].Town.Type is not (TownType.NestMarker or TownType.Null))
                {
                    var town = towns[i].Town;
                    var twin = TwinOutpost(snapshot, i);
                    AddPlace(ref frame, snapshot, "map-town-" + i, town.Type, town.ShownName(), town.ShownName(unexplored: true), town.Faction,
                        towns[i].Position, snapshot.Towns[i], twin?.Level ?? 0, townIndex: i, instanceId: towns[i].InstanceId, record: town.Id,
                        outpostNumber: twin?.Number ?? 0);
                }
            }
        }

        foreach (var camp in snapshot.Camps)
        {
            if ((camp.Known & TownKnowledge.Discovered) != 0 && camp.Position is { } at)
                AddPlace(ref frame, snapshot, "map-camp-" + camp.Site, TownType.Nest, camp.ShownName(), "", camp.FactionId, at, camp.Known,
                    level: null, instanceId: camp.Site.ToString(CultureInfo.InvariantCulture));
        }

        // The player's outposts: TOWN player_town_template (type 1), in the same town list, made discovered and explored (FUN_140934e10). A placed
        // town's twin is that town, drawn above with its own marker.
        foreach (var outpost in snapshot.Outposts)
        {
            if (outpost.Twin) continue;

            AddPlace(ref frame, snapshot, "map-outpost-" + outpost.Number, TownType.Outpost,
                player.ShownName("outpost", Simulation.Construction.PlayerTown.Template, outpost.Name), "", MapFactionId?.Invoke(outpost.Owner),
                outpost.Position, TownKnowledge.Discovered | TownKnowledge.Explored, outpost.Level,
                record: Simulation.Construction.PlayerTown.Template, outpostNumber: outpost.Number);
        }
    }

    /// <summary>
    /// The twin outpost of placed town <paramref name="site"/> (every placed town of the player's faction has one); null without.
    /// </summary>
    static OutpostSnapshot? TwinOutpost(WorldSnapshot snapshot, int site)
    {
        foreach (var outpost in snapshot.Outposts)
        {
            if (outpost.Twin && outpost.Site == site) return outpost;
        }

        return null;
    }

    /// <summary>
    /// The marker group of a town whose faction is the player's, by its level (Town slot 111 <c>FUN_14048d970</c> with its jump table, read from the
    /// exe): 1 Village, 2 Outpost, 3 Town, any other SmallPlace.
    /// </summary>
    static string PlayerTownGroup(int level) => level switch
    {
        1 => "Village",
        2 => "Outpost",
        3 => "Town",
        _ => "SmallPlace",
    };

    /// <summary>
    /// The marker group of a town of type <paramref name="type"/> (Town slot 111, a nest's <c>FUN_14048d900</c>).
    /// </summary>
    static string TownGroup(TownType type, MapFaction? faction) => type switch
    {
        TownType.Nest => faction?.Wildlife == true ? "Nest" : "Camp",
        TownType.Outpost or TownType.Military or TownType.Prison => "Outpost",
        TownType.Town => "Town",
        TownType.Village => "Village",
        TownType.Ruins => "Ruin",
        TownType.SlaveCamp => "Workcamp",
        _ => "SmallPlace",
    };

    /// <summary>
    /// Whether a player character stands within <see cref="NestShowRange"/> of <paramref name="at"/> (a nest shows only then).
    /// </summary>
    static bool PlayerNear(List<CharacterSnapshot> players, Vector3 at) =>
        players.Any(c => Vector2.DistanceSquared(new(c.Position.X, c.Position.Z), new(at.X, at.Z)) <= NestShowRange * NestShowRange);

    /// <summary>
    /// One place: its marker when the zoom level shows its kind, sized and coloured by the faction's standing, a New Discovered mark and its label.
    /// A town (<paramref name="level"/> not null; a nest has none) of the player's faction shows at every zoom level with its level's group
    /// (<c>FUN_14048bcb0</c>, <see cref="PlayerTownGroup"/>), sized by its type all the same (<c>FUN_14048fd10</c>).
    /// </summary>
    void AddPlace(ref MapFrame frame, WorldSnapshot snapshot, string name, TownType type, string townName, string unexploredName, string? factionId,
        Vector3 position, TownKnowledge known, int? level, int townIndex = -1, string instanceId = "", string record = "", int outpostNumber = 0)
    {
        bool nest = type == TownType.Nest, recent = (known & TownKnowledge.Recent) != 0, explored = (known & TownKnowledge.Explored) != 0;
        if (nest && !PlayerNear(frame.Players, position)) return;

        var faction = MapFactionOf?.Invoke(factionId);
        bool players = level is not null && faction?.Standing == MapStanding.Player;
        int least = nest ? 2 : players || recent || type == TownType.Town ? 0 : type == TownType.PointOfInterest ? 2 : 1;
        if (frame.Level < least) return;

        string group = players ? PlayerTownGroup(level!.Value) : TownGroup(type, faction);
        float factor = frame.Level == 0 ? 0.5f : type == TownType.Town ? (frame.Level == 1 ? 0.75f : 1) : 0.85f;
        var size = GroupSize(group) * frame.Ui * factor;
        var centre = MapScreen(ref frame, position);
        var box = new UiRect(centre.X - size.X / 2, centre.Y - size.Y / 2, size.X, size.Y);
        var colour = !explored ? NeutralColour : (faction?.Standing ?? MapStanding.Neutral) switch
        {
            MapStanding.Player => PlayerColour,
            MapStanding.Ally => AllyColour,
            MapStanding.Enemy => EnemyColour,
            _ => NeutralColour,
        };
        string shownName = explored || unexploredName.Length == 0 ? townName : unexploredName;
        if (!Shown(UiMapMarkerKind.Place, name, position, group, ref colour)) return;

        // An explored place's tooltip: its name, its faction and the player's relation to it.
        string? tooltip = explored ? PlaceTooltip(shownName, faction) : null;
        if (player.HasMapPlaceTooltipLines)
        {
            var place = new UiMapPlaceTooltipContext(name, type, shownName, factionId, new(position.X, position.Z), explored, snapshot, frame.Level)
            {
                TownIndex = townIndex,
                InstanceId = instanceId,
                Record = record,
                OutpostNumber = outpostNumber,
            };
            tooltip = AppendPlaceTooltip(tooltip, shownName, player.ModMapPlaceTooltipLines(place));
        }

        AddMarker(ref frame, name, group, box, colour, tooltip: tooltip);

        if (recent)
        {
            var mark = GroupSize("NewDiscovered") * frame.Ui * 0.5f;
            AddMarker(ref frame, name + "-new", "NewDiscovered", new(box.X + box.Width - mark.X / 2, box.Y - mark.Y / 2, mark.X, mark.Y), Vector4.One);
        }

        if (frame.Level > 0 && !nest)
            AddLabel(ref frame, name + "-label", shownName, new(centre.X, box.Y + box.Height + MathF.Round(3.2f * frame.Ui)), colour);
    }

    /// <summary>
    /// An explored place's tooltip rows: its name, Faction and Relations ("-" when unknown).
    /// </summary>
    static string PlaceTooltip(string shownName, MapFaction? faction)
    {
        string relation = faction is { } f ? MathF.Round(f.Relation).ToString(CultureInfo.InvariantCulture) : "-";
        return $"{shownName}\nFaction:\t{faction?.Name ?? "-"}\nRelations:\t{relation}";
    }

    /// <summary>
    /// Appends the extensions' <paramref name="lines"/> to <paramref name="tooltip"/> (starting with <paramref name="shownName"/> when an unexplored
    /// place had no tooltip); returns <paramref name="tooltip"/> unchanged when <paramref name="lines"/> is empty.
    /// </summary>
    static string? AppendPlaceTooltip(string? tooltip, string shownName, IReadOnlyList<UiMapPlaceTooltipLine> lines)
    {
        if (lines.Count == 0) return tooltip;

        var builder = new StringBuilder(tooltip ?? shownName);
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            builder.Append('\n').Append(line.Label);
            if (line.Value is not null) builder.Append('\t').Append(line.Value);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The code mods' markers (<see cref="UiRegistration.AddMapMarkers"/>), from the zoom level each asks, centred on its point, sized by its group's
    /// image (32 pixels square for an image file without a group) and the zoom as a place's is, drawn from its image file when it names one, with
    /// its label from zoom level 1. A marker's control is named by its mod and its place in that mod's list.
    /// </summary>
    void AddModMarkers(ref MapFrame frame, WorldSnapshot snapshot)
    {
        if (!player.HasModMapMarkers) return;

        _modImages ??= new(player);
        var markers = player.ModMapMarkers(new UiMapContext(snapshot, frame.Level), KnownGroup, _modImages.Problem);
        _modImages.EndFrame();

        // Counted per mod, not per run of a mod's markers: a mod's sources need not sit together in registration order.
        _modMarkerCounts.Clear();
        for (int i = 0; i < markers.Count; i++)
        {
            var (owner, m) = markers[i];
            _modMarkerCounts.TryGetValue(owner, out int k);
            _modMarkerCounts[owner] = k + 1;
            if (frame.Level < m.FromLevel) continue;

            string name = $"map-mod-{owner}-{k}";
            var picture = string.IsNullOrEmpty(m.Group) ? new Vector2(32) : GroupSize(m.Group);
            var size = picture * frame.Ui * (frame.Level == 0 ? 0.5f : 0.85f) * m.Scale;
            var centre = MapScreen(ref frame, new(m.At.X, 0, m.At.Y));
            var box = new UiRect(centre.X - size.X / 2, centre.Y - size.Y / 2, size.X, size.Y);
            AddMarker(ref frame, name, m.Group, box, m.Colour, tooltip: m.Tooltip, image: m.Image);
            if (frame.Level > 0 && !string.IsNullOrEmpty(m.Label))
                AddLabel(ref frame, name + "-label", m.Label, new(centre.X, box.Y + box.Height + MathF.Round(3.2f * frame.Ui)), m.Colour);
        }
    }

    /// <summary>
    /// The player's characters, the selected ones in their own colour.
    /// </summary>
    void AddCharacterMarkers(ref MapFrame frame)
    {
        var size = GroupSize("Character") * frame.Ui;

        foreach (var character in frame.Players)
        {
            string name = "map-character-" + character.Id;
            var where = player.Where(character);
            var colour = character.Selected ? SelectedColour : PlayerColour;
            if (!Shown(UiMapMarkerKind.Character, name, where, "Character", ref colour, character.Id, character.Selected)) continue;

            var at = MapScreen(ref frame, where);
            AddMarker(ref frame, name, "Character", new(at.X - size.X / 2, at.Y - size.Y / 2, size.X, size.Y), colour);
        }
    }

    /// <summary>
    /// The other factions' squads the map tracks (campaign platoons, squads hired by the player), one marker each at its leader, coloured by
    /// its standing: a hired one an ally, else its faction's.
    /// </summary>
    void AddSquadMarkers(ref MapFrame frame, IReadOnlyList<MapSquadSnapshot> squads)
    {
        var size = GroupSize("Character") * frame.Ui;

        foreach (var squad in squads)
        {
            var standing = MapFactionOf?.Invoke(MapFactionId?.Invoke(squad.Faction))?.Standing ?? MapStanding.Neutral;
            var colour = standing == MapStanding.Player ? PlayerColour
                : squad.Ally || standing == MapStanding.Ally ? AllyColour
                : standing == MapStanding.Enemy ? EnemyColour
                : NeutralColour;
            string name = "map-squad-" + squad.Key;
            var point = new Vector3(squad.Position.X, 0, squad.Position.Y);
            if (!Shown(UiMapMarkerKind.Squad, name, point, "Character", ref colour)) continue;

            var at = MapScreen(ref frame, point);
            AddMarker(ref frame, name, "Character", new(at.X - size.X / 2, at.Y - size.Y / 2, size.X, size.Y), colour);
        }
    }

    /// <summary>
    /// The camera, turned to its view: the angle between the level view direction and -Z, negative towards -X.
    /// </summary>
    void AddCameraMarker(ref MapFrame frame)
    {
        var camera = player.Session.Camera.Current;
        var look = new Vector2(camera.Forward.X, camera.Forward.Z);
        float angle = look.LengthSquared() > 1e-8f ? MathF.Acos(Math.Clamp(-Vector2.Normalize(look).Y, -1, 1)) * (look.X < 0 ? -1 : 1) : 0;
        var size = GroupSize("Camera") * frame.Ui;
        var colour = PlayerColour;
        if (!Shown(UiMapMarkerKind.Camera, "map-camera", camera.Target, "Camera", ref colour)) return;

        var at = MapScreen(ref frame, camera.Target);
        AddMarker(ref frame, "map-camera", "Camera", new(at.X - size.X / 2, at.Y - size.Y / 2, size.X, size.Y), colour, angle);
    }

    /// <summary>
    /// Whether one of the game's own markers shows after the extensions' map marker filters (<see cref="UiRegistration.AddMapMarkerFilter"/>), with
    /// <paramref name="colour"/> set to the tint they leave; nothing is asked without a filter.
    /// </summary>
    bool Shown(UiMapMarkerKind kind, string name, Vector3 at, string group, ref Vector4 colour, CharacterId? character = null, bool selected = false)
    {
        if (!player.HasMapMarkerFilters) return true;

        var ask = new UiMapMarkerAsk(kind, name, new(at.X, at.Z), group, colour, character ?? CharacterId.None, selected);
        if (player.FilterMapMarker(ask) is not { } tint) return false;

        colour = tint;
        return true;
    }

    #endregion

    #region Item right clicks

    /// <summary>
    /// The local tooltip's predicted discoveries for a map record. The host supplies this from the local world's discovery state and seed.
    /// </summary>
    public Func<string, IReadOnlyList<string>?>? MapItemTowns { get; set; }

    /// <summary>
    /// A map item's tooltip lines: what a right click would add to the map, or that it is all known (docs/game/ui-screens.md "Map").
    /// </summary>
    internal string? MapItemCaption(string record)
    {
        if (player.IsRemoteSession || MapItemTowns?.Invoke(record) is not { } towns) return null;
        if (towns.Count == 0) return "[Location already known]";

        return "[Right-click to learn new map locations]\nTowns:\n" + string.Join("\n",
            towns.GroupBy(t => t).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key));
    }

    /// <summary>
    /// The displayed owner of a character, loot or machine window. Own bags are part of their character's inventory.
    /// </summary>
    readonly record struct ItemWindow(CharacterSnapshot? Character, MachineSnapshot? Machine, bool Loot = false)
    {
        /// <summary>
        /// An inventory on the character side of a supported right-click transfer.
        /// </summary>
        public bool IsInventory => Character is not null && !Loot;
    }

    /// <summary>
    /// Buys or sells while trading. Otherwise an item moves to another open owner's window, or acts on its own inventory.
    /// </summary>
    internal bool InventoryRightClick(Vector2 p, bool shift)
    {
        if (!player.UiVisible) return false;
        if (player.Frontend.PendingConfirmation is not null) return true;
        if (player.FaithfulScreens.HitTest(p) is not { Control.Enabled: true } picked) return false;

        var snapshot = player.Session.CurrentSnapshot;
        var (screen, control) = picked;
        var trade = snapshot.Trade;
        if (trade is not null && control.Properties.TryGetValue("TradeItem", out var stock))
            return BuyFromTrade(trade, int.Parse(stock, CultureInfo.InvariantCulture), shift);

        if (ItemWindowOf(screen) is not { } source) return false;
        if (source.Machine is { } machine)
            return trade is null && control.Properties.TryGetValue("MachineItem", out var code)
                && TakeFromWindow(source, machine, int.Parse(code, CultureInfo.InvariantCulture), shift, snapshot);

        if (source.Character is not { ItemGrid: { } grid } character || !control.Properties.TryGetValue("InventoryItem", out var index))
            return false;
        if (player.FaithfulScreens.IsOpen("loot") && player.TradeWindows.TradeOpenerDeselected(snapshot)) return true;

        var item = grid.Items.FirstOrDefault(i => i.Index == int.Parse(index, CultureInfo.InvariantCulture));
        if (item is null) return false;

        bool movable = InventoryCommands.IsMovableSection(item.Section);
        if (source.Loot)
        {
            return trade is null && (movable || InventoryCommands.IsLimbSection(item.Section))
                && OtherWindow(source) is { Character: { } receiver } && TakeFromLoot(character, receiver, item, shift, snapshot);
        }

        if (!CanAct(character)) return TransferUnavailable();

        var token = InventoryItemToken.Of(item);
        if (trade is not null && character.IsPlayer && movable)
        {
            player.TradeWindows.Sell(trade, character.Id, token, shift ? item.Quantity : 1, null, 0);
            return true;
        }

        if (trade is null && movable && OtherWindow(source) is { } target)
            return MoveToWindow(character, token, target, shift, snapshot);

        return UseOwnItem(character, token, shift);
    }

    /// <summary>
    /// The first registered open window with another owner and a supported transfer. Raising a window does not change the partner.
    /// </summary>
    ItemWindow? OtherWindow(ItemWindow source)
    {
        var screens = player.FaithfulScreens;
        foreach (string screen in screens.Registered)
        {
            if (screen == "limbs" || !screens.IsOpen(screen) || ItemWindowOf(screen) is not { } target) continue;
            if (source.Character is { } owner && target.Character?.Id == owner.Id) continue;
            if (source.IsInventory || target.IsInventory) return target;
        }

        return null;
    }

    /// <summary>
    /// Resolves the current owner of a registered inventory or machine window.
    /// </summary>
    ItemWindow? ItemWindowOf(string screen)
    {
        if (ProductionWindows.IsMachineScreen(screen))
        {
            var machine = player.Production.Machine(player.Production.SiteOf(screen));
            bool own = screen.EndsWith(ProductionWindows.OwnSuffix, StringComparison.Ordinal);
            return machine is not null && ProductionWindows.ScreenFor(machine, own) == screen ? new(null, machine) : null;
        }

        bool loot = player.InventoryWindows.IsLootWindow(screen);
        if (!loot && InventoryWindows.ScreenKind(screen) is not ("inventory" or "bag" or "limbs")) return null;

        return player.InventoryWindows.WindowCharacter(screen) is { } character ? new(character, null, loot) : null;
    }

    /// <summary>
    /// A remote inventory command must use a controlled character and a published inventory revision.
    /// </summary>
    bool CanAct(CharacterSnapshot character) => !player.IsRemoteSession
        || character.ItemGrid is { Revision: > 0 } && player.Session.CanControlCharacter(character);

    /// <summary>
    /// The chosen window cannot complete the transfer.
    /// </summary>
    bool TransferUnavailable()
    {
        player.Notice("Unavailable");
        return true;
    }

    /// <summary>
    /// Buys a unit from the open shop, or the stack with Shift, using the recipient's open bag first.
    /// </summary>
    bool BuyFromTrade(TradeView trade, int index, bool shift)
    {
        if (trade.Stock.FirstOrDefault(i => i.Index == index) is not { } stock) return false;
        if (!trade.CanSpendFunds)
        {
            player.Notice("You do not have permission to spend this faction's funds.");
            return true;
        }

        var into = player.InventoryWindows.InventoryOwner()?.Id ?? CharacterId.None;
        player.Say(new BuyItem(stock.Token, shift ? stock.Quantity : 1)
        {
            Tick = player.Session.CommandTick,
            Equip = true,
            IntoBag = !into.IsNone && player.InventoryWindows.BagShown(into),
            Into = into,
            SessionId = trade.SessionId,
            InventoryRevision = trade.StockRevision,
        });
        return true;
    }

    /// <summary>
    /// Recognises a map from its item record. Remote clicks use the loaded presentation data and leave discoveries to the authority.
    /// Other items use the ordinary quick action, including reading blueprints and invoking registered item-use handlers.
    /// </summary>
    bool UseOwnItem(CharacterSnapshot character, InventoryItemToken token, bool shift)
    {
        var record = player.IsRemoteSession ? player.Frontend.GameData?.Find(token.Record) : player.TooltipRuntime.ItemRecordOf?.Invoke(token.Record);
        long tick = player.Session.CommandTick;
        ulong revision = character.ItemGrid!.Revision;
        if (record?.Type == FcsRecordType.MapItem)
            player.Say(new ReadMapItem(character.Id, token) { Tick = tick, InventoryRevision = revision });
        else
            player.Say(new QuickMoveItem(character.Id, token, shift, player.InventoryWindows.BagShown(character.Id))
            {
                Tick = tick,
                InventoryRevision = revision,
            });

        return true;
    }

    /// <summary>
    /// Moves an item from a character to the resolved partner window.
    /// </summary>
    bool MoveToWindow(CharacterSnapshot source, InventoryItemToken token, ItemWindow target, bool shift, WorldSnapshot snapshot)
    {
        int count = shift ? 0 : 1;
        if (target.Machine is { } machine) return PutInWindow(source, machine, token, count, snapshot);

        var other = target.Character!;
        if (other.ItemGrid is not { } destination) return TransferUnavailable();
        if (target.Loot) return PutInLoot(source, other, token, count, snapshot);
        if (!CanAct(other)) return TransferUnavailable();

        player.Say(new QuickMoveItem(source.Id, token, shift, false)
        {
            Tick = player.Session.CommandTick,
            Into = other.Id,
            IntoBag = player.InventoryWindows.BagShown(other.Id),
            InventoryRevision = source.ItemGrid!.Revision,
            TargetRevision = destination.Revision,
        });
        return true;
    }

    /// <summary>
    /// Whether the displayed loot session can address this body and the receiving or depositing character.
    /// </summary>
    bool CanTransferLoot(CharacterSnapshot body, CharacterSnapshot actor, WorldSnapshot snapshot) =>
        player.FaithfulScreens.IsOpen("loot") && snapshot.OpenLoot == body.Id && !snapshot.LootOpener.IsNone && CanAct(actor)
        && (!player.IsRemoteSession || snapshot.LootSessionId > 0 && body.ItemGrid is { Revision: > 0 });

    /// <summary>
    /// Takes from the loot's inventory, bag or limbs into the resolved character's inventory.
    /// </summary>
    bool TakeFromLoot(CharacterSnapshot body, CharacterSnapshot receiver, InventoryItemView item, bool shift, WorldSnapshot snapshot)
    {
        if (receiver.ItemGrid is not { } grid || !CanTransferLoot(body, receiver, snapshot)) return TransferUnavailable();

        player.Say(new TakeLootItem(InventoryItemToken.Of(item))
        {
            Tick = player.Session.CommandTick,
            Receiver = receiver.Id == snapshot.LootOpener ? CharacterId.None : receiver.Id,
            Count = shift ? 0 : 1,
            BagFirst = player.InventoryWindows.BagShown(receiver.Id),
            Actor = receiver.Id,
            Target = body.Id,
            SessionId = snapshot.LootSessionId,
            InventoryRevision = body.ItemGrid!.Revision,
            DestinationRevision = grid.Revision,
        });
        return true;
    }

    /// <summary>
    /// Deposits in the loot's open bag first, or in the loot's inventory.
    /// </summary>
    bool PutInLoot(CharacterSnapshot source, CharacterSnapshot body, InventoryItemToken token, int count, WorldSnapshot snapshot)
    {
        if (!CanTransferLoot(body, source, snapshot)) return TransferUnavailable();

        player.Say(new PutLootItem(source.Id, token)
        {
            Tick = player.Session.CommandTick,
            Count = count,
            BagFirst = player.FaithfulScreens.IsOpen("loot-bag"),
            Actor = source.Id,
            Target = body.Id,
            SessionId = snapshot.LootSessionId,
            InventoryRevision = source.ItemGrid!.Revision,
            DestinationRevision = body.ItemGrid!.Revision,
        });
        return true;
    }

    /// <summary>
    /// Storage transactions use the shown revision. A fixture container additionally uses its active session and opener.
    /// </summary>
    bool CanTransferMachine(MachineSnapshot machine, CharacterSnapshot actor, WorldSnapshot snapshot) =>
        CanAct(actor) && (!player.IsRemoteSession || machine.StorageRevision != 0 && (!machine.IsContainer
            || machine.ContainerSessionId != 0 && machine.ContainerOpener == snapshot.ContainerOpener && snapshot.OpenContainer == machine.Site));

    /// <summary>
    /// Takes an item from the clicked machine into the resolved character's inventory.
    /// </summary>
    bool TakeFromWindow(ItemWindow source, MachineSnapshot machine, int code, bool shift, WorldSnapshot snapshot)
    {
        if (OtherWindow(source) is not { Character: { ItemGrid: { } grid } actor }) return false;
        if (!CanTransferMachine(machine, actor, snapshot)) return TransferUnavailable();

        int slot = code >= 1000 ? -1 : code - 10;
        int index = Math.Max(0, code - 1000);
        var stored = slot switch
        {
            -1 => machine.Storage?.Items.FirstOrDefault(i => i.Index == index),
            -2 when machine.Craft is null => machine.Output?.Held,
            >= 0 when slot < machine.Inputs.Count && machine.Inputs[slot].Stray is null => machine.Inputs[slot].Held,
            _ => null,
        };
        if (slot == -1 && stored is null) return TransferUnavailable();

        player.Say(new TakeFromMachine(actor.Id, machine.Site, slot, index, Count: shift ? 0 : 1)
        {
            Tick = player.Session.CommandTick,
            BagFirst = player.InventoryWindows.BagShown(actor.Id),
            Item = stored is null ? null : InventoryItemToken.Of(stored),
            InventoryRevision = grid.Revision,
            StorageRevision = machine.StorageRevision,
            ContainerSessionId = machine.IsContainer ? machine.ContainerSessionId : 0,
        });
        return true;
    }

    /// <summary>
    /// Deposits into a machine's matching input or its storage grid.
    /// </summary>
    bool PutInWindow(CharacterSnapshot source, MachineSnapshot machine, InventoryItemToken token, int count, WorldSnapshot snapshot)
    {
        if (!CanTransferMachine(machine, source, snapshot)) return TransferUnavailable();

        int slot = -1;
        if (machine.Inputs.Count > 0 || !machine.HasStorage)
        {
            for (int i = 0; i < machine.Inputs.Count && slot < 0; i++)
                if (machine.Inputs[i].Item == token.Record) slot = i;

            if (slot < 0) return TransferUnavailable();
        }

        player.Say(new PutInMachine(source.Id, token, machine.Site, slot, -1, 0, count)
        {
            Tick = player.Session.CommandTick,
            InventoryRevision = source.ItemGrid!.Revision,
            StorageRevision = machine.StorageRevision,
            ContainerSessionId = machine.IsContainer ? machine.ContainerSessionId : 0,
        });
        return true;
    }

    #endregion
}
