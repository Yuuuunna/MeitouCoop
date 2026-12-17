using System.Numerics;

namespace Meitou.Modding;

/// <summary>
/// The interior view and the strategy camera's limits for a code mod (docs/modding.md "Interior view and camera"): read the viewed floor and the
/// buildings in the view, step the floor, hide the surface around a building, cut carriers away from view and keep the camera within bounds (an
/// underground place's view).
/// </summary>
public sealed partial class ModFrame
{
    /// <summary>
    /// The id of the mod whose callback is running on this frame (set by the host around each frame or key callback).
    /// </summary>
    internal string? CurrentMod { get; set; }

    /// <summary>
    /// Releases every view and camera hold owned by <paramref name="mod"/>, and the objects it outlined this frame.
    /// </summary>
    internal void ReleaseAll(string mod) => _host.ReleaseMod(mod);

    /// <summary>
    /// The viewed floor (PageUp / PageDown's; negative for a basement). Setting it is clamped to the floors of the buildings in the view, as the
    /// keys are.
    /// </summary>
    public int ViewedFloor
    {
        get => _host.ViewedFloor;
        set => _host.ViewedFloor = value;
    }

    /// <summary>
    /// A read-only view of the buildings in the interior view by placement id, with the floor each shows (<c>int.MaxValue</c>: every floor, one
    /// held open).
    /// </summary>
    public IReadOnlyDictionary<string, int> ShownFloors => _host.ShownFloors;

    /// <summary>
    /// The building whose indoor hull holds <paramref name="point"/> and the floor there, or null outdoors.
    /// </summary>
    public ModInterior? InteriorVolumeAt(Vector3 point) => _host.InteriorVolumeAt(point);

    /// <summary>
    /// This mod's surface-hiding hold (a building's placement id, or null). Each mod holds its own value: reading returns this mod's hold, setting
    /// null releases only this mod's hold without clearing another mod's, and a faulted mod or world load clears it. Ignored outside a frame or key
    /// callback. While the last held building that is open in the interior view is active, the main view draws no terrain, foliage, sky, water,
    /// reflection or weather particles, skips objects outside its footprint or above its roof, clears to black, and lets ground picks pass through
    /// the terrain to its floors.
    /// </summary>
    public string? HideSurfaceOutside
    {
        get => CurrentMod is { } mod ? _host.SurfaceHideOf(mod) : null;
        set
        {
            if (CurrentMod is { } mod) _host.SetSurfaceHide(mod, value);
        }
    }

    /// <summary>
    /// This mod's limits on the strategy camera, or null for none: its pivot kept within the radius, its pitch and boom within theirs, while zoom
    /// and pan work as usual inside them (the free camera is not bounded). Each mod holds its own limits: reading returns this mod's hold, setting
    /// null releases only this mod's hold without clearing another mod's, and a faulted mod or world load clears it. Ignored outside a frame or key
    /// callback.
    /// </summary>
    public ModCameraBounds? CameraBounds
    {
        get => CurrentMod is { } mod ? _host.CameraBoundsOf(mod) : null;
        set
        {
            if (CurrentMod is { } mod) _host.SetCameraBounds(mod, value);
        }
    }

    /// <summary>
    /// The carriers this mod has cut away from view (empty for none; docs/modding.md "Interior view and camera"): what stands on their floors
    /// (<see cref="Meitou.Simulation.Carriers.CarrierFloor"/>, from 2 under a floor's height to 18 over it) is treated as what stands above a
    /// building's shown floor. Its characters, ground items and carried buildings are not drawn or picked, and move clicks and build ghosts pass
    /// through its floors to what lies below. Each mod holds its own set, in place of its last; the hidden carriers are every mod's together. A
    /// faulted mod or world load clears it. Ignored outside a frame or key callback. Display only: the simulation never reads it.
    /// </summary>
    public IReadOnlyCollection<Meitou.Simulation.Carriers.CarrierId> HiddenCarriers
    {
        get => CurrentMod is { } mod ? _host.HiddenCarriersOf(mod) : Array.Empty<Meitou.Simulation.Carriers.CarrierId>();
        set
        {
            if (CurrentMod is { } mod) _host.SetHiddenCarriers(mod, value);
        }
    }
}

/// <summary>
/// A building's indoor place (<see cref="ModFrame.InteriorVolumeAt"/>): its placement id, the floor at the point, its lowest and highest floors, its
/// <c>cavernous</c> flag, and its footprint's centre (X, Z) and radius.
/// </summary>
public sealed record ModInterior(string Building, int Floor, int BottomFloor, int TopFloor, bool Cavernous, Vector2 Centre, float Radius);

/// <summary>
/// Strategy camera limits (<see cref="ModFrame.CameraBounds"/>): the pivot within <paramref name="Radius"/> of <paramref name="Centre"/> (X, Z),
/// the pitch at least <paramref name="MinPitchDegrees"/> above the horizon, the boom at most <paramref name="MaxDistance"/>.
/// </summary>
public sealed record ModCameraBounds(Vector2 Centre, float Radius, float MinPitchDegrees, float MaxDistance);
