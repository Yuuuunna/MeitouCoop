using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Security.Cryptography;
using Meitou.Simulation;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Data.World;

namespace Meitou.Networking.VNext;
internal sealed record CollectionManifest(bool Present, bool Enabled, IReadOnlyList<string> Keys);
internal sealed class GameCollectionState
{
    internal ulong Revision;
    internal byte[] ManifestDigest = [];
    internal CollectionManifest Manifest = new(false, false, []);
    /// <summary>
    /// The terrain or map manifest already applied to the exposed snapshot.
    /// </summary>
    internal ulong AppliedTerrainRevision;
    internal ulong AppliedMapRevision;
    /// <summary>
    /// Current visual membership lets its manifest revision replace unbounded per-event deletion tombstones.
    /// </summary>
    internal IReadOnlySet<string> VisualKeys = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>
    /// Ahead-of-manifest visuals are staged separately from live membership for the existing count and byte limits.
    /// </summary>
    internal readonly Dictionary<string, int> VisualPendingSizes = new(StringComparer.Ordinal);
    /// <summary>
    /// Sum of staged entry envelopes; replacements update this ledger without scanning the pending set.
    /// </summary>
    internal long VisualPendingBytes;
    /// <summary>
    /// Distinct logical staged visuals, independent of whether one or both of their parts has arrived.
    /// </summary>
    internal int VisualPendingCount;
    /// <summary>
    /// Item tag metadata is bounded separately from its 65,536 logical definition identities.
    /// </summary>
    internal int ItemTagBuckets, ItemTagMembers;
    /// <summary>
    /// Retained tag definitions and bucket envelopes share the existing 32 MiB collection limit.
    /// </summary>
    internal long ItemTagBytes;
    internal readonly Dictionary<string, (ulong Revision, object? Value, byte[] Digest, int Bytes)> Items = new(StringComparer.Ordinal);
}

internal interface IGameCollection
{
    ushort Id { get; }

    (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items) Capture(WorldViewCodec codec,
        PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous, Action<string, ZoneCoordinate>? locate);
    object Decode(WorldViewCodec codec, string key, byte[] value);
    PlayerWorldView Build(PlayerWorldView view, GameCollectionState state);
}

internal static class GameCollectionSchema
{
    /// <summary>
    /// Shared per-codec encoded payload cache for deeply immutable reference-type collection records viewed by multiple players.
    /// </summary>
    static readonly ConditionalWeakTable<WorldViewCodec, ConditionalWeakTable<object, byte[]>> SharedEncoded = new();

    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static readonly IGameCollection[] All = [
        new Collection<GroundItemSnapshot>(1011, v => v.Snapshot.GroundItems, v => v.Id.ToString(CultureInfo.InvariantCulture),
            (v, x, _, _) => v with { Snapshot = v.Snapshot with { GroundItems = x } }, position: v => v.Position, reuseByValue: true),
        new Collection<ContainerSpot>(1013, v => v.Snapshot.Containers, v => v.Id,
            (v, x, _, _) => v with { Snapshot = v.Snapshot with { Containers = x } }, position: v => v.Position, reuseByValue: true, shareEncoded: true),
        new Collection<BedSpot>(1014, v => v.Snapshot.Beds, v => v.Id,
            (v, x, _, _) => v with { Snapshot = v.Snapshot with { Beds = x } }, position: v => v.Position, reuseByValue: true, shareEncoded: true),
        new Collection<SeatSpot>(1016, v => v.Snapshot.Seats, v => v.Id,
            (v, x, _, _) => v with { Snapshot = v.Snapshot with { Seats = x } }, position: v => v.Position, reuseByValue: true, shareEncoded: true),
        new Collection<CageSpot>(1017, v => v.Snapshot.Cages, v => v.Id,
            (v, x, _, _) => v with { Snapshot = v.Snapshot with { Cages = x } }, position: v => v.Position, reuseByValue: true, shareEncoded: true),
        new Collection<WeatherRegionSnapshot>(9, v => v.Weather?.Regions ?? [], v => v.RegionId,
            (v, x, p, e) => v with { Weather = p ? new(v.Weather?.Time ?? default, x) { Enabled = e } : null },
            v => v.Weather is not null, v => v.Weather?.Enabled ?? false, reuseByValue: true, shareEncoded: true),
        new Collection<Meitou.Simulation.Production.CraftStationView>(1073, v => v.Snapshot.CraftStations, station => station.Site,
            (view, stations, _, _) => view with { Snapshot = view.Snapshot with { CraftStations = stations } }, reuseByValue: true),
        new Collection<Meitou.Simulation.Construction.BuildingSnapshot>(1002, v => v.Snapshot.Buildings, building => building.Id,
            (view, buildings, _, _) => view with { Snapshot = view.Snapshot with { Buildings = buildings } }, position: v => v.Position,
            sameValue: static (a, b) => ReferenceEquals(a, b) || (a.Materials.Count == 0 && b.Materials.Count == 0 && Equals(a, b))),
        new Collection<Meitou.Simulation.Production.OutpostSnapshot>(1075, v => v.Snapshot.OwnedTowns, town => town.Number.ToString(CultureInfo.InvariantCulture),
            (view, towns, _, _) => view with { Snapshot = view.Snapshot with { OwnedTowns = towns } }, position: v => v.Position, reuseByValue: true, shareEncoded: true),
        new CarrierFloorCollection(),
        new TerrainPatchCollection(),
        new MapPatchCollection(),
        new Collection<ContainerView>(1080, v => v.Snapshot.ContainerSections, c => c.Site,
            (view, sections, _, _) => view with { Snapshot = view.Snapshot with { ContainerSections = sections } }),
        new ModVisualCollection(), new ItemTagCollection(), ];
    internal static readonly IReadOnlySet<ushort> Ids = All.Select(s => s.Id).ToHashSet();

