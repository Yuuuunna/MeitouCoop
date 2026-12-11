using System.Text;
using Meitou.Data.World;

namespace Meitou.Networking.VNext;

/// <summary>
/// Sends a frozen terrain set in bounded batches. Its manifest commits the set after all changed entries have been sent.
/// </summary>
sealed class TerrainPatchPublication
{
    /// <summary>
    /// The keyed terrain field in the game state schema.
    /// </summary>
    internal const ushort Field = 1078;

    /// <summary>
    /// The last sent data for each key, including the timestamp used to coalesce large updates.
    /// </summary>
    readonly Dictionary<string, (ulong Hash, long SentAt)> _sent = new(StringComparer.Ordinal);

    /// <summary>
    /// The last committed manifest's keys, in patch precedence order.
    /// </summary>
    string[]? _committed;

    /// <summary>
    /// The target terrain and the next patch to consider while the publication is incomplete.
    /// </summary>
    (TerrainPatches Patches, int Next, bool Changed)? _pending;

    /// <summary>
    /// Whether another bulk transfer is needed to commit the current terrain set.
    /// </summary>
    internal bool Pending => _pending is not null;

    /// <summary>
    /// Freezes the terrain from the current authority capture until its manifest is sent.
    /// </summary>
    internal void Begin(TerrainPatches patches) => _pending = (patches, 0, false);

    /// <summary>
    /// Adds changed entries within the remaining byte budget, followed by the complete manifest if it fits.
    /// </summary>
    internal void Append(long budget, TimeProvider clock, Action<byte, ushort, byte[], TerrainPatch?> add)
    {
        if (_pending is not { } pending) return;

        var all = pending.Patches.All;
        long now = clock.GetTimestamp();
        while (pending.Next < all.Count)
        {
            var patch = all[pending.Next];
            var bytes = EncodeChange(patch, now, clock);
            if (bytes is not null)
            {
                GameCollectionSchema.ValidateKey(patch.Id);
                int size = 21 + Encoding.UTF8.GetByteCount(patch.Id) + TerrainPatchCodec.ExpandedSize(bytes);
                if (size > budget)
                {
                    _pending = pending;
                    return;
                }

                add(7, Field, GameCollectionSchema.Entry(patch.Id, bytes), patch);
                _sent[patch.Id] = (patch.Hash, now);
                pending.Changed = true;
                budget -= size;
            }

            pending.Next++;
        }

        var keys = all.Select(patch => patch.Id).ToArray();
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
    /// Encodes the ordered list of patch keys in force.
    /// </summary>
    internal static byte[] Manifest(IReadOnlyList<string> keys) =>
        GameCollectionSchema.EncodeManifest(new(true, true, keys), GameCollectionSchema.MaximumKeys(Field));

    /// <summary>
    /// Skips unchanged keys and coalesces repeated writes to already published large patches.
    /// </summary>
    byte[]? EncodeChange(TerrainPatch patch, long now, TimeProvider clock)
    {
        bool sent = _sent.TryGetValue(patch.Id, out var prior);
        if (sent && prior.Hash == patch.Hash) return null;

        var fresh = TerrainPatchCodec.Encode(patch);
        if (sent && fresh.Length > TerrainPatchCodec.LargePatchBytes
            && clock.GetElapsedTime(prior.SentAt, now) < TerrainPatchCodec.LargePatchInterval) return null;

        return fresh;
    }
}
