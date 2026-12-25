using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Combat;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Factions;

namespace Meitou.Simulation.Combat;

/// <summary>
/// Authoritative mod control of melee techniques, defence and handheld ranged weapons.
/// </summary>
public sealed partial class CombatSystem
{
    #region Manual combat

    /// <summary>
    /// Defenders in the projected zones of live manual blows, rebuilt before the parallel phases.
    /// </summary>
    readonly Dictionary<int, List<int>> _manualThreats = [];

    /// <summary>
    /// Scratch lists reused by the manual threat index.
    /// </summary>
    readonly Stack<List<int>> _manualThreatLists = new();

    /// <summary>
    /// Starts a melee swing along the actor's facing, with or without a target.
    /// </summary>
    public bool StartManualSwing(World world, CharacterId actor, int techniqueIndex, float speedScale = 1f, int startBlow = 1) =>
        StartManualSwing(world, actor, techniqueIndex, speedScale, startBlow, replaceSwing: false);

    /// <summary>
    /// Starts a swing, optionally replacing an active manual swing after validating the new technique and actor.
    /// </summary>
    public bool StartManualSwing(World world, CharacterId actor, int techniqueIndex, float speedScale, int startBlow, bool replaceSwing) =>
        StartManualSwing(world, actor, techniqueIndex, speedScale, startBlow, replaceSwing, null);

    /// <summary>
    /// Starts a manual swing; an exclusive target bypasses the enemy test for that character alone, not reach or defence.
    /// Damage to that target counts as an unprovoked melee attack without starting an order.
    /// </summary>
    public bool StartManualSwing(World world, CharacterId actor, int techniqueIndex, float speedScale, int startBlow, bool replaceSwing,
        CharacterId? exclusiveTarget) =>
        StartManualSwing(world, actor, techniqueIndex, speedScale, startBlow, replaceSwing, exclusiveTarget, 0);

    /// <summary>
    /// Starts a manual swing with an optional minimum number of active windup ticks before its first executed blow.
    /// It stretches only the windup; any held charge time is separate and later strike intervals are unchanged.
    /// </summary>
    public bool StartManualSwing(World world, CharacterId actor, int techniqueIndex, float speedScale, int startBlow, bool replaceSwing,
        CharacterId? exclusiveTarget, int minimumWindupTicks) =>
        StartManualSwing(world, actor, techniqueIndex, speedScale, startBlow, replaceSwing, exclusiveTarget, minimumWindupTicks, null, 1);

