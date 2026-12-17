using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Modding;

namespace Meitou.Simulation;

/// <summary>
/// A server-owned particle effect request. Times are simulation seconds, identity is stable across renewals, and particle pools stay on the client.
/// </summary>
public sealed record ModEffectView(
    long Id,
    string Owner,
    string Effect,
    string System,
    EffectAnchor Anchor,
    Vector3? Tint,
    double StartedAt,
    double ExpiresAt,
    bool Kept);

/// <summary>
/// One target's server-owned glow or surface tint. The client derives its fade envelope from the authority's start and expiry times.
/// </summary>
public sealed record ModGlowView(
    long Id,
    string Owner,
    GlowTarget Target,
    Vector3 Colour,
    float Strength,
    double StartedAt,
    double ExpiresAt,
    GlowMode Mode = GlowMode.Light,
    bool ThroughWalls = false);

/// <summary>
/// A server-owned ribbon trail request; recipients sample their current drawn anchor locally without sending historical trajectory vertices.
/// </summary>
public sealed record ModTrailView(
    long Id,
    string Owner,
    EffectAnchor Anchor,
    TrailStyle Style,
    double StartedAt,
    double ExpiresAt);

/// <summary>
/// One authority code mod's audio modulation controls; an identity reading clears its contribution on replicas.
/// </summary>
public sealed record ModAudioView(long Id, string Owner, AudioModulation Modulation);

/// <summary>
/// Immutable snapshot of retained authority mod visuals (<see cref="ModEffectView"/> with <c>Kept = true</c>, <see cref="ModGlowView"/>,
/// <see cref="ModTrailView"/>, and <see cref="ModAudioView"/>). One-shot bursts (<c>Kept = false</c>) travel through <c>WorldEvents</c> so idle or
/// unchanged ticks send 0 bits.
/// </summary>
public sealed record ModVisualSnapshot(IReadOnlyList<ModEffectView> Effects, IReadOnlyList<ModGlowView> Glows)
{
    /// <summary>
    /// Shared empty visual snapshot when no retained authority visuals are active.
    /// </summary>
    public static readonly ModVisualSnapshot Empty = new([], []);

    /// <summary>
    /// Retained ribbon trail requests sampled on each recipient.
    /// </summary>
    public IReadOnlyList<ModTrailView> Trails { get; init; } = [];

    /// <summary>
    /// Active authority audio modulations.
    /// </summary>
    public IReadOnlyList<ModAudioView> Audio { get; init; } = [];
}

/// <summary>
/// Authoritative code-mod visual and audio-modulation state (<see cref="World.ModVisuals"/>). One-shot particle bursts (<c>kept: false</c>) queue
/// into <see cref="TryDequeueBurst"/> for positional <c>WorldEvents</c> fan-out to interested <c>ReplicaSession</c> clients, while ongoing kept
/// effects, ribbon trails, glows/tints, and audio modulations replicate as zero-idle-bit element lists on <see cref="WorldSnapshot"/>.
/// </summary>
public sealed class ModVisuals
{
    #region State

    /// <summary>
    /// Grace window after expiry so stop/fade transitions reach every connected seat cleanly before removal.
    /// </summary>
    const double RetentionSeconds = 1.5;

    /// <summary>
    /// Maximum requested duration per effect, glow, or trail call (matching upstream mod visual limits).
    /// </summary>
    const float MaxSeconds = 30f;

    /// <summary>
    /// Upstream glow fade-in and fade-out envelope duration in seconds.
    /// </summary>
    const float FadeSeconds = 0.25f;

    /// <summary>
    /// Synchronizes server mod requests across tick and host callbacks.
    /// </summary>
    readonly Lock _gate = new();

    /// <summary>
    /// Queue of one-shot (<c>kept: false</c>) particle bursts drained by <c>WorldEventCollector</c> into <c>ModVisualWorldEvent</c>s.
    /// </summary>
    readonly ConcurrentQueue<ModEffectView> _bursts = new();

    /// <summary>
    /// Retained (<c>kept: true</c>) effects keyed by stable authority sequence id.
    /// </summary>
    readonly Dictionary<long, ModEffectView> _effects = [];

    /// <summary>
    /// Renewal lookup for kept effects (<c>(Owner, Effect, Anchor.Key)</c> -> <c>Id</c>).
    /// </summary>
    readonly Dictionary<(string Owner, string Effect, EffectAnchor Anchor), long> _kept = [];

    /// <summary>
    /// Active glows/tints keyed by target.
    /// </summary>
    readonly Dictionary<GlowTarget, ModGlowView> _glows = [];

