using Meitou.Game.Host;
using Meitou.Content;
using Meitou.Modding;
using System.Numerics;
using System.Runtime.CompilerServices;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;
using Meitou.Data.World;
using Meitou.Game.Host.WorldSync;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;

namespace Meitou.Game.Audio;

/// <summary>
/// The characters' sounds (docs/audio.md "Characters"): every character near the camera is a Wwise game object kept at its place with the
/// animation events of its clips (footsteps, swings) fired from the snapshot, and the combat's happenings (<see cref="World.Sounds"/>) played as
/// impacts and voices. Driven each frame from <see cref="GameSound.UpdateAudio"/>; it only reads the snapshots and empties the sound queue, so the
/// simulation is not affected.
/// </summary>
sealed class CharacterAudio(GameHost host)
{
    #region Frame

    /// <summary>
    /// The audio the sound objects were made for; another one makes them again.
    /// </summary>
    AudioSystem? _characterAudioFor;

    /// <summary>
    /// The code mods' own sound objects (made on the first posted mod sound, again for another audio).
    /// </summary>
    ModSoundPosts? _modPosts;
    /// <summary>
    /// Server playback identities mapped to this audio device's handles.
    /// </summary>
    readonly Dictionary<ulong, uint> _sharedModSounds = [];
    /// <summary>
    /// Active mod sounds retired at completion or a view boundary.
    /// </summary>
    readonly Dictionary<uint, SoundEvent> _playingModSounds = [];
    /// <summary>
    /// Mixer completions fenced against a replaced device or world.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentQueue<(int Generation, uint Playing)> _finishedModSounds = new();
    /// <summary>
    /// Current visible character positions, gathered once per audio frame while shared sounds are active.
    /// </summary>
    readonly Dictionary<CharacterId, Vector3> _modSoundPositions = [];
    /// <summary>
    /// Shared playbacks retiring after a visibility or range change.
    /// </summary>
    readonly List<uint> _retiredModSounds = [];
    /// <summary>
    /// Generation of callbacks accepted from the mixer.
    /// </summary>
    int _modSoundGeneration;
    /// <summary>
    /// Current recipient presentation generation.
    /// </summary>
    ulong _soundsEpoch;
    /// <summary>
    /// Unique enabled code-mod folders resolved once per world for portable loose audio.
    /// </summary>
    Dictionary<string, string>? _modSoundFolders;


    /// <summary>
    /// Remote UI mods' client-only sounds, fenced by the presentation world active when they were posted.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentQueue<(object World, SoundEvent Event)> _localModSounds = new();

    /// <summary>
    /// The characters' sound objects; null before the first frame with a database and the animations.
    /// </summary>
    internal CharacterSounds? Sounds;

    /// <summary>
    /// The bodies fed into machines, each sounding on an object of its own until the exe's deletion would end it; made with <see cref="Sounds"/>.
    /// </summary>
    FedBodySounds? _fedBodies;

    /// <summary>
    /// The ground types of the terrain under the characters' feet.
    /// </summary>
    GroundSurfaces? _groundSurfaces;

    /// <summary>
    /// The ground lookups, once made.
    /// </summary>
    internal GroundSurfaces? Ground => _groundSurfaces;

    /// <summary>
    /// The animation events of the ANIMATION and functionality records.
    /// </summary>
    AnimationSoundEvents? _animationSounds;

    /// <summary>
    /// The biome and ground lookups the sounds use, shared with the ground effects.
    /// </summary>
    internal GroundSurfaces GroundSurfacesOf(GameDatabase db) => _groundSurfaces ??= new GroundSurfaces(host.Install, db);

    /// <summary>
    /// The animation sound events, shared with the ground effects.
    /// </summary>
    internal AnimationSoundEvents AnimationSoundsOf(GameDatabase db) => _animationSounds ??= AnimationSoundEvents.FromDatabase(db);

    /// <summary>
    /// Each clip definition's events.
    /// </summary>
    AnimationSoundEvent[]?[]? _definitionEvents;

