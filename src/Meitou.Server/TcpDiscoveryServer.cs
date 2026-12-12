using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Meitou.Connections;
using Meitou.Networking;
using Meitou.Networking.VNext.Transport;

namespace Meitou.Server;

/// <summary>TCP TLS bootstrap for public metadata, mod downloads launcher accounts and paired gameplay streams.</summary>
public sealed class TcpDiscoveryServer : IAsyncDisposable
{
    readonly TcpListener _listener;
    readonly QuicGameServer? _game;
    readonly ConcurrentDictionary<Guid, TaskCompletionSource<(Stream World, TaskCompletionSource Lease)>> _pairs = new();
    readonly X509Certificate2 _certificate;
    readonly WireFrame _information;
    /// <summary>
    /// Optional immutable mod snapshot; the gameplay protocol remains independent of file downloads.
    /// </summary>
    readonly ServerModPackage? _mods;
    /// <summary>
    /// Optional launcher account operations for a production dedicated server.
    /// </summary>
    readonly LauncherAccounts? _accounts;
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource> _peers = new();
    readonly int _maximumConnections;
    long _nextPeer;
    Task? _disposal;
    public TcpDiscoveryServer(IPEndPoint address, X509Certificate2 certificate, ServerInformation information, int maximumConnections = 32,
        ServerModPackage? mods = null, QuicGameServer? game = null) : this(address, certificate, information, maximumConnections, mods, null, game) { }

    /// <summary>
    /// Hosts launcher account management on the same persistent certificate as discovery.
    /// </summary>
    internal TcpDiscoveryServer(IPEndPoint address, X509Certificate2 certificate, ServerInformation information, int maximumConnections,
        ServerModPackage? mods, LauncherAccounts? accounts, QuicGameServer? game = null)
    {
        if (maximumConnections is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumConnections));
        _game = game;
        _maximumConnections = game is null ? maximumConnections : 3 * maximumConnections + 2;
        this._certificate = certificate;
        this._information = ServerDiscovery.Encode(information);
        _mods = mods;
        _accounts = accounts;
        _listener = new(address);
        try
        {
            _listener.Start();
            Completion = Accept();
        }
        catch
        {
            _listener.Stop();
            _stop.Dispose();
            throw;
        }
    }

    public Task Completion { get; }
    public IPEndPoint Endpoint => (IPEndPoint)_listener.LocalEndpoint;

    async Task Accept()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var socket = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (_peers.Count >= _maximumConnections)
                {
                    socket.Dispose();
                    continue;
                }

                long id = checked(++_nextPeer);
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _peers.TryAdd(id, completion);
                _ = Serve(socket, id, completion);
            }
        }
        catch (Exception error)when (_stop.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            await Task.WhenAll(_peers.Values.Select(p => p.Task)).ConfigureAwait(false);
        }
    }

    async Task Serve(TcpClient socket, long id, TaskCompletionSource completion)
    {
        using (socket)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await using var tls = await GameTls.AcceptAsync(socket.GetStream(), _certificate,
                    _mods is null ? null : [ServerModProtocol.SelectiveTransfer], deadline.Token).ConfigureAwait(false);
                var request = await WireFrame.ReadAsync(tls, deadline.Token).ConfigureAwait(false);
                if (_game is not null && request is { Kind: WireMessage.TcpControl or WireMessage.TcpWorld })
                {
                    socket.NoDelay = true;
                    await Pair(request, tls, deadline.Token).ConfigureAwait(false);
                }
                else if (request is { Kind: WireMessage.ServerInformationQuery, Payload.IsEmpty: true })
                    await WireFrame.WriteAsync(tls, _information, deadline.Token).ConfigureAwait(false);
                else if (request is { Kind: WireMessage.LauncherAccountRequest } && _accounts is not null)
                    await ServeAccount(tls, request.Payload, deadline).ConfigureAwait(false);
                else if (request is { Kind: WireMessage.ModManifestQuery or WireMessage.ModArchiveQuery or WireMessage.ModVersionsQuery }
                    && _mods is not null)
                {
                    if (request.Kind is WireMessage.ModArchiveQuery or WireMessage.ModVersionsQuery) deadline.CancelAfter(TimeSpan.FromMinutes(30));
                    await _mods.ServeAsync(tls, (ushort)request.Kind, request.Payload, deadline.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error)when (error is IOException or InvalidDataException or OperationCanceledException
                or System.Security.Authentication.AuthenticationException)
            {
            }
            finally
            {
                _peers.TryRemove(id, out _);
                completion.TrySetResult();
            }
        }
    }

    // A random single-use capability binds the second TLS socket before account authentication.
    async Task Pair(WireFrame request, Stream stream, CancellationToken deadline)
    {
        if (request.Kind == WireMessage.TcpWorld)
        {
            if (request.Payload.Length != 16 || !_pairs.TryRemove(new Guid(request.Payload.Span), out var pair))
                throw new InvalidDataException("Unknown TCP stream pair.");
            var lease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!pair.TrySetResult((stream, lease))) throw new InvalidDataException("Expired TCP stream pair.");
            await lease.Task.ConfigureAwait(false);
            return;
        }

        if (!request.Payload.IsEmpty) throw new InvalidDataException("Unexpected control preface.");
        var key = Guid.NewGuid();
        var pending = new TaskCompletionSource<(Stream World, TaskCompletionSource Lease)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pairs.TryAdd(key, pending)) throw new InvalidOperationException("Duplicate TCP pairing key.");
        try
        {
            await WireFrame.WriteAsync(stream, new(WireMessage.TcpControl, key.ToByteArray()), deadline).ConfigureAwait(false);
            using var cancel = deadline.Register(() => pending.TrySetCanceled(deadline));
            var (world, lease) = await pending.Task.ConfigureAwait(false);
            try { await _game!.Admit(new TcpGameEndpoint(stream, world, true), _stop.Token).ConfigureAwait(false); }
            finally { lease.SetResult(); }
        }
        finally { _pairs.TryRemove(key, out _); }
    }

    /// <summary>
    /// Treats malformed input and account-store failures distinctly without logging password or token fields.
    /// </summary>
    async Task ServeAccount(Stream tls, ReadOnlyMemory<byte> payload, CancellationTokenSource deadline)
    {
        var reply = await AccountReply(payload, deadline).ConfigureAwait(false);
        await WireFrame.WriteAsync(tls, new(WireMessage.LauncherAccountReply, LauncherAccountProtocol.EncodeReply(reply)), deadline.Token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Decodes before dispatch; once accepted, a claim may finish its checkpoint even if its client disconnects.
    /// </summary>
    async Task<LauncherAccountReply> AccountReply(ReadOnlyMemory<byte> payload, CancellationTokenSource deadline)
    {
        LauncherAccountRequest request;
        try
        {
            request = LauncherAccountProtocol.ReadRequest(payload.Span);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException)
        {
            return new(AccountResult.InvalidInput);
        }

        if (request.Action == AccountAction.Claim) deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            return await _accounts!.HandleAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine("Launcher account operation failed: " + error.GetType().Name);
            return new(AccountResult.SaveFailed);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_stop)
            return new(_disposal ??= Stop());
    }

    async Task Stop()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await Completion.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
