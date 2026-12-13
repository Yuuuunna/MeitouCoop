using System.Numerics;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation.Aggro;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Meitou.Simulation.Carrying;

/// <summary>
/// The stealth knock-out (<see cref="CharacterTask.StealthKo"/>, the original's <c>Task_StealthKO</c>; docs/game/combat.md "Stealth knock-out"): a
/// sneaking character creeps to a point behind its target, swings the <c>knockout</c> clip at x1.2 and at half of it rolls 0-100 against
/// <see cref="StealthKoChance"/>. A hit knocks the target out for <see cref="MedicalState.PutDownKoSeconds"/> with the attacker's assassination /
/// 100; a miss turns the target on the attacker. Either trains assassination (a miss three times as much). The walk breaks off when the target has
/// seen the attacker (its current sense entry's seen flag). A miss also has the target say event 56, alarm its hearing and go for the
/// attacker.
/// </summary>
public sealed partial class CarrySystem
{
    #region Stealth knock-outs

    /// <summary>
    /// The attacker's clip and the rate it plays at (<c>Task_StealthKO</c>: <c>knockout</c> at 1.2, <b>Verified</b> literals).
    /// </summary>
    public const string KnockoutClip = "knockout";
    /// <summary>
    /// The rate the attacker's <see cref="KnockoutClip"/> plays at.
    /// </summary>
    public const float KnockoutPlaySpeed = 1.2f;

    /// <summary>
    /// The fractions of the clip at which the roll is made and the task ends (0.5 and 0.85, <b>Verified</b> literals).
    /// </summary>
    public const float KnockoutStrikeAt = 0.5f, KnockoutDoneAt = 0.85f;

    /// <summary>
    /// The swing starts within this distance of the point behind the target (14, <b>Verified</b> literal).
    /// </summary>
    public const float KnockoutStartRange = 14;

    /// <summary>
    /// How far behind the target that point is: the original subtracts the target's heading from its position, a unit vector (+0xd0 of its movement
    /// object, written normalised by <c>FUN_140665250</c>, <b>Verified</b>).
    /// </summary>
    public const float KnockoutBehind = 1;

    /// <summary>
    /// The dialogue event the victim of a missed stealth knock-out says at the attacker (EV_ASSASSINATION_FAILED, 56 = the 0x38 <c>FUN_140685660</c>
    /// is called with, <b>Verified</b>).
    /// </summary>
    const int AssassinationFailed = 56;

    /// <summary>
    /// This tick's stealth knock-out attempts (<see cref="Knockouts"/>).
    /// </summary>
    readonly KnockoutLog _knockouts = new();

    /// <summary>
    /// The XP service the knock-outs train with, found on first use.
    /// </summary>
    XpService? _xp;

    /// <summary>
    /// The length of the <c>knockout</c> clip in seconds (1 when the clip lengths are not known); the swing lasts this /
    /// <see cref="KnockoutPlaySpeed"/>.
    /// </summary>
    public float KnockoutSeconds { get; set; } = 1;

    /// <summary>
    /// The senses alarmed when a stealth KO misses; the current sense-entry checks read the world's aggro system directly.
    /// </summary>
    public AggroSystem? Aggro { get; set; }

    /// <summary>
    /// The swings rolled since the last <see cref="TakeKnockouts"/> (the host shows them as "*Thunk*" or "Failed!").
    /// </summary>
    public IReadOnlyList<StealthKoEntry> Knockouts => _knockouts.Entries;

    /// <summary>
    /// The swings rolled since the last take, which empties <see cref="Knockouts"/>.
    /// </summary>
    public StealthKoEntry[] TakeKnockouts() => _knockouts.Take();

    /// <summary>
    /// A character that may be sent on a stealth knock-out: sneaking, awake, not carrying or carried (a fight it is in ends with the order's new
    /// task).
    /// </summary>
    public static bool CanKnockOut(CharacterCold cold) => (cold.Orders & CharacterOrders.Sneak) != 0 && CanRunKnockOut(cold);

    /// <summary>
    /// A character the stealth knock-out order may start on: the sneaking is not asked, the task switches it on when it starts (<c>FUN_140345eb0</c>
    /// calls <c>FUN_1405ca9a0(attacker, 1)</c> unless the attacker is in stealth mode, <b>Verified</b>), so a queued order whose character stopped
    /// sneaking meanwhile still runs.
    /// </summary>
    static bool CanRunKnockOut(CharacterCold cold) =>
        cold is { Medical.Incapacitated: false, Race: not null, Stats: not null } && cold.Carrying.IsNone && cold.CarriedBy.IsNone;

