using Meitou.Data.Gameplay.Bodies;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using Meitou.Data.Characters;
using Meitou.Simulation.Player;
using Meitou.Simulation.Session;

namespace Meitou.Simulation;

/// <summary>
/// Transient, uncommitted streaming speech preview over a speaker's head (<see cref="World.SetSpeechPreview(CharacterId, CharacterId, string, CancellationToken, string?)"/>).
/// </summary>
/// <param name="Text">Current preview text being composed or streamed.</param>
/// <param name="Listener">Conversation partner or <see cref="CharacterId.None"/>.</param>
public readonly record struct SpeechPreview(string Text, CharacterId Listener);

/// <summary>
/// Handler callback registered by an authority code mod to receive validated <see cref="ModClientInput"/> commands from seated players.
/// </summary>
/// <param name="world">The authoritative world executing the input phase.</param>
/// <param name="seat">The authenticated player seat that sent the input (seat 0 for local single-player).</param>
/// <param name="input">The validated command stamped with the connection's seat and tick.</param>
public delegate void ModClientInputHandler(World world, PlayerSeat seat, ModClientInput input);

/// <summary>
/// Pillar C simulation bridges on <see cref="World"/>: recipient-private <see cref="ModViews"/>, authoritative <see cref="ModVisuals"/>, replicated
/// <see cref="ServerModSettings"/>, server XP multiplier overrides, transient streaming speech previews, and <see cref="ModClientInput"/> dispatch.
/// </summary>
public sealed partial class World
{
    /// <summary>
    /// Shared empty speech-preview map reused across seats and frames when no private speech previews are active.
    /// </summary>
    public static readonly IReadOnlyDictionary<CharacterId, SpeechPreview> EmptySpeechPreviews =
        new ReadOnlyDictionary<CharacterId, SpeechPreview>(new Dictionary<CharacterId, SpeechPreview>(0));

    /// <summary>
    /// Recipient-private UI/state views published by server-side mods and replicated exclusively to each target seat via <c>SeatPart</c>.
    /// </summary>
    public PlayerModViews ModViews { get; } = new();

    /// <summary>
    /// Authoritative server-side particle effects, ribbon trails, glows/tints, and audio modulations replicated to interested clients.
    /// </summary>
    public ModVisuals ModVisuals { get; } = new();

    /// <summary>
    /// Authoritative code-mod <c>ModSettings</c> groups replicated inside <see cref="WorldRules.ModSettings"/> and <c>HostAnswers</c>.
    /// </summary>
    public IReadOnlyList<ServerModSettingGroup> ServerModSettings { get; set; } = WorldRules.EmptyModSettings;

    /// <summary>
    /// Optional dedicated-server global XP multiplier applied to human-faction squad characters (<c>--squad-xp</c>, where <c>100</c> = <c>1.0f</c>).
    /// </summary>
    public float? ServerSquadXpMultiplier { get; set; }

    /// <summary>
    /// Optional dedicated-server global XP multiplier applied to non-player NPC characters (<c>--others-xp</c>, where <c>100</c> = <c>1.0f</c>).
    /// </summary>
    public float? ServerOthersXpMultiplier { get; set; }

    /// <summary>
    /// Optional dedicated-server per-skill XP multipliers applied to human-faction squad characters (<c>--squad-skill-xp</c>).
    /// </summary>
    public IReadOnlyDictionary<StatsEnumerated, float>? ServerSquadSkillXpMultipliers { get; set; }

    /// <summary>
    /// Active transient speech previews keyed by speaker.
    /// </summary>
    readonly ConcurrentDictionary<CharacterId, (SpeechPreview Preview, string? Recipient, CancellationToken Lifetime)> _speechPreviews = new();

    /// <summary>
    /// Serializes preview edits and expiry so a sweep cannot remove a concurrently updated line.
    /// </summary>
    readonly Lock _speechPreviewGate = new();

