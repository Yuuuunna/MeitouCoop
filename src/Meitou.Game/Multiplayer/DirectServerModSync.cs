using System.Diagnostics;
using Meitou.Content;
using Meitou.Game.Host;
using Meitou.Game.Host.Steamworks;
using Meitou.ModSync;
using Meitou.Simulation.Replication.Transport;

namespace Meitou.Game.Multiplayer;

/// <summary>
/// Direct server-to-client mod query and selective SHA-256 deflate download over any Meitou replication transport (<c>udp</c>, <c>tcp</c>, or
/// <c>steam</c> Datagram Relay), writing downloaded mod versions into <c>&lt;data&gt;/server-mods/library/&lt;modName&gt;/&lt;versionSha256&gt;/</c>
/// and materializing an isolated session root under <c>&lt;data&gt;/server-mods/sessions/&lt;sessionId&gt;/</c> + <c>&lt;data&gt;/mp-session/mods.cfg</c>
/// so the player's local <c>mods/</c> directory and <c>data/mods.cfg</c> are never touched.
/// </summary>
static class DirectServerModSync
{
    static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(4);
    static readonly TimeSpan ChunkTimeout = TimeSpan.FromSeconds(15);
    const int MaxAttempts = 3;

    /// <summary>
    /// Queries <paramref name="address"/> over <paramref name="transport"/> (<c>udp</c>, <c>tcp</c>, or <c>steam</c>) for its
    /// <see cref="DirectModCatalog"/>; returns null when the server cannot be reached or does not answer within <see cref="QueryTimeout"/>.
    /// </summary>
    public static DirectModCatalog? TryQueryCatalog(string address, string? transport, CancellationToken cancel = default)
    {
        try
        {
            using var connection = OpenConnection(address, transport, cancel);
            if (connection is null) return null;

            return QueryCatalogOver(connection, cancel);
        }
        catch (Exception e) when (Transports.IsConnectFailure(e) || e is IOException or InvalidDataException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Selectively downloads missing or changed mod versions from <paramref name="address"/> into <see cref="ServerModLibrary"/> and materializes
    /// the isolated session directory and <c>mods.cfg</c>.
    /// </summary>
    public static async Task<PreparedModSession> SyncSessionAsync(
        GameInstall install,
        string address,
        string? transport,
        DirectModCatalog catalog,
        IProgress<DirectModProgress>? progress,
        CancellationToken cancel)
    {
        using var connection = OpenConnection(address, transport, cancel)
            ?? throw new IOException($"Could not connect to {address} for direct mod sync.");

        return await ServerModLibrary.PrepareSessionAsync(
            install,
            catalog,
            (req, ct) => FetchChunkOverAsync(connection, req, ct),
            progress,
            cancel).ConfigureAwait(false);
    }

    static IConnection? OpenConnection(string rawAddress, string? rawTransport, CancellationToken cancel)
    {
        if (string.Equals(rawTransport, SteamTransports.Name, StringComparison.OrdinalIgnoreCase))
            return SteamTransports.Connect(rawAddress, out _);

        var defaultKind = string.Equals(rawTransport, "tcp", StringComparison.OrdinalIgnoreCase) ? TransportKind.Tcp : TransportKind.Udp;
        if (!TransportAddress.TryParse(rawAddress, defaultKind, out var parsed)) return null;

        return Transports.ConnectAsync(parsed, cancel).GetAwaiter().GetResult();
    }

    static DirectModCatalog? QueryCatalogOver(IConnection connection, CancellationToken cancel)
    {
        byte[] query = DirectModWire.WriteQuery();
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (!connection.IsOpen) return null;
            connection.TrySend(query);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromMilliseconds(QueryTimeout.TotalMilliseconds / MaxAttempts))
            {
                cancel.ThrowIfCancellationRequested();
                while (connection.TryReceive(out var message))
                {
                    using (message)
                    {
                        if (DirectModWire.TryReadCatalog(message.Span, out var catalog) && catalog is not null)
                            return catalog;
                    }
                }

                if (!connection.IsOpen) return null;
                Thread.Sleep(5);
            }
        }

        return null;
    }

    static async Task<DirectModChunk> FetchChunkOverAsync(IConnection connection, DirectModFileRequest request, CancellationToken cancel)
    {
        byte[] packet = DirectModWire.WriteFileRequest(request);
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (!connection.IsOpen) throw new IOException("Server closed the mod sync connection.");
            connection.TrySend(packet);

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromMilliseconds(ChunkTimeout.TotalMilliseconds / MaxAttempts))
            {
                cancel.ThrowIfCancellationRequested();
                while (connection.TryReceive(out var message))
                {
                    using (message)
                    {
                        if (!DirectModWire.TryReadFileChunk(message.Span, out var chunk) || chunk is null) continue;
                        if (chunk.ModName == request.ModName && chunk.RelativePath == request.RelativePath && chunk.Offset == request.Offset)
                            return chunk;
                    }
                }

                if (!connection.IsOpen) throw new IOException("Server closed the mod sync connection.");
                await Task.Delay(2, cancel).ConfigureAwait(false);
            }
        }

        throw new IOException($"Timed out downloading '{request.ModName}/{request.RelativePath}' at offset {request.Offset}.");
    }
}
