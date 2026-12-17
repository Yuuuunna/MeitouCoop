using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Meitou.Simulation.Items;

/// <summary>
/// Bounded identity for a code-mod item tag on the network. The authoritative item and save retain the complete original tag.
/// </summary>
public static class ItemTagIdentity
{
    /// <summary>
    /// The first 128 bits of SHA-256 identify a tag alongside the inventory revision; visible definitions travel separately.
    /// </summary>
    const int DigestBytes = 16;

    /// <summary>
    /// The fixed hexadecimal wire length, independent of a mod's tag length.
    /// </summary>
    public const int DigestCharacters = DigestBytes * 2;

    /// <summary>
    /// A computed digest cached by the immutable string instance without retaining tags after their items and snapshots disappear.
    /// </summary>
    sealed record DigestValue(string Value);

    static readonly ConditionalWeakTable<string, DigestValue> Digests = new();

    /// <summary>
    /// Empty for an untagged item; otherwise 32 uppercase hexadecimal characters independent of the mod's tag length.
    /// </summary>
    public static string Digest(string tag) => string.IsNullOrEmpty(tag) ? "" : Digests.GetValue(tag, Compute).Value;

    static DigestValue Compute(string tag)
    {
        var bytes = new byte[checked(tag.Length * 2)];
        for (int i = 0; i < tag.Length; i++)
        {
            bytes[2 * i] = (byte)tag[i];
            bytes[2 * i + 1] = (byte)(tag[i] >> 8);
        }
        return new DigestValue(Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, DigestBytes)));
    }
}