    /// <summary>
    /// Any externally visible change to a speech preview, including public lines. The paused pump observes it without scanning all seats.
    /// </summary>
    long _speechPreviewRevision;

    /// <summary>
    /// The current speech publication revision, accessible to the paused pump.
    /// </summary>
    long SpeechPreviewRevision => Volatile.Read(ref _speechPreviewRevision);

    /// <summary>
    /// Registered <see cref="ModClientInput"/> callbacks keyed by ordinal <c>ModId</c>.
    /// </summary>
    readonly ConcurrentDictionary<string, List<ModClientInputHandler>> _clientInputHandlers = new(StringComparer.Ordinal);

    /// <summary>
    /// Guards mutations to per-mod handler lists in <see cref="_clientInputHandlers"/>.
    /// </summary>
    readonly Lock _clientInputGate = new();

    /// <summary>
    /// Cached seat-private speech preview dictionaries keyed by seat id so unchanged ticks reuse the exact same dictionary reference.
    /// </summary>
    readonly Dictionary<int, IReadOnlyDictionary<CharacterId, SpeechPreview>> _seatPreviewCache = [];

    /// <summary>
    /// Monotonic revision bumped whenever a seat-scoped speech preview is set or cleared.
    /// </summary>
    long _seatPreviewRevision;

    /// <summary>
    /// Revision at which <see cref="_seatPreviewCache"/> was last populated.
    /// </summary>
    long _seatPreviewCacheRevision = -1;

    /// <summary>
    /// Whether any code mod has registered a <see cref="ModClientInputHandler"/> on this world.
    /// </summary>
    public bool HasModClientInputHandlers => !_clientInputHandlers.IsEmpty || _modInputHandlers.Count != 0;

    /// <summary>
    /// Sets or updates a speaker's display-only streaming speech preview (<c>WorldContinuity</c>). When <paramref name="recipient"/> is null, the
    /// preview replicates publicly on <see cref="CharacterSnapshot.TransientSpeechPreview"/>; when <paramref name="recipient"/> names a seat key
    /// (<c>"#1"</c>) or player identity (<see cref="PlayerSeat.PlayerId"/>), only that seat receives it via <see cref="WorldSnapshot.SpeechPreviews"/>.
    /// </summary>
    public bool SetSpeechPreview(
        CharacterId speaker,
        CharacterId listener,
        string text,
        CancellationToken lifetime = default,
        string? recipient = null)
    {
        if (speaker.IsNone || string.IsNullOrWhiteSpace(text) || text.Length > 4096 || lifetime.IsCancellationRequested)
            return false;

        if (!Characters.IsAlive(speaker))
            return false;

        string? normalized = string.IsNullOrWhiteSpace(recipient) ? null : NormalizePreviewRecipient(recipient);
        var entry = (new SpeechPreview(text, listener), normalized, lifetime);
        lock (_speechPreviewGate)
        {
            bool hadPrior = _speechPreviews.TryGetValue(speaker, out var prior);
            if (hadPrior && prior == entry) return true;

            _speechPreviews[speaker] = entry;
            PreviewChanged(normalized is not null || (hadPrior && prior.Recipient is not null));
        }
        return true;
    }

    /// <summary>
    /// Sets or updates a speaker's streaming speech preview visible exclusively to <paramref name="recipientSeatId"/>.
    /// </summary>
    public bool SetSpeechPreview(
        CharacterId speaker,
        CharacterId listener,
        string text,
        int recipientSeatId,
        CancellationToken lifetime = default)
    {
        if (recipientSeatId < 0) return false;
        string seatKey = PlayerSeat.SeatKeyPrefix + recipientSeatId.ToString(CultureInfo.InvariantCulture);
        return SetSpeechPreview(speaker, listener, text, lifetime, seatKey);
    }