    /// <summary>
    /// Shared visuals have two independently revisioned records per logical identity; other collections retain one record per identity.
    /// </summary>
    internal static int MaximumKeys(ushort field) => field == 1068 ? ModVisualCollection.MaximumKeys : field == 1069 ? ItemTagCollection.BucketCount : field == 1078 ? Meitou.Simulation.Ground.WorldTerrain.MaxPatches : field == 1079 ? Meitou.Simulation.Ground.WorldMaps.MaxPatches * 3 : field == 1080 ? ShowContainers.MaximumSites : 65536;

    /// <summary>
    /// Internal fast path for collections that can skip re-encoding unchanged immutable items.
    /// </summary>
    internal interface IValueTrackingCollection
    {
        /// <summary>
        /// Captures the collection while reusing previously encoded payloads for unchanged items.
        /// </summary>
        (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items, Dictionary<string, object>? Values) CaptureTracked(
            WorldViewCodec codec, PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous,
            Dictionary<string, object>? previousValues, Action<string, ZoneCoordinate>? locate);
    }

    sealed class Collection<T>(ushort id, Func<PlayerWorldView, IReadOnlyList<T>> get, Func<T, string> key,
        Func<PlayerWorldView, IReadOnlyList<T>, bool, bool, PlayerWorldView> set, Func<PlayerWorldView, bool>? present = null,
        Func<PlayerWorldView, bool>? enabled = null, Func<T, byte[]>? encode = null, Func<byte[], T>? decode = null,
        Func<T, Vector3>? position = null, bool reuseByValue = false, bool shareEncoded = false, Func<T, T, bool>? sameValue = null)
        : IGameCollection, IValueTrackingCollection
    {
        public ushort Id => id;

        /// <summary>
        /// Encodes collection entries in view order and reports the field, key and world tick of a duplicate.
        /// </summary>
        public (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items) Capture(
            WorldViewCodec codec, PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous, Action<string, ZoneCoordinate>? locate)
        {
            var (manifest, items, _) = CaptureTracked(codec, view, previous, null, locate);
            return (manifest, items);
        }

        /// <summary>
        /// Captures entries in view order, reusing prior or cross-player shared encoded payloads for unchanged immutable records.
        /// </summary>
        public (CollectionManifest Manifest, IReadOnlyList<(string Key, byte[] Value)> Items, Dictionary<string, object>? Values) CaptureTracked(
            WorldViewCodec codec, PlayerWorldView view, IReadOnlyDictionary<string, byte[]>? previous,
            Dictionary<string, object>? previousValues, Action<string, ZoneCoordinate>? locate)
        {
            var values = get(view);
            if (values.Count > 65536) throw new InvalidDataException("Collection exceeds record bound.");

            bool isPresent = present?.Invoke(view) ?? true;
            bool isEnabled = enabled?.Invoke(view) ?? true;
            if (values.Count == 0) return (new(isPresent, isEnabled, []), [], null);

            bool trackValues = reuseByValue || sameValue is not null;
            var seen = new HashSet<string>(values.Count, StringComparer.Ordinal);
            var keys = new string[values.Count];
            var entries = new (string Key, byte[] Value)[values.Count];
            var tracked = trackValues ? new Dictionary<string, object>(values.Count, StringComparer.Ordinal) : null;
            var shared = shareEncoded && !typeof(T).IsValueType ? SharedEncoded.GetOrCreateValue(codec) : null;
            for (int i = 0; i < values.Count; i++)
            {
                var item = values[i];
                string itemKey = key(item);
                ValidateKey(itemKey);
                if (!seen.Add(itemKey))
                    throw new InvalidDataException($"Duplicate keyed collection identity in {GameStatePublisher.ComponentName(Id)} ({Id}) "
                        + $"at tick {view.Snapshot.Tick}: {System.Text.Json.JsonSerializer.Serialize(itemKey)}.");

                keys[i] = itemKey;
                byte[] encoded = EncodeItem(codec, item, itemKey, previous, previousValues, shared);
                entries[i] = (itemKey, encoded);
                if (tracked is not null && item is not null) tracked[itemKey] = item;
                if (locate is not null && position?.Invoke(item) is { } at)
                    locate(itemKey, WorldLayout.ZoneOf(at.X, at.Z));
            }

            return (new(isPresent, isEnabled, keys), entries, tracked);
        }

        /// <summary>
        /// Reuses the prior or cross-player shared encoding when the item is unchanged, otherwise encodes it.
        /// </summary>
        byte[] EncodeItem(WorldViewCodec codec, T item, string itemKey, IReadOnlyDictionary<string, byte[]>? previous,
            Dictionary<string, object>? previousValues, ConditionalWeakTable<object, byte[]>? shared)
        {
            if (previous is not null && previousValues is not null && previousValues.TryGetValue(itemKey, out var priorObj)
                && priorObj is T priorItem && IsUnchanged(priorItem, item) && previous.TryGetValue(itemKey, out var priorBytes))
                return priorBytes;

            if (shared is not null && item is not null)
                return shared.GetValue(item, obj => EncodeRaw(codec, (T)obj));

            return EncodeRaw(codec, item);
        }

        /// <summary>
        /// Checks whether two immutable collection items are guaranteed to serialize identically.
        /// </summary>
        bool IsUnchanged(T prior, T current) => sameValue is not null
            ? sameValue(prior, current)
            : reuseByValue && EqualityComparer<T>.Default.Equals(prior, current);

        /// <summary>
        /// Encodes a single item using the custom encoder or compressed JSON.
        /// </summary>
        byte[] EncodeRaw(WorldViewCodec codec, T item) => encode?.Invoke(item) ?? JsonComponentCompression.Encode(codec, item);

        public object Decode(WorldViewCodec codec, string expectedKey, byte[] value)
        {
            var item = decode is null ? JsonComponentCompression.Decode<T>(codec, value) : decode(value);
            if (key(item) != expectedKey)
                throw new InvalidDataException("Keyed value identity does not match its envelope.");
            return item!;
        }

        public PlayerWorldView Build(PlayerWorldView view, GameCollectionState state) => set(view, state.Manifest.Keys.Where(k => state.Items.TryGetValue(k, out var item) && item.Value is not null).Select(k => (T)state.Items[k].Value!).ToArray(), state.Manifest.Present, state.Manifest.Enabled);
    }

