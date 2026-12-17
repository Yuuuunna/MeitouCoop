using Meitou.Content;
using Meitou.Join;
using Meitou.ModSync;

namespace Meitou.Launcher;

/// <summary>
/// Pre-launch direct server-to-client mod query, explicit C# code-mod trust check, selective SHA-256 deflate download, and isolated session
/// materialization (<c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;/</c> + <c>&lt;data&gt;/mp-session/mods.cfg</c>) executed by
/// <c>Meitou.Launcher</c> before starting <c>MeitouClient</c> so the player's local <c>mods/</c> folder and <c>data/mods.cfg</c> are never modified.
/// </summary>
static class LauncherDirectModSync
{
    static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1800);

    /// <summary>
    /// Extracts a TCP/IP <c>(Host, Port)</c> join endpoint from either <paramref name="join"/> or explicit <c>--connect</c> / <c>+connect</c>
    /// arguments in <paramref name="extraArgs"/>; returns null when the launch is not joining an IP server or targets a Steam lobby.
    /// </summary>
    public static (string Host, int Port)? ResolveEndpoint(JoinTarget? join, IReadOnlyList<string> extraArgs)
    {
        if (join is { IsLobby: false, Port: > 0 } target)
            return (target.Host, target.Port);

        for (int i = 0; i < extraArgs.Count; i++)
        {
            string arg = extraArgs[i];
            if (arg is "--connect" or "+connect" && i + 1 < extraArgs.Count)
            {
                if (TryParseHostPort(extraArgs[++i], out string host, out int port)) return (host, port);
                continue;
            }

            if (JoinParser.IsLink(arg))
            {
                var parsed = JoinParser.FromCommandLine([arg], out _, out _);
                if (parsed is { IsLobby: false, Port: > 0 } linkTarget) return (linkTarget.Host, linkTarget.Port);
            }
        }

        return null;
    }

    /// <summary>
    /// Probes <paramref name="host"/>:<paramref name="port"/> over TCP for an active <c>--share-mods</c> catalog; returns null if the server is
    /// UDP-only, unreachable over TCP within <see cref="ProbeTimeout"/>, or has <c>--no-share-mods</c> (in which case the game handles UDP/Steam
    /// mod parity and direct sync in-game).
    /// </summary>
    public static async Task<DirectModCatalog?> TryProbeCatalogAsync(string host, int port)
    {
        using var cts = new CancellationTokenSource(ProbeTimeout);
        try
        {
            var catalog = await DirectModTcpClient.QueryCatalogAsync(host, port, cts.Token);
            return catalog.Available ? catalog : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Downloads missing/changed mod versions from <paramref name="host"/>:<paramref name="port"/> and materializes the isolated session root.
    /// </summary>
    public static Task<PreparedModSession> SyncAsync(
        GameInstall install,
        string host,
        int port,
        DirectModCatalog catalog,
        IProgress<DirectModProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        DirectModTcpClient.SyncSessionAsync(install, host, port, catalog, progress, cancellationToken);

    static bool TryParseHostPort(string raw, out string host, out int port)
    {
        host = "";
        port = 0;
        string s = raw.Trim();
        if (s.StartsWith("lobby:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("udp://", StringComparison.OrdinalIgnoreCase))
            return false;
        if (s.StartsWith("ip:", StringComparison.OrdinalIgnoreCase)) s = s[3..];
        else if (s.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)) s = s[6..];

        if (s.StartsWith('['))
        {
            int close = s.IndexOf(']');
            if (close <= 1 || close + 2 >= s.Length || s[close + 1] != ':') return false;
            if (!int.TryParse(s[(close + 2)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535)
                return false;
            host = s[1..close];
            return true;
        }

        int colon = s.LastIndexOf(':');
        if (colon <= 0 || colon >= s.Length - 1) return false;
        if (!int.TryParse(s[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
            || port is < 1 or > 65535)
            return false;
        host = s[..colon];
        return true;
    }
}
