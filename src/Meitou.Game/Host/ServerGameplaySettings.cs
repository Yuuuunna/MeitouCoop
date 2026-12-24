using Meitou.Data.Gameplay;
using Meitou.Game.Settings;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Items;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Production;
using Meitou.Simulation.Replication.Protocol;
using Meitou.Simulation.Session;

namespace Meitou.Game.Host;

/// <summary>
/// Built-in rules safely editable through the existing authenticated server settings channel.
/// These groups contain no connection, credential, storage path or mod loading settings.
/// </summary>
sealed class ServerGameplaySettings(GameHost host)
{
    /// <summary>
    /// Creates the groups and restores live overrides after the first world has been created.
    /// </summary>
    internal IReadOnlyList<ModSettingsGroup> Bind(ServerDmSettings store)
    {
        ModSettingsGroup[] groups =
        [
            new(ServerRulePages.Controls, "Server Controls", ControlFields),
            new(ServerRulePages.Gameplay, "Server Gameplay", GameplayFields),
            new(ServerRulePages.Advanced, "Server Advanced", AdvancedFields),
            new(ServerRulePages.Fixes, "Server Fixes", FixFields),
        ];
        foreach (var group in groups)
        {
            if (store.SavedFor(group.ModId) is not { } saved) continue;
            foreach (var field in group.Settings)
            {
                if (!saved.TryGetValue(field.Key, out string? val)) continue;
                if (field.NormalizeServerValue(val) is { } normalized) field.Load(normalized);
                else Console.Error.WriteLine($"server    ignoring invalid saved {group.ModId}.{field.Key}");
            }
        }
        return groups;
    }

    IEnumerable<ModSetting> ControlFields(ModSettingsGroup g)
    {
        yield return Switch(g, "TakeIntoBackpack", "Loot into backpack", WorldSwitch.TakeIntoBackpack);
    }

    IEnumerable<ModSetting> GameplayFields(ModSettingsGroup g)
    {
        yield return Field(g, "NoOfflineFood", "Offline players do not consume food", () => host.GameOptions.NoOfflineFood, SetOfflineFood,
            hint: "Also disables automatic sitting and resting on logout.");
        yield return Rule(g, "SquadSize", "Squad size multiplier", p => p.SquadSize, (p, v) => p with { SquadSize = v }, GameplaySettings.MinSquadSize, GameplaySettings.MaxSquadSize);
        yield return Rule(g, "Population", "Global population multiplier", p => p.Population, (p, v) => p with { Population = v }, GameplaySettings.MinPopulation, GameplaySettings.MaxPopulation);
        yield return Rule(g, "RaidSize", "Town raid events: size", p => p.RaidSize, (p, v) => p with { RaidSize = v }, GameplaySettings.MinRaidSize, GameplaySettings.MaxRaidSize);
        yield return Rule(g, "RaidFrequency", "Town raid events: frequency", p => p.RaidFrequency, (p, v) => p with { RaidFrequency = v }, GameplaySettings.MinRaidFrequency, GameplaySettings.MaxRaidFrequency);
        yield return Rule(g, "TownAttacks", "Town attacks frequency", p => p.TownAttacks, (p, v) => p with { TownAttacks = v }, 0, 5);
        yield return Rule(g, "Dismemberment", "Dismemberment", p => p.Dismemberment, (p, v) => p with { Dismemberment = v });
        yield return Rule(g, "AutoSave", "Auto save", p => p.AutoSave, (p, v) => p with { AutoSave = v });
        yield return Rule(g, "AutoSaveMinutes", "Auto save time (minutes)", p => p.AutoSaveMinutes, (p, v) => p with { AutoSaveMinutes = v },
            GameplaySettings.MinAutoSaveMinutes, GameplaySettings.MaxAutoSaveMinutes, 1);
        yield return Rule(g, "FastZoneHopping", "Fast zone hopping", p => p.FastZoneHopping, (p, v) => p with { FastZoneHopping = v });
    }

