using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Meitou.Connections;
using Meitou.Networking.VNext.Transport;

namespace Meitou.Networking.VNext;

public enum GameTransportMode { Auto, Quic, Tcp }

/// <summary>Transport selection ends before the first game hello or credential is sent.</summary>
public static class GameTransport
{
    public static GameTransportMode Preference() => Environment.GetEnvironmentVariable("MEITOU_TRANSPORT")?.ToLowerInvariant() switch
    {
        null or "" or "auto" => GameTransportMode.Auto,
        "quic" => GameTransportMode.Quic,
        "tcp" => GameTransportMode.Tcp,
        _ => throw new ArgumentException("MEITOU_TRANSPORT must be auto, quic or tcp.")
    };

    public static async Task<NativeGameConnection> ConnectAsync(string host, int port, QuicGameTransportOptions settings,
        GameTransportMode mode, CancellationToken token)
    {
        if (mode == GameTransportMode.Tcp) return await Tcp(host, port, settings, token).ConfigureAwait(false);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (mode == GameTransportMode.Auto) attempt.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await Quic(host, port, settings, attempt.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (mode == GameTransportMode.Auto && !token.IsCancellationRequested && Retryable(error))
        {
            Console.Error.WriteLine($"network   QUIC unavailable ({error.Message}), trying TCP/TLS.");
            return await Tcp(host, port, settings, token).ConfigureAwait(false);
        }
    }

    static async Task<NativeGameConnection> Quic(string host, int port, QuicGameTransportOptions settings, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        var endpoint = new NativeQuicEndpoint(settings.NativeDirectory, settings.ShimSha256, false, settings.CaFile);
        NativeGameConnection? transport = null;
        try
        {
            endpoint.Connect(addresses.First(a => a.AddressFamily == AddressFamily.InterNetwork), checked((ushort)port), settings.ServerName ?? host);
            transport = new(endpoint);
            await transport.Connected.WaitAsync(token).ConfigureAwait(false);
            return transport;
        }
        catch
        {
            if (transport is null) endpoint.Dispose();
            else await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Windows MsQuic idle, connection timeout, unreachable and refused. Never retry TLS or game rejection.
    static bool Retryable(Exception error) => error is OperationCanceledException
        or QuicConnectionClosedException { Status: 0x80410005 or 0x80410006 or 0x800704d0 or 0x800704c9 };

    static async Task<NativeGameConnection> Tcp(string host, int port, QuicGameTransportOptions settings, CancellationToken token)
    {
        using var certificate = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(settings.CaFile, token).ConfigureAwait(false));
        string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var control = await Open(host, port, pin, token).ConfigureAwait(false);
        Stream? world = null;
        try
        {
            await WireFrame.WriteAsync(control, new(WireMessage.TcpControl, ReadOnlyMemory<byte>.Empty), token).ConfigureAwait(false);
            var pair = await WireFrame.ReadAsync(control, token).ConfigureAwait(false);
            if (pair is not { Kind: WireMessage.TcpControl, Payload.Length: 16 })
                throw new InvalidDataException("Expected TCP game stream pairing response.");
            world = await Open(host, port, pin, token).ConfigureAwait(false);
            await WireFrame.WriteAsync(world, new(WireMessage.TcpWorld, pair.Payload), token).ConfigureAwait(false);
            return new(new TcpGameEndpoint(control, world, false));
        }
        catch
        {
            world?.Dispose();
            control.Dispose();
            throw;
        }
    }

    static async Task<Stream> Open(string host, int port, string pin, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, token).ConfigureAwait(false);
            return await LauncherAccountProtocol.ConnectAsync(new NetworkStream(socket, ownsSocket: true), host, pin, token).ConfigureAwait(false);
        }
        catch { socket.Dispose(); throw; }
    }
}
