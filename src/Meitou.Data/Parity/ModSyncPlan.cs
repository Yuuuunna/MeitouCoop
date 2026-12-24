using Meitou.ModSync;

namespace Meitou.Data.Parity;

/// <summary>
/// One Steam Workshop item the client may fetch to match the server.
/// </summary>
/// <param name="WorkshopId">The item's id: the only thing a Workshop plan fetches from Steam.</param>
/// <param name="Name">The mod's name, to check its files against the server's after the download.</param>
/// <param name="IsCode">Whether it is a code mod: it runs C# code on the client's machine, so the player is told.</param>
public readonly record struct ModSyncDownload(ulong WorkshopId, string Name, bool IsCode);

/// <summary>
/// One private or customized mod the client may fetch directly from a mod-sharing server (<c>--share-mods</c> / <c>shareMods</c>) into its isolated
/// <c>&lt;data&gt;/server-mods/</c> cache without modifying local <c>mods/</c>.
/// </summary>
/// <param name="Name">The mod's stem name.</param>
/// <param name="VersionSha256">The deterministic SHA-256 version fingerprint advertised by the server's <see cref="DirectModCatalog"/>.</param>
/// <param name="TotalBytes">Total uncompressed bytes across all files of this mod version.</param>
/// <param name="IsCode">Whether the shared package executes C# code on the client and requires explicit user trust.</param>
public readonly record struct ModSyncDirectDownload(string Name, string VersionSha256, long TotalBytes, bool IsCode);

/// <summary>
/// What the client can do about the differences from a server (docs/replication.md "Mod parity"): Workshop items to subscribe/download, direct
/// server-shared mod packages when <c>shareMods</c> is enabled on the server, and any remaining differences nothing here can fix.
/// </summary>
/// <param name="Downloads">The Workshop items missing or out of date when Steam Workshop sync is used, once each, in the server's order.</param>
/// <param name="Unobtainable">The mods the server has that neither direct server mod sharing nor Steam Workshop can fetch.</param>
/// <param name="ChangesLoadOrder">Whether joining needs another load order (a mod to add, drop or move): the session's <c>mods.cfg</c> and a restart.</param>
/// <param name="CanJoinByPlan">Whether doing the plan can make the manifests equal: nothing is unobtainable, no setting or game version differs, and code-mod data edits are not the only difference.</param>
public sealed record ModSyncPlan(
    IReadOnlyList<ModSyncDownload> Downloads, IReadOnlyList<string> Unobtainable, bool ChangesLoadOrder, bool CanJoinByPlan)
{
    /// <summary>
    /// Missing or changed mods satisfied directly from the server's <see cref="DirectModCatalog"/> into <c>&lt;data&gt;/server-mods/</c> when the
    /// server has <c>shareMods</c> enabled; empty when direct mod sharing is disabled or unnecessary.
    /// </summary>
    public IReadOnlyList<ModSyncDirectDownload> DirectDownloads { get; init; } = [];

    /// <summary>
    /// Optional server catalog backing <see cref="DirectDownloads"/>.
    /// </summary>
    public DirectModCatalog? DirectCatalog { get; init; }

    /// <summary>
    /// Whether this plan transfers one or more mods directly from the server into an isolated session mod directory.
    /// </summary>
    public bool UsesDirectShare => DirectDownloads.Count > 0;

    /// <summary>
    /// The plan for <paramref name="differences"/> when none of the missing mods is on the client's disk and direct mod sharing was not queried.
    /// </summary>
    public static ModSyncPlan For(IReadOnlyList<ModParityDifference> differences) => For(differences, _ => false, null);

    /// <summary>
    /// The plan for <paramref name="differences"/>; <paramref name="installedAsServer"/> tells whether a missing mod is on the client's disk, not
    /// enabled, with the server's very files (<see cref="ModSyncVerifier.InstalledAsServer"/>): enabling it needs no download.
    /// </summary>
    public static ModSyncPlan For(IReadOnlyList<ModParityDifference> differences, Func<string, bool> installedAsServer) =>
        For(differences, installedAsServer, null);

    /// <summary>
    /// The plan for <paramref name="differences"/> considering both local installations (<paramref name="installedAsServer"/>) and the server's
    /// optional <paramref name="directCatalog"/> (<c>shareMods</c>). When <paramref name="directCatalog"/> is available, non-Workshop mods and
    /// modified server mods offered in the catalog are scheduled via <see cref="DirectDownloads"/> into the isolated session cache instead of being
    /// refused as <see cref="Unobtainable"/>.
    /// </summary>
    public static ModSyncPlan For(
        IReadOnlyList<ModParityDifference> differences,
        Func<string, bool> installedAsServer,
        DirectModCatalog? directCatalog)
    {
        var downloads = new List<ModSyncDownload>();
        var directDownloads = new List<ModSyncDirectDownload>();
        var unobtainable = new List<string>();
        var catalogByName = directCatalog is { Available: true }
            ? directCatalog.Mods.ToDictionary(m => m.Name, StringComparer.Ordinal)
            : null;

        foreach (var difference in differences.Where(d => d.Kind is ModDifferenceKind.Missing or ModDifferenceKind.Changed))
        {
            if (difference.Kind == ModDifferenceKind.Missing && installedAsServer(difference.Subject)) continue;

            if (difference.IsCore)
            {
                unobtainable.Add(difference.Subject);
                continue;
            }

            if (catalogByName is not null && catalogByName.TryGetValue(difference.Subject, out var directEntry))
            {
                long bytes = directEntry.Files.Sum(f => f.Length);
                directDownloads.Add(new ModSyncDirectDownload(
                    directEntry.Name,
                    directEntry.VersionSha256,
                    bytes,
                    difference.IsCode || directEntry.HasCode));
                continue;
            }

            if (difference.WorkshopId == 0) unobtainable.Add(difference.Subject);
            else if (downloads.All(d => d.WorkshopId != difference.WorkshopId)) downloads.Add(Download(difference));
        }

        bool loadOrder = directDownloads.Count > 0
            || differences.Any(d => d.Kind is ModDifferenceKind.Missing or ModDifferenceKind.Extra or ModDifferenceKind.Order);
        bool changesInputs = loadOrder || downloads.Count > 0;
        bool fixedByMods = differences.All(d => d.Kind is not (ModDifferenceKind.Engine or ModDifferenceKind.Config))
            && (changesInputs || differences.All(d => d.Kind != ModDifferenceKind.CodeEdits));
        return new ModSyncPlan(downloads, unobtainable, loadOrder, unobtainable.Count == 0 && fixedByMods)
        {
            DirectDownloads = directDownloads,
            DirectCatalog = directCatalog,
        };
    }

    /// <summary>
    /// The download of the Workshop item that <paramref name="difference"/>'s mod is.
    /// </summary>
    static ModSyncDownload Download(ModParityDifference difference) => new(difference.WorkshopId, difference.Subject, difference.IsCode);

    /// <summary>
    /// Whether any Workshop or direct server download is a code mod that will execute C# assemblies on the client.
    /// </summary>
    public bool HasCode => Downloads.Any(d => d.IsCode) || DirectDownloads.Any(d => d.IsCode);
}
