using Meitou.Data.Characters;

namespace Meitou.Modding;

/// <summary>
/// A character part a code mod's character surface hook is asked about (<see cref="CharacterSurface.Mark"/>).
/// </summary>
public readonly record struct CharacterSurfaceAsk(CharacterAppearance Look, CharacterPart Part, string MeshPath);

/// <summary>
/// A mod's hook in the characters' colour program (docs/modding.md "Character surface hooks"), declared by <c>characterSurface</c> in its
/// <c>meitou.json</c> and handed out by <see cref="ModContext.CharacterSurface"/>: which parts the hook's <c>hookSurface</c> runs on.
/// </summary>
public sealed class CharacterSurface
{
    readonly ICharacterSurfaceHandle _hook;

    internal CharacterSurface(ICharacterSurfaceHandle hook) => _hook = hook;

    /// <summary>
    /// Runs the hook on every part <paramref name="applies"/> accepts, asked when a part's material is made (a look built or rebuilt); with
    /// <paramref name="overlay"/> those parts are overlays: drawn after the scene's opaque passes, blended over what lies under them by the
    /// hook's <c>alpha</c>, and casting no shadow and writing no depth. Marks of several calls and mods are asked in registration order, the
    /// first that accepts a part wins. Quick, no world state, the same answer for the same part: it may run on a worker thread. A throw skips
    /// that mark for that part and is logged.
    /// </summary>
    public void Mark(Func<CharacterSurfaceAsk, bool> applies, bool overlay = false)
    {
        ArgumentNullException.ThrowIfNull(applies);
        _hook.Mark(applies, overlay);
    }
}