    /// <summary>
    /// Active ribbon trails keyed by owner and scale-independent anchor.
    /// </summary>
    readonly Dictionary<(string Owner, EffectAnchor Anchor), ModTrailView> _trails = [];

    /// <summary>
    /// Active audio modulations keyed by owner mod id.
    /// </summary>
    readonly Dictionary<string, ModAudioView> _audio = new(StringComparer.Ordinal);

    /// <summary>
    /// Monotonic authority visual sequence id.
    /// </summary>
    long _sequence;

    /// <summary>
    /// Last observed simulation time in seconds, used to clear visuals on save reload / clock rollback.
    /// </summary>
    double _lastTime;

    /// <summary>
    /// Earliest scheduled cleanup time across retained visuals.
    /// </summary>
    double _nextExpiry = double.PositiveInfinity;

    /// <summary>
    /// Cached immutable snapshot reused across ticks while nothing starts, renews, stops, or expires.
    /// </summary>
    ModVisualSnapshot? _published;

    #endregion

    #region Effects

    /// <summary>
    /// Emits a one-shot particle burst (<paramref name="kept"/> = false, delivered via <c>WorldEvents</c>) or starts/renews a retained effect
    /// (<paramref name="kept"/> = true, replicated in <see cref="WorldSnapshot.ModEffects"/>).
    /// </summary>
    public bool Play(World world, string owner, string effect, string system, in EffectAnchor anchor, Vector3? tint, float seconds, bool kept)
    {
        if (!ValidText(owner, 256) || !ValidText(effect, 4096) || !ValidText(system, 4096) || !ValidAnchor(anchor)
            || !ValidDuration(seconds) || tint is { } colour && !ValidColour(colour))
        {
            return false;
        }

        if (anchor.Kind is EffectAnchorKind.Bone or EffectAnchorKind.Weapon && !world.Characters.IsAlive(anchor.Character))
            return false;

        lock (_gate)
        {
            double now = Advance(world);
            if (!kept)
            {
                long burstId = checked(++_sequence);
                var burst = new ModEffectView(burstId, owner, effect, system, anchor, tint, now, now + seconds, false);
                if (world.EventCollector is not null) _bursts.Enqueue(burst);
                return true;
            }

            var key = (owner, effect, anchor.Key);
            if (_kept.TryGetValue(key, out long oldId) && _effects.TryGetValue(oldId, out var old) && old.ExpiresAt > now)
            {
                _effects[oldId] = old with { Tint = tint, Anchor = anchor, ExpiresAt = now + seconds };
            }
            else
            {
                long id = checked(++_sequence);
                _effects[id] = new ModEffectView(id, owner, effect, system, anchor, tint, now, now + seconds, true);
                _kept[key] = id;
            }

            _nextExpiry = Math.Min(_nextExpiry, now + seconds + RetentionSeconds);
            _published = null;
            return true;
        }
    }

    /// <summary>
    /// Stops a retained (<c>kept: true</c>) effect so replicas stop its emitters immediately.
    /// </summary>
    public bool StopEffect(World world, string owner, string effect, in EffectAnchor anchor)
    {
        lock (_gate)
        {
            double now = Advance(world);
            if (!_kept.Remove((owner, effect, anchor.Key), out long id) || !_effects.TryGetValue(id, out var previous))
                return false;

            _effects[id] = previous with { ExpiresAt = Math.Min(previous.ExpiresAt, now) };
            _nextExpiry = Math.Min(_nextExpiry, now + RetentionSeconds);
            _published = null;
            return true;
        }
    }

    /// <summary>
    /// Dequeues the next one-shot particle burst for <c>WorldEventCollector</c>.
    /// </summary>
    internal bool TryDequeueBurst(out ModEffectView burst) => _bursts.TryDequeue(out burst!);

    #endregion

    #region Glows & Tints

    /// <summary>
    /// Sets or renews a character/weapon/slot glow or surface tint on the authority world.
    /// </summary>
    public bool Glow(
        World world,
        string owner,
        in GlowTarget target,
        Vector3 colour,
        float seconds,
        float strength,
        GlowMode mode = GlowMode.Light,
        bool throughWalls = false)
    {
        if (!ValidText(owner, 256) || !ValidTarget(target) || !world.Characters.IsAlive(target.On) || !ValidColour(colour)
            || !ValidDuration(seconds) || !ValidGlow(mode, target, colour, strength, throughWalls))
        {
            return false;
        }

        lock (_gate)
        {
            double now = Advance(world);
            bool replaces = _glows.TryGetValue(target, out var old);
            double shown = replaces ? FadeSeconds * Envelope(old!, now) : 0;
            long id = replaces ? old!.Id : checked(++_sequence);
            _glows[target] = new ModGlowView(id, owner, target, colour, strength, now - shown, now + seconds, mode, throughWalls);
            _nextExpiry = Math.Min(_nextExpiry, now + seconds + RetentionSeconds);
            _published = null;
            return true;
        }
    }

