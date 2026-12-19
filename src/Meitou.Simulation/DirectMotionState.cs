using System.Numerics;

namespace Meitou.Simulation;

/// <summary>
/// The optional authoritative motion input for a character.
/// </summary>
public struct DirectMotionState
{
    /// <summary>
    /// Requests the crouched animation set without granting stealth or changing orders.
    /// </summary>
    public bool LowStance;

    /// <summary>
    /// Enables the authoritative velocity and motion options.
    /// </summary>
    public bool Active;

    /// <summary>
    /// Requested world X/Z velocity in units per second.
    /// </summary>
    public Vector2 MoveVelocity;

    /// <summary>
    /// World yaw in radians, from +Z toward +X.
    /// </summary>
    public float FacingYaw;

    /// <summary>
    /// Keeps the authoritative yaw independent of steering and velocity.
    /// </summary>
    public bool LockFacing;

    /// <summary>
    /// Uses combat guard and directional footwork without a combat target.
    /// </summary>
    public bool KeepCombatStance;

    /// <summary>
    /// Keeps lower-body locomotion during melee attacks.
    /// </summary>
    public bool UpperBodyTechniques;

    /// <summary>
    /// Keeps the melee attack zone at full reach while moving.
    /// </summary>
    public bool IgnoreSwingDrift;

    /// <summary>
    /// Allows movement during a crossbow reload pose.
    /// </summary>
    public bool AllowReloadMove;

    /// <summary>
    /// Alias for <see cref="MoveVelocity"/> (requested world X/Z velocity in units per second).
    /// </summary>
    public Vector2 Velocity
    {
        readonly get => MoveVelocity;
        set => MoveVelocity = value;
    }

    /// <summary>
    /// Alias for <see cref="FacingYaw"/> (world yaw in radians, from +Z toward +X).
    /// </summary>
    public float Facing
    {
        readonly get => FacingYaw;
        set => FacingYaw = value;
    }

    /// <summary>
    /// Adds the control input only while it is active.
    /// </summary>
    internal readonly void Hash(ref StateHasher hash)
    {
        if (!Active) return;

        hash.Add(0x444D4F54);
        hash.Add(MoveVelocity.X);
        hash.Add(MoveVelocity.Y);
        hash.Add(FacingYaw);
        hash.Add(LockFacing);
        hash.Add(KeepCombatStance);
        hash.Add(UpperBodyTechniques);
        hash.Add(IgnoreSwingDrift);
        hash.Add(AllowReloadMove);
        if (LowStance) hash.Add(0x4C4F5753);
    }
}
