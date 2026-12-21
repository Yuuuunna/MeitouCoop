using Meitou.Content;
using Meitou.Data.Parity;
using Meitou.Game.Multiplayer;
using Meitou.Localisation;
using Meitou.ModSync;

namespace Meitou.Game.Host.Replica;

/// <summary>
/// The prompt a client gets when a server refuses its mods (docs/replication.md "Mod parity"): on the title, what differs (code mods flagged) and, where
/// the differences can be fixed (either directly from a <c>--share-mods</c> server into an isolated session folder with explicit code-mod DLL trust, or
/// via Steam Workshop), one button that syncs, writes the session's <c>mods.cfg</c>, and restarts the game to join (<see cref="Relaunch"/>). The
/// player's own <c>mods/</c> and <c>data/mods.cfg</c> are never changed.
/// </summary>
static class ModParityPrompt
{
    static ModParityRefusal? s_pending;
    static bool s_fromTitle;
    static (ModParityRefusal Refusal, Task<ModSyncOutcome> Task)? s_sync;

    /// <summary>
    /// Keeps <paramref name="refusal"/> to show once the title is open.
    /// </summary>
    public static void Set(ModParityRefusal refusal, bool fromTitle) => (s_pending, s_fromTitle) = (refusal, fromTitle);

    /// <summary>
    /// Once a frame: shows a waiting refusal when the title is open and no box is, and handles a finished sync.
    /// </summary>
    public static void Poll(PlayerInterface player)
    {
        if (s_pending is { } refusal && player.TitleOpen && player.Frontend.PendingConfirmation is null)
        {
            s_pending = null;
            Show(player, refusal);
        }

        if (s_sync is { Task.IsCompleted: true } sync)
        {
            s_sync = null;
            Finish(player, sync.Refusal, sync.Task.Result);
        }
    }

    /// <summary>
    /// Whether this run already uses the session's list (without an unapplied direct server mod sync).
    /// </summary>
    static bool OnSessionList() => ModList.ModsCfgOverride is { } file && ModSession.IsSessionList(file);

    /// <summary>
    /// The prompt: with a button when direct server mod sync or the Workshop plan can equalize the mods, else only the list of what differs.
    /// </summary>
    static void Show(PlayerInterface player, ModParityRefusal refusal)
    {
        bool core = refusal.Differences.Any(d => d.IsCore);
        string title = ModParityText.Title;

        if (core) title = Loc.Tr("Kenshi game files differ").ToUpperInvariant();
        else if (refusal.Differences.All(d => d.Kind == ModDifferenceKind.Config))
            title = Loc.Tr("Settings").ToUpperInvariant();

        string body = ModParityText.Body(refusal);
        if (!core && refusal.CanSyncDirectly)
        {
            string directButton = refusal.NeedsCodeTrustConsent ? ModParityText.TrustAndSyncButton : ModParityText.DirectSyncButton;
            player.Confirm(title, body, () => ApplyDirect(player, refusal), directButton, large: true);
            return;
        }

        bool fetches = refusal.Plan.Downloads.Count > 0;
        string button = fetches ? ModParityText.SyncButton : ModParityText.SwitchButton;
        if (core || !refusal.Plan.CanJoinByPlan || (!fetches && OnSessionList()))
            player.MessageBox(title, body, large: true);
        else
            player.Confirm(title, body, () => ApplyWorkshop(player, refusal), button, large: true);
    }

    /// <summary>
    /// Records code-mod trust consent (if required) and starts direct server-to-client mod download and isolated session materialization.
    /// </summary>
    static void ApplyDirect(PlayerInterface player, ModParityRefusal refusal)
    {
        if (refusal.NeedsCodeTrustConsent)
            TrustedServerModSets.RememberTrust(refusal.Address, refusal.Server.Hash, refusal.DirectCodeDigest, refusal.DirectCodeMods);

        s_sync = (refusal, ModSyncRun.Start(refusal));
        string text = Loc.Tr("Downloading and verifying mods from {1} into an isolated session folder. The game restarts to join once ready.",
            refusal.Address);
        player.MessageBox(Loc.Tr("Syncing mods").ToUpperInvariant(), text);
    }

    /// <summary>
    /// The player's yes for Workshop sync: fetches what is missing, or goes straight to joining with the server's list when nothing is.
    /// </summary>
    static void ApplyWorkshop(PlayerInterface player, ModParityRefusal refusal)
    {
        if (refusal.Plan.Downloads.Count == 0)
        {
            Join(player, refusal, preparedSession: null);
            return;
        }

        s_sync = (refusal, ModSyncRun.Start(refusal));
        string text = Loc.Tr("Asking Steam to download {1} Workshop item(s). The game restarts to join once they are installed.",
            refusal.Plan.Downloads.Count);
        player.MessageBox(Loc.Tr("Syncing mods").ToUpperInvariant(), text);
    }

    /// <summary>
    /// A finished sync: joins when every item arrived as the server has it, else says what went wrong.
    /// </summary>
    static void Finish(PlayerInterface player, ModParityRefusal refusal, ModSyncOutcome outcome)
    {
        if (outcome.Succeeded)
        {
            Join(player, refusal, outcome.PreparedSession);
            return;
        }

        string mismatched = string.Join("; ", outcome.Mismatched.Select(m => $"{m.Name} ({m.Problem})"));
        string text = outcome.Problem is { } problem
            ? Loc.Tr("Could not sync: {1}", problem)
            : Loc.Tr("These are not the server's copies after the download: {1}", mismatched);
        Console.Error.WriteLine($"mods      sync did not finish: {text}");
        player.MessageBox(ModParityText.Title, text);
    }

    /// <summary>
    /// Writes (or uses) the session's <c>mods.cfg</c>, configures <c>MEITOU_MODS_DIRECTORY</c> when a direct server session was materialized, and
    /// restarts into the server.
    /// </summary>
    static void Join(PlayerInterface player, ModParityRefusal refusal, PreparedModSession? preparedSession)
    {
        if (s_fromTitle) Environment.SetEnvironmentVariable(GameRelaunch.ReturnToTitleVariable, "1");
        RequestJoin(refusal, preparedSession);
        player.RaiseScreenAction(new("menu", "ExitGameButton", "exit"));
    }

    /// <summary>Restarts into the server with the verified session's load order and mod directory.</summary>
    internal static void RequestJoin(ModParityRefusal refusal, PreparedModSession? preparedSession)
    {
        ModSession.RememberPlayerList(ModList.ModsCfgOverride);
        string modsCfg = preparedSession?.ModsCfgPath ?? ModSession.WriteModsCfg(refusal.Server);
        Environment.SetEnvironmentVariable(DataFolder.ModsDirectoryVariable, preparedSession?.SessionModsDirectory);
        Relaunch.Request(Relaunch.ArgumentsForJoin(modsCfg, refusal.Join, refusal.PlayerId));
        Console.WriteLine($"mods      session mods.cfg {modsCfg}: {refusal.Server.ModFiles.Count()} mods in the server's order");
    }
}
