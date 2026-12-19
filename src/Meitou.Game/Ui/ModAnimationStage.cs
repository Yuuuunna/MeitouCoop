using System.Diagnostics;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Rendering.Characters;
using Meitou.Game.Rendering.Frame;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Game.Ui;

/// <summary>
/// Runs one mod window's animation preview on a render-only double, using the same stage as the character editor.
/// </summary>
sealed class ModAnimationStage(PlayerInterface player)
{
    /// <summary>
    /// The interface image, shared by the one open preview; the stage renders bottom up.
    /// </summary>
    const string Texture = "meitou:mod-animation-stage";

    /// <summary>
    /// The picture's native image properties, shared by every mod window that shows the stage.
    /// </summary>
    static readonly IReadOnlyDictionary<string, string> ImageProperties =
        new Dictionary<string, string> { ["ImageTexture"] = Texture, ["ImageFlipV"] = "true" };

    /// <summary>
    /// The preview double's key, distinct from world characters, record portraits and the editor.
    /// </summary>
    const long Key = long.MinValue + 1;

    /// <summary>
    /// The current window's widget and technique, immutable until another preview is requested.
    /// </summary>
    sealed record Request(string Screen, string Image, CharacterSnapshot Actor, string Technique);

    /// <summary>
    /// The requested preview, even while the rig is loading.
    /// </summary>
    Request? _request;

    /// <summary>
    /// The current technique's elapsed real time and length on the displayed rig.
    /// </summary>
    long _started;

    /// <summary>
    /// Zero while the rig loads, negative if the clip is not on it.
    /// </summary>
    float _length;

    /// <summary>
    /// Normalised pose held by a mod, or -1 during playback.
    /// </summary>
    float _position = -1;

    /// <summary>
    /// Scrubs an existing preview without rebuilding the double or touching the simulation.
    /// </summary>
    internal float Seek(string screen, float position)
    {
        if (_request?.Screen != screen || !float.IsFinite(position)) return 0;
        if (position < 0 && _position >= 0)
            _started = Stopwatch.GetTimestamp() - (long)(_length * _position * Stopwatch.Frequency);
        _position = Math.Clamp(position, -1, 1);
        return Math.Max(0, _length);
    }

    /// <summary>
    /// The technique's pose name, resolved once when the renderer is ready.
    /// </summary>
    string? _animation;

    /// <summary>
    /// Requests playback in a registered image of an open window.
    /// </summary>
    internal bool Start(string screen, string image, CharacterId actor, string technique)
    {
        var window = player.ModObjects?.WindowOf(screen);
        if (!player.ModWindows.IsOpen(screen) || actor.IsNone || string.IsNullOrEmpty(technique)) return false;
        if (window is null || !window.Layout.Widgets.Any(w => w.Name == image && w.Type == "ImageBox")) return false;

        var snapshot = player.Session.CurrentSnapshot.Characters.FirstOrDefault(c => c.Id == actor);
        if (snapshot?.Appearance is null) return false;

        _position = -1;
        _request = new(screen, image, snapshot, technique);
        _animation = null;
        _length = 0;
        return true;
    }

    /// <summary>
    /// Clears playback only if it belongs to this window.
    /// </summary>
    internal void Clear(string screen)
    {
        if (_request?.Screen == screen) _request = null;
    }

    /// <summary>
    /// The active preview's state as reported to a mod window.
    /// </summary>
    internal ModAnimationState State(string screen)
    {
        if (_request?.Screen != screen || !player.ModWindows.IsOpen(screen)) return ModAnimationState.Closed;

        return _length switch
        {
            > 0 => ModAnimationState.Playing,
            < 0 => ModAnimationState.Missing,
            _ => ModAnimationState.Loading,
        };
    }

    /// <summary>
    /// Binds the stage picture after the mod's own bindings, only when the technique is actually playing.
    /// </summary>
    internal void Bind(string screen, UiBindings bindings)
    {
        if (State(screen) != ModAnimationState.Playing) return;

        bindings.Properties[_request!.Image] = ImageProperties;
    }

    /// <summary>
    /// Adds the invisible double to the renderer's frame list; the world instance and its animation are untouched.
    /// </summary>
    internal void Add(GameHost host, CharacterDrawList list)
    {
        if (_request is not { } request || player.CharacterEditor.EditorOpen || !player.ModWindows.IsOpen(request.Screen)) return;
        if (host.ActiveCharacters is not { } renderer || _length < 0) return;

        if (_animation is null && !Resolve(host, request.Technique)) return;

        float time = _length == 0 ? 0 : (float)(Stopwatch.GetElapsedTime(_started).TotalSeconds % _length);
        if (_position >= 0) time = _length * Math.Min(_position, .999f);
        var actor = request.Actor;
        list.Add(new CharacterInstance(Key, actor.Appearance!, Vector3.Zero, 0, [new(_animation!, time, 1)])
        {
            Hidden = true, FullRatePresentation = true, FullRateAnimation = true, WeaponDrawn = true, Build = actor.Build,
        });
        renderer.StageRequest = new(Key, 240, 240, 0.70f, 0.12f, 47, false, 0.65f, 0);
    }

    /// <summary>
    /// Resolves the string id in the active animation library before first posing the double.
    /// </summary>
    bool Resolve(GameHost host, string technique)
    {
        var library = host.AnimationLibrary;
        if (library is null) return false;
        int index = library.IndexOfTechnique(technique);
        if (index < 0)
        {
            _length = -1;
            return false;
        }

        _animation = library.Definitions[index].Name;
        return true;
    }

    /// <summary>
    /// Draws the posed double into the stage after the shared world pass, on either graphics backend.
    /// </summary>
    internal void Draw(CharacterRenderer? renderer)
    {
        if (_animation is not { } animation || renderer?.StageRequest is not { Key: Key }) return;

        if (_length == 0 && renderer.StageAnimationLength(Key, animation) is { } seconds)
        {
            _length = seconds;
            _started = Stopwatch.GetTimestamp();
        }
        if (_length > 0)
        {
            renderer.StageCasters = null;
            renderer.DrawStage();
            renderer.ResolveStage();
            if (renderer.StageTexture is { } stage) player.SetUiTexture(Texture, stage.Texture, stage.Sampled);
        }
        renderer.StageRequest = null;
    }
}
