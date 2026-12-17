using System.Buffers.Binary;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meitou.Launcher;

// Removed with the legacy Coop transition. Passwords and saved tokens only cross the old server's authenticated TLS channel.
sealed record CoopClaimRequest(Guid Account, string? Token, string? Name, string? Password, byte[] PublicKey, byte[] Proof)
{
    public override string ToString() => nameof(CoopClaimRequest);
}

sealed record CoopClaimReply(bool Ok, string Reason);

[JsonSerializable(typeof(CoopClaimRequest))]
[JsonSerializable(typeof(CoopClaimReply))]
[JsonSerializable(typeof(Dictionary<Guid, string>))]
sealed partial class CoopClaimJson : JsonSerializerContext;

static class LegacyCoopClaimProtocol
{
    internal const int ChallengeBytes = 32;
    const int MaxFrame = 4096;
    static readonly byte[] ProofDomain = "meitou-coop-claim/1"u8.ToArray();
    internal static readonly SslApplicationProtocol Application = new("meitou-coop-claim/1");

    internal static byte[] Sign(ECDsa key, byte[] challenge) =>
        key.SignData(Signed(challenge), HashAlgorithmName.SHA256);

    internal static string? Identity(CoopClaimRequest request, byte[] challenge)
    {
        if (request.PublicKey is not { Length: 91 } || request.Proof is not { Length: 64 }) return null;
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(request.PublicKey, out int read);
        if (read != request.PublicKey.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value) return null;
        if (!key.VerifyData(Signed(challenge), request.Proof, HashAlgorithmName.SHA256)) return null;
        return "key_" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo())[..16]);
    }

    static byte[] Signed(byte[] challenge) => [.. ProofDomain, .. challenge];

    internal static async Task<byte[]> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxFrame) throw new InvalidDataException("Invalid legacy Coop claim frame.");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return body;
    }

    internal static async Task WriteAsync(Stream stream, byte[] body, CancellationToken token)
    {
        if (body.Length is < 1 or > MaxFrame) throw new InvalidDataException("Invalid legacy Coop claim frame.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(body, token);
    }
}
