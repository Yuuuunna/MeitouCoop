using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meitou.Connections;
using Meitou.Networking;
using Meitou.Simulation;

namespace Meitou.Server;
public sealed class AuthenticatedAccount
{
    internal AuthenticatedAccount(object issuer, Guid id, ulong revision) => (Issuer, Id, Revision) = (issuer, id, revision);
    internal object Issuer { get; }
    public Guid Id { get; }
    public ulong Revision { get; }
    public AccountIdentity Identity => LocalIdentity(Id);

    /// <summary>
    /// Provider used by both old GUID credentials and launcher accounts.
    /// </summary>
    internal const string Provider = "local-token";

    /// <summary>
    /// Maps the server account ID to its subject in world saves.
    /// </summary>
    internal static AccountIdentity LocalIdentity(Guid id) => new(Provider, id.ToString("N"));
}

public sealed record IssuedCredential(Guid Account, string Token)
{
    public override string ToString() => $"IssuedCredential {{ Account = {Account}, Token = [redacted] }}";
}

public sealed record ServerAccount(Guid Id, string Name, ulong Revision, bool Enabled);
/// <summary>
/// Server-wide account names and credential digests, separate from the world checkpoints.
/// </summary>
public sealed class TokenAccountStore
{
    const int MaximumBytes = 8 * 1024 * 1024, MaximumAccounts = 10000;
    static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 8,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    readonly string _path;
    readonly object _issuer = new();
    readonly Action? _beforePublish;
    readonly Lock _cacheGate = new();
    Dictionary<Guid, Entry>? _cached;
    long _cacheUntil;
    readonly Queue<long> _deviceRegistrations = new();
    public TokenAccountStore(string path, Action? beforePublish = null) => (this._path, this._beforePublish) = (Path.GetFullPath(path), beforePublish);
    sealed record Entry(Guid Id, string Name, ulong Revision, bool Enabled, string Digest)
    {
        public string? PasswordSalt { get; init; }
        public string? LauncherDigest { get; init; }
    }
    sealed record Document(int Version, Entry[] Accounts);
    public IReadOnlyList<ServerAccount> List() => Read().Accounts.Select(e => new ServerAccount(e.Id, e.Name, e.Revision, e.Enabled)).ToArray();
    public IssuedCredential Create(string name)
    {
        if (!ValidName(name))
            throw new ArgumentException("Account label must contain 1–64 non-control characters without surrounding whitespace.", nameof(name));
        var credential = new IssuedCredential(Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        Mutate(doc =>
        {
            if (doc.Accounts.Length >= MaximumAccounts || doc.Accounts.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Account limit or duplicate account label.");
            return doc with
            {
                Accounts = [..doc.Accounts, new(credential.Account, name, 1, true, Digest(credential.Token))]
            };
        });
        return credential;
    }

    public bool RegisterDevice(AuthenticationRequest request)
    {
        if (!AuthenticationProtocol.ValidCredential(request))
            return false;
        if (Read().Accounts.Any(e => e.Id == request.Account))
            return Authenticate(request)is not null;
        lock (_deviceRegistrations)
        {
            long now = Stopwatch.GetTimestamp();
            while (_deviceRegistrations.TryPeek(out long previous) && Stopwatch.GetElapsedTime(previous, now).TotalMinutes >= 1)
                _deviceRegistrations.Dequeue();
            if (_deviceRegistrations.Count >= 32)
                return false;
            _deviceRegistrations.Enqueue(now);
            Mutate(doc =>
            {
                if (doc.Accounts.Any(e => e.Id == request.Account))
                    return doc;
                if (doc.Accounts.Length >= MaximumAccounts)
                    throw new InvalidOperationException("Account limit reached.");
                string name = "device-" + request.Account.ToString("N");
                if (doc.Accounts.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || e.Digest == Digest(request.Token)))
                    throw new InvalidOperationException("Device identity conflicts with an existing account.");
                return doc with
                {
                    Accounts = [..doc.Accounts, new(request.Account, name, 1, true, Digest(request.Token))]
                };
            });
        }

        return Authenticate(request)is not null;
    }

    /// <summary>
    /// Accounts that already support password login; a disabled named account is still bound.
    /// </summary>
    internal HashSet<AccountIdentity> NamedAccounts() => Read().Accounts.Where(a => a.PasswordSalt is not null)
        .Select(a => AuthenticatedAccount.LocalIdentity(a.Id)).ToHashSet();

    /// <summary>
    /// Logs in by name without changing the account GUID or invalidating other devices' remembered tokens.
    /// </summary>
    internal LauncherCredential? Login(string name, string password)
    {
        var entry = Read().Accounts.FirstOrDefault(a => a.Enabled && a.PasswordSalt is not null && NameMatches(a, name));
        if (entry?.PasswordSalt is not { } salt) return null;

        string token = PasswordToken(password, salt);
        return Matches(Digest(token), entry.LauncherDigest) ? new(entry.Id, token) : null;
    }

    /// <summary>
    /// Explicitly registers an account, or adds password login to the exact GUID proven by a legacy credential.
    /// </summary>
    internal (AccountResult Result, LauncherCredential? Credential) SetPassword(string name, string password, LauncherCredential? legacy)
    {
        string salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string token = PasswordToken(password, salt);
        LauncherCredential? issued = null;
        var result = AccountResult.Ok;
        Mutate(doc =>
        {
            var old = legacy is null ? null : doc.Accounts.FirstOrDefault(a => a.Id == legacy.Account && a.Enabled &&
                Matches(Digest(legacy.Token), a.Digest));
            if (legacy is not null && old is null) result = AccountResult.LoginFailed;
            else if (old?.PasswordSalt is not null) result = AccountResult.AlreadyUpgraded;
            else if (doc.Accounts.Any(a => a.Id != old?.Id && NameMatches(a, name))) result = AccountResult.NameUnavailable;
            else if (old is null && doc.Accounts.Length >= MaximumAccounts) result = AccountResult.Closed;
            if (result != AccountResult.Ok) return doc;

            var entry = old ?? new Entry(Guid.NewGuid(), name, 1, true, Digest(Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));
            entry = entry with { Name = name, PasswordSalt = salt, LauncherDigest = Digest(token) };
            issued = new(entry.Id, token);
            return old is null ? doc with { Accounts = [.. doc.Accounts, entry] } : Replace(doc, old.Id, _ => entry);
        });
        return (result, issued);
    }

    /// <summary>
    /// Credential derivation needs no password policy, plaintext password or server-side plaintext token.
    /// </summary>
    static string PasswordToken(string password, string salt) => Convert.ToHexString(
        Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(salt), 100_000, HashAlgorithmName.SHA256, 32));