    /// <summary>
    /// A character that may be knocked out from behind: alive (a downed one too, the verb list offers 228 on it), with a body, not carried, not an
    /// animal (the verb list's <c>isAnimal</c> gate, so no cleansers).
    /// </summary>
    public static bool CanBeKnockedOut(CharacterCold cold) =>
        cold is { Medical.Dead: false, Race: not null } && cold.CarriedBy.IsNone && !CharacterFacts.Animal(cold);

    /// <summary>
    /// A target the task goes on against: one that <see cref="CanBeKnockedOut"/> and is not down. The original's update ends the task silently on
    /// every tick its target is down (vfunc 0x30 <c>isDown</c>, checked before the swing state logic, <c>FUN_14034cd80</c>, <b>Verified</b>), so an
    /// unconscious target is offered the verb but never swung at, rolled or trained on.
    /// </summary>
    static bool CanBeSwungAt(CharacterCold cold) => CanBeKnockedOut(cold) && cold.Medical is { Incapacitated: false };

    /// <summary>
    /// The chance in per cent that a stealth knock-out lands (<c>FUN_1408852f0</c>, <b>Verified</b> literals; docs/game/combat.md "Stealth
    /// knock-out"). X = the attacker's assassination minus the target's best of: assassination, half its thievery, half its stealth term x 100, half
    /// its melee defence, its toughness (each skill times its injury multiplier); then 100 x (X + K) / 2K with K = 30 for X >= 0 and 15 below,
    /// unclamped (50 at X = 0, 100 at +30, 0 at -15). 0 when the target sees the attacker (<paramref name="spotted"/>: <see cref="TargetSees"/>),
    /// or is fighting, aware of it and the attacker is not unseen (<paramref name="noticedInFight"/>); halved when it only heard the attacker.
    /// </summary>
    public static float StealthKoChance(CharacterCold attacker, CharacterCold target, bool spotted = false, bool heard = false,
        bool noticedInFight = false)
    {
        if (spotted || noticedInFight || attacker.Stats is not { } a || target.Stats is not { } t) return 0;
        static float Skill(CharacterCold c, CharacterStats s, StatsEnumerated stat) =>
            s[stat] * (c.Medical?.StatMultiplier(stat) ?? 1) * CombatSystem.GearFactor(c, stat);
        float defence = Skill(target, t, StatsEnumerated.Assassination);
        defence = MathF.Max(defence, Skill(target, t, StatsEnumerated.Thieving) * 0.5f);
        defence = MathF.Max(defence, Orders.Stealth(target) * 100 * 0.5f);
        defence = MathF.Max(defence, Skill(target, t, StatsEnumerated.MeleeDefence) * 0.5f);
        defence = MathF.Max(defence, Skill(target, t, StatsEnumerated.Toughness));
        float x = Skill(attacker, a, StatsEnumerated.Assassination) - defence;
        float k = x < 0 ? 15 : 30;
        return (x + k) / (2 * k) * 100 * (heard ? 0.5f : 1);
    }

    /// <summary>
    /// The current KO chance for this pair, including the victim's seen/heard flags, remembered entry and the attacker's combat exposure.
    /// </summary>
    public static float StealthKoChance(World world, int attacker, int target) =>
        StealthKoAwareness.Read(world, attacker, target).Chance(world.Characters.Cold(attacker)!, world.Characters.Cold(target)!);

    /// <summary>
    /// The selection's first eligible sneaker, used by both the preview and order dispatch; -1 when none can be offered the KO.
    /// </summary>
    internal static int KnockOutAttacker(CharacterTable table, IReadOnlyList<CharacterId> selection)
    {
        foreach (var id in selection)
            if (table.TryResolveNext(id, out int slot) && table.Cold(slot) is { } cold && CanKnockOut(cold)) return slot;

        return -1;
    }