    /// <summary>
    /// Each clip definition's unarmed weapon switch (<c>HtH_Punch</c> / <c>HtH_Kick</c>), null for the rest.
    /// </summary>
    string?[]? _definitionWeapons;

    /// <summary>
    /// Whether each clip definition loops.
    /// </summary>
    bool[]? _definitionLoops;

    /// <summary>
    /// A clip's events with a functionality's added, by functionality and clip definition (one array each, so a cursor keeps its place).
    /// </summary>
    readonly Dictionary<(string Functionality, int Definition), AnimationSoundEvent[]?> _workEvents = [];

    /// <summary>
    /// Each working character's clips that carry machine events, kept while the clip plays (the exe adds them to the clip's instance, which lives
    /// until it is gone): a clip worked at one machine and then another while it still plays carries both machines' events.
    /// </summary>
    readonly Dictionary<ulong, List<WorkLayer>> _workLayers = [];

    /// <summary>
    /// What each character did the frame before, by its sound key.
    /// </summary>
    readonly Dictionary<ulong, SoundMemo> _soundMemo = [];

    /// <summary>
    /// The frames counted, for which memos are stale.
    /// </summary>
    int _soundFrame;

    /// <summary>
    /// The world whose combat feeds <see cref="_soundSource"/>.
    /// </summary>
    object? _soundsFor;

    /// <summary>
    /// The combat's happenings, filled by the simulation and emptied each frame.
    /// </summary>
    IPlayerSession? _soundSource;

    /// <summary>
    /// Each appearance's sound profile.
    /// </summary>
    readonly ConditionalWeakTable<CharacterAppearance, CharacterSoundProfile> _soundProfiles = [];

    /// <summary>
    /// The sound layers of the character being updated (reused).
    /// </summary>
    readonly List<SoundLayer> _soundLayers = [];

    /// <summary>
    /// A clip (its definition) with the events of the functionalities worked on it added; <see cref="Events"/> is replaced only when another
    /// functionality joins.
    /// </summary>
    sealed class WorkLayer
    {
        /// <summary>
        /// The clip definition.
        /// </summary>
        public required int Definition;

        /// <summary>
        /// The clip's events with the functionalities' added.
        /// </summary>
        public required AnimationSoundEvent[] Events;

        /// <summary>
        /// The functionalities whose events were added.
        /// </summary>
        public readonly List<string> Functionalities = [];
    }

    /// <summary>
    /// What a character did the frame before, for the sounds that are edges (a loot started, a bed got into, a person lifted).
    /// </summary>
    struct SoundMemo
    {
        /// <summary>
        /// The shown task.
        /// </summary>
        public CharacterTask Task;

        /// <summary>
        /// Whether it lay in a bed, was carried, and was carried by a character putting it down.
        /// </summary>
        public bool InBed, Carried, PutDown;

        /// <summary>
        /// The frame the memo was written.
        /// </summary>
        public int Frame;
    }

    /// <summary>
    /// Once a frame: the snapshot's characters are handed to the sound objects and the queued combat sounds are played.
    /// </summary>
    internal void Update(AudioSystem sound, Vector3 eye)
    {
        if (host.Session is not { HasWorldView: true })
        {
            Reset();
            return;
        }
        if (!ReferenceEquals(_characterAudioFor, sound))
        {
            ClearModSounds();
            _characterAudioFor = sound;
            _modPosts = null;
            Sounds = null;
            _soundsFor = null;
        }

        if (host.Scene.Database is not { } db || host.AnimationLibrary is not { } library) return;
        if (Sounds is null) CreateSounds(sound, db, library);

        var sounds = Sounds!;
        IPlayerSession source = host.Session;
        ulong epoch = source is RemotePlayerSession remote ? remote.PresentationEpoch : 0;
        if (!ReferenceEquals(_soundsFor, source.WorldIdentity) || _soundsEpoch != epoch) FollowWorld(sounds, source);
        RetireModSounds(sound.Player, eye);

        sounds.BeginFrame(eye);
        _soundFrame++;
        host.Characters.IndexPrevious();
        UpdateCharacters(sounds, db);
        sounds.EndFrame();
        ForgetStaleMemos();
        _fedBodies!.Update(source.TimeScale);
        while (source.TryDequeueSound(out var happened)) PlayCombatSound(sounds, happened, eye);
        while (_localModSounds.TryDequeue(out var local))
            if (ReferenceEquals(local.World, source.WorldIdentity)) PlayCombatSound(sounds, local.Event, eye);
    }