    internal const int MaxKeyBytes = 1026;

    internal static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
            throw new InvalidDataException("Invalid keyed collection identity.");
    }

    internal static byte[] Entry(string key, byte[] value)
    {
        int nameLength = Encoding.UTF8.GetByteCount(key);
        byte[] bytes = new byte[2 + nameLength + value.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)nameLength);
        Encoding.UTF8.GetBytes(key, bytes.AsSpan(2, nameLength));
        value.AsSpan().CopyTo(bytes.AsSpan(2 + nameLength));
        return bytes;
    }

    internal static (string Key, byte[] Value) ReadEntry(byte[] bytes)
    {
        if (bytes.Length < 3)
            throw new InvalidDataException("Truncated keyed entry.");
        int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        if (length > MaxKeyBytes || length > bytes.Length - 2)
            throw new InvalidDataException("Invalid keyed entry bounds.");
        string key = StrictUtf8.GetString(bytes, 2, length);
        ValidateKey(key);
        return (key, bytes.AsSpan(2 + length).ToArray());
    }

    /// <summary>
    /// The wire or expanded byte budget of one upsert, including its key. Shared visuals are exact binary; other collections use JSON.
    /// </summary>
    internal static int ExpandedEntrySize(ushort field, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 3) throw new InvalidDataException("Truncated keyed entry.");

        int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        if (length > MaxKeyBytes || length >= bytes.Length - 2)
            throw new InvalidDataException("Invalid keyed entry bounds.");

        return 2 + length + ExpandedItemSize(field, bytes[(2 + length)..]);
    }

    /// <summary>
    /// Binary visual and tag records have no nested JSON compression; their complete publication may use its bounded compression envelope.
    /// </summary>
    internal static int ExpandedItemSize(ushort field, ReadOnlySpan<byte> bytes) => field == 1078 ? TerrainPatchCodec.ExpandedSize(bytes)
        : field == 1079 ? MapPatchCodec.ExpandedSize(bytes)
        : field is 1068 or 1069 or 1077 ? bytes.Length
        : Math.Max(bytes.Length, JsonComponentCompression.DecodedLength(bytes));

    internal static byte[] EncodeManifest(CollectionManifest manifest, int maximumKeys = 65536)
    {
        int count = manifest.Keys.Count;
        if (count > maximumKeys)
            throw new InvalidDataException("Collection exceeds record bound.");

        long[]? pooledInts = count > 0 ? ArrayPool<long>.Shared.Rent(count) : null;
        try
        {
            bool integerKeys = pooledInts is not null && TryParseIntegerKeys(manifest.Keys, pooledInts, count);
            var buffer = new ArrayBufferWriter<byte>(integerKeys ? 32 : Math.Min(65536, 8 + count * 16));
            WriteByte(buffer, 1);
            byte flags = (byte)((manifest.Present ? 1 : 0) | (manifest.Enabled ? 2 : 0) | (integerKeys ? 4 : 0));
            WriteByte(buffer, flags);
            Write7BitEncodedInt(buffer, count);
            if (integerKeys)
                WriteIntegerRuns(buffer, pooledInts!.AsSpan(0, count));
            else
                WriteStringKeys(buffer, manifest.Keys);

            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            if (pooledInts is not null) ArrayPool<long>.Shared.Return(pooledInts);
        }
    }

    /// <summary>
    /// Parses non-negative canonical decimal keys into <paramref name="destination"/>; returns false on any non-canonical key.
    /// </summary>
    static bool TryParseIntegerKeys(IReadOnlyList<string> keys, long[] destination, int count)
    {
        for (int i = 0; i < count; i++)
        {
            string key = keys[i];
            if (!long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                || value < 0 || value.ToString(CultureInfo.InvariantCulture) != key)
                return false;

            destination[i] = value;
        }

        return true;
    }

    /// <summary>
    /// Writes zigzag-delta run-length encoded integer keys matching <see cref="DecodeManifest"/>.
    /// </summary>
    static void WriteIntegerRuns(ArrayBufferWriter<byte> buffer, ReadOnlySpan<long> ints)
    {
        int runCount = 0;
        for (int i = 0; i < ints.Length;)
        {
            int extra = 0;
            while (i + 1 + extra < ints.Length && ints[i + extra] < long.MaxValue && ints[i + 1 + extra] == ints[i + extra] + 1)
                extra++;
            runCount++;
            i += 1 + extra;
        }

        Write7BitEncodedInt(buffer, runCount);
        long prevEnd = 0;
        for (int i = 0; i < ints.Length;)
        {
            long start = ints[i];
            int extra = 0;
            while (i + 1 + extra < ints.Length && ints[i + extra] < long.MaxValue && ints[i + 1 + extra] == ints[i + extra] + 1)
                extra++;
            long delta = start - prevEnd;
            ulong zigzag = (ulong)((delta << 1) ^ (delta >> 63));
            Write7BitEncodedInt64(buffer, unchecked((long)zigzag));
            Write7BitEncodedInt(buffer, extra);
            prevEnd = start + extra;
            i += 1 + extra;
        }
    }

    /// <summary>
    /// Writes length-prefixed strict UTF-8 string keys without intermediate byte arrays.
    /// </summary>
    static void WriteStringKeys(ArrayBufferWriter<byte> buffer, IReadOnlyList<string> keys)
    {
        for (int i = 0; i < keys.Count; i++)
        {
            string key = keys[i];
            ValidateKey(key);
            int byteCount = StrictUtf8.GetByteCount(key);
            Write7BitEncodedInt(buffer, byteCount);
            Span<byte> dest = buffer.GetSpan(byteCount);
            int written = StrictUtf8.GetBytes(key, dest);
            buffer.Advance(written);
        }
    }

    /// <summary>
    /// Appends a single byte to the buffer writer.
    /// </summary>
    static void WriteByte(ArrayBufferWriter<byte> buffer, byte value)
    {
        buffer.GetSpan(1)[0] = value;
        buffer.Advance(1);
    }

    /// <summary>
    /// Appends a 7-bit encoded 32-bit integer identical to <see cref="BinaryWriter.Write7BitEncodedInt"/>.
    /// </summary>
    static void Write7BitEncodedInt(ArrayBufferWriter<byte> buffer, int value)
    {
        uint remaining = (uint)value;
        Span<byte> span = buffer.GetSpan(5);
        int written = 0;
        while (remaining > 0x7Fu)
        {
            span[written++] = (byte)(remaining | ~0x7Fu);
            remaining >>= 7;
        }

        span[written++] = (byte)remaining;
        buffer.Advance(written);
    }

    /// <summary>
    /// Appends a 7-bit encoded 64-bit integer identical to <see cref="BinaryWriter.Write7BitEncodedInt64"/>.
    /// </summary>
    static void Write7BitEncodedInt64(ArrayBufferWriter<byte> buffer, long value)
    {
        ulong remaining = (ulong)value;
        Span<byte> span = buffer.GetSpan(10);
        int written = 0;
        while (remaining > 0x7Fu)
        {
            span[written++] = (byte)((uint)remaining | ~0x7Fu);
            remaining >>= 7;
        }

        span[written++] = (byte)remaining;
        buffer.Advance(written);
    }

    internal static CollectionManifest DecodeManifest(byte[] bytes, int maximumKeys = 65536)
    {
        if (bytes.Length < 3 || bytes[0] != 1 || (bytes[1] & ~0x07) != 0)
            throw new InvalidDataException("Invalid collection manifest header.");
        bool present = (bytes[1] & 1) != 0, enabled = (bytes[1] & 2) != 0, integerKeys = (bytes[1] & 4) != 0;
        using var stream = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(stream);
        try
        {
            _ = reader.ReadByte();
            _ = reader.ReadByte();
            int count = reader.Read7BitEncodedInt();
            if (count < 0 || count > maximumKeys || (count == 0 && integerKeys))
                throw new InvalidDataException("Invalid collection manifest count.");
            var keys = new string[count];
            if (integerKeys)
            {
                int runs = reader.Read7BitEncodedInt();
                if (runs <= 0 || runs > count)
                    throw new InvalidDataException("Invalid collection manifest runs.");
                long prevEnd = 0;
                int index = 0;
                for (int r = 0; r < runs; r++)
                {
                    ulong zigzag = unchecked((ulong)reader.Read7BitEncodedInt64());
                    long delta = (long)(zigzag >> 1) ^ -(long)(zigzag & 1UL);
                    int extra = reader.Read7BitEncodedInt();
                    Int128 start128 = (Int128)prevEnd + delta;
                    if (extra < 0 || extra > count - 1 - index || start128 < 0 || start128 + extra > long.MaxValue)
                        throw new InvalidDataException("Invalid collection manifest integer run.");
                    long start = (long)start128;
                    for (int j = 0; j <= extra; j++)
                        keys[index++] = (start + j).ToString(CultureInfo.InvariantCulture);
                    prevEnd = start + extra;
                }

                if (index != count)
                    throw new InvalidDataException("Incomplete collection manifest runs.");
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int len = reader.Read7BitEncodedInt();
                    if (len <= 0 || len > 1024 || len > stream.Length - stream.Position)
                        throw new InvalidDataException("Invalid collection manifest key length.");
                    keys[i] = StrictUtf8.GetString(reader.ReadBytes(len));
                }
            }

            if (stream.Position != stream.Length)
                throw new InvalidDataException("Trailing collection manifest bytes.");
            return new(present, enabled, keys);
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Truncated collection manifest.", e);
        }
        catch (FormatException e)
        {
            throw new InvalidDataException("Invalid collection manifest varint.", e);
        }
        catch (DecoderFallbackException e)
        {
            throw new InvalidDataException("Invalid UTF-8 in collection manifest.", e);
        }
    }
}