    /// <summary>
    /// Clears any active transient speech preview on <paramref name="speaker"/>.
    /// </summary>
    public void ClearSpeechPreview(CharacterId speaker)
    {
        lock (_speechPreviewGate)
        {
            if (_speechPreviews.TryRemove(speaker, out var removed)) PreviewChanged(removed.Recipient is not null);
        }
    }

    /// <summary>
    /// Returns the public transient speech preview on <paramref name="speaker"/>, or null when none (or seat-scoped / cancelled / incapacitated).
    /// </summary>
    internal SpeechPreview? PublicSpeechPreviewOf(CharacterId speaker)
    {
        if (_speechPreviews.IsEmpty || !_speechPreviews.TryGetValue(speaker, out var entry))
            return null;

        return entry.Recipient is null && !entry.Lifetime.IsCancellationRequested && CanVoicePreview(speaker) ? entry.Preview : null;
    }

    /// <summary>
    /// Captures the immutable dictionary of recipient-private speech previews addressed to <paramref name="seat"/>, returning
    /// <see cref="EmptySpeechPreviews"/> or a cached instance when unchanged so delta frames emit zero bits.
    /// </summary>
    internal IReadOnlyDictionary<CharacterId, SpeechPreview> SeatSpeechPreviewsOf(PlayerSeat seat)
    {
        if (_speechPreviews.IsEmpty) return EmptySpeechPreviews;

        long rev = Volatile.Read(ref _seatPreviewRevision);
        if (rev != _seatPreviewCacheRevision)
        {
            _seatPreviewCache.Clear();
            _seatPreviewCacheRevision = rev;
        }

        if (_seatPreviewCache.TryGetValue(seat.Id, out var cached))
            return cached;

        string seatKey = PlayerSeat.SeatKeyPrefix + seat.Id.ToString(CultureInfo.InvariantCulture);
        string? playerKey = seat.PlayerId;
        Dictionary<CharacterId, SpeechPreview>? matched = null;

        foreach (var (speaker, entry) in _speechPreviews)
        {
            if (entry.Recipient is null || entry.Lifetime.IsCancellationRequested || !CanVoicePreview(speaker)) continue;

            bool forSeat = string.Equals(entry.Recipient, seatKey, StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(playerKey) && string.Equals(entry.Recipient, playerKey, StringComparison.Ordinal));
            if (!forSeat) continue;

            matched ??= [];
            matched[speaker] = entry.Preview;
        }

        IReadOnlyDictionary<CharacterId, SpeechPreview> result = matched is null
            ? EmptySpeechPreviews
            : new ReadOnlyDictionary<CharacterId, SpeechPreview>(matched);
        _seatPreviewCache[seat.Id] = result;
        return result;
    }

    /// <summary>
    /// Expires cancelled previews and previews of gone or incapacitated speakers before publication, even if none of their seats is sampled.
    /// </summary>
    void SweepSpeechPreviews()
    {
        if (_speechPreviews.IsEmpty) return;

        lock (_speechPreviewGate)
        {
            foreach (var (speaker, entry) in _speechPreviews)
            {
                if (!entry.Lifetime.IsCancellationRequested && CanVoicePreview(speaker)) continue;
                if (_speechPreviews.TryRemove(speaker, out _)) PreviewChanged(entry.Recipient is not null);
            }
        }
    }

    /// <summary>
    /// Advances the revisions observed by the paused pump and by private captures. Call with the preview gate held.
    /// </summary>
    void PreviewChanged(bool privateChanged)
    {
        if (privateChanged) Interlocked.Increment(ref _seatPreviewRevision);
        Interlocked.Increment(ref _speechPreviewRevision);
    }

