using Meitou.Content;
using Meitou.Data.Parity;
using Meitou.ModSync;

namespace Meitou.Game.Host.Replica;

/// <summary>
/// A server's refusal for the client's mods (docs/replication.md "Mod parity"): its manifest, the client's own, what differs, what Steam Workshop
/// items exist, and any direct server-to-client <see cref="DirectShare"/> catalog (<c>--share-mods</c>). Made from the manifest the server sent with
/// its refusal; <see cref="ModParityPrompt"/> shows it.
/// </summary>
/// <param name="Server">The server's manifest.</param>
/// <param name="Local">The client's own.</param>
/// <param name="Differences">What differs (<see cref="ModParityDiff.Compare"/>).</param>
/// <param name="Plan">What the client can fetch from Steam Workshop or switch locally.</param>
/// <param name="Address">The server's address as given to <c>--connect</c>.</param>
/// <param name="Join">The options that join the server as this attempt did (<see cref="Relaunch.JoinOptions"/>).</param>
/// <param name="PlayerId">The player id the client joined as.</param>
/// <param name="Install">The Kenshi install.</param>
sealed record ModParityRefusal(
    ModParityManifest Server, ModParityManifest Local, IReadOnlyList<ModParityDifference> Differences, ModSyncPlan Plan, string Address,
    IReadOnlyList<string> Join, string PlayerId, GameInstall Install)
{
    /// <summary>
    /// Optional transport name (<c>udp</c>, <c>tcp</c>, or <c>steam</c>) used to reach <see cref="Address"/> for direct mod sync.
    /// </summary>
    public string? Transport { get; init; }

    /// <summary>
    /// Direct mod-sharing catalog advertised by the server when <c>--share-mods</c> (<c>shareMods</c>) is enabled; null when not queried or disabled.
    /// </summary>
    public DirectModCatalog? DirectShare { get; init; }

    /// <summary>
    /// Whether the server's verified direct catalog can change the mod inputs that differ. Code edits are checked again after loading those inputs.
    /// </summary>
    public bool CanSyncDirectly =>
        DirectShare is { Available: true }
        && Plan.CanJoinByPlan && Plan.ChangesLoadOrder && Plan.Downloads.Count == 0;

    /// <summary>
    /// Ordered names of executable C# code mods included in <see cref="DirectShare"/>.
    /// </summary>
    public string[] DirectCodeMods => DirectShare is { Available: true } cat
        ? [.. cat.Mods.Where(m => m.HasCode).Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal)]
        : [];

    /// <summary>
    /// Deterministic SHA-256 digest over all code mods in <see cref="DirectShare"/> for <see cref="TrustedServerModSets"/>.
    /// </summary>
    public string DirectCodeDigest => DirectShare is { Available: true } cat ? TrustedServerModSets.ComputeCodeDigest(cat) : "";

    /// <summary>
    /// Whether syncing directly from this server will load C# code-mod DLLs that the player has not yet trusted for this server + manifest hash.
    /// </summary>
    public bool NeedsCodeTrustConsent =>
        CanSyncDirectly && DirectCodeMods.Length > 0 && !TrustedServerModSets.IsTrusted(Address, Server.Hash, DirectCodeDigest);

    /// <summary>
    /// Forwarding overload preserving source/binary compatibility.
    /// </summary>
    public static ModParityRefusal? TryCreate(
        byte[] serverManifest, ModParityManifest local, string address, IReadOnlyList<string> join, string playerId, GameInstall install) =>
        TryCreate(serverManifest, local, address, join, playerId, install, transport: null, directShare: null);

    /// <summary>
    /// The refusal for the manifest bytes <paramref name="serverManifest"/> a server sent to the join <paramref name="join"/>
    /// (<see cref="Relaunch.JoinOptions"/>), carrying optional <paramref name="transport"/> and <paramref name="directShare"/> catalog; null, with
    /// the reason logged, when they are not a manifest.
    /// </summary>
    public static ModParityRefusal? TryCreate(
        byte[] serverManifest, ModParityManifest local, string address, IReadOnlyList<string> join, string playerId, GameInstall install,
        string? transport, DirectModCatalog? directShare)
    {
        if (!ModParityManifest.TryDecode(serverManifest, out var server, out string? problem))
        {
            Console.Error.WriteLine($"mods      the server's mod manifest is not readable: {problem}");
            return null;
        }

        var differences = ModParityDiff.Compare(server!, local);
        if (directShare is { Available: true } catalog
            && (catalog.ManifestHash != server!.Hash || !catalog.EnabledMods.SequenceEqual(server.ModFiles.Select(mod => mod.Name), StringComparer.Ordinal)))
        {
            Console.Error.WriteLine("mods      the server's shared catalog does not match its join manifest");
            directShare = null;
        }
        var plan = ModSyncPlan.For(differences, ModSyncVerifier.InstalledAsServer(install, server!), directShare);
        return new ModParityRefusal(server!, local, differences, plan, address, join, playerId, install)
        {
            Transport = transport,
            DirectShare = directShare,
        };
    }

    /// <summary>
    /// Writes what differs to the log, one line each, and what the client could do.
    /// </summary>
    public void Log()
    {
        Console.Error.WriteLine($"mods      {Address} runs other mods ({Differences.Count} differences; its hash {Server.Hash}, yours {Local.Hash}):");
        foreach (var difference in Differences) Console.Error.WriteLine("mods        " + Describe(difference));

        if (CanSyncDirectly)
        {
            string codeNote = DirectCodeMods.Length > 0 ? $" ({DirectCodeMods.Length} code mod(s): {string.Join(", ", DirectCodeMods)})" : "";
            Console.Error.WriteLine($"mods      direct server mod share available: {DirectShare!.Mods.Count} mod(s){codeNote}");
            return;
        }

        string items = Plan.Downloads.Count == 0 ? "none" : string.Join(", ", Plan.Downloads.Select(d => d.WorkshopId));
        string code = Plan.HasCode ? " (code mods among them)" : "";
        string manual = Plan.Unobtainable.Count > 0 ? $"; to install yourself: {string.Join(", ", Plan.Unobtainable)}" : "";
        Console.Error.WriteLine($"mods      Workshop items to fetch: {items}{code}{manual}");
    }

    /// <summary>
    /// A difference as one log line (English).
    /// </summary>
    public static string Describe(ModParityDifference difference)
    {
        string code = difference.IsCode ? " [CODE MOD]" : "";
        return difference.Kind switch
        {
            ModDifferenceKind.Engine => $"game version: server {difference.Server}, yours {difference.Local}",
            ModDifferenceKind.Config => $"setting {difference.Subject}: server {difference.Server}, yours {difference.Local}",
            ModDifferenceKind.CodeEdits => difference.Subject.Length > 0
                ? $"the game data edits of code mods differ ({difference.Subject})"
                : "the game data edits of code mods differ",
            ModDifferenceKind.Missing => $"missing: {difference.Subject}{code}{Item(difference)}",
            ModDifferenceKind.Extra => $"not on the server: {difference.Subject}{code}",
            ModDifferenceKind.Changed => $"out of date: {difference.Subject}{code} ({string.Join(", ", difference.Parts)}){Item(difference)}",
            _ => "the load order differs",
        };
    }

    /// <summary>
    /// The Workshop item of a mod, for the log.
    /// </summary>
    static string Item(ModParityDifference difference) => difference.WorkshopId == 0 ? "" : $" (Workshop {difference.WorkshopId})";
}
