using System.Collections.Frozen;
using Meitou.Modding;
using Meitou.Simulation;

namespace Meitou.Runtime;

/// <summary>
/// Built-in DM groups. Only these settings can cross the control stream, under stable config keys rather than translated labels.
/// </summary>
internal static class GameplayMenu
{
    /// <summary>
    /// Independent page revisions keep unrelated edits separate and each page inside the ordinary control message limit.
    /// </summary>
    internal const string Controls = "meitou.server.controls", Advanced = "meitou.server.advanced",
        Gameplay = "meitou.server.gameplay", Fixes = "meitou.server.fixes";

    /// <summary>
    /// One editable server setting, or one known stat within the XP array.
    /// </summary>
    internal sealed record Field(string Group, string Label, string Key, int Skill = -1);

    /// <summary>
    /// Client row ownership, including the two controls sharing the autosave interval.
    /// </summary>
    internal static readonly FrozenDictionary<string, Field> Rows = Fields().ToFrozenDictionary(f => f.Label, StringComparer.Ordinal);

    /// <summary>
    /// Server patch allowlist and snapshot membership by group and key.
    /// </summary>
    internal static readonly FrozenDictionary<string, FrozenDictionary<string, Field>> Groups = Rows.Values
        .GroupBy(f => f.Group).ToFrozenDictionary(g => g.Key, g => g.DistinctBy(f => f.Key).ToFrozenDictionary(f => f.Key, StringComparer.Ordinal));

