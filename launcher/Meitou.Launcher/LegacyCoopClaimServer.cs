using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Meitou.Content;
using Meitou.Data.Save;

namespace Meitou.Launcher;

/// <summary>Serves authenticated, one-time legacy claims for one selected migrated save.</summary>
sealed class LegacyCoopClaimServer : IDisposable
{
    sealed record Account(Guid Id, string Name, string Digest, string? Salt, string? LauncherDigest);
    readonly string _save, _ledgerPath, _world;
    readonly int _rconPort;
    readonly string _rconPassword;
    readonly Action<string> _log;
    readonly Dictionary<Guid, Account> _accounts;
    readonly Dictionary<string, Account> _names;
    readonly Lock _passwordGate = new();
    readonly Dictionary<Guid, (long Started, int Attempts)> _passwordAttempts = [];
    readonly Dictionary<Guid, (string Faction, ulong Player)> _factions;
    readonly Dictionary<Guid, string> _claims;
    readonly X509Certificate2 _certificate;
    readonly TcpListener _listener;
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _clients = new(8);
    readonly SemaphoreSlim _commit = new(1);

    internal LegacyCoopClaimServer(string save, string? oldData, int port, int rconPort, string rconPassword, Action<string> log)
    {
        _save = Path.GetFullPath(save);
        _world = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_save)));
        _rconPort = rconPort;
        _rconPassword = rconPassword;
        _log = log;
        byte[] reportBytes = File.ReadAllBytes(Path.Combine(_save, "migration-report.json"));
        using var report = JsonDocument.Parse(reportBytes);
        string old = oldData ?? FindOldData(report.RootElement.GetProperty("sourceCheckpoint").GetString()!);
        _factions = [];
        var prebound = new Dictionary<Guid, string>();
        foreach (var row in report.RootElement.GetProperty("accounts").EnumerateArray())
        {
            if (!row.TryGetProperty("provider", out var provider) || provider.GetString() != "local-token") continue;
            if (!Guid.TryParse(row.GetProperty("subject").GetString(), out Guid account) || account == Guid.Empty) continue;
            string faction = row.GetProperty("targetFactionId").GetString()!;
            var identity = (faction, row.GetProperty("coopPlayerId").GetUInt64());
            if (_factions.TryGetValue(account, out var other) && other != identity)
                throw new InvalidDataException("A legacy Coop account maps to multiple players.");
            _factions[account] = identity;
            if (Optional(row, "boundPlayerKey") is { } bound) prebound.Add(account, bound);
        }
        if (_factions.Count == 0) throw new InvalidDataException("This migration report has no legacy Coop accounts to claim.");
        _accounts = ReadAccounts(Path.Combine(old, "accounts.json"));
        _names = _accounts.Values.Where(account => account.Salt is not null).ToDictionary(account => account.Name, StringComparer.OrdinalIgnoreCase);
        var ledgerDirectory = Path.GetFullPath(Path.Combine(_save, "..", "..", "legacy-coop-claims"));
        Directory.CreateDirectory(ledgerDirectory);
        _ledgerPath = Path.Combine(ledgerDirectory, Convert.ToHexString(SHA256.HashData(reportBytes)) + ".json");
        _claims = File.Exists(_ledgerPath)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(_ledgerPath), CoopClaimJson.Default.DictionaryGuidString)
                ?? throw new InvalidDataException("Invalid legacy Coop claim ledger.")
            : [];
        foreach (var (account, key) in prebound)
        {
            if (_claims.TryGetValue(account, out var previous) && previous != key)
                throw new InvalidDataException("A legacy Coop claim conflicts with a migration binding.");
            _claims[account] = key;
        }
        var storage = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
        _certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(old, "server.pfx"), null, storage);
        _listener = new TcpListener(IPAddress.Any, port);
        try
        {
            if (!_certificate.HasPrivateKey || _certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
                throw new AuthenticationException("The legacy Coop server certificate is expired or has no private key.");
            RestoreClaimedStarters();
            _listener.Start(16);
        }
        catch
        {
            _certificate.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Repair previous claims before the dedicated server reads the save, even when the player rejoins without claiming again.
    /// </summary>
    void RestoreClaimedStarters()
    {
        string path = Path.Combine(_save, SaveFolder.LastingIdsName);
        if (_claims.Count == 0 || !File.Exists(path)) return;

        var keys = _claims.ToDictionary(pair => _factions[pair.Key].Player, pair => pair.Value);
        byte[] original = File.ReadAllBytes(path);
        byte[] updated = SaveLastingIds.BindCoopOwners(original, keys);
        if (updated != original) AtomicFile.WriteAllBytes(path, updated);
    }

    static string FindOldData(string source)
    {
        for (var parent = new DirectoryInfo(source); parent is not null; parent = parent.Parent)
        {
            if (File.Exists(Path.Combine(parent.FullName, "accounts.json")) && File.Exists(Path.Combine(parent.FullName, "server.pfx")))
                return parent.FullName;
        }
        throw new FileNotFoundException("The old Coop server data folder must contain accounts.json and server.pfx.");
    }

    static Dictionary<Guid, Account> ReadAccounts(string path)
    {
        if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("The legacy account store is too large.");
        using var file = JsonDocument.Parse(File.ReadAllBytes(path));
        if (file.RootElement.GetProperty("Version").GetInt32() != 1) throw new InvalidDataException("Unsupported legacy account store version.");
        var result = new Dictionary<Guid, Account>();
        foreach (var row in file.RootElement.GetProperty("Accounts").EnumerateArray())
        {
            if (!row.GetProperty("Enabled").GetBoolean()) continue;
            var account = new Account(row.GetProperty("Id").GetGuid(), row.GetProperty("Name").GetString()!,
                row.GetProperty("Digest").GetString()!, Optional(row, "PasswordSalt"), Optional(row, "LauncherDigest"));
            result.Add(account.Id, account);
        }
        return result;
    }

    static string? Optional(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;

    internal async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                if (_clients.Wait(0)) _ = ServeAsync(client);
                else client.Dispose();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The hosted server stopped.
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        try
        {
            using (client)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                var token = timeout.Token;
                using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ApplicationProtocols = [LegacyCoopClaimProtocol.Application],
                }, token);
                if (tls.NegotiatedApplicationProtocol != LegacyCoopClaimProtocol.Application) return;
                byte[] challenge = RandomNumberGenerator.GetBytes(LegacyCoopClaimProtocol.ChallengeBytes);
                await LegacyCoopClaimProtocol.WriteAsync(tls, challenge, token);
                byte[] frame = await LegacyCoopClaimProtocol.ReadAsync(tls, token);
                CoopClaimRequest? request;
                try { request = JsonSerializer.Deserialize(frame, CoopClaimJson.Default.CoopClaimRequest); }
                finally { CryptographicOperations.ZeroMemory(frame); }
                CoopClaimReply reply = request is null ? new(false, "invalid") : await ClaimAsync(request, challenge, token);
                await LegacyCoopClaimProtocol.WriteAsync(tls, JsonSerializer.SerializeToUtf8Bytes(reply, CoopClaimJson.Default.CoopClaimReply), token);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or AuthenticationException or JsonException
            or CryptographicException or OperationCanceledException or InvalidOperationException or FormatException)
        {
            // A failed peer handshake cannot stop the listener. Log the category without any credential payload.
            System.Diagnostics.Trace.TraceWarning("Legacy Coop claim request ended: {0}", e.GetType().Name);
        }
        finally
        {
            _clients.Release();
        }
    }

    Guid Authenticate(CoopClaimRequest request)
    {
        if (request.Token is { Length: 64 } token && token.All(char.IsAsciiHexDigit) && _accounts.TryGetValue(request.Account, out var remembered))
        {
            byte[] digest = SHA256.HashData(Convert.FromHexString(token));
            if (Matches(digest, remembered.Digest) || Matches(digest, remembered.LauncherDigest)) return remembered.Id;
        }
        if (request.Name is not { Length: > 0 and <= 64 } name || request.Password is not { Length: > 0 and <= 256 } password)
            return Guid.Empty;
        if (!_names.TryGetValue(name, out var named) || named.Salt is not { } salt) return Guid.Empty;
        if (!TakePasswordAttempt(named.Id)) return Guid.Empty;
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(salt), 100_000, HashAlgorithmName.SHA256, 32);
        try
        {
            if (!Matches(SHA256.HashData(derived), named.LauncherDigest)) return Guid.Empty;
            lock (_passwordGate) _passwordAttempts.Remove(named.Id);
            return named.Id;
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    bool TakePasswordAttempt(Guid account)
    {
        lock (_passwordGate)
        {
            var attempt = _passwordAttempts.GetValueOrDefault(account);
            if (Stopwatch.GetElapsedTime(attempt.Started) >= TimeSpan.FromMinutes(1)) attempt = (Stopwatch.GetTimestamp(), 0);
            if (attempt.Attempts >= 5) return false;
            _passwordAttempts[account] = (attempt.Started, attempt.Attempts + 1);
            return true;
        }
    }

    static bool Matches(byte[] digest, string? hex) => hex is { Length: 64 } && hex.All(char.IsAsciiHexDigit)
        && CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(hex));

    async Task<CoopClaimReply> ClaimAsync(CoopClaimRequest request, byte[] challenge, CancellationToken token)
    {
        string? key = LegacyCoopClaimProtocol.Identity(request, challenge);
        Guid account = key is null ? Guid.Empty : Authenticate(request);
        if (key is null || !_factions.TryGetValue(account, out var identity))
        {
            await Task.Delay(750, token);
            return new(false, "credentials");
        }

        await _commit.WaitAsync(token);
        try
        {
            if (_claims.TryGetValue(account, out string? previous) && previous != key) return new(false, "claimed");
            if (_claims.Any(pair => pair.Key != account && pair.Value == key)) return new(false, "key_used");
            if (previous is null)
            {
                var next = new Dictionary<Guid, string>(_claims) { [account] = key };
                AtomicFile.WriteAllBytes(_ledgerPath, JsonSerializer.SerializeToUtf8Bytes(next, CoopClaimJson.Default.DictionaryGuidString));
                _claims.Add(account, key);
            }

            var (faction, player) = identity;
            string target = Convert.ToHexString(Encoding.UTF8.GetBytes(faction));
            string command = string.Join(' ', "legacy-coop-bind", key, target, _world, player.ToString(System.Globalization.CultureInfo.InvariantCulture));
            string result = await ServerRconClient.ExecuteAsync(_rconPort, _rconPassword, command, token);
            if (result != "bound")
            {
                _log("legacy-coop-bind: " + result);
                return new(false, "unavailable");
            }
            await ServerRconClient.ExecuteAsync(_rconPort, _rconPassword, "save " + Path.GetFileName(_save), token, TimeSpan.FromSeconds(18));
            var clans = SaveClans.Read(SaveFolder.Open(_save), []);
            return clans?.Bindings.Any(b => b.PlayerId == key && b.Faction == faction) == true
                ? new(true, "") : new(false, "save_failed");
        }
        finally
        {
            _commit.Release();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate.Dispose();
    }
}
