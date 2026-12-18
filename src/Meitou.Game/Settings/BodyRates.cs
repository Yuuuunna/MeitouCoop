using Meitou.Game.Host;
using Meitou.Simulation.Bodies;

namespace Meitou.Game.Settings;

/// <summary>
/// The Advanced settings that the world's body options carry: the XP rates, the healing rate and the faction and squad limits, with optional
/// per-run server overrides (<c>--squad-xp</c>, <c>--others-xp</c>, <c>--squad-skill-xp</c>).
/// </summary>
static class BodyRates
{
    /// <summary>
    /// Copies <paramref name="config"/>'s XP rates, healing rate and single-player limits into <paramref name="options"/>, overlaid by any explicit
    /// <paramref name="game"/> XP flags without altering <c>meitou.user.json</c>; returns <paramref name="options"/>.
    /// </summary>
    internal static BodyOptions Apply(UserConfig config, BodyOptions options, GameOptions? game = null)
    {
        options.SquadXp = game?.SquadXp ?? config.SquadXp;
        if (game?.SquadSkillXp is { Count: > 0 } overrides)
        {
            var merged = new Dictionary<string, float>(config.SquadSkillXp, StringComparer.Ordinal);
            foreach (var (k, v) in overrides) merged[k] = v;
            options.SquadSkillXp = SkillXp.Rates(merged);
        }
        else
        {
            options.SquadSkillXp = SkillXp.Rates(config.SquadSkillXp);
        }

        options.OthersXp = game?.OthersXp ?? config.OthersXp;
        options.HealingRate = config.HealingRate;

        if (game?.Server != true)
        {
            options.MaxFactionSize = config.MaxFactionSize;
            options.MaxSquadSize = config.MaxSquadSize;
            options.MaxSquads = config.MaxSquads;
        }
        else
        {
            options.MaxFactionSize = options.MaxSquadSize = options.MaxSquads = null;
        }

        return options;
    }
}