    IEnumerable<ModSetting> AdvancedFields(ModSettingsGroup g)
    {
        yield return Rule(g, "HarpoonLimit", "Harpoon limit", p => p.HarpoonLimit, (p, v) => p with { HarpoonLimit = v },
            RangedTuning.MinStuckLimit, RangedTuning.MaxStuckLimit);
        yield return Field(g, "AttackSlots", "Attackers per target", () => host.Config.AttackSlots, SetAttackSlots, 1, 5);
        yield return Switch(g, "KeepGroupSpeedInCombat", "Keep group speed in combat", WorldSwitch.KeepGroupSpeedInCombat);
        yield return Field(g, "LateDefences", "Late dodges and blocks", () => host.Config.LateDefences, SetLateDefences);
        yield return PopulationField(g, "KeepRoamers", "Squads keep their people", () => host.Config.KeepRoamers,
            v => host.Config.KeepRoamers = v, (s, v) => s.KeepRoamers = v);
        yield return PopulationField(g, "OffscreenFights", "Fights far away", () => host.Config.OffscreenFights,
            v => host.Config.OffscreenFights = v, (s, v) => s.OffscreenFights = v);
        yield return PopulationField(g, "OffscreenHealing", "Healing far away", () => host.Config.OffscreenHealing,
            v => host.Config.OffscreenHealing = v, (s, v) => s.OffscreenHealing = v);
        yield return PopulationField(g, "KeepWild", "Wild squads stay", () => host.Config.KeepWild,
            v => host.Config.KeepWild = v, (s, v) => s.KeepWild = v);
        yield return PopulationField(g, "KeepDowned", "Knocked out stay", () => host.Config.KeepDowned,
            v => host.Config.KeepDowned = v, (s, v) => s.KeepDowned = v);
        yield return PopulationField(g, "ResidentSchedule", "Towns keep their schedule", () => host.Config.ResidentSchedule,
            v => host.Config.ResidentSchedule = v, (s, v) => s.ResidentSchedule = v);
        yield return PopulationField(g, "OffscreenOverrides", "Towns change far away", () => host.Config.OffscreenOverrides,
            v => host.Config.OffscreenOverrides = v, (s, v) => s.OffscreenOverrides = v);
        yield return Field(g, "UnloadedProduction", "Production far away", () => host.Config.UnloadedProduction, SetUnloadedProduction);
        yield return Field(g, "Decapitation", "Decapitation", () => host.Config.Decapitation, v => EditBody(() => host.Config.Decapitation = v));
        yield return Field(g, "AdvancedRagdolls", "Advanced ragdolls", () => host.Config.AdvancedRagdolls, v => EditBody(() => host.Config.AdvancedRagdolls = v));
        yield return Switch(g, "CounterTalk", "Talk across shop counters", WorldSwitch.CounterTalk);
        yield return Switch(g, "DropFromLoot", "Drop from loot", WorldSwitch.DropFromLoot);
        yield return Switch(g, "RotateItems", "Item rotation", WorldSwitch.RotateItems);
        yield return Field(g, "DyeAllGear", "Dye all colourable player gear", () => host.GameOptions.DyeAllGear, SetGearDyeMode);
        yield return Field(g, "NoAnimalPickUp", "Animals pick up items", () => !host.Config.AnimalsPickUp, v => SetAnimalsPickUp(!v));
        yield return Switch(g, "AnimalsEatLimbs", "Animals eat severed limbs", WorldSwitch.AnimalsEatLimbs);
        yield return Switch(g, "FullHaulLoads", "Haulers carry full loads", WorldSwitch.FullHaulLoads);
        yield return Switch(g, "CarryUnstoredOutput", "Workers carry what no storage takes", WorldSwitch.CarryUnstoredOutput);
        yield return Switch(g, "CopperDrills", "Copper drills", WorldSwitch.CopperDrills);
        yield return Switch(g, "StockBuildings", "Research town buildings", WorldSwitch.StockBuildings);
        yield return Field(g, "SquadXp", "Squad XP", () => host.GameOptions.SquadXp ?? host.Config.SquadXp,
            v => SetXp(v, squad: true), UserConfig.MinXpRate, UserConfig.MaxXpRate, 0.25);
        yield return Field(g, "OthersXp", "Others' XP", () => host.GameOptions.OthersXp ?? host.Config.OthersXp,
            v => SetXp(v, squad: false), UserConfig.MinXpRate, UserConfig.MaxXpRate, 0.25);
        yield return Field(g, "HealingRate", "Healing rate", () => host.Config.HealingRate, v => EditBody(() => host.Config.HealingRate = v),
            UserConfig.MinHealingRate, UserConfig.MaxHealingRate, 0.25);
        yield return Field(g, "GroundItemLimit", "Dropped items kept", () => host.Config.GroundItemLimit, SetGroundItemLimit, 1, GroundItems.MaxLimit, 1);
        yield return Field(g, "FastSpeed", "Fast speed", () => host.Config.FastSpeed,
            v => SetSpeed(v, fastest: false), SimulationClock.MinFastSpeed, SimulationClock.MaxFastSpeed, 0.25);
        yield return Field(g, "FastestSpeed", "Fastest speed", () => host.Config.FastestSpeed,
            v => SetSpeed(v, fastest: true), SimulationClock.MinFastestSpeed, SimulationClock.MaxFastestSpeed, 0.25);
    }

