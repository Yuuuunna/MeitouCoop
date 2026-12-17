using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meitou.Content;

namespace Meitou.ModSync;

/// <summary>
/// Persisted user consent entry remembering approval to load a specific set of C# code-mod assemblies from a specific multiplayer server.
/// </summary>
/// <param name="ServerKey">Normalized server endpoint or Steam lobby key (for example <c>127.0.0.1:27800</c>).</param>
/// <param name="ManifestHash">The server's <c>ModParityManifest.Hash</c> at approval time.</param>
/// <param name="CodeDigest">Deterministic SHA-256 digest over every executable code-mod name and version/code digest in the set.</param>
/// <param name="CodeMods">Ordered names of the code mods covered by this approval.</param>
/// <param name="ApprovedAtUtc">ISO-8601 UTC timestamp when the player explicitly consented.</param>
public sealed record TrustedServerModSet(
    string ServerKey,
    string ManifestHash,
    string CodeDigest,
    string[] CodeMods,
    string ApprovedAtUtc);

/// <summary>
/// Root JSON document persisted at <c>&lt;data&gt;/server-mods/trusted-code-mods.json</c>.
/// </summary>
/// <param name="Entries">Remembered code-mod approvals.</param>
public sealed record TrustedServerModSetFile(TrustedServerModSet[] Entries);

/// <summary>
/// Native AOT source-generated JSON serializer context for <see cref="TrustedServerModSetFile"/>.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TrustedServerModSetFile))]
internal partial class TrustedServerModJsonContext : JsonSerializerContext;

/// <summary>
/// Tracks explicit user consent before executing C# code-mod DLLs synchronized from a multiplayer server. Approvals bind the normalized server
/// endpoint, manifest hash, and exact SHA-256 code-mod digest so any changed or added DLL requires fresh user confirmation.
/// </summary>
public static class TrustedServerModSets
{
    /// <summary>
    /// Path to <c>&lt;data&gt;/server-mods/trusted-code-mods.json</c>.
    /// </summary>
    public static string FilePath => DataFolder.Folder("server-mods", "trusted-code-mods.json");

    /// <summary>
    /// Normalizes a server host/endpoint string for consent lookup.
    /// </summary>
    public static string NormalizeServerKey(string serverEndpoint) => serverEndpoint.Trim().ToLowerInvariant();

    /// <summary>
    /// Computes the deterministic SHA-256 digest binding every code-bearing mod in a <see cref="DirectModCatalog"/>.
    /// </summary>
    public static string ComputeCodeDigest(DirectModCatalog catalog) =>
        ComputeCodeDigest(catalog.Mods.Where(m => m.HasCode).Select(m => (m.Name, m.VersionSha256)));

    /// <summary>
    /// Computes the deterministic SHA-256 digest over <c>(ModName, Digest)</c> pairs for all executable code mods in a server's mod set.
    /// </summary>
    public static string ComputeCodeDigest(IEnumerable<(string ModName, string Digest)> codeMods)
    {
        var ordered = codeMods
            .OrderBy(m => m.ModName, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0) return "";

        var sb = new StringBuilder();
        foreach ((string name, string digest) in ordered)
            sb.Append(name).Append('\0').Append(digest.ToLowerInvariant()).Append('\n');

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// Whether the player has already consented to run the exact code-mod set identified by <paramref name="serverEndpoint"/>,
    /// <paramref name="manifestHash"/>, and <paramref name="codeDigest"/>. Returns true immediately when <paramref name="codeDigest"/> is empty
    /// (pure data/asset mods execute no C# assemblies).
    /// </summary>
    public static bool IsTrusted(string serverEndpoint, string manifestHash, string codeDigest)
    {
        if (string.IsNullOrEmpty(codeDigest)) return true;

        string key = NormalizeServerKey(serverEndpoint);
        foreach (var entry in ReadAll())
        {
            if (string.Equals(entry.ServerKey, key, StringComparison.Ordinal)
                && string.Equals(entry.ManifestHash, manifestHash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.CodeDigest, codeDigest, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Records the player's explicit consent for <paramref name="serverEndpoint"/>'s <paramref name="manifestHash"/> and <paramref name="codeDigest"/>.
    /// </summary>
    public static void RememberTrust(string serverEndpoint, string manifestHash, string codeDigest, IEnumerable<string> codeModNames)
    {
        if (string.IsNullOrEmpty(codeDigest)) return;

        string key = NormalizeServerKey(serverEndpoint);
        var entries = ReadAll()
            .Where(e => !(string.Equals(e.ServerKey, key, StringComparison.Ordinal)
                && string.Equals(e.ManifestHash, manifestHash, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        entries.Add(new TrustedServerModSet(
            key,
            manifestHash.ToLowerInvariant(),
            codeDigest.ToLowerInvariant(),
            [.. codeModNames.OrderBy(n => n, StringComparer.Ordinal)],
            DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));

        string path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new TrustedServerModSetFile([.. entries]),
            TrustedServerModJsonContext.Default.TrustedServerModSetFile);
        AtomicFile.WriteAllBytes(path, bytes);
    }

    /// <summary>
    /// Reads all stored consent entries; returns an empty array when the file does not exist or is unreadable.
    /// </summary>
    public static IReadOnlyList<TrustedServerModSet> ReadAll()
    {
        string path = FilePath;
        if (!File.Exists(path)) return [];

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            var parsed = JsonSerializer.Deserialize(bytes, TrustedServerModJsonContext.Default.TrustedServerModSetFile);
            return parsed?.Entries ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
