using System.Text.Json;
using Meitou.Data.Fcs;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Saving;

/// <summary>
/// One serialized NPC faction entry in <see cref="FactionCatalogueState"/>.
/// </summary>
/// <param name="Id">Unique faction identifier.</param>
/// <param name="Name">Display name of the faction.</param>
/// <param name="Template">Static content FACTION record identifier used as the template.</param>
public sealed record SavedFactionDefinition(string Id, string Name, string Template);

/// <summary>
/// Versioned JSON snapshot of the static + runtime NPC faction catalogue stored on the save's CAMERA record.
/// </summary>
/// <param name="Version">Schema version (1).</param>
/// <param name="ContentCount">Number of static content factions before runtime entries.</param>
/// <param name="Factions">Ordered array of all static and runtime NPC faction definitions.</param>
public sealed record FactionCatalogueState(int Version, int ContentCount, SavedFactionDefinition[] Factions);

/// <summary>
/// Stable NPC faction-index catalogue persisted in the save's <c>CAMERA</c> record (<c>meitou faction catalogue</c>) for both single-player and
/// multiplayer saves whenever runtime NPC factions have been registered.
/// </summary>
public static class FactionCatalogueSave
{
    /// <summary>
    /// CAMERA string key storing the serialized <see cref="FactionCatalogueState"/> JSON payload.
    /// </summary>
    public const string CameraKey = "meitou faction catalogue";

    /// <summary>
    /// Writes the catalogue to <paramref name="camera"/> only when runtime NPC factions exist (<c>Factions.Count &gt; ContentCount</c>).
    /// </summary>
    internal static void WriteCamera(World world, PopulationData data, FcsRecord camera)
    {
        _ = world;
        camera.Strings.Remove(CameraKey);
        if (data.Factions.Count > data.Relations.ContentCount)
            camera.Strings[CameraKey] = JsonSerializer.Serialize(Capture(data));
    }

    /// <summary>
    /// Restores any runtime NPC factions recorded in <paramref name="camera"/> onto <paramref name="data"/> before reading world or clan records.
    /// </summary>
    public static void PrepareCamera(PopulationData data, FcsRecord camera)
    {
        if (!camera.Strings.TryGetValue(CameraKey, out var text)) return;
        Restore(data, JsonSerializer.Deserialize<FactionCatalogueState>(text) ?? throw new InvalidDataException("Missing faction catalogue."));
    }

    /// <summary>
    /// Captures the current static and runtime NPC faction catalogue from <paramref name="data"/>.
    /// </summary>
    public static FactionCatalogueState Capture(PopulationData data)
    {
        var state = new FactionCatalogueState(
            1,
            data.Relations.ContentCount,
            data.Factions.Select((f, i) => new SavedFactionDefinition(f.Id, f.Name, data.FactionTemplate(i))).ToArray());
        Validate(data, state, complete: true);
        return state;
    }

    /// <summary>
    /// Appends any missing runtime NPC factions from <paramref name="state"/> onto <paramref name="data"/> after full validation.
    /// </summary>
    public static void Restore(PopulationData data, FactionCatalogueState state)
    {
        Validate(data, state, complete: false);
        for (int i = data.Factions.Count; i < state.Factions.Length; i++)
        {
            var faction = state.Factions[i];
            int index = data.RegisterFaction(faction.Id, faction.Name, data.FactionIndex(faction.Template));
            if (index != i) throw new InvalidOperationException("The faction catalogue changed during restoration.");
        }
    }

    internal static void Validate(PopulationData data, FactionCatalogueState state, bool complete)
    {
        if (state is null || state.Version != 1 || state.Factions is null || state.ContentCount != data.Relations.ContentCount ||
            state.ContentCount < 0 || state.ContentCount > state.Factions.Length || data.Factions.Count > state.Factions.Length ||
            (complete && data.Factions.Count != state.Factions.Length) || data.Factions.Count != data.Relations.Count ||
            data.Factions.Where((f, i) => f.Id != data.Relations.Factions[i].Id).Any())
        {
            throw new InvalidDataException("Faction catalogue does not match the loaded content.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var templates = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < state.Factions.Length; i++)
        {
            var saved = state.Factions[i];
            if (saved is null || string.IsNullOrWhiteSpace(saved.Id) || !ids.Add(saved.Id) || saved.Name is null ||
                (i >= state.ContentCount && string.IsNullOrWhiteSpace(saved.Name)) || string.IsNullOrWhiteSpace(saved.Template))
            {
                throw new InvalidDataException("Invalid or duplicate faction definition.");
            }
            if (i < state.ContentCount)
            {
                if (saved.Template != saved.Id || data.Factions[i].Id != saved.Id || data.FactionTemplate(i) != saved.Template)
                    throw new InvalidDataException("Static faction order or template differs.");
                templates.Add(saved.Id);
            }
            else if (!templates.Contains(saved.Template))
            {
                throw new InvalidDataException("Runtime faction template is not loaded content.");
            }
            if (i < data.Factions.Count && (data.Factions[i].Id != saved.Id || data.FactionTemplate(i) != saved.Template ||
                (i >= state.ContentCount && data.Factions[i].Name != saved.Name)))
            {
                throw new InvalidDataException("Existing runtime faction differs from the saved catalogue.");
            }
        }
    }
}
