using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meitou.Modding;
using Meitou.Runtime;
using Meitou.Simulation;

namespace Meitou.Server;

/// <summary>
/// Stages only allowlisted gameplay values. The live host sees a new configuration only after the atomic file replacement.
/// </summary>
sealed class ServerGameplay(GameplayRules initial, HeadlessWorld host)
{
    /// <summary>
    /// Published also to the autosave scheduler outside the world loop.
    /// </summary>
    GameplayRules _rules = initial;

    /// <summary>
    /// Latest committed settings, including restart-only terrain changes.
    /// </summary>
    internal GameplayRules Current => Volatile.Read(ref _rules);

    /// <summary>
    /// Discloses effective content defaults without converting null overrides into persisted values.
    /// </summary>
    internal FrozenDictionary<string, string> Values(string group, GameplayRules rules)
    {
        var constants = host.Population.Bodies.Constants;
        var effective = rules with
        {
            AttackSlots = rules.AttackSlots ?? host.World.SystemOf<Simulation.Combat.CombatSystem>()!.AttackSlots,
            MaxFactionSize = rules.MaxFactionSize ?? constants.MaxFactionSize,
            MaxSquadSize = rules.MaxSquadSize ?? constants.MaxSquadSize,
            MaxSquads = rules.MaxSquads ?? constants.MaxSquads,
        };
        var json = JsonSerializer.SerializeToElement(effective);
        return GameplayMenu.Groups[group].Values.ToFrozenDictionary(f => f.Key, Value, StringComparer.Ordinal);

        string Value(GameplayMenu.Field field) => field.Skill < 0 ? json.GetProperty(field.Key).GetRawText()
            : JsonSerializer.Serialize(rules.SquadSkillXp.Length == 0 ? XpSkills.Follows : rules.SquadSkillXp[field.Skill]);
    }

    /// <summary>
    /// Rejects unknown keys, non-scalar input and invalid combinations before touching disk or the running world.
    /// </summary>
    internal GameplayRules? Stage(string group, IReadOnlyDictionary<string, string> patch)
    {
        var fields = GameplayMenu.Groups[group];
        var rules = JsonSerializer.SerializeToNode(Current)!.AsObject();
        try
        {
            foreach (var (key, text) in patch)
            {
                if (!fields.TryGetValue(key, out var field) || JsonNode.Parse(text) is not JsonValue value) return null;
                if (field.Skill < 0) rules[key] = value;
                else SetSkill(rules, field.Skill, value);
            }
            var next = rules.Deserialize<GameplayRules>();
            return ServerConfiguration.ValidGameplay(next) ? next : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// An empty XP array means every skill follows the global rate until the first override.
    /// </summary>
    static void SetSkill(JsonObject rules, int index, JsonValue value)
    {
        const string key = nameof(GameplayRules.SquadSkillXp);
        if (rules[key]!.AsArray().Count == 0)
            rules[key] = JsonSerializer.SerializeToNode(XpSkills.Rates(new Dictionary<string, float>()));
        rules[key]![index] = value;
    }

    /// <summary>
    /// Updates only submitted fields, preserving paths, operator policies and unrelated file edits.
    /// </summary>
    internal static void Write(JsonObject root, string group, IEnumerable<string> keys, GameplayRules next)
    {
        var rules = JsonSerializer.SerializeToNode(next)!;
        var gameplay = (root["Gameplay"] ??= new JsonObject()) as JsonObject ?? throw new InvalidDataException("Invalid Gameplay object.");
        foreach (string key in keys)
        {
            string property = GameplayMenu.Groups[group][key].Skill >= 0 ? nameof(GameplayRules.SquadSkillXp) : key;
            gameplay[property] = rules[property]!.DeepClone();
            if (property == nameof(GameplayRules.AutoSaveSeconds)) root.Remove("SaveIntervalSeconds");
        }
    }

    /// <summary>
    /// Runs on the world owner after a successful commit.
    /// </summary>
    internal void Activate(GameplayRules next)
    {
        host.UpdateGameplay(next);
        Volatile.Write(ref _rules, next);
    }
}