    /// <summary>
    /// Fades out the requesting mod's glow or tint on <paramref name="target"/>.
    /// </summary>
    public bool StopGlow(World world, string owner, in GlowTarget target)
    {
        lock (_gate)
        {
            double now = Advance(world);
            if (!_glows.TryGetValue(target, out var previous) || previous.Owner != owner || previous.ExpiresAt <= now)
                return false;

            double fadeEnd = Math.Min(previous.ExpiresAt, now + FadeSeconds * Envelope(previous, now));
            _glows[target] = previous with { ExpiresAt = fadeEnd };
            _nextExpiry = Math.Min(_nextExpiry, fadeEnd + RetentionSeconds);
            _published = null;
            return true;
        }
    }

    /// <summary>
    /// Current 0..1 fade envelope of <paramref name="glow"/> at simulation time <paramref name="now"/>.
    /// </summary>
    static double Envelope(ModGlowView glow, double now) =>
        Math.Clamp(Math.Min(now - glow.StartedAt, glow.ExpiresAt - now) / FadeSeconds, 0, 1);

    #endregion

    #region Trails & Audio Modulation

    /// <summary>
    /// Starts or renews a ribbon trail on <paramref name="anchor"/>.
    /// </summary>
    public bool KeepTrail(World world, string owner, in EffectAnchor anchor, TrailStyle style, float seconds)
    {
        if (!ValidText(owner, 256) || !ValidAnchor(anchor) || !ValidTrail(style) || !ValidDuration(seconds)) return false;
        if (anchor.Kind is EffectAnchorKind.Bone or EffectAnchorKind.Weapon && !world.Characters.IsAlive(anchor.Character)) return false;

        lock (_gate)
        {
            double now = Advance(world);
            var key = (owner, anchor.Key);
            bool renew = _trails.TryGetValue(key, out var old) && old.ExpiresAt + old.Style.Seconds > now;
            long id = renew ? old!.Id : checked(++_sequence);
            _trails[key] = new ModTrailView(id, owner, anchor, style, renew ? old!.StartedAt : now, now + seconds);
            _nextExpiry = Math.Min(_nextExpiry, now + seconds + Math.Max(RetentionSeconds, style.Seconds));
            _published = null;
            return true;
        }
    }

    /// <summary>
    /// Stops a ribbon trail from emitting new samples while allowing its existing tail to fade on clients.
    /// </summary>
    public bool StopTrail(World world, string owner, in EffectAnchor anchor)
    {
        lock (_gate)
        {
            double now = Advance(world);
            var key = (owner, anchor.Key);
            if (!_trails.TryGetValue(key, out var old) || old.ExpiresAt <= now) return false;

            _trails[key] = old with { ExpiresAt = now };
            _nextExpiry = Math.Min(_nextExpiry, now + Math.Max(RetentionSeconds, old.Style.Seconds));
            _published = null;
            return true;
        }
    }

    /// <summary>
    /// Sets or clears (<see cref="AudioModulation.Identity"/>) an authority mod's audio modulation.
    /// </summary>
    public void SetAudio(World world, string owner, AudioModulation modulation)
    {
        if (!ValidText(owner, 256)) return;

        modulation = modulation.Clamped();
        lock (_gate)
        {
            Advance(world);
            if (modulation.IsIdentity)
            {
                if (_audio.Remove(owner)) _published = null;
                return;
            }

            long id = _audio.TryGetValue(owner, out var old) ? old.Id : checked(++_sequence);
            var next = new ModAudioView(id, owner, modulation);
            if (old == next) return;

            _audio[owner] = next;
            _published = null;
        }
    }

    #endregion

    #region Capture & Lifecycle

