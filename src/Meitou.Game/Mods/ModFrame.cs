using System.Numerics;
using Meitou.Game.Host.Input;
using Meitou.Simulation;

namespace Meitou.Modding;

/// <summary>
/// Host-neutral reads for the mod frame; the shared contract does not expose a writable world.
/// </summary>
internal interface IModFrameHost
{
    /// <summary>
    /// The underlying game host when running in the graphical client.
    /// </summary>
    Game.GameHost? Host => null;

    /// <summary>
    /// The input collected since the previous rendered frame.
    /// </summary>
    TickInput RealInput { get; }
    /// <summary>
    /// Sets relative pointer capture and world click routing.
    /// </summary>
    void SetPointerLock(bool locked, bool hideCursor, bool suppressWorldClicks);
    /// <summary>
    /// Sets the local camera override.
    /// </summary>
    void SetCamera(in ModCameraPose pose);
    /// <summary>
    /// Restores the host camera.
    /// </summary>
    void ClearCamera();
    /// <summary>
    /// Changes one character's local presentation.
    /// </summary>
    void SetCharacterPresentation(in ModCharacterPresentation presentation);
    /// <summary>
    /// Finds the first contact along a world ray.
    /// </summary>
    ModRayHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, ModRayMask mask, CharacterId ignoreCharacter);
    /// <summary>
    /// Finds the building interior and floor containing a world point.
    /// </summary>
    (int Floor, string? BuildingId, bool Covered) InteriorAt(Vector3 point);
    /// <summary>
    /// Sets or releases the viewed floor override.
    /// </summary>
    void SetInteriorFloorOverride(int? floor);
    /// <summary>
    /// Reads the character's interpolated world root.
    /// </summary>
    Vector3? DrawnPosition(CharacterId character);
    /// <summary>
    /// Reads the most recent world-space bone position.
    /// </summary>
    Vector3? BonePosition(CharacterId character, string bone);
    /// <summary>
    /// Reads the most recent crossbow muzzle position.
    /// </summary>
    Vector3? MuzzlePosition(CharacterId character);

    /// <summary>
    /// The authorized presented world snapshot.
    /// </summary>
    WorldSnapshot Snapshot { get; }
    /// <summary>
    /// The snapshot preceding <see cref="Snapshot"/>.
    /// </summary>
    WorldSnapshot PreviousSnapshot { get; }
    /// <summary>
    /// The interpolation factor from <see cref="PreviousSnapshot"/> to <see cref="Snapshot"/>.
    /// </summary>
    float Alpha { get; }
    /// <summary>
    /// Opaque identity of the presented world instance.
    /// </summary>
    int WorldNumber { get; }
    /// <summary>
    /// The next command tick.
    /// </summary>
    long Tick { get; }
    /// <summary>
    /// Commands awaiting remote acknowledgement.
    /// </summary>
    int PendingCommands => 0;
    /// <summary>
    /// Whether commands go to a remote authority.
    /// </summary>
    bool IsRemoteSession => false;
    /// <summary>
    /// Whether a screen, console or platform condition owns world input.
    /// </summary>
    bool WorldInputBlocked => false;
    /// <summary>
    /// Whether the presented character accepts commands from this session.
    /// </summary>
    bool CanControlCharacter(CharacterSnapshot character) => character.IsPlayer;
    /// <summary>
    /// The currently selected characters.
    /// </summary>
    IReadOnlyList<CharacterId> Selected { get; }
    /// <summary>
    /// The inspected or selected character.
    /// </summary>
    CharacterId? Shown { get; }
    /// <summary>
    /// The currently pointed character.
    /// </summary>
    CharacterId? Hovered { get; }
    /// <summary>
    /// The pointer in screen pixels.
    /// </summary>
    Vector2 Pointer { get; }
    /// <summary>
    /// Whether either control key is held.
    /// </summary>
    bool Ctrl { get; }
    /// <summary>
    /// Whether either shift key is held.
    /// </summary>
    bool Shift { get; }
    /// <summary>
    /// Whether either alt key is held.
    /// </summary>
    bool Alt { get; }
    /// <summary>
    /// The current highlight modifier.
    /// </summary>
    bool Highlight { get; }
    /// <summary>
    /// The presented pause state.
    /// </summary>
    bool Paused { get; }
    /// <summary>
    /// The presented simulation speed.
    /// </summary>
    double Speed { get; }
    /// <summary>
    /// The screen size in pixels.
    /// </summary>
    Vector2 ScreenSize { get; }
    /// <summary>
    /// The interface scale.
    /// </summary>
    float UiScale { get; }
    /// <summary>
    /// Whether the interface is currently visible.
    /// </summary>
    bool UiVisible { get; }
    /// <summary>
    /// The presented camera eye.
    /// </summary>
    Vector3 CameraEye { get; }
    /// <summary>
    /// The presented camera target.
    /// </summary>
    Vector3 CameraTarget { get; }
    /// <summary>
    /// The open game screens in display order.
    /// </summary>
    IReadOnlyList<string> OpenScreens { get; }
    /// <summary>
    /// Projects a world point to screen pixels.
    /// </summary>
    Vector2? Project(Vector3 point);
    /// <summary>
    /// Casts a ray from the camera through screen pixels.
    /// </summary>
    (Vector3 Origin, Vector3 Direction)? Ray(Vector2 pixel) => null;
    /// <summary>
    /// Formats world units per second in the player's configured speed unit.
    /// </summary>
    string SpeedText(float unitsPerSecond) => unitsPerSecond.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>
    /// Whether the named screen is open.
    /// </summary>
    bool IsOpen(string id);
    /// <summary>
    /// The current bindings of an action.
    /// </summary>
    IReadOnlyList<Binding> Bindings(InputAction action);
    /// <summary>
    /// Moves the local camera to a world X/Z point.
    /// </summary>
    bool FocusCamera(Vector2 worldPos) => false;
    /// <summary>
    /// Selects one locally controllable presented character.
    /// </summary>
    bool SelectCharacter(CharacterId character) => false;
    /// <summary>
    /// Queries actor-scoped world interactions along the ray at <paramref name="pixel"/>.
    /// </summary>
    ModInteractionPrompt? QueryInteraction(CharacterId actor, Vector2 pixel, float maxDistance, bool immediate) => null;
    /// <summary>
    /// Shows a local interface notice.
    /// </summary>
    void Notify(string text, bool error);
    /// <summary>
    /// Whether <paramref name="button"/> is physically held now.
    /// </summary>
    bool Held(MouseButton button) => false;
    /// <summary>
    /// The floor or terrain point a right click at <paramref name="pixel"/> sends the selection to.
    /// </summary>
    Vector3? MovePoint(Vector2 pixel) => null;
    /// <summary>
    /// Releases every view and camera hold owned by <paramref name="mod"/>.
    /// </summary>
    void ReleaseMod(string mod) { }
    /// <summary>
    /// The viewed floor (PageUp / PageDown).
    /// </summary>
    int ViewedFloor { get => 0; set { } }
    /// <summary>
    /// Buildings in the interior view by placement id, with the floor each shows.
    /// </summary>
    IReadOnlyDictionary<string, int> ShownFloors => EmptyShownFloors;
    /// <summary>
    /// The building whose indoor hull holds <paramref name="point"/>, or null outdoors.
    /// </summary>
    ModInterior? InteriorVolumeAt(Vector3 point) => null;
    /// <summary>
    /// Reads <paramref name="mod"/>'s surface-hiding hold.
    /// </summary>
    string? SurfaceHideOf(string mod) => null;
    /// <summary>
    /// Sets <paramref name="mod"/>'s surface-hiding hold.
    /// </summary>
    void SetSurfaceHide(string mod, string? building) { }
    /// <summary>
    /// Reads <paramref name="mod"/>'s strategy camera bounds.
    /// </summary>
    ModCameraBounds? CameraBoundsOf(string mod) => null;
    /// <summary>
    /// Sets <paramref name="mod"/>'s strategy camera bounds.
    /// </summary>
    void SetCameraBounds(string mod, ModCameraBounds? bounds) { }
    /// <summary>
    /// Reads <paramref name="mod"/>'s hidden carriers.
    /// </summary>
    IReadOnlyCollection<Meitou.Simulation.Carriers.CarrierId> HiddenCarriersOf(string mod) =>
        Array.Empty<Meitou.Simulation.Carriers.CarrierId>();
    /// <summary>
    /// Sets <paramref name="mod"/>'s hidden carriers.
    /// </summary>
    void SetHiddenCarriers(string mod, IReadOnlyCollection<Meitou.Simulation.Carriers.CarrierId> carriers) { }
    /// <summary>
    /// Outlines an object in <paramref name="colour"/> for this frame.
    /// </summary>
    bool Outline(string? mod, string objectId, Vector4 colour) => false;

    /// <summary>
    /// Shared empty floor dictionary for headless frame hosts.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> EmptyShownFloors = new Dictionary<string, int>();
}

