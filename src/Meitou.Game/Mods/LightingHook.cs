namespace Meitou.Modding;

/// <summary>
/// A mod's hook in the game's lighting shaders (docs/modding.md "Lighting hooks"), declared by <c>lighting</c> in its <c>meitou.json</c> and
/// handed out by <see cref="ModContext.Lighting"/>: its switch and its parameters, which change what is drawn from the next frame with no
/// recompile. Set them from any thread.
/// </summary>
public sealed class LightingHook
{
    readonly ILightingHookHandle _hook;

    internal LightingHook(ILightingHookHandle hook) => _hook = hook;

    public IReadOnlyList<string> Params => _hook.Params;

    public bool Enabled
    {
        get => _hook.Enabled;
        set => _hook.Enabled = value;
    }

    public bool Set(string param, float value) => _hook.Set(param, value);

    public float? Get(string param) => _hook.Get(param);
}
