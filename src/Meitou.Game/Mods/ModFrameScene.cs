using System.Numerics;
using Meitou.Simulation;

namespace Meitou.Modding;

/// <summary>
/// A local world camera pose. Angles and field of view are in radians, with yaw zero looking toward -Z.
/// </summary>
public readonly record struct ModCameraPose(Vector3 Eye, Vector3 Target, float Yaw, float Pitch, float Distance, float FieldOfView,
    float Roll = 0, bool SuppressStrategyInput = true, bool SuppressFollow = true, bool SuppressGroundClearance = true)
{
    /// <summary>
    /// Optional exact eye coordinates for eye-relative rendering.
    /// </summary>
    public (double X, double Y, double Z)? PreciseEye { get; init; }

    /// <summary>
    /// Optional world point for the native strategy camera to track behind this override, using this pose's yaw and pitch and its own zoom.
    /// This replaces any previous native character follow. Clearing the override reveals the aligned strategy camera.
    /// </summary>
    public Vector3? StrategyFocus { get; init; }
}

/// <summary>
/// Local presentation of a character in the current frame.
/// </summary>
public readonly record struct ModCharacterPresentation(CharacterId Character, bool HideHeadInView = false, float HeadPitch = 0,
    Vector3? LookAt = null, bool FullRate = false);

/// <summary>
/// Geometry considered by a local scene ray.
/// </summary>
[Flags]
public enum ModRayMask
{
    /// <summary>
    /// No geometry.
    /// </summary>
    None = 0,

    /// <summary>
    /// The terrain surface.
    /// </summary>
    Terrain = 1,

    /// <summary>
    /// Building collision.
    /// </summary>
    Buildings = 2,

    /// <summary>
    /// Posed character meshes.
    /// </summary>
    Characters = 4,

    /// <summary>
    /// Every scene geometry category.
    /// </summary>
    All = Terrain | Buildings | Characters,
}

/// <summary>
/// First contact along a scene ray, with the character id when the ray meets a character.
/// </summary>
public readonly record struct ModRayHit(Vector3 Position, float Distance, ModRayMask Kind, CharacterId? Character = null);