/// <summary>
/// What the host shows this frame, for a code mod's host-side code (docs/modding.md "Frame"): the snapshot on screen, the selection, the
/// character under the pointer, the modifiers held, the game speed, the screen, the camera, the projection of world points, the open screens, the
/// player's bindings, the interface's notice line, and per-mod interior view and strategy camera controls. Given to
/// <see cref="ModContext.AddFrame"/> callbacks once a frame and to key presses (<see cref="ModKeyContext.Frame"/>). Host thread only, valid during
/// the call that got it: a tick may be in flight, so a mod must not touch the world, and keeps copies, not the frame.
/// </summary>
public sealed partial class ModFrame
{
    /// <summary>
    /// The host the reads come from.
    /// </summary>
    readonly IModFrameHost _host;
    /// <summary>
    /// The clock of the last frame (<see cref="Seconds"/>).
    /// </summary>
    long _lastStamp;

    /// <summary>
    /// A frame of <paramref name="host"/>'s interface.
    /// </summary>
    internal ModFrame(IModFrameHost host) => _host = host;

    /// <summary>
    /// Creates a frame view over <paramref name="host"/>.
    /// </summary>
    internal ModFrame(Game.GameHost host) : this(new Game.Host.GameModFrameHost(host))
    {
    }

    /// <summary>
    /// Relative pointer displacement in pixels since the previous rendered frame.
    /// </summary>
    public Vector2 MouseDelta => _host.RealInput.MouseDelta;

