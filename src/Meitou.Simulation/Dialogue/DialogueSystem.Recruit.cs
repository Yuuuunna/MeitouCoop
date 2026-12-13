using System.Numerics;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Dialogue;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace Meitou.Simulation.Dialogue;

/// <summary>
/// The dialogue system's recruiting: joining the player's squad, leaving one, and slaves given.
/// </summary>
public sealed partial class DialogueSystem
{
    /// <summary>
    /// DA_JOIN_SQUAD_WITH_EDIT (3) / DA_JOIN_SQUAD_FAST (18) with the player character as the target (docs/game/dialogue.md "Recruiting"): the
    /// speaker leaves its squad and joins the player's active squad (<see cref="ActiveSquad"/>) as a player character; when that squad already holds
    /// CONSTANTS <c>max squad size</c> members, a new squad of the "blank squad" template takes it. At the faction's head cap (<c>max faction
    /// size</c>) the conversation ends with "It looks like your squad is a little full." and the line's remaining effects are skipped (false). DA 3
    /// then opens the character editor on the recruit (engine: the conversation ends for it).
    /// </summary>
    bool Recruit(World world, Conversation c, CharacterId me, bool withEditor)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(me, out int slot) || table.Cold(slot) is not { IsPlayer: false }
            || Cold(world, c.Player) is not { IsPlayer: true } tc)
        {
            return true;
        }
        if (SquadManagement.CappedHeads(world, c.Faction) >= _data.Bodies.MaxFactionSize)
        {
            Post(world, c, "It looks like your squad is a little full.");
            c.Ended = true;
            return false;
        }
        if (!JoinPlayer(world, c, slot, tc)) return true;
        if (withEditor)
        {
            c.Ended = true;
            var session = Editing.CharacterEditing.OpenSession(world, c.Actor, me, me, Editing.EditKind.Recruit);
            if (session != Guid.Empty) InteractionOf(c).Request = new DialogueRequest(++_requestId, DialogueRequestKind.RecruitEditor, me, me)
            { EditSession = session, Editor = EditorViewOf(world, me) };
        }
        return true;
    }

    /// <summary>
    /// Captures the controls of the current body for the dialogue's editor request.
    /// </summary>
    Meitou.Data.Characters.CreationEditorView? EditorViewOf(World world, CharacterId id)
    {
        var look = Cold(world, id)?.Appearance;
        var record = look?.Loadout?.Appearance.Record ?? look?.Body?.Record;
        return record is null ? null : _data.Appearances?.CreationEditor(record);
    }

    /// <summary>
    /// The faction's living, capped members, including saved roles awaiting restoration.
    /// </summary>
    internal static int PlayerHeads(World world, int faction) => SquadManagement.CappedHeads(world, faction);

    /// <summary>
    /// The player's active squad (<c>FUN_1407f5520</c>): the cached one (<see cref="PlayerState.Squad"/>), else the squad of the first selected
    /// character, else the first squad of the player's faction (the squad of the dead is skipped: the original takes the second squad when the first
    /// is it, <c>FUN_1407f4960</c>); null with none. The talker's squad is never a fallback.
    /// </summary>
    internal static Squad? ActiveSquad(World world)
    {
        if (world.Players.RequiresExplicitControl) return null;
        if (world.Squads.Find(world.Player.Squad) is { } cached) return cached;
        if (world.Player.Selection.Select(id => Cold(world, id)).FirstOrDefault(s => s is { IsPlayer: true }) is { } selected
            && world.Squads.Find(selected.SquadId) is { } selectedSquad)
        {
            return selectedSquad;
        }
        return SquadManagement.LedSquads(world).FirstOrDefault();
    }

    /// <summary>
    /// <c>FUN_1407ff8b0</c>: with the faction under its head cap, a recruit that overfills the active squad and the squad count at its cap make one
    /// extra, empty squad of the active squad's template at its position before the recruit is added (the recruit does not join it, so it stays
    /// empty, docs/game/dialogue.md "Recruiting").
    /// </summary>
    static void ExtraSquadAtTheCap(World world, PopulationData data, Squad active)
    {
        var limits = data.Bodies;
        if (SquadManagement.CappedHeads(world, active.Faction) >= limits.MaxFactionSize || active.Members.Count + 1 <= limits.MaxSquadSize
            || SquadManagement.LedSquads(world, active.Faction).Count < limits.MaxSquads)
        {
            return;
        }
        SquadManagement.NewSquad(world, data.Db, active.Position,
            data.Factions[active.Faction].Name is { Length: > 0 } f ? f : "Nameless", active.Faction, active.TemplateId);
    }

    /// <summary>
    /// Why the debug menu's Recruit row cannot recruit the character (null when it can): it is already a player character, has no dialogue line
    /// that makes it join (DA 3 / 18), or the active squad is full.
    /// </summary>
    public static string? RecruitRefusal(World world, PopulationData data, CharacterId id)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { } cold) return "that character cannot be recruited";
        if (cold.IsPlayer) return $"{cold.Name} is already in your squad";
        if (!table.IsAlive(id)) return $"{cold.Name} is dead";
        if (!Recruitable(world, data, slot)) return $"{cold.Name} has no dialogue that makes them join";
        if (ActiveSquad(world) is not { } squad) return "you have no squad";
        if (squad.Members.Count >= data.Bodies.MaxSquadSize) return "your squad is full";
        return null;
    }

    /// <summary>
    /// Whether the character's dialogue set (its own dialogue, its packages, and the leader dialogue of the squad it leads) has a line that makes it
    /// join the player's squad (DA 3 / 18).
    /// </summary>
    static bool Recruitable(World world, PopulationData data, int slot)
    {
        var table = world.Characters;
        if (table.Cold(slot) is not { } cold) return false;
        var squad = cold.SquadId >= 0 ? world.Squads.Find(cold.SquadId) : null;
        bool leader = squad is not null && squad.Leader == table.IdOf(slot);
        var set = data.Dialogue.SetFor(cold.RecordId, squad?.TemplateId, leader, player: false, animal: SquadRegistry.IsAnimal(cold));
        return set.HasEffect(DialogueActions.JoinSquadWithEdit) || set.HasEffect(DialogueActions.JoinSquadFast);
    }

    /// <summary>
    /// Recruits for the payer's own squad after checking the same session grants as a paid dialogue. The fee is charged only after joining.
    /// </summary>
    internal bool RecruitForPayment(World world, CharacterId recruit, CharacterId payer, int fee, bool contextualRecruit)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(recruit, out int slot) || table.Cold(slot) is not { IsPlayer: false } npc
            || !table.TryResolveNext(payer, out int actor) || table.Cold(actor) is not { IsPlayer: true } talker
            || !Awake(table, actor) || !Talkable(table, slot) || !InTalkRange(world, slot, actor)) return false;
        if (!contextualRecruit && (_data.Relations.IsHostile(npc.Faction, talker.Faction)
            || UniqueCharacters.IsUnique(_data.Db.Find(npc.RecordId)) || !Recruitable(world, _data, slot))) return false;

        var context = Context(world, new Conversation { Player = payer, Npc = recruit, Event = 0 });
        if (world.Players.RequiresExplicitControl && (context.Actor is not { } owner || !world.Players.CanControl(owner, payer))) return false;
        if (!CanManage(world, context) || !CanSpend(world, context) || Funds(world, context) is not { } funds || funds.Money < fee) return false;
        if (!JoinPlayer(world, context, slot, talker)) return false;
        funds.Money -= fee;
        return true;
    }

    /// <summary>
    /// Checks a consensual recruitment into the specified squad without creating a replacement squad or changing the roster.
    /// </summary>
    internal Action? PrepareNegotiatedRecruit(World world, PlayerId issuer, CharacterId recruit, CharacterId payer, int squadId)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(recruit, out int slot) || table.Cold(slot) is not { IsPlayer: false, IsImprisoned: false, SlaveState: not 1 } npc ||
            !table.TryResolveNext(payer, out int actor) || table.Cold(actor) is not { IsPlayer: true } talker ||
            !Awake(table, actor) || !Talkable(table, slot) || !InTalkRange(world, slot, actor)) return null;

        bool coop = world.Players.RequiresExplicitControl;
        if (coop && (!world.Players.CanControl(issuer, payer) || world.Players.KnownControl(npc.Entity) is not null ||
            world.Players.Find(issuer)?.HasPermission(talker.Faction, FactionPermission.ManageFaction) != true)) return null;
        if (world.Squads.Find(squadId) is not { Dead: false } squad || squad.Faction != talker.Faction || coop && !squad.PlayerManaged ||
            squad.Members.Count >= _data.Bodies.MaxSquadSize || PlayerHeads(world, talker.Faction) >= _data.Bodies.MaxFactionSize) return null;

        return () => Join(world, _data, slot, squad, coop ? issuer : null);
    }

    /// <summary>
    /// The character at <paramref name="slot"/> leaves its squad and joins the player's active squad (or a new blank squad when it is full) as a
    /// player character.
    /// </summary>
    internal static bool JoinPlayer(World world, PopulationData data, int slot)
    {
        if (world.Players.RequiresExplicitControl || ActiveSquad(world) is not { } squad) return false;
        if (world.SystemOf<DialogueSystem>() is { } dialogue)
        {
            var player = squad.Members.FirstOrDefault(id => world.Characters.TryResolveNext(id, out _), CharacterId.None);
            if (player.IsNone || world.Characters.Cold(player.Slot) is not { } talker) return false;
            var context = dialogue.Context(world, new Conversation { Npc = world.Characters.IdOf(slot), Player = player, Event = 0 });
            return dialogue.JoinPlayer(world, context, slot, talker);
        }

        var limits = data.Bodies;
        if (PlayerHeads(world, squad.Faction) >= limits.MaxFactionSize) return false;
        ExtraSquadAtTheCap(world, data, squad);
        if (squad.Members.Count >= limits.MaxSquadSize)
        {
            squad = SquadManagement.NewSquad(world, data.Db, world.Characters.Next[slot].Position,
                data.Factions[squad.Faction].Name is { Length: > 0 } f ? f : "Nameless", squad.Faction);
        }

        Join(world, data, slot, squad);
        return true;
    }

    /// <summary>
    /// Joins through the caller's authorized conversation and player session.
    /// </summary>
    internal bool JoinPlayer(World world, Conversation context, int slot, CharacterCold talker)
    {
        var table = world.Characters;
        var me = table.IdOf(slot);
        var mc = table.Cold(slot)!;
        if (context.Actor is not null && world.Players.KnownControl(mc.Entity) is not null) return false;
        var limits = _data.Bodies;
        if (!CanJoin(world, context, talker)) return false;
        var owner = Player(world, context);
        if (JoiningSquad(world, context, talker) is not { } squad) return false;

        if (!world.Players.RequiresExplicitControl) ExtraSquadAtTheCap(world, _data, squad);
        if (squad.Members.Count >= limits.MaxSquadSize)
        {
            squad = SquadManagement.NewSquad(world, _data.Db, table.Next[slot].Position, _data.Factions[context.Faction].Name is { Length: > 0 } f ? f : "Nameless", context.Faction);
            if (owner is not null) owner.Squad = squad.Id;
        }

        Join(world, _data, slot, squad, context.Actor);
        return true;
    }

    /// <summary>
    /// The character at <paramref name="slot"/> leaves its squad and joins the player's squad <paramref name="squad"/> as a player character, as a
    /// recruit does: the player's faction, orders and class, no AI, jobs or uniform marks, written as a new member at the next save; it leads the
    /// squad when the squad has no leader. The caller has checked the squad and the caps.
    /// </summary>
    internal static void Join(World world, PopulationData data, int slot, Squad squad, PlayerId? controller = null)
    {
        var table = world.Characters;
        var me = table.IdOf(slot);
        var mc = table.Cold(slot)!;
        world.Events.Line(world, "recruit", $"{EventLog.Who(world, slot)} joins the player's squad");

        // The faction change empties its own goal lists (Character slot 20 FUN_1405cbac0 -> FUN_14050a9d0), so the engine duties those goals stand
        // for let it go; its order queue stays (nothing there empties it), the front planned again from its start.
        world.ReleaseDuties(slot);
        Meitou.Simulation.Player.PlayerOrders.Interrupt(mc);
        Leave(world, me, mc);
        mc.Faction = squad.Faction;
        mc.RoadPreference = data.RoadPreferenceOf(mc.Faction);
        mc.SquadId = squad.Id;
        mc.Role = (int)SquadRole.Squad1;
        mc.IsPlayer = true;
        mc.NpcClass = FundamentalType.Adventurer;   // every player-faction character's class
        mc.Orders = Orders.PlayerDefaults;
        mc.Ai = null;
        mc.Fleeing = false;
        Crime.CrimeSystem.DropPending(world, slot, mc);
        mc.Jobs.Clear();   // an NPC's list, if any, does not carry over
        // a recruit's clothes are no longer a faction's uniform (dialogue.md "Recruiting")
        if (mc.Inventory is { } kit)
        {
            foreach (var piece in kit.All()) piece.Uniform = "";
        }
        mc.Save = null;   // written as a new member of the player's platoon; the save's old slot of it is removed
        mc.RunSpeed = SpeedMode.Free;   // the recruitment writes the mover's mode 2 (FUN_1407ff8b0, Verified)
        table.Next[slot].Mode = SpeedMode.Free;
        TaskStart.Stand(table, slot);
        squad.Members.Add(me);
        if (squad.Leader.IsNone) squad.Leader = me;
        // A temporary operator must not become the permanent owner of the outpost faction's recruits.
        if (controller is not { } actor) return;
        var member = world.Players.Find(actor)!;
        if (!member.IsMember(mc.Faction)) actor = member.OpenFactions[mc.Faction].Manager;
        world.Players.AssignInitial(actor, me);
    }

    /// <summary>
    /// Takes <paramref name="me"/> out of its squad, passing the lead to a successor when it led it, and out of the save's platoon it was made from.
    /// </summary>
    internal static void Leave(World world, CharacterId me, CharacterCold mc)
    {
        world.Saved?.Leave(mc);
        if (world.Squads.Find(mc.SquadId) is not { } old) return;
        old.Members.Remove(me);
        if (old.Backup == me) old.Backup = CharacterId.None;
        if (old.Leader != me) return;
        old.Leader = SquadRegistry.Successor(old.Members, world.Characters);
        if (Cold(world, old.Leader) is { } successor) successor.Role = (int)SquadRole.Leader;
    }

    /// <summary>
    /// <c>DA_GIVE_TARGET_MY_SLAVES</c> (24): the speaker squad's slaves get the target as their owner (<see cref="Kidnap.CaptiveSystem.GiveSlaves"/>).
    /// </summary>
    static void GiveSlaves(World world, CharacterCold speaker, CharacterCold target)
    {
        if (world.Squads.Find(speaker.SquadId) is { } squad) Kidnap.CaptiveSystem.GiveSlaves(world, squad, target);
    }

    bool CanJoin(World world, Conversation context, CharacterCold talker)
            => RecruitSpace(world, context, talker) > 0;

    Squad? JoiningSquad(World world, Conversation context, CharacterCold talker)
    {
        var player = Player(world, context);
        var selected = player?.Selection.Select(id => Cold(world, id)).FirstOrDefault(s => s is { IsPlayer: true } && s.Faction == context.Faction);
        Squad? Own(int id) => world.Squads.Find(id) is { } found && found.Faction == context.Faction && !found.Dead &&
            (!world.Players.RequiresExplicitControl || found.PlayerManaged) ? found : null;
        return Own(player?.Squad ?? -1) ?? Own(selected?.SquadId ?? -1) ?? Own(talker.SquadId);
    }

    internal int RecruitSpace(World world, Conversation context, CharacterCold talker)
    {
        if (context.Faction < 0 || !CanManage(world, context) || JoiningSquad(world, context, talker) is not { } chosen) return 0;
        var squads = SquadManagement.PlayerSquads(world, context.Faction);
        var limits = _data.Bodies.Constants;
        if (!world.Players.RequiresExplicitControl) return Math.Max(0, limits.MaxFactionSize - PlayerHeads(world, context.Faction));
        long capacity = Math.Max(0, limits.MaxSquadSize - chosen.Members.Count) + (long)Math.Max(0, limits.MaxSquads - squads.Count) * limits.MaxSquadSize;
        return (int)Math.Max(0, Math.Min(capacity, limits.MaxFactionSize - PlayerHeads(world, context.Faction)));
    }
}
