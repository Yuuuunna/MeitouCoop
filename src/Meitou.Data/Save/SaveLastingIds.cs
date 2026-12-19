using System.Globalization;
using System.Text.Json;

namespace Meitou.Data.Save;

/// <summary>
/// The lasting ids code mods gave characters (Meitou-only, docs/formats/save.md "Character ids"), kept in <see cref="SaveFolder.LastingIdsName"/>
/// beside the original's files, which are not touched: UTF-8 JSON <c>{ "format": 1, "prefix": p, "next": n, "characters": [ { "hand": [type, C, CS,
/// I, S], "id", "record", "tags": { mod id: tag } } ] }</c>, each entry keyed by the character's save handle as written by the same save, with the
/// record the character was made from and, only when it has some, the code mods' tags on it (docs/modding.md "Character tags"). A missing file
/// reads as no ids; one that is not JSON of this format reads as unreadable.
/// </summary>
public static class SaveLastingIds
{
    /// <summary>
    /// The file format this code writes and reads; any other reads as unreadable.
    /// </summary>
    const int Format = 1;

    /// <summary>
    /// One character's id: its save handle, the id (never 0), the string id of the record the character was made from and the code mods' tags on
    /// it by mod id (null: none).
    /// </summary>
    public readonly record struct Entry(Hand Hand, ulong Id, string Record, IReadOnlyDictionary<string, string>? Tags = null)
    {
        /// <summary>
        /// The signature before <c>Tags</c>, kept for code mods built against it (docs/modding.md "API compatibility").
        /// </summary>
        public Entry(Hand hand, ulong id, string record)
            : this(hand, id, record, null)
        {
        }

        /// <summary>
        /// The signature before <c>Tags</c>, kept for code mods built against it (docs/modding.md "API compatibility").
        /// </summary>
        public void Deconstruct(out Hand hand, out ulong id, out string record)
        {
            hand = Hand;
            id = Id;
            record = Record;
        }
    }

    /// <summary>
    /// What a file holds: the entries, the high half of the ids the game gives (0: none chosen) and the counter their low half is made from.
    /// </summary>
    public readonly record struct Contents(List<Entry> Entries, uint Prefix, ulong Next)
    {
        /// <summary>
        /// Optional start provenance. Older files carry no starter records.
        /// </summary>
        public IReadOnlyList<Starter> Starters { get; init; } = [];

        /// <summary>
        /// Player identity keys (<c>PlayerSeat.MemberKey</c>) whose starter sets were registered.
        /// </summary>
        public IReadOnlyList<string> StarterOwners { get; init; } = [];
    }

    /// <summary>
    /// The original owner key (<c>PlayerSeat.MemberKey</c>), lasting identity and confirmed death of a starter or its explicit successor.
    /// </summary>
    public readonly record struct Starter(string Player, ulong Id, bool Dead, ulong Entity = 0);

    #region Writing

    /// <summary>
    /// The file for <paramref name="entries"/>, the ids' high half <paramref name="prefix"/> and the counter <paramref name="next"/>.
    /// </summary>
    public static byte[] Write(IEnumerable<Entry> entries, uint prefix, ulong next) => Write(entries, prefix, next, null);

