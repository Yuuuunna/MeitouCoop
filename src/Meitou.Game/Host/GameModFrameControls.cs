using System.Numerics;
using Meitou.Data.World;
using Meitou.Game.Host.Input;
using Meitou.Modding;
using Meitou.Simulation;
using Silk.NET.Input;
using CursorMode = Silk.NET.Input.CursorMode;

namespace Meitou.Game.Host;

/// <summary>
/// The graphical host's local mod input, presentation overrides and pointer capture.
/// </summary>
sealed class GameModFrameControls(GameHost host)
{
    #region Frame and input

    /// <summary>
    /// The rendered world to which the overrides belong.
    /// </summary>
    long _worldEpoch = -1;

    /// <summary>
    /// Device input between rendered frames.
    /// </summary>
    internal InputState Devices { get; } = new();

    /// <summary>
    /// Stable device input for callbacks this frame.
    /// </summary>
    internal TickInput Input { get; } = new();

    /// <summary>
    /// The local character overrides refreshed by this frame's callbacks.
    /// </summary>
    internal Dictionary<CharacterId, ModCharacterPresentation> Characters { get; } = [];

    /// <summary>
    /// Resets frame-bound data and clears persistent overrides when the presented world changes.
    /// </summary>
    internal void Begin(bool blocked)
    {
        MatchWorld();
        _externalBlock = blocked;
        if (Blocked) _pointerRequested = false;
        Characters.Clear();
        Devices.ConsumeFrame(Input);
        host.Session.Camera.SuppressStrategyInput = Camera is { SuppressStrategyInput: true };
    }

    /// <summary>
    /// Drops overrides if the host replaced the presented world during the frame.
    /// </summary>
    internal void MatchWorld()
    {
        if (_worldEpoch == host.Session.Epoch) return;

        _worldEpoch = host.Session.Epoch;
        host.Session.Bindings.WorldCaptured = CapturesWorldInput;
        Floor = null;
        ClearCamera();
        _pointerRequested = false;
    }

    #endregion

    #region Pointer

    /// <summary>
    /// Whether a platform window, focus loss or a separate overlay owns the pointer.
    /// </summary>
    bool _externalBlock;

    /// <summary>
    /// Whether a mod has requested relative pointer mode.
    /// </summary>
    bool _pointerRequested;

    /// <summary>
    /// Whether the locked pointer's screen cursor is hidden.
    /// </summary>
    bool _hideCursor;

    /// <summary>
    /// Whether pointer capture prevents world orders and selection.
    /// </summary>
    bool _suppressWorldClicks;

    /// <summary>
    /// The real cursor position saved when relative mode starts.
    /// </summary>
    internal Vector2? Anchor { get; private set; }

    /// <summary>
    /// The last raw position for relative movement in output pixels.
    /// </summary>
    Vector2? _lastDevicePosition;

    /// <summary>
    /// Whether an interface is blocking game view input.
    /// </summary>
    internal bool Blocked => _externalBlock || host.Transitions.Covered || host.DevConsoleHost.ConsoleOpen
        || host.Player is { } ui && (ui.TitleOpen || ui.FaithfulScreens.HasWindows || ui.UiCapturesPointer || ui.CharacterEditor.EditorOpen);

    /// <summary>
    /// Whether pointer mode is requested and the world still owns input.
    /// </summary>
    internal bool Locked => _pointerRequested && !Blocked;

    /// <summary>
    /// Whether to hide the cursor while locked.
    /// </summary>
    internal bool HideCursor => Locked && _hideCursor;

    /// <summary>
    /// Whether clicks are reserved for mod input.
    /// </summary>
    internal bool SuppressWorldClicks => Locked && _suppressWorldClicks;

    /// <summary>
    /// Supplies the current capture state to the session's input bindings.
    /// </summary>
    internal bool CapturesWorldInput() => SuppressWorldClicks;

    /// <summary>
    /// Releases all active floor, camera, and pointer overrides.
    /// </summary>
    internal void ReleaseAll()
    {
        Floor = null;
        ClearCamera();
        ReleaseInput();
    }

    /// <summary>
    /// Feeds a captured press to the action resolver and keeps it from the native input handlers.
    /// </summary>
    internal bool ForwardCaptured(Binding binding)
    {
        if (!host.Session.Bindings.WorldOwns(binding)) return false;

        var input = host.Session.Input;
        if (binding.IsMouse) input.SetMouseButton(binding.Button, true);
        else input.SetKey(binding.Key, true);

        return true;
    }

