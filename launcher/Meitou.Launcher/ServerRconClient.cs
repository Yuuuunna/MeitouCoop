using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Meitou.Launcher;

/// <summary>
/// Minimal Source RCON TCP client matching <c>Meitou.Game.Multiplayer.RconServer</c> (<c>127.0.0.1:&lt;rconPort&gt;</c>).
/// </summary>
static class ServerRconClient
{
    const int TypeAuth = 3;
    const int TypeExecOrAuthResponse = 2;
    const int TypeResponseValue = 0;
    const int MaxPacketBodyBytes = 64 * 1024;

    /// <summary>
    /// Connects to <c>127.0.0.1:<paramref name="port"/></c>, authenticates with <paramref name="password"/>, runs <paramref name="command"/>,
    /// and returns the server's UTF-8 reply.
    /// </summary>
    public static async Task<string> ExecuteAsync(int port, string password, string command, CancellationToken ct = default, TimeSpan? deadline = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(deadline ?? TimeSpan.FromSeconds(6));

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port, timeout.Token);
        await using var stream = client.GetStream();

        const int authId = 1;
        await WritePacketAsync(stream, authId, TypeAuth, password, timeout.Token);

        // RconServer may emit an empty TypeResponseValue before TypeExecOrAuthResponse, or reply directly with TypeExecOrAuthResponse.
        while (true)
        {
            var (replyId, replyType, _) = await ReadPacketAsync(stream, timeout.Token);
            if (replyType == TypeExecOrAuthResponse)
            {
                if (replyId == -1 || replyId != authId)
                    throw new InvalidOperationException("RCON authentication rejected by hosted server.");
                break;
            }
        }

        const int cmdId = 2;
        const int endSentinelId = 3;
        await WritePacketAsync(stream, cmdId, TypeExecOrAuthResponse, command, timeout.Token);
        // Send a sentinel packet so multi-packet responses know when the command reply finishes.
        await WritePacketAsync(stream, endSentinelId, TypeResponseValue, "", timeout.Token);

        var output = new StringBuilder();
        while (true)
        {
            var (id, _, body) = await ReadPacketAsync(stream, timeout.Token);
            if (id == endSentinelId) break;
            if (id == cmdId && body.Length > 0)
                output.Append(body);
        }

        return output.ToString().TrimEnd();
    }

    static async Task WritePacketAsync(NetworkStream stream, int id, int type, string body, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        int length = 4 + 4 + payload.Length + 2;
        byte[] frame = new byte[4 + length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), id);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8, 4), type);
        payload.CopyTo(frame.AsSpan(12));
        frame[12 + payload.Length] = 0;
        frame[13 + payload.Length] = 0;

        await stream.WriteAsync(frame, ct);
        await stream.FlushAsync(ct);
    }

    static async Task<(int Id, int Type, string Body)> ReadPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        await ReadExactAsync(stream, lenBuf, ct);
        int length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (length < 10 || length > MaxPacketBodyBytes)
            throw new InvalidDataException($"Invalid RCON packet length {length}.");

        byte[] packet = new byte[length];
        await ReadExactAsync(stream, packet, ct);
        int id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(0, 4));
        int type = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(4, 4));
        string body = Encoding.UTF8.GetString(packet.AsSpan(8, length - 10));
        return (id, type, body);
    }

    static async Task ReadExactAsync(NetworkStream stream, Memory<byte> destination, CancellationToken ct)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = await stream.ReadAsync(destination[total..], ct);
            if (read == 0)
                throw new EndOfStreamException("Hosted server closed the RCON connection.");
            total += read;
        }
    }
}