    /// <summary>
    /// Registers an authority callback invoked when a seated client sends a <see cref="ModClientInput"/> targeting <paramref name="modId"/>.
    /// Disposing the returned token unregisters the handler.
    /// </summary>
    public IDisposable RegisterClientInputHandler(string modId, ModClientInputHandler handler)
    {
        if (!ModClientInput.IsValidIdentifier(modId))
            throw new ArgumentException($"Invalid mod identifier '{modId}'.", nameof(modId));
        ArgumentNullException.ThrowIfNull(handler);

        lock (_clientInputGate)
        {
            var list = _clientInputHandlers.GetOrAdd(modId, static _ => []);
            list.Add(handler);
        }

        return new ClientInputSubscription(this, modId, handler);
    }

    /// <summary>
    /// Removes all <see cref="ModClientInput"/> handlers registered for <paramref name="modId"/>.
    /// </summary>
    public void RemoveClientInputHandlers(string modId)
    {
        lock (_clientInputGate)
        {
            _clientInputHandlers.TryRemove(modId, out _);
        }
    }

    /// <summary>
    /// Dispatches all due <see cref="ModClientInput"/> commands in <paramref name="due"/> to registered authority handlers after re-verifying
    /// shape bounds and <see cref="PlayerSeat.MayOrder(CharacterTable, CharacterId)"/> ownership.
    /// </summary>
    internal void DispatchModClientInputs(IReadOnlyList<SimCommand> due)
    {
        if ((_clientInputHandlers.IsEmpty && _modInputHandlers.Count == 0) || due.Count == 0) return;

        for (int i = 0; i < due.Count; i++)
        {
            if (due[i] is not ModClientInput input || !input.IsValidShape()) continue;

            PlayerSeat? seat = Players.SeatOf(input);
            if (seat is null) continue;
            if (!input.Actor.IsNone && !seat.MayOrder(Characters, input.Actor)) continue;
            DispatchModClientInput(seat, input);
            if (!_clientInputHandlers.TryGetValue(input.ModId, out var handlers)) continue;

            ModClientInputHandler[] snapshot;
            lock (_clientInputGate) snapshot = [.. handlers];

            foreach (var handler in snapshot)
            {
                handler(this, seat, input);
            }
        }
    }

    /// <summary>
    /// Effective XP rate multiplier for <paramref name="cold"/> on <paramref name="stat"/> combining dedicated server XP options with base rates.
    /// </summary>
    public float EffectiveServerXpScale(CharacterCold? cold, StatsEnumerated stat)
    {
        bool isPlayer = cold?.IsPlayer == true;
        float scale = isPlayer ? (ServerSquadXpMultiplier ?? 1f) : (ServerOthersXpMultiplier ?? 1f);
        if (isPlayer && ServerSquadSkillXpMultipliers is { } perSkill && perSkill.TryGetValue(stat, out float skillMult))
            scale *= skillMult;

        return scale;
    }

    /// <summary>
    /// Checks that <paramref name="speaker"/> is still alive and conscious enough to show a speech preview bubble.
    /// </summary>
    bool CanVoicePreview(CharacterId speaker) =>
        Characters.IsAlive(speaker)
        && Characters.Cold(speaker.Slot) is { DiedTick: < 0 } cold
        && cold.Id == speaker
        && cold.Medical is not { Incapacitated: true };

    /// <summary>
    /// Normalizes plain integer seat strings to <c>"#&lt;seatId&gt;"</c>.
    /// </summary>
    static string NormalizePreviewRecipient(string recipient)
    {
        string trimmed = recipient.Trim();
        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int seatId)
            ? PlayerSeat.SeatKeyPrefix + seatId.ToString(CultureInfo.InvariantCulture)
            : trimmed;
    }

    /// <summary>
    /// Disposable subscription token returned by <see cref="RegisterClientInputHandler"/>.
    /// </summary>
    sealed class ClientInputSubscription(World world, string modId, ModClientInputHandler handler) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            lock (world._clientInputGate)
            {
                if (!world._clientInputHandlers.TryGetValue(modId, out var list)) return;

                list.Remove(handler);
                if (list.Count == 0) world._clientInputHandlers.TryRemove(modId, out _);
            }
        }
    }
}