    /// <summary>
    /// Requests relative mouse mode and cancels pending world move input when the mod takes over world clicks.
    /// </summary>
    internal void SetPointerLock(bool locked, bool hideCursor, bool suppressWorldClicks)
    {
        bool wasSuppressing = SuppressWorldClicks;
        _pointerRequested = locked && !Blocked;
        _hideCursor = hideCursor;
        _suppressWorldClicks = suppressWorldClicks;

        if (!_pointerRequested) host.Player?.ActorPrompts.ClearOverride();
        if (!wasSuppressing && SuppressWorldClicks) host.Player?.ContextMenuWindow.CloseContextMenu(cancelSteering: true);
    }

    /// <summary>
    /// Releases held input at focus loss.
    /// </summary>
    internal void ReleaseInput()
    {
        _pointerRequested = false;
        _lastDevicePosition = null;
        Devices.ReleaseAll();
    }

    /// <summary>
    /// Records device motion separately from the strategy camera and world input.
    /// </summary>
    internal void Move(Vector2 pixels)
    {
        if (_lastDevicePosition is { } last)
        {
            var delta = pixels - last;
            Devices.AddMouseDelta(delta.X, delta.Y);
        }

        _lastDevicePosition = pixels;
    }

    /// <summary>
    /// Switches the device to or from GLFW relative coordinates and resets the movement origin.
    /// </summary>
    internal bool SyncPointer(IMouse? mouse, ref CursorMode current, ref Vector2? last)
    {
        if (mouse is null || Locked == Anchor.HasValue) return false;

        Anchor = Locked ? mouse.Position : null;
        mouse.Cursor.CursorMode = current = Locked ? CursorMode.Disabled : CursorMode.Normal;
        last = mouse.Position;
        _lastDevicePosition = null;
        return true;
    }

    #endregion

    #region Camera and interior

    /// <summary>
    /// The host camera state captured before mod overrides run during frame presentation.
    /// </summary>
    readonly record struct NativeCamera(Vector3 Target, (double X, double Y, double Z)? PreciseEye,
        float Yaw, float Pitch, float Distance, float Roll, float FieldOfView);

    /// <summary>
    /// Preserves the host lens while a mod holds it.
    /// </summary>
    float? _nativeFov;

    /// <summary>
    /// The host camera state saved while a mod camera can take and release the view mid-frame.
    /// </summary>
    NativeCamera? _nativeCamera;

    /// <summary>
    /// The viewport width in pixels during <see cref="BeginView"/>.
    /// </summary>
    int _viewWidth;

    /// <summary>
    /// The viewport height in pixels during <see cref="BeginView"/>.
    /// </summary>
    int _viewHeight;

    /// <summary>
    /// The followed-character offset supplied for this frame's mod view.
    /// </summary>
    Vector3 _followOffset;

    /// <summary>
    /// The camera override, valid for the currently presented world.
    /// </summary>
    internal ModCameraPose? Camera { get; private set; }

    /// <summary>
    /// The selected cut floor of the buildings in the interior view.
    /// </summary>
    internal int? Floor { get; set; }

    /// <summary>
    /// Captures the host camera for mid-frame mod changes and reapplies any held mod pose for projection queries.
    /// </summary>
    internal void BeginView(int width, int height, Vector3 followOffset)
    {
        var camera = host.Camera;
        _nativeCamera = new(camera.Target, camera.PreciseEye, camera.Yaw, camera.Pitch, camera.Distance, camera.Roll, camera.FieldOfView);
        _viewWidth = width;
        _viewHeight = height;
        _followOffset = followOffset;
        ApplyPose(followOffset);
    }

    /// <summary>
    /// Ends the mid-frame view window after mod frame callbacks finish.
    /// </summary>
    internal void EndView()
    {
        _viewWidth = 0;
        _viewHeight = 0;
        _nativeCamera = null;
    }

    /// <summary>
    /// Stores the current camera request for drawing and updates the live view if inside a frame pass.
    /// </summary>
    internal void SetCamera(in ModCameraPose pose)
    {
        if (!Finite(pose.Eye) || !Finite(pose.Target) || !float.IsFinite(pose.Yaw))
            throw new ArgumentException("Camera positions and yaw must be finite.", nameof(pose));

        if (!float.IsFinite(pose.Pitch) || !float.IsFinite(pose.Roll) || !float.IsFinite(pose.Distance))
            throw new ArgumentException("Camera angles and distance must be finite.", nameof(pose));

        if (!(pose.FieldOfView > 0 && pose.FieldOfView < MathF.PI) || pose.Distance < 0)
            throw new ArgumentException("Camera field of view and distance are out of range.", nameof(pose));

        if (pose.PreciseEye is { } p && !Finite(p))
            throw new ArgumentException("The exact camera eye must be finite.", nameof(pose));

        if (pose.StrategyFocus is { } focus && !Finite(focus))
            throw new ArgumentException("The strategy camera focus must be finite.", nameof(pose));

        Camera = pose;
        host.Session.Camera.SuppressStrategyInput = pose.SuppressStrategyInput;
        if (!CanApplyPose) return;

        if (pose.StrategyFocus is { } center) CenterStrategy(center, pose.Yaw, pose.Pitch);

        if (_viewWidth > 0 && _viewHeight > 0 && ApplyPose(_followOffset))
            host.CameraSync.UpdateView(_viewWidth, _viewHeight);
    }

