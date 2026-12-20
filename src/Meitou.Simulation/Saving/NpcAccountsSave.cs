using System.Text.Json;
using Meitou.Data.Fcs;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Saving;

/// <summary>
/// Serialized NPC faction account entry persisted under <see cref="NpcAccountsSave.CameraKey"/>.
/// </summary>
/// <param name="FactionId">Stable faction record identifier.</param>
/// <param name="Money">Faction treasury balance in cats.</param>
/// <param name="Name">Optional runtime display name override.</param>
internal sealed record SavedNpcAccount(string FactionId, long Money, string? Name);

/// <summary>
/// Versioned JSON snapshot of <c>World._npcAccounts</c> stored on the save's <c>CAMERA</c> record (<c>meitou npc accounts</c>).
/// </summary>
/// <param name="Version">Schema version (1).</param>
/// <param name="Accounts">Ordered NPC faction accounts keyed by stable faction string id.</param>
internal sealed record NpcAccountsState(int Version, SavedNpcAccount[] Accounts);

/// <summary>
/// Persists and restores <c>World._npcAccounts</c> (NPC faction treasuries and display names) on the save's <c>CAMERA</c> record.
/// </summary>
internal static class NpcAccountsSave
{
    /// <summary>
    /// CAMERA string key storing the serialized <see cref="NpcAccountsState"/> JSON payload.
    /// </summary>
    public const string CameraKey = "meitou npc accounts";

    /// <summary>
    /// Writes non-empty NPC faction accounts to <paramref name="camera"/>, or removes the key when none exist.
    /// </summary>
    public static void WriteCamera(World world, PopulationData data, FcsRecord camera)
    {
        camera.Strings.Remove(CameraKey);
        var exported = world.ExportNpcAccounts();
        if (exported.Count == 0) return;

        var entries = new List<SavedNpcAccount>(exported.Count);
        foreach (var (faction, money, name) in exported)
        {
            if ((uint)faction >= (uint)data.Factions.Count) continue;
            entries.Add(new SavedNpcAccount(data.FactionRecord(faction).Id, money, name));
        }

        if (entries.Count == 0) return;
        camera.Strings[CameraKey] = JsonSerializer.Serialize(new NpcAccountsState(1, [.. entries]));
    }

    /// <summary>
    /// Restores persisted NPC faction accounts from <paramref name="camera"/> onto <paramref name="world"/> after
    /// <see cref="FactionCatalogueSave.PrepareCamera"/> has registered any runtime NPC factions.
    /// </summary>
    public static void ReadCamera(World world, PopulationData data, FcsRecord camera)
    {
        if (!camera.Strings.TryGetValue(CameraKey, out var text) || string.IsNullOrWhiteSpace(text)) return;

        var state = JsonSerializer.Deserialize<NpcAccountsState>(text)
            ?? throw new InvalidDataException("Missing NPC accounts payload.");
        if (state.Version != 1 || state.Accounts is null)
            throw new InvalidDataException("Unsupported NPC accounts payload version.");

        foreach (var entry in state.Accounts)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.FactionId)) continue;

            int faction = data.FactionIndex(entry.FactionId);
            if (faction >= 0) world.RestoreNpcAccount(faction, entry.Money, entry.Name);
        }
    }
}