    /// <summary>
    /// Wheel notches since the previous rendered frame.
    /// </summary>
    public float MouseWheel => _host.RealInput.Wheel;

    /// <summary>
    /// Monotonic real time in seconds, independent of simulation speed.
    /// </summary>
    public double RealTimeSeconds { get; private set; }

    /// <summary>
    /// Whether the key is held.
    /// </summary>
    public bool KeyDown(Key key) => _host.RealInput.IsDown(key);

    /// <summary>
    /// Whether the key was pressed since the previous rendered frame.
    /// </summary>
    public bool KeyPressed(Key key) => _host.RealInput.WasPressed(key);

    /// <summary>
    /// Whether the key was released since the previous rendered frame.
    /// </summary>
    public bool KeyReleased(Key key) => _host.RealInput.WasReleased(key);

    /// <summary>
    /// Whether the pointer button is held.
    /// </summary>
    public bool MouseDown(MouseButton button) => _host.RealInput.IsDown(button);

    /// <summary>
    /// Whether the pointer button was pressed since the previous rendered frame.
    /// </summary>
    public bool MousePressed(MouseButton button) => _host.RealInput.WasPressed(button);

    /// <summary>
    /// Whether the pointer button was released since the previous rendered frame.
    /// </summary>
    public bool MouseReleased(MouseButton button) => _host.RealInput.WasReleased(button);

    /// <summary>
    /// Latest press of this physical binding since the previous rendered frame, in strictly ordered Stopwatch ticks; zero if absent.
    /// </summary>
    public long PressTimestamp(Binding binding) => _host.RealInput.PressTimestamp(binding);

    /// <summary>
    /// Requests relative mouse mode until unlocked or a blocking interface takes the pointer.
    /// </summary>
    public void SetPointerLock(bool locked, bool hideCursor = true, bool suppressWorldClicks = true) =>
        _host.SetPointerLock(locked, hideCursor, suppressWorldClicks);

    /// <summary>
    /// Overrides the client view for the current world until cleared.
    /// </summary>
    public void SetCamera(in ModCameraPose pose) => _host.SetCamera(pose);

    /// <summary>
    /// Restores the client camera.
    /// </summary>
    public void ClearCamera() => _host.ClearCamera();

    /// <summary>
    /// Sets local presentation for the current frame.
    /// </summary>
    public void SetCharacterPresentation(in ModCharacterPresentation presentation) => _host.SetCharacterPresentation(presentation);

