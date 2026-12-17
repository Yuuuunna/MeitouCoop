using Meitou.Game.Effects;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Replication;

namespace Meitou.Game.Host.Replica;

/// <summary>
/// Reconciles authority <see cref="World.ModVisuals"/> onto a <see cref="ReplicaSession"/> client: drains one-shot particle bursts from
/// <see cref="EventStreams.Notices"/> and synchronizes retained kept effects, ribbon trails, glows/tints, and audio modulations from
/// <see cref="WorldSnapshot"/> into <see cref="ModEffects"/>, <see cref="ModTrails"/>, <see cref="ModGlows"/>, and <see cref="ModAudioModulations"/>
/// on the host thread, even when the client has no local C# code mods loaded.
/// </summary>
sealed class ReplicaModVisuals
{
    /// <summary>
    /// Prefix applied to server-replicated modulation keys so they compose cleanly with any client-local visual mods without colliding.
    /// </summary>
    const string ServerOwnerPrefix = "server:";

    /// <summary>
    /// Active kept effects mirrored from the server (<c>Id -> (Owner, Effect, AnchorKey)</c>).
    /// </summary>
    readonly Dictionary<long, (string Owner, string Effect, EffectAnchor Key)> _keptEffects = [];

    /// <summary>
    /// Active trails mirrored from the server (<c>Id -> (Owner, AnchorKey)</c>).
    /// </summary>
    readonly Dictionary<long, (string Owner, EffectAnchor Key)> _trails = [];

    /// <summary>
    /// Active glows/tints mirrored from the server (<c>Target -> (Id, Owner)</c>).
    /// </summary>
    readonly Dictionary<GlowTarget, (long Id, string Owner)> _glows = [];

    /// <summary>
    /// Active audio modulation owners mirrored from the server.
    /// </summary>
    readonly HashSet<string> _audioOwners = new(StringComparer.Ordinal);

    /// <summary>
    /// Session epoch currently subscribed and mirrored.
    /// </summary>
    long _epoch = -1;

    /// <summary>
    /// Last snapshot tick applied for retained visuals.
    /// </summary>
    long _lastTick = long.MinValue;

    /// <summary>
    /// Resets all tracked authority state when leaving a server or switching worlds.
    /// </summary>
    public void Reset(ModAudioModulations? audio = null)
    {
        if (audio is not null)
        {
            foreach (string owner in _audioOwners) audio.Drop(ServerOwnerPrefix + owner);
        }

        _keptEffects.Clear();
        _trails.Clear();
        _glows.Clear();
        _audioOwners.Clear();
        _epoch = -1;
        _lastTick = long.MinValue;
    }

    /// <summary>
    /// Advances server-replicated mod visuals and audio modulations for the current frame on the host thread.
    /// </summary>
    public void Update(
        ReplicaSession session,
        ModEffects effects,
        ModTrails trails,
        ModGlows glows,
        ModAudioModulations audio)
    {
        if (_epoch != session.Epoch)
        {
            Reset(audio);
            _epoch = session.Epoch;
            if (session.Events is ReplicaSessionEvents rev) { while (rev.TryTakeModVisual(out _)) { } }
        }

        var snapshot = session.CurrentSnapshot;
        double now = session.Clock.GameSeconds;

        // 1. Drain one-shot bursts released at ShownTick from WorldEvents.
        while (session.Events is ReplicaSessionEvents rev && rev.TryTakeModVisual(out var burst))
        {
            float duration = (float)Math.Clamp(burst.ExpiresAt - burst.StartedAt, 0.05, ModEffects.MaxSeconds);
            effects.Play(ServerOwnerPrefix + burst.Owner, burst.Effect, burst.Anchor, burst.Tint, duration);
        }

        if (snapshot.Tick == _lastTick) return;
        _lastTick = snapshot.Tick;

        SyncKeptEffects(snapshot.ModEffects, now, effects);
        SyncTrails(snapshot.ModTrails, now, trails);
        SyncGlows(snapshot.ModGlows, now, glows);
        SyncAudio(snapshot.ModAudio, audio);
    }

