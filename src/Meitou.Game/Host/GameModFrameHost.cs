using System.Numerics;
using Meitou.Game.Host.Input;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Game.Host;

/// <summary>
/// Reads the client's authorized presentation and interface without giving shared mod contracts a mutable authority world.
/// </summary>
sealed class GameModFrameHost(GameHost host) : IModFrameHost
{
    /// <summary>
    /// The underlying graphical game host.
    /// </summary>
    public GameHost Host => host;

    /// <summary>
    /// Current snapshot characters indexed on the first root query for that publication.
    /// </summary>
    readonly Dictionary<CharacterId, CharacterSnapshot> _characters = [];

    /// <summary>
    /// Snapshot and tick supplying the root index.
    /// </summary>
    (WorldSnapshot? Snapshot, long Tick) _indexed;

    /// <summary>
    /// The current local interface.
    /// </summary>
    PlayerInterface Ui => host.Player;

    /// <inheritdoc/>
    public WorldSnapshot Snapshot => host.Session.CurrentSnapshot;
    /// <inheritdoc/>
    public WorldSnapshot PreviousSnapshot => host.Session.PreviousSnapshot;
    /// <inheritdoc/>
    public float Alpha => host.Session.SimulationAlpha;
    /// <inheritdoc/>
    public int WorldNumber => (int)host.Session.Epoch;
    /// <inheritdoc/>
    public long Tick => host.Session.CommandTick;
    /// <inheritdoc/>
    public int PendingCommands => host.Session.PendingCommands;
    /// <inheritdoc/>
    public bool IsRemoteSession => host.Session.IsRemote;
    /// <inheritdoc/>
    public bool WorldInputBlocked => host.Modding.Controls.Blocked;
    /// <inheritdoc/>
    public bool CanControlCharacter(CharacterSnapshot character) => Ui.IsViewers(character);
    /// <inheritdoc/>
    public IReadOnlyList<CharacterId> Selected => Ui.SelectedIds();
    /// <inheritdoc/>
    public CharacterId? Shown => Ui.Lead()?.Id;
    /// <inheritdoc/>
    public CharacterId? Hovered => host.Session.Pointed is { IsNone: false } id ? id : null;
    /// <inheritdoc/>
    public Vector2 Pointer => Ui.Mouse;
    /// <inheritdoc/>
    public bool Ctrl => Held(Key.LeftControl, Key.RightControl);
    /// <inheritdoc/>
    public bool Shift => Held(Key.LeftShift, Key.RightShift);
    /// <inheritdoc/>
    public bool Alt => Held(Key.LeftAlt, Key.RightAlt);
    /// <inheritdoc/>
    public bool Highlight => Ui.AltHeld;
    /// <inheritdoc/>
    public bool Paused => host.Session.Simulation.IsPaused;
    /// <inheritdoc/>
    public double Speed => host.Session.Simulation.Speed;
    /// <inheritdoc/>
    public Vector2 ScreenSize => new(Ui.Width, Ui.Height);
    /// <inheritdoc/>
    public float UiScale => Ui.UiScale;
    /// <inheritdoc/>
    public bool UiVisible => Ui.UiVisible && !Ui.TitleOpen;
    /// <inheritdoc/>
    public Vector3 CameraEye => host.Camera.Eye;
    /// <inheritdoc/>
    public Vector3 CameraTarget => host.Camera.Target;
    /// <inheritdoc/>
    public bool FocusCamera(Vector2 worldPos) => Ui.FocusCamera(worldPos);
    /// <inheritdoc/>
    public bool SelectCharacter(CharacterId character) => Ui.SelectModCharacter(character);
    /// <inheritdoc/>
    public ModInteractionPrompt? QueryInteraction(CharacterId actor, Vector2 pixel, float maxDistance, bool immediate) =>
        Ui.ActorPrompts.Query(actor, pixel, maxDistance, immediate);
    /// <inheritdoc/>
    public Vector2? Project(Vector3 point) => Ui.Project(point);
    /// <inheritdoc/>
    public (Vector3 Origin, Vector3 Direction)? Ray(Vector2 pixel) => Ui.Ray(pixel);
    /// <inheritdoc/>
    public string SpeedText(float unitsPerSecond) => Meitou.Game.Ui.HudPanels.SpeedText(unitsPerSecond, Ui.SpeedUnit);
    /// <inheritdoc/>
    public IReadOnlyList<string> OpenScreens => [.. Ui.FaithfulScreens.OpenIds];
    /// <inheritdoc/>
    public bool IsOpen(string id) => Ui.FaithfulScreens.IsOpen(id);
    /// <inheritdoc/>
    public IReadOnlyList<Binding> Bindings(InputAction action) => host.Session.Bindings.Get(action);
    /// <inheritdoc/>
    public void Notify(string text, bool error) => Ui.Notice(text, error);
    /// <inheritdoc/>
    public bool Held(MouseButton button) => host.Session.Input.IsPointerHeld(button);
    /// <inheritdoc/>
    public Vector3? MovePoint(Vector2 pixel) => Ui.Ray(pixel) is { } ray ? Ui.Picking.MoveHit(ray.Origin, ray.Direction) : null;
    /// <inheritdoc/>
    public void ReleaseMod(string mod)
    {
        host.Interiors.ReleaseMod(mod);
        host.Modding.Mods?.Outlines.Drop(mod);
    }
    /// <inheritdoc/>
    public int ViewedFloor
    {
        get => host.Interiors.ViewedFloorValue;
        set => host.Interiors.ViewedFloor = value;
    }
    /// <inheritdoc/>
    public IReadOnlyDictionary<string, int> ShownFloors => host.Interiors.ReadOnlyInteriorFloors;
    /// <inheritdoc/>
    public ModInterior? InteriorVolumeAt(Vector3 point)
    {
        if (host.Interiors.InteriorAt(point) is not { } room) return null;

        var centre = Vector2.Zero;
        foreach (var p in room.Footprint) centre += p;
        centre /= Math.Max(room.Footprint.Length, 1);

        float radius = 0;
        foreach (var p in room.Footprint) radius = MathF.Max(radius, Vector2.Distance(p, centre));

        return new ModInterior(room.PlacementId, room.FloorAt(point), room.BottomFloor, room.TopFloor, room.Cavernous, centre, radius);
    }
    /// <inheritdoc/>
    public string? SurfaceHideOf(string mod) => host.Interiors.SurfaceHideOf(mod);
    /// <inheritdoc/>
    public void SetSurfaceHide(string mod, string? building) => host.Interiors.SetSurfaceHide(mod, building);
    /// <inheritdoc/>
    public ModCameraBounds? CameraBoundsOf(string mod) =>
        host.Interiors.CameraBoundsOf(mod) is { } b ? new ModCameraBounds(b.Centre, b.Radius, b.MinPitch * 180 / MathF.PI, b.MaxDistance) : null;
    /// <inheritdoc/>
    public void SetCameraBounds(string mod, ModCameraBounds? bounds) =>
        host.Interiors.SetCameraBounds(mod, bounds is { } b ? new Cameras.CameraBounds(b.Centre, b.Radius, b.MinPitchDegrees * MathF.PI / 180, b.MaxDistance) : null);
    /// <inheritdoc/>
    public IReadOnlyCollection<Meitou.Simulation.Carriers.CarrierId> HiddenCarriersOf(string mod) =>
        host.Interiors.HiddenCarriersOf(mod);
    /// <inheritdoc/>
    public void SetHiddenCarriers(string mod, IReadOnlyCollection<Meitou.Simulation.Carriers.CarrierId> carriers) =>
        host.Interiors.SetHiddenCarriers(mod, carriers);
    /// <inheritdoc/>
    public bool Outline(string? mod, string objectId, Vector4 colour) =>
        host.Modding.Mods?.Outlines.Add(mod, objectId, colour) == true;