    /// <summary>
    /// Returns the nearest scene contact across all geometry.
    /// </summary>
    public ModRayHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance) =>
        _host.Raycast(origin, direction, maxDistance, ModRayMask.All, CharacterId.None);

    /// <summary>
    /// Returns the nearest scene contact for the selected geometry.
    /// </summary>
    public ModRayHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, ModRayMask mask) =>
        _host.Raycast(origin, direction, maxDistance, mask, CharacterId.None);

    /// <summary>
    /// Returns the nearest selected scene contact, excluding the given character.
    /// </summary>
    public ModRayHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, ModRayMask mask = ModRayMask.All,
        CharacterId ignoreCharacter = default) => _host.Raycast(origin, direction, maxDistance, mask, ignoreCharacter);

    /// <summary>
    /// Returns the floor, building placement id and overhead cover at a point.
    /// </summary>
    public (int Floor, string? BuildingId, bool Covered) InteriorAt(Vector3 point) => _host.InteriorAt(point);

    /// <summary>
    /// Overrides the interior cut floor until cleared.
    /// </summary>
    public void SetInteriorFloorOverride(int? floor) => _host.SetInteriorFloorOverride(floor);

    /// <summary>
    /// Returns a presented character's interpolated root.
    /// </summary>
    public Vector3? DrawnPosition(CharacterId character) => _host.DrawnPosition(character);

    /// <summary>
    /// Returns a character's last posed bone position in world space.
    /// </summary>
    public Vector3? BonePosition(CharacterId character, string bone) => _host.BonePosition(character, bone);

    /// <summary>
    /// Returns a character's last posed crossbow muzzle position.
    /// </summary>
    public Vector3? MuzzlePosition(CharacterId character) => _host.MuzzlePosition(character);

    /// <summary>
    /// The world snapshot on screen.
    /// </summary>
    public WorldSnapshot Snapshot => _host.Snapshot;

    /// <summary>
    /// The snapshot before <see cref="Snapshot"/>, for drawing between the two by <see cref="Alpha"/> (the same while paused).
    /// </summary>
    public WorldSnapshot PreviousSnapshot => _host.PreviousSnapshot;

    /// <summary>
    /// How far the frame is from <see cref="PreviousSnapshot"/> to <see cref="Snapshot"/> (0 to 1), as the characters are drawn.
    /// </summary>
    public float Alpha => _host.Alpha;

    /// <summary>
    /// The real seconds since the last frame the mods got (0 at the first).
    /// </summary>
    public double Seconds { get; private set; }

    /// <summary>
    /// The number of the world on screen: another once a save is loaded or a new game starts (a mod forgets what it drew of the old one).
    /// </summary>
    public int WorldNumber => _host.WorldNumber;

    /// <summary>
    /// A new frame: <see cref="Seconds"/> since the last one.
    /// </summary>
    internal void Advance()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        Seconds = _lastStamp == 0 ? 0 : (now - _lastStamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        _lastStamp = now;
        RealTimeSeconds = now / (double)System.Diagnostics.Stopwatch.Frequency;
    }

    /// <summary>
    /// The ray from the camera through <paramref name="pixel"/> (null when there is no camera to cast from).
    /// </summary>
    public (Vector3 Origin, Vector3 Direction)? Ray(Vector2 pixel) => _host.Ray(pixel);

    /// <summary>
    /// A speed (world units a second) as the interface shows speeds, in the player's Speed unit setting.
    /// </summary>
    public string SpeedText(float unitsPerSecond) => _host.SpeedText(unitsPerSecond);

    /// <summary>
    /// The tick the next command is due at.
    /// </summary>
    public long Tick => _host.Tick;

    /// <summary>
    /// Commands awaiting remote acknowledgement.
    /// </summary>
    public int PendingCommands => _host.PendingCommands;

    /// <summary>
    /// Whether the presented world is driven by a remote authority.
    /// </summary>
    public bool IsRemoteSession => _host.IsRemoteSession;

    /// <summary>
    /// Whether the platform or an open interface owns world input this frame.
    /// </summary>
    public bool WorldInputBlocked => _host.WorldInputBlocked;

    /// <summary>
    /// Whether this session can order the character as of the presented snapshot.
    /// </summary>
    public bool CanControlCharacter(CharacterSnapshot character) => _host.CanControlCharacter(character);

    /// <summary>
    /// Whether <paramref name="character"/> is currently present and controlled by the local player.
    /// </summary>
    public bool CanControlCharacter(CharacterId character) =>
        Snapshot.Characters.FirstOrDefault(c => c.Id == character) is { } found && _host.CanControlCharacter(found);

    /// <summary>
    /// The selected characters, the first the lead.
    /// </summary>
    public IReadOnlyList<CharacterId> Selected => _host.Selected;

    /// <summary>
    /// The character the HUD shows: an inspected one, else the first selected; null without either.
    /// </summary>
    public CharacterId? Shown => _host.Shown;

    /// <summary>
    /// The character under the pointer as the last pick found it; null for none.
    /// </summary>
    public CharacterId? Hovered => _host.Hovered;

    /// <summary>
    /// The pointer in screen pixels.
    /// </summary>
    public Vector2 Pointer => _host.Pointer;

    /// <summary>
    /// Either Ctrl key is held now.
    /// </summary>
    public bool Ctrl => _host.Ctrl;

    /// <summary>
    /// Either Shift key is held now.
    /// </summary>
    public bool Shift => _host.Shift;

    /// <summary>
    /// Either Alt key is held now.
    /// </summary>
    public bool Alt => _host.Alt;

    /// <summary>
    /// The Highlight key (Alt by default) as the interface last saw it: what lets an order steal or pick a lock and turns the pointer over a downed
    /// character into the loot one.
    /// </summary>
    public bool Highlight => _host.Highlight;

    /// <summary>
    /// Whether the game is paused.
    /// </summary>
    public bool Paused => _host.Paused;

    /// <summary>
    /// The game speed (0 while paused).
    /// </summary>
    public double Speed => _host.Speed;

    /// <summary>
    /// The screen's size in pixels.
    /// </summary>
    public Vector2 ScreenSize => _host.ScreenSize;

    /// <summary>
    /// The interface's scale: the screen's height over the 1080 lines the layouts are made for, times the player's interface scale.
    /// </summary>
    public float UiScale => _host.UiScale;

    /// <summary>
    /// Whether the interface shows (not hidden by its key, a photo mode or the title).
    /// </summary>
    public bool UiVisible => _host.UiVisible;

    /// <summary>
    /// Whether the title screen is currently open.
    /// </summary>
    public bool TitleOpen => _host.Host?.Player.TitleOpen == true;

    /// <summary>
    /// Whether build mode (building placement or editing) is currently active.
    /// </summary>
    public bool BuildModeActive => _host.Host?.Player.Build.Active == true;

    /// <summary>
    /// Whether a right-click context menu is currently open.
    /// </summary>
    public bool ContextMenuOpen => _host.Host?.Player.ContextMenuWindow.OpenMenu is not null;

    /// <summary>
    /// Whether an NPC dialogue conversation window is currently shown.
    /// </summary>
    public bool DialogueOpen => _host.Host?.Player.DialogueWindow.ConversationShown == true;

    /// <summary>
    /// Whether the player is currently right-click steering the selected squad.
    /// </summary>
    public bool Steering => _host.Host?.Player.Steering == true;

    /// <summary>
    /// Whether Photo Mode is currently active.
    /// </summary>
    public bool PhotoModeActive => _host.Host?.Photo?.Active == true;

    /// <summary>
    /// Whether a modal screen or the developer console is currently open.
    /// </summary>
    public bool ModalOpen => _host.Host is { } h && (h.Player.ModalOpen || h.DevConsoleHost.ConsoleOpen);

    /// <summary>
    /// Whether a text input box (UI field, chat, developer console, or Photo Mode preset name) currently holds keyboard focus.
    /// </summary>
    public bool TextInputFocused => _host.Host is { } h && (h.Player.UiEditing || h.DevConsoleHost.ConsoleOpen || h.Photo?.Typing is not null);

    /// <summary>
    /// The active weather state at the camera (rain, wind, dust, strength); <see cref="Data.World.WeatherState.Clear"/> before weather starts.
    /// </summary>
    public Data.World.WeatherState Weather => _host.Host?.ActiveWeather?.State ?? Data.World.WeatherState.Clear;

    /// <summary>
    /// Current terrain/surface rain wetness in [0, 1] (0 when dry or headless).
    /// </summary>
    public float SurfaceWetness => _host.Host?.Gpu?.Surfaces?.Wetness ?? 0f;

    /// <summary>
    /// The weather/biome region name at world point <paramref name="position"/> (X/Z); null when outside known regions or before weather loads.
    /// </summary>
    public string? RegionNameAt(Vector3 position) => _host.Host?.ActiveWeather?.World.RegionAt(position.X, position.Z)?.Def.Name;

    /// <summary>
    /// Whether world point <paramref name="position"/> sits inside a loaded building interior.
    /// </summary>
    public bool IsInteriorAt(Vector3 position) => _host.InteriorVolumeAt(position) is not null;

    /// <summary>
    /// The active NPC conversation shown in the dialogue window, or null when no conversation is open.
    /// </summary>
    public Simulation.Dialogue.ConversationView? ActiveDialogue =>
        DialogueOpen ? Snapshot.Conversation : null;

    /// <summary>
    /// The camera's eye in the world.
    /// </summary>
    public Vector3 CameraEye => _host.CameraEye;

    /// <summary>
    /// The point the camera looks at.
    /// </summary>
    public Vector3 CameraTarget => _host.CameraTarget;

    /// <summary>
    /// Places the local strategy camera over a finite world X/Z point, preserving angle and distance.
    /// </summary>
    public bool FocusCamera(Vector2 worldPos) => _host.FocusCamera(worldPos);

    /// <summary>
    /// Requests selection of a visible character controlled by the local player through the native selection path.
    /// </summary>
    public bool SelectCharacter(CharacterId character) => _host.SelectCharacter(character);

    /// <summary>
    /// Queries the nearest unobstructed world interaction target for <paramref name="actor"/> along the ray at <paramref name="pixel"/>.
    /// </summary>
    public ModInteractionPrompt? QueryInteraction(CharacterId actor, Vector2 pixel, float maxDistance, bool immediate = false) =>
        _host.QueryInteraction(actor, pixel, maxDistance, immediate);

    /// <summary>
    /// The screen pixel of world point <paramref name="point"/> for the active camera, including any pose set via <see cref="SetCamera"/> earlier in
    /// the frame; null behind the camera.
    /// </summary>
    public Vector2? Project(Vector3 point) => _host.Project(point);

    /// <summary>
    /// The game screens open now by their layout ids (<c>inventory</c>, <c>overview</c>, <c>build</c>, <c>editor</c>, <c>trader</c>...), the
    /// front one last.
    /// </summary>
    public IReadOnlyList<string> OpenScreens => _host.OpenScreens;

    /// <summary>
    /// Whether game screen <paramref name="id"/> is open.
    /// </summary>
    public bool IsOpen(string id) => _host.IsOpen(id);

    /// <summary>
    /// The player's keys and buttons for a game action (or a mod's key action), as the Controls page binds them.
    /// </summary>
    public IReadOnlyList<Binding> Bindings(InputAction action) => _host.Bindings(action);

    /// <summary>
    /// Shows <paramref name="text"/> on the interface's notice line, as the game's own notices (a message of the game's catalog translated;
    /// <paramref name="error"/>: the error tone).
    /// </summary>
    public void Notify(string text, bool error = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        _host.Notify(text, error);
    }

    /// <summary>
    /// Whether the mouse button <paramref name="button"/> is physically held now, also the right button of a drag a mod's ground press took
    /// (which the interface took, so the game's own handlers and the camera never see it held).
    /// </summary>
    public bool Held(MouseButton button) => _host.Held(button);

    /// <summary>
    /// The floor or terrain point a right click at <paramref name="pixel"/> sends the selection to (as the game's move order picks it); null where the
    /// ray meets neither, or without a camera.
    /// </summary>
    public Vector3? MovePoint(Vector2 pixel) => _host.MovePoint(pixel);

    /// <summary>
    /// Outlines the building, furniture piece or container <paramref name="objectId"/> in <paramref name="colour"/> for this frame, as the
    /// selected building is outlined (docs/modding.md "Object outlines"): rgb 0 to 1, alpha the outline's strength 0 to 1. The id is its
    /// placement id, as <see cref="Simulation.Locks.ContainerSpot.Id"/>, <see cref="Simulation.Construction.BuildingSnapshot.Id"/> and a
    /// level building's key name it. Call it every frame the outline should show; a frame callback only. False when rejected (logged once per
    /// mod and problem).
    /// </summary>
    public bool Outline(string objectId, Vector4 colour) => _host.Outline(CurrentMod, objectId, colour);
}
