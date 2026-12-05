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
    public object WorldIdentity => host.Session.WorldIdentity;
    /// <inheritdoc/>
    public long Tick => host.Session.CommandTick;
    /// <inheritdoc/>
    public IReadOnlyList<CharacterId> Selected => Ui.SelectedIds();
    /// <inheritdoc/>
    public CharacterId? Shown => Ui.Lead()?.Id;
    /// <inheritdoc/>
    public CharacterId? Hovered => Ui.PointerPanel.PointedTarget;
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
    public bool Paused => host.Session.IsPaused;
    /// <inheritdoc/>
    public double Speed => host.Session.TimeScale;
    /// <inheritdoc/>
    public Vector2 ScreenSize => new(Ui.Width, Ui.Height);
    /// <inheritdoc/>
    public float UiScale => Ui.UiScale;
    /// <inheritdoc/>
    public bool UiVisible => Ui.UiVisible && !Ui.TitleOpen;
    /// <inheritdoc/>
    public Vector3 CameraEye => host.Session.Camera.Current.Eye;
    /// <inheritdoc/>
    public Vector3 CameraTarget => host.Session.Camera.Current.Target;
    /// <inheritdoc/>
    public bool FocusCamera(Vector2 worldPos) => Ui.FocusCamera(worldPos);
    /// <inheritdoc/>
    public bool SelectCharacter(CharacterId character) => Ui.SelectModCharacter(character);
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
    public void ReleaseMod(string mod) => host.Interiors.ReleaseMod(mod);
    /// <inheritdoc/>
    public int ViewedFloor
    {
        get => host.Interiors.ViewedFloorValue;
        set => host.Interiors.ViewedFloor = value;
    }
    /// <inheritdoc/>
    public IReadOnlyDictionary<string, int> ShownFloors => host.Interiors.ReadOnlyInteriorFloors;
    /// <inheritdoc/>
    public ModInterior? InteriorAt(Vector3 point)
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

    /// <summary>
    /// Whether either key of a modifier pair is held.
    /// </summary>
    bool Held(Key left, Key right) => host.Session.Input.IsHeld(left) || host.Session.Input.IsHeld(right);
}
