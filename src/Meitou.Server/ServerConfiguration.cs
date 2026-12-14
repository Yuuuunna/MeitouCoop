using Meitou.Simulation.Bodies;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation.Items;
using Meitou.Modding;
using System.Globalization;
using Meitou.Content;
using Meitou.Simulation;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meitou.Server;
public sealed record ServerConfiguration
{
    const long BytesPerGiB = 1L << 30;

    public int Version { get; init; } = 1;
    public string BindAddress { get; init; } = "127.0.0.1";
    public string AdvertisedHost { get; init; } = "localhost";
    public int Port { get; init; } = 27800;
    public int MaximumPlayers { get; init; } = 32;
    public bool AllowDeviceRegistration { get; init; } = true;

    /// <summary>Per-player QUIC traffic threshold for automatic bandwidth diagnostics, or zero to disable the trigger.</summary>
    public decimal BandwidthDiagnosticThresholdKiBPerSecond { get; init; } = ServerBandwidthDiagnostics.DefaultThresholdKiBPerSecond;

    /// <summary>Continuous performance recording, independent of ten-second connection logs.</summary>
    public PerformanceSettings Performance { get; init; } = new();

    /// <summary>
    /// Explicit launcher registration; an unset value preserves the old configuration's registration intent.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AllowAccountRegistration { get; init; }

    /// <summary>
    /// Allows logged-in players to claim profiles not yet bound to a password account in the active world.
    /// </summary>
    public bool AllowLegacyClaims { get; init; } = true;
    public string DataDirectory { get; init; } = "server-data";

    /// <summary>
    /// Active checkpoint directory, relative to DataDirectory unless absolute. Does not move accounts or the server identity.
    /// </summary>
    public string WorldDirectory { get; init; } = "world";

    /// <summary>
    /// Size target for managed world checkpoints in GiB, or zero to disable pruning.
    /// </summary>
    public decimal MaxCheckpointSizeGiB { get; init; } = 2;

    /// <summary>
    /// Converts the validated checkpoint size target to bytes.
    /// </summary>
    internal long MaxCheckpointBytes => (long)(MaxCheckpointSizeGiB * BytesPerGiB);

    /// <summary>
    /// Uses the configured world path for both catalogue queries and server startup.
    /// </summary>
    internal Meitou.Runtime.CheckpointStore OpenCheckpointStore() => new(Path.GetFullPath(WorldDirectory, DataDirectory), MaxCheckpointBytes);

    public ulong WorldSeed { get; init; } = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
    public string DefaultStart { get; init; } = "Wanderer";
    public int CharacterLimit { get; init; } = 30;
    public bool PauseWhenEmpty { get; init; } = true;
    public GameplayRules Gameplay { get; init; } = new()
    {
        AutoSaveSeconds = 300
    };

    // Legacy server.json key; normalized into Gameplay.AutoSaveSeconds on load.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SaveIntervalSeconds { get; init; }
    public string[] GameplayAssets { get; init; } = [];
    public string? ModsCfg { get; init; }
    /// <summary>
    /// Offers a startup snapshot of enabled mod folders to launchers over the existing encrypted TCP bootstrap port.
    /// </summary>
    public bool ShareMods { get; init; } = true;