    /// <summary>
    /// Writes character identities and optional original-owner/death records under the same save boundary.
    /// </summary>
    public static byte[] Write(
        IEnumerable<Entry> entries,
        uint prefix,
        ulong next,
        IEnumerable<Starter>? starters,
        IEnumerable<string>? starterOwners = null)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("format", Format);
            w.WriteNumber("prefix", prefix);
            w.WriteNumber("next", next);
            w.WriteStartArray("characters");
            foreach (var e in entries) WriteEntry(w, e);
            w.WriteEndArray();
            WriteStarters(w, starters, starterOwners);
            w.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Writes starter provenance independently of character handle changes.
    /// </summary>
    static void WriteStarters(Utf8JsonWriter w, IEnumerable<Starter>? starters, IEnumerable<string>? starterOwners)
    {
        if (starters is not null)
        {
            w.WriteStartArray("starters");
            foreach (var s in starters)
            {
                w.WriteStartObject();
                w.WriteString("player", s.Player);
                w.WriteNumber("id", s.Id);
                w.WriteBoolean("dead", s.Dead);
                if (s.Entity != 0) w.WriteNumber("entity", s.Entity);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        if (starterOwners is not null)
        {
            w.WriteStartArray("starterOwners");
            foreach (string owner in starterOwners)
            {
                if (!string.IsNullOrEmpty(owner)) w.WriteStringValue(owner);
            }
            w.WriteEndArray();
        }
    }

    /// <summary>
    /// One entry's object.
    /// </summary>
    static void WriteEntry(Utf8JsonWriter w, in Entry e)
    {
        w.WriteStartObject();
        w.WriteStartArray("hand");
        foreach (int v in (ReadOnlySpan<int>)[e.Hand.Type, e.Hand.C, e.Hand.Cs, e.Hand.I, e.Hand.S]) w.WriteNumberValue(v);
        w.WriteEndArray();
        w.WriteNumber("id", e.Id);
        w.WriteString("record", e.Record);
        WriteTags(w, e.Tags);
        w.WriteEndObject();
    }

    /// <summary>
    /// An entry's tags, only when it has some, by mod id in ordinal order; empty mod ids and tags are left out.
    /// </summary>
    static void WriteTags(Utf8JsonWriter w, IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null || !tags.Any(t => t.Key.Length > 0 && t.Value.Length > 0)) return;

        w.WriteStartObject("tags");
        foreach (var (mod, tag) in tags.OrderBy(t => t.Key, StringComparer.Ordinal))
            if (mod.Length > 0 && tag.Length > 0) w.WriteString(mod, tag);
        w.WriteEndObject();
    }

    #endregion

    #region Reading

    /// <summary>
    /// The contents of <paramref name="json"/>: empty for no file, null for one that is not JSON of this format (a damaged file never fails a load).
    /// Entries are taken one by one: one that is malformed (not an object, a handle that is not five numbers, no id or an id of 0, no record) or that
    /// repeats an earlier entry's handle or id is dropped, and the rest are kept.
    /// </summary>
    public static Contents? Read(byte[]? json)
    {
        if (json is null) return new Contents([], 0, 0);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) || Number(format) is not Format
                || !root.TryGetProperty("characters", out var characters) || characters.ValueKind != JsonValueKind.Array)
                return null;

            uint prefix = root.TryGetProperty("prefix", out var pf) && pf.ValueKind == JsonValueKind.Number && pf.TryGetUInt32(out uint p) ? p : 0;
            ulong next = root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetUInt64(out ulong v) ? v : 0;
            var starters = ReadStarters(root);
            return new Contents(Entries(characters), prefix, next)
            {
                Starters = starters ?? [],
                StarterOwners = starters is null ? [] : ReadOwners(root),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a player owner key from either a string (<c>PlayerSeat.MemberKey</c>) or a legacy numeric player id.
    /// </summary>
    static string? ReadOwnerKey(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            string? s = element.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt64(out ulong num))
        {
            return LegacyOwner(num);
        }
        return null;
    }

    /// <summary>
    /// Legacy player one was the local host. Later players retain their Coop number until their account is bound.
    /// </summary>
    public static string LegacyOwner(ulong player) => player <= 1 ? "#0" : "#" + player.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reassigns only recorded Coop owners, including empty rosters. Keep character entries and unknown sidecar fields intact.
    /// </summary>
    public static byte[] BindCoopOwners(byte[] json, IReadOnlyDictionary<ulong, string> bindings)
    {
        if (bindings.Count == 0) return json;
        var keys = bindings.ToDictionary(pair => LegacyOwner(pair.Key), pair => pair.Value, StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("starters", out _)) return json;
        if (ReadStarters(root) is not { } starters) throw new InvalidDataException("Invalid Coop starter records.");
        var owners = ReadOwners(root);
        if (!owners.Any(keys.ContainsKey) && !starters.Any(s => keys.ContainsKey(s.Player))) return json;

        string Bound(string owner) => keys.GetValueOrDefault(owner, owner);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("starters" or "starterOwners")) property.WriteTo(writer);