    /// <summary>
    /// Account labels are case-insensitive but keep their chosen spelling.
    /// </summary>
    static bool NameMatches(Entry entry, string name) => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks the stored digest without exposing the supplied token.
    /// </summary>
    static bool Matches(string supplied, string? expected) => expected is not null &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(supplied), Convert.FromHexString(expected));

    public IssuedCredential Rotate(Guid account)
    {
        var credential = new IssuedCredential(account, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        Mutate(doc => Replace(doc, account, e => e with { Digest = Digest(credential.Token), Revision = checked(e.Revision + 1) }));
        return credential;
    }

    public void SetEnabled(Guid account, bool enabled) => Mutate(doc => Replace(doc, account, e => e.Enabled == enabled ? e : e with { Enabled = enabled, Revision = checked(e.Revision + 1) }));
    public AuthenticatedAccount? Authenticate(AuthenticationRequest request) => AuthenticateNamed(request).Principal;

    /// <summary>
    /// Returns the current canonical label only after authenticating an internal token.
    /// </summary>
    internal (AuthenticatedAccount? Principal, string? Name) AuthenticateNamed(AuthenticationRequest request)
    {
        if (!AuthenticationProtocol.ValidCredential(request)) return default;

        var entry = Read().Accounts.FirstOrDefault(e => e.Id == request.Account);
        string supplied = Digest(request.Token);
        if (entry is not { Enabled: true } || !Matches(supplied, entry.Digest) && !Matches(supplied, entry.LauncherDigest)) return default;

        lock (_cacheGate)
            _cached = null; // a freshly verified login must be rechecked against current revisions
        return (new(_issuer, entry.Id, entry.Revision), entry.Name);
    }

    public bool IsCurrent(AuthenticatedAccount principal)
    {
        if (!ReferenceEquals(principal.Issuer, _issuer))
            return false;
        lock (_cacheGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (_cached is null || now >= _cacheUntil)
            {
                _cached = Read().Accounts.ToDictionary(e => e.Id);
                _cacheUntil = now + Stopwatch.Frequency;
            }

            return _cached.TryGetValue(principal.Id, out var entry) && entry.Enabled && entry.Revision == principal.Revision;
        }
    }

    static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(token)));
    static bool ValidName(string? name) => name is { Length: > 0 and <= 64 } && name.Trim() == name && !name.Any(char.IsControl);
    static Document Replace(Document doc, Guid account, Func<Entry, Entry> replace)
    {
        if (!doc.Accounts.Any(e => e.Id == account))
            throw new KeyNotFoundException("Unknown account.");
        return doc with
        {
            Accounts = doc.Accounts.Select(e => e.Id == account ? replace(e) : e).ToArray()
        };
    }

    Document Read()
    {
        if (!File.Exists(_path))
            return new(1, []);
        using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > MaximumBytes)
            throw new InvalidDataException("Invalid account-store size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 8 });
            var fields = new Stack<HashSet<string>>();
            while (reader.Read())
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        fields.Push(new(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        fields.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (!fields.Peek().Add(reader.GetString()!))
                            throw new InvalidDataException("Duplicate account-store field.");
                        break;
                }

            var doc = JsonSerializer.Deserialize<Document>(bytes, Json) ?? throw new InvalidDataException("Missing account store.");
            Validate(doc);
            return doc;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Malformed account store.", e);
        }
    }

    static void Validate(Document doc)
    {
        if (doc.Version != 1 || doc.Accounts is null || doc.Accounts.Length > MaximumAccounts || doc.Accounts.Any(e => e is null || e.Id == Guid.Empty || !ValidName(e.Name) || e.Revision == 0 || e.Digest is not { Length: 64 } || e.Digest.Any(c => !char.IsAsciiHexDigitUpper(c))) || doc.Accounts.Select(e => e.Id).Distinct().Count() != doc.Accounts.Length || doc.Accounts.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != doc.Accounts.Length || doc.Accounts.Select(e => e.Digest).Distinct(StringComparer.Ordinal).Count() != doc.Accounts.Length)
            throw new InvalidDataException("Invalid account-store records.");
        if (doc.Accounts.Any(e => (e.PasswordSalt, e.LauncherDigest) != (null, null) &&
            (!ValidHex(e.PasswordSalt, 32) || !ValidHex(e.LauncherDigest, 64))))
            throw new InvalidDataException("Invalid password records.");
    }

    /// <summary>
    /// Only canonical fixed-size hex is stored for salts and digests.
    /// </summary>
    static bool ValidHex(string? value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigitUpper);

    /// <summary>
    /// Serializes in-process writers before taking the existing cross-process lock.
    /// </summary>
    readonly Lock _writeGate = new();

    void Mutate(Func<Document, Document> change)
    {
        lock (_writeGate) WriteChange(change);
    }

    /// <summary>
    /// Publishes the new account database after flushing it.
    /// </summary>
    void WriteChange(Func<Document, Document> change)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        using var gate = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Read();
        var updated = change(current);
        if (ReferenceEquals(current, updated)) return;

        Validate(updated);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(updated, Json);
        if (bytes.Length > MaximumBytes)
            throw new InvalidDataException("Account store is too large.");
        string temporary = Path.Combine(directory, ".accounts-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }

            _beforePublish?.Invoke();
            lock (_cacheGate)
            {
                File.Move(temporary, _path, overwrite: true);
                _cached = null;
            }
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}