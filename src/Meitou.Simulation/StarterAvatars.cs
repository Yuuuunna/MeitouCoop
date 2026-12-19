using System.Globalization;
using Meitou.Data.Save;
using Meitou.Simulation.Player;

namespace Meitou.Simulation;

/// <summary>
/// Tracks each human player's initial starter character(s) keyed by <see cref="PlayerSeat.MemberKey"/> and supports inheriting control of a surviving
/// squadmate upon confirmed starter death. Birth evidence is collected lazily so vanilla worlds without mod queries or saves allocate zero
/// <see cref="LastingIds"/>.
/// </summary>
public sealed class StarterAvatars
{
    readonly World _world;
    readonly SortedList<ulong, SaveLastingIds.Starter> _starters = [];
    readonly SortedSet<string> _owners = new(StringComparer.Ordinal);
    readonly Dictionary<string, IReadOnlyList<LastingId>> _rosters = new(StringComparer.Ordinal);
    readonly List<(string OwnerKey, CharacterId Body, CharacterCold Cold)> _births = [];
    bool _requested;

    internal StarterAvatars(World world) => _world = world;

    /// <summary>
    /// Whether any player keys have materialized starter ownership.
    /// </summary>
    public bool HasOwners => _owners.Count > 0;

    /// <summary>
    /// Canonical key for <paramref name="seat"/> (<see cref="PlayerSeat.MemberKey"/>).
    /// </summary>
    public static string KeyOf(PlayerSeat seat)
    {
        ArgumentNullException.ThrowIfNull(seat);
        return seat.MemberKey;
    }

    /// <summary>
    /// Canonical key for <paramref name="seatId"/>.
    /// </summary>
    public string KeyOf(int seatId) =>
        seatId >= 0 && seatId < _world.Players.Seats.Count
            ? _world.Players.Seats[seatId].MemberKey
            : "#" + seatId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Collects birth evidence without allocating <see cref="LastingIds"/> for an otherwise unmodified native game.
    /// </summary>
    public void NoteBirths(PlayerSeat seat, IEnumerable<CharacterId> starters)
    {
        ArgumentNullException.ThrowIfNull(seat);
        NoteBirths(seat.MemberKey, starters);
    }

    /// <summary>
    /// Collects birth evidence for <paramref name="ownerKey"/> without allocating <see cref="LastingIds"/> until materialized.
    /// </summary>
    public void NoteBirths(string ownerKey, IEnumerable<CharacterId> starters)
    {
        if (string.IsNullOrEmpty(ownerKey)) return;
        foreach (var id in starters)
        {
            if (_world.Characters.TryResolveNext(id, out int slot) && _world.Characters.Cold(slot) is { } cold)
                _births.Add((ownerKey, id, cold));
        }
        if (_requested) Materialize();
    }

    /// <summary>
    /// Materializes recorded birth rosters into <see cref="LastingIds"/> on first mod access or before save capture.
    /// </summary>
    internal StarterAvatars Materialize()
    {
        _requested = true;
        if (_births.Count == 0) return this;
        if (_world.Characters.Phase == TablePhase.Parallel)
            throw new InvalidOperationException("Initialize starter identities from a serial phase.");

        foreach (var (ownerKey, body, cold) in _births)
        {
            LastingId id = cold.LastingId;
            if (id.IsNone && _world.Characters.TryResolveNext(body, out _))
                id = _world.LastingIds.GetOrGive(body);
            if (!id.IsNone)
                Add(ownerKey, id, dead: cold.DiedTick >= 0 || cold.Medical?.Dead == true);
        }
        _births.Clear();
        return this;
    }

    void Add(string ownerKey, LastingId id, bool dead, ulong entity = 0)
    {
        if (string.IsNullOrEmpty(ownerKey) || id.IsNone) return;
        if (!_starters.TryAdd(id.Value, new SaveLastingIds.Starter(ownerKey, id.Value, dead, entity))) return;
        _owners.Add(ownerKey);
        _rosters.Remove(ownerKey);
    }

    /// <summary>
    /// Scans tracked starters to confirm deaths of loaded bodies.
    /// </summary>
    public void RecordDeaths()
    {
        if (_starters.Count == 0) return;
        var keys = _starters.Keys.ToArray();
        foreach (ulong key in keys)
        {
            var entry = _starters[key];
            if (entry.Dead || !ConfirmedDead(entry)) continue;
            _starters[key] = entry with { Dead = true };
        }
    }

    /// <summary>
    /// Marks <paramref name="character"/> dead if it was a tracked starter.
    /// </summary>
    public void NoteDeath(CharacterId character)
    {
        if (_starters.Count == 0) return;
        ulong lid = _world.Characters.TryResolveNext(character, out int cSlot) && _world.Characters.Cold(cSlot) is { } cCold ? cCold.LastingId.Value : 0;
        if (lid != 0 && _starters.TryGetValue(lid, out var entry) && !entry.Dead)
            _starters[lid] = entry with { Dead = true };
    }

    bool ConfirmedDead(SaveLastingIds.Starter entry)
    {
        if (entry.Dead) return true;
        var who = _world.LastingIds.Find(new LastingId(entry.Id));
        return !who.IsNone && _world.Characters.TryResolveNext(who, out int slot) && _world.Characters.Cold(slot) is { } cold
            && (cold.DiedTick >= 0 || cold.Medical?.Dead == true);
    }

    /// <summary>
    /// Returns the recorded starter and inherited successor <see cref="LastingId"/>s for <paramref name="seat"/>.
    /// </summary>
    public IReadOnlyList<LastingId> ForPlayer(PlayerSeat seat) =>
        seat is null ? [] : ForPlayer(seat.MemberKey);

