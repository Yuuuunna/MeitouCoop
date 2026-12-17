using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace Meitou.Launcher;

sealed record CoopClaimInput(string Name, string Password, int Port, string Certificate)
{
    public override string ToString() => nameof(CoopClaimInput);
}

static class LegacyCoopClaimClient
{
    internal sealed record Remembered(string Name, Guid Account, string Token, string Certificate)
    {
        public override string ToString() => nameof(Remembered);
    }

    internal static Uri Endpoint(string address)
    {
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        return new Uri("https://" + (scheme < 0 ? address : address[(scheme + 3)..]));
    }

    internal static Remembered? Find(string address, string? name = null)
    {
        string home = Path.GetDirectoryName(LauncherConfig.HomeDirectory)!;
        string path = Path.Combine(home, "MeitouCoop", "server-accounts.json");
        if (!File.Exists(path)) return null;
        using var file = JsonDocument.Parse(File.ReadAllBytes(path));
        var endpoint = Endpoint(address);
        foreach (var login in file.RootElement.GetProperty("Logins").EnumerateArray())
        {
            string? oldAddress = login.GetProperty("Address").GetString();
            if (oldAddress is null || !Uri.TryCreate("https://" + StripScheme(oldAddress), UriKind.Absolute, out var old)) continue;
            if (!old.Authority.Equals(endpoint.Authority, StringComparison.OrdinalIgnoreCase)) continue;
            var account = login.GetProperty("Account");
            string label = account.GetProperty("Name").GetString()!;
            if (!string.IsNullOrWhiteSpace(name) && !label.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var credential = account.GetProperty("Credential");
            return new(label, credential.GetProperty("Account").GetGuid(), credential.GetProperty("Token").GetString()!,
                login.GetProperty("Identity").GetString()!);
        }
        return null;
    }

    static string StripScheme(string address)
    {
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        return scheme < 0 ? address : address[(scheme + 3)..];
    }

    internal static async Task<CoopClaimReply> ClaimAsync(string address, CoopClaimInput login, PlayerAccountEntry keyFile)
    {
        var endpoint = Endpoint(address);
        var cached = Find(address, login.Name);
        string certificate = login.Certificate.Trim();
        if (certificate.Length == 0) certificate = cached?.Certificate ?? "";
        if (certificate.Length != 0 && (certificate.Length != 64 || !certificate.All(char.IsAsciiHexDigit)))
            throw new AuthenticationException("Invalid legacy server certificate fingerprint.");
        if (login.Password.Length == 0 && cached is null) return new(false, "credentials");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(endpoint.Host, login.Port, token);
        using var tls = new SslStream(client.GetStream(), false, (_, cert, _, errors) => certificate.Length == 0
            ? errors == SslPolicyErrors.None
            : cert is not null && cert.GetCertHashString(HashAlgorithmName.SHA256).Equals(certificate, StringComparison.OrdinalIgnoreCase));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = endpoint.Host,
            ApplicationProtocols = [LegacyCoopClaimProtocol.Application],
        }, token);
        if (tls.NegotiatedApplicationProtocol != LegacyCoopClaimProtocol.Application)
            throw new AuthenticationException("The server does not speak the legacy Coop claim protocol.");
        byte[] challenge = await LegacyCoopClaimProtocol.ReadAsync(tls, token);
        if (challenge.Length != LegacyCoopClaimProtocol.ChallengeBytes) throw new InvalidDataException("Invalid legacy Coop claim challenge.");
        using var key = ECDsa.Create();
        byte[] privateKey = File.ReadAllBytes(keyFile.KeyFilePath);
        try
        {
            key.ImportPkcs8PrivateKey(privateKey, out int read);
            if (read != privateKey.Length) throw new CryptographicException("Invalid player.key.");
        }
        finally { CryptographicOperations.ZeroMemory(privateKey); }
        var request = new CoopClaimRequest(cached?.Account ?? Guid.Empty, login.Password.Length == 0 ? cached?.Token : null,
            login.Name, login.Password, key.ExportSubjectPublicKeyInfo(), LegacyCoopClaimProtocol.Sign(key, challenge));
        byte[] frame = JsonSerializer.SerializeToUtf8Bytes(request, CoopClaimJson.Default.CoopClaimRequest);
        try { await LegacyCoopClaimProtocol.WriteAsync(tls, frame, token); }
        finally { CryptographicOperations.ZeroMemory(frame); }
        return JsonSerializer.Deserialize(await LegacyCoopClaimProtocol.ReadAsync(tls, token), CoopClaimJson.Default.CoopClaimReply)
            ?? throw new InvalidDataException("Empty legacy Coop claim reply.");
    }
}
