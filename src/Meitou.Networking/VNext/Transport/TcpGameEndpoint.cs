using System.Buffers.Binary;
using System.Threading.Channels;

namespace Meitou.Networking.VNext.Transport;

/// <summary>One connected transport. Reliable bytes are framed above the endpoint.</summary>
public interface IGameEndpoint : IDisposable
{
    bool IsServer { get; }
    void OpenReliableLanes();
    bool TrySend(QuicLane lane, ReadOnlySpan<byte> bytes, ulong sendToken);
    bool TryPoll(Span<byte> destination, out QuicTransportEvent transportEvent);
    QuicTransportStatistics GetStatistics();
}

/// <summary>Two TLS streams. Control never waits behind a world snapshot. The scheduler owns send buffers until release.</summary>
public sealed class TcpGameEndpoint : IGameEndpoint
{
    readonly record struct Packet(QuicTransportEvent Event, byte[] Bytes);
    readonly Channel<Packet> _events = Channel.CreateBounded<Packet>(128);
    readonly Channel<Packet>[] _writes = [Channel.CreateBounded<Packet>(64), Channel.CreateBounded<Packet>(48)];
    readonly CancellationTokenSource _stop = new();
    readonly Stream[] _streams;
    readonly Task[] _workers;
    long _sent, _received, _pending, _count, _queued;
    int _disposed;
    public bool IsServer { get; }

    public TcpGameEndpoint(Stream control, Stream world, bool server)
    {
        _streams = [control, world];
        IsServer = server;
        _events.Writer.TryWrite(new(new(QuicTransportEventKind.Connected, 0, 0, 0, 0), []));
        _workers = [Run(Read, 0), Run(Read, 1), Run(Write, 0), Run(Write, 1)];
    }

    public void OpenReliableLanes() { /* Both streams are already paired. */ }

    async Task Run(Func<int, CancellationToken, Task> work, int index)
    {
        try { await work(index, _stop.Token).ConfigureAwait(false); }
        catch (Exception error)
        {
            _events.Writer.TryComplete(error);
            await _stop.CancelAsync().ConfigureAwait(false);
        }
    }

    async Task Read(int index, CancellationToken token)
    {
        var stream = _streams[index];
        byte[] header = new byte[5];
        while (true)
        {
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            var lane = (QuicLane)header[0];
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
            if (lane > QuicLane.State || (lane == QuicLane.Control) != (index == 0))
                throw new InvalidDataException("Unexpected TCP lane.");
            if (length is <= 0 or > NativeQuicEndpoint.MaximumChunkBytes || lane == QuicLane.State && length > 1150)
                throw new InvalidDataException("Invalid TCP chunk length.");
            byte[] bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            Interlocked.Add(ref _received, length + 5);
            Interlocked.Add(ref _queued, length);
            var kind = lane == QuicLane.State ? QuicTransportEventKind.Datagram : QuicTransportEventKind.StreamBytes;
            await _events.Writer.WriteAsync(new(new(kind, lane, 0, 0, length), bytes), token).ConfigureAwait(false);
        }
    }

    public bool TrySend(QuicLane lane, ReadOnlySpan<byte> bytes, ulong sendToken)
    {
        byte[] data = new byte[5 + bytes.Length];
        data[0] = checked((byte)lane);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), bytes.Length);
        bytes.CopyTo(data.AsSpan(5));
        Interlocked.Add(ref _pending, bytes.Length);
        Interlocked.Increment(ref _count);
        var kind = lane == QuicLane.State ? QuicTransportEventKind.DatagramTerminal : QuicTransportEventKind.SendBufferReleased;
        if (_writes[lane == QuicLane.Control ? 0 : 1].Writer.TryWrite(new(new(kind, lane, 0, sendToken, 0), data))) return true;
        throw new IOException("TCP send queue exceeded scheduler capacity.");
    }

    async Task Write(int index, CancellationToken token)
    {
        await foreach (var packet in _writes[index].Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            await _streams[index].WriteAsync(packet.Bytes, token).ConfigureAwait(false);
            Interlocked.Add(ref _sent, packet.Bytes.Length);
            Interlocked.Add(ref _pending, 5 - packet.Bytes.Length);
            Interlocked.Decrement(ref _count);
            await _events.Writer.WriteAsync(new(packet.Event, []), token).ConfigureAwait(false);
        }
    }

    public bool TryPoll(Span<byte> destination, out QuicTransportEvent transportEvent)
    {
        if (_events.Reader.TryRead(out var packet))
        {
            transportEvent = packet.Event;
            packet.Bytes.CopyTo(destination);
            Interlocked.Add(ref _queued, -packet.Bytes.Length);
            return true;
        }
        if (_events.Reader.Completion.IsCompleted) _events.Reader.Completion.GetAwaiter().GetResult();
        transportEvent = default;
        return false;
    }

    public QuicTransportStatistics GetStatistics() => new((ulong)_sent, (ulong)_received, 0, 0, 0, 1150,
        (ulong)_pending, (ulong)_count, (ulong)_queued, (ulong)_events.Reader.Count);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        foreach (var stream in _streams) stream.Dispose();
        Task.WhenAll(_workers).GetAwaiter().GetResult();
        _stop.Dispose();
    }
}
