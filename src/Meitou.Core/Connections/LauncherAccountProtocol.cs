using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meitou.Connections;

/// <summary>
/// Launcher-only account operations on the existing TCP TLS listener.
/// </summary>
public enum AccountAction { Status, Login, Register, Upgrade, List, Claim }

/// <summary>
/// Account replies distinguish credential failures from the state of the active world.
/// </summary>
public enum AccountResult { Ok, LoginFailed, NameUnavailable, InvalidInput, Closed, AlreadyUpgraded, NotClaimable, Busy, SaveFailed }

/// <summary>
/// Opaque locally cached credential, never passed as a command-line argument.
/// </summary>
public sealed record LauncherCredential(Guid Account, string Token)
{
    /// <summary>
    /// Checks the shared token wire format before use.
    /// </summary>
    [JsonIgnore]
    public bool IsValid => Account != Guid.Empty && Token is { Length: 64 } && Token.All(char.IsAsciiHexDigit);

    /// <summary>
    /// Never prints secret material.
    /// </summary>
    public override string ToString() => nameof(LauncherCredential);
}

/// <summary>
/// An authenticated launcher request. The server decides which world/profile can be claimed.
/// </summary>
public sealed record LauncherAccountRequest(AccountAction Action, string? Name = null, string? Password = null,
    LauncherCredential? Credential = null, ulong Profile = 0, string? Preview = null)
{
    /// <summary>
    /// Never prints secret material.
    /// </summary>
    public override string ToString() => nameof(LauncherAccountRequest);
}

/// <summary>
/// The searchable display fields for one member of a legacy player profile.
/// </summary>
public sealed record LegacyRole(string Character, string Faction, string Squad);

/// <summary>
/// One indivisible player profile and the version of its displayed roster.
/// </summary>
public sealed record LegacyProfile(ulong Id, string Preview, LegacyRole[] Roles);

/// <summary>
/// A reply may return a credential or a page of claimable profiles.
/// </summary>
public sealed record LauncherAccountReply(AccountResult Result, string? Name = null, LauncherCredential? Credential = null,
    bool HasRoles = false, bool CanClaim = false, LegacyProfile[]? Profiles = null, ulong Next = 0);

/// <summary>
/// Account bootstrap framing, TLS identity and source-generated JSON shared by the launcher and the server.
/// </summary>
public static class LauncherAccountProtocol
{
    /// <summary>
    /// Launcher account request frame kind.
    /// </summary>
    public const ushort Request = 84;

    /// <summary>
    /// Launcher account reply frame kind.
    /// </summary>
    public const ushort Reply = 85;

    /// <summary>
    /// Requests fit in a small frame even with escaped Unicode credentials.
    /// </summary>
    public const int MaximumRequestBytes = 4096;

    /// <summary>
    /// Simple bounded login fields, with no password complexity rules.
    /// </summary>
    public static bool ValidLogin(string? name, string? password) => name is { Length: > 0 and <= 64 } && name == name.Trim()
        && !name.Any(char.IsControl) && password is { Length: > 0 and <= 256 };

    /// <summary>
    /// Certificate identity, independent of the connection address.
    /// </summary>
    public static bool ValidIdentity(string? identity) => identity is { Length: 64 } && identity.All(char.IsAsciiHexDigitUpper);

    /// <summary>
    /// Opens TLS to inspect the server identity, or verifies a known identity before sending anything.
    /// </summary>
    public static Task<SslStream> ConnectAsync(Stream stream, string host, string? identity, CancellationToken token)
        => ConnectAsync(stream, host, identity, null, token);

    /// <summary>
    /// Offers a bootstrap capability during TLS negotiation without weakening certificate pinning.
    /// </summary>
    internal static async Task<SslStream> ConnectAsync(Stream stream, string host, string? identity,
        List<SslApplicationProtocol>? protocols, CancellationToken token)
    {
        var tls = new SslStream(stream, false, (_, certificate, _, _) => certificate is not null &&
            (identity is null || certificate.GetCertHashString(HashAlgorithmName.SHA256) == identity));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ApplicationProtocols = protocols,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, token).ConfigureAwait(false);
            return tls;
        }
        catch
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reads the certificate proven during TLS, without sending credentials.
    /// </summary>
    public static async Task<string> IdentifyAsync(string address, CancellationToken token)
    {
        var (host, port) = ServerAddress.Parse(address);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, token).ConfigureAwait(false);
        await using var tls = await ConnectAsync(tcp.GetStream(), host, null, token).ConfigureAwait(false);
        return tls.RemoteCertificate!.GetCertHashString(HashAlgorithmName.SHA256);
    }

    /// <summary>
    /// Sends one account operation to the already verified server.
    /// </summary>
    public static async Task<LauncherAccountReply> SendAsync(string address, string identity, LauncherAccountRequest request, CancellationToken token)
    {
        if (!ValidIdentity(identity)) throw new ArgumentException("Invalid server identity.", nameof(identity));

        var (host, port) = ServerAddress.Parse(address);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, token).ConfigureAwait(false);
        await using var tls = await ConnectAsync(tcp.GetStream(), host, identity, token).ConfigureAwait(false);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, AccountJson.Default.LauncherAccountRequest);
        await ServerModProtocol.WriteAsync(tls, Request, payload, token).ConfigureAwait(false);
        byte[] bytes = await ServerModProtocol.ReadPayloadAsync(tls, Reply, 1024 * 1024, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(bytes, AccountJson.Default.LauncherAccountReply)
            ?? throw new InvalidDataException("Missing account reply.");
    }

    /// <summary>
    /// Decodes a bounded server-side account request without logging its fields.
    /// </summary>
    public static LauncherAccountRequest ReadRequest(ReadOnlySpan<byte> payload) => payload.Length <= MaximumRequestBytes
        ? JsonSerializer.Deserialize(payload, AccountJson.Default.LauncherAccountRequest) ?? throw new InvalidDataException("Missing account request.")
        : throw new InvalidDataException("Account request is too large.");

    /// <summary>
    /// Encodes an account reply for MTN1 TCP framing.
    /// </summary>
    public static byte[] EncodeReply(LauncherAccountReply reply) => JsonSerializer.SerializeToUtf8Bytes(reply, AccountJson.Default.LauncherAccountReply);
}

[JsonSerializable(typeof(LauncherAccountRequest))]
[JsonSerializable(typeof(LauncherAccountReply))]
[JsonSerializable(typeof(LauncherCredential))]
[JsonSerializable(typeof(RememberedServerAccount))]
internal sealed partial class AccountJson : JsonSerializerContext;
