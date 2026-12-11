using System.Text;
using Meitou.Data.World;

namespace Meitou.Networking.VNext;

/// <summary>
/// Sends a frozen <see cref="GroundMaps"/> set in bounded batches. Its manifest commits the set after all changed entries have been sent.
/// </summary>
sealed class MapPatchPublication
{
    /// <summary>
    /// The keyed map-patch field in the game state schema.
    /// </summary>
    internal const ushort Field = 1079;

    /// <summary>
    /// The last sent data for each key, including the timestamp used to coalesce large updates.
    /// </summary>
    readonly Dictionary<string, (ulong Hash, long SentAt)> _sent = new(StringComparer.Ordinal);

    /// <summary>
    /// The last committed manifest's keys, in patch precedence order.
    /// </summary>
    string[]? _committed;

    /// <summary>
    /// The target map patches and the next entry to consider while the publication is incomplete.
    /// </summary>
    ((string Key, MapPatch Patch)[] Entries, int Next, bool Changed)? _pending;

    /// <summary>
    /// Whether another bulk transfer is needed to commit the current map patch set.
    /// </summary>
    internal bool Pending => _pending is not null;

    /// <summary>
    /// Freezes the map patches from the current authority capture until its manifest is sent.
    /// </summary>
    internal void Begin(GroundMaps maps)
    {
        var list = new List<(string Key, MapPatch Patch)>(maps.Paint.Count + maps.Biome.Count + maps.Area.Count);
        foreach (MapKind kind in (MapKind[])[MapKind.Paint, MapKind.Biome, MapKind.Area])
        {
            foreach (var patch in maps[kind].All)
                list.Add((MapPatchCodec.FormatKey(kind, patch.Id), patch));
        }
        _pending = (list.ToArray(), 0, false);
    }

    /// <summary>
    /// Adds changed entries within the remaining byte budget, followed by the complete manifest if it fits.
    /// </summary>
    internal void Append(long budget, TimeProvider clock, Action<byte, ushort, byte[], MapPatch?> add)
    {
        if (_pending is not { } pending) return;

        var all = pending.Entries;
        long now = clock.GetTimestamp();
        while (pending.Next < all.Length)
        {
            var (key, patch) = all[pending.Next];
            var bytes = EncodeChange(key, patch, now, clock);
            if (bytes is not null)
            {
                GameCollectionSchema.ValidateKey(key);
                int size = 21 + Encoding.UTF8.GetByteCount(key) + MapPatchCodec.ExpandedSize(bytes);
                if (size > budget)
                {
                    _pending = pending;
                    return;
                }

                add(7, Field, GameCollectionSchema.Entry(key, bytes), patch);
                _sent[key] = (patch.Hash, now);
                pending.Changed = true;
                budget -= size;
            }

            pending.Next++;
        }

        var keys = new string[all.Length];
        for (int i = 0; i < all.Length; i++) keys[i] = all[i].Key;

        if (pending.Changed || _committed is null || !_committed.AsSpan().SequenceEqual(keys))
        {
            byte[] manifest = Manifest(keys);
            if (manifest.Length + 19 > budget)
            {
                _pending = pending;
                return;
            }

            add(6, Field, manifest, null);
            foreach (string removed in _sent.Keys.Except(keys, StringComparer.Ordinal).ToArray())
                _sent.Remove(removed);
            _committed = keys;
        }

        _pending = null;
    }

    /// <summary>
    /// Encodes the ordered list of map patch keys in force.
    /// </summary>
    internal static byte[] Manifest(IReadOnlyList<string> keys) =>
        GameCollectionSchema.EncodeManifest(new(true, true, keys), GameCollectionSchema.MaximumKeys(Field));

    /// <summary>
    /// Skips unchanged keys and coalesces repeated writes to already published large patches.
    /// </summary>
    byte[]? EncodeChange(string key, MapPatch patch, long now, TimeProvider clock)
    {
        bool sent = _sent.TryGetValue(key, out var prior);
        if (sent && prior.Hash == patch.Hash) return null;

        var fresh = MapPatchCodec.Encode(patch);
        if (sent && fresh.Length > MapPatchCodec.LargePatchBytes
            && clock.GetElapsedTime(prior.SentAt, now) < MapPatchCodec.LargePatchInterval) return null;

        return fresh;
    }
}