public sealed partial class GameStatePublisher
{
    readonly Dictionary<ushort, EncodedCollection> _collections = new();
    /// <summary>
    /// Definitions and membership announced through ordered lifecycle delivery, independent of newer values captured into delayed bulk.
    /// The initial baseline seeds both ledgers under its Ready transaction.
    /// </summary>
    readonly Dictionary<string, ulong> _criticalVisualDefinitions = new(StringComparer.Ordinal);
    CollectionManifest? _criticalVisualMembership;
    /// <summary>
    /// Ordinary bulk can encode A, then B, then A before lifecycle capture. A lane-local dirty fence reasserts the latest value despite equality.
    /// </summary>
    readonly HashSet<string> _criticalVisualDirty = new(StringComparer.Ordinal);
    bool _criticalVisualMembershipDirty;
    sealed class EncodedCollection(CollectionManifest manifest, Dictionary<string, byte[]> items, Dictionary<string, object>? values = null)
    {
        internal CollectionManifest Manifest = manifest;
        internal Dictionary<string, byte[]> Items = items;
        internal Dictionary<string, object>? Values = values;
    }

    long CaptureCollections(PlayerWorldView view, Action<byte, ushort, byte[], ZoneCoordinate?> add, bool measureZones = false, ushort? onlyField = null)
    {
        long total = 0;
        var locations = measureZones ? new Dictionary<string, ZoneCoordinate>(StringComparer.Ordinal) : null;
        Action<string, ZoneCoordinate>? locate = locations is null ? null : locations.Add;
        foreach (var schema in GameCollectionSchema.All)
        {
            if (schema.Id is TerrainPatchPublication.Field or MapPatchPublication.Field) continue;
            if (onlyField is { } field && field != schema.Id) continue;

            _collections.TryGetValue(schema.Id, out var previousCollection);
            locations?.Clear();
            CollectionManifest capturedManifest;
            IReadOnlyList<(string Key, byte[] Value)> capturedItems;
            Dictionary<string, object>? capturedValues = null;
            if (schema is GameCollectionSchema.IValueTrackingCollection tracked)
            {
                (capturedManifest, capturedItems, capturedValues) = tracked.CaptureTracked(codec, view, previousCollection?.Items, previousCollection?.Values, locate);
            }
            else
            {
                var raw = schema.Capture(codec, view, previousCollection?.Items, locate);
                capturedManifest = raw.Manifest;
                capturedItems = raw.Items;
            }

            bool criticalVisuals = schema.Id == 1068 && onlyField == 1068;
            bool changedMembership = previousCollection is null || !SameManifest(capturedManifest, previousCollection.Manifest);
            if (schema.Id == 1068 && !criticalVisuals && _sequence != 1 && changedMembership) _criticalVisualMembershipDirty = true;
            bool announceVisualMembership = criticalVisuals && (_criticalVisualMembershipDirty || !SameManifest(capturedManifest, _criticalVisualMembership));

            // Fast path: empty unchanged collection needs no dictionary or item iteration.
            if (capturedItems.Count == 0 && previousCollection is { Items.Count: 0 } && !changedMembership && !announceVisualMembership)
            {
                total += 16 + 19;
                if (total > GameStateWire.MaximumBytes)
                    throw new InvalidDataException("Keyed collection capture exceeds bulk bound.");
                if (schema.Id == 1068) RememberVisualDefinitions(previousCollection.Items, capturedManifest, criticalVisuals || _sequence == 1);
                continue;
            }

            var current = new Dictionary<string, byte[]>(capturedItems.Count, StringComparer.Ordinal);
            for (int i = 0; i < capturedItems.Count; i++)
                current[capturedItems[i].Key] = capturedItems[i].Value;

            byte[]? encodedManifest = null;
            if (changedMembership || announceVisualMembership)
            {
                encodedManifest = GameCollectionSchema.EncodeManifest(capturedManifest, GameCollectionSchema.MaximumKeys(schema.Id));
                add(6, schema.Id, encodedManifest, null);
            }

            total += (encodedManifest?.Length ?? 16) + 19;
            for (int i = 0; i < capturedItems.Count; i++)
            {
                var item = capturedItems[i];
                total += GameCollectionSchema.ExpandedItemSize(schema.Id, item.Value) + Encoding.UTF8.GetByteCount(item.Key) + 21L;
            }
            if (total > GameStateWire.MaximumBytes)
                throw new InvalidDataException("Keyed collection capture exceeds bulk bound.");

            for (int i = 0; i < capturedItems.Count; i++)
            {
                var item = capturedItems[i];
                bool changed = previousCollection is null || !previousCollection.Items.TryGetValue(item.Key, out var old)
                    || (!ReferenceEquals(old, item.Value) && !old.AsSpan().SequenceEqual(item.Value));
                if (schema.Id == 1068 && !criticalVisuals && _sequence != 1 && changed) _criticalVisualDirty.Add(item.Key);
                if (changed || criticalVisuals && (NeedsVisualDefinition(item.Key, item.Value) || _criticalVisualDirty.Contains(item.Key)))
                    add(7, schema.Id, GameCollectionSchema.Entry(item.Key, item.Value),
                        locations?.TryGetValue(item.Key, out var location) == true ? location : null);
            }

            // Transient visuals withdraw through their complete manifest. Separate removals would break the complete old manifest while
            // a large critical burst is still delivering its new entries, and would retain redundant per-event deletion tombstones.
            if (previousCollection is not null && schema.Id is not (1068 or 1069))
            {
                foreach (var key in previousCollection.Items.Keys)
                {
                    if (current.ContainsKey(key)) continue;
                    total += Encoding.UTF8.GetByteCount(key) + 21L;
                    if (total > GameStateWire.MaximumBytes)
                        throw new InvalidDataException("Keyed collection capture exceeds bulk bound.");
                    add(8, schema.Id, GameCollectionSchema.Entry(key, []), null);
                }
            }

            _collections[schema.Id] = new(capturedManifest, current, capturedValues);
            if (schema.Id == 1068) RememberVisualDefinitions(current, capturedManifest, criticalVisuals || _sequence == 1);
        }

        return total;
    }