    /// <summary>
    /// Enabled code mods allowed to run on the server. An entry of <c>*</c> allows all enabled code mods.
    /// </summary>
    public string[] TrustedCodeMods { get; init; } = ["*"];
    public Dictionary<string, Dictionary<string, string>> ModSettings { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Server account IDs allowed to edit server-side code mod settings; maintained by the operator's dm commands.</summary>
    public Guid[] DmAccounts { get; init; } = [];
    /// <summary>
    /// Mods whose former XP multiplier has already been adopted into the server's public gameplay rules.
    /// </summary>
    public string[] AdoptedMods { get; init; } = [];

    public int SimulationThreads { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    public IReadOnlyDictionary<string, string> Rules(GameplayRules? effective = null)
    {
        var rules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["experimental"] = "1",
            ["default-start"] = DefaultStart,
            ["character-limit"] = CharacterLimit.ToString(CultureInfo.InvariantCulture),
            ["world-seed"] = WorldSeed.ToString(CultureInfo.InvariantCulture),
            ["pause-when-empty"] = PauseWhenEmpty ? "true" : "false",
        };
        foreach (var setting in JsonSerializer.SerializeToElement(effective ?? Gameplay).EnumerateObject())
            rules.Add("gameplay/" + setting.Name, setting.Value.GetRawText());
        return rules;
    }

    /// <summary>
    /// The same validation applies to file loads and DM submissions.
    /// </summary>
    internal static bool ValidGameplay(GameplayRules? rules)
    {
        static bool Range(float value, float min, float max) => float.IsFinite(value) && value >= min && value <= max;
        return rules is not null && rules.ValidSpeeds() && (rules.MaxFactionSize is null or >= BuiltInModSettings.MinSquadLimit and <= BuiltInModSettings.MaxSquadLimit)
            && (rules.MaxSquadSize is null or >= BuiltInModSettings.MinSquadLimit and <= BuiltInModSettings.MaxSquadLimit) && (rules.MaxSquads is null or >= BuiltInModSettings.MinSquadLimit and <= BuiltInModSettings.MaxSquadLimit)
            && Enum.IsDefined(rules.Dismemberment) && (rules.AttackSlots is null or >= 1 and <= 5) && rules.HarpoonLimit is >= 10 and <= 10000 && rules.TownAttacks is >= 0 and <= 5 && rules.GroundItemLimit is >= 1 and <= Meitou.Simulation.Items.GroundItems.MaxLimit && (rules.AutoSaveSeconds == 0 || rules.AutoSaveSeconds is >= 10 and <= 86400) && Range(rules.SquadSize, .5f, 3) && Range(rules.Population, .5f, 4) && Range(rules.RaidSize, .25f, 4) && Range(rules.RaidFrequency, .25f, 3) && Range(rules.GlobalDamageMultiplier, .5f, 4) && Range(rules.HungerTime, .25f, 8) && Range(rules.ChanceOfDeath, .5f, 4) && Range(rules.ProductionSpeed, .5f, 2) && Range(rules.ResearchSpeed, .5f, 2) && Range(rules.BuildingSpeed, .5f, 2) && Range(rules.NestsMultiplier, .5f, 4)
            && Range(rules.SquadXp, BuiltInModSettings.MinXpRate, BuiltInModSettings.MaxXpRate)
            && rules.SquadSkillXp is { } skillRates && (skillRates.Length == 0 || skillRates.Length == StatsInfo.Count)
            && skillRates.All(value => Range(value, XpSkills.Follows, BuiltInModSettings.MaxXpRate))
            && Range(rules.OthersXp, BuiltInModSettings.MinXpRate, BuiltInModSettings.MaxXpRate);
    }

    /// <summary>
    /// Adopts enabled legacy XP, squad capacity and gameplay mods once before publishing compatibility rules, without executing a mod DLL.
    /// Subsequent starts keep the administrator's configured rates.
    /// </summary>
    public ServerConfiguration AdoptBuiltIns(GameInstall install, string path)
    {
        var settings = new BuiltInModSettings
        {
            SquadXp = Gameplay.SquadXp,
            SquadSkillXp = XpSkills.Saved(Gameplay.SquadSkillXp),
            FixAnimalMoves = Gameplay.AnimalMovesFix,
            MaxFactionSize = Gameplay.MaxFactionSize,
            MaxSquadSize = Gameplay.MaxSquadSize,
            MaxSquads = Gameplay.MaxSquads,
            AdoptedMods = [.. AdoptedMods],
            ModSettings = ModSettings
        };
        if (BuiltInMods.Adopt(settings, install).Count == 0) return this;

        var updated = this with
        {
            Gameplay = Gameplay with
            {
                SquadXp = settings.SquadXp,
                SquadSkillXp = XpSkills.Rates(settings.SquadSkillXp),
                AnimalMovesFix = settings.FixAnimalMoves,
                MaxFactionSize = settings.MaxFactionSize,
                MaxSquadSize = settings.MaxSquadSize,
                MaxSquads = settings.MaxSquads
            },
            AdoptedMods = [.. settings.AdoptedMods]
        };
        string target = Path.GetFullPath(path);
        string temporary = target + ".adopt-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(updated, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return updated;
    }

    public static ServerConfiguration Load(string path) => Load(path, createIfMissing: true);

    /// <summary>
    /// Loads the selected configuration, creating defaults only for callers that allow it.
    /// </summary>
    internal static ServerConfiguration Load(string path, bool createIfMissing)
    {
        path = Path.GetFullPath(path);
        var json = new JsonSerializerOptions
        {
            WriteIndented = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        if (createIfMissing && !File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new ServerConfiguration(), json));
        }

        var config = JsonSerializer.Deserialize<ServerConfiguration>(File.ReadAllBytes(path), json) ?? throw new InvalidDataException("Missing server configuration.");
        if (config.Version != 1 || !IPAddress.TryParse(config.BindAddress, out _) || string.IsNullOrWhiteSpace(config.AdvertisedHost) || config.Port is < 1 or > 65535 || config.MaximumPlayers is < 1 or > 1024 || string.IsNullOrWhiteSpace(config.DataDirectory) || string.IsNullOrWhiteSpace(config.DefaultStart) || config.CharacterLimit is < 1 or > 1024 || !ValidGameplay(config.Gameplay) || config.SaveIntervalSeconds is < 0 or > 86400 || config.SaveIntervalSeconds is> 0 and < 10 || config.SimulationThreads is < 1 or > 64 || config.GameplayAssets is null || config.TrustedCodeMods is null || config.ModSettings is null || config.AdoptedMods is null || config.AdoptedMods.Any(string.IsNullOrWhiteSpace) || config.ModsCfg is not null && string.IsNullOrWhiteSpace(config.ModsCfg) || config.TrustedCodeMods.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." || name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':')) || config.TrustedCodeMods.Distinct(StringComparer.Ordinal).Count() != config.TrustedCodeMods.Length || config.ModSettings.Any(p => !CodeModManifest.IsValidId(p.Key) || p.Value is null || p.Value.Any(setting => string.IsNullOrWhiteSpace(setting.Key) || setting.Key.Length > 256 || setting.Key.Any(char.IsControl) || setting.Value is null)) || config.GameplayAssets.Any(asset => string.IsNullOrWhiteSpace(asset) || asset.Length > 1024 || Path.IsPathRooted(asset) || asset.Any(c => char.IsControl(c) || c == ':') || asset.Replace('\\', '/').Split('/').Any(part => part is "" or "." or "..")))
            throw new InvalidDataException("Invalid server configuration.");

        ArgumentNullException.ThrowIfNull(config.Performance);
        config.Performance.Validate();
        if (config.BandwidthDiagnosticThresholdKiBPerSecond < 0)
            throw new InvalidDataException("BandwidthDiagnosticThresholdKiBPerSecond must be zero or positive.");
        if (config.DmAccounts is null || config.DmAccounts.Contains(Guid.Empty) || config.DmAccounts.Distinct().Count() != config.DmAccounts.Length)
            throw new InvalidDataException("Invalid DM account list.");
        if (string.IsNullOrWhiteSpace(config.WorldDirectory)) throw new InvalidDataException("WorldDirectory must name a checkpoint directory.");
        if (config.MaxCheckpointSizeGiB is < 0 or > (long.MaxValue / BytesPerGiB) ||
            (config.MaxCheckpointSizeGiB > 0 && config.MaxCheckpointBytes == 0))
            throw new InvalidDataException("MaxCheckpointSizeGiB must be zero or represent at least one byte within the supported size range.");

        return config with
        {
            Gameplay = config.Gameplay with
            {
                AutoSaveSeconds = config.SaveIntervalSeconds ?? config.Gameplay.AutoSaveSeconds
            },
            SaveIntervalSeconds = null,
            DataDirectory = Path.GetFullPath(config.DataDirectory, Path.GetDirectoryName(path)!),
            ModsCfg = config.ModsCfg is null ? null : Path.GetFullPath(config.ModsCfg, Path.GetDirectoryName(path)!)
        };
    }
}
