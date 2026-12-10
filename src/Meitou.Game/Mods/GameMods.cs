using Meitou.Game.Rendering.Post;
using System.Collections.Concurrent;
using System.Numerics;
using Meitou.Game;
using Meitou.Game.Audio;
using Meitou.Connections;
using Meitou.Game.DevTools;
using Meitou.Game.Effects;
using Meitou.Game.Host;
using Meitou.Game.Rendering.Characters;
using Meitou.Game.Rendering.Sky;
using Meitou.Networking;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Population;

namespace Meitou.Modding;

/// <summary>
/// Code mods (docs/modding.md): loaded and initialized once in <see cref="GameBoot.BootSimulation"/>, after the data and before the first world's
/// systems; their simulation extensions go into every <see cref="GameSaves.BuildSystems"/>, their interface extensions and notices to the interface,
/// their debug rows to the F10 menu, and their systems' save data into and out of the save's sidecar files.
/// </summary>
sealed class GameMods(GameHost host)
{
    /// <summary>
    /// The graphical client input and presentation overrides.
    /// </summary>
    internal GameModFrameControls Controls { get; } = new(host);

    static GameMods()
    {
        ModRenderingBridge.GraphicsKeys = GraphicsOverrides.Keys;
        ModRenderingBridge.CreateGraphicsOverrides = () => new GraphicsOverrides();
        ModRenderingBridge.SwitchLightingHook = LightingHooks.Switch;
        ModRenderingBridge.FindLightingHook = id => LightingHooks.Of(id) is { } hook ? new LightingHookAdapter(hook) : null;
        ModRenderingBridge.UnmarkCharacterSurface = Meitou.Game.Rendering.Characters.CharacterSurfaceHooks.Unmark;
        ModRenderingBridge.FindCharacterSurface = id => Meitou.Game.Rendering.Characters.CharacterSurfaceHooks.Of(id) is { } hook
            ? new CharacterSurfaceAdapter(hook) : null;
        ModRenderingBridge.CreateMeshHost = () => new GameModMeshHost();
        ModRenderingBridge.CreateStreamHost = () => new GameModStreamHost();
        ModRenderingBridge.CreateNavigationHost = () => new GameModNavigationHost();
    }

    sealed class CharacterSurfaceAdapter(Meitou.Game.Rendering.Characters.CharacterSurfaceHooks.Hook hook) : ICharacterSurfaceHandle
    {
        public void Mark(Func<CharacterSurfaceAsk, bool> applies, bool overlay) =>
            Meitou.Game.Rendering.Characters.CharacterSurfaceHooks.Mark(hook, applies, overlay);
    }

    sealed class LightingHookAdapter(LightingHooks.Hook hook) : ILightingHookHandle
    {
        public IReadOnlyList<string> Params => [.. hook.Params.Select(p => p.Name)];
        public bool Enabled { get => LightingHooks.Read(hook.First) > 0.5f; set => LightingHooks.Write(hook.First, value ? 1 : 0); }
        public bool Set(string param, float value)
        {
            if (!float.IsFinite(value)) return false;
            int index = -1; for (int i = 0; i < hook.Params.Count; i++) if (hook.Params[i].Name == param) { index = i; break; }
            if (index < 0) return false;
            LightingHooks.Write(hook.First + 1 + index, value);
            return true;
        }
        public float? Get(string param)
        {
            int index = -1; for (int i = 0; i < hook.Params.Count; i++) if (hook.Params[i].Name == param) { index = i; break; }
            return index < 0 ? null : LightingHooks.Read(hook.First + 1 + index);
        }
    }

    /// <summary>
    /// The session's code mods; null without enabled code mods.
    /// </summary>
    internal ModHost? Mods;
    /// <summary>
    /// Built-in KenshiLua compatibility host; null when no enabled mod contains <c>scripts/init/*.lua</c>.
    /// </summary>
    internal LuaMods? Lua;
    /// <summary>
    /// The notices of the mods whose settings Meitou took into its own features at this start (<see cref="BuiltInMods.Adopt"/>).
    /// </summary>
    List<string> _builtInNotices = [];
    /// <summary>
    /// Whether the JIT warm-up waits for the code mods (<see cref="StartDeferredWarmup"/>). With code mods enabled the JIT warm-up starts only once
    /// they are initialized: a method compiled before a Harmony patch keeps any inlined copy of the target.
    /// </summary>
    bool _warmupAfterMods;
    /// <summary>
    /// The world whose combat hit feed is <see cref="_hitFeed"/>; a new world gets a new queue.
    /// </summary>
    World? _hitsFor;
    /// <summary>
    /// The queue the current world publishes its combat hits to.
    /// </summary>
    ConcurrentQueue<CombatHit> _hitFeed = new();
    /// <summary>
    /// This frame's hits handed to the mods' feeds, kept to avoid allocating.
    /// </summary>
    readonly List<CombatHit> _frameHits = [];
    /// <summary>
    /// The world the mods' effects were queued for; a new world drops them.
    /// </summary>
    object? _effectsFor;
    /// <summary>
    /// Plays the mods' effects; made with the first one.
    /// </summary>
    ModEffectPlayer? _effectPlayer;
    /// <summary>
    /// Plays shared authority requests even when this client has no code-mod callbacks.
    /// </summary>
    AuthorityModVisualPlayer? _authorityVisuals;
    /// <summary>
    /// Pure audio authority controls shared by both rendering backends.
    /// </summary>
    readonly AuthorityModAudioPlayer _authorityAudio = new(host);
    /// <summary>
    /// Ribbon geometry sampled by local UI mods after authority ribbons.
    /// </summary>
    readonly List<TrailQuad> _frameTrails = [];
    /// <summary>
    /// Recipient generation observed by local projectile callbacks.
    /// </summary>
    ulong _boltsEpoch;
    /// <summary>
    /// The world the mods' glows were set for and its game second at the last frame; a new world drops them.
    /// </summary>
    (object? World, double Seconds) _glowsFor;
    /// <summary>
    /// This frame's glows, kept to avoid allocating.
    /// </summary>
    readonly List<(GlowTarget Target, GlowNow Glow)> _frameGlows = [];
    /// <summary>
    /// The bolts the projectile feeds saw last, and the world and snapshot they were seen in; a new world starts them again.
    /// </summary>
    readonly ProjectileWatch _bolts = new();
    /// <summary>
    /// The world and snapshot tick <see cref="_bolts"/> last looked at.
    /// </summary>
    (object? World, long Tick) _boltsAt = (null, long.MinValue);
    /// <summary>
    /// This frame's bolt changes, kept to avoid allocating.
    /// </summary>
    readonly List<ProjectileEvent> _frameBolts = [];
    /// <summary>
    /// The world the mods' trails were kept for; a new world drops them.
    /// </summary>
    object? _trailsFor;