    /// <summary>
    /// Gives the stealth knock-out order to the first of the order's attackers (the selection's order) that can run it, so the chance the interface
    /// showed is the one rolled; nothing when the target cannot be knocked out.
    /// </summary>
    void BeginKnockOut(World world, StealthKoOrder order)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(order.Target, out int target) || !CanBeKnockedOut(table.Cold(target)!)) return;

        var attackers = Who(world, order, order.Attackers);
        int offered = KnockOutAttacker(table, attackers);
        var entry = world.BindOrder(order, new OrderEntry(Meitou.Data.Gameplay.Ai.TaskType.StealthKnockout, this) { Target = order.Target });

        if (offered >= 0)
        {
            if (PlayerOrders.CanRun(world, offered, entry).CanRun) PlayerOrders.Give(world, offered, entry, order.Queued);
            return;
        }

        // An order queued after sneaking stopped still starts stealth mode (FUN_140345eb0).
        foreach (var id in attackers)
            if (table.TryResolveNext(id, out int attacker) && PlayerOrders.CanRun(world, attacker, entry).CanRun)
            {
                PlayerOrders.Give(world, attacker, entry, order.Queued);
                return;
            }
    }

    /// <summary>
    /// The point behind the target the attacker creeps to.
    /// </summary>
    static Vector2 Behind(in CharacterHot target) =>
        new(target.Position.X - StrictMathF.Sin(target.Yaw) * KnockoutBehind, target.Position.Z - StrictMathF.Cos(target.Yaw) * KnockoutBehind);

    /// <summary>
    /// Where the attacker walks (<c>Task_StealthKO</c> <c>FUN_14034cd80</c>, <b>Verified</b>): the point behind the target, or, for a target in a bed
    /// or imprisoned, that building's position marker nearest the attacker on its floor (<see cref="Locks.FixtureRegistry.FloorMarker"/>: the
    /// nearest use node with a floor beside it, else its marker); with the height of the floor walked to.
    /// </summary>
    static Vector3 KnockoutGoal(World world, CharacterCold target, in CharacterHot targetHot, in CharacterHot attacker)
    {
        if (target.InSomething != Locks.HeldState.None && target.InWhat is { } id
            && world.Fixtures.FloorMarker(id, attacker.Position, world.Walkability, world.GameHours) is { } marker) return marker;

        var behind = Behind(targetHot);
        return new Vector3(behind.X, targetHot.Position.Y, behind.Y);
    }

    /// <summary>
    /// The walk cannot get to the target: no path, or one that ends farther than <see cref="KnockoutStartRange"/> from the goal or off its floor (the
    /// walkability answers an unreachable goal with the way to the reachable point nearest it). <c>AITaskSytem::update</c> ends a task whose target
    /// the movement cannot reach (<c>FUN_14050d970</c>, <b>Verified</b>, docs/game/combat.md); before, the attacker stood on the task for good (#649).
    /// </summary>
    static bool Unreachable(CharacterCold cold, in CharacterHot n)
    {
        if (cold.PathFailed) return true;
        if ((n.Flags & (ushort)MoveFlags.HasPath) == 0 || cold.Path.Length == 0) return false;

        var end = MovementSystem.PathEnd(cold, n);
        return Vector2.Distance(new Vector2(end.X, end.Z), n.Goal) > KnockoutStartRange
            || !float.IsNaN(cold.GoalHeight) && MathF.Abs(end.Y - cold.GoalHeight) > MovementSystem.FloorSlack;
    }

    /// <summary>
    /// The walk of a stealth knock-out (Schedule, serial): to the goal behind the target, re-aimed as it moves, through the swing too (the goal is
    /// set every update before the state logic, and the knockout clip has no <c>disables movement</c>, so only reaching the point stops the
    /// attacker); within reach the swing starts.
    /// </summary>
    void ScheduleKnockOuts(World world)
    {
        var table = world.Characters;
        for (int i = 0; i < table.HighWater; i++)
        {
            ref readonly var n = ref table.Next[i];
            if (!n.Alive || n.Task != (byte)CharacterTask.StealthKo) continue;

            ScheduleKnockOut(world, table, i);
        }
    }

    /// <summary>
    /// Updates one KO's approach and swing start, cancelling only on the original's seen/down gates or an unreachable approach.
    /// </summary>
    void ScheduleKnockOut(World world, CharacterTable table, int i)
    {
        var cold = table.Cold(i)!;
        ref var n = ref table.Next[i];

        // FUN_14034cd80 has no combat-state gate of either side; the roll's fight zero is in Strike.
        if (cold.Medical is not { Incapacitated: false } || !table.TryResolveNext(cold.CarryTarget, out int t) || table.Cold(t) is not { } target
            || !CanBeSwungAt(target) || world.Parties.AreTeammates(cold, target) || Senses(world, t, i))
        {
            End(world, i);
            return;
        }

        var aim = KnockoutGoal(world, target, table.Next[t], n);
        var goal = new Vector2(aim.X, aim.Z);
        bool sameFloor = MathF.Abs(n.Position.Y - aim.Y) <= MovementSystem.FloorSlack;   // not swung at through a floor (#292)
        if (cold.LiftTime < 0 && sameFloor && Vector2.Distance(new Vector2(n.Position.X, n.Position.Z), goal) < KnockoutStartRange)
        {
            cold.LiftTime = 0;
            Face(ref n, table.Next[t]);
        }

        n.TaskTime -= world.TickSeconds;
        bool asking = (n.Flags & (ushort)(MoveFlags.NeedPath | MoveFlags.Pending)) != 0;
        if (cold.LiftTime < 0 && !asking && Unreachable(cold, n))
        {
            cold.PathFailed = false;
            End(world, i);
            return;
        }

        AimKnockOut(cold, ref n, aim, goal, asking);
    }

    /// <summary>
    /// Reissues the approach on the target's floor while it moves, including through the swing.
    /// </summary>
    static void AimKnockOut(CharacterCold cold, ref CharacterHot n, Vector3 aim, Vector2 goal, bool asking)
    {
        bool stale = (n.Flags & (ushort)MoveFlags.HasPath) == 0
            || Vector2.DistanceSquared(goal, n.Goal) > PursuitSystem.RepathDistance * PursuitSystem.RepathDistance;
        if (asking || !stale || n.TaskTime > 0) return;

        n.Goal = goal;
        (cold.GoalHeight, cold.GoalHeightAt) = (aim.Y, goal);   // the target's floor, not the attacker's (#292)
        n.Mode = cold.RunSpeed;
        n.Flags |= (ushort)MoveFlags.NeedPath;
        n.TaskTime = PursuitSystem.RepathSeconds;
    }

    /// <summary>
    /// <c>FUN_140855830</c>: the target's current sense entry for the attacker has its seen flag. Checked every tick, in every state, by the
    /// original's update; a hit cancels the task silently. A remembered full spot meter or a combat target alone does not satisfy it.
    /// </summary>
    static bool Senses(World world, int target, int attacker) => StealthKoAwareness.Read(world, attacker, target).Seen;

    /// <summary>
    /// Whether <paramref name="target"/> sees <paramref name="attacker"/> as the stealth knock-out asks (<c>FUN_140855830</c>, read by the task and
    /// by the chance <c>FUN_1408852f0</c>): its last look saw it (<see cref="Perception.SenseBlock.Sees"/>); false without senses. A full block
    /// holding no entry of the attacker may have refused it (<see cref="Perception.SenseBlock.Cap"/>), so there its spot meter answers.
    /// </summary>
    public static bool TargetSees(Aggro.AggroSystem? aggro, int target, CharacterId attacker)
    {
        if (aggro?.SensesOf(target) is not { } senses) return false;
        if (senses.Knows(attacker)) return senses.Sees(attacker);

        return senses.Entries.Count >= Perception.SenseBlock.Cap && aggro.Spotted(target, attacker);
    }

    /// <summary>
    /// Turns <paramref name="n"/> to face <paramref name="target"/> (unchanged when they stand on one spot).
    /// </summary>
    static void Face(ref CharacterHot n, in CharacterHot target)
    {
        float dx = target.Position.X - n.Position.X, dz = target.Position.Z - n.Position.Z;
        if (dx * dx + dz * dz > 1e-4f) n.Yaw = StrictMathF.Atan2(dx, dz);
    }

    /// <summary>
    /// The swing (SlowWorld, serial): the roll at <see cref="KnockoutStrikeAt"/> of the clip, the end at <see cref="KnockoutDoneAt"/>.
    /// </summary>
    void Swing(World world, CharacterTable table, int i, float dt)
    {
        var cold = table.Cold(i)!;
        if (cold.LiftTime < 0) return;   // still creeping
        float length = KnockoutSeconds / KnockoutPlaySpeed;
        float before = cold.LiftTime;
        cold.LiftTime += dt;
        if (cold.Medical is not { Incapacitated: false } || !table.TryResolveNext(cold.CarryTarget, out int t) || table.Cold(t) is not { } target)
        {
            End(world, i);
            return;
        }

        // A target that senses the attacker cancels the swing too, every tick before the roll: silently, no "Failed!", event or XP (FUN_14034cd80).
        if (Senses(world, t, i))
        {
            End(world, i);
            return;
        }
        Face(ref table.Next[i], table.Next[t]);
        if (before < KnockoutStrikeAt * length && cold.LiftTime >= KnockoutStrikeAt * length)
        {
            // The swing has no distance end: a target that walked off mid-swing is still rolled (FUN_14034cd80); one that went down is not.
            if (!CanBeSwungAt(target))
            {
                End(world, i);
                return;
            }
            Strike(world, table, i, t);
        }
        if (cold.LiftTime >= KnockoutDoneAt * length) End(world, i);
    }

    /// <summary>
    /// The swing lands: the chance is rolled against the target's awareness, the attacker trains, the target is knocked out or turns on the
    /// attacker, and the assault is booked either way.
    /// </summary>
    void Strike(World world, CharacterTable table, int i, int t)
    {
        var cold = table.Cold(i)!;
        var target = table.Cold(t)!;
        var attackerId = table.IdOf(i);
        var targetId = table.IdOf(t);
        var awareness = StealthKoAwareness.Read(world, i, t);
        float chance = awareness.Chance(cold, target);
        float roll = Rng.Float(Rng.Hash(world.Seed, Rng.Key(attackerId), RngPurpose.StealthKo, (ulong)world.Tick)) * 100;
        bool success = chance > roll;

        bool noXp = !success && target.InCombat && awareness.Known;
        TrainKnockOut(table, cold, target, t, success, noXp);

        // The swing books an Assault on the target's faction at the roll, hit or miss, before its outcome (the pending-crime setter FUN_140852c80
        // with code 5, called unconditionally first, Verified), so a missed target that notices the attacker witnesses it.
        Crimes?.SetPending(world, i, Crime.CrimeCode.Assault, target.Faction, targetId, Crime.CrimeSystem.MinTimer);

        if (success) KnockOutTarget(table, t, cold, target);
        else if (!target.Medical!.Incapacitated) Missed(world, i, t, attackerId, targetId);

        ReportKnockOut(world, table, i, targetId, chance, success, noXp);
    }

    /// <summary>
    /// Trains assassination before applying the hit: 100 on a hit, 300 on a miss, x0.07 in prison, x0.5 asleep; no XP on an aware fighter's miss.
    /// </summary>
    void TrainKnockOut(CharacterTable table, CharacterCold attacker, CharacterCold target, int t, bool success, bool noXp)
    {
        if (noXp || attacker.Stats is not { } stats || attacker.Race is not { } race) return;

        float f = target.IsImprisoned ? 0.07f : Asleep(table, t) ? 0.5f : 1;
        (_xp ??= new XpService(Constants, _bodyOptions)).Continuous(stats, race, StatsEnumerated.Assassination, 1, f * (success ? 100 : 300), ExperienceSource.Assassination);
    }

    /// <summary>
    /// Emits the original's result floater, the player's notice and the pre-XP chance used by the roll.
    /// </summary>
    void ReportKnockOut(World world, CharacterTable table, int i, CharacterId targetId, float chance, bool success, bool noXp)
    {
        var cold = table.Cold(i)!;
        var attackerId = table.IdOf(i);

        // The floater over the attacker, shown to anyone (Verified): "*Thunk*" or "Failed!" + " (No XP)".
        var floaterLoc = success
            ? LocText.Tr("*Thunk*")
            : noXp ? LocText.Raw("{1}{2}", LocText.Tr("Failed!"), LocText.Tr(" (No XP)")) : LocText.Tr("Failed!");
        if (world.HasFloaterSink) world.EmitFloater(Floater.Strike(attackerId, table.Next[i].Position, floaterLoc, success));
        if (world.Players.RequiresExplicitControl && cold.IsPlayer)
        {
            long pct = (long)MathF.Round(Math.Clamp(chance, 0, 100), MidpointRounding.AwayFromZero);
            world.PostCharacter(cold, LocText.Raw("{1}: {2} ({3}%)", world.ShownNameLoc(cold, ShownPlace.Notice), floaterLoc, LocText.Int(pct)));
        }
        _knockouts.Add(new StealthKoEntry(world.Tick, attackerId, targetId, chance, success, noXp), bounded: world.Players.RequiresExplicitControl);
    }

    /// <summary>
    /// A hit: the target is knocked out for the put-down time its toughness and the attacker's assassination give, and stands still; one in a bed lies on in it.
    /// </summary>
    void KnockOutTarget(CharacterTable table, int t, CharacterCold cold, CharacterCold target)
    {
        if (target.Medical is { } medical && target.Race is { } targetRace)
        {
            var ctx = new MedicalContext(Constants, _bodyOptions, targetRace)
            {
                Toughness = target.Stats?.ScaledToughness ?? 0,
                Strength = target.Stats?.Strength ?? 50,
                HasStats = target.Stats is not null,
            };
            float assassination = (cold.Stats?[StatsEnumerated.Assassination] ?? 0)
                * (cold.Medical?.StatMultiplier(StatsEnumerated.Assassination) ?? 1);
            medical.KnockOut(medical.PutDownKoSeconds(ctx, assassination * 0.01f));

            // The hit only sets the KO time (FUN_14034cd80, Verified): a sleeper stays in its bed, as it would not if its Sleep task ended (#994).
            if (target.InSomething == Locks.HeldState.Bed) return;
            TaskStart.Stand(table, t);
            table.Next[t].Velocity = Vector3.Zero;
        }
    }

    /// <summary>
    /// A miss (Task_StealthKO, FUN_14034cd80, <b>Verified</b>), the same for every victim: it says event 56 ASSASSINATION_FAILED at the attacker,
    /// notices it (its hearing of it is alarmed for 5 s), each side's squad tags the other TEMP_ENEMY, the victim is under melee attack from it
    /// (<c>FUN_1405c9290</c> → <c>AI::underMeleeAttack</c> <c>FUN_140999f00</c>: <see cref="RetaliationSystem.UnderMeleeAttack"/>) and has it on its
    /// threats list (<c>FUN_1405cb0a0</c>, <see cref="Threaten"/>). No fight is pushed: the victim's chooser answers by 32 Self preservation.
    /// </summary>
    void Missed(World world, int i, int t, CharacterId attackerId, CharacterId targetId)
    {
        world.Defer(new Dialogue.DialogueEvent(targetId, attackerId, AssassinationFailed) { Tick = world.Tick + 1 });
        Aggro?.Alarm(world, targetId, attackerId);
        if (world.SystemOf<Dialogue.DialogueSystem>() is { } talk)
        {
            talk.TagEnemy(world, t, i);
            talk.TagEnemy(world, i, t);
        }

        world.SystemOf<RetaliationSystem>()?.UnderMeleeAttack(world, i, t);
        Threaten(world, t, i);
    }

    /// <summary>
    /// <c>FUN_1405cb0a0</c> (<b>Verified</b>; a failed stealth knock-out's and a woken kidnap victim's): <paramref name="attacker"/> goes on
    /// <paramref name="victim"/>'s threats list (SensoryData <c>+0x50</c>, <see cref="AggroSystem.Threaten"/>: forced sense, the entry), its squad
    /// tags the attacker TEMP_ENEMY, and the victim's AI is updated at once (the immediate-update queue; Meitou: the think at the next tick, asked by
    /// the replan bits). The push raises the immediate-threat flag at the victim's next think and is in no list its chooser reads, so 32 Self
    /// preservation is no candidate on it alone (not current, its threats list empty: <c>FUN_14050df10</c>); once the attacker fights it, the look
    /// puts it on the list and row 13 (<see cref="CombatSystem.BestAttackerOf"/>) finds it. No faction test. Serial.
    /// </summary>
    void Threaten(World world, int victim, int attacker)
    {
        Aggro?.Threaten(world, victim, attacker);
        world.SystemOf<Dialogue.DialogueSystem>()?.TagEnemy(world, victim, attacker);
        if (world.Characters.Cold(victim) is not { } cold) return;

        DecisionSystem.Request(cold);
        if (cold.Ai is { } mind) mind.Replan = true;
    }

    #endregion
}