    IEnumerable<ModSetting> FixFields(ModSettingsGroup g)
    {
        yield return Switch(g, "BenchFacingFix", "Bench facing", WorldSwitch.BenchFacing);
        yield return Switch(g, "SeatBedFix", "Beds used as seats", WorldSwitch.SeatBeds);
        yield return Switch(g, "BedNodeFix", "Sleepers lie along mod beds", WorldSwitch.BedNodes);
        yield return Switch(g, "WokenCarryFix", "Carried squad mates are put down", WorldSwitch.WokenCarry);
        yield return Switch(g, "KidnapRescueFix", "Kidnappers are fought", WorldSwitch.KidnapRescue);
        yield return Switch(g, "FollowerDefenceFix", "Followers fight back", WorldSwitch.FollowerDefence);
        yield return Switch(g, "PrisonPoseFix", "Prisoners hold still", WorldSwitch.PrisonPose);
        yield return Switch(g, "CagedAnimalFix", "Caged animals idle", WorldSwitch.CagedAnimals);
        yield return Switch(g, "BagSearchFix", "Bags in the inventory", WorldSwitch.BagSearch);
        yield return Switch(g, "PickUpTheftFix", "Pick-up thefts from the owner", WorldSwitch.PickUpTheft);
        yield return Switch(g, "MissingMaterialsFix", "Builders name missing materials", WorldSwitch.MissingMaterials);
        yield return Switch(g, "FetchAllFix", "Builders fetch all they need", WorldSwitch.FetchAll);
        yield return Switch(g, "KeepMaterialsFix", "Builders keep what they fetch", WorldSwitch.KeepMaterials);
        yield return Switch(g, "CoveredUpgradeFix", "Builders finish free upgrades", WorldSwitch.CoveredUpgrade);
        yield return Switch(g, "FreedSlaveFix", "Freed slaves stay free", WorldSwitch.FreedSlaves);
        yield return Switch(g, "SleepersStayFix", "Sleepers stay in bed", WorldSwitch.SleepersStay);
        yield return Switch(g, "ResearchOrderFix", "Reorder research freely", WorldSwitch.ResearchOrder);
        yield return Switch(g, "AnimalStayCloseFix", "Animal bodyguards keep following", WorldSwitch.AnimalStayClose);
        yield return Switch(g, "AnimalBedFix", "Animals get out of bed to fight", WorldSwitch.AnimalBed);
        yield return Switch(g, "RelaxWithLeaderFix", "Squads relax with their leader", WorldSwitch.RelaxWithLeader);
        yield return Switch(g, "TalkOverStarterFix", "Talk past ambient speech", WorldSwitch.TalkOverStarter);
        yield return Switch(g, "FreedThanksFix", "Freed prisoners always thank you", WorldSwitch.FreedThanks);
        yield return Switch(g, "HungerFloorFix", "Steady slave hunger", WorldSwitch.HungerFloor);
    }