    /// <summary>
    /// Returns the recorded starter and inherited successor <see cref="LastingId"/>s for <paramref name="seatId"/>.
    /// </summary>
    public IReadOnlyList<LastingId> ForPlayer(int seatId) => ForPlayer(KeyOf(seatId));

    /// <summary>
    /// Returns the recorded starter and inherited successor <see cref="LastingId"/>s for <paramref name="ownerKey"/>.
    /// </summary>
    public IReadOnlyList<LastingId> ForPlayer(string ownerKey)
    {
        Materialize();
        if (string.IsNullOrEmpty(ownerKey) || !_owners.Contains(ownerKey)) return [];
        if (_rosters.TryGetValue(ownerKey, out var cached)) return cached;
        var ids = _starters.Values.Where(s => s.Player == ownerKey).Select(s => new LastingId(s.Id)).ToArray();
        return _rosters[ownerKey] = Array.AsReadOnly(ids);
    }

    /// <summary>
    /// Tests a character's <see cref="LastingId"/> for starter protection.
    /// </summary>
    public bool IsProtected(LastingId id) => !id.IsNone && _starters.ContainsKey(id.Value);

    /// <summary>
    /// Whether autonomous mod takeover or NPC squad transfer must be withheld for <paramref name="character"/>.
    /// </summary>
    public bool IsProtected(CharacterId character)
    {
        if (!_world.Characters.TryResolveNext(character, out int slot) || _world.Characters.Cold(slot) is not { } cold)
            return false;
        if (!cold.LastingId.IsNone && _starters.ContainsKey(cold.LastingId.Value))
            return true;
        for (int i = 0; i < _births.Count; i++)
            if (_births[i].Cold == cold) return true;
        if (!cold.IsPlayer)
            return false;
        var side = _world.Players.OfCharacter(cold);
        bool hasKnownOwner = false;
        foreach (var seat in _world.Players.Seats)
        {
            if (side is not null && seat.Faction != side) continue;
            string key = seat.MemberKey;
            if (_owners.Contains(key) || _births.Exists(b => b.OwnerKey == key))
            {
                hasKnownOwner = true;
                break;
            }
        }
        return !hasKnownOwner;
    }

    /// <summary>
    /// Whether <paramref name="seat"/> can currently inherit <paramref name="candidate"/> after all known starters have confirmed deaths.
    /// </summary>
    public bool CanInherit(PlayerSeat seat, CharacterId candidate)
    {
        if (seat is null) return false;
        Materialize();
        string ownerKey = seat.MemberKey;
        if (!_owners.Contains(ownerKey) || !_world.Characters.Alive(candidate)) return false;
        if (!seat.MayOrder(_world.Characters, candidate) || IsProtected(candidate)) return false;

        var own = _starters.Values.Where(s => s.Player == ownerKey).ToList();
        return own.Count > 0 && own.All(ConfirmedDead);
    }

    /// <summary>
    /// Promotes a living, controlled squadmate <paramref name="candidate"/> as <paramref name="seat"/>'s successor after all prior starters died.
    /// </summary>
    public bool TryInherit(PlayerSeat seat, CharacterId candidate)
    {
        _world.Physical.RequireSerial();
        if (!CanInherit(seat, candidate)) return false;
        RecordDeaths();
        var id = _world.LastingIds.GetOrGive(candidate);
        if (id.IsNone) return false;
        Add(seat.MemberKey, id, dead: false);
        return true;
    }

    /// <summary>
    /// Transfers the authenticated Coop account's entire roster, including dead starters and successors.
    /// </summary>
    internal void BindCoopOwner(ulong player, string key)
    {
        string old = SaveLastingIds.LegacyOwner(player);
        if (!_owners.Remove(old)) return;

        _owners.Add(key);
        _rosters.Remove(old);
        _rosters.Remove(key);
        foreach (var id in _starters.Keys.ToArray())
        {
            var row = _starters[id];
            if (row.Player == old) _starters[id] = row with { Player = key };
        }
    }

    /// <summary>
    /// Exports persisted starter state.
    /// </summary>
    public (IReadOnlyList<SaveLastingIds.Starter> Starters, IReadOnlyList<string> Owners) Capture()
    {
        if (_owners.Count == 0 && _starters.Count == 0) return ([], []);
        return ([.. _starters.Values], [.. _owners]);
    }

    /// <summary>
    /// Restores persisted starter state.
    /// </summary>
    public void Restore(IReadOnlyList<SaveLastingIds.Starter>? starters, IReadOnlyList<string>? owners)
    {
        _starters.Clear();
        _owners.Clear();
        _rosters.Clear();
        _births.Clear();
        if (owners is not null)
            foreach (var o in owners)
                if (!string.IsNullOrEmpty(o)) _owners.Add(o);
        if (starters is not null)
            foreach (var s in starters)
                Add(s.Player, new LastingId(s.Id), s.Dead, s.Entity);
        if (_owners.Count > 0 || _starters.Count > 0) _requested = true;
    }

    /// <summary>
    /// Deterministically hashes materialized starter state when active.
    /// </summary>
    internal void Hash(ref StateHasher h)
    {
        if (_owners.Count == 0 && _starters.Count == 0) return;
        h.Add(0x53747274);
        h.Add(_owners.Count);
        foreach (var owner in _owners) h.Add(Rng.StableHash(owner));
        h.Add(_starters.Count);
        foreach (var row in _starters.Values)
        {
            h.Add(Rng.StableHash(row.Player));
            h.Add(row.Id);
            h.Add(row.Entity);
            h.Add(row.Dead ? (byte)1 : (byte)0);
        }
    }
}