    /// <summary>
    /// Membership equality does not depend on allocation identity.
    /// </summary>
    static bool SameManifest(CollectionManifest value, CollectionManifest? previous) => previous is not null
        && value.Present == previous.Present && value.Enabled == previous.Enabled && value.Keys.SequenceEqual(previous.Keys);

    /// <summary>
    /// A dynamic reading may have been captured after its definition entered ordinary bulk. The lifecycle lane must declare both together.
    /// </summary>
    bool NeedsVisualDefinition(string key, byte[] value)
    {
        string definition = ModVisualCollection.IsDefinition(key) ? key : ModVisualCollection.Partner(key);
        return _criticalVisualDefinitions.GetValueOrDefault(definition) != ModVisualCodec.DefinitionVersion(value);
    }

    /// <summary>
    /// Commits only the lane's own declarations and discards departed identities, so transient effects cannot grow this ledger indefinitely.
    /// </summary>
    void RememberVisualDefinitions(Dictionary<string, byte[]> current, CollectionManifest membership, bool announced)
    {
        foreach (string key in _criticalVisualDefinitions.Keys.Where(key => !current.ContainsKey(key)).ToArray())
            _criticalVisualDefinitions.Remove(key);
        _criticalVisualDirty.RemoveWhere(key => !current.ContainsKey(key));
        if (!announced) return;
        foreach (var item in current)
            if (ModVisualCollection.IsDefinition(item.Key)) _criticalVisualDefinitions[item.Key] = ModVisualCodec.DefinitionVersion(item.Value);
        _criticalVisualMembership = membership;
        _criticalVisualDirty.Clear();
        _criticalVisualMembershipDirty = false;
    }
}