    /// <summary>
    /// The main menu or a new world: every character object ends.
    /// </summary>
    internal void Reset()
    {
        ClearModSounds();
        Sounds?.Clear();
        _fedBodies?.Clear();
        _soundSource?.EnableSounds(false);
        _soundSource = null;
        _soundsFor = null;
        _localModSounds.Clear();
    }

    /// <summary>
    /// One statistics line; empty without audio.
    /// </summary>
    internal string Stats() => Sounds?.StatsLine() ?? "";

    /// <summary>
    /// Makes the sound objects and each clip definition's events, unarmed weapon and loop.
    /// </summary>
    void CreateSounds(AudioSystem sound, GameDatabase db, AnimationLibrary library)
    {
        _animationSounds ??= AnimationSoundEvents.FromDatabase(db);
        _groundSurfaces ??= new GroundSurfaces(host.Install, db);
        var events = new AnimationSoundEvent[]?[library.Definitions.Count];
        for (int i = 0; i < events.Length; i++) events[i] = _animationSounds.Of(library.Definitions[i].Id);
        _definitionEvents = events;
        var weapons = new string?[events.Length];
        var techniques = db.OfType(FcsRecordType.CombatTechnique)
            .ToDictionary(r => r.StringId, CombatTechnique.From, StringComparer.Ordinal);
        for (int i = 0; i < weapons.Length; i++)
        {
            // The last blow's limb: the arms are 0 and 1 (FUN_1402b4570).
            if (techniques.TryGetValue(library.Definitions[i].Id, out var t)
                && t is { Kinds: WeaponKinds.Unarmed, IsBlock: false, IsDodge: false, Animal: 0 })
                weapons[i] = t.LimbOf(t.Blows) is 0 or 1 ? "HtH_Punch" : "HtH_Kick";
        }

        _definitionWeapons = weapons;
        _definitionLoops = [.. library.Definitions.Select(d => d.Loop)];
        _workEvents.Clear();
        Sounds = new CharacterSounds(sound.Player, _groundSurfaces) { Floor = FloorSurface, Puddle = host.Splashes.InPuddle };
        _fedBodies = new FedBodySounds(sound.Player);
    }

    /// <summary>
    /// A new world: the old one's objects go, and its combat feeds this host's queue.
    /// </summary>
    void FollowWorld(CharacterSounds sounds, IPlayerSession source)
    {
        ClearModSounds();
        _localModSounds.Clear();
        _modSoundFolders = null;
        _soundsEpoch = source is RemotePlayerSession remote ? remote.PresentationEpoch : 0;
        sounds.Clear();
        _fedBodies?.Clear();
        _workLayers.Clear();
        _soundSource?.EnableSounds(false);
        source.EnableSounds(true);
        _soundSource = source;
        _soundsFor = source.WorldIdentity;
    }

