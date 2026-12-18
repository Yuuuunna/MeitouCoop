using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Meitou.Content;
using Meitou.Simulation.Player;

namespace Meitou.Simulation;

/// <summary>
/// Recipient-private UI/state payloads published by server-side code mods (<see cref="World.ModViews"/>) and replicated exclusively through each
/// seat's <c>SeatPart</c> (<see cref="WorldSnapshot.ModViews"/>). Keyed by either <see cref="PlayerSeat.Id"/> (<c>"#&lt;seatId&gt;"</c>) or player
/// identity (<see cref="PlayerSeat.PlayerId"/> / <see cref="PlayerSeat.MemberKey"/>); enforces at most <see cref="MaxEntriesPerSeat"/> entries of at
/// most <see cref="MaximumBytes"/> UTF-8 bytes each, and reuses immutable dictionary snapshots so unchanged views send zero bytes.
/// </summary>
public sealed class PlayerModViews
{
    /// <summary>
    /// Maximum UTF-8 byte length per <c>(recipient, modId)</c> entry (64 KiB).
    /// </summary>
    public const int MaximumBytes = 65536;

    /// <summary>
    /// Maximum distinct mod view entries stored for a single seat or player identity.
    /// </summary>
    public const int MaxEntriesPerSeat = 16;

    /// <summary>
    /// Shared empty view dictionary returned when a seat has no published mod views.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Empty =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(0, StringComparer.Ordinal));

    /// <summary>
    /// Guards mutations and snapshot captures across simulation and host callbacks.
    /// </summary>
    readonly Lock _gate = new();

    /// <summary>
    /// Monotonic publication revision, written under the gate and read without taking a recipient snapshot.
    /// </summary>
    long _revision;

    /// <summary>
    /// The current publication revision.
    /// </summary>
    internal long Revision => Volatile.Read(ref _revision);

    /// <summary>
    /// Stored entries keyed by normalized recipient key (<c>"#&lt;seatId&gt;"</c> or <c>PlayerId</c>).
    /// </summary>
    readonly Dictionary<string, Dictionary<string, string>> _byRecipient = new(StringComparer.Ordinal);

    /// <summary>
    /// Cached immutable snapshots per recipient key; invalidated only when that recipient's entries change.
    /// </summary>
    readonly Dictionary<string, IReadOnlyDictionary<string, string>> _snapshots = new(StringComparer.Ordinal);

    /// <summary>
    /// Cached merged snapshots when a seat matches both a <c>"#&lt;seatId&gt;"</c> bucket and a <c>PlayerId</c> bucket.
    /// </summary>
    readonly Dictionary<int, (IReadOnlyDictionary<string, string> BySeat, IReadOnlyDictionary<string, string> ByPlayer, IReadOnlyDictionary<string, string> Merged)> _merged
        = [];