public sealed partial class GameStateReplica
{
    readonly Dictionary<ushort, GameCollectionState> _collections = new();
    void ApplyCollection(byte kind, ulong entity, uint generation, ushort field, byte[] value, ulong revision)
    {
        if (entity != 0 || generation != 0 || !GameCollectionSchema.Ids.Contains(field))
            throw new InvalidDataException("Invalid collection scope or generation.");
        var schema = GameCollectionSchema.All.Single(s => s.Id == field);
        if (!_collections.TryGetValue(field, out var state))
            _collections[field] = state = new();
        if (kind == 6)
        {
            if (state.Revision > revision)
                return;
            byte[] digest = SHA256.HashData(value);
            if (state.Revision == revision)
            {
                if (!digest.AsSpan().SequenceEqual(state.ManifestDigest))
                    throw new InvalidDataException("Conflicting collection manifest.");
                return;
            }

            var manifest = GameCollectionSchema.DecodeManifest(value, GameCollectionSchema.MaximumKeys(field));
            if (field != 9 && (!manifest.Present || !manifest.Enabled) || !manifest.Present && manifest.Enabled)
                throw new InvalidDataException("Invalid collection presence flags.");
            if (manifest.Keys is null || manifest.Keys.Count > GameCollectionSchema.MaximumKeys(field) || manifest.Keys.Distinct(StringComparer.Ordinal).Count() != manifest.Keys.Count || !manifest.Present && manifest.Keys.Count != 0 || !manifest.Enabled && manifest.Keys.Count != 0)
                throw new InvalidDataException("Invalid collection manifest.");
            foreach (var key in manifest.Keys)
                GameCollectionSchema.ValidateKey(key);
            if (field == 1069) ItemTagCollection.ValidateManifest(manifest);
            state.Manifest = manifest;
            state.Revision = revision;
            state.ManifestDigest = digest;
            if (field == 1068)
            {
                state.VisualKeys = ModVisualCollection.ValidateManifest(manifest.Keys);
                foreach (var removed in state.Items.Where(pair => pair.Value.Revision <= revision && !state.VisualKeys.Contains(pair.Key)).ToArray())
                    state.Items.Remove(removed.Key);
                RebuildVisualPending(state);
                if (LiveCollectionItems() > 65536) throw new InvalidDataException("Keyed entry fence bound exceeded.");
            }
            _revisions[(0, field)] = revision;
            _valueDigests[(0, field)] = digest;
        }
        else
        {
            var entry = GameCollectionSchema.ReadEntry(value);
            bool terrain = field is TerrainPatchPublication.Field or MapPatchPublication.Field;
            // A newer manifest already withdrew this transient ID. Its global revision fences late bulk without keeping one tombstone per effect.
            if (field == 1068 && state.Revision >= revision && !state.VisualKeys.Contains(entry.Key)) return;
            if (field == 1069 && !ItemTagCollection.Accepts(state, entry.Key, revision)) return;
            if (terrain && revision < state.Revision) return;
            state.Items.TryGetValue(entry.Key, out var old);
            if (old.Revision > revision)
                return;
            byte[] digest = SHA256.HashData(value);
            if (old.Revision == revision)
            {
                if (!digest.AsSpan().SequenceEqual(old.Digest))
                    throw new InvalidDataException("Conflicting keyed entry revision.");
                return;
            }

            bool pendingVisual = field == 1068 && !state.VisualKeys.Contains(entry.Key);
            bool tagBucket = field == 1069 && ItemTagCollection.IsBucket(entry.Key);
            if (terrain && !state.Items.ContainsKey(entry.Key) && state.Items.Count >= 2 * GameCollectionSchema.MaximumKeys(field))
                throw new InvalidDataException("Terrain staging exceeds collection bounds.");
            if (field != 1068 && !terrain && !tagBucket && LiveCollectionItems() >= 65536 && !state.Items.ContainsKey(entry.Key))
                throw new InvalidDataException("Keyed entry fence bound exceeded.");
            if (kind == 8 && entry.Value.Length != 0 || kind == 7 && entry.Value.Length == 0)
                throw new InvalidDataException("Invalid keyed entry operation.");
            int bytes = checked(value.Length + 19);
            if (pendingVisual) ReserveVisualPending(state, entry.Key, bytes);
            if (field == 1069)
            {
                if (kind != 7) throw new InvalidDataException("Item tags withdraw through bucket membership.");
                ItemTagCollection.Apply(state, entry.Key, schema.Decode(codec, entry.Key, entry.Value), revision, digest, bytes);
            }
            else
                state.Items[entry.Key] = (revision, kind == 7 ? schema.Decode(codec, entry.Key, entry.Value) : null, digest, bytes);
        }
    }