    /// <summary>
    /// Captures the immutable retained visuals snapshot for <paramref name="world"/>, returning the cached instance when unchanged so delta frames
    /// spend 0 bits.
    /// </summary>
    public ModVisualSnapshot Capture(World world)
    {
        lock (_gate)
        {
            Advance(world);
            return _published ??= _effects.Count == 0 && _glows.Count == 0 && _trails.Count == 0 && _audio.Count == 0
                ? ModVisualSnapshot.Empty
                : new ModVisualSnapshot(
                    [.. _effects.Values.OrderBy(static e => e.Id)],
                    [.. _glows.Values.OrderBy(static g => g.Id)])
                {
                    Trails = [.. _trails.Values.OrderBy(static t => t.Id)],
                    Audio = [.. _audio.Values.OrderBy(static a => a.Id)],
                };
        }
    }

    /// <summary>
    /// Removes all retained visuals and audio modulations owned by <paramref name="owner"/>.
    /// </summary>
    public void RemoveOwner(string owner)
    {
        lock (_gate)
        {
            foreach (var effect in _effects.Values.Where(e => e.Owner == owner).ToArray()) RemoveEffectLocked(effect);
            foreach (var glow in _glows.Values.Where(g => g.Owner == owner).ToArray()) _glows.Remove(glow.Target);
            foreach (var key in _trails.Keys.Where(k => k.Owner == owner).ToArray()) _trails.Remove(key);
            _audio.Remove(owner);
            _published = null;
        }
    }

    /// <summary>
    /// Advances the retention clock and prunes expired kept effects, glows, and trails.
    /// </summary>
    double Advance(World world)
    {
        double now = world.Tick * (double)world.TickSeconds;
        if (now < _lastTime)
        {
            _effects.Clear();
            _kept.Clear();
            _glows.Clear();
            _trails.Clear();
            _audio.Clear();
            while (_bursts.TryDequeue(out _)) { }
            _nextExpiry = double.PositiveInfinity;
            _published = null;
        }

        _lastTime = now;
        if (now < _nextExpiry) return now;

        foreach (var effect in _effects.Values.Where(e => now >= e.ExpiresAt + RetentionSeconds).ToArray())
            RemoveEffectLocked(effect);

        foreach (var glow in _glows.Values.Where(g => now >= g.ExpiresAt + RetentionSeconds).ToArray())
        {
            _glows.Remove(glow.Target);
            _published = null;
        }

        foreach (var key in _trails
            .Where(p => now >= p.Value.ExpiresAt + Math.Max(RetentionSeconds, p.Value.Style.Seconds))
            .Select(static p => p.Key)
            .ToArray())
        {
            _trails.Remove(key);
            _published = null;
        }

        _nextExpiry = double.PositiveInfinity;
        foreach (var trail in _trails.Values) _nextExpiry = Math.Min(_nextExpiry, trail.ExpiresAt + Math.Max(RetentionSeconds, trail.Style.Seconds));
        foreach (var effect in _effects.Values) _nextExpiry = Math.Min(_nextExpiry, effect.ExpiresAt + RetentionSeconds);
        foreach (var glow in _glows.Values) _nextExpiry = Math.Min(_nextExpiry, glow.ExpiresAt + RetentionSeconds);
        return now;
    }

    /// <summary>
    /// Removes an expired kept effect and its renewal mapping if still owned by it.
    /// </summary>
    void RemoveEffectLocked(ModEffectView effect)
    {
        _effects.Remove(effect.Id);
        var key = (effect.Owner, effect.Effect, effect.Anchor.Key);
        if (effect.Kept && _kept.GetValueOrDefault(key) == effect.Id) _kept.Remove(key);
        _published = null;
    }

    #endregion

    #region Validation & World Position Resolution

