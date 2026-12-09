using System.Text.Json;
using System.Text.Json.Serialization;
using Meitou.Connections;

namespace Meitou.Launcher;

/// <summary>
/// One retained login, attached to the connection address chosen by the player.
/// </summary>
sealed record SavedServerLogin(string Address, string Identity, RememberedServerAccount Account)
{
    /// <summary>
    /// Labels the picker without displaying server identifiers or tokens.
    /// </summary>
    public override string ToString() => Account.Name + " — " + Address;
}

/// <summary>
/// Launcher-owned remembered logins, ordered with the default first for each address.
/// </summary>
static class ServerAccountPool
{
    /// <summary>
    /// The per-user file stays put when the launcher or game installation moves.
    /// </summary>
    static string PathToPool => Path.Combine(LauncherConfig.HomeDirectory, "server-accounts.json");

    /// <summary>
    /// Past single-account entries are imported once, even if the player later forgets them.
    /// </summary>
    internal sealed record Document(SavedServerLogin[] Logins, string[] Imported);

    /// <summary>
    /// Returns all logins in default-first order without contacting the servers.
    /// </summary>
    public static IReadOnlyList<SavedServerLogin> List() => Read().Logins;

    /// <summary>
    /// Finds local choices by the address in the launcher, not by automatic server identification.
    /// </summary>
    public static bool MatchesAddress(SavedServerLogin login, string address) =>
        login.Address.Equals(address, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Saves a successful login or makes a remembered login the default for its address.
    /// </summary>
    public static void Remember(SavedServerLogin login)
    {
        var doc = Read();
        var others = doc.Logins.Where(row => !SameAccount(row, login));
        Write(doc with { Logins = [login, .. others], Imported = [.. doc.Imported.Append(login.Identity).Distinct()] });
    }

    /// <summary>
    /// Imports previously remembered accounts from known addresses without modifying the old credential files.
    /// </summary>
    public static void Import(IEnumerable<string> addresses)
    {
        var doc = Read();
        var imported = doc.Imported.ToHashSet(StringComparer.Ordinal);
        List<SavedServerLogin> additions = [];
        foreach (string address in addresses.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            if (LauncherAccountFiles.TrustedIdentity(address) is not { } identity || imported.Contains(identity)) continue;
            if (LauncherAccountFiles.Read(identity) is not { } account) continue;

            additions.Add(new(ServerAddress.Normalize(address), identity, account));
            imported.Add(identity);
        }

        if (additions.Count > 0) Write(new([.. doc.Logins, .. additions], [.. imported]));
    }

    /// <summary>
    /// Removes a local login; the corresponding server account and its characters are unchanged.
    /// </summary>
    public static void Forget(SavedServerLogin login)
    {
        var doc = Read();
        Write(doc with { Logins = doc.Logins.Where(row => !SameAccount(row, login)).ToArray() });
    }

    /// <summary>
    /// The same account may be moved to a different address, but a GUID on another server is not the same account.
    /// </summary>
    static bool SameAccount(SavedServerLogin left, SavedServerLogin right) =>
        left.Identity == right.Identity && left.Account.Credential.Account == right.Account.Credential.Account;

    /// <summary>
    /// Loads a complete snapshot or reports damaged local state.
    /// </summary>
    static Document Read()
    {
        if (!File.Exists(PathToPool)) return new([], []);

        var doc = JsonSerializer.Deserialize(File.ReadAllBytes(PathToPool), AccountPoolJson.Default.Document);
        return doc is { Logins: not null, Imported: not null } ? doc : throw new InvalidDataException("Invalid saved account pool.");
    }

    /// <summary>
    /// Publishes accounts together with their order and import state.
    /// </summary>
    static void Write(Document document)
    {
        Directory.CreateDirectory(LauncherConfig.HomeDirectory);
        string temporary = PathToPool + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var file = new FileStream(temporary, options)) JsonSerializer.Serialize(file, document, AccountPoolJson.Default.Document);
            File.Move(temporary, PathToPool, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

[JsonSerializable(typeof(ServerAccountPool.Document))]
internal sealed partial class AccountPoolJson : JsonSerializerContext;