    /// <summary>
    /// Visual and terrain entries staged ahead of their manifest have separate staging bounds.
    /// </summary>
    int LiveCollectionItems() => _collections.Sum(pair => pair.Key switch
    {
        1068 => pair.Value.VisualKeys.Count / 2,
        1069 => pair.Value.Items.Count - pair.Value.ItemTagBuckets,
        TerrainPatchPublication.Field or MapPatchPublication.Field => pair.Value.Manifest.Keys.Count,
        _ => pair.Value.Items.Count,
    });

    /// <summary>
    /// A complete new manifest may activate staged entries, retire old live values or leave newer out-of-scope entries pending.
    /// This linear pass runs once per membership change, never for every upsert in a large burst.
    /// </summary>
    static void RebuildVisualPending(GameCollectionState state)
    {
        state.VisualPendingSizes.Clear();
        state.VisualPendingBytes = 0;
        state.VisualPendingCount = 0;
        foreach (var item in state.Items)
            if (!state.VisualKeys.Contains(item.Key)) ReserveVisualPending(state, item.Key, item.Value.Bytes);
    }

    /// <summary>
    /// Reserves the exact staged entry envelope before decoding. A valid replacement can stage one full next collection while keeping
    /// the old manifest complete, without extending either the 65536 live-identity limit or the 32 MiB pending-byte limit.
    /// </summary>
    static void ReserveVisualPending(GameCollectionState state, string key, int bytes)
    {
        long total = state.VisualPendingBytes - state.VisualPendingSizes.GetValueOrDefault(key) + bytes;
        string partner = ModVisualCollection.Partner(key);
        bool newIdentity = !state.VisualPendingSizes.ContainsKey(key) && !state.VisualPendingSizes.ContainsKey(partner);
        if (total > GameStateWire.MaximumBytes || newIdentity && state.VisualPendingCount >= 65536)
            throw new InvalidDataException("Shared visual staging exceeds collection bounds.");
        if (newIdentity) state.VisualPendingCount++;
        state.VisualPendingSizes[key] = bytes;
        state.VisualPendingBytes = total;
    }

