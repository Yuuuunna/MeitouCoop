using Meitou.Data.Parity;
using Meitou.Game.Multiplayer;
using Meitou.Localisation;
using Meitou.ModSync;
using Meitou.Steam;

namespace Meitou.Game.Host.Replica;

/// <summary>
/// How a <see cref="ModSyncRun"/> ended: <paramref name="Problem"/> is why it could not finish (null when it did), <paramref name="Mismatched"/> the
/// mods whose files on disk are still not the server's after a Workshop download, and <see cref="PreparedSession"/> the isolated session paths when
/// synced directly from the server (<c>--share-mods</c>).
/// </summary>
/// <param name="Problem">Why the sync could not deliver the items, else null.</param>
/// <param name="Mismatched">The mods downloaded that do not match the server's digests.</param>
sealed record ModSyncOutcome(string? Problem, IReadOnlyList<(string Name, string Problem)> Mismatched)
{
    /// <summary>
    /// Materialized isolated session directory and <c>mods.cfg</c> when synced directly from a <c>--share-mods</c> server; null for Workshop sync.
    /// </summary>
    public PreparedModSession? PreparedSession { get; init; }

    /// <summary>
    /// Whether every item arrived and matches the server's files.
    /// </summary>
    public bool Succeeded => Problem is null && Mismatched.Count == 0;
}

/// <summary>
/// Synchronizes a joining client's mods to match a server's <see cref="ModParityRefusal"/>:
/// prefers direct server-to-client SHA-256 verified mod sync into <c>&lt;data&gt;/server-mods/library/</c> and an isolated session folder
/// (<c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;/</c>) when the server has <c>--share-mods</c> enabled, and falls back to the 1-click Steam
/// Workshop subscription flow (<see cref="WorkshopSubscribeProcess"/>) when direct mod sharing is disabled.
/// </summary>
static class ModSyncRun
{
    /// <summary>
    /// Starts the sync of <paramref name="refusal"/> on a worker; the task ends when the mods are downloaded and verified.
    /// </summary>
    public static Task<ModSyncOutcome> Start(ModParityRefusal refusal) => Task.Run(() => Run(refusal));

    /// <summary>
    /// Runs either direct server-to-client sync or Steam Workshop sync depending on <paramref name="refusal"/>.
    /// </summary>
    static async Task<ModSyncOutcome> Run(ModParityRefusal refusal)
    {
        try
        {
            if (refusal.CanSyncDirectly) return await SyncDirect(refusal);
            return await SyncWorkshop(refusal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return Failed(e.Message);
        }
    }

    /// <summary>
    /// Selectively downloads missing/changed mod files directly from the server by SHA-256 and materializes the isolated session mod directory.
    /// </summary>
    static async Task<ModSyncOutcome> SyncDirect(ModParityRefusal refusal)
    {
        var prepared = await DirectServerModSync.SyncSessionAsync(
            refusal.Install,
            refusal.Address,
            refusal.Transport,
            refusal.DirectShare!,
            progress: null,
            CancellationToken.None);
        Console.WriteLine($"mods      direct sync ready: {prepared.DownloadedMods} downloaded, {prepared.ReusedMods} reused -> {prepared.SessionModsDirectory}");
        return new ModSyncOutcome(null, []) { PreparedSession = prepared };
    }

    /// <summary>
    /// Subscribes, waits for Steam Workshop and checks the files.
    /// </summary>
    static async Task<ModSyncOutcome> SyncWorkshop(ModParityRefusal refusal)
    {
        string? library = SteamApiLibrary.Find(refusal.Install, out string? skipped);
        if (library is null) return Failed(Loc.Tr("Steam's library was not found: {1}", skipped ?? ""));

        var ids = refusal.Plan.Downloads.Select(d => d.WorkshopId).ToList();
        var result = await WorkshopSubscribeProcess.RunAsync(library, ids);
        if (Problem(result) is { } problem) return Failed(problem);

        var mismatched = ModSyncVerifier.Verify(refusal.Install, refusal.Server, refusal.Plan);
        return new ModSyncOutcome(null, mismatched);
    }

    /// <summary>
    /// Why Steam did not deliver every item (the first item's reason; "still downloading" for one not installed yet), or null when it did.
    /// </summary>
    static string? Problem(WorkshopSubscribeResult result)
    {
        if (result.Problem is not null) return result.Problem;
        if (result.Items.FirstOrDefault(i => i.Problem is not null) is { } refused) return $"{refused.Id}: {refused.Problem}";

        return result.Items.Any(i => !i.Installed) ? Loc.Tr("Steam is still downloading the items. Try again in a moment.") : null;
    }

    /// <summary>
    /// An outcome for a sync that did not finish.
    /// </summary>
    static ModSyncOutcome Failed(string problem) => new(problem, []);
}