    /// <summary>
    /// The frame input collected independently of simulation ticks.
    /// </summary>
    public TickInput RealInput => host.Modding.Controls.Input;

    /// <summary>
    /// Changes the local pointer mode.
    /// </summary>
    public void SetPointerLock(bool locked, bool hideCursor, bool suppressWorldClicks) =>
        host.Modding.Controls.SetPointerLock(locked, hideCursor, suppressWorldClicks);

    /// <summary>
    /// Sets the local camera override.
    /// </summary>
    public void SetCamera(in ModCameraPose pose) => host.Modding.Controls.SetCamera(pose);

    /// <summary>
    /// Releases the local camera override.
    /// </summary>
    public void ClearCamera() => host.Modding.Controls.ClearCamera();

    /// <summary>
    /// Sets one character's presentation for the frame.
    /// </summary>
    public void SetCharacterPresentation(in ModCharacterPresentation presentation)
    {
        if (!float.IsFinite(presentation.HeadPitch))
            throw new ArgumentException("The head pitch must be finite.", nameof(presentation));

        if (presentation.LookAt is { } point && !GameModFrameControls.Finite(point))
            throw new ArgumentException("The look target must be finite.", nameof(presentation));

        host.Modding.Controls.Characters[presentation.Character] = presentation;
    }

