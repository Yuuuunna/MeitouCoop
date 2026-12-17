using System.Buffers.Binary;
using System.Net.Sockets;
using Meitou.Content;

namespace Meitou.ModSync;

/// <summary>
/// Trim- and AOT-safe 4-byte little-endian length-framed TCP client speaking <see cref="DirectModWire"/> (<c>ClientMessage.ModShareQuery</c> and
/// <c>ClientMessage.ModFileRequest</c>) directly against a Meitou server's TCP listener (matching <c>TcpConnection</c>'s wire framing). Usable both
/// from Native AOT <c>Meitou.Launcher</c> before starting the client and from in-game <c>ModSyncRun</c> before relaunching, without touching the
/// player's local <c>mods/</c> directory or <c>data/mods.cfg</c>.
/// </summary>
public sealed class DirectModTcpClient : IAsyncDisposable
{
    #region State

    /// <summary>
    /// Maximum frame size accepted on the pre-connect TCP mod sync socket (8 MiB, matching <c>TcpOptions.MaxMessageBytes</c>).
    /// </summary>
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>
    /// Connected TCP client.
    /// </summary>
    readonly TcpClient _client;

    /// <summary>
    /// Underlying network stream.
    /// </summary>
    readonly NetworkStream _stream;

    /// <summary>
    /// Wraps an already connected <see cref="TcpClient"/>.
    /// </summary>
    DirectModTcpClient(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
    }

    #endregion

    #region Connection & RPC

    /// <summary>
    /// Connects to <paramref name="host"/>:<paramref name="port"/> with <c>NoDelay</c> enabled.
    /// </summary>
    public static async Task<DirectModTcpClient> ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return new DirectModTcpClient(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects once to <paramref name="host"/>:<paramref name="port"/>, queries its <see cref="DirectModCatalog"/>, and closes the socket.
    /// </summary>
    public static async Task<DirectModCatalog> QueryCatalogAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        await using var client = await ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        return await client.QueryCatalogAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to <paramref name="host"/>:<paramref name="port"/>, selectively downloads any missing or changed mod versions in
    /// <paramref name="catalog"/> into <see cref="ServerModLibrary"/>, and materializes an isolated session directory and <c>mods.cfg</c>.
    /// </summary>
    public static async Task<PreparedModSession> SyncSessionAsync(
        GameInstall install,
        string host,
        int port,
        DirectModCatalog catalog,
        IProgress<DirectModProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var client = await ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        return await ServerModLibrary.PrepareSessionAsync(install, catalog, client.FetchChunkAsync, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Queries the server's <see cref="DirectModCatalog"/> over the open TCP connection.
    /// </summary>
    public async Task<DirectModCatalog> QueryCatalogAsync(CancellationToken cancellationToken = default)
    {
        await WriteFrameAsync(DirectModWire.WriteQuery(), cancellationToken).ConfigureAwait(false);
        byte[] reply = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        if (!DirectModWire.TryReadCatalog(reply, out var catalog) || catalog is null)
            throw new InvalidDataException("Server returned an invalid mod share catalog.");

        return catalog;
    }

    /// <summary>
    /// Requests a single <see cref="DirectModChunk"/> over the open TCP connection (usable directly as a <see cref="ServerModLibrary.ChunkFetcher"/>).
    /// </summary>
    public async Task<DirectModChunk> FetchChunkAsync(DirectModFileRequest request, CancellationToken cancellationToken = default)
    {
        await WriteFrameAsync(DirectModWire.WriteFileRequest(request), cancellationToken).ConfigureAwait(false);
        byte[] reply = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
        if (!DirectModWire.TryReadFileChunk(reply, out var chunk) || chunk is null)
            throw new InvalidDataException("Server returned an invalid mod file chunk.");

        return chunk;
    }

    /// <summary>
    /// Writes one 4-byte little-endian length-prefixed frame matching <c>TcpConnection</c>.
    /// </summary>
    async Task WriteFrameAsync(byte[] payload, CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await _stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads one 4-byte little-endian length-prefixed frame matching <c>TcpConnection</c>.
    /// </summary>
    async Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];
        await _stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"Server mod sync frame length out of bounds: {length}");

        byte[] payload = new byte[length];
        await _stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    /// <summary>
    /// Closes the underlying stream and socket.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    #endregion
}
