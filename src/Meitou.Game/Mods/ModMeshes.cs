using System.Numerics;
using Meitou.Simulation.Carriers;

namespace Meitou.Modding;

/// <summary>
/// A mesh a code mod draws this frame (<see cref="ModMeshes.Draw(string, IReadOnlyList{ModMesh}, Vector3?)"/>): its file and its world transform.
/// </summary>
/// <param name="Mesh">The mesh file (a <c>.mesh</c> the game's resources or the mod's own folder hold).</param>
/// <param name="Transform">Where it is drawn (scale, then turn, then place).</param>
public readonly record struct ModMesh(string Mesh, Matrix4x4 Transform);

/// <summary>
/// A code mod's meshes that move every frame (docs/modding.md "Moving meshes"; Meitou's): <see cref="ModContext.Meshes"/>. Called from the mod's
/// frame (<see cref="ModContext.AddFrame"/>), on the host's thread: each key drawn is shown this frame where it is drawn, with motion for the
/// temporal upscalers, and a key not drawn in a frame is gone. Display only.
/// </summary>
public sealed class ModMeshes
{
    readonly IModMeshHost _host;
    readonly string _owner;

    internal ModMeshes(IModMeshHost host, string owner) => (_host, _owner) = (host, owner);

    /// <summary>
    /// Draws <paramref name="meshes"/> under <paramref name="key"/> (the mod's own) this frame, blended toward <paramref name="tint"/> (a colour, 0
    /// to 1 each; null: as made). A list with other meshes than the key's last makes them again.
    /// </summary>
    public void Draw(string key, IReadOnlyList<ModMesh> meshes, Vector3? tint = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(meshes);
        _host.Draw(_owner + "/" + key, meshes, tint, null);
    }

    /// <summary>
    /// Draws <paramref name="meshes"/> as <see cref="Draw(string, IReadOnlyList{ModMesh}, Vector3?)"/> does, standing on
    /// <paramref name="carrier"/>: while it is cut away from view (<see cref="ModFrame.HiddenCarriers"/>) they are not drawn nor picked, as a
    /// building's floor above the viewed one, and still cast their shadows.
    /// </summary>
    public void Draw(string key, IReadOnlyList<ModMesh> meshes, Vector3? tint, CarrierId carrier)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(meshes);
        _host.Draw(_owner + "/" + key, meshes, tint, carrier);
    }

    /// <summary>
    /// Draws the BUILDING <paramref name="record"/> as it is built (its parts and their materials) under <paramref name="key"/> this frame at
    /// <paramref name="transform"/>; a turret building's barrel turned as the turret <paramref name="turret"/> aims (its key, as the gunner's
    /// post names it; null: as placed). False when the record is not in the data.
    /// </summary>
    public bool DrawBuilding(string key, string record, Matrix4x4 transform, string? turret = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(record);
        return _host.DrawBuilding(_owner + "/" + key, record, transform, turret, null);
    }

    /// <summary>
    /// Draws the BUILDING <paramref name="record"/> as <see cref="DrawBuilding(string, string, Matrix4x4, string?)"/> does, standing on
    /// <paramref name="carrier"/>: cut away with it as <see cref="Draw(string, IReadOnlyList{ModMesh}, Vector3?, CarrierId)"/> is.
    /// </summary>
    public bool DrawBuilding(string key, string record, Matrix4x4 transform, string? turret, CarrierId carrier)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(record);
        return _host.DrawBuilding(_owner + "/" + key, record, transform, turret, carrier);
    }
}
