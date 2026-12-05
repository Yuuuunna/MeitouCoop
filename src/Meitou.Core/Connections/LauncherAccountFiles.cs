using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Meitou.Connections;

/// <summary>
/// The last named credential for a verified server. Only the token, not the password, is remembered.
/// </summary>
public sealed record RememberedServerAccount(string Name, LauncherCredential Credential);

/// <summary>
/// Fixed per-user account directory shared by launchers and the game, independent of client installs and game saves.
/// </summary>
public static class LauncherAccountFiles
{
    /// <summary>
    /// The verified certificate identity passed to the game (not a secret).
    /// </summary>
    public const string ServerEnvironment = "MEITOU_ACCOUNT_SERVER";

    /// <summary>
    /// The account expected by this launch, to detect a concurrent account switch.
    /// </summary>
    public const string AccountEnvironment = "MEITOU_ACCOUNT_ID";

    /// <summary>
    /// Remembers identities and credentials outside launcher-specific configuration.
    /// </summary>
    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "accounts");

    /// <summary>
    /// Returns the pinned identity of a previously trusted endpoint.
    /// </summary>
    public static string? TrustedIdentity(string address)
    {
        string path = AddressPin(address);
        if (!File.Exists(path)) return null;

        string identity = File.ReadAllText(path);
        return LauncherAccountProtocol.ValidIdentity(identity) ? identity : throw new InvalidDataException("Invalid saved server identity.");
    }

    /// <summary>
    /// Records a verified endpoint without treating it as the account key.
    /// </summary>
    public static void Trust(string address, string identity) => Write(AddressPin(address), Encoding.UTF8.GetBytes(identity));

    /// <summary>
    /// Reads the last account used on this server, even after a move to a different endpoint.
    /// </summary>
    public static RememberedServerAccount? Read(string identity)
    {
        string path = AccountPath(identity);
        if (!File.Exists(path)) return null;

        var account = JsonSerializer.Deserialize(File.ReadAllBytes(path), AccountJson.Default.RememberedServerAccount);
        return account?.Credential is { IsValid: true } ? account : throw new InvalidDataException("Invalid saved account.");
    }

    /// <summary>
    /// Atomically replaces the last account cache without storing its password.
    /// </summary>
    public static void Save(string identity, RememberedServerAccount account) =>
        Write(AccountPath(identity), JsonSerializer.SerializeToUtf8Bytes(account, AccountJson.Default.RememberedServerAccount));

    /// <summary>
    /// Reads the old address-keyed device file, without creating, updating or deleting anything.
    /// </summary>
    public static LauncherCredential? ReadLegacy(string address)
    {
        var (host, port) = ServerAddress.Parse(address);
        string? configured = Environment.GetEnvironmentVariable("MEITOU_IDENTITY_DIRECTORY");
        string folder = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou", "identities") : configured;
        string path = Path.Combine(folder, Hash($"{host}:{port}") + ".json");
        return File.Exists(path) ? ImportLegacy(path) : null;
    }

    /// <summary>
    /// Reads the credential common to a legacy device file and a legacy connection profile.
    /// </summary>
    public static LauncherCredential ImportLegacy(string path)
    {
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("Invalid legacy credential file.");

        var credential = JsonSerializer.Deserialize(File.ReadAllBytes(path), AccountJson.Default.LauncherCredential);
        return credential is { IsValid: true } ? credential : throw new InvalidDataException("Invalid legacy credential file.");
    }

    /// <summary>
    /// Keeps endpoint lookups separately from server/account files.
    /// </summary>
    static string AddressPin(string address) => Path.Combine(Folder, "address-" + Hash(ServerAddress.Normalize(address).ToLowerInvariant()));

    /// <summary>
    /// Only a proven certificate fingerprint is a valid account file key.
    /// </summary>
    static string AccountPath(string identity) => LauncherAccountProtocol.ValidIdentity(identity) ? Path.Combine(Folder, identity + ".json")
        : throw new InvalidDataException("Invalid server identity.");

    /// <summary>
    /// Matches legacy endpoint key formatting, including the uppercase output.
    /// </summary>
    static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Publishes a complete per-user file, with user-only access on Unix.
    /// </summary>
    static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Folder);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var file = new FileStream(temporary, options)) file.Write(bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
