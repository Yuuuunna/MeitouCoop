using System.Security.Cryptography;
using System.Text;

namespace Meitou.Launcher;

/// <summary>
/// One named player identity key file stored in <c>&lt;data&gt;/accounts/&lt;name&gt;.key</c>.
/// </summary>
public sealed record PlayerAccountEntry(string Name, string KeyFilePath, string Identity)
{
    public override string ToString() => $"{Name}  ({Identity})";
}

/// <summary>
/// Manages named ECDSA P-256 PKCS#8 <c>player.key</c> files under <c>&lt;launcher-data&gt;/accounts/</c>, producing the exact
/// <c>key_&lt;32-hex&gt;</c> identity strings used by upstream <c>PlayerKey</c> and <c>JoinProof</c>.
/// </summary>
static class PlayerAccountStore
{
    const string DefaultAccountName = "default";

    /// <summary>
    /// Directory holding named <c>*.key</c> files inside the launcher's active data folder.
    /// </summary>
    public static string AccountsDirectory => Path.Combine(LauncherConfig.DataDirectory, "accounts");

    /// <summary>
    /// Lists all valid named accounts, bootstrapping <c>default.key</c> (from <c>multiplayer/player.key</c> when present, else newly generated) if none exist.
    /// </summary>
    public static List<PlayerAccountEntry> ListAccounts()
    {
        Directory.CreateDirectory(AccountsDirectory);
        var entries = ScanExisting();
        if (entries.Count == 0)
        {
            var created = EnsureDefaultAccount();
            entries.Add(created);
        }

        return entries;
    }

    /// <summary>
    /// Creates a new ECDSA P-256 PKCS#8 account key under <paramref name="rawName"/>.
    /// </summary>
    public static PlayerAccountEntry CreateAccount(string rawName)
    {
        string name = ValidateAccountName(rawName);
        Directory.CreateDirectory(AccountsDirectory);
        string path = Path.Combine(AccountsDirectory, name + ".key");
        if (File.Exists(path))
            throw new InvalidOperationException($"Account '{name}' already exists.");

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WritePrivateKeyAtomically(path, ecdsa.ExportPkcs8PrivateKey());
        return new PlayerAccountEntry(name, path, ComputeIdentity(ecdsa));
    }

    /// <summary>
    /// Imports an existing PKCS#8 P-256 <c>player.key</c> file under <paramref name="rawName"/>.
    /// </summary>
    public static PlayerAccountEntry ImportAccount(string rawName, string sourceKeyPath)
    {
        string name = ValidateAccountName(rawName);
        string fullSource = Path.GetFullPath(sourceKeyPath);
        byte[] bytes = File.ReadAllBytes(fullSource);
        string identity = ReadIdentityFromPkcs8(bytes);

        Directory.CreateDirectory(AccountsDirectory);
        string targetPath = Path.Combine(AccountsDirectory, name + ".key");
        WritePrivateKeyAtomically(targetPath, bytes);
        return new PlayerAccountEntry(name, targetPath, identity);
    }

    /// <summary>
    /// Deletes a named account key file; refuses if only one account remains.
    /// </summary>
    public static void DeleteAccount(string name)
    {
        var all = ListAccounts();
        if (all.Count <= 1)
            throw new InvalidOperationException("Keep at least one player identity.");

        var match = all.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is not null && File.Exists(match.KeyFilePath))
            File.Delete(match.KeyFilePath);
    }

    /// <summary>
    /// Resolves the active account by <paramref name="preferredName"/>, falling back to the first available account.
    /// </summary>
    public static PlayerAccountEntry ResolveActive(string? preferredName)
    {
        var accounts = ListAccounts();
        return accounts.FirstOrDefault(a => string.Equals(a.Name, preferredName, StringComparison.OrdinalIgnoreCase))
            ?? accounts[0];
    }

    static List<PlayerAccountEntry> ScanExisting()
    {
        var list = new List<PlayerAccountEntry>();
        if (!Directory.Exists(AccountsDirectory)) return list;

        foreach (string file in Directory.EnumerateFiles(AccountsDirectory, "*.key"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.')) continue;

            try
            {
                string id = ReadIdentityFromPkcs8(File.ReadAllBytes(file));
                list.Add(new PlayerAccountEntry(name, Path.GetFullPath(file), id));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
            }
        }

        list.Sort(static (a, b) =>
        {
            bool aDef = string.Equals(a.Name, DefaultAccountName, StringComparison.OrdinalIgnoreCase);
            bool bDef = string.Equals(b.Name, DefaultAccountName, StringComparison.OrdinalIgnoreCase);
            if (aDef != bDef) return aDef ? -1 : 1;
            return StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
        });
        return list;
    }

    static PlayerAccountEntry EnsureDefaultAccount()
    {
        string targetPath = Path.Combine(AccountsDirectory, DefaultAccountName + ".key");
        string legacyDefault = Path.Combine(LauncherConfig.DataDirectory, "multiplayer", "player.key");

        if (File.Exists(legacyDefault))
        {
            try
            {
                byte[] existing = File.ReadAllBytes(legacyDefault);
                string id = ReadIdentityFromPkcs8(existing);
                WritePrivateKeyAtomically(targetPath, existing);
                return new PlayerAccountEntry(DefaultAccountName, Path.GetFullPath(targetPath), id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
            }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        WritePrivateKeyAtomically(targetPath, ecdsa.ExportPkcs8PrivateKey());
        return new PlayerAccountEntry(DefaultAccountName, Path.GetFullPath(targetPath), ComputeIdentity(ecdsa));
    }

    static string ReadIdentityFromPkcs8(byte[] pkcs8Bytes)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8Bytes, out int read);
        var parameters = key.ExportParameters(includePrivateParameters: false);
        if (read != pkcs8Bytes.Length || parameters.Curve.Oid?.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException("The key file is not a valid ECDSA P-256 PKCS#8 player key.");

        return ComputeIdentity(key);
    }

    static string ComputeIdentity(ECDsa key)
    {
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        byte[] digest = SHA256.HashData(publicKey);
        return "key_" + Convert.ToHexStringLower(digest.AsSpan(0, 16));
    }

    static void WritePrivateKeyAtomically(string targetPath, byte[] pkcs8Bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        string temp = targetPath + ".new";
        File.WriteAllBytes(temp, pkcs8Bytes);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, targetPath, overwrite: true);
    }

    static string ValidateAccountName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            throw new ArgumentException("Enter a name for the player identity.", nameof(rawName));

        string trimmed = rawName.Trim();
        if (trimmed.Length > 48)
            throw new ArgumentException("Identity name must be 48 characters or fewer.", nameof(rawName));

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(trimmed.Length);
        foreach (char ch in trimmed)
        {
            if (ch is '/' or '\\' or '.' && builder.Length == 0 || Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch))
                throw new ArgumentException($"Identity name contains an unsupported character '{ch}'.", nameof(rawName));
            builder.Append(ch);
        }

        string cleaned = builder.ToString().Trim('.');
        if (cleaned.Length == 0)
            throw new ArgumentException("Enter a valid player identity name.", nameof(rawName));
        return cleaned;
    }
}