            WriteStarters(writer, starters.Select(s => s with { Player = Bound(s.Player) }), owners.Select(Bound).Distinct(StringComparer.Ordinal));
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Reads optional creation provenance atomically.
    /// </summary>
    static IReadOnlyList<Starter>? ReadStarters(JsonElement root)
    {
        if (!root.TryGetProperty("starters", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var result = new List<Starter>();
        var ids = new HashSet<ulong>();
        var entities = new HashSet<ulong>();
        foreach (var e in list.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("id", out var i) || i.ValueKind != JsonValueKind.Number
                || !i.TryGetUInt64(out ulong id) || id == 0 || !ids.Add(id) || !e.TryGetProperty("player", out var p)
                || ReadOwnerKey(p) is not { } player
                || !e.TryGetProperty("dead", out var d) || d.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            ulong entity = 0;
            if (e.TryGetProperty("entity", out var native) && (native.ValueKind != JsonValueKind.Number
                || !native.TryGetUInt64(out entity) || entity == 0 || !entities.Add(entity))) return null;
            result.Add(new(player, id, d.GetBoolean(), entity));
        }
        return result;
    }

    /// <summary>
    /// The registered owner keys whose existing starter sets were already classified.
    /// </summary>
    static IReadOnlyList<string> ReadOwners(JsonElement root)
    {
        if (!root.TryGetProperty("starterOwners", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        var owners = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var element in list.EnumerateArray())
        {
            if (ReadOwnerKey(element) is not { } owner || !owners.Add(owner)) return [];
        }
        return [.. owners];
    }

    /// <summary>
    /// The value of a whole number that fits an int; null for anything else.
    /// </summary>
    static int? Number(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int v) ? v : null;

    /// <summary>
    /// The well-formed entries of the array, each handle and id once.
    /// </summary>
    static List<Entry> Entries(JsonElement characters)
    {
        var entries = new List<Entry>();
        var hands = new HashSet<Hand>();
        var ids = new HashSet<ulong>();
        foreach (var item in characters.EnumerateArray())
        {
            if (ReadEntry(item) is not { } entry || hands.Contains(entry.Hand) || ids.Contains(entry.Id)) continue;

            hands.Add(entry.Hand);
            ids.Add(entry.Id);
            entries.Add(entry);
        }

        return entries;
    }

    /// <summary>
    /// One entry of the file; null for a malformed one.
    /// </summary>
    static Entry? ReadEntry(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("hand", out var h) || h.ValueKind != JsonValueKind.Array || h.GetArrayLength() != 5
            || !item.TryGetProperty("id", out var i) || i.ValueKind != JsonValueKind.Number || !i.TryGetUInt64(out ulong id) || id == 0
            || !item.TryGetProperty("record", out var r) || r.ValueKind != JsonValueKind.String)
            return null;

        var parts = new int[5];
        int k = 0;
        foreach (var part in h.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Number || !part.TryGetInt32(out parts[k++])) return null;
        }

        return new Entry(new Hand(parts[0], parts[1], parts[2], parts[3], parts[4]), id, r.GetString()!, ReadTags(item));
    }

    /// <summary>
    /// An entry's tags (null: none): each string property of its <c>tags</c> object whose name and value are not empty; anything else in it is
    /// skipped, so a damaged tag never drops the entry's id.
    /// </summary>
    static SortedDictionary<string, string>? ReadTags(JsonElement item)
    {
        if (!item.TryGetProperty("tags", out var t) || t.ValueKind != JsonValueKind.Object) return null;

        var tags = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in t.EnumerateObject())
            if (p.Name.Length > 0 && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } tag) tags[p.Name] = tag;

        return tags.Count > 0 ? tags : null;
    }

    #endregion
}