    /// <summary>
    /// The enabled mods' names and folders, in load order, read once (<see cref="EnabledModFolders"/>).
    /// </summary>
    List<(string Name, string Folder)>? _modFolders;

    /// <summary>
    /// How long after the last change of a mod's setting the config is written: a slider dragged writes once.
    /// </summary>
    const double SettingsWriteSeconds = 2;

    /// <summary>
    /// When a mod's setting or preset last changed with the config not yet written (<see cref="System.Diagnostics.Stopwatch"/> ticks); 0: none.
    /// </summary>
    long _settingsChangedAt;

    /// <summary>
    /// The enabled mods (with code or without), each with its folder, in <c>mods.cfg</c> order: where the look bar finds the look presets
    /// mods ship (docs/modding.md "Look presets"). Folders that cannot be read give none.
    /// </summary>
    internal IReadOnlyList<(string Name, string Folder)> EnabledModFolders()
    {
        if (_modFolders is not null) return _modFolders;

        _modFolders = [];
        try
        {
            var onDisk = Content.ModList.Discover(host.Install).ToDictionary(m => m.Name, StringComparer.Ordinal);
            foreach (string name in Content.ModList.ReadEnabled(host.Install))
            {
                if (onDisk.GetValueOrDefault(name) is { } mod) _modFolders.Add((mod.Name, mod.Folder));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return _modFolders;
    }

    /// <summary>
    /// Installs the enabled code mods' lighting hooks (docs/modding.md "Lighting hooks") from their manifests, before any lit shader is made:
    /// at the game's start, long before the mods' code runs. A hook that is left out is logged with the reason.
    /// </summary>
    internal void InstallLightingHooks()
    {
        var sources = new List<LightingHooks.Source>();
        foreach (var mod in CodeMods().Enabled)
        {
            if (LightingSource(mod) is { } source) sources.Add(source);
        }
        if (sources.Count == 0) return;

        foreach (var (id, reason) in LightingHooks.Install(sources))
            Console.Error.WriteLine($"mod       {id}: lighting hook left out: {reason}");
        Console.WriteLine($"mods      {LightingHooks.Installed.Count} lighting hook(s) in the lighting shaders");
    }

    /// <summary>
    /// Puts the enabled code mods' character surface hooks into the characters' colour program (docs/modding.md "Character surface hooks"),
    /// before any character program is compiled; a hook left out is logged with the reason.
    /// </summary>
    internal void InstallCharacterSurfaceHooks()
    {
        var sources = new List<CharacterSurfaceHooks.Source>();
        foreach (var mod in CodeMods().Enabled)
        {
            try
            {
                var manifest = Content.CodeModManifest.Read(Path.Combine(mod.Folder, Content.ModList.CodeManifestFile));
                if (manifest.CharacterSurface is not { } surface) continue;
                sources.Add(new(manifest.Id, surface, File.ReadAllText(Path.Combine(mod.Folder, surface.File))));
            }
            catch (InvalidDataException)
            {
                // A manifest that cannot be read is reported when the mod loads.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"mod       {mod.Name}: character surface hook left out: {e.Message}");
            }
        }

        if (sources.Count == 0) return;

        foreach (var (id, reason) in CharacterSurfaceHooks.Install(sources))
            Console.Error.WriteLine($"mod       {id}: character surface hook left out: {reason}");
        Console.WriteLine($"mods      {CharacterSurfaceHooks.Installed.Count} character surface hook(s) in the character shaders");
    }

    /// <summary>
    /// The lighting hook a mod's manifest declares, with its file's text; null without one. A manifest that cannot be read is reported when
    /// the mod loads, a hook file that cannot here.
    /// </summary>
    static LightingHooks.Source? LightingSource(Content.ModInfo mod)
    {
        try
        {
            var manifest = Content.CodeModManifest.Read(Path.Combine(mod.Folder, Content.ModList.CodeManifestFile));
            if (manifest.Lighting is not { } lighting) return null;

            return new LightingHooks.Source(manifest.Id, lighting, File.ReadAllText(Path.Combine(mod.Folder, lighting.File)), mod.Folder);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"mod       {mod.Name}: lighting hook left out: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Starts the JIT warm-up now, or (with code mods enabled) once they are initialized.
    /// </summary>
    internal void StartWarmup()
    {
        if (CodeMods().Enabled.Count > 0) _warmupAfterMods = true;
        else JitWarmup.Start();
    }

    /// <summary>
    /// The code mods on disk (<see cref="ModHost.CodeMods(Content.GameInstall)"/>): the data phase's reading when the session has one, so the
    /// folders are scanned once.
    /// </summary>
    (List<Content.ModInfo> Enabled, List<Content.ModInfo> Disabled) CodeMods() => host.DataPhase?.CodeMods() ?? ModHost.CodeMods(host.Install);

    /// <summary>
    /// Starts the JIT warm-up held back for the code mods, once they are initialized.
    /// </summary>
    internal void StartDeferredWarmup()
    {
        if (!_warmupAfterMods) return;
        _warmupAfterMods = false;
        JitWarmup.Start(late: true);
    }

    /// <summary>
    /// Loads the enabled code mods and runs their initialization; on the boot worker. Mods whose code the data phase loaded already
    /// (<see cref="ModDataPhase"/>) are initialized from there.
    /// </summary>
    internal void StartMods(Data.GameDatabase db, PopulationData data)
    {
        Game.Ui.UiHost.FontFallbackRegistrar = Game.Rendering.Ui.UiFontFallbacks.Add;

        // The world's body options were made from the config before this, so settings taken in from a mod reach them here.
        if (host.OnlineConnection is null && host.GameOptions.Connect is null)
        {
            var adopted = new BuiltInModSettings
            {
                SquadXp = host.Config.SquadXp,
                SquadSkillXp = new(host.Config.SquadSkillXp),
                FixAnimalMoves = host.Config.FixAnimalMoves,
                HoverOutline = host.Config.HoverOutline,
                MaxSquads = host.Config.MaxSquads,
                MaxSquadSize = host.Config.MaxSquadSize,
                MaxFactionSize = host.Config.MaxFactionSize,
                QuietCorpseFlies = host.Config.QuietCorpseFlies,
                MuteCorpseFlies = host.Config.MuteCorpseFlies,
                AdoptedMods = host.Config.AdoptedMods,
                ModSettings = host.Config.ModSettings,
            };
            _builtInNotices = BuiltInMods.Adopt(adopted, host.Install);
            if (_builtInNotices.Count > 0)
            {
                host.Config.SquadXp = adopted.SquadXp;
                host.Config.SquadSkillXp = adopted.SquadSkillXp;
                host.Config.FixAnimalMoves = adopted.FixAnimalMoves;
                host.Config.HoverOutline = adopted.HoverOutline;
                host.Config.MaxSquads = adopted.MaxSquads;
                host.Config.MaxSquadSize = adopted.MaxSquadSize;
                host.Config.MaxFactionSize = adopted.MaxFactionSize;
                host.Config.QuietCorpseFlies = adopted.QuietCorpseFlies;
                host.Config.MuteCorpseFlies = adopted.MuteCorpseFlies;
                host.Config.Save();
            }
        }
        (data.BodyOptions.SquadXp, data.BodyOptions.OthersXp) = (host.Config.SquadXp, host.Config.OthersXp);
        data.BodyOptions.SquadSkillXp = Meitou.Game.Settings.SkillXp.Rates(host.Config.SquadSkillXp);
        (data.BodyOptions.MaxFactionSize, data.BodyOptions.MaxSquadSize, data.BodyOptions.MaxSquads) =
            (host.Config.MaxFactionSize, host.Config.MaxSquadSize, host.Config.MaxSquads);

        if (host.DataPhase?.Mods is { } prepared) StartPrepared(prepared, host.DataPhase.Enabled, db, data);
        else LoadMods(db, data);

        // Every skill is added now: a weapon naming one that is not uses its category's, which the log says once (docs/modding.md "Weapon types").
        Simulation.Bodies.ModSkills.WarnUnknown(db);

        // Built-in KenshiLua compat host: stays null (zero cost) when no enabled mod has scripts/init/*.lua.
        // A loaded port that replaces an original's script keeps that script from running (docs/modding.md "Discovery").
        var replaced = (Mods?.Mods ?? [])
            .SelectMany(m => m.Manifest.ReplacesScripts)
            .ToHashSet(StringComparer.Ordinal);
        LuaSettingsStore luaSettings = new(host.Config, KeepLuaSettings, NoteSettingsChanged);
        Lua = LuaMods.TryStart(host.Install, db, data.Relations, replaced, luaSettings);
    }

    /// <summary>
    /// Loads and initializes the enabled code mods when no data phase loaded their code (<see cref="StartPrepared"/> starts those).
    /// </summary>
    void LoadMods(Data.GameDatabase db, PopulationData data)
    {
        var (enabled, disabled) = CodeMods();
        BuiltInMods.SkipCovered(enabled, disabled);
        if (enabled.Count == 0) return;
        LogEnabled(enabled.Count);
        var options = Options(enabled, db, data, disabled);
        Mods = ModHost.Load(options);
        Mods.Terrain.Install = host.Install;
        Mods.AudioModulations.Attach(snapshot => host.Sound.Audio?.Player.SetModAudio(snapshot));
        host.WorldOptions.Post.ModPasses = Mods.PostPasses;
        if (Mods.Graphics is GraphicsOverrides g) g.Bind(host.WorldOptions.Post);

        // No mod was found with a data phase, so an entry that is one anyway has it where the scan cannot see it.
        foreach (var mod in Mods.Mods.Where(m => m.Instance is IModDataPhase)) ModHost.NoteUnscannedDataPhase(mod);

        CheckRemoteMods(Mods, options.Allowed);
        KeepModSettings(Mods);
    }

    /// <summary>
    /// Initializes the mods the data phase loaded (<see cref="ModHost.Start"/>).
    /// </summary>
    void StartPrepared(ModHost prepared, IReadOnlyList<Content.ModInfo> enabled, Data.GameDatabase db, PopulationData data)
    {
        if (enabled.Count == 0) return;
        LogEnabled(enabled.Count);
        var options = Options(enabled, db, data);
        prepared.Start(options);
        Mods = prepared;
        CheckRemoteMods(prepared, options.Allowed);
        Mods.Terrain.Install = host.Install;
        Mods.AudioModulations.Attach(snapshot => host.Sound.Audio?.Player.SetModAudio(snapshot));
        host.WorldOptions.Post.ModPasses = Mods.PostPasses;
        if (Mods.Graphics is GraphicsOverrides g) g.Bind(host.WorldOptions.Post);
        KeepModSettings(prepared);
    }

    /// <summary>
    /// Keeps a value a mod sets itself (ModSetting.Set, Reset) as the page's are, on either start path; the page's own change is kept twice, the
    /// same value. Each change is also written to the file soon after (<see cref="WriteModSettings"/>).
    /// </summary>
    void KeepModSettings(ModHost mods)
    {
        foreach (var group in mods.Settings)
        {
            group.Changed += KeepModSetting;
            group.PresetsChanged += _ => NoteSettingsChanged();
            group.UsePresets(host.Config.ModSettingPresets.GetValueOrDefault(group.ModId));
            group.PresetsChanged += host.Config.KeepModPresets;
        }
    }

    /// <summary>
    /// Persists local preferences, including client-local settings in a remote session.
    /// </summary>
    void KeepModSetting(ModSetting setting)
    {
        if (!setting.ClientLocal && host.Session is { IsRemote: true }) return;

        host.Config.KeepModSetting(setting);
        NoteSettingsChanged();
    }

    /// <summary>
    /// Keeps a Lua mod's setting presets as a code mod's are; its values the store keeps itself (<see cref="LuaSettingsStore"/>).
    /// </summary>
    void KeepLuaSettings(ModSettingsGroup group)
    {
        group.PresetsChanged += _ => NoteSettingsChanged();
        group.UsePresets(host.Config.ModSettingPresets.GetValueOrDefault(group.ModId));
        group.PresetsChanged += host.Config.KeepModPresets;
    }

    /// <summary>
    /// The settings groups the Mods page shows: the code mods', then the Lua mods' declared ones.
    /// </summary>
    internal IReadOnlyList<ModSettingsGroup> SettingsGroups()
    {
        IReadOnlyList<ModSettingsGroup> code = Mods?.Settings ?? [];
        if (Lua?.Settings.Groups is not { Count: > 0 } lua) return code;

        return [.. code, .. lua];
    }

    /// <summary>
    /// Before the world is drawn: lays the mods' overrides of the look settings over the options (docs/modding.md "Graphics overrides").
    /// </summary>
    internal void ApplyGraphicsOverrides() { if (Mods?.Graphics is GraphicsOverrides g) g.Apply(); }

    /// <summary>
    /// After the world is drawn: the options hold the player's values again.
    /// </summary>
    internal void RestoreGraphicsOverrides() { if (Mods?.Graphics is GraphicsOverrides g) g.Restore(); }

    /// <summary>
    /// Notes that a mod's setting or preset changed and the config holds a value its file does not.
    /// </summary>
    void NoteSettingsChanged() => Volatile.Write(ref _settingsChangedAt, System.Diagnostics.Stopwatch.GetTimestamp());

    /// <summary>
    /// Once a frame: writes <c>meitou.user.json</c> when a mod's setting changed and none has for <see cref="SettingsWriteSeconds"/>, so a
    /// value a mod sets from its own window or key is on disk before the game closes (a crash loses no more than those seconds).
    /// </summary>
    void WriteModSettings()
    {
        ApplyDmSettings();
        long changed = Volatile.Read(ref _settingsChangedAt);
        if (changed == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(changed).TotalSeconds < SettingsWriteSeconds) return;

        // A change since the read keeps its own time: the next frames write again.
        Interlocked.CompareExchange(ref _settingsChangedAt, 0, changed);
        host.Config.Save();
    }

    /// <summary>Last live settings applied to the current client-side mod host.</summary>
    (ModHost? Host, IReadOnlyDictionary<string, DmSettingsState>? States) _appliedDmSettings;

    /// <summary>Projects authoritative mod values on the interface thread without persisting them to user settings.</summary>
    void ApplyDmSettings()
    {
        if (host.Session is not RemotePlayerSession remote || Mods is not { } mods)
        {
            _appliedDmSettings = default;
            return;
        }

        var states = remote.Connection.DmSettings;
        var old = ReferenceEquals(_appliedDmSettings.Host, mods) ? _appliedDmSettings.States : null;
        if (ReferenceEquals(old, states)) return;
        _appliedDmSettings = (mods, states);
        foreach (var group in mods.Settings)
        {
            if (!states.TryGetValue(group.ModId, out var state) || ReferenceEquals(state, old?.GetValueOrDefault(group.ModId))) continue;
            RestoreDmSettings(group, state);
        }
    }

    /// <summary>Applies one mod's authority snapshot on the game thread, including its setting change callbacks.</summary>
    static void RestoreDmSettings(ModSettingsGroup group, DmSettingsState state)
    {
        foreach (var setting in group.Settings)
        {
            if (setting.ClientLocal || !state.Values.TryGetValue(setting.Key, out var value)) continue;
            try
            {
                if (!setting.Restore(value)) Console.Error.WriteLine($"{group.ModId} rejected remote setting {setting.Key}.");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{group.ModId} setting {setting.Key}: {error}");
                Content.CodeModFaults.Tell(group.ModId, error);
            }
        }
    }

    /// <summary>
    /// The log line naming how many code mods start.
    /// </summary>
    static void LogEnabled(int count) =>
        Console.WriteLine($"mods      {count} code mod(s) enabled; Harmony {ModHost.HarmonyVersion}, code-mod API {ModApi.Version}");

    /// <summary>
    /// What the mods are loaded or initialized with: the data, the population, the running world and the player's saved settings.
    /// </summary>
    ModHostOptions Options(IReadOnlyList<Content.ModInfo> enabled, Data.GameDatabase db, PopulationData data,
        IReadOnlyList<Content.ModInfo>? disabled = null)
    {
        bool online = host.OnlineConnection is not null || host.GameOptions.Connect is not null;
        var profile = online ? ServerModProfile.FromEnvironment() : null;
        var allowed = online
            ? CodePermissions(profile)
            : enabled.Select(mod => mod.Name).ToHashSet(StringComparer.Ordinal);
        var settings = profile?.ModSettings ?? host.Config.ModSettings;
        return new ModHostOptions(enabled, allowed, db, data, () => (host.Session as WorldSession)?.World,
            id => settings.TryGetValue(id, out var saved) ? saved : null, RunningVersion(), disabled,
            Enqueue: SubmitModCommand, Tick: () => host.Session?.CommandTick ?? 0,
            PostSound: PostLocalModSound)
        {
            IsClientHost = true,
            ClientSettings = profile is null ? null : SavedSettings,
        };
    }

    /// <summary>
    /// A remote interface mod's audio stays on this client; shared world sounds are produced by the authority.
    /// </summary>
    void PostLocalModSound(SoundEvent sound)
    {
        if (host.Session is { IsRemote: true }) host.Sound?.Characters.PostLocalModSound(sound);
    }

    /// <summary>
    /// Local play uses the enabled code mods; online play uses the permissions the launcher passed for the session.
    /// </summary>
    internal static ModDataPhase CreateDataPhase(Content.GameInstall install, bool online = false) =>
        new(install, online ? CodePermissions(ServerModProfile.FromEnvironment()) : null, RunningVersion());

    /// <summary>
    /// An online session without a launcher profile has granted no code permissions.
    /// </summary>
    static HashSet<string> CodePermissions(ServerModProfile? profile) =>
        (profile?.TrustedCodeMods ?? []).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// A permitted client mod failing to start cannot silently change an admitted session's behavior.
    /// </summary>
    void CheckRemoteMods(ModHost mods, IReadOnlySet<string> allowed)
    {
        if (host.OnlineConnection is not null && mods.Refused.Keys.Any(allowed.Contains))
            throw new InvalidDataException("A trusted client code mod could not initialize; reconnect after correcting its failure.");
    }

    /// <summary>Routes mod commands through the session's authority boundary.</summary>
    void SubmitModCommand(SimCommand command)
    {
        if (host.Session is null) Console.Error.WriteLine($"mod       no session yet: dropped {command.GetType().Name}");
        else host.Session.Submit(command);
    }

    /// <summary>
    /// The player's saved settings of a mod by its id, or null.
    /// </summary>
    IReadOnlyDictionary<string, string>? SavedSettings(string id) => host.Config.ModSettings.TryGetValue(id, out var saved) ? saved : null;

    /// <summary>
    /// The mods' interface extensions and their load notices, for a new interface.
    /// </summary>
    internal void ConnectModUi(PlayerInterface ui)
    {
        foreach (var notice in _builtInNotices) ui.Notice(notice);
        Lua?.AttachUi(ui);
        if (Mods is null) return;
        Mods.RegisterUi((extension, folder, texts) => ui.RegisterUiExtension(extension, folder, texts));
        if (ui.HudComposer is { } composer) Mods.RegisterMeitouUi(composer.ModHost);
        Mods.AttachInterface(new Game.Ui.PlayerModInterface(ui));
        if (!Mods.Objects.IsEmpty) ui.ModObjects = Mods.Objects;
        if (Mods.ArrangesFactionList) ui.FactionWindow.ArrangeList = Mods.ArrangeFactionList;
        if (Mods.JobTypeTexts.Count > 0) ui.OrdersPanel.JobTypeTexts = Mods.JobTypeTexts;
        if (Mods.JobTypeLabels.Count > 0) ui.OrdersPanel.JobTypeLabels = Mods.JobTypeLabels;
        foreach (var notice in Mods.Notices) ui.Notice(notice, true);
    }

    /// <summary>
    /// Runs the mod callbacks and updates their effects together in the headless loop.
    /// </summary>
    internal void UpdateModsFrame()
    {
        UpdateModCallbacks();
        UpdateModVisuals();
    }

    /// <summary>
    /// Delivers hits and frame callbacks, writes pending settings and reports mod faults.
    /// </summary>
    internal void UpdateModCallbacks()
    {
        UpdateModHits();
        UpdateModFrames();
        WriteModSettings();
        UpdateModFaults();
    }

    /// <summary>
    /// Updates the mods' projectiles, effects, trails and glows for the frame.
    /// </summary>
    internal void UpdateModVisuals()
    {
        UpdateModProjectiles();
        UpdateModEffects();
        UpdateModTrails();
        UpdateModGlows();
    }

    /// <summary>
    /// Once a frame: the combat hits the world published since the last frame to the mods' feeds (docs/modding.md "Hit feed"). A new
    /// world gets a new queue, so the old world's hits never reach it.
    /// </summary>
    void UpdateModHits()
    {
        bool wantsCode = Mods is { WantsCombatHits: true };
        bool wantsLua = Lua is { HasRunningMods: true };
        if (!wantsCode && !wantsLua) return;
        if (host.Session is not WorldSession local) return;
        var world = local.World;
        if (!ReferenceEquals(_hitsFor, world))
        {
            _hitsFor = world;
            _hitFeed = new();
            world.CombatHitFeed = _hitFeed;
            return;
        }
        _frameHits.Clear();
        while (_hitFeed.TryDequeue(out var hit)) _frameHits.Add(hit);
        if (wantsCode) Mods!.DeliverCombatHits(_frameHits);
        if (wantsLua) Lua!.RecordCombatHits(world, _frameHits);
    }

    /// <summary>
    /// Once a frame, after the hits: the bolts' changes between the shown snapshots to the mods' projectile feeds (docs/modding.md "Projectile
    /// feed"). Nothing without a feed; a new world is taken as it is, telling nothing of its bolts already there.
    /// </summary>
    void UpdateModProjectiles()
    {
        if (Mods is not { WantsProjectiles: true }) return;
        if (host.Session is not { HasWorldView: true } session)
        {
            _bolts.Reset([]);
            _boltsAt = (null, long.MinValue);
            _boltsEpoch = 0;
            return;
        }

        var snapshot = session.CurrentSnapshot;
        var world = session.WorldIdentity;
        ulong epoch = session is RemotePlayerSession remote ? remote.PresentationEpoch : 0;
        if (!ReferenceEquals(_boltsAt.World, world) || _boltsEpoch != epoch)
        {
            _bolts.Reset(snapshot.Projectiles);
            _boltsAt = (world, snapshot.Tick);
            _boltsEpoch = epoch;
            return;
        }
        if (snapshot.Tick == _boltsAt.Tick) return;

        _boltsAt.Tick = snapshot.Tick;
        _frameBolts.Clear();
        _bolts.Look(snapshot.Projectiles, _frameBolts);
        Mods.DeliverProjectiles(_frameBolts);
    }

    /// <summary>
    /// Once a frame, after the hits: the mods' queued effects start and the playing ones follow their characters (docs/modding.md "Visual
    /// effects"). Shared requests also play without client code mods; a new world drops the old world's effects.
    /// </summary>
    void UpdateModEffects()
    {
        if (host.Session is not { HasWorldView: true })
        {
            _authorityVisuals?.Suspend();
            return;
        }

        _effectPlayer ??= new ModEffectPlayer(host);
        _authorityVisuals ??= new AuthorityModVisualPlayer(host, _effectPlayer);
        _authorityVisuals.UpdateEffects();
        if (Mods is null) return;

        var effects = Mods.Effects;
        effects.Resolve ??= _effectPlayer.Resolve;
        effects.Exists ??= _effectPlayer.Exists;
        effects.Locate ??= _effectPlayer.Place;
        var world = host.Session?.WorldIdentity;
        if (!ReferenceEquals(_effectsFor, world))
        {
            _effectsFor = world;
            effects.Clear();
        }
        if (!effects.Idle) _effectPlayer.Advance(effects);
    }

    /// <summary>
    /// Once a frame, after the effects: the mods' trails sample their anchors by the particles' frame clock and hand their quads to the particles
    /// (docs/modding.md "Trails"). Shared trails also render without client code mods; a new world drops the old world's trails.
    /// </summary>
    void UpdateModTrails()
    {
        if (host.Gpu?.Particles is not { } particles) return;
        particles.Ribbons.Clear();
        if (host.Session is not { HasWorldView: true }) return;

        _effectPlayer ??= new ModEffectPlayer(host);
        _authorityVisuals ??= new AuthorityModVisualPlayer(host, _effectPlayer);
        _authorityVisuals.UpdateTrails(particles.LastStep, particles.Ribbons);
        if (Mods is null) return;

        var trails = Mods.Trails;
        var world = host.Session.WorldIdentity;
        if (!ReferenceEquals(_trailsFor, world))
        {
            _trailsFor = world;
            trails.Clear();
        }
        trails.Advance(particles.LastStep, _effectPlayer, _frameTrails);
        particles.Ribbons.AddRange(_frameTrails);
    }

    /// <summary>
    /// Updates shared controls before the common audio loop's guards, without starting or depending on visuals.
    /// </summary>
    internal void UpdateModAudio() => _authorityAudio.Update(Mods?.AudioModulations);

    /// <summary>
    /// Once a frame: ages the mods' glows by the game clock (pause and game speed hold and hasten them) and hands them to the character
    /// renderer by draw key (docs/modding.md "Glow"). Shared requests do not require client code mods; a new world drops local glows.
    /// </summary>
    void UpdateModGlows()
    {
        if (host.Gpu?.Characters is { } crowd) crowd.Glows.Clear();
        host.Gpu?.ThroughKeys.Clear();
        if (host.Session?.CurrentSnapshot.ModVisuals is { Glows.Length: > 0 })
        {
            _effectPlayer ??= new ModEffectPlayer(host);
            _authorityVisuals ??= new AuthorityModVisualPlayer(host, _effectPlayer);
            _authorityVisuals.ShowGlows();
        }
        if (Mods is null) return;

        var glows = Mods.Glows;
        var world = host.Session?.WorldIdentity;
        double now = host.Session?.PresentationSeconds ?? 0;
        if (!ReferenceEquals(_glowsFor.World, world))
        {
            _glowsFor = (world, now);
            glows.Clear();
        }
        glows.Advance((float)Math.Clamp(now - _glowsFor.Seconds, 0, 1));
        _glowsFor.Seconds = now;
        ShowGlows(glows);
    }

    /// <summary>
    /// Puts this frame's glows into the character renderer's table (left empty when none glow).
    /// </summary>
    void ShowGlows(ModGlows glows)
    {
        if (host.Gpu?.Characters is not { } crowd) return;

        if (glows.Count == 0) return;

        glows.Current(_frameGlows);
        foreach (var (target, glow) in _frameGlows)
        {
            long key = host.Characters.DrawKey(target.On);
            crowd.SetGlow(key, target, glow.Colour, glow.Strength, glow.Mode);
            if (glow.ThroughWalls) host.Gpu.ThroughKeys.Add((key, new Vector4(glow.Colour, Math.Clamp(glow.Strength, 0, 1))));
        }
    }

    /// <summary>
    /// Once a frame: a notice for each mod system the world stopped after a fault (docs/modding.md "Tick systems") and one for each mod that
    /// failed anywhere as built for another version of the game (<see cref="Content.CodeModFaults.Tell"/>).
    /// </summary>
    void UpdateModFaults()
    {
        if (Mods is null) return;

        while (Content.CodeModFaults.TryTakeNotice(out var outdated)) Notice(outdated);
        if (host.Session is not WorldSession local) return;
        var world = local.World;

        while (world.TryTakeModFaultNotice(out var notice)) Notice(notice);
    }

    /// <summary>
    /// This build's nearest game tag (<c>v*</c>, Meitou.Game.csproj) as a version for <c>gameVersion</c> ranges; null for a build without one (no git
    /// history), which passes every range.
    /// </summary>
    internal static Content.CodeModVersion? RunningVersion() =>
        ModHost.RunningVersion();

    /// <summary>
    /// The code mods running (none without code mods), tagged with this build's version.
    /// </summary>
    Content.CodeModEnvironment CurrentModEnvironment() => Mods?.Environment(BuildVersion.Tag) ?? new(BuildVersion.Tag, []);

    /// <summary>
    /// The save data of the world's mod systems and the code mods running (<c>meitou-mods/environment.json</c>) into the save being captured; between
    /// ticks. A game without code mods writes the environment only over a save that had one, so it then records that none run.
    /// </summary>
    internal void CaptureModData(World world, Data.Save.SaveGame game)
    {
        Mods?.CaptureSaveData(world, game.ModData);
        if (Mods is not null || game.ModEnvironment is not null || host.Saves.LoadedSave?.Source.ModEnvironment is not null)
            game.ModEnvironment = CurrentModEnvironment().ToJson();
    }

    /// <summary>
    /// After a load: what changed in the code mods since the save was made, as notices (docs/modding-dependencies.md "Saves"). Never refuses and
    /// never throws: it runs after the world is replaced, so a fault here would cut the rest of the load short.
    /// </summary>
    internal void NoticeModChanges(Data.Save.SaveGame save)
    {
        try
        {
            NoticeModChangesSince(save);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"mods      the save's code-mod record was not compared: {e}");
        }
    }

    /// <summary>
    /// Compares the save's code-mod record with the mods running now and notices each change.
    /// </summary>
    void NoticeModChangesSince(Data.Save.SaveGame save)
    {
        if (save.ModEnvironment is not { } bytes) return;
        if (Content.CodeModEnvironment.TryRead(bytes) is not { } saved)
        {
            Console.Error.WriteLine("mods      the save's code-mod record could not be read; not compared");
            return;
        }
        foreach (var line in BuiltInMods.WithoutCovered(saved).ChangesTo(CurrentModEnvironment()))
        {
            Console.WriteLine($"mods      save: {line}");
            host.Player.Notice(line, true);
        }
    }

    /// <summary>
    /// Once a frame, after the hits: the mods' per-frame callbacks get what the host shows (docs/modding.md "Frame") and the frame's meshes are
    /// drawn (the formation drag's figures, the mods'). Nothing over the title (no world shown). The built-in KenshiLua mods (<see cref="Lua"/>)
    /// step first, whether or not code mods want frames.
    /// </summary>
    void UpdateModFrames()
    {
        if (host.Player is null || host.Player.TitleOpen || host.Session is not { HasWorldView: true }) return;

        if (host.Session is WorldSession) Lua?.UpdateFrame(host);

        var meshes = Mods?.Meshes ?? (_meshes ??= new());
        if (meshes is GameModMeshHost gameMeshes) gameMeshes.Host ??= host;
        host.Player.Formations.Draw(meshes);
        Mods?.Outlines.BeginFrame();
        if (Mods is { WantsFrames: true } mods)
        {
            if (mods.Navigation is GameModNavigationHost navigation) navigation.Host ??= host;
            (_frame ??= new ModFrame(new GameModFrameHost(host))).Advance();
            mods.DeliverFrame(_frame);
        }

        meshes.EndFrame();
    }

    /// <summary>
    /// The engine's own frame meshes (the formation drag's figures) without code mods; with them, the mods' host draws them too, so one host keeps
    /// the frame's moving meshes.
    /// </summary>
    GameModMeshHost? _meshes;

    /// <summary>
    /// The frame the mods read, made with the first callback (its reads are live).
    /// </summary>
    ModFrame? _frame;

    /// <summary>
    /// The objects the mods' frame callbacks outlined (docs/modding.md "Object outlines"), appended to <paramref name="into"/>: what the host's
    /// outline step adds to the building outline.
    /// </summary>
    internal void AppendModOutlines(List<(string Key, float Floor, System.Numerics.Vector4 Colour)> into) => Mods?.Outlines.AppendTo(into);

    /// <summary>
    /// A save folder was written: its full path to the mods' save-written listeners (docs/modding.md "Persistence"); on the host's thread.
    /// </summary>
    internal void TellSaveWritten(string folder) => Mods?.TellSaveWritten(Path.GetFullPath(folder));

    /// <summary>
    /// The save's mod data into the systems of the world just loaded from it; between ticks, before the first.
    /// </summary>
    internal void RestoreModData(World world, Data.Save.SaveGame save) => Mods?.RestoreSaveData(world, save.ModData);

    /// <summary>
    /// The squads of the world just loaded that a code mod made autonomous or kept out of the faction size count, when that mod is not running now
    /// (not installed, refused or failed to start), go back to the player (<see cref="Simulation.Ai.SquadAutonomy.DropUnowned"/>) and count again
    /// (<see cref="Simulation.Factions.SquadManagement.DropUnownedUncounted"/>), and lose the shops, purses, sleep and squad AI options it
    /// gave them, each with a notice; the NPC platoons it held in its name move on their own again
    /// (<see cref="Simulation.Population.PopulationSystem.DropUnownedHolds"/>) and the player towns it let guest residents into house none again
    /// (<see cref="Simulation.Population.PopulationSystem.DropUnownedGuestResidents"/>), a log line each; between ticks, before the first.
    /// </summary>
    internal void DropUnownedAutonomy(World world)
    {
        var running = (Mods?.Mods ?? [])
            .Select(m => m.Manifest.Id)
            .ToHashSet(StringComparer.Ordinal);
        int dropped = Simulation.Ai.SquadAutonomy.DropUnowned(world, running.Contains);
        if (dropped > 0) Notice($"{dropped} squad(s) run by a mod that is not loaded are yours again.");

        int counted = Simulation.Factions.SquadManagement.DropUnownedUncounted(world, running.Contains);
        if (counted > 0) Notice($"{counted} squad(s) a mod that is not loaded kept out of your faction size count are counted again.");

        int shops = Simulation.Trading.TradeSystem.DropUnownedShops(world, running.Contains, out int grounded);
        if (shops > 0) Notice(ShopsClosed(shops, grounded));

        int purses = Simulation.Factions.SquadManagement.DropUnownedPurses(world, running.Contains);
        if (purses > 0) Notice($"{purses} squad purse(s) of a mod that is not loaded went into your money.");

        int woken = Simulation.Factions.SquadManagement.DropUnownedDormant(world, running.Contains);
        if (woken > 0) Notice($"{woken} squad(s) a mod that is not loaded put to sleep are awake again.");

        int options = Simulation.Factions.SquadManagement.DropUnownedOptions(world, running.Contains);
        if (options > 0)
        {
            Notice(Meitou.Localisation.Loc.Tr(
                "{1} squad(s) given their own squad AI options by a mod that is not loaded follow yours again.", options));
        }

        // NPC platoons a missing mod held go back to the population; the player sees no change, so the log only.
        int released = Simulation.Population.PopulationSystem.DropUnownedHolds(world, running.Contains);
        if (released > 0)
            Console.WriteLine($"mods      {released} platoon(s) a mod that is not loaded held move on their own again.");

        // Player towns a missing mod let other factions' residents into house none again, as the game's own.
        int towns = Simulation.Population.PopulationSystem.DropUnownedGuestResidents(world, running.Contains);
        if (towns > 0)
            Console.WriteLine($"mods      {towns} town(s) a mod that is not loaded let guest residents into make none again.");
    }

    /// <summary>
    /// The notice for the shops closed at a load: their goods went to the squads' members, and what did not fit onto the ground.
    /// </summary>
    static string ShopsClosed(int shops, int dropped) => dropped == 0
        ? $"{shops} shop(s) a mod that is not loaded gave your squads are closed; their goods went to the squads' members."
        : $"{shops} shop(s) a mod that is not loaded gave your squads are closed; their goods went to the squads' members where they fit, "
            + $"and {dropped} stack(s) lie on the ground by the squads.";

    /// <summary>
    /// Shows a line about the mods to the player and in the console.
    /// </summary>
    void Notice(string line)
    {
        Console.WriteLine($"mods      {line}");
        host.Player.Notice(line, true);
    }

    /// <summary>
    /// The mods' key actions, in load order (none without code mods), for the bindings (<see cref="GameBoot.UseSavedBindings"/>).
    /// </summary>
    internal IReadOnlyList<Game.Host.Input.ModKeyAction> KeyActions => Mods?.KeyActions ?? [];

    /// <summary>
    /// Once a control tick on the host's thread: each mod key action's held state, and its press for each one pressed this tick (docs/modding.md
    /// "Key actions"), with the snapshot on screen, the selection and the command queue; none over the title or a loading cover.
    /// </summary>
    internal void PressKeyActions(Game.Host.Input.ActionState actions)
    {
        var keyActions = KeyActions;
        if (keyActions.Count == 0) return;

        bool playing = host.Player is { TitleOpen: false } && !host.Transitions.Covered;
        Game.Host.Input.ModKeyContext? context = null;
        foreach (var action in keyActions)
        {
            action.Held = playing && actions.Held(action.Action);
            if (!playing || !actions.Pressed(action.Action)) continue;

            context ??= KeyContext();
            bool wasFaulted = action.Faulted;
            if (context.Frame is { } frame) frame.CurrentMod = action.Owner;
            try
            {
                action.Press(context);
            }
            finally
            {
                if (context.Frame is { } done) done.CurrentMod = null;
            }
            if (!wasFaulted && action.Faulted)
            {
                host.Interiors.ReleaseMod(action.Owner);
                Mods?.DropGraphics(action.Owner);
            }
        }
    }

    /// <summary>
    /// A key action press's context: the snapshot on screen, the selection, the tick, the command queue and the modifiers held now.
    /// </summary>
    Game.Host.Input.ModKeyContext KeyContext()
    {
        var input = host.Session.Input;
        bool Held(Game.Host.Input.Key left, Game.Host.Input.Key right) => input.IsHeld(left) || input.IsHeld(right);

        return new Game.Host.Input.ModKeyContext(host.Session.CurrentSnapshot, host.Player.SelectedIds(), host.Session.CommandTick,
            host.Player.Say)
        {
            Frame = _frame ??= new ModFrame(new GameModFrameHost(host)),
            Ctrl = Held(Game.Host.Input.Key.LeftControl, Game.Host.Input.Key.RightControl),
            Shift = Held(Game.Host.Input.Key.LeftShift, Game.Host.Input.Key.RightShift),
            Alt = Held(Game.Host.Input.Key.LeftAlt, Game.Host.Input.Key.RightAlt),
        };
    }

    /// <summary>
    /// The debug menu rows the mods registered, after the game's own.
    /// </summary>
    internal IReadOnlyList<ModDebugCommand> ModDebugRows => Mods?.DebugCommands ?? [];

    /// <summary>
    /// The dev console commands the mods registered.
    /// </summary>
    internal IReadOnlyList<ModConsoleCommand> ModConsoleCommands => Mods?.ConsoleCommands ?? [];

    /// <summary>
    /// A mod's console command: its handler with the words, the selection, the camera target and the snapshot; its return is printed, a throw shows
    /// as an error line.
    /// </summary>
    internal void ModConsoleRun(ModConsoleCommand command, IReadOnlyList<string> words, Game.DevTools.DevConsole console)
    {
        var snapshot = host.Session.CurrentSnapshot;
        var selected = snapshot.Characters.Where(c => c.Selected).Select(c => c.Id).ToArray();
        var context = new ConsoleCommandContext(words, selected, host.Session.Camera.Current.Target, snapshot, host.Session.CommandTick,
            SubmitModCommand);
        try
        {
            if (command.Run(context) is { Length: > 0 } text) console.Print(text);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"mod       {command.Owner}: console command '{command.Name}' failed: {e}");
            Content.CodeModFaults.Tell(command.Owner, e);
            console.Error($"{command.Owner}: {e.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// The debug menu's rows: the game's labels, then the mods'.
    /// </summary>
    internal int DebugRowCount => DebugMenu.DebugLabels.Length + ModDebugRows.Count;

    /// <summary>
    /// A debug menu row's label: the game's, or the mod's command with its owner in brackets.
    /// </summary>
    internal string DebugLabel(int row)
    {
        if (row < DebugMenu.DebugLabels.Length) return DebugMenu.DebugLabels[row];
        var command = ModDebugRows[row - DebugMenu.DebugLabels.Length];
        return $"{command.Label} [{command.Owner}]";
    }

    /// <summary>
    /// Grows the debug menu's typed fields to one per row.
    /// </summary>
    internal void EnsureDebugFields()
    {
        while (host.DebugMenu.DebugFields.Count < DebugRowCount) host.DebugMenu.DebugFields.Add("");
    }

    /// <summary>
    /// A mod's debug row: its handler with the field, the selection and the camera target; a throw shows as the status line.
    /// </summary>
    internal string ModDebugApply(int row, string field, CharacterId[] selected, Vector3 here, long tick)
    {
        var command = ModDebugRows[row];
        var context = new DebugCommandContext(field, selected, here, tick, SubmitModCommand);
        try
        {
            return command.Run(context) ?? "";
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"mod       {command.Owner}: debug command '{command.Label}' failed: {e}");
            Content.CodeModFaults.Tell(command.Owner, e);
            return $"{command.Owner}: {e.GetBaseException().Message}";
        }
    }
}
