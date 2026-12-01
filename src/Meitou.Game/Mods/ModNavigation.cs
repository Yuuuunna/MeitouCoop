using Meitou.Simulation.Navigation;

namespace Meitou.Modding;

/// <summary>
/// A code mod's shapes in the navmesh (docs/modding.md "Navmesh shapes"; Meitou's): <see cref="ModContext.Navigation"/>. A
/// <see cref="NavRuntimeShape"/> takes part in the navmesh as a building does (a parked carrier's open floor), replacing the mod's shape of its key;
/// the zones it reaches are built again. Host thread (the mod's frame).
/// </summary>
public sealed class ModNavigation
{
    /// <summary>
    /// The host's shapes of every mod.
    /// </summary>
    readonly IModNavigationHost _host;
    /// <summary>
    /// The mod's id, which prefixes its keys.
    /// </summary>
    readonly string _owner;

    /// <summary>
    /// The facade of mod <paramref name="owner"/> over <paramref name="host"/>.
    /// </summary>
    internal ModNavigation(IModNavigationHost host, string owner) => (_host, _owner) = (host, owner);

    /// <summary>
    /// The count of the navmesh's resets (a new world, the main menu): the shapes are gone after one, so a mod adds its shapes again when it
    /// changes.
    /// </summary>
    public int Generation => _host.Generation;

    /// <summary>
    /// Puts <paramref name="shape"/> in the navmesh under its key (prefixed with the mod's id), replacing the mod's shape of that key; false without
    /// a navmesh.
    /// </summary>
    public bool Set(NavRuntimeShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        return _host.Set(shape with { Key = _owner + "/" + shape.Key });
    }

    /// <summary>
    /// Takes the mod's shape of <paramref name="key"/> out of the navmesh.
    /// </summary>
    public void Remove(string key) => _host.Remove(_owner + "/" + key);
}
