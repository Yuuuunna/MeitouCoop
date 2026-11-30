using System.Numerics;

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
/// Hooks wired by the game client so headless server modding does not depend on rendering types.
/// </summary>
internal static class ModRenderingBridge
{
    internal static Func<string, ILightingHookHandle?>? FindLightingHook { get; set; }
    internal static Action<string, bool>? SwitchLightingHook { get; set; }
    internal static Func<string, ICharacterSurfaceHandle?>? FindCharacterSurface { get; set; }
    internal static Action<string>? UnmarkCharacterSurface { get; set; }
    internal static Func<IGraphicsOverrideStore>? CreateGraphicsOverrides { get; set; }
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