    /// <summary>
    /// Updates the native rig and the view to restore if the override is released during this frame.
    /// </summary>
    void CenterStrategy(Vector3 focus, float yaw, float pitch)
    {
        var rig = host.Session.Camera;
        rig.CenterStrategy(focus, yaw, pitch);
        if (host.Player is { } player) player.Follow = null;

        if (_nativeCamera is not { } saved) return;

        var state = rig.Current;
        _nativeCamera = new(state.Target, null, state.Yaw, state.Pitch, state.Distance, 0, _nativeFov ?? saved.FieldOfView);
    }

    /// <summary>
    /// Releases the override and returns the native lens and camera state to the host.
    /// </summary>
    internal void ClearCamera()
    {
        if (Camera is not null && host.Session is WorldSession local) local.ViewEye = null;

        Camera = null;
        if (host.Session is { } session) session.Camera.SuppressStrategyInput = false;
        if (_nativeFov is { } fov) host.Camera.FieldOfView = fov;
        _nativeFov = null;
        if (_nativeCamera is { } saved)
        {
            var camera = host.Camera;
            camera.Target = saved.Target;
            camera.Yaw = saved.Yaw;
            camera.Pitch = saved.Pitch;
            camera.Distance = saved.Distance;
            camera.Roll = saved.Roll;
            camera.FieldOfView = saved.FieldOfView;
            camera.PreciseEye = saved.PreciseEye;
        }

        if (_viewWidth > 0 && _viewHeight > 0) host.CameraSync.UpdateView(_viewWidth, _viewHeight);
    }

    /// <summary>
    /// Places the drawn camera after the host has computed its ordinary and followed states.
    /// </summary>
    internal bool ApplyCamera(Vector3 followOffset)
    {
        if (!ApplyPose(followOffset)) return false;

        if (host.Session is WorldSession local) local.ViewEye = host.Camera.Eye;
        host.CameraSync.SendFocus(host.Camera.Target);
        return true;
    }

    /// <summary>
    /// Whether a mod camera can be shown over the current scene.
    /// </summary>
    bool CanApplyPose => !host.Transitions.Covered && host.Transitions.SkyArrival is null && !host.TitleScreen.TitleVisible;

    /// <summary>
    /// Applies the stored mod camera pose to the host camera when active and unobstructed by cover or menus.
    /// </summary>
    bool ApplyPose(Vector3 followOffset)
    {
        if (Camera is not { } pose || !CanApplyPose) return false;

        var camera = host.Camera;
        _nativeFov ??= camera.FieldOfView;
        var shift = pose.SuppressFollow ? Vector3.Zero : followOffset;
        camera.Target = pose.Target + shift;
        camera.Yaw = pose.Yaw;
        camera.Pitch = Math.Clamp(pose.Pitch, -1.5707f, 1.5707f);
        camera.Distance = pose.Distance;
        camera.Roll = pose.Roll;
        camera.FieldOfView = pose.FieldOfView;

        var (x, y, z) = pose.PreciseEye ?? ((double)pose.Eye.X, pose.Eye.Y, pose.Eye.Z);
        camera.PreciseEye = (x + shift.X, y + shift.Y, z + shift.Z);
        if (!pose.SuppressGroundClearance) KeepEyeAboveGround();
        return true;
    }

    /// <summary>
    /// Lifts the mod camera and its target together, preserving its double-precision eye.
    /// </summary>
    void KeepEyeAboveGround()
    {
        var camera = host.Camera;
        var (x, y, z) = camera.PreciseEye!.Value;
        var eye = camera.Eye;
        float ground = host.Session.Camera.EyeGroundAt(eye.X, eye.Z, eye.Y);
        double lift = ground + KenshiCamera.EyeClearance(camera.Distance) - y;
        if (lift <= 1e-3) return;

        camera.Target += new Vector3(0, (float)lift, 0);
        camera.PreciseEye = (x, y + lift, z);
    }

    /// <summary>
    /// Whether all three float coordinates can be used in scene queries.
    /// </summary>
    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>
    /// Whether all three precise coordinates can be rendered.
    /// </summary>
    static bool Finite((double X, double Y, double Z) v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    #endregion
}