    /// <summary>
    /// Starts a swing with a per-transition clock. The windup factor affects only time to impact, not subsequent blows.
    /// </summary>
    public bool StartManualSwing(World world, CharacterId actor, int techniqueIndex, float speedScale, int startBlow, bool replaceSwing,
        CharacterId? exclusiveTarget, int minimumWindupTicks, MeleeTimeline? timeline, float windupFactor)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumWindupTicks);
        if (!float.IsFinite(windupFactor) || windupFactor <= 0) throw new ArgumentOutOfRangeException(nameof(windupFactor));
        if (!CombatAttackFilters.IsAttack(_techniques, techniqueIndex) || !float.IsFinite(speedScale) || speedScale <= 0) return false;
        if (startBlow < 1 || startBlow > _techniques[techniqueIndex].Blows) return false;

        var cold = ManualActor(world, actor, out var slots);
        if (cold is null || !cold.Fighter!.CanAttack) return false;
        if (exclusiveTarget is { } target
            && (target == actor || !world.Characters.TryResolveNext(target, out int targetSlot)
                || ClanShield.Shields(world, actor.Slot, targetSlot)))
        {
            return false;
        }

        ref var s = ref slots[actor.Slot];
        if (s.ReactTech >= 0 || world.Tick < s.StunUntil) return false;
        if (s.AttackTech >= 0)
        {
            if (!replaceSwing || !s.ManualSwing) return false;
            CancelSwing(ref s, (int)world.Tick);
        }

        DrawManualMelee(ref s, cold);
        s.ManualSwing = true;
        s.ManualWindup = false;
        s.ManualSwingTarget = exclusiveTarget;
        s.SlotFree = true;
        BeginSwing(world, actor.Slot, ref s, cold, techniqueIndex, (int)world.Tick, world.TickSeconds, speedScale, startBlow, minimumWindupTicks, timeline, windupFactor);
        return true;
    }

    /// <summary>
    /// Sets recovery timing for a manually controlled actor, or restores native timing with null. Call in a serial phase.
    /// </summary>
    public void SetManualMeleeRecovery(World world, CharacterId actor, ManualMeleeRecovery? recovery)
    {
        RequireSerial(world);
        if (recovery is { IsValid: false }) throw new ArgumentOutOfRangeException(nameof(recovery));
        var table = world.Characters;
        if (!table.TryResolveNext(actor, out int i)) return;

        if (_read.Length <= i) GrowStateArrays(table.HighWater);
        ref var slot = ref ManualSlots(world)[i];
        if (slot.Generation != actor.Generation) slot = CombatSlot.Fresh(actor.Generation);
        slot.ManualRecovery = recovery;
    }

    /// <summary>
    /// The native chooser's limb factor of a technique for the actor's current body: 1 sound, below 1 with a hurt limb, 0 ruled out.
    /// </summary>
    public float LimbFactor(World world, CharacterId actor, int techniqueIndex)
    {
        var medical = world.Characters.Cold(actor.Slot)!.Medical!;
        return TechniqueChooser.LimbFactor(_techniques[techniqueIndex], new AttackQuery
        {
            Prone = medical.Prone,
            LeftArm = medical.ArmWorks(left: true),
            RightArm = medical.ArmWorks(left: false),
            LegDown = LegDown(medical),
        });
    }

    /// <summary>
    /// Holds an active manual attack before impact, or releases it to continue from the held pose.
    /// </summary>
    public bool SetManualSwingWindup(World world, CharacterId actor, bool hold)
    {
        if (ManualActor(world, actor, out var slots) is null) return false;

        ref var s = ref slots[actor.Slot];
        if (!s.ManualSwing || s.AttackTech < 0) return false;

        s.ManualWindup = hold;
        return true;
    }

    /// <summary>
    /// Limits a held windup to the early part of the clip and never reaches its first blow.
    /// </summary>
    void HoldWindup(ref CombatSlot slot, int now)
    {
        int shift = now - slot.AttackStart - WindupTicks(slot);
        if (shift <= 0) return;

        slot.AttackStart += shift;
        slot.AttackEnd += shift;
    }

    /// <summary>
    /// The elapsed simulation ticks at the held pose, capped strictly before the blow.
    /// </summary>
    internal int WindupTicks(in CombatSlot slot)
    {
        if (slot.AttackWindup.Pivot > 0) return slot.AttackWindup.Offset(slot.AttackWindup.Hold);
        float strike = slot.StrikeAt(_techniques[slot.AttackTech], slot.NextBlow);
        int pose = Math.Clamp((int)MathF.Ceiling(strike * slot.AttackTicks) - 1, 0, (int)(slot.AttackTicks * 0.15f));
        return pose == 0 ? 0 : slot.AttackWindup.Offset(pose);
    }

    /// <summary>
    /// Cancels an unfinished melee swing and permits a new action immediately.
    /// </summary>
    public bool CancelManualSwing(World world, CharacterId actor)
    {
        if (ManualActor(world, actor, out var slots) is null) return false;

        ref var s = ref slots[actor.Slot];
        if (s.AttackTech < 0) return false;

        CancelSwing(ref s, (int)world.Tick);
        return true;
    }

    /// <summary>
    /// Retires the old sequence without suppressing blows from a new swing started on the same tick.
    /// </summary>
    static void CancelSwing(ref CombatSlot s, int tick)
    {
        s.CancelTick = tick;
        s.ManualCancelledSequence = s.AttackSeq;
        s.AttackTech = -1;
        s.NextBlow = 0;
        s.ManualSwing = false;
        s.ManualWindup = false;
        s.ManualSwingTarget = null;
        s.PauseUntil = 0;
        s.ReadyTick = tick;
    }

    /// <summary>
    /// Holds a directional block until cleared or starts a timed dodge.
    /// </summary>
    public bool SetManualReaction(World world, CharacterId actor, int techniqueIndex, float minProgress = 0f, float speedScale = 1f)
    {
        if ((uint)techniqueIndex >= (uint)_techniques.Length || !float.IsFinite(speedScale) || speedScale <= 0) return false;
        if (!float.IsFinite(minProgress)) return false;

        var tech = _techniques[techniqueIndex];
        if (!tech.IsDodge && !tech.IsBlock) return false;

        var cold = ManualActor(world, actor, out var slots);
        if (cold is null) return false;
        if (!tech.IsDodge && !cold.Fighter!.CanBlock) return false;

        ref var s = ref slots[actor.Slot];
        if (s.AttackTech >= 0 || world.Tick < s.StunUntil) return false;
        bool holding = s.ManualReaction && s.ReactTech == techniqueIndex;
        if (!holding) BeginManualReaction(world, actor, techniqueIndex, speedScale, tech, cold, ref s);

        int elapsed = ReactionElapsed(tech, s.ReactTicks, minProgress);
        s.ReactStart = Math.Min(s.ReactStart, (int)world.Tick - elapsed);
        return true;
    }

    /// <summary>
    /// Starts the selected reaction at its native clip rate adjusted by the mod.
    /// </summary>
    void BeginManualReaction(World world, CharacterId actor, int techniqueIndex, float scale, CombatTechnique technique, CharacterCold cold,
        ref CombatSlot slot)
    {
        if (!technique.IsDodge) DrawManualMelee(ref slot, cold);

        slot.ReactTech = techniqueIndex;
        slot.ManualReaction = true;
        slot.ReactedSlot = -1;
        slot.ReactStart = (int)world.Tick;
        slot.ReactTicks = Ticks(technique, PlayRate(world, actor.Slot, cold, technique, attack: false) * scale, world.TickSeconds, cold);
    }

    /// <summary>
    /// Converts the minimum clip progress to ticks, strictly past the block window threshold for a held block.
    /// </summary>
    static int ReactionElapsed(CombatTechnique technique, int ticks, float minimum)
    {
        int elapsed = (int)MathF.Ceiling(Math.Clamp(minimum, 0, 1) * ticks);
        return technique.IsDodge ? elapsed : Math.Max(elapsed, (int)(HitOutcomes.BlockProgress * ticks) + 1);
    }

    /// <summary>
    /// Releases the actor's manual block or dodge.
    /// </summary>
    public void ClearManualReaction(World world, CharacterId actor)
    {
        if (ManualActor(world, actor, out var slots) is null) return;

        ref var s = ref slots[actor.Slot];
        if (!s.ManualReaction) return;

        s.ReactTech = -1;
        s.ManualReaction = false;
    }

    /// <summary>
    /// Runs the regular melee stumble reaction with the instigator's facing relationship.
    /// </summary>
    public bool TriggerStagger(World world, CharacterId target, CharacterId instigator, bool heavy = false)
    {
        RequireSerial(world);
        var cold = ManualActor(world, target, out var slots);
        if (cold is null || !world.Characters.TryResolveNext(instigator, out int source)) return false;

        var table = world.Characters;
        ref var s = ref slots[target.Slot];
        var body = cold.Medical!;
        if (body.Parts.Count == 0 || cold.IsPlayer && world.Players.OfOrFirst(cold).NoStumble) return false;

        s.HitPart = StaggerPart(body);
        s.HitFrom = source;
        s.HitTick = (int)world.Tick;
        var state = table.Previous;
        s.HitBehind = HitOutcomes.Behind(state[source].Position, state[target.Slot].Position, state[target.Slot].Yaw);
        Stagger(world, ref s, target.Slot, cold, heavy, (int)world.Tick, Rng.Key(instigator) ^ (ulong)world.Tick);
        if (s.StunUntil > world.Tick) return true;

        int stun = (int)world.Tick + Math.Max(1, (int)MathF.Ceiling(CombatTuning.InterruptPause / world.TickSeconds));
        s.StunUntil = stun;
        cold.StaggeredUntil = stun;
        return true;
    }

    /// <summary>
    /// Chooses the torso for a stumble without a damage packet.
    /// </summary>
    static int StaggerPart(MedicalState body)
    {
        for (int i = 0; i < body.Parts.Count; i++)
        {
            if (body.Parts[i].Template.Type == BodyPartType.Torso) return i;
        }

        return 0;
    }

    /// <summary>
    /// Resolves a live combat-capable body and the combat buffer owned by the current phase.
    /// </summary>
    CharacterCold? ManualActor(World world, CharacterId actor, out CombatSlot[] slots)
    {
        var table = world.Characters;
        slots = ManualSlots(world);
        if (!table.TryResolveNext(actor, out int i)) return null;
        if (table.Cold(i) is not { Fighter: not null, Stats: not null, Race: not null } cold) return null;
        if (cold.Medical is not { Incapacitated: false }) return null;
        if (!cold.CarriedBy.IsNone || cold.IsImprisoned || CharacterFacts.GettingUp(cold, world.Tick)) return null;

        if (table.Phase != TablePhase.Parallel)
        {
            if (_read.Length <= i) GrowStateArrays(table.HighWater);
            slots = ManualSlots(world);
            if (slots[i].Generation != actor.Generation) slots[i] = CombatSlot.Fresh(actor.Generation);
        }

        return slots[i].Generation == actor.Generation ? cold : null;
    }

    /// <summary>
    /// Reads the actor's current combat state during a serial phase, including changes earlier in the same commit.
    /// </summary>
    public CombatSlot StateOf(World world, CharacterId actor)
    {
        RequireSerial(world);
        var slots = ManualSlots(world);
        return (uint)actor.Slot < (uint)slots.Length && slots[actor.Slot].Generation == actor.Generation
            ? slots[actor.Slot]
            : CombatSlot.Fresh(actor.Generation);
    }

    /// <summary>
    /// Selects the current combat buffer, including calls before combat's schedule hook.
    /// </summary>
    CombatSlot[] ManualSlots(World world) =>
        world.Characters.Phase == TablePhase.Schedule && _scheduledTick != world.Tick ? _read : Live(world);

    /// <summary>
    /// Enforces the phase required for actions with shared world side effects.
    /// </summary>
    static void RequireSerial(World world)
    {
        if (world.Characters.Phase == TablePhase.Parallel)
            throw new InvalidOperationException("This combat action requires a serial world phase.");
    }

    /// <summary>
    /// Draws the melee weapon or fists while preserving the reload and loaded bolts.
    /// </summary>
    static void DrawManualMelee(ref CombatSlot s, CharacterCold cold)
    {
        StopShooting(ref s, cold, cold.Fighter!);
        if (s.ManualWeapon == 2) s.ManualWeapon = 1;
    }

    /// <summary>
    /// Runs only the action already chosen by the mod while it controls this fighter.
    /// </summary>
    bool ActManual(World world, int i, ref CombatSlot s, CharacterCold cold, int now, float dt, EffectBuffer effects)
    {
        if (s.ManualSwing && s.AttackTech >= 0)
        {
            cold.DrawnWeapon = MeleeDrawn(cold.Fighter!);
            if (cold.DirectMotion.Active) cold.FistsDrawn = cold.Fighter!.Unarmed;
            if (s.ManualWindup)
            {
                HoldWindup(ref s, now);
                return true;
            }

            SwingOn(world, i, ref s, cold, now, Incoming(world, i, now, out _), true, effects);
            SwingEnd(ref s, now, dt);
            return true;
        }

        bool reacting = s.ManualReaction && s.ReactTech >= 0;
        if (reacting) EndReaction(world, i, ref s, now, dt);
        else if (s.ManualWeapon == 2 && ManualCrossbow(cold, s, now))
        {
            DrawManualCrossbow(cold);
            return true;
        }

        if (!reacting && s.ManualWeapon == 2) DrawManualMelee(ref s, cold);
        if (s.ManualWeapon != 1 || !cold.DirectMotion.Active) return reacting;

        bool stance = cold.DirectMotion.KeepCombatStance;
        cold.DrawnWeapon = stance ? MeleeDrawn(cold.Fighter!) : WeaponKinds.None;
        cold.FistsDrawn = stance && cold.Fighter!.Unarmed;
        return true;
    }

    /// <summary>
    /// Returns whether the current projected zone of a manual swing includes the given defender.
    /// </summary>
    public bool ManualThreatens(CharacterId attacker, CharacterId defender) =>
        StateOf(attacker).ManualSwing && ManualSwingThreatens(defender.Slot, attacker.Slot);

    /// <summary>
    /// Returns whether the current projected zone of a manual swing includes the given defender.
    /// </summary>
    public bool ManualThreatens(World world, CharacterId attacker, CharacterId defender) =>
        ManualThreatens(attacker, defender);

    /// <summary>
    /// The tick a swing's next blow reaches its strike frame.
    /// </summary>
    static int BlowTick(in CombatSlot slot, CombatTechnique technique) =>
        slot.AttackMarkerTick(slot.StrikeAt(technique, slot.NextBlow));

    /// <summary>
    /// Whether the defender is ready to choose a reaction.
    /// </summary>
    static bool CanReact(in CombatSlot slot, int now, bool paused) => !paused && now >= slot.DefendReadyTick;

    /// <summary>
    /// Checks the fighter's old target before giving it priority in a manual attack zone.
    /// </summary>
    static bool ManualTargetLive(World world, in CombatSlot slot) =>
        world.Characters.TryResolveNext(new CharacterId(slot.TargetSlot, slot.TargetGeneration), out _);

    /// <summary>
    /// Indexes each manual swing by the defenders in its current attack zone.
    /// </summary>
    void IndexManualSwings(World world)
    {
        foreach (var list in _manualThreats.Values)
        {
            list.Clear();
            _manualThreatLists.Push(list);
        }

        _manualThreats.Clear();
        var table = world.Characters;
        foreach (int i in _index.ManualActors)
        {
            ref readonly var s = ref _read[i];
            var zone = Scan(world, i, s, table.Cold(i)!, _techniques[s.AttackTech], s.NextBlow, HeadingOf(table.Previous[i].Yaw));
            for (int n = 0; n < zone.Count; n++) AddManualThreat(zone.Slots[n], i);
        }
    }

    /// <summary>
    /// Adds the actor to one defender's candidate list.
    /// </summary>
    void AddManualThreat(int defender, int actor)
    {
        if (!_manualThreats.TryGetValue(defender, out var list))
        {
            if (!_manualThreatLists.TryPop(out list)) list = [];
            _manualThreats.Add(defender, list);
        }

        list.Add(actor);
    }

    /// <summary>
    /// Whether the attacker's manual swing is projected to hit this defender.
    /// </summary>
    bool ManualSwingThreatens(int defender, int actor) =>
        _manualThreats.TryGetValue(defender, out var actors) && actors.Contains(actor);

    /// <summary>
    /// Finds the most advanced manual blow projected to hit a defender.
    /// </summary>
    IncomingBlow ManualIncoming(int defender, int now, int keep, bool landing)
    {
        var best = new IncomingBlow(-1, 0, 0, 0, 0);
        if (!_manualThreats.TryGetValue(defender, out var actors)) return best;

        foreach (int actor in actors)
        {
            ref readonly var s = ref _read[actor];
            float progress = SwingProgress(s, now);
            if (progress <= 0 || !landing && progress >= 1) continue;
            if (best.Attacker >= 0 && !Ahead(progress, actor, best, keep)) continue;

            best = new IncomingBlow(actor, s.AttackSeq, s.NextBlow, progress, BlowTick(s, _techniques[s.AttackTech]));
        }

        return best;
    }

    #endregion

    #region Initiative

    /// <summary>
    /// Maximum time a fighter can yield initiative while its opponent has a chance to finish a swing.
    /// </summary>
    float? _initiativeWaitCap;

    /// <summary>
    /// Sets the maximum initiative wait in seconds. Null restores normal initiative.
    /// </summary>
    public void SetInitiativeWaitCap(float? maxWaitSeconds)
    {
        if (maxWaitSeconds is { } seconds && (!float.IsFinite(seconds) || seconds < 0))
            throw new ArgumentOutOfRangeException(nameof(maxWaitSeconds));

        if (maxWaitSeconds == _initiativeWaitCap) return;

        _initiativeWaitCap = maxWaitSeconds;
        if (maxWaitSeconds.HasValue) return;

        ClearInitiativeWaits(_read);
        ClearInitiativeWaits(_write);
    }

    /// <summary>
    /// Clears the wait history when the cap is disabled.
    /// </summary>
    static void ClearInitiativeWaits(CombatSlot[] slots)
    {
        foreach (ref var slot in slots.AsSpan()) slot.InitiativeWait = 0;
    }

    /// <summary>
    /// Records the first failed initiative ask against the current target.
    /// </summary>
    void WaitForInitiative(ref CombatSlot s, int target, int generation, int now)
    {
        if (_initiativeWaitCap is null) return;

        var id = new CharacterId(target, generation);
        if (s.InitiativeWait != 0 && s.InitiativeTarget == id) return;

        s.InitiativeWait = now + 1;
        s.InitiativeTarget = id;
    }

    /// <summary>
    /// Allows the overdue fighter through when the target has finished its swing.
    /// </summary>
    bool InitiativeReady(World world, ref CombatSlot s, int target, int generation, in CombatSlot opponent, int now)
    {
        if (_initiativeWaitCap is not { } cap || s.InitiativeWait == 0) return false;
        if (s.InitiativeTarget != new CharacterId(target, generation))
        {
            s.InitiativeWait = 0;
            return false;
        }

        if (opponent.AttackTech >= 0 && now < opponent.AttackEnd) return false;
        if ((now - (s.InitiativeWait - 1)) * world.TickSeconds < cap) return false;

        s.YieldTo = -1;
        s.YieldUntil = now;
        return true;
    }

    #endregion
}