    void SyncKeptEffects(IReadOnlyList<ModEffectView> serverEffects, double now, ModEffects effects)
    {
        if (serverEffects.Count == 0 && _keptEffects.Count == 0) return;

        var seen = new HashSet<long>();
        foreach (var view in serverEffects)
        {
            double remaining = view.ExpiresAt - now;
            string owner = ServerOwnerPrefix + view.Owner;
            if (remaining <= 0)
            {
                if (_keptEffects.Remove(view.Id, out var old)) effects.Stop(old.Owner, old.Effect, old.Key);
                continue;
            }

            seen.Add(view.Id);
            float seconds = (float)Math.Clamp(remaining, 0.05, ModEffects.MaxSeconds);
            effects.Keep(owner, view.Effect, view.Anchor, view.Tint, seconds);
            _keptEffects[view.Id] = (owner, view.Effect, view.Anchor.Key);
        }

        if (_keptEffects.Count == seen.Count) return;

        foreach (long id in _keptEffects.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            var old = _keptEffects[id];
            _keptEffects.Remove(id);
            effects.Stop(old.Owner, old.Effect, old.Key);
        }
    }

    void SyncTrails(IReadOnlyList<ModTrailView> serverTrails, double now, ModTrails trails)
    {
        if (serverTrails.Count == 0 && _trails.Count == 0) return;

        var seen = new HashSet<long>();
        foreach (var view in serverTrails)
        {
            double remaining = view.ExpiresAt - now;
            string owner = ServerOwnerPrefix + view.Owner;
            if (remaining <= 0)
            {
                if (_trails.Remove(view.Id, out var old)) trails.Stop(old.Owner, old.Key);
                continue;
            }

            seen.Add(view.Id);
            float seconds = (float)Math.Clamp(remaining, 0.05, ModTrails.MaxSeconds);
            trails.Keep(owner, view.Anchor, view.Style, seconds);
            _trails[view.Id] = (owner, view.Anchor.Key);
        }

        if (_trails.Count == seen.Count) return;

        foreach (long id in _trails.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            var old = _trails[id];
            _trails.Remove(id);
            trails.Stop(old.Owner, old.Key);
        }
    }

    void SyncGlows(IReadOnlyList<ModGlowView> serverGlows, double now, ModGlows glows)
    {
        if (serverGlows.Count == 0 && _glows.Count == 0) return;

        var seen = new HashSet<GlowTarget>();
        foreach (var view in serverGlows)
        {
            double remaining = view.ExpiresAt - now;
            string owner = ServerOwnerPrefix + view.Owner;
            if (remaining <= 0)
            {
                if (_glows.Remove(view.Target, out var old)) glows.Stop(old.Owner, view.Target);
                continue;
            }

            seen.Add(view.Target);
            float seconds = (float)Math.Clamp(remaining, 0.05, ModGlows.MaxSeconds);
            if (view.Mode == GlowMode.Tint)
                glows.Tint(owner, view.Target, view.Colour, seconds, Math.Clamp(view.Strength, 0f, 1f), view.ThroughWalls);
            else
                glows.Start(owner, view.Target, view.Colour, seconds, view.Strength);
            _glows[view.Target] = (view.Id, owner);
        }

        if (_glows.Count == seen.Count) return;

        foreach (var target in _glows.Keys.Where(t => !seen.Contains(t)).ToArray())
        {
            var old = _glows[target];
            _glows.Remove(target);
            glows.Stop(old.Owner, target);
        }
    }

    void SyncAudio(IReadOnlyList<ModAudioView> serverAudio, ModAudioModulations audio)
    {
        if (serverAudio.Count == 0 && _audioOwners.Count == 0) return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var view in serverAudio)
        {
            if (view.Modulation.IsIdentity)
            {
                if (_audioOwners.Remove(view.Owner)) audio.Drop(ServerOwnerPrefix + view.Owner);
                continue;
            }

            seen.Add(view.Owner);
            _audioOwners.Add(view.Owner);
            audio.Set(ServerOwnerPrefix + view.Owner, view.Modulation);
        }

        if (_audioOwners.Count == seen.Count) return;

        foreach (string owner in _audioOwners.Where(o => !seen.Contains(o)).ToArray())
        {
            _audioOwners.Remove(owner);
            audio.Drop(ServerOwnerPrefix + owner);
        }
    }
}
