using System.Numerics;
using Meitou.Game.Audio;
using Meitou.Simulation.Navigation;

namespace Meitou.Modding;

/// <summary>
/// GPU-free bridge for a mod post pass's uniform setter, implemented by the game renderer.
/// </summary>
internal interface IPostPassUniforms
{
    void Set(string uniform, float value);
    void Set(string uniform, int value);
    void Set(string uniform, Vector2 value);
    void Set(string uniform, Vector3 value);
    void Set(string uniform, Vector4 value);
    void Set(string uniform, in Matrix4x4 value);
    int Sampler(string sampler);
}

/// <summary>
/// GPU-free bridge for a mod lighting hook handle, implemented by the game renderer.
/// </summary>
internal interface ILightingHookHandle
{
    IReadOnlyList<string> Params { get; }
    bool Enabled { get; set; }
    bool Set(string param, float value);
    float? Get(string param);
}

/// <summary>
/// GPU-free bridge for mod graphics overrides, implemented by the game renderer.
/// </summary>
internal interface IGraphicsOverrideStore
{
    IReadOnlyList<string> Keys { get; }
    float? Player(string setting);
    bool Set(string modId, string setting, float value);
    bool Release(string modId, string setting);
    void Drop(string modId);
}

/// <summary>
/// GPU-free bridge for a mod character surface hook handle, implemented by the game renderer.
/// </summary>
internal interface ICharacterSurfaceHandle
{
    void Mark(Func<CharacterSurfaceAsk, bool> applies, bool overlay);
}

/// <summary>
/// GPU-free bridge for moving meshes and ground dust lookups, implemented by the game client.
/// </summary>
internal interface IModMeshHost
{
    void Draw(string key, IReadOnlyList<ModMesh> meshes, Vector3? tint, Meitou.Simulation.Carriers.CarrierId? carrier = null);
    bool DrawBuilding(string key, string record, Matrix4x4 transform, string? turret, Meitou.Simulation.Carriers.CarrierId? carrier = null);
    void EndFrame();
    string? GroundEffectAt(Vector3 at);
}

/// <summary>
/// Audio-free bridge for generated sample streams, implemented by the game client.
/// </summary>
internal interface IModStreamHost
{
    ModStream? Play(ISampleStream stream, int rate, Vector3 at, float volumeDb, float reach);
    void Move(ModStream stream, Vector3 at);
    void Stop(ModStream stream, float seconds);
    float HeardDistanceSquared(Vector3 at);
    void Reset();
}

/// <summary>
/// Host-neutral bridge for runtime navmesh shapes, implemented by the game client.
/// </summary>
internal interface IModNavigationHost
{
    int Generation { get; }
    bool Set(NavRuntimeShape shape);
    void Remove(string key);
    void Forget();
}

/// <summary>
/// Hooks wired by the game client so headless server modding does not depend on rendering types.
/// </summary>
internal static class ModRenderingBridge
{
    internal static Func<string, ILightingHookHandle?>? FindLightingHook { get; set; }
    internal static Action<string, bool>? SwitchLightingHook { get; set; }
    internal static Func<string, ICharacterSurfaceHandle?>? FindCharacterSurface { get; set; }
    internal static Action<string>? UnmarkCharacterSurface { get; set; }
    internal static Func<IGraphicsOverrideStore>? CreateGraphicsOverrides { get; set; }
    internal static Func<IModMeshHost>? CreateMeshHost { get; set; }
    internal static Func<IModStreamHost>? CreateStreamHost { get; set; }
    internal static Func<IModNavigationHost>? CreateNavigationHost { get; set; }
    internal static IReadOnlyList<string> GraphicsKeys { get; set; } = [];
}

/// <summary>
/// No-op graphics override store used in headless server hosting.
/// </summary>
sealed class EmptyGraphicsOverrideStore : IGraphicsOverrideStore
{
    public IReadOnlyList<string> Keys => ModRenderingBridge.GraphicsKeys;
    public float? Player(string setting) => null;
    public bool Set(string modId, string setting, float value) => false;
    public bool Release(string modId, string setting) => false;
    public void Drop(string modId) { }
}

/// <summary>
/// No-op moving mesh host used in headless server hosting.
/// </summary>
sealed class EmptyModMeshHost : IModMeshHost
{
    public void Draw(string key, IReadOnlyList<ModMesh> meshes, Vector3? tint, Meitou.Simulation.Carriers.CarrierId? carrier = null) { }
    public bool DrawBuilding(string key, string record, Matrix4x4 transform, string? turret, Meitou.Simulation.Carriers.CarrierId? carrier = null) => false;
    public void EndFrame() { }
    public string? GroundEffectAt(Vector3 at) => null;
}

/// <summary>
/// No-op sample stream host used in headless server hosting.
/// </summary>
sealed class EmptyModStreamHost : IModStreamHost
{
    public ModStream? Play(ISampleStream stream, int rate, Vector3 at, float volumeDb, float reach) => null;
    public void Move(ModStream stream, Vector3 at) { }
    public void Stop(ModStream stream, float seconds) { }
    public float HeardDistanceSquared(Vector3 at) => float.PositiveInfinity;
    public void Reset() { }
}

/// <summary>
/// No-op navigation shape host used in headless server hosting.
/// </summary>
sealed class EmptyModNavigationHost : IModNavigationHost
{
    public int Generation => 0;
    public bool Set(NavRuntimeShape shape) => false;
    public void Remove(string key) { }
    public void Forget() { }
}