    /// <summary>
    /// Hands every snapshot character with an appearance to its sound object at its drawn place, yaw and speed.
    /// </summary>
    void UpdateCharacters(CharacterSounds sounds, GameDatabase db)
    {
        float alpha = host.Session.SimulationAlpha;
        float tick = Math.Max(1, host.Session.CurrentSnapshot.Tick - host.Session.PreviousSnapshot.Tick) * host.Session.SimulationStepSeconds;
        foreach (var c in host.Session.CurrentSnapshot.Characters)
        {
            if (c.Appearance is not { } look) continue;

            var position = c.Position;
            float yaw = c.Yaw, speed = 0;
            if (host.Characters.PreviousById.TryGetValue(c.Id, out var before))
            {
                position = Simulation.Session.Interp.Lerp(before.Position, c.Position, alpha);
                yaw = Simulation.Session.Interp.LerpAngle(before.Yaw, c.Yaw, alpha);
                speed = new Vector2(c.Position.X - before.Position.X, c.Position.Z - before.Position.Z).Length() / tick;
            }

            position += CharacterPoseBlending.CarriedOffset(c, yaw);
            if (!_soundProfiles.TryGetValue(look, out var profile))
                _soundProfiles.Add(look, profile = CharacterSoundProfile.From(look, db));
            ulong key = SoundKey(c.Id);
            FillSoundLayers(c, key);
            var loop = LoopOf(c);
            var layers = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_soundLayers);
            sounds.Update(key, profile, position, yaw, speed, layers, loop, c.Down, c.CombatMode);
            JobSounds(sounds, key, c);
        }
    }

    /// <summary>
    /// Drops the memos and work layers of the characters not in this frame's snapshot.
    /// </summary>
    void ForgetStaleMemos()
    {
        if (_soundMemo.Count <= host.Session.CurrentSnapshot.Characters.Count) return;

        foreach (ulong stale in _soundMemo.Where(m => m.Value.Frame != _soundFrame).Select(m => m.Key).ToArray())
        {
            _soundMemo.Remove(stale);
            _workLayers.Remove(stale);
        }
    }

    /// <summary>
    /// A character's key for the sound objects: its slot and generation.
    /// </summary>
    static ulong SoundKey(CharacterId id) => (ulong)(uint)id.Slot << 32 | (uint)id.Generation;

    /// <summary>
    /// The loop a character's task (and its unlocking or shackling) plays; none for the rest. Building plays only at the site.
    /// </summary>
    static CharacterLoop LoopOf(CharacterSnapshot c)
    {
        if (c.Task == CharacterTask.Build && c.Engineering) return CharacterLoop.Build;
        if (c.Task == CharacterTask.Treat) return CharacterLoop.Medic;
        if ((c.PickingLock || c.WorkingShackles) && c.Task != CharacterTask.GoTo) return CharacterLoop.Unlock;

        return CharacterLoop.None;
    }

    /// <summary>
    /// The GroundType of the building floor under a character's feet, -1 when the ground is not a building's
    /// (<see cref="Meitou.Game.Audio.CharacterSounds.Floor"/>, docs/audio.md "Surface"): the building's <c>interior material</c> when the character
    /// stands inside a building's indoor hull, else its <c>exterior material</c>.
    /// </summary>
    internal int FloorSurface(Vector3 feet)
    {
        if (host.ActiveObjects is not { } objects) return -1;

        bool inside = objects.InteriorAt(feet, InteriorView.InsideMargin) is not null;
        return objects.FloorMaterialUnder(feet, inside);
    }

    #endregion

    #region Clip events

    /// <summary>
    /// The character's animation layers as sound layers: each with its record's events (its machine's added on the clip it works with) and how far
    /// through its clip it is.
    /// </summary>
    void FillSoundLayers(CharacterSnapshot c, ulong key)
    {
        _soundLayers.Clear();
        var work = WorkLayersOf(c, key);

        // Indexed: a foreach over the interface boxes its enumerator, per character per frame.
        for (int k = 0; k < c.Animations.Count; k++)
        {
            var layer = c.Animations[k];
            bool known = (uint)layer.Definition < (uint)_definitionEvents!.Length;
            var events = !known ? null : Find(work, layer.Definition)?.Events ?? _definitionEvents[layer.Definition];
            float fraction = ClipFraction(layer, known && _definitionLoops![layer.Definition]);
            var weapons = events is null ? null : _definitionWeapons![layer.Definition];
            _soundLayers.Add(new SoundLayer(layer.Definition, events, fraction, layer.Weight, weapons));
        }
    }

    /// <summary>
    /// How far through its clip a layer is. The simulation's time of a looping clip runs on past its length (only synched and side-step clips wrap),
    /// so it is wrapped here: a looping clip's events fire on every pass, as the exe's cursor does when the clip loops (<c>FUN_140064690</c>). A
    /// one-shot clip holds below its length.
    /// </summary>
    internal static float ClipFraction(AnimationLayer layer, bool loops)
    {
        if (layer.Length <= 0) return 0;
        float fraction = layer.Time / layer.Length;
        return loops ? fraction - MathF.Floor(fraction) : fraction;
    }

    /// <summary>
    /// The clips a working character's machines put their <c>animation events</c> on, with those added (<c>Task_OperateMachine</c> and
    /// <c>Task_UseTrainingDummy</c> add them to the playing clip each update, <c>FUN_140065280</c>; docs/audio.md "Machine work"), each kept until
    /// its clip stops playing; null for none.
    /// </summary>
    List<WorkLayer>? WorkLayersOf(CharacterSnapshot c, ulong key)
    {
        if (c.WorkEvents is { } work && LayerOf(c, work.Clip) is var definition && WorkEventsOf(work.Functionality, definition) is { } events)
            AddWork(key, definition, work.Functionality, events);
        if (!_workLayers.TryGetValue(key, out var kept)) return null;

        // Not RemoveAll: its lambda would capture the character, a closure per working character per frame.
        for (int i = kept.Count - 1; i >= 0; i--)
        {
            if (!Plays(c, kept[i].Definition)) kept.RemoveAt(i);
        }

        if (kept.Count > 0) return kept;
        _workLayers.Remove(key);
        return null;
    }

    /// <summary>
    /// The functionality's events put on the clip: a clip that already carries another machine's keeps those and takes these too (the exe's insert
    /// skips only an event already there).
    /// </summary>
    void AddWork(ulong key, int definition, string functionality, AnimationSoundEvent[] events)
    {
        if (!_workLayers.TryGetValue(key, out var kept)) _workLayers[key] = kept = [];
        if (Find(kept, definition) is not { } layer)
        {
            layer = new WorkLayer { Definition = definition, Events = events };
            layer.Functionalities.Add(functionality);
            kept.Add(layer);
            return;
        }

        if (layer.Functionalities.Contains(functionality)) return;
        layer.Functionalities.Add(functionality);
        layer.Events = AnimationSoundEvents.Attach(layer.Events, _animationSounds!.Of(functionality)!);
    }

    /// <summary>
    /// The work layer of the clip definition; null when there is none.
    /// </summary>
    static WorkLayer? Find(List<WorkLayer>? layers, int definition)
    {
        if (layers is null) return null;
        foreach (var layer in layers)
            if (layer.Definition == definition) return layer;
        return null;
    }

    /// <summary>
    /// Whether one of the character's layers plays the clip definition.
    /// </summary>
    static bool Plays(CharacterSnapshot c, int definition)
    {
        for (int k = 0; k < c.Animations.Count; k++)
            if (c.Animations[k].Definition == definition) return true;
        return false;
    }

    /// <summary>
    /// The definition of the character's layer playing the ANIMATION record called <paramref name="clip"/>; -1 when none does.
    /// </summary>
    internal static int LayerOf(CharacterSnapshot c, string clip)
    {
        for (int k = 0; k < c.Animations.Count; k++)
            if (c.Animations[k].Name == clip) return c.Animations[k].Definition;
        return -1;
    }

    /// <summary>
    /// The clip's events with the functionality's added; null when the functionality has none or the clip is unknown.
    /// </summary>
    AnimationSoundEvent[]? WorkEventsOf(string functionality, int definition)
    {
        if ((uint)definition >= (uint)_definitionEvents!.Length) return null;
        if (_workEvents.TryGetValue((functionality, definition), out var events)) return events;
        var added = _animationSounds!.Of(functionality);
        events = added is null ? null : AnimationSoundEvents.Attach(_definitionEvents[definition], added);
        _workEvents[(functionality, definition)] = events;
        return events;
    }

    #endregion

    #region Happenings

    /// <summary>
    /// Queues a remote UI mod's display-only event from any thread while audio follows an active world; never writes to the authority.
    /// </summary>
    internal void PostLocalModSound(SoundEvent sound)
    {
        if (System.Threading.Volatile.Read(ref _soundsFor) is not { } world) return;
        _localModSounds.Enqueue((world, sound));
    }

    /// <summary>
    /// Plays a local storage-window inspection on its character object; opening a client window never writes to the authoritative sound queue.
    /// </summary>
    internal void Inspect(CharacterId who) => Sounds?.Job(SoundKey(who), "Character_Inspect");

    /// <summary>
    /// The job sounds that are edges: a loot that started (<c>Character_Loot</c>), a bed got into or out of (<c>Character_Bed</c>, <c>Bed</c> =
    /// <c>Get_In</c> / <c>Get_Out</c>), a person lifted or set down by a put-down order.
    /// </summary>
    void JobSounds(CharacterSounds sounds, ulong key, CharacterSnapshot c)
    {
        bool carried = !c.CarriedBy.IsNone;
        if (_soundMemo.TryGetValue(key, out var before))
        {
            if (c.Task == CharacterTask.Loot && before.Task != CharacterTask.Loot) sounds.Job(key, "Character_Loot");
            if (c.InBed != before.InBed) sounds.Job(key, "Character_Bed", CharacterSounds.EventLimit, "Bed", c.InBed ? "Get_In" : "Get_Out");
            if (carried != before.Carried && (carried || before.PutDown)) sounds.Carried(key, carried);
        }

        bool putDown = carried && TaskOf(c.CarriedBy) == CharacterTask.PutDown;
        _soundMemo[key] = new SoundMemo { Task = c.Task, InBed = c.InBed, Carried = carried, PutDown = putDown, Frame = _soundFrame };
    }

    /// <summary>
    /// The shown task of <paramref name="id"/>, null when not in the snapshot. A plain loop: the lambda it replaced captured the character, a closure
    /// per character a frame.
    /// </summary>
    CharacterTask? TaskOf(CharacterId id)
    {
        var all = host.Session.CurrentSnapshot.Characters;
        for (int i = 0; i < all.Count; i++)
            if (all[i].Id == id) return all[i].Task;
        return null;
    }

    /// <summary>
    /// Plays one of the combat's happenings: on the characters' objects, or as an interface sound.
    /// </summary>
    void PlayCombatSound(CharacterSounds sounds, in SoundEvent e, Vector3 eye)
    {
        ulong subject = SoundKey(e.Subject), other = e.Other.IsNone ? 0 : SoundKey(e.Other);
        switch (e.Kind)
        {
            case SoundKind.Blocked:
                sounds.Blocked(subject, e.AttackerUnarmed, e.AttackerRobot);
                break;
            case SoundKind.Hit:
                sounds.Hit(subject, e.Heavy, e.AttackerUnarmed, e.AttackerRobot);
                break;
            case SoundKind.BoltHit:
                sounds.BoltHit(subject, e.Armoured);
                break;
            case SoundKind.BoltStuck:
                sounds.BoltStuck(e.Position, _groundSurfaces?.At(e.Position.X, e.Position.Z) ?? -1);
                break;
            case SoundKind.Shot:
                sounds.Shot(subject);
                break;
            case SoundKind.TurretShot:
                sounds.TurretShot(e.Position, e.ShootSound);
                break;
            case SoundKind.WallBroken:
                sounds.WallBreak(e.Position, host.Config.FixDoorBreak);
                break;
            case SoundKind.Down:
                sounds.Down(subject);
                break;
            case SoundKind.Alert:
                sounds.Alert(subject);
                break;
            case SoundKind.Victory:
                sounds.Victory(subject);
                break;
            case SoundKind.Eat:
                sounds.Job(subject, "Character_Consume", CharacterSounds.FootstepLimit, "Consume", "Eat");
                break;
            case SoundKind.Unlocked:
                sounds.Job(subject, "Character_Unlock_Success", 0);
                break;
            case SoundKind.Locked:
                sounds.Job(subject, "Character_Lock");
                break;
            case SoundKind.PickedUp:
                sounds.Job(subject, "Character_Pick_Up_Ground");
                break;
            case SoundKind.ShacklesOn or SoundKind.ShacklesOff:
                if (e.Item is not null) host.Sound.Ui.Sounds?.Play(new UiSoundEvent("Item_Drop", Item: e.Item));
                break;
            case SoundKind.BountyPaid:
                host.Sound.Ui.Sounds?.Play(new UiSoundEvent("Notifications", "Notifications", "Bounty_Fulfilled"));
                break;
            case SoundKind.DismantleDone:
                host.Sound.Ui.Sounds?.Play(new UiSoundEvent("Notifications", "Notifications", "Thing_Complete"));
                break;
            case SoundKind.Inspected:
                sounds.Job(subject, "Character_Inspect");
                break;
            // Posted, with the price floater, only while the interface is shown (FUN_1409a14b0 tests the GUI's shown flag first).
            case SoundKind.NpcBought:
                if (host.Player.UiVisible) sounds.Job(subject, "Sell_Item", CharacterSounds.FootstepLimit);
                break;
            case SoundKind.ReleasedFromPrison:
                host.Sound.Ui.Sounds?.Play(new UiSoundEvent("Create_Character"));
                break;
            case SoundKind.FedToMachine:
                _fedBodies!.Post(e.Position, e.Armour, eye);
                break;
            case SoundKind.Posted or SoundKind.PostedInterface when e.Posted is { } posted:
                PlayModSound(sounds, in e, posted, subject, eye);
                break;
        }
    }

    /// <summary>
    /// A code mod's event (docs/modding.md "Sounds"), never setting a switch on an object of the game's: on the mods' interface object; on a
    /// character, its own object when there is no switch (the sound follows it), else a mods' pooled object at its place; or a mods' pooled object
    /// at the point. A character too far to have an object hears nothing. Its sounds are tagged with a playback the mod's handle stops
    /// (<see cref="SoundHandle.Stop"/>); one the mod stopped before this frame plays nothing.
    /// </summary>
    void PlayModSound(CharacterSounds sounds, in SoundEvent e, PostedSound posted, ulong subject, Vector3 eye)
    {
        if (_characterAudioFor is not { } audio) return;
        if (posted.Stop)
        {
            if (_sharedModSounds.TryGetValue(posted.PlaybackId, out uint stopped))
            {
                audio.Player.StopPlaying(stopped, posted.FadeSeconds);
                // The fading playback remains tracked until the mixer ends it, so a world/epoch reset can still stop its tail.
            }
            return;
        }
        if (posted.PlaybackId != 0 && _sharedModSounds.ContainsKey(posted.PlaybackId)) return;
        if (PlayingFor(e.Handle, audio.Player) is not { } playing) return;

        _playingModSounds[playing] = e;
        if (posted.PlaybackId != 0) _sharedModSounds[posted.PlaybackId] = playing;
        var posts = _modPosts ??= new ModSoundPosts(audio.Player);
        var (name, group, value) = (posted.Event, posted.SwitchGroup, posted.SwitchValue);
        try
        {
            if (posted.Loose) PlayLooseSound(sounds, in e, posted, subject, eye, posts, playing);
            else if (e.Kind == SoundKind.PostedInterface) posts.OnInterface(name, group, value, playing);
            else if (e.Subject.IsNone) posts.At(e.Position, eye, name, group, value, playing);
            else if (group is null) sounds.Job(subject, name, CharacterSounds.EventLimit, playing: playing);
            else if (sounds.TryPlace(subject, out var at)) posts.At(at, eye, name, group, value, playing);
        }
        finally
        {
            int generation = _modSoundGeneration;
            audio.Player.WhenPlayingEnds(playing, () => _finishedModSounds.Enqueue((generation, playing)));
        }
    }

    /// <summary>
    /// A unique playback for a mod's sound, bound to <paramref name="handle"/> when present so its stop ends it; null when already stopped.
    /// </summary>
    static uint? PlayingFor(SoundHandle? handle, WwisePlayer player)
    {
        uint playing = player.NewPlaying();
        return handle is null || handle.Bind(seconds => player.StopPlaying(playing, seconds)) ? playing : null;
    }

    /// <summary>
    /// A code mod's loose sound file (docs/modding.md "Sounds"): on the mods' interface object, or on a mods' pooled object at the character's place
    /// or the point. A file that cannot be read as a short 16-bit PCM WAV is logged once and plays nothing.
    /// </summary>
    void PlayLooseSound(CharacterSounds sounds, in SoundEvent e, PostedSound posted, ulong subject, Vector3 eye, ModSoundPosts posts,
        uint playing)
    {
        string? path = posted.ModId is null ? posted.Event : ModSoundPath(posted.ModId, posted.Event);
        if (path is null || posts.Loose(path) is not { } pcm) return;

        float db = 20 * MathF.Log10(Math.Clamp(posted.Volume, 1e-4f, 4));
        if (e.Kind == SoundKind.PostedInterface) posts.LooseOnInterface(path, pcm, db, playing);
        else if (e.Subject.IsNone) posts.LooseAt(e.Position, eye, path, pcm, db, playing);
        else if (sounds.TryPlace(subject, out var at)) posts.LooseAt(at, eye, path, pcm, db, playing);
    }


    /// <summary>
    /// Drops completed playbacks and shared three-dimensional sounds whose authorized subject or audible range is gone.
    /// </summary>
    void RetireModSounds(WwisePlayer player, Vector3 eye)
    {
        while (_finishedModSounds.TryDequeue(out var finished))
            if (finished.Generation == _modSoundGeneration) ForgetModSound(finished.Playing);
        if (_sharedModSounds.Count == 0) return;

        _modSoundPositions.Clear();
        foreach (var character in host.Session.CurrentSnapshot.Characters) _modSoundPositions[character.Id] = character.Position;
        _retiredModSounds.Clear();
        foreach (var (playing, sound) in _playingModSounds)
        {
            if (sound.Posted is not { PlaybackId: > 0 } || sound.Kind == SoundKind.PostedInterface) continue;
            Vector3 at = sound.Position;
            if (!sound.Subject.IsNone && !_modSoundPositions.TryGetValue(sound.Subject, out at)
                || player.HeardDistanceSquared(at, eye) >= CharacterSounds.EventLimit) _retiredModSounds.Add(playing);
        }
        foreach (uint playing in _retiredModSounds)
        {
            player.StopPlaying(playing, 0);
            ForgetModSound(playing);
        }
    }

    /// <summary>
    /// Removes both lookup directions, without deleting a later use of an authority identity.
    /// </summary>
    void ForgetModSound(uint playing)
    {
        if (!_playingModSounds.Remove(playing, out var sound) || sound.Posted is not { PlaybackId: > 0 } posted) return;
        if (_sharedModSounds.GetValueOrDefault(posted.PlaybackId) == playing) _sharedModSounds.Remove(posted.PlaybackId);
    }

    /// <summary>
    /// Stops all old-world or old-device mod sounds, including loops on interface and pooled point objects.
    /// </summary>
    void ClearModSounds()
    {
        if (_characterAudioFor is { } audio)
            foreach (uint playing in _playingModSounds.Keys) audio.Player.StopPlaying(playing, 0);
        _playingModSounds.Clear();
        _sharedModSounds.Clear();
        _finishedModSounds.Clear();
        _modSoundGeneration = unchecked(_modSoundGeneration + 1);
    }

    /// <summary>
    /// Resolves only an enabled mod's own relative WAV, rejecting escaping paths and symlinks beneath its content root.
    /// </summary>
    string? ModSoundPath(string modId, string relative)
    {
        if (!PostedSound.ValidRelativeFile(relative)) return null;
        if (_modSoundFolders is null)
        {
            _modSoundFolders = ModHost.EnabledCodeMods(host.Install)
                .Select(mod => (Id: CodeModManifest.TryReadId(mod.CodeManifestPath), mod.Folder))
                .Where(mod => mod.Id is not null).GroupBy(mod => mod.Id!, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => Path.GetFullPath(group.First().Folder), StringComparer.Ordinal);
        }
        if (!_modSoundFolders.TryGetValue(modId, out string? folder)) return null;
        try
        {
            string full = GameFiles.Resolve(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(full) || !PostedSound.ValidRelativeFile(Path.GetRelativePath(folder, full).Replace('\\', '/'))) return null;
            for (string? current = full; current is not null && current != folder; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            return full;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    #endregion
}
