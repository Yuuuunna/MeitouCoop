using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Meitou.Connections;

/// <summary>
/// A mod slot and its exact version, independent of load order, code permissions and archive encoding.
/// </summary>
public sealed record ServerModVersion(int Slot, string Name, string Fingerprint, ServerModFile[] Files)
{
    /// <summary>
    /// Groups a validated inventory in one pass; only file paths and bytes contribute to each version fingerprint.
    /// </summary>
    public static ServerModVersion[] FromManifest(ServerModManifest manifest)
    {
        manifest.Validate();
        var folders = manifest.Files.ToLookup(f => f.Path[5..f.Path.IndexOf('/', 5)], StringComparer.Ordinal);
        return [.. manifest.Mods.Select((mod, slot) => Create(slot, mod.Name, folders[mod.Name]))];
    }

    /// <summary>
    /// Uses path-sorted records with a separator forbidden in portable paths and normalizes hexadecimal case.
    /// </summary>
    static ServerModVersion Create(int slot, string name, IEnumerable<ServerModFile> inventory)
    {
        var files = inventory.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
        var text = new StringBuilder();
        foreach (var file in files)
        {
            text.Append(file.Path).Append('\n').Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append(file.Sha256.ToUpperInvariant()).Append('\n');
        }

        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        return new(slot, name, fingerprint, files);
    }
}