    /// <summary>
    /// The nearest scene geometry selected by the ray mask.
    /// </summary>
    public ModRayHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, ModRayMask mask, CharacterId ignoreCharacter)
    {
        if (!GameModFrameControls.Finite(origin) || !GameModFrameControls.Finite(direction) || !float.IsFinite(maxDistance)) return null;

        float length = direction.Length();
        if (!float.IsFinite(length) || length <= 0 || maxDistance <= 0) return null;

        direction /= length;
        ModRayHit? result = null;
        if ((mask & ModRayMask.Terrain) != 0)
            result = TerrainRay(origin, direction, maxDistance);

        if ((mask & ModRayMask.Buildings) != 0)
            result = BuildingRay(origin, direction, result?.Distance ?? maxDistance) ?? result;

        if ((mask & ModRayMask.Characters) != 0)
        {
            var hit = host.ActiveCharacters?.SceneRayHit(origin, direction, result?.Distance ?? maxDistance, ignoreCharacter);
            if (hit is { } c) result = new(origin + direction * c.Distance, c.Distance, ModRayMask.Characters, c.Character);
        }

        return result;
    }

    /// <summary>
    /// The terrain hit, respecting the terrain cut inside buildings.
    /// </summary>
    ModRayHit? TerrainRay(Vector3 origin, Vector3 direction, float limit)
    {
        if (Ui.Picking.GroundHit(origin, direction, limit, includeEndpoint: true) is not { } point) return null;
        if (Ui.Picking.CutGroundReach?.Invoke(origin, direction, point) is not null) return null;

        return new(point, Vector3.Distance(origin, point), ModRayMask.Terrain);
    }

    /// <summary>
    /// The first physical building surface along the ray.
    /// </summary>
    ModRayHit? BuildingRay(Vector3 origin, Vector3 direction, float limit)
    {
        var objects = host.ActiveObjects;
        float? structure = objects?.SceneStructureHit(origin, direction, limit);
        float? closed = objects?.ClosedBuildingHit(origin, direction, limit, drawn: false, ownInside: false, physical: true);
        if (closed is { } t && t < (structure ?? limit)) structure = t;

        var hit = Ui.Picking.SceneBuildingHit(origin, direction, structure ?? limit) ?? structure;
        return hit is { } distance ? new(origin + direction * distance, distance, ModRayMask.Buildings) : null;
    }

    /// <summary>
    /// The floor, placement and cover at the query point.
    /// </summary>
    public (int Floor, string? BuildingId, bool Covered) InteriorAt(Vector3 point) =>
        host.ActiveObjects?.InteriorAt(point) is { } room ? (room.FloorAt(point), room.PlacementId, room.Covered(point)) : (0, null, false);

    /// <summary>
    /// Sets or releases mod control of the interior cut floor.
    /// </summary>
    public void SetInteriorFloorOverride(int? floor) => host.Modding.Controls.Floor = floor;

    /// <summary>
    /// The interpolated root of a presented character.
    /// </summary>
    public Vector3? DrawnPosition(CharacterId character)
    {
        var snapshot = Snapshot;
        var stamp = (snapshot, snapshot.Tick);
        if (!ReferenceEquals(_indexed.Snapshot, snapshot) || _indexed.Tick != stamp.Tick)
        {
            _characters.Clear();
            foreach (var c in snapshot.Characters) _characters[c.Id] = c;

            _indexed = stamp;
        }

        return _characters.TryGetValue(character, out var current) ? host.Characters.DrawnPosition(current) : null;
    }

    /// <summary>
    /// The bone's last posed world position.
    /// </summary>
    public Vector3? BonePosition(CharacterId character, string bone) => host.ActiveCharacters?.BonePosition(host.Characters.DrawKey(character), bone);

    /// <summary>
    /// The last posed muzzle of a visible, held crossbow.
    /// </summary>
    public Vector3? MuzzlePosition(CharacterId character) => host.ActiveCharacters?.Muzzle(host.Characters.DrawKey(character));

    /// <summary>
    /// Whether either key of a modifier pair is held.
    /// </summary>
    bool Held(Key left, Key right) => host.Session.Input.IsHeld(left) || host.Session.Input.IsHeld(right);
}