    ModSetting Rule<T>(ModSettingsGroup group, string key, string label, Func<GameplaySettings, T> read, Func<GameplaySettings, T, GameplaySettings> write,
        double min = double.NaN, double max = double.NaN, double step = 0.05) where T : struct =>
        Field(group, key, label, () => read(host.Saves.Gameplay), v => EditBody(() => host.Config.Gameplay = write(host.Saves.Gameplay, v)),
            min, max, typeof(T) == typeof(int) ? 1 : step);

    ModSetting Switch(ModSettingsGroup group, string key, string label, WorldSwitch field) =>
        Field(group, key, label, () => field.Setting(host.Config), v =>
        {
            field.Store(host.Config, v);
            if (host.LocalWorld is { } world) field.Set(world, v);
        });

    ModSetting PopulationField(ModSettingsGroup group, string key, string label, Func<bool> read, Action<bool> store,
        Action<PopulationSystem, bool> update) =>
        Field(group, key, label, read, v =>
        {
            store(v);
            if (host.LocalWorld?.SystemOf<PopulationSystem>() is { } p) update(p, v);
        });

    static ModSetting Field<T>(ModSettingsGroup group, string key, string label, Func<T> read, Action<T> write,
        double min = double.NaN, double max = double.NaN, double step = 0, string hint = "") where T : struct =>
        new(group, key, typeof(T), () => read(), v => write((T)v!), new SettingAttribute(label) { Min = min, Max = max, Step = step, Hint = hint });

    void EditBody(Action store)
    {
        store();
        host.Saves.ApplyGameplayRules();
    }

    void SetGearDyeMode(GearDyeMode mode)
    {
        host.GameOptions.DyeAllGear = mode;
        host.LocalSession.World.ServerDyeAllGear = mode;
    }

    void SetOfflineFood(bool value)
    {
        host.GameOptions.NoOfflineFood = value;
        if (host.LocalWorld is { } world) world.NoOfflineFood = value;
    }

    void SetAttackSlots(int value)
    {
        host.Config.AttackSlots = value;
        host.LocalWorld?.SystemOf<CombatSystem>()?.UseAttackSlots(host.Config.AttackSlotsOption);
    }

    /// <summary>
    /// Sets the late defence rule on the running combat system and for future worlds.
    /// </summary>
    void SetLateDefences(bool value)
    {
        host.Config.LateDefences = value;
        if (host.LocalWorld?.SystemOf<CombatSystem>() is { } combat) combat.LateDefences = value;
    }

    /// <summary>
    /// Sets whether players can order their animals to pick up loose items.
    /// </summary>
    void SetAnimalsPickUp(bool value)
    {
        host.Config.AnimalsPickUp = value;
        if (host.LocalWorld?.SystemOf<PlayerSystem>() is { } players) players.AnimalsPickUp = value;
    }

    /// <summary>
    /// Sets the retention limit the world applies at the next drop.
    /// </summary>
    void SetGroundItemLimit(int value)
    {
        host.Config.GroundItemLimit = value;
        host.Session.GroundItemLimit = value;
    }

    void SetXp(float value, bool squad)
    {
        if (squad) host.GameOptions.SquadXp = value;
        else host.GameOptions.OthersXp = value;
        host.Saves.ApplyGameplayRules();
        if (host.LocalWorld is not { } world) return;

        world.ServerSquadXpMultiplier = host.GameOptions.SquadXp;
        world.ServerOthersXpMultiplier = host.GameOptions.OthersXp;
    }

    void SetSpeed(double value, bool fastest)
    {
        if (fastest) host.Config.FastestSpeed = value;
        else host.Config.FastSpeed = value;
        host.Session.Simulation.SetFastSpeeds(host.Config.FastSpeed, host.Config.FastestSpeed);
    }

    void SetUnloadedProduction(bool value)
    {
        host.Config.UnloadedProduction = value;
        if (host.LocalWorld?.SystemOf<ProductionSystem>() is { } system) system.UnloadedProduction = value;
    }
}