    /// <summary>
    /// All other rows are local preferences or actions.
    /// </summary>
    static IEnumerable<Field> Fields()
    {
        yield return new(Controls, "Loot into backpack", nameof(GameplayRules.TakeIntoBackpack));
        yield return new(Gameplay, "Squad size multiplier", nameof(GameplayRules.SquadSize));
        yield return new(Gameplay, "Global population multiplier", nameof(GameplayRules.Population));
        yield return new(Gameplay, "Town raid events: size", nameof(GameplayRules.RaidSize));
        yield return new(Gameplay, "Town raid events: frequency", nameof(GameplayRules.RaidFrequency));
        yield return new(Gameplay, "Town attacks frequency", nameof(GameplayRules.TownAttacks));
        yield return new(Gameplay, "Dismemberment", nameof(GameplayRules.Dismemberment));
        yield return new(Gameplay, "Auto save", nameof(GameplayRules.AutoSaveSeconds));
        yield return new(Gameplay, "Auto save time (minutes)", nameof(GameplayRules.AutoSaveSeconds));
        yield return new(Gameplay, "Fast zone hopping", nameof(GameplayRules.FastZoneHopping));

        yield return new(Advanced, "Interior lamps", nameof(GameplayRules.InteriorLampsAllDay));
        yield return new(Advanced, "Attackers per target", nameof(GameplayRules.AttackSlots));
        yield return new(Advanced, "Harpoon limit", nameof(GameplayRules.HarpoonLimit));
        yield return new(Advanced, "Late dodges and blocks", nameof(GameplayRules.LateDefences));
        yield return new(Advanced, "Formation drag", nameof(GameplayRules.FormationDrag));
        yield return new(Advanced, "Advanced squad formations", nameof(GameplayRules.SquadFormations));
        yield return new(Advanced, "Squads keep their people", nameof(GameplayRules.KeepRoamers));
        yield return new(Advanced, "Fights far away", nameof(GameplayRules.OffscreenFights));
        yield return new(Advanced, "Healing far away", nameof(GameplayRules.OffscreenHealing));
        yield return new(Advanced, "Wild squads stay", nameof(GameplayRules.KeepWild));
        yield return new(Advanced, "Knocked out stay", nameof(GameplayRules.KeepDowned));
        yield return new(Advanced, "Towns keep their schedule", nameof(GameplayRules.ResidentSchedule));
        yield return new(Advanced, "Towns change far away", nameof(GameplayRules.OffscreenOverrides));
        yield return new(Advanced, "Production far away", nameof(GameplayRules.UnloadedProduction));
        yield return new(Advanced, "Decapitation", nameof(GameplayRules.Decapitation));
        yield return new(Advanced, "Advanced ragdolls", nameof(GameplayRules.AdvancedRagdolls));
        yield return new(Advanced, "luckyren Mode", nameof(GameplayRules.Luckyren));
        yield return new(Advanced, "Dropped items kept", nameof(GameplayRules.GroundItemLimit));
        yield return new(Advanced, "Talk across shop counters", nameof(GameplayRules.CounterTalk));
        yield return new(Advanced, "Drop from loot", nameof(GameplayRules.DropFromLoot));
        yield return new(Advanced, "Animals eat severed limbs", nameof(GameplayRules.AnimalsEatLimbs));
        yield return new(Advanced, "Animals pick up items", nameof(GameplayRules.AnimalsPickUp));
        yield return new(Advanced, "Haulers carry full loads", nameof(GameplayRules.FullHaulLoads));
        yield return new(Advanced, "Squad XP", nameof(GameplayRules.SquadXp));
        yield return new(Advanced, "Others' XP", nameof(GameplayRules.OthersXp));
        yield return new(Advanced, "Max faction size", nameof(GameplayRules.MaxFactionSize));
        yield return new(Advanced, "Max squad size", nameof(GameplayRules.MaxSquadSize));
        yield return new(Advanced, "Max squads", nameof(GameplayRules.MaxSquads));
        yield return new(Advanced, "Fast speed", nameof(GameplayRules.FastSpeed));
        yield return new(Advanced, "Fastest speed", nameof(GameplayRules.FastestSpeed));
        foreach (var (label, stat, _, _) in XpSkills.Skills)
            yield return new(Advanced, "Squad XP " + label, "xp:" + XpSkills.Key(stat), (int)stat);

        yield return new(Fixes, "Guards spare their own", nameof(GameplayRules.CagesSpareOwn));
        yield return new(Fixes, "Raids as written", nameof(GameplayRules.CampaignAncestorsOnce));
        yield return new(Fixes, "Weak punch reach", nameof(GameplayRules.PunchReachFix));
        yield return new(Fixes, "Kick with an arm out", nameof(GameplayRules.ArmOutKickFix));
        yield return new(Fixes, "Sleepers lie along mod beds", nameof(GameplayRules.BedNodeFix));
        yield return new(Fixes, "Kidnappers are fought", nameof(GameplayRules.KidnapRescueFix));
        yield return new(Fixes, "Followers fight back", nameof(GameplayRules.FollowerDefenceFix));
        yield return new(Fixes, "Animal bodyguards keep following", nameof(GameplayRules.AnimalStayCloseFix));
        yield return new(Fixes, "Animals get out of bed to fight", nameof(GameplayRules.AnimalBedFix));
        yield return new(Fixes, "Squads relax with their leader", nameof(GameplayRules.RelaxWithLeaderFix));
        yield return new(Fixes, "Talk past ambient speech", nameof(GameplayRules.TalkOverStarterFix));
        yield return new(Fixes, "Freed prisoners always thank you", nameof(GameplayRules.FreedThanksFix));
        yield return new(Fixes, "Steady slave hunger", nameof(GameplayRules.HungerFloorFix));
        yield return new(Fixes, "Swamp turtle attacks", nameof(GameplayRules.AnimalMovesFix));
        yield return new(Fixes, "Prisoners hold still", nameof(GameplayRules.PrisonPoseFix));
        yield return new(Fixes, "Caged animals idle", nameof(GameplayRules.CagedAnimalFix));
        yield return new(Fixes, "Raids keep their progress", nameof(GameplayRules.KeepCampaignClocks));
        yield return new(Fixes, "Guards stop passing bodies", nameof(GameplayRules.ArrestLiftFix));
        yield return new(Fixes, "Holes and needles in the ground", nameof(GameplayRules.GroundRepair));
        yield return new(Fixes, "Bench facing", nameof(GameplayRules.BenchFacingFix));
        yield return new(Fixes, "Beds used as seats", nameof(GameplayRules.SeatBedFix));
        yield return new(Fixes, "Pick-up thefts from the owner", nameof(GameplayRules.PickUpTheftFix));
        yield return new(Fixes, "Guards give up lost suspects", nameof(GameplayRules.ArrestLostFix));
        yield return new(Fixes, "Bags in the inventory", nameof(GameplayRules.BagSearchFix));
        yield return new(Fixes, "Shots into buildings", nameof(GameplayRules.IndoorTargetsNeedSight));
        yield return new(Fixes, "Builders name missing materials", nameof(GameplayRules.MissingMaterialsFix));
        yield return new(Fixes, "Builders fetch all they need", nameof(GameplayRules.FetchAllFix));
        yield return new(Fixes, "Freed slaves stay free", nameof(GameplayRules.FreedSlaveFix));
        yield return new(Fixes, "Carried squad mates are put down", nameof(GameplayRules.WokenCarryFix));
        yield return new(Fixes, "Builders keep what they fetch", nameof(GameplayRules.KeepMaterialsFix));
        yield return new(Fixes, "Builders finish free upgrades", nameof(GameplayRules.CoveredUpgradeFix));
        yield return new(Fixes, "Sleepers stay in bed", nameof(GameplayRules.SleepersStayFix));
        yield return new(Fixes, "Reorder research freely", nameof(GameplayRules.ResearchOrderFix));
        yield return new(Fixes, "Turret fire is a crime", nameof(GameplayRules.TurretAssault));
        yield return new(Fixes, "Turret gunners turn", nameof(GameplayRules.GunnerFacesBarrel));
    }
}
