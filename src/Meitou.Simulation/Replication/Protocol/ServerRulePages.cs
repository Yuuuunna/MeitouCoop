using Meitou.Simulation.Session;

namespace Meitou.Simulation.Replication.Protocol;

/// <summary>
/// The effective values and authoritative revision of one built-in settings page.
/// </summary>
public sealed record ServerRulePageView(long Revision, ServerModSettingGroup Group);

/// <summary>
/// One page's changes against the administrator's observed world and revision.
/// </summary>
public sealed record ServerRulePageEdit(long WorldEpoch, string Page, long Revision, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// The built-in groups and their optional, correlated settings messages, separate from actual code mods.
/// </summary>
internal static class ServerRulePages
{
    /// <summary>
    /// The reserved group of each settings page.
    /// </summary>
    internal const string Controls = "meitou.server.controls", Advanced = "meitou.server.advanced",
        Gameplay = "meitou.server.gameplay", Fixes = "meitou.server.fixes";

    /// <summary>
    /// Whether the identifier belongs to a dedicated server's own gameplay rules.
    /// </summary>
    internal static bool IsBuiltIn(string id) => id.Equals(Controls, StringComparison.OrdinalIgnoreCase)
        || id.Equals(Advanced, StringComparison.OrdinalIgnoreCase) || id.Equals(Gameplay, StringComparison.OrdinalIgnoreCase)
        || id.Equals(Fixes, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes the effective rules and their server world generation.
    /// </summary>
    internal static void WritePages(WireWriter writer, long epoch, IReadOnlyList<ServerRulePageView> pages)
    {
        writer.WriteVarInt(epoch);
        WireCodecs.For<IReadOnlyList<ServerRulePageView>>().Write(writer, pages);
    }

    /// <summary>
    /// Reads one complete server rules view.
    /// </summary>
    internal static (long Epoch, IReadOnlyList<ServerRulePageView> Pages) ReadPages(WireReader reader)
    {
        long epoch = reader.ReadVarInt();
        var pages = WireCodecs.For<IReadOnlyList<ServerRulePageView>>().Read(reader);
        if (epoch <= 0 || pages.Count > 4 || !reader.IsAtEnd) throw new WireException("Invalid server rules view.");

        return (epoch, pages);
    }

    /// <summary>
    /// Writes a page change after the query header.
    /// </summary>
    internal static void WriteEdit(WireWriter writer, ServerRulePageEdit edit)
    {
        writer.WriteVarInt(edit.WorldEpoch);
        writer.WriteString(edit.Page);
        writer.WriteVarInt(edit.Revision);
        writer.WriteVarUInt((ulong)edit.Values.Count);
        foreach (var (key, value) in edit.Values)
        {
            writer.WriteString(key);
            writer.WriteString(value);
        }
    }

    /// <summary>
    /// Rejects overlarge, duplicate or non-page submissions before touching the world.
    /// </summary>
    internal static ServerRulePageEdit? ReadEdit(WireReader reader)
    {
        if (reader.Remaining > 8192) return null;

        long epoch = reader.ReadVarInt();
        string? page = reader.ReadString();
        long revision = reader.ReadVarInt();
        ulong count = reader.ReadVarUInt();
        if (epoch <= 0 || page is null || !IsBuiltIn(page) || revision <= 0 || count is 0 or > 64) return null;

        var values = new Dictionary<string, string>((int)count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < (int)count; i++)
        {
            if (reader.ReadString() is not { Length: > 0 and <= 80 } key || reader.ReadString() is not { Length: <= 96 } value
                || !values.TryAdd(key, value)) return null;
        }

        return reader.IsAtEnd ? new(epoch, page, revision, values) : null;
    }
}
