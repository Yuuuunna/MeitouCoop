using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Meitou.Tests.Engine;

/// <summary>
/// One QUIC client's loopback path. Preserves UDP datagram boundaries and delays each direction independently.
/// </summary>
internal sealed class DelayedUdpRelay : IAsyncDisposable
{
    /// <summary>
    /// IPv4 and UDP header bytes per loopback datagram.
    /// </summary>
    const int Ipv4UdpHeaderBytes = 28;

    /// <summary>
    /// Client- and server-facing sockets give each relayed client a distinct server-side address.
    /// </summary>
    readonly Socket _front = Bind(), _back = Bind();

    /// <summary>
    /// Cancels the four pumps at shutdown.
    /// </summary>
    readonly CancellationTokenSource _stop = new();

    /// <summary>
    /// The QUIC client's ephemeral address, learned from its first datagram.
    /// </summary>
    readonly TaskCompletionSource<IPEndPoint> _client = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// One receiver and one sender per direction, so waiting for a packet's deadline never delays reception.
    /// </summary>
    readonly Task[] _pumps;

    /// <summary>
    /// Injected travel time in each direction.
    /// </summary>
    readonly TimeSpan _oneWay;

    /// <summary>
    /// The client-facing byte counters for uploaded and downloaded datagrams.
    /// </summary>
    long _uploaded, _downloaded;

    /// <summary>
    /// An unchanged UDP payload and the monotonic time at which the relay received it.
    /// </summary>
    readonly record struct Datagram(byte[] Bytes, long Arrival);

    /// <summary>
    /// Starts forwarding through this path with the requested additional round-trip time.
    /// </summary>
    public DelayedUdpRelay(IPEndPoint server, int rttMilliseconds)
    {
        _oneWay = TimeSpan.FromMilliseconds(rttMilliseconds / 2.0);
        var upload = Queue();
        var download = Queue();
        _pumps = [Receive(_front, null, upload.Writer), Forward(_back, Task.FromResult(server), upload.Reader, download: false),
            Receive(_back, server, download.Writer), Forward(_front, _client.Task, download.Reader, download: true)];
    }

    /// <summary>
    /// Address passed to the unmodified native QUIC client.
    /// </summary>
    public IPEndPoint Endpoint => (IPEndPoint)_front.LocalEndPoint!;

    /// <summary>
    /// Counts encrypted payload, retransmissions, acknowledgments, and IPv4/UDP headers on the client side.
    /// </summary>
    public (long Uploaded, long Downloaded) Bytes => (Interlocked.Read(ref _uploaded), Interlocked.Read(ref _downloaded));

    /// <summary>
    /// Surfaces a broken relay during the measurement instead of reporting a gameplay timeout.
    /// </summary>
    public void Check()
    {
        foreach (var pump in _pumps)
            if (pump.IsFaulted) pump.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Stops pending sends and receives and propagates unexpected socket errors.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await Task.WhenAll(_pumps);
        }
        finally
        {
            _front.Dispose();
            _back.Dispose();
            _stop.Dispose();
        }
    }

    /// <summary>
    /// Creates a loopback-only IPv4 socket with an ephemeral port.
    /// </summary>
    static Socket Bind()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // On Windows, a late datagram to an already disposed peer can turn the relay's next *receive* into WSAECONNRESET.
        // Use normal unconnected UDP semantics. QUIC and the measured operation deadlines detect lost peers.
        const int udpConnectionReset = unchecked((int)0x9800000C);
        if (OperatingSystem.IsWindows()) socket.IOControl(udpConnectionReset, BitConverter.GetBytes(0), null);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    /// <summary>
    /// Bounds packet ownership. An exhausted queue fails the measurement instead of shaping the link.
    /// </summary>
    static Channel<Datagram> Queue() => Channel.CreateBounded<Datagram>(new BoundedChannelOptions(4096)
    {
        SingleReader = true,
        SingleWriter = true,
    });

    /// <summary>
    /// Captures datagrams as soon as they reach this path, before the configured delay.
    /// </summary>
    async Task Receive(Socket ingress, IPEndPoint? source, ChannelWriter<Datagram> outgoing)
    {
        byte[] buffer = new byte[ushort.MaxValue];
        var wildcard = new IPEndPoint(IPAddress.Any, 0);
        bool upload = source is null;
        try
        {
            while (true)
            {
                var packet = await ingress.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, wildcard, _stop.Token);
                long arrival = Stopwatch.GetTimestamp();
                var sender = (IPEndPoint)packet.RemoteEndPoint;
                if (source is null)
                {
                    source = sender;
                    _client.SetResult(sender);
                }

                if (!source.Equals(sender)) throw new IOException("Unexpected peer on isolated QUIC benchmark relay.");
                if (upload) Interlocked.Add(ref _uploaded, packet.ReceivedBytes + Ipv4UdpHeaderBytes);
                if (!outgoing.TryWrite(new(buffer.AsSpan(0, packet.ReceivedBytes).ToArray(), arrival)))
                    throw new IOException("QUIC benchmark relay reached its datagram queue bound.");
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return;
        }
    }

    /// <summary>
    /// Forwards datagrams in receipt order at their individual deadlines.
    /// </summary>
    async Task Forward(Socket egress, Task<IPEndPoint> target, ChannelReader<Datagram> incoming, bool download)
    {
        try
        {
            var endpoint = await target.WaitAsync(_stop.Token);
            await foreach (var packet in incoming.ReadAllAsync(_stop.Token))
            {
                var remaining = _oneWay - Stopwatch.GetElapsedTime(packet.Arrival);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, _stop.Token);

                int sent = await egress.SendToAsync(packet.Bytes.AsMemory(), SocketFlags.None, endpoint, _stop.Token);
                if (sent != packet.Bytes.Length) throw new IOException("QUIC benchmark relay sent a partial datagram.");
                if (download) Interlocked.Add(ref _downloaded, sent + Ipv4UdpHeaderBytes);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return;
        }
    }
}