    /// <summary>
    /// Publishes or updates <paramref name="modId"/>'s private text view for <paramref name="seatId"/>. Passing an empty <paramref name="text"/>
    /// withdraws the entry.
    /// </summary>
    public void Publish(int seatId, string modId, string text)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seatId);
        Publish(PlayerSeat.SeatKeyPrefix + seatId.ToString(CultureInfo.InvariantCulture), modId, text);
    }

    /// <summary>
    /// Publishes or updates <paramref name="modId"/>'s private text view for <paramref name="seat"/> (addressed by <see cref="PlayerSeat.MemberKey"/>
    /// so a reconnecting authenticated player retains their view across sessions). Passing an empty <paramref name="text"/> withdraws the entry.
    /// </summary>
    public void Publish(PlayerSeat seat, string modId, string text)
    {
        ArgumentNullException.ThrowIfNull(seat);
        Publish(seat.MemberKey, modId, text);
    }

    /// <summary>
    /// Publishes or updates <paramref name="modId"/>'s private text view for <paramref name="playerIdOrMemberKey"/> (either a verified
    /// <see cref="PlayerSeat.PlayerId"/>, a <see cref="PlayerSeat.MemberKey"/> such as <c>"#1"</c>, or a decimal seat number string). Passing an
    /// empty <paramref name="text"/> withdraws the entry.
    /// </summary>
    public void Publish(string playerIdOrMemberKey, string modId, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string key = NormalizeRecipientKey(playerIdOrMemberKey);
        ValidateModIdAndPayload(modId, text);

        lock (_gate)
        {
            if (text.Length == 0)
            {
                if (_byRecipient.TryGetValue(key, out var existing) && existing.Remove(modId))
                {
                    if (existing.Count == 0) _byRecipient.Remove(key);
                    _snapshots.Remove(key);
                    _merged.Clear();
                    _revision++;
                }

                return;
            }

            if (!_byRecipient.TryGetValue(key, out var map))
            {
                map = new Dictionary<string, string>(StringComparer.Ordinal);
                _byRecipient[key] = map;
            }

            if (map.TryGetValue(modId, out string? prior) && string.Equals(prior, text, StringComparison.Ordinal))
                return;

            if (!map.ContainsKey(modId) && map.Count >= MaxEntriesPerSeat)
                throw new InvalidOperationException($"A seat cannot hold more than {MaxEntriesPerSeat} mod views.");

            map[modId] = text;
            _snapshots.Remove(key);
            _merged.Clear();
            _revision++;
        }
    }

    /// <summary>
    /// Clears all published entries for <paramref name="modId"/> across every recipient (for example when a mod faults or unloads).
    /// </summary>
    public void RemoveMod(string modId)
    {
        lock (_gate)
        {
            bool changed = false;
            foreach (var (recipient, map) in _byRecipient.ToArray())
            {
                if (!map.Remove(modId)) continue;

                changed = true;
                if (map.Count == 0) _byRecipient.Remove(recipient);
                _snapshots.Remove(recipient);
            }

            if (!changed) return;

            _merged.Clear();
            _revision++;
        }
    }

    /// <summary>
    /// Clears every stored mod view across all seats.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_byRecipient.Count == 0) return;

            _byRecipient.Clear();
            _snapshots.Clear();
            _merged.Clear();
            _revision++;
        }
    }

    /// <summary>
    /// Captures the immutable <see cref="IReadOnlyDictionary{TKey, TValue}"/> of mod views visible ONLY to <paramref name="seat"/>, returning the
    /// exact same object instance across ticks whenever unchanged so delta encoding emits zero bytes.
    /// </summary>
    public IReadOnlyDictionary<string, string> Capture(PlayerSeat seat)
    {
        ArgumentNullException.ThrowIfNull(seat);
        string seatKey = PlayerSeat.SeatKeyPrefix + seat.Id.ToString(CultureInfo.InvariantCulture);
        string? playerKey = seat.PlayerId;

        lock (_gate)
        {
            var bySeat = SnapshotLocked(seatKey);
            if (string.IsNullOrEmpty(playerKey)) return bySeat;

            var byPlayer = SnapshotLocked(playerKey);
            if (bySeat.Count == 0) return byPlayer;
            if (byPlayer.Count == 0) return bySeat;

            if (_merged.TryGetValue(seat.Id, out var cached)
                && ReferenceEquals(cached.BySeat, bySeat)
                && ReferenceEquals(cached.ByPlayer, byPlayer))
            {
                return cached.Merged;
            }

            var combined = new Dictionary<string, string>(bySeat, StringComparer.Ordinal);
            foreach (var (modId, val) in byPlayer)
            {
                if (combined.ContainsKey(modId) || combined.Count < MaxEntriesPerSeat)
                    combined[modId] = val;
            }

            var readOnly = new ReadOnlyDictionary<string, string>(combined);
            _merged[seat.Id] = (bySeat, byPlayer, readOnly);
            return readOnly;
        }
    }

    /// <summary>
    /// Validates a decoded mod-view dictionary against wire limits (<c>&lt;= 16</c> entries, valid mod ids, <c>&lt;= 64 KiB</c> UTF-8 each).
    /// </summary>
    public static bool IsValid(IReadOnlyDictionary<string, string>? views)
    {
        if (views is null || views.Count > MaxEntriesPerSeat) return false;

        foreach (var (modId, text) in views)
        {
            if (string.IsNullOrEmpty(modId) || !IsValidModKey(modId) || text is null) return false;
            if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) return false;
        }

        return true;
    }

    /// <summary>
    /// Returns or builds the cached read-only snapshot for <paramref name="recipientKey"/> while holding <see cref="_gate"/>.
    /// </summary>
    IReadOnlyDictionary<string, string> SnapshotLocked(string recipientKey)
    {
        if (!_byRecipient.TryGetValue(recipientKey, out var map) || map.Count == 0)
            return Empty;

        if (_snapshots.TryGetValue(recipientKey, out var cached))
            return cached;

        var copy = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(map, StringComparer.Ordinal));
        _snapshots[recipientKey] = copy;
        return copy;
    }

    /// <summary>
    /// Normalizes a recipient key, turning plain non-negative integers into <c>"#&lt;seatId&gt;"</c>.
    /// </summary>
    static string NormalizeRecipientKey(string recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
            throw new ArgumentException("Recipient seat or player id must not be empty.", nameof(recipient));

        string trimmed = recipient.Trim();
        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int seatId))
            return PlayerSeat.SeatKeyPrefix + seatId.ToString(CultureInfo.InvariantCulture);

        return trimmed;
    }

    /// <summary>
    /// Checks <paramref name="modId"/> syntax and <paramref name="text"/>'s 64 KiB UTF-8 byte ceiling.
    /// </summary>
    static void ValidateModIdAndPayload(string modId, string text)
    {
        if (!IsValidModKey(modId))
            throw new ArgumentException($"Invalid mod identifier '{modId}'.", nameof(modId));

        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(text), $"Mod view payload exceeds {MaximumBytes} UTF-8 bytes.");
    }

    /// <summary>
    /// Accepts either a strict <see cref="CodeModManifest.IsValidId"/> id or a bounded ASCII <c>[A-Za-z0-9_.-]</c> identifier up to 48 characters.
    /// </summary>
    static bool IsValidModKey(string modId)
    {
        if (CodeModManifest.IsValidId(modId)) return true;
        if (string.IsNullOrEmpty(modId) || modId.Length > 48) return false;

        foreach (char c in modId)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '-' or '.';
            if (!ok) return false;
        }

        return true;
    }
}