    void RefreshCollections(bool requireComplete)
    {
        foreach (var schema in GameCollectionSchema.All)
            if (_collections.TryGetValue(schema.Id, out var state) && state.Revision != 0)
            {
                bool terrain = schema.Id == TerrainPatchPublication.Field;
                bool maps = schema.Id == MapPatchPublication.Field;
                if (terrain && state.Revision <= state.AppliedTerrainRevision) continue;
                if (maps && state.Revision <= state.AppliedMapRevision) continue;
                if (requireComplete && state.Manifest.Keys.Any(k => !state.Items.TryGetValue(k, out var item) || item.Value is null))
                    throw new InvalidDataException("Incomplete keyed collection baseline.");
                if ((terrain || maps) && LiveCollectionItems() > 65536) throw new InvalidDataException("Keyed entry fence bound exceeded.");
                _view = schema.Build(_view!, state);
                if (terrain) CommitTerrainManifest(state);
                if (maps)
                {
                    CommitTerrainManifest(state);
                    state.AppliedMapRevision = state.Revision;
                }
            }
    }

    /// <summary>
    /// Keeps the committed keys and any entries already staged for a later manifest.
    /// </summary>
    static void CommitTerrainManifest(GameCollectionState state)
    {
        var keys = state.Manifest.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var pair in state.Items.Where(pair => pair.Value.Revision < state.Revision && !keys.Contains(pair.Key)).ToArray())
            state.Items.Remove(pair.Key);
        state.AppliedTerrainRevision = state.Revision;
    }
}