    /// <summary>
    /// Resolves an approximate world position for <paramref name="anchor"/> on the authority <paramref name="world"/> so positional world events
    /// (<c>ModVisualWorldEvent</c> and anchored <c>PostSound</c>) are culled to interested 3x3 zone viewers; returns null when non-positional or
    /// when the referenced entity is absent.
    /// </summary>
    internal static Vector3? TryResolveWorldPosition(World world, in EffectAnchor anchor)
    {
        switch (anchor.Kind)
        {
            case EffectAnchorKind.Point:
            case EffectAnchorKind.Tracked:
                return anchor.Offset;
            case EffectAnchorKind.Bone:
            case EffectAnchorKind.Weapon:
                return world.Characters.IsAlive(anchor.Character)
                    ? world.Characters.Previous[anchor.Character.Slot].Position
                    : null;
            case EffectAnchorKind.Building:
                if (anchor.Name is { } id)
                {
                    if (world.Buildings.Find(id) is { } site) return site.Position;
                    foreach (var nest in world.NestBuildings.Published())
                    {
                        if (nest.Id == id) return nest.Position;
                    }
                }
                return null;
            case EffectAnchorKind.Projectile:
                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Checks bounded anchor invariants before accepting a visual or anchored sound request.
    /// </summary>
    public static bool ValidAnchor(in EffectAnchor anchor) =>
        Enum.IsDefined(anchor.Kind)
        && Finite(anchor.Offset)
        && (anchor.Turn is not { } turn || (Finite(turn) && turn.LengthSquared() > 1e-8f))
        && (anchor.Stretch is not { } stretch || stretch is > 0 and <= 100)
        && (anchor.Size is not { } size || size is > 0 and <= 100)
        && anchor.Blade is >= 0 and <= EffectAnchor.MaxBlade
        && anchor.PulseAmount is >= 0 and < 1
        && float.IsFinite(anchor.PulseSeconds)
        && (anchor.PulseAmount == 0 || anchor.PulseSeconds is >= 0.05f and <= 60)
        && (anchor.Kind != EffectAnchorKind.Projectile || anchor.ProjectileId >= 0)
        && (anchor.Kind is not (EffectAnchorKind.Bone or EffectAnchorKind.Weapon) || !anchor.Character.IsNone)
        && (anchor.Name is null or "" || ValidText(anchor.Name, 4096))
        && (anchor.Kind is not (EffectAnchorKind.Bone or EffectAnchorKind.Building or EffectAnchorKind.Tracked) || ValidText(anchor.Name, 4096));

    /// <summary>
    /// Checks that <paramref name="target"/> names a valid character and attach slot.
    /// </summary>
    public static bool ValidTarget(in GlowTarget target) =>
        Enum.IsDefined(target.Kind) && !target.On.IsNone && (target.Kind != GlowTargetKind.Worn || Enum.IsDefined(target.Slot));

    /// <summary>
    /// Checks upstream glow/tint intensity and colour bounds.
    /// </summary>
    public static bool ValidGlow(GlowMode mode, in GlowTarget target, Vector3 colour, float strength, bool throughWalls) =>
        Enum.IsDefined(mode)
        && ValidColour(colour)
        && strength is >= 0 and <= 4
        && (mode != GlowMode.Tint || (colour.X <= 1 && colour.Y <= 1 && colour.Z <= 1 && strength <= 1))
        && (!throughWalls || (mode == GlowMode.Tint && target.Kind == GlowTargetKind.Character));

    /// <summary>
    /// Checks upstream ribbon trail style bounds.
    /// </summary>
    public static bool ValidTrail(TrailStyle? style) =>
        style is not null
        && style.Span is >= 0 and <= 1000
        && style.Width is > 0 and <= 1000
        && (style.EndWidth is not { } width || width is >= 0 and <= 1000)
        && style.Seconds is > 0 and <= 5
        && ValidColour4(style.Colour)
        && (style.EndColour is not { } end || ValidColour4(end))
        && (style.Material is null || ValidText(style.Material, 4096));

    /// <summary>
    /// Checks RGBA colour channel bounds (<c>RGB in [0, 4]</c>, <c>A in [0, 1]</c>).
    /// </summary>
    static bool ValidColour4(Vector4 colour) => ValidColour(new(colour.X, colour.Y, colour.Z)) && colour.W is >= 0 and <= 1;

    /// <summary>
    /// Checks that <paramref name="text"/> is non-empty, within <paramref name="max"/> chars, and contains no unpaired UTF-16 surrogates.
    /// </summary>
    static bool ValidText(string? text, int max)
    {
        if (text is not { Length: > 0 } || text.Length > max) return false;

        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsHighSurrogate(text[i]) || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return false;
            i++;
        }

        return true;
    }

    /// <summary>
    /// Checks that <paramref name="seconds"/> is in <c>(0, MaxSeconds]</c>.
    /// </summary>
    static bool ValidDuration(float seconds) => seconds is > 0 and <= MaxSeconds;

    /// <summary>
    /// Checks that every component of <paramref name="point"/> is finite.
    /// </summary>
    static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

    /// <summary>
    /// Checks that every component of <paramref name="turn"/> is finite.
    /// </summary>
    static bool Finite(Quaternion turn) =>
        float.IsFinite(turn.X) && float.IsFinite(turn.Y) && float.IsFinite(turn.Z) && float.IsFinite(turn.W);

    /// <summary>
    /// Checks that RGB channels lie in <c>[0, 4]</c>.
    /// </summary>
    static bool ValidColour(Vector3 colour) => colour.X is >= 0 and <= 4 && colour.Y is >= 0 and <= 4 && colour.Z is >= 0 and <= 4;

    #endregion
}
