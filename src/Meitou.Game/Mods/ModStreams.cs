using System.Numerics;
using Meitou.Game.Audio;

namespace Meitou.Modding;

/// <summary>
/// A sound a code mod makes as it plays (<see cref="ModStreams.Play"/>): its handle for <see cref="ModStreams.Move"/> and
/// <see cref="ModStreams.Stop"/>.
/// </summary>
public sealed class ModStream
{
    /// <summary>
    /// Its sound object.
    /// </summary>
    internal ulong Object { get; init; }
    /// <summary>
    /// Its playback, which stops it.
    /// </summary>
    internal uint Playing { get; init; }
    /// <summary>
    /// The audio system instance it plays on.
    /// </summary>
    internal object? Audio { get; init; }

    /// <summary>
    /// Whether it still plays: false once stopped, and after the main menu or another world (the host stops every mod's sounds there).
    /// </summary>
    public bool Alive { get; internal set; } = true;
}

/// <summary>
/// A code mod's generated sounds (docs/modding.md "Generated sounds"; Meitou's): <see cref="ModContext.Streams"/>. A stream
/// (<see cref="ISampleStream"/>, mono) plays on a sound object of its own at a world point through the SFX bus, heard to its reach, until stopped;
/// host thread (the mod's frame).
/// </summary>
public sealed class ModStreams
{
    /// <summary>
    /// The host's streams of every mod.
    /// </summary>
    readonly IModStreamHost _host;

    /// <summary>
    /// The facade over <paramref name="host"/>.
    /// </summary>
    internal ModStreams(IModStreamHost host) => _host = host;

    /// <summary>
    /// Plays <paramref name="stream"/> (mono at <paramref name="rate"/> samples a second) at <paramref name="at"/>, <paramref name="volumeDb"/>
    /// louder or softer, heard to <paramref name="reach"/> units (full at the point, falling linearly to silence there, times the Sound range
    /// setting); null without audio.
    /// </summary>
    public ModStream? Play(ISampleStream stream, int rate, Vector3 at, float volumeDb, float reach)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return _host.Play(stream, rate, at, volumeDb, reach);
    }

    /// <summary>
    /// Moves a playing stream to <paramref name="at"/>.
    /// </summary>
    public void Move(ModStream stream, Vector3 at) => _host.Move(stream, at);

    /// <summary>
    /// Stops a stream, fading out over <paramref name="seconds"/>.
    /// </summary>
    public void Stop(ModStream stream, float seconds = 0.4f) => _host.Stop(stream, seconds);

    /// <summary>
    /// How far <paramref name="at"/> is from the ears, squared, in the Sound range setting's units (a reach of r is heard while this is under
    /// r²); infinity without audio.
    /// </summary>
    public float HeardDistanceSquared(Vector3 at) => _host.HeardDistanceSquared(at);
}
