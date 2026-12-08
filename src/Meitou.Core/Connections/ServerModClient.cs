using System.IO.Compression;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Meitou.Connections;

/// <summary>
/// Read-only mod bootstrap over the server's existing encrypted TCP port, using the game's self-signed certificate policy.
/// </summary>
public static class ServerModClient
{
    /// <summary>
    /// Queries the exact enabled list before the launcher creates any game process.
    /// </summary>
    public static Task<ServerModManifest> QueryAsync(string address, CancellationToken token) => QueryAsync(address, null, token);

    /// <summary>
    /// Reads the exact mod list from the previously verified server.
    /// </summary>
    public static async Task<ServerModManifest> QueryAsync(string address, string? identity, CancellationToken token)
        => (await QueryAsync(address, identity, false, token).ConfigureAwait(false)).Manifest;

    /// <summary>
    /// Reads the manifest and negotiates selective transfer without probing or retrying a failed request.
    /// </summary>
    public static async Task<(ServerModManifest Manifest, bool Selective)> QueryLibraryAsync(string address, string? identity,
        CancellationToken token) => await QueryAsync(address, identity, true, token).ConfigureAwait(false);

    /// <summary>
    /// Uses the same format-1 manifest on both negotiated protocols.
    /// </summary>
    static async Task<(ServerModManifest Manifest, bool Selective)> QueryAsync(string address, string? identity, bool offerSelective,
        CancellationToken token)
    {
        var (host, port) = ServerAddress.Parse(address);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var tcp = new TcpClient { NoDelay = true };
        await using var tls = await ConnectAsync(tcp, host, port, identity, timeout.Token, offerSelective).ConfigureAwait(false);
        try
        {
            await ServerModProtocol.WriteAsync(tls, ServerModProtocol.ManifestQuery, ReadOnlyMemory<byte>.Empty, timeout.Token).ConfigureAwait(false);
            var manifest = await ServerModProtocol.ReadAsync(tls, ServerModProtocol.ManifestReply, timeout.Token).ConfigureAwait(false);
            return (manifest, tls.NegotiatedApplicationProtocol == ServerModProtocol.SelectiveTransfer);
        }
        catch (EndOfStreamException error)
        {
            throw new IOException("This server does not offer mod synchronization. Update the server and enable ShareMods.", error);
        }
    }

    /// <summary>
    /// Streams only the advertised immutable archive, rejecting stale descriptors, truncated data and mismatched SHA-256 before extraction.
    /// </summary>
    public static Task DownloadAsync(string address, ServerModManifest manifest, string destination, IProgress<long>? progress,
        CancellationToken token) => DownloadAsync(address, manifest, destination, progress, null, token);

    /// <summary>
    /// Streams the verified snapshot from the launcher-pinned server.
    /// </summary>
    public static async Task DownloadAsync(string address, ServerModManifest manifest, string destination, IProgress<long>? progress,
        string? identity, CancellationToken token)
    {
        manifest.Validate();
        var (host, port) = ServerAddress.Parse(address);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        using var tcp = new TcpClient { NoDelay = true };
        await using var tls = await ConnectAsync(tcp, host, port, identity, timeout.Token).ConfigureAwait(false);
        await ServerModProtocol.WriteAsync(tls, ServerModProtocol.ArchiveQuery, Encoding.ASCII.GetBytes(manifest.ArchiveSha256), timeout.Token)
            .ConfigureAwait(false);
        var current = await ServerModProtocol.ReadAsync(tls, ServerModProtocol.ArchiveReply, timeout.Token).ConfigureAwait(false);
        if (current.Identity != manifest.Identity) throw new InvalidDataException("Server mods changed during synchronization. Reconnect to refresh them.");

        await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long done = 0, reported = 0;
        while (done < manifest.ArchiveBytes)
        {
            int wanted = (int)Math.Min(buffer.Length, manifest.ArchiveBytes - done);
            int count = await tls.ReadAsync(buffer.AsMemory(0, wanted), timeout.Token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("Server mod download was interrupted. Reconnect to retry.");

            await file.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            done += count;
            if (Environment.TickCount64 - reported < 100) continue;

            progress?.Report(done);
            reported = Environment.TickCount64;
        }

        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Server mod archive failed SHA-256 verification.");
        progress?.Report(done);
    }

    /// <summary>
    /// Streams the requested versions from the same pinned snapshot; the receiver verifies each file before installing its version.
    /// </summary>
    public static async Task DownloadVersionsAsync(string address, string? identity, ServerModManifest manifest,
        IReadOnlyList<ServerModVersion> versions, Func<ServerModVersion, Stream, CancellationToken, Task> receive, CancellationToken token)
    {
        var (host, port) = ServerAddress.Parse(address);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        using var tcp = new TcpClient { NoDelay = true };
        await using var tls = await ConnectAsync(tcp, host, port, identity, timeout.Token, true).ConfigureAwait(false);
        if (tls.NegotiatedApplicationProtocol != ServerModProtocol.SelectiveTransfer)
            throw new InvalidDataException("Server mod download capability changed. Reconnect to refresh it.");

        string snapshot = manifest.Identity;
        byte[] request = ServerModProtocol.EncodeModsQuery(snapshot, [.. versions.Select(version => version.Slot)]);
        await ServerModProtocol.WriteAsync(tls, ServerModProtocol.ModsQuery, request, timeout.Token).ConfigureAwait(false);
        byte[] reply = await ServerModProtocol.ReadPayloadAsync(tls, ServerModProtocol.ModsReply, 32, timeout.Token).ConfigureAwait(false);
        if (!reply.AsSpan().SequenceEqual(request.AsSpan(0, 32)))
            throw new InvalidDataException("Server mods changed during synchronization. Reconnect to refresh them.");

        await using var contents = new DeflateStream(tls, CompressionMode.Decompress, leaveOpen: true);
        foreach (var version in versions) await receive(version, contents, timeout.Token).ConfigureAwait(false);

        if (await contents.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Unexpected server mod data after the requested versions.");
    }

    /// <summary>
    /// Keeps TLS policy consistent with public game discovery; archive hashes verify content, not the server operator's identity.
    /// </summary>
    static async Task<SslStream> ConnectAsync(TcpClient tcp, string host, int port, string? identity, CancellationToken token,
        bool offerSelective = false)
    {
        await tcp.ConnectAsync(host, port, token).ConfigureAwait(false);
        return await LauncherAccountProtocol.ConnectAsync(tcp.GetStream(), host, identity,
            offerSelective ? [ServerModProtocol.SelectiveTransfer] : null, token).ConfigureAwait(false);
    }
}
