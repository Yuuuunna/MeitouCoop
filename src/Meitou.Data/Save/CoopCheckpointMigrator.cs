using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;

namespace Meitou.Data.Save;

/// <summary>
/// Options controlling how a legacy MeitouCoop checkpoint is converted into an upstream FreeClans save.
/// </summary>
public sealed class CoopMigrationOptions
{
    /// <summary>
    /// Optional Coop account/display name (or <c>#&lt;playerId&gt;</c> / faction ID) promoted to the primary base-save host faction.
    /// </summary>
    public string? HostAccount { get; init; }

    /// <summary>
    /// Optional pre-bindings mapping a Coop account name, subject, <c>#&lt;playerId&gt;</c>, or clan ID to an upstream <c>key_&lt;32-hex&gt;</c> identity.
    /// </summary>
    public IReadOnlyDictionary<string, string>? AccountBindings { get; init; }
}

/// <summary>
/// Mapping from one legacy Coop player/account entry to its migrated upstream faction (<c>204-gamedata.base</c> or <c>clan_N</c>).
/// </summary>
public sealed record CoopMigratedAccount(
    ulong CoopPlayerId,
    string DisplayName,
    string? AccountProvider,
    string? AccountSubject,
    int OldFactionIndex,
    string OldFactionId,
    string TargetFactionId,
    bool IsHostFaction,
    string? BoundPlayerKey,
    int ControlledCharacters);

/// <summary>
/// Summary of one migrated FreeClans secondary faction under <c>meitou-factions/</c>.
/// </summary>
public sealed record CoopMigratedClan(
    string ClanId,
    string Name,
    string? FactionName,
    long Money,
    int SquadCount,
    int CharacterCount,
    int OutpostCount,
    int SiteCount,
    int PropertyCount,
    int RockCount,
    IReadOnlyList<string> MemberAccounts);

/// <summary>
/// Complete report returned by <see cref="CoopCheckpointMigrator.Migrate"/> and written to <c>migration-report.json</c>.
/// </summary>
public sealed record CoopMigrationReport(
    string SourceCheckpoint,
    string TargetSaveDirectory,
    DateTimeOffset MigratedUtc,
    int LegacySchemaVersion,
    string HostFactionId,
    string HostDisplayName,
    long HostMoney,
    int HostSquadCount,
    int HostCharacterCount,
    IReadOnlyList<CoopMigratedAccount> Accounts,
    IReadOnlyList<CoopMigratedClan> Clans,
    IReadOnlyList<SaveBinding> Bindings,
    IReadOnlyList<SaveTreaty> Treaties,
    int PreservedRuntimeNpcFactions);

/// <summary>
/// Losslessly converts legacy MeitouCoop checkpoints (v2 Brotli <c>snapshot.br</c>, v1 loose <c>world/</c>, <c>current.json</c> store root,
/// or raw Coop world + <c>metadata.json</c>/<c>multiplayer.json</c>, schemas 2..11) into upstream MeitouClient <c>FreeClans</c> multiplayer saves.
/// </summary>
public static partial class CoopCheckpointMigrator
{
    /// <summary>
    /// File written inside the migrated save directory recording every old Coop account to <c>clan_N</c> mapping.
    /// </summary>
    public const string MigrationReportFileName = "migration-report.json";

    const int PlayerModeFreeClans = 1;
    const string DefaultPlayerTownTemplate = "28605-gamedata.base";
    const string NoFactionId = "nofac";
    const string ClanTownKey = "meitou clan town";
    const string CampInstancePrefix = "meitou-camp:";
    const int DefaultSquadAiMask = 1 | 2 | 4 | 64 | 128; // Ditch | Sleep | Sit | Share | Feed

    [GeneratedRegex(@"^key_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlayerKeyPattern();

    [GeneratedRegex(@"^\d+-zone-?\d+\.-?\d+-INGAME$", RegexOptions.CultureInvariant)]
    private static partial Regex ConstructedSiteIdPattern();

    /// <summary>
    /// Validates whether <paramref name="identity"/> is a canonical upstream <c>key_&lt;32-lowercase-hex&gt;</c> identity string.
    /// </summary>
    public static bool IsValidPlayerKeyIdentity(string? identity) =>
        !string.IsNullOrWhiteSpace(identity) && PlayerKeyPattern().IsMatch(identity.Trim());

    /// <summary>
    /// Normalizes a <c>key_&lt;32-hex&gt;</c> or bare <c>&lt;32-hex&gt;</c> string into canonical lowercase <c>key_&lt;32-hex&gt;</c>.
    /// </summary>
    public static string NormalizePlayerKeyIdentity(string rawKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawKey);
        string trimmed = rawKey.Trim().ToLowerInvariant();
        if (trimmed.Length == 32 && trimmed.All(Uri.IsHexDigit))
            trimmed = "key_" + trimmed;

        if (!PlayerKeyPattern().IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"Invalid player key identity '{rawKey}'. Expected 'key_<32-hex>' (for example key_0123456789abcdef0123456789abcdef).",
                nameof(rawKey));
        }

        return trimmed;
    }

    /// <summary>
    /// Migrates the legacy Coop checkpoint at <paramref name="checkpointPath"/> into a complete upstream FreeClans save at <paramref name="targetSaveDirectory"/>.
    /// </summary>
    public static CoopMigrationReport Migrate(string checkpointPath, string targetSaveDirectory, CoopMigrationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSaveDirectory);
        options ??= new CoopMigrationOptions();

        var normalizedBindings = NormalizeBindings(options.AccountBindings);
        string fullTarget = Path.GetFullPath(targetSaveDirectory);
        string parent = Path.GetDirectoryName(fullTarget)
            ?? throw new ArgumentException("Target save directory must have a parent folder.", nameof(targetSaveDirectory));
        Directory.CreateDirectory(parent);

        string tempExtract = Path.Combine(parent, $".coop-src-{Guid.NewGuid():N}.tmp");
        string tempOut = Path.Combine(parent, $".coop-out-{Guid.NewGuid():N}.tmp");
        try
        {
            var (_, metadataBytes) = SaveArchive.ExtractLegacyCoopCheckpoint(checkpointPath, tempExtract);
            var doc = ParseLegacyRegistry(metadataBytes);
            var game = SaveGame.Load(tempExtract);

            var report = TransformSaveToFreeClans(
                Path.GetFullPath(checkpointPath),
                fullTarget,
                game,
                doc,
                options.HostAccount,
                normalizedBindings);

            game.UpdateDerived();
            game.Write(tempOut);
            CopyPreservedExtraFiles(tempExtract, tempOut);
            WriteMigrationReport(Path.Combine(tempOut, MigrationReportFileName), report);

            SaveArchive.CommitDirectoryAtomically(tempOut, fullTarget);
            return report;
        }
        finally
        {
            SaveArchive.TryDeleteDirectory(tempExtract);
            SaveArchive.TryDeleteDirectory(tempOut);
        }
    }

    static Dictionary<string, string> NormalizeBindings(IReadOnlyDictionary<string, string>? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return map;

        foreach (var (account, key) in raw)
        {
            if (string.IsNullOrWhiteSpace(account))
                throw new ArgumentException("Binding account name cannot be empty.");
            map[account.Trim()] = NormalizePlayerKeyIdentity(key);
        }

        return map;
    }

    static void CopyPreservedExtraFiles(string extractedWorld, string outputSave)
    {
        string screenshot = Path.Combine(extractedWorld, SaveFolder.ScreenshotName);
        string targetShot = Path.Combine(outputSave, SaveFolder.ScreenshotName);
        if (File.Exists(screenshot) && !File.Exists(targetShot))
            File.Copy(screenshot, targetShot, overwrite: false);
    }

    #region Core Transformation

    static CoopMigrationReport TransformSaveToFreeClans(
        string sourceCheckpoint,
        string targetSaveDirectory,
        SaveGame game,
        LegacyRegistryDoc doc,
        string? requestedHostAccount,
        Dictionary<string, string> requestedBindings)
    {
        var factionIdsByIndex = BuildFactionIndexMap(doc, game);
        var factionIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (idx, fid) in factionIdsByIndex)
            factionIndexById.TryAdd(fid, idx);

        string basePlayerFactionId = game.Factions.FirstOrDefault(f => f.IsPlayer && f.Id.Length > 0)?.Id ?? FactionData.PlayerId;
        int basePlayerIndex = factionIndexById.TryGetValue(basePlayerFactionId, out int bpi)
            ? bpi
            : doc.Diplomacy?.PlayerFaction ?? 0;

        var naturalClaims = ReadNaturalClaims(game.Camera.Record);

        // Identify all human player faction indices present in the Coop checkpoint.
        var humanFactions = CollectHumanFactions(doc, game, factionIndexById, basePlayerIndex);
        int hostOldIndex = SelectHostFaction(doc, humanFactions, factionIdsByIndex, basePlayerIndex, requestedHostAccount);
        string hostOldFactionId = factionIdsByIndex.GetValueOrDefault(hostOldIndex, basePlayerFactionId);

        // Map every non-host human player faction to clan_1, clan_2, ...
        var clanIdByOldIndex = new Dictionary<int, string>();
        var clanIdByOldFactionId = new Dictionary<string, string>(StringComparer.Ordinal);
        int nextClanNumber = 1;
        foreach (int factionIndex in humanFactions)
        {
            if (factionIndex == hostOldIndex) continue;
            string clanId = $"clan_{nextClanNumber.ToString(CultureInfo.InvariantCulture)}";
            nextClanNumber++;
            clanIdByOldIndex[factionIndex] = clanId;
            if (factionIdsByIndex.TryGetValue(factionIndex, out string? oldId) && oldId.Length > 0)
                clanIdByOldFactionId[oldId] = clanId;
        }

        string TargetFactionIdOfIndex(int oldIndex) =>
            oldIndex == hostOldIndex
                ? basePlayerFactionId
                : clanIdByOldIndex.TryGetValue(oldIndex, out string? cid)
                    ? cid
                    : factionIdsByIndex.GetValueOrDefault(oldIndex, basePlayerFactionId);

        string? TryMapHumanFactionStringId(string? oldId)
        {
            if (string.IsNullOrEmpty(oldId)) return null;
            if (string.Equals(oldId, hostOldFactionId, StringComparison.Ordinal)) return basePlayerFactionId;
            if (clanIdByOldFactionId.TryGetValue(oldId, out string? cid)) return cid;
            return null;
        }

        // Preserve WorldContinuity runtime NPC factions while removing Coop-only human runtime factions from the catalogue & quick.save.
        int preservedNpcFactions = PreserveWorldContinuityCatalogue(game, doc, humanFactions);
        CleanCoopCameraKeys(game.Camera.Record);

        var clans = new SaveClans { Mode = PlayerModeFreeClans };
        game.Clans = clans;

        // Build per-faction player membership lists and merged map knowledge.
        var playersByOldFaction = GroupPlayersByFaction(doc, humanFactions, hostOldIndex);
        var mapsByPlayer = doc.PlayerMaps.ToDictionary(m => m.PlayerId);
        var resourcesByFaction = doc.Resources.ToDictionary(r => r.Faction);

        // Apply primary/host faction resources, custom name, research, relations, and town discovery onto quick.save.
        string hostDisplayName = ApplyHostFactionState(
            game,
            doc,
            hostOldIndex,
            hostOldFactionId,
            basePlayerFactionId,
            factionIdsByIndex,
            clanIdByOldIndex,
            playersByOldFaction.GetValueOrDefault(hostOldIndex) ?? [],
            mapsByPlayer,
            resourcesByFaction.GetValueOrDefault(hostOldIndex),
            clans);

        int baseSquadAi = ReadCameraSquadAiMask(game.Camera.Record);
        int? baseFormation = game.Camera.Record.Bools.ContainsKey("ditch") && game.Camera.Record.Ints.TryGetValue("formation", out int fm)
            ? fm
            : null;
        bool baseBanditsLoot = !game.Camera.Record.Floats.ContainsKey("cod") || game.Camera.Record.Bools.GetValueOrDefault("bl", true);

        // Create SaveClan objects for each non-host human player faction.
        var saveClanById = new Dictionary<string, SaveClan>(StringComparer.Ordinal);
        foreach (int oldFactionIndex in humanFactions)
        {
            if (oldFactionIndex == hostOldIndex) continue;
            string clanId = clanIdByOldIndex[oldFactionIndex];
            var clanPlayers = playersByOldFaction.GetValueOrDefault(oldFactionIndex) ?? [];
            var res = resourcesByFaction.GetValueOrDefault(oldFactionIndex);
            var saveClan = BuildSaveClanMetadata(
                clanId,
                oldFactionIndex,
                doc,
                factionIdsByIndex,
                humanFactions,
                hostOldIndex,
                clanIdByOldIndex,
                clanPlayers,
                mapsByPlayer,
                res,
                baseSquadAi,
                baseBanditsLoot,
                baseFormation);
            clans.Clans.Add(saveClan);
            saveClanById[clanId] = saveClan;
        }

        // Move non-host outposts, constructed sites, purchased properties, and rock claims into their SaveClan entries,
        // and normalize host outposts, sites, properties, and rocks to basePlayerFactionId.
        var clanOutpostByHandle = new Dictionary<(int C, int I), (string ClanId, string OutpostInstance)>();
        var clanOutpostByNumber = new Dictionary<int, (string ClanId, string OutpostInstance)>();
        MigrateOutposts(game, hostOldFactionId, basePlayerFactionId, clanIdByOldFactionId, saveClanById, clanOutpostByHandle, clanOutpostByNumber);
        MigrateZoneBuildings(game, hostOldFactionId, basePlayerFactionId, clanIdByOldFactionId, saveClanById, clanOutpostByHandle);
        MigrateRocks(game.Camera.Record, naturalClaims, hostOldFactionId, basePlayerFactionId, clanIdByOldFactionId, saveClanById, clanOutpostByNumber);

        // Migrate platoons & characters (handling both dedicated faction squads and mixed-control Coop squads), slave owners, and cross-side handles.
        MigratePlatoonsAndCharacters(
            game,
            doc,
            hostOldIndex,
            hostOldFactionId,
            basePlayerFactionId,
            clanIdByOldIndex,
            clanIdByOldFactionId,
            TryMapHumanFactionStringId,
            clans);

        // Update CAMERA and SaveHeader player squad/character counts to match the host faction's remaining player platoons.
        UpdateHostHeaderCounts(game, basePlayerFactionId);

        // Populate treaties (Allied = 1 for cross-faction Coop parties and allied player factions; War = 2 for at-war player factions).
        PopulateTreaties(clans, doc, humanFactions, TargetFactionIdOfIndex);

        // Build account bindings and migration report entries.
        var migratedAccounts = BuildAccountsAndBindings(
            doc,
            humanFactions,
            hostOldIndex,
            factionIdsByIndex,
            TargetFactionIdOfIndex,
            requestedBindings,
            clans);

        if (game.LastingIds is { } ids)
        {
            var keys = migratedAccounts.Where(a => a.BoundPlayerKey is not null).ToDictionary(a => a.CoopPlayerId, a => a.BoundPlayerKey!);
            game.LastingIds = SaveLastingIds.BindCoopOwners(ids, keys);
        }

        var migratedClans = BuildClanSummaries(clans, migratedAccounts);
        int hostSquadCount = game.Platoons.Count(p => p.FactionId == basePlayerFactionId && p.IsLoaded);
        int hostCharCount = game.Platoons.Where(p => p.FactionId == basePlayerFactionId).Sum(p => p.Characters.Count);
        long hostMoney = resourcesByFaction.TryGetValue(hostOldIndex, out var hostRes) ? hostRes.Money : game.Camera.PlayerMoney;

        return new CoopMigrationReport(
            sourceCheckpoint,
            targetSaveDirectory,
            DateTimeOffset.UtcNow,
            doc.Version,
            basePlayerFactionId,
            hostDisplayName,
            hostMoney,
            hostSquadCount,
            hostCharCount,
            migratedAccounts,
            migratedClans,
            [.. clans.Bindings],
            [.. clans.Treaties],
            preservedNpcFactions);
    }

    static Dictionary<int, string> BuildFactionIndexMap(LegacyRegistryDoc doc, SaveGame game)
    {
        var map = new Dictionary<int, string>();
        if (doc.Catalogue is { Factions.Count: > 0 } cat)
        {
            for (int i = 0; i < cat.Factions.Count; i++)
                map[i] = cat.Factions[i].Id;
        }

        if (doc.Diplomacy is { Factions.Count: > 0 } dip)
        {
            for (int i = 0; i < dip.Factions.Count; i++)
                map.TryAdd(i, dip.Factions[i]);
        }

        if (map.Count == 0)
        {
            for (int i = 0; i < game.Factions.Count; i++)
                map[i] = game.Factions[i].Id;
        }

        return map;
    }

    static List<int> CollectHumanFactions(
        LegacyRegistryDoc doc,
        SaveGame game,
        IReadOnlyDictionary<string, int> factionIndexById,
        int basePlayerIndex)
    {
        var set = new SortedSet<int>();
        foreach (int f in doc.PlayerOwnedFactions)
            if (f >= 0) set.Add(f);

        foreach (var p in doc.Players)
        foreach (var m in p.Memberships)
            if (m.Faction >= 0) set.Add(m.Faction);

        foreach (var c in doc.Controls)
            if (c.Faction >= 0) set.Add(c.Faction);

        // Legacy resource snapshots include NPC factions. Only ownership, membership, control and player squads identify human factions.
        foreach (var platoon in game.Platoons)
        {
            if (!platoon.Record.Bools.GetValueOrDefault("meitou player squad")) continue;
            if (factionIndexById.TryGetValue(platoon.FactionId, out int idx) && idx >= 0)
                set.Add(idx);
        }

        if (set.Count == 0 && basePlayerIndex >= 0)
            set.Add(basePlayerIndex);

        return [.. set];
    }

    static int SelectHostFaction(
        LegacyRegistryDoc doc,
        IReadOnlyList<int> humanFactions,
        IReadOnlyDictionary<int, string> factionIdsByIndex,
        int basePlayerIndex,
        string? requestedHostAccount)
    {
        if (!string.IsNullOrWhiteSpace(requestedHostAccount))
        {
            string query = requestedHostAccount.Trim();
            foreach (var player in doc.Players)
            {
                if (!MatchesAccountQuery(player, query)) continue;
                int chosen = PrimaryFactionOfPlayer(player, doc.Controls, humanFactions, basePlayerIndex);
                if (chosen >= 0) return chosen;
            }

            foreach (int f in humanFactions)
            {
                string fid = factionIdsByIndex.GetValueOrDefault(f, "");
                string? customName = doc.Resources.FirstOrDefault(r => r.Faction == f)?.Name;
                if (string.Equals(fid, query, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(customName) && string.Equals(customName, query, StringComparison.OrdinalIgnoreCase)))
                {
                    return f;
                }
            }

            string knownAccounts = string.Join(", ", doc.Players.Select(DescribeLegacyPlayer));
            throw new ArgumentException(
                $"Host account '{query}' was not found in checkpoint metadata. Available accounts: {(knownAccounts.Length > 0 ? knownAccounts : "none")}.",
                nameof(requestedHostAccount));
        }

        // Prefer an active player faction with controlled characters or a real authenticated account, else 204-gamedata.base, else first human faction.
        foreach (var player in doc.Players.Where(p => p.Account is not null || !string.IsNullOrWhiteSpace(p.DisplayName)))
        {
            int f = PrimaryFactionOfPlayer(player, doc.Controls, humanFactions, -1);
            if (f >= 0 && doc.Controls.Any(c => c.Faction == f))
                return f;
        }

        if (humanFactions.Contains(basePlayerIndex) && doc.Controls.Any(c => c.Faction == basePlayerIndex))
            return basePlayerIndex;

        foreach (int f in humanFactions)
        {
            if (doc.Controls.Any(c => c.Faction == f))
                return f;
        }

        return humanFactions.Contains(basePlayerIndex) ? basePlayerIndex : humanFactions[0];
    }

    static int PrimaryFactionOfPlayer(
        LegacyPlayer player,
        IReadOnlyList<LegacyControl> controls,
        IReadOnlyList<int> humanFactions,
        int fallback)
    {
        if (player.ViewedFaction >= 0 && player.Memberships.Any(m => m.Faction == player.ViewedFaction))
            return player.ViewedFaction;

        var controlled = controls.Where(c => c.PlayerId == player.Id && c.Faction >= 0).Select(c => c.Faction).ToList();
        if (controlled.Count > 0) return controlled[0];

        if (player.Memberships.Count > 0) return player.Memberships[0].Faction;
        if (player.ViewedFaction >= 0 && humanFactions.Contains(player.ViewedFaction)) return player.ViewedFaction;
        return fallback;
    }

    static bool MatchesAccountQuery(LegacyPlayer player, string query)
    {
        if (!string.IsNullOrWhiteSpace(player.DisplayName)
            && string.Equals(player.DisplayName.Trim(), query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (player.Account is { } acc)
        {
            if (string.Equals(acc.Subject, query, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals($"{acc.Provider}:{acc.Subject}", query, StringComparison.OrdinalIgnoreCase)) return true;
        }

        string idToken = "#" + player.Id.ToString(CultureInfo.InvariantCulture);
        return string.Equals(idToken, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(player.Id.ToString(CultureInfo.InvariantCulture), query, StringComparison.OrdinalIgnoreCase);
    }

    static string DescribeLegacyPlayer(LegacyPlayer player)
    {
        if (!string.IsNullOrWhiteSpace(player.DisplayName)) return player.DisplayName!;
        if (player.Account is { Subject.Length: > 0 } acc) return $"{acc.Provider}:{acc.Subject}";
        return "#" + player.Id.ToString(CultureInfo.InvariantCulture);
    }

    static Dictionary<int, List<LegacyPlayer>> GroupPlayersByFaction(
        LegacyRegistryDoc doc,
        IReadOnlyList<int> humanFactions,
        int hostOldIndex)
    {
        var map = new Dictionary<int, List<LegacyPlayer>>();
        foreach (int f in humanFactions) map[f] = [];

        foreach (var p in doc.Players)
        {
            bool addedAny = false;
            foreach (var m in p.Memberships)
            {
                if (!map.TryGetValue(m.Faction, out var list)) continue;
                list.Add(p);
                addedAny = true;
            }

            if (!addedAny && p.Id == 1 && map.TryGetValue(hostOldIndex, out var hostList) && doc.Players.Count == 1)
                hostList.Add(p);
        }

        return map;
    }

    static int PreserveWorldContinuityCatalogue(SaveGame game, LegacyRegistryDoc doc, IReadOnlyList<int> humanFactions)
    {
        var humanSet = humanFactions.ToHashSet();
        var cat = doc.Catalogue;
        if (cat is null || cat.Factions.Count <= cat.ContentCount)
            return 0;

        var removedRuntimeHumanIds = new HashSet<string>(StringComparer.Ordinal);
        var keptFactions = new List<LegacyFactionDef>(cat.Factions.Count);

        for (int i = 0; i < cat.Factions.Count; i++)
        {
            var def = cat.Factions[i];
            if (i < cat.ContentCount)
            {
                keptFactions.Add(def);
                continue;
            }

            if (humanSet.Contains(i))
            {
                removedRuntimeHumanIds.Add(def.Id);
                continue;
            }

            keptFactions.Add(def);
        }

        // Strip Coop-only runtime human player GAMESTATE_FACTION records from quick.save (they become FreeClans under meitou-factions/).
        if (removedRuntimeHumanIds.Count > 0)
        {
            foreach (var sf in game.Factions.Where(f => removedRuntimeHumanIds.Contains(f.Id)).ToList())
            {
                game.Factions.Remove(sf);
                game.Quick.Records.Remove(sf.Record);
                if (sf.War is not null) game.Quick.Records.Remove(sf.War);
                foreach (var col in game.FactionCollections)
                    col.Instances.RemoveAll(inst => inst.Target == sf.Record.StringId);
            }
        }

        int preservedRuntimeNpcCount = Math.Max(0, keptFactions.Count - cat.ContentCount);
        if (preservedRuntimeNpcCount > 0)
        {
            game.Camera.Record.Strings["meitou faction catalogue"] = SerializeCatalogueJson(cat.Version, cat.ContentCount, keptFactions);
        }
        else
        {
            game.Camera.Record.Strings.Remove("meitou faction catalogue");
        }

        return preservedRuntimeNpcCount;
    }

    static string SerializeCatalogueJson(int version, int contentCount, IReadOnlyList<LegacyFactionDef> factions)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("Version", version);
            w.WriteNumber("ContentCount", contentCount);
            w.WriteStartArray("Factions");
            foreach (var f in factions)
            {
                w.WriteStartObject();
                w.WriteString("Id", f.Id);
                w.WriteString("Name", f.Name);
                w.WriteString("Template", f.Template);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    static void CleanCoopCameraKeys(FcsRecord camera)
    {
        camera.Ints.Remove("meitou multiplayer");
        camera.Bools.Remove("meitou multiplayer");
        camera.Strings.Remove("meitou multiplayer");
        camera.Ints.Remove("meitou next squad");
        camera.Strings.Remove("meitou building allocation");
        camera.Strings.Remove("meitou natural claims");
        camera.Strings.Remove("meitou entity registry");
        camera.Strings.Remove("meitou faction accounts");
    }

    static string ApplyHostFactionState(
        SaveGame game,
        LegacyRegistryDoc doc,
        int hostOldIndex,
        string hostOldFactionId,
        string basePlayerFactionId,
        IReadOnlyDictionary<int, string> factionIdsByIndex,
        IReadOnlyDictionary<int, string> clanIdByOldIndex,
        IReadOnlyList<LegacyPlayer> hostPlayers,
        IReadOnlyDictionary<ulong, LegacyPlayerMap> mapsByPlayer,
        LegacyFactionResources? hostResources,
        SaveClans clans)
    {
        long money = hostResources?.Money ?? game.Camera.PlayerMoney;
        int clampedMoney = (int)Math.Clamp(money, int.MinValue, int.MaxValue);
        game.Camera.PlayerMoney = clampedMoney;

        string hostName = !string.IsNullOrWhiteSpace(hostResources?.Name)
            ? hostResources.Name!.Trim()
            : game.Camera.PlayerFactionName is { Length: > 0 } existingName
                ? existingName
                : "Nameless";
        game.Camera.PlayerFactionName = hostName;

        // Ensure basePlayerFaction exists and holds the host's known factions.
        var baseFaction = game.Factions.FirstOrDefault(f => f.Id == basePlayerFactionId)
            ?? game.Factions.FirstOrDefault(f => f.IsPlayer);
        if (baseFaction is not null)
        {
            baseFaction.Name = hostName;
            var known = new HashSet<string>(baseFaction.Known, StringComparer.Ordinal);
            foreach (var hp in hostPlayers)
            {
                if (!mapsByPlayer.TryGetValue(hp.Id, out var map)) continue;
                foreach (int knownIdx in map.KnownFactions)
                {
                    if (clanIdByOldIndex.TryGetValue(knownIdx, out string? metClan))
                    {
                        if (!clans.PlayerKnown.Contains(metClan, StringComparer.Ordinal))
                            clans.PlayerKnown.Add(metClan);
                    }
                    else if (knownIdx != hostOldIndex && factionIdsByIndex.TryGetValue(knownIdx, out string? fid) && fid.Length > 0)
                    {
                        known.Add(fid);
                    }
                }
            }

            known.Remove(basePlayerFactionId);
            foreach (string cid in clanIdByOldIndex.Values) known.Remove(cid);
            baseFaction.Known = [.. known.Order(StringComparer.Ordinal)];
        }

        // Write host guild ranks, relations, wars, and trust onto quick.save's NPC GAMESTATE_FACTION records.
        ApplyHostNpcRelationsAndRanks(game, doc, hostOldIndex, basePlayerFactionId, factionIdsByIndex, hostResources);

        // Write host research onto quick.save's RESEARCH record.
        if (hostResources is not null)
            ApplyHostResearch(game, hostResources.Research);

        // Apply host players' merged town and camp discovery flags onto quick.save's GAMESTATE_TOWN records.
        ApplyHostMapKnowledge(game, hostPlayers, mapsByPlayer);

        _ = hostOldFactionId;
        return hostName;
    }

    static void ApplyHostNpcRelationsAndRanks(
        SaveGame game,
        LegacyRegistryDoc doc,
        int hostOldIndex,
        string basePlayerFactionId,
        IReadOnlyDictionary<int, string> factionIdsByIndex,
        LegacyFactionResources? hostResources)
    {
        var rankOverrides = new Dictionary<int, int>();
        if (hostResources is not null)
        {
            foreach (var r in hostResources.Ranks)
                rankOverrides[r.Faction] = r.Rank;
        }

        var dip = doc.Diplomacy;
        int n = dip?.Factions.Count ?? 0;

        var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (idx, id) in factionIdsByIndex)
            indexById.TryAdd(id, idx);

        foreach (var faction in game.Factions)
        {
            if (faction.Id == basePlayerFactionId) continue;
            if (!indexById.TryGetValue(faction.Id, out int npcIdx)) continue;

            if (rankOverrides.TryGetValue(npcIdx, out int rank))
                faction.Rank = rank;
            else if (dip is not null && (uint)npcIdx < (uint)dip.Ranks.Count)
                faction.Rank = dip.Ranks[npcIdx];

            if (dip is null || (uint)npcIdx >= (uint)n || (uint)hostOldIndex >= (uint)n)
                continue;

            if ((uint)npcIdx < (uint)dip.GlobalTrust.Count)
                faction.GlobalTrust = dip.GlobalTrust[npcIdx];

            float relToPlayer = ReadMatrixFloat(dip.Relations, n, npcIdx, hostOldIndex);
            bool warWithPlayer = ReadMatrixBool(dip.Wars, n, npcIdx, hostOldIndex)
                || ReadMatrixBool(dip.Wars, n, hostOldIndex, npcIdx);

            var updated = new List<SaveRelation>();
            bool replacedPlayerRow = false;
            foreach (var row in faction.Relations)
            {
                if (row.FactionId == basePlayerFactionId)
                {
                    updated.Add(row with { Relation = relToPlayer, War = warWithPlayer });
                    replacedPlayerRow = true;
                }
                else
                {
                    updated.Add(row);
                }
            }

            if (!replacedPlayerRow && (relToPlayer != 0 || warWithPlayer))
                updated.Add(new SaveRelation(basePlayerFactionId, relToPlayer, 0, 0, warWithPlayer));

            faction.SetRelations(updated);
        }
    }

    static void ApplyHostResearch(SaveGame game, LegacyResearch research)
    {
        var record = game.Research;
        if (record is null)
        {
            record = new FcsRecord
            {
                Type = (int)FcsRecordType.Research,
                Id = NextRecordId(game.Quick),
                Name = "0",
                StringId = "0-research",
            };
            game.Quick.Records.Add(record);
        }

        ClearNumberedStrings(record, "finished");
        ClearNumberedStrings(record, "current");
        ClearNumberedFloats(record, "current prog");
        ClearNumberedStrings(record, "paid");

        var finished = ToRepeatedSaveIds(research.Completed, out var counts);
        record.Floats["num finished"] = finished.Count;
        for (int i = 0; i < finished.Count; i++)
            record.Strings["finished" + i.ToString(CultureInfo.InvariantCulture)] = finished[i];

        record.Floats["num currents"] = research.Queue.Count;
        for (int i = 0; i < research.Queue.Count; i++)
        {
            var item = research.Queue[i];
            int rep = counts.GetValueOrDefault(item.Id);
            record.Strings["current" + i.ToString(CultureInfo.InvariantCulture)] = FormatResearchCopyId(item.Id, rep);
            record.Floats["current prog" + i.ToString(CultureInfo.InvariantCulture)] = item.Seconds;
        }

        for (int i = 0; i < research.Paid.Count; i++)
        {
            string raw = research.Paid[i];
            int rep = counts.GetValueOrDefault(raw);
            record.Strings["paid" + i.ToString(CultureInfo.InvariantCulture)] = FormatResearchCopyId(raw, rep);
        }
    }

    static void ApplyHostMapKnowledge(
        SaveGame game,
        IReadOnlyList<LegacyPlayer> hostPlayers,
        IReadOnlyDictionary<ulong, LegacyPlayerMap> mapsByPlayer)
    {
        if (hostPlayers.Count == 0) return;

        var mergedTowns = new Dictionary<string, int>(StringComparer.Ordinal);
        var mergedCamps = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var hp in hostPlayers)
        {
            if (!mapsByPlayer.TryGetValue(hp.Id, out var map)) continue;
            foreach (var (inst, flags) in map.Towns)
                mergedTowns[inst] = mergedTowns.GetValueOrDefault(inst) | flags;
            foreach (var (inst, flags) in map.Camps)
                mergedCamps[inst] = mergedCamps.GetValueOrDefault(inst) | flags;
        }

        if (mergedTowns.Count == 0 && mergedCamps.Count == 0) return;

        var existingByInstance = new Dictionary<string, SaveTown>(StringComparer.Ordinal);
        foreach (var town in game.Towns)
        {
            if (town.Instance.Length > 0)
                existingByInstance.TryAdd(town.Instance, town);
        }

        foreach (var (instance, flags) in mergedTowns)
        {
            if (!existingByInstance.TryGetValue(instance, out var town)) continue;
            ApplyTownKnowledgeFlags(town.Record, flags);
        }

        foreach (var (rawCamp, flags) in mergedCamps)
        {
            string campInstance = rawCamp.StartsWith(CampInstancePrefix, StringComparison.Ordinal)
                ? rawCamp
                : CampInstancePrefix + rawCamp;
            if (existingByInstance.TryGetValue(campInstance, out var existing))
            {
                ApplyTownKnowledgeFlags(existing.Record, flags);
                continue;
            }

            var campRecord = new FcsRecord
            {
                Type = (int)FcsRecordType.GamestateTown,
                Id = NextRecordId(game.Quick),
                Name = "Camp",
                StringId = $"{NextRecordId(game.Quick).ToString(CultureInfo.InvariantCulture)}-camp-S5e",
            };
            campRecord.Bools["is nest"] = true;
            campRecord.Strings["instance"] = campInstance;
            ApplyTownKnowledgeFlags(campRecord, flags);
            game.Quick.Records.Add(campRecord);
            game.Towns.Add(new SaveTown(campRecord));
        }
    }

    static void ApplyTownKnowledgeFlags(FcsRecord townRecord, int flags)
    {
        if ((flags & 1) != 0) townRecord.Bools["discovered"] = true;
        if ((flags & 2) != 0) townRecord.Bools["explored"] = true;
        if ((flags & 4) != 0) townRecord.Bools["recently discovered"] = true;
    }

    static SaveClan BuildSaveClanMetadata(
        string clanId,
        int oldFactionIndex,
        LegacyRegistryDoc doc,
        IReadOnlyDictionary<int, string> factionIdsByIndex,
        IReadOnlyList<int> humanFactions,
        int hostOldIndex,
        IReadOnlyDictionary<int, string> clanIdByOldIndex,
        IReadOnlyList<LegacyPlayer> clanPlayers,
        IReadOnlyDictionary<ulong, LegacyPlayerMap> mapsByPlayer,
        LegacyFactionResources? resources,
        int defaultSquadAi,
        bool defaultBanditsLoot,
        int? defaultFormation)
    {
        string? customFactionName = !string.IsNullOrWhiteSpace(resources?.Name) ? resources.Name!.Trim() : null;
        string foundedName = customFactionName
            ?? clanPlayers.Select(p => p.DisplayName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))?.Trim()
            ?? doc.Catalogue?.Factions.ElementAtOrDefault(oldFactionIndex)?.Name
            ?? clanId;

        var clan = new SaveClan
        {
            Id = clanId,
            Name = foundedName,
            FactionName = customFactionName,
            Money = resources?.Money ?? 0,
            SquadAi = defaultSquadAi,
            BanditsLoot = defaultBanditsLoot,
            Formation = defaultFormation,
        };

        // Merged map knowledge (known factions, towns, camps) across all Coop accounts in this faction.
        var knownSet = new HashSet<string>(StringComparer.Ordinal);
        var townFlags = new Dictionary<string, int>(StringComparer.Ordinal);
        var campFlags = new Dictionary<(int Site, string Town), int>();
        string basePlayerFactionId = factionIdsByIndex.GetValueOrDefault(doc.Diplomacy?.PlayerFaction ?? 0, FactionData.PlayerId);

        foreach (var cp in clanPlayers)
        {
            if (!mapsByPlayer.TryGetValue(cp.Id, out var map)) continue;
            foreach (int kf in map.KnownFactions)
            {
                if (kf == oldFactionIndex) continue;
                if (kf == hostOldIndex)
                    knownSet.Add(basePlayerFactionId);
                else if (clanIdByOldIndex.TryGetValue(kf, out string? otherClan))
                    knownSet.Add(otherClan);
                else if (factionIdsByIndex.TryGetValue(kf, out string? npcId) && npcId.Length > 0)
                    knownSet.Add(npcId);
            }

            foreach (var (inst, flags) in map.Towns)
            {
                if (flags != 0 && inst.Length > 0)
                    townFlags[inst] = townFlags.GetValueOrDefault(inst) | flags;
            }

            foreach (var (inst, flags) in map.Camps)
            {
                if (flags != 0 && TryParseCampInstance(inst, out int site, out string townId))
                    campFlags[(site, townId)] = campFlags.GetValueOrDefault((site, townId)) | flags;
            }
        }

        clan.Known.AddRange(knownSet.Order(StringComparer.Ordinal));
        foreach (var (inst, flags) in townFlags.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            clan.Towns.Add(new SaveClanTown(inst, flags));
        foreach (var ((site, townId), flags) in campFlags.OrderBy(kv => kv.Key.Site).ThenBy(kv => kv.Key.Town, StringComparer.Ordinal))
            clan.Camps.Add(new SaveClanCamp(site, townId, flags));

        // Per-NPC-faction diplomacy rows (relation, war, trust, guild rank).
        var humanSet = humanFactions.ToHashSet();
        var rankMap = new Dictionary<int, int>();
        if (resources is not null)
        {
            foreach (var r in resources.Ranks)
                rankMap[r.Faction] = r.Rank;
        }

        if (doc.Diplomacy is { } dip)
        {
            int n = dip.Factions.Count;
            for (int npc = 0; npc < n; npc++)
            {
                if (humanSet.Contains(npc)) continue;
                string npcId = dip.Factions[npc];
                if (string.IsNullOrEmpty(npcId)) continue;

                float rel = (uint)oldFactionIndex < (uint)n ? ReadMatrixFloat(dip.Relations, n, oldFactionIndex, npc) : 0;
                bool war = (uint)oldFactionIndex < (uint)n
                    && (ReadMatrixBool(dip.Wars, n, oldFactionIndex, npc) || ReadMatrixBool(dip.Wars, n, npc, oldFactionIndex));
                float trust = (uint)npc < (uint)dip.GlobalTrust.Count ? dip.GlobalTrust[npc] : 0;
                int rank = rankMap.GetValueOrDefault(npc, 0);

                if (rel != 0 || war || trust != 0 || rank != 0)
                    clan.Rows.Add(new SaveClanRow(npcId, rel, war, trust, rank));
            }
        }
        else
        {
            foreach (var (npc, rank) in rankMap)
            {
                if (humanSet.Contains(npc)) continue;
                if (factionIdsByIndex.TryGetValue(npc, out string? npcId) && npcId.Length > 0 && rank != 0)
                    clan.Rows.Add(new SaveClanRow(npcId, 0, false, 0, rank));
            }
        }

        // Per-clan research lists.
        if (resources is not null)
        {
            var clanResearch = new SaveClanResearch();
            var finished = ToRepeatedSaveIds(resources.Research.Completed, out var counts);
            clanResearch.Finished.AddRange(finished);
            foreach (var q in resources.Research.Queue)
                clanResearch.Queue.Add((FormatResearchCopyId(q.Id, counts.GetValueOrDefault(q.Id)), q.Seconds));
            foreach (string p in resources.Research.Paid)
                clanResearch.Paid.Add(FormatResearchCopyId(p, counts.GetValueOrDefault(p)));
            if (!clanResearch.IsEmpty)
                clan.Research = clanResearch;
        }

        return clan;
    }

    static void MigrateOutposts(
        SaveGame game,
        string hostOldFactionId,
        string basePlayerFactionId,
        IReadOnlyDictionary<string, string> clanIdByOldFactionId,
        IReadOnlyDictionary<string, SaveClan> saveClanById,
        Dictionary<(int C, int I), (string ClanId, string OutpostInstance)> clanOutpostByHandle,
        Dictionary<int, (string ClanId, string OutpostInstance)> clanOutpostByNumber)
    {
        if (game.TownInstanceList is not { } instanceList) return;

        var townsByRecordId = new Dictionary<string, SaveTown>(StringComparer.Ordinal);
        var townsByInstanceId = new Dictionary<string, SaveTown>(StringComparer.Ordinal);
        foreach (var t in game.Towns)
        {
            townsByRecordId.TryAdd(t.Record.StringId, t);
            if (t.Instance.Length > 0) townsByInstanceId.TryAdd(t.Instance, t);
        }

        var usedOutpostIds = new HashSet<string>(game.Towns.Select(t => t.Instance).Where(s => s.Length > 0), StringComparer.Ordinal);
        var removedInstances = new List<FcsInstance>();

        foreach (var inst in instanceList.Instances)
        {
            SaveTown? town = inst.States.Select(s => townsByRecordId.GetValueOrDefault(s)).FirstOrDefault(t => t is not null)
                ?? townsByInstanceId.GetValueOrDefault(inst.Id);
            if (town is null || town.IsNest) continue;

            string ownerId = town.FactionId;
            if (string.Equals(ownerId, hostOldFactionId, StringComparison.Ordinal))
            {
                town.FactionId = basePlayerFactionId;
                continue;
            }

            if (!clanIdByOldFactionId.TryGetValue(ownerId, out string? clanId) || !saveClanById.TryGetValue(clanId, out var clan))
                continue;

            string outpostId = AllocateOutpostInstanceId(clanId, inst.Id, usedOutpostIds);
            var oldHand = town.Handle;
            if (!oldHand.IsNull)
                clanOutpostByHandle[(oldHand.C, oldHand.I)] = (clanId, outpostId);
            if (town.Record.Ints.TryGetValue("meitou town number", out int townNum) && townNum > 0)
                clanOutpostByNumber[townNum] = (clanId, outpostId);

            var stateCopy = CloneRecord(town.Record);
            stateCopy.Strings["faction"] = clanId;
            stateCopy.Strings["instance"] = outpostId;
            Hand.Null.Write(stateCopy, "hand");

            clan.Outposts.Add(new SaveClanOutpost
            {
                Instance = outpostId,
                Target = string.IsNullOrEmpty(inst.Target) ? DefaultPlayerTownTemplate : inst.Target,
                Position = inst.Position,
                State = SaveKeys.Of(stateCopy),
            });

            removedInstances.Add(inst);
            game.Towns.Remove(town);
            game.Quick.Records.Remove(town.Record);
        }

        foreach (var inst in removedInstances)
            instanceList.Instances.Remove(inst);
    }

    static string AllocateOutpostInstanceId(string clanId, string existingInstanceId, HashSet<string> used)
    {
        if (!string.IsNullOrWhiteSpace(existingInstanceId)
            && existingInstanceId.StartsWith(clanId + "-outpost-", StringComparison.Ordinal)
            && used.Add(existingInstanceId))
        {
            return existingInstanceId;
        }

        for (int n = 1; ; n++)
        {
            string candidate = $"{clanId}-outpost-{n.ToString(CultureInfo.InvariantCulture)}";
            if (used.Add(candidate)) return candidate;
        }
    }

    static void MigrateZoneBuildings(
        SaveGame game,
        string hostOldFactionId,
        string basePlayerFactionId,
        IReadOnlyDictionary<string, string> clanIdByOldFactionId,
        IReadOnlyDictionary<string, SaveClan> saveClanById,
        IReadOnlyDictionary<(int C, int I), (string ClanId, string OutpostInstance)> clanOutpostByHandle)
    {
        foreach (var zone in game.Zones.Values)
        {
            if (zone.BuildingList is not { } list) continue;

            var recordsById = new Dictionary<string, FcsRecord>(zone.File.Records.Count, StringComparer.Ordinal);
            foreach (var r in zone.File.Records) recordsById.TryAdd(r.StringId, r);

            var instancesToRemove = new List<FcsInstance>();
            var recordIdsToRemove = new HashSet<string>(StringComparer.Ordinal);
            var removedHandleSlots = new HashSet<int>();

            foreach (var inst in list.Instances)
            {
                if (inst.IsRemoved) continue;

                FcsRecord? state = inst.States
                    .Select(s => recordsById.GetValueOrDefault(s))
                    .FirstOrDefault(r => r?.RecordType == FcsRecordType.GamestateBuilding);
                if (state is null) continue;

                string ownerId = state.Strings.GetValueOrDefault("owner faction ID", "");
                bool isConstructed = !state.Bools.GetValueOrDefault("meitou town construction")
                    && (state.Bools.GetValueOrDefault("meitou constructed building") || ConstructedSiteIdPattern().IsMatch(inst.Id));

                if (string.Equals(ownerId, hostOldFactionId, StringComparison.Ordinal))
                {
                    state.Bools.Remove("meitou constructed building");
                    RewriteBuildingOwnerIds(state, hostOldFactionId, basePlayerFactionId);
                    continue;
                }

                if (!clanIdByOldFactionId.TryGetValue(ownerId, out string? clanId) || !saveClanById.TryGetValue(clanId, out var clan))
                {
                    state.Bools.Remove("meitou constructed building");
                    continue;
                }

                if (isConstructed)
                {
                    // Extract machine/container items from any INVENTORY_STATE attached to this constructed building.
                    var siteItems = new List<SaveClanItem>();
                    foreach (string stateId in inst.States)
                    {
                        if (!recordsById.TryGetValue(stateId, out var inv) || inv.RecordType != FcsRecordType.InventoryState)
                            continue;

                        foreach (var saveItem in SaveInventory.Read(zone.File, inv))
                            siteItems.Add(SaveClanItem.Of(saveItem));

                        recordIdsToRemove.Add(inv.StringId);
                        foreach (string reachable in SaveInventory.Reachable(zone.File, inv))
                            recordIdsToRemove.Add(reachable);
                    }

                    var siteState = CloneRecord(state);
                    siteState.Bools.Remove("meitou constructed building");
                    RewriteBuildingOwnerIds(siteState, ownerId, clanId);

                    var oldHandle = Hand.Read(siteState, "handle");
                    if (!oldHandle.IsNull && oldHandle.C == zone.ContainerId)
                        removedHandleSlots.Add(oldHandle.I);

                    var townHand = Hand.Read(siteState, "town");
                    if (!townHand.IsNull && clanOutpostByHandle.TryGetValue((townHand.C, townHand.I), out var mappedOutpost))
                        siteState.Strings[ClanTownKey] = mappedOutpost.OutpostInstance;

                    Hand.Null.Write(siteState, "handle");
                    Hand.Null.Write(siteState, "town");

                    var clanSite = new SaveClanSite
                    {
                        Id = inst.Id,
                        Target = inst.Target,
                        Position = inst.Position,
                        Rotation = inst.Rotation,
                        State = SaveKeys.Of(siteState),
                    };
                    clanSite.Items.AddRange(siteItems);
                    clan.Sites.Add(clanSite);

                    instancesToRemove.Add(inst);
                    recordIdsToRemove.Add(state.StringId);
                }
                else
                {
                    // Purchased or taken-over level building: overlay into clan.Properties and clear human ownership in the base zone file.
                    var propState = CloneRecord(state);
                    propState.Bools.Remove("meitou constructed building");
                    RewriteBuildingOwnerIds(propState, ownerId, clanId);
                    Hand.Null.Write(propState, "residents");

                    clan.Properties.Add(new SaveClanProperty
                    {
                        Building = BuildingKey.Of(zone.Coordinate, inst.Id),
                        State = SaveKeys.Of(propState),
                    });

                    state.Bools.Remove("meitou constructed building");
                    state.Bools.Remove("meitou taken over");
                    RewriteBuildingOwnerIds(state, ownerId, NoFactionId);
                }
            }

            if (instancesToRemove.Count > 0)
            {
                foreach (var inst in instancesToRemove)
                    list.Instances.Remove(inst);
            }

            if (recordIdsToRemove.Count > 0)
                zone.File.Records.RemoveAll(r => recordIdsToRemove.Contains(r.StringId));

            if (removedHandleSlots.Count > 0 && zone.File.SlotLists.Count > 0)
                zone.File.SlotLists[0] = [.. zone.File.SlotLists[0].Where(s => !removedHandleSlots.Contains(s))];
        }
    }

    static void RewriteBuildingOwnerIds(FcsRecord state, string fromOwner, string toOwner)
    {
        state.Strings["owner faction ID"] = toOwner;
        var doorKeys = state.Strings
            .Where(kv => kv.Key.StartsWith("owner faction ID", StringComparison.Ordinal)
                && kv.Key.Length > "owner faction ID".Length
                && kv.Value == fromOwner)
            .Select(kv => kv.Key)
            .ToList();
        foreach (string key in doorKeys)
            state.Strings[key] = toOwner;
    }

    static Dictionary<string, string> ReadNaturalClaims(FcsRecord camera)
    {
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!camera.Strings.TryGetValue("meitou natural claims", out string? raw) || string.IsNullOrWhiteSpace(raw))
            return claims;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!TryGetProp(doc.RootElement, "Claims", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return claims;

            foreach (var item in arr.EnumerateArray())
            {
                string? site = ReadStr(item, "Site");
                string? faction = ReadStr(item, "Faction");
                if (!string.IsNullOrEmpty(site) && !string.IsNullOrEmpty(faction))
                    claims[site] = faction;
            }
        }
        catch (JsonException)
        {
            // Malformed natural claims sidecar fails open to base rock records.
        }

        return claims;
    }

    static void MigrateRocks(
        FcsRecord camera,
        IReadOnlyDictionary<string, string> naturalClaims,
        string hostOldFactionId,
        string basePlayerFactionId,
        IReadOnlyDictionary<string, string> clanIdByOldFactionId,
        IReadOnlyDictionary<string, SaveClan> saveClanById,
        IReadOnlyDictionary<int, (string ClanId, string OutpostInstance)> clanOutpostByNumber)
    {
        var entries = new List<RockEntry>();
        var recordedSites = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; camera.Strings.TryGetValue("meitou rock" + i.ToString(CultureInfo.InvariantCulture), out string? siteId); i++)
        {
            string prefix = "meitou rock" + i.ToString(CultureInfo.InvariantCulture);
            recordedSites.Add(siteId);
            entries.Add(ReadRockEntry(camera, prefix, siteId));
        }

        ClearRockKeys(camera);

        // Also surface any natural rock claims from Coop's natural claims registry that had no active CAMERA rock entry yet.
        foreach (var (siteId, claimFaction) in naturalClaims)
        {
            if (recordedSites.Contains(siteId)) continue;
            entries.Add(new RockEntry(siteId, Own: true, TownNumber: 0, new FcsRecord()));
        }

        var clanRecords = new Dictionary<string, (FcsRecord Keys, int Count)>(StringComparer.Ordinal);
        int baseCount = 0;

        foreach (var rock in entries)
        {
            string? claimOwner = naturalClaims.GetValueOrDefault(rock.SiteId);
            string? targetClanId = null;
            string? clanOutpostInstance = null;

            if (claimOwner is not null && clanIdByOldFactionId.TryGetValue(claimOwner, out string? mappedClan))
            {
                targetClanId = mappedClan;
                if (rock.TownNumber > 0 && clanOutpostByNumber.TryGetValue(rock.TownNumber, out var mappedTown) && mappedTown.ClanId == mappedClan)
                    clanOutpostInstance = mappedTown.OutpostInstance;
            }
            else if (claimOwner is null && rock.TownNumber > 0 && clanOutpostByNumber.TryGetValue(rock.TownNumber, out var townClan))
            {
                targetClanId = townClan.ClanId;
                clanOutpostInstance = townClan.OutpostInstance;
            }

            if (targetClanId is not null && saveClanById.ContainsKey(targetClanId))
            {
                if (!clanRecords.TryGetValue(targetClanId, out var state))
                    state = (new FcsRecord(), 0);

                string dstPrefix = "meitou rock" + state.Count.ToString(CultureInfo.InvariantCulture);
                state.Keys.Strings[dstPrefix] = rock.SiteId;
                if (clanOutpostInstance is not null)
                    state.Keys.Strings[dstPrefix + " clan town"] = clanOutpostInstance;
                CopyRockSubkeys(rock.Subkeys, dstPrefix, state.Keys);
                clanRecords[targetClanId] = (state.Keys, state.Count + 1);
                continue;
            }

            string basePrefix = "meitou rock" + baseCount.ToString(CultureInfo.InvariantCulture);
            camera.Strings[basePrefix] = rock.SiteId;
            bool hostOwned = claimOwner is not null
                ? string.Equals(claimOwner, hostOldFactionId, StringComparison.Ordinal) || string.Equals(claimOwner, basePlayerFactionId, StringComparison.Ordinal)
                : rock.Own;
            if (hostOwned) camera.Bools[basePrefix + " own"] = true;
            if (rock.TownNumber > 0 && !clanOutpostByNumber.ContainsKey(rock.TownNumber))
                camera.Ints[basePrefix + " town"] = rock.TownNumber;
            CopyRockSubkeys(rock.Subkeys, basePrefix, camera);
            baseCount++;
        }

        foreach (var (clanId, (keys, count)) in clanRecords)
        {
            if (count > 0 && saveClanById.TryGetValue(clanId, out var clan))
                clan.Rocks = SaveKeys.Of(keys);
        }
    }

    sealed record RockEntry(string SiteId, bool Own, int TownNumber, FcsRecord Subkeys);

    static RockEntry ReadRockEntry(FcsRecord camera, string prefix, string siteId)
    {
        bool own = camera.Bools.GetValueOrDefault(prefix + " own");
        int town = camera.Ints.GetValueOrDefault(prefix + " town");
        string spacePrefix = prefix + " ";
        var sub = new FcsRecord();

        foreach (var (k, v) in camera.Ints)
        {
            if (!k.StartsWith(spacePrefix, StringComparison.Ordinal)) continue;
            string suffix = k[prefix.Length..];
            if (suffix != " town") sub.Ints[suffix] = v;
        }

        foreach (var (k, v) in camera.Floats)
        {
            if (k.StartsWith(spacePrefix, StringComparison.Ordinal))
                sub.Floats[k[prefix.Length..]] = v;
        }

        foreach (var (k, v) in camera.Bools)
        {
            if (!k.StartsWith(spacePrefix, StringComparison.Ordinal)) continue;
            string suffix = k[prefix.Length..];
            if (suffix != " own") sub.Bools[suffix] = v;
        }

        foreach (var (k, v) in camera.Strings)
        {
            if (k.StartsWith(spacePrefix, StringComparison.Ordinal))
                sub.Strings[k[prefix.Length..]] = v;
        }

        return new RockEntry(siteId, own, town, sub);
    }

    static void CopyRockSubkeys(FcsRecord subkeys, string dstPrefix, FcsRecord target)
    {
        foreach (var (suffix, v) in subkeys.Ints) target.Ints[dstPrefix + suffix] = v;
        foreach (var (suffix, v) in subkeys.Floats) target.Floats[dstPrefix + suffix] = v;
        foreach (var (suffix, v) in subkeys.Bools) target.Bools[dstPrefix + suffix] = v;
        foreach (var (suffix, v) in subkeys.Strings) target.Strings[dstPrefix + suffix] = v;
    }

    static void ClearRockKeys(FcsRecord camera)
    {
        const string prefix = "meitou rock";
        foreach (string k in camera.Ints.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) camera.Ints.Remove(k);
        foreach (string k in camera.Floats.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) camera.Floats.Remove(k);
        foreach (string k in camera.Bools.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) camera.Bools.Remove(k);
        foreach (string k in camera.Strings.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList()) camera.Strings.Remove(k);
    }

    static void MigratePlatoonsAndCharacters(
        SaveGame game,
        LegacyRegistryDoc doc,
        int hostOldIndex,
        string hostOldFactionId,
        string basePlayerFactionId,
        IReadOnlyDictionary<int, string> clanIdByOldIndex,
        IReadOnlyDictionary<string, string> clanIdByOldFactionId,
        Func<string?, string?> tryMapHumanFactionStringId,
        SaveClans clans)
    {
        var controlFactionByEntity = new Dictionary<ulong, int>();
        foreach (var c in doc.Controls)
        {
            if (c.Entity != 0 && c.Faction >= 0)
                controlFactionByEntity[c.Entity] = c.Faction;
        }

        string ResolveTargetHumanFactionOfIndex(int idx) =>
            idx == hostOldIndex
                ? basePlayerFactionId
                : clanIdByOldIndex.GetValueOrDefault(idx, basePlayerFactionId);

        var handRemaps = new Dictionary<Hand, Hand>();
        int nextContainerId = ComputeMaxPlatoonContainerId(game) + 1;
        int nextSplitCounter = 1;

        var originalPlatoons = game.Platoons.ToList();
        foreach (var platoon in originalPlatoons)
        {
            bool markedPlayerSquad = platoon.Record.Bools.GetValueOrDefault("meitou player squad")
                || platoon.Characters.Any(c => TryReadCharacterEntity(c, out ulong eid) && controlFactionByEntity.ContainsKey(eid));
            string? directMapped = tryMapHumanFactionStringId(platoon.FactionId);

            if (!markedPlayerSquad && directMapped is null)
            {
                CleanCharacterCoopAndSlaveKeys(platoon, tryMapHumanFactionStringId, clans);
                continue;
            }

            string defaultTargetFaction = directMapped ?? basePlayerFactionId;

            // Determine per-character target faction (supporting mixed-faction Coop squads via character control grants).
            var charGroups = new Dictionary<string, List<SaveCharacter>>(StringComparer.Ordinal);
            foreach (var sc in platoon.Characters)
            {
                string charTarget = defaultTargetFaction;
                if (TryReadCharacterEntity(sc, out ulong entityId) && controlFactionByEntity.TryGetValue(entityId, out int grantFaction))
                    charTarget = ResolveTargetHumanFactionOfIndex(grantFaction);

                if (!charGroups.TryGetValue(charTarget, out var group))
                {
                    group = [];
                    charGroups[charTarget] = group;
                }

                group.Add(sc);
            }

            CleanPlatoonCoopKeys(platoon.Record);

            if (charGroups.Count <= 1)
            {
                string targetFaction = charGroups.Count == 1 ? charGroups.Keys.First() : defaultTargetFaction;
                AssignPlatoonFaction(platoon, targetFaction, tryMapHumanFactionStringId, clans);
                continue;
            }

            // Split a mixed-faction platoon so each faction gets its own clean SavePlatoon.
            string primaryGroupFaction = charGroups.ContainsKey(defaultTargetFaction)
                ? defaultTargetFaction
                : charGroups.Keys.First();

            foreach (var (groupFaction, members) in charGroups)
            {
                if (groupFaction == primaryGroupFaction) continue;

                var splitPlatoon = SplitCharactersIntoNewPlatoon(
                    game,
                    platoon,
                    members,
                    groupFaction,
                    nextContainerId++,
                    nextSplitCounter++,
                    handRemaps);
                AssignPlatoonFaction(splitPlatoon, groupFaction, tryMapHumanFactionStringId, clans);
                game.Quick.Records.Add(splitPlatoon.Record);
                game.Platoons.Add(splitPlatoon);
            }

            // Rebuild remaining characters on the original platoon.
            RebuildPlatoonAfterRemovals(platoon, charGroups[primaryGroupFaction]);
            AssignPlatoonFaction(platoon, primaryGroupFaction, tryMapHumanFactionStringId, clans);
        }

        // Update character-ids.json if any mixed platoon character received a new platoon container handle.
        if (handRemaps.Count > 0 && game.LastingIds is not null)
            RemapLastingIdsHandles(game, handRemaps);

        // Move every non-host clan platoon out of quick.save / platoon/ into meitou-factions/squads.save & meitou-factions/platoon/.
        var clanIdSet = clanIdByOldIndex.Values.ToHashSet(StringComparer.Ordinal);
        SanitizeCrossSideHandles(game, clanIdSet);
        game.ShelveClanPlatoons(clanIdSet);
    }

    static int ComputeMaxPlatoonContainerId(SaveGame game)
    {
        int max = SaveGame.ZoneContainerCount + 100;
        foreach (var p in game.Platoons)
        {
            if (!p.Handle.IsNull) max = Math.Max(max, p.Handle.C);
            foreach (var c in p.Characters)
                if (!c.Handle.IsNull) max = Math.Max(max, c.Handle.C);
        }

        return max;
    }

    static bool TryReadCharacterEntity(SaveCharacter sc, out ulong entityId)
    {
        entityId = 0;
        return sc.GameState is not null
            && sc.GameState.Strings.TryGetValue("meitou entity", out string? raw)
            && ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out entityId)
            && entityId != 0;
    }

    static void CleanPlatoonCoopKeys(FcsRecord platoonRecord)
    {
        platoonRecord.Bools.Remove("meitou player squad");
        platoonRecord.Ints.Remove("meitou squad id");
    }

    static void AssignPlatoonFaction(
        SavePlatoon platoon,
        string targetFactionId,
        Func<string?, string?> tryMapHumanFactionStringId,
        SaveClans clans)
    {
        platoon.FactionId = targetFactionId;
        CleanPlatoonCoopKeys(platoon.Record);
        CleanCharacterCoopAndSlaveKeys(platoon, tryMapHumanFactionStringId, clans, targetFactionId);
    }

    static void CleanCharacterCoopAndSlaveKeys(
        SavePlatoon platoon,
        Func<string?, string?> tryMapHumanFactionStringId,
        SaveClans clans,
        string? forcePlayerMemberOwnerFaction = null)
    {
        foreach (var sc in platoon.Characters)
        {
            if (sc.GameState is not { } gs) continue;

            gs.Bools.Remove("meitou player role");
            gs.Bools.Remove("meitou role dead");
            gs.Strings.Remove("meitou entity");

            string currentOwner = gs.Strings.GetValueOrDefault("owner faction ID", "");
            if (forcePlayerMemberOwnerFaction is not null
                && (currentOwner.Length == 0 || tryMapHumanFactionStringId(currentOwner) is not null))
            {
                gs.Strings["owner faction ID"] = forcePlayerMemberOwnerFaction;
            }
            else if (tryMapHumanFactionStringId(currentOwner) is { } mappedOwner)
            {
                gs.Strings["owner faction ID"] = mappedOwner;
            }

            // Migrate slave ownership if owned by a migrated human faction.
            int slaveState = gs.Ints.GetValueOrDefault("slavestate");
            if (slaveState != 0 && gs.Strings.TryGetValue("meitou slave owner", out string? rawSlaveOwner))
            {
                string? mappedSlaveOwner = tryMapHumanFactionStringId(rawSlaveOwner);
                if (mappedSlaveOwner is not null)
                {
                    if (mappedSlaveOwner.StartsWith("clan_", StringComparison.Ordinal))
                    {
                        var slaver = Hand.Read(gs, "slaver");
                        if (!sc.Handle.IsNull)
                            clans.SlaveOwners.Add(new SaveClanSlave(sc.Handle, mappedSlaveOwner, slaver));
                        gs.Strings.Remove("meitou slave owner");
                    }
                    else
                    {
                        gs.Strings["meitou slave owner"] = mappedSlaveOwner;
                    }
                }
            }
        }
    }

    static SavePlatoon SplitCharactersIntoNewPlatoon(
        SaveGame game,
        SavePlatoon source,
        IReadOnlyList<SaveCharacter> movedCharacters,
        string targetFactionId,
        int newContainerId,
        int splitNumber,
        Dictionary<Hand, Hand> handRemaps)
    {
        string newStringId = $"{targetFactionId}_{splitNumber.ToString(CultureInfo.InvariantCulture)}";
        var newRecord = CloneRecord(source.Record);
        newRecord.Id = NextRecordId(game.Quick);
        newRecord.StringId = newStringId;
        newRecord.Strings["platoon stringID"] = newStringId;
        newRecord.Strings["faction stringID"] = targetFactionId;
        newRecord.Filenames["content file"] = SaveFolder.PlatoonName(newStringId);

        var oldPlatoonHand = source.Handle;
        var newPlatoonHand = new Hand(
            oldPlatoonHand.IsNull ? (int)FcsRecordType.Platoon : oldPlatoonHand.Type,
            newContainerId,
            splitNumber,
            1,
            oldPlatoonHand.IsNull ? 1 : oldPlatoonHand.S);
        newPlatoonHand.Write(newRecord, "handle");

        var newFile = new SaveFile();
        var collection = new FcsRecord
        {
            Type = (int)FcsRecordType.InstanceCollection,
            Id = 1,
            Name = "0",
            StringId = "0-platoon-collection",
        };
        collection.Ints["char count"] = movedCharacters.Count;
        newFile.Records.Add(collection);

        int nextRecId = 2;
        int nextSlot = 1;
        var movedRecordIds = CollectPlatoonSubtreeRecordIds(source.File, movedCharacters);

        if (source.File is not null)
        {
            foreach (var rec in source.File.Records)
            {
                if (!movedRecordIds.Contains(rec.StringId)) continue;
                var clonedRec = CloneRecord(rec);
                clonedRec.Id = nextRecId++;
                newFile.Records.Add(clonedRec);
            }
        }

        var slotList = new SortedSet<int>();
        for (int idx = 0; idx < movedCharacters.Count; idx++)
        {
            var sc = movedCharacters[idx];
            var instClone = CloneInstance(sc.Instance);
            collection.Instances.Add(instClone);

            if (sc.GameState is not null)
            {
                var targetGs = newFile.Records.FirstOrDefault(r => r.StringId == sc.GameState.StringId);
                if (targetGs is not null)
                {
                    var oldCharHand = Hand.Read(targetGs, "handle");
                    int slot = nextSlot++;
                    var newCharHand = new Hand(
                        oldCharHand.IsNull ? (int)FcsRecordType.Character : oldCharHand.Type,
                        newContainerId,
                        oldCharHand.IsNull ? 0 : oldCharHand.Cs,
                        slot,
                        oldCharHand.IsNull ? 1 : oldCharHand.S);
                    newCharHand.Write(targetGs, "handle");
                    targetGs.Bools["is leader"] = idx == 0;
                    slotList.Add(slot);

                    if (!oldCharHand.IsNull)
                        handRemaps[oldCharHand] = newCharHand;
                }
            }
        }

        newFile.Data.NextId = nextRecId;
        newFile.SlotLists.Add([.. slotList]);

        if (movedCharacters.Count > 0)
            newRecord.Vector3S["position"] = movedCharacters[0].Position;

        var built = new SavePlatoon(newRecord, newFile);
        SaveGame.BuildCharacters(built);
        return built;
    }

    static void RebuildPlatoonAfterRemovals(SavePlatoon platoon, IReadOnlyList<SaveCharacter> keptCharacters)
    {
        if (platoon.File is null) return;

        var keptInstIds = keptCharacters.Select(c => c.Instance.Id).ToHashSet(StringComparer.Ordinal);
        var keptRecordIds = CollectPlatoonSubtreeRecordIds(platoon.File, keptCharacters);

        if (platoon.Collection is { } col)
        {
            col.Instances.RemoveAll(i => !keptInstIds.Contains(i.Id));
            col.Ints["char count"] = keptCharacters.Count;
            keptRecordIds.Add(col.StringId);
        }

        platoon.File.Records.RemoveAll(r => !keptRecordIds.Contains(r.StringId));
        SaveGame.BuildCharacters(platoon);
        if (platoon.Characters.Count > 0 && !platoon.Characters.Any(c => c.IsLeader))
            platoon.Characters[0].GameState?.Bools["is leader"] = true;
    }

    static HashSet<string> CollectPlatoonSubtreeRecordIds(SaveFile? file, IReadOnlyList<SaveCharacter> characters)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (file is null) return ids;

        var byId = new Dictionary<string, FcsRecord>(file.Records.Count, StringComparer.Ordinal);
        foreach (var r in file.Records) byId.TryAdd(r.StringId, r);

        void Walk(string sid)
        {
            if (!ids.Add(sid) || !byId.TryGetValue(sid, out var r)) return;
            foreach (var inst in r.Instances)
            {
                if (!string.IsNullOrEmpty(inst.Target)) Walk(inst.Target);
                foreach (string st in inst.States) Walk(st);
            }
        }

        foreach (var sc in characters)
        {
            foreach (string st in sc.Instance.States)
                Walk(st);
            foreach (var sr in sc.StateRecords)
                Walk(sr.StringId);
        }

        return ids;
    }

    static FcsRecord CloneRecord(FcsRecord source)
    {
        var clone = new FcsRecord
        {
            ByteSize = source.ByteSize,
            Type = source.Type,
            Id = source.Id,
            Name = source.Name,
            StringId = source.StringId,
            Flags = source.Flags,
        };
        foreach (var (k, v) in source.Bools) clone.Bools[k] = v;
        foreach (var (k, v) in source.Floats) clone.Floats[k] = v;
        foreach (var (k, v) in source.Ints) clone.Ints[k] = v;
        foreach (var (k, v) in source.Vector3S) clone.Vector3S[k] = v;
        foreach (var (k, v) in source.Vector4S) clone.Vector4S[k] = v;
        foreach (var (k, v) in source.Strings) clone.Strings[k] = v;
        foreach (var (k, v) in source.Filenames) clone.Filenames[k] = v;
        foreach (var (k, v) in source.References) clone.References[k] = [.. v];
        foreach (var inst in source.Instances) clone.Instances.Add(CloneInstance(inst));
        return clone;
    }

    static FcsInstance CloneInstance(FcsInstance source)
    {
        var clone = new FcsInstance
        {
            Id = source.Id,
            Target = source.Target,
            Position = source.Position,
            Rotation = source.Rotation,
        };
        clone.States.AddRange(source.States);
        return clone;
    }

    static void RemapLastingIdsHandles(SaveGame game, IReadOnlyDictionary<Hand, Hand> remaps)
    {
        if (game.LastingIds is null || SaveLastingIds.Read(game.LastingIds) is not { } contents)
            return;

        var updatedEntries = new List<SaveLastingIds.Entry>(contents.Entries.Count);
        foreach (var entry in contents.Entries)
        {
            var hand = remaps.TryGetValue(entry.Hand, out var mapped) ? mapped : entry.Hand;
            updatedEntries.Add(entry with { Hand = hand });
        }

        byte[] baseJson = SaveLastingIds.Write(updatedEntries, contents.Prefix, contents.Next);

        // Preserve any legacy Coop / WorldContinuity extra top-level properties (such as "starters" and "starterOwners") verbatim.
        using var origDoc = JsonDocument.Parse(game.LastingIds);
        var origRoot = origDoc.RootElement;
        bool hasExtras = false;
        if (origRoot.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in origRoot.EnumerateObject())
            {
                if (prop.Name is not ("format" or "prefix" or "next" or "characters"))
                {
                    hasExtras = true;
                    break;
                }
            }
        }

        if (!hasExtras)
        {
            game.LastingIds = baseJson;
            return;
        }

        using var updatedDoc = JsonDocument.Parse(baseJson);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var prop in updatedDoc.RootElement.EnumerateObject())
                prop.WriteTo(writer);
            foreach (var prop in origRoot.EnumerateObject())
            {
                if (prop.Name is not ("format" or "prefix" or "next" or "characters"))
                    prop.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        game.LastingIds = stream.ToArray();
    }

    static void SanitizeCrossSideHandles(SaveGame game, IReadOnlySet<string> clanIds)
    {
        var clanRecords = new HashSet<FcsRecord>(ReferenceEqualityComparer.Instance);
        var clanContainers = new HashSet<int>();
        var basePlatoonContainers = new HashSet<int>();

        foreach (var platoon in game.Platoons)
        {
            if (clanIds.Contains(platoon.FactionId))
            {
                clanRecords.Add(platoon.Record);
                if (!platoon.Handle.IsNull) clanContainers.Add(platoon.Handle.C);
                foreach (var sc in platoon.Characters)
                    if (!sc.Handle.IsNull) clanContainers.Add(sc.Handle.C);
                foreach (var rec in platoon.File?.Records ?? [])
                    clanRecords.Add(rec);
            }
            else
            {
                if (!platoon.Handle.IsNull) basePlatoonContainers.Add(platoon.Handle.C);
                foreach (var sc in platoon.Characters)
                    if (!sc.Handle.IsNull) basePlatoonContainers.Add(sc.Handle.C);
            }
        }

        if (clanContainers.Count == 0) return;

        // Sanitize all base files (quick.save, base platoons, zones) so they never hold a handle pointing into a clan platoon container.
        foreach (var (_, file) in game.AllFiles())
        {
            foreach (var rec in file.Records)
            {
                bool onClanSide = clanRecords.Contains(rec);
                SanitizeRecordHandles(rec, onClanSide, clanContainers, basePlatoonContainers);
            }
        }
    }

    static void SanitizeRecordHandles(
        FcsRecord record,
        bool onClanSide,
        IReadOnlySet<int> clanContainers,
        IReadOnlySet<int> basePlatoonContainers)
    {
        var prefixes = Hand.Prefixes(record).ToList();
        foreach (string prefix in prefixes)
        {
            if (prefix == "handle") continue;
            var hand = Hand.Read(record, prefix);
            if (hand.IsNull) continue;

            bool targetsClan = clanContainers.Contains(hand.C);
            bool targetsBasePlatoon = basePlatoonContainers.Contains(hand.C);

            if (!onClanSide && targetsClan)
                Hand.Null.Write(record, prefix);
            else if (onClanSide && targetsBasePlatoon)
                Hand.Null.Write(record, prefix);
        }
    }

    static void UpdateHostHeaderCounts(SaveGame game, string basePlayerFactionId)
    {
        var hostPlatoons = game.Platoons.Where(p => p.FactionId == basePlayerFactionId && p.IsLoaded).ToList();
        game.Camera.Squads = hostPlatoons.Count;
        game.Camera.Members = hostPlatoons.Sum(p => p.Characters.Count);
    }

    static void PopulateTreaties(
        SaveClans clans,
        LegacyRegistryDoc doc,
        IReadOnlyList<int> humanFactions,
        Func<int, string> targetFactionIdOfIndex)
    {
        var pairTreaties = new Dictionary<(string A, string B), FactionTreaty>();

        void SetPair(string f1, string f2, FactionTreaty treaty)
        {
            if (string.Equals(f1, f2, StringComparison.Ordinal)) return;
            var key = StringComparer.Ordinal.Compare(f1, f2) < 0 ? (f1, f2) : (f2, f1);
            pairTreaties[key] = treaty;
        }

        // 1. Diplomacy relations & wars between human factions.
        if (doc.Diplomacy is { } dip)
        {
            int n = dip.Factions.Count;
            for (int i = 0; i < humanFactions.Count; i++)
            {
                for (int j = i + 1; j < humanFactions.Count; j++)
                {
                    int fa = humanFactions[i];
                    int fb = humanFactions[j];
                    if ((uint)fa >= (uint)n || (uint)fb >= (uint)n) continue;

                    bool war = ReadMatrixBool(dip.Wars, n, fa, fb) || ReadMatrixBool(dip.Wars, n, fb, fa);
                    bool coex = ReadMatrixBool(dip.Coexistence, n, fa, fb) || ReadMatrixBool(dip.Coexistence, n, fb, fa);
                    float rel = Math.Max(ReadMatrixFloat(dip.Relations, n, fa, fb), ReadMatrixFloat(dip.Relations, n, fb, fa));

                    if (war)
                        SetPair(targetFactionIdOfIndex(fa), targetFactionIdOfIndex(fb), FactionTreaty.War);
                    else if (coex || rel >= 50f)
                        SetPair(targetFactionIdOfIndex(fa), targetFactionIdOfIndex(fb), FactionTreaty.Allied);
                }
            }
        }

        // 2. Coop Parties: any players in the same Coop party have Allied treaty between their migrated factions.
        var playerById = doc.Players.ToDictionary(p => p.Id);
        foreach (var party in doc.Parties)
        {
            var partyFactions = new HashSet<string>(StringComparer.Ordinal);
            foreach (ulong memberId in party.Members)
            {
                if (!playerById.TryGetValue(memberId, out var player)) continue;
                foreach (var m in player.Memberships)
                {
                    if (humanFactions.Contains(m.Faction))
                        partyFactions.Add(targetFactionIdOfIndex(m.Faction));
                }
            }

            var list = partyFactions.Order(StringComparer.Ordinal).ToList();
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                    SetPair(list[i], list[j], FactionTreaty.Allied);
            }
        }

        foreach (var ((a, b), treaty) in pairTreaties.OrderBy(kv => kv.Key.A, StringComparer.Ordinal).ThenBy(kv => kv.Key.B, StringComparer.Ordinal))
            clans.Treaties.Add(new SaveTreaty(a, b, treaty));
    }

    static List<CoopMigratedAccount> BuildAccountsAndBindings(
        LegacyRegistryDoc doc,
        IReadOnlyList<int> humanFactions,
        int hostOldIndex,
        IReadOnlyDictionary<int, string> factionIdsByIndex,
        Func<int, string> targetFactionIdOfIndex,
        Dictionary<string, string> requestedBindings,
        SaveClans clans)
    {
        var accounts = new List<CoopMigratedAccount>();
        var boundKeys = new HashSet<string>(StringComparer.Ordinal);
        string hostFactionId = targetFactionIdOfIndex(hostOldIndex);

        foreach (var player in doc.Players)
        {
            int primaryOld = PrimaryFactionOfPlayer(player, doc.Controls, humanFactions, -1);
            if (primaryOld < 0)
            {
                if (player.Id == 1 && doc.Players.Count > 1) continue;
                primaryOld = hostOldIndex;
            }

            string oldFid = factionIdsByIndex.GetValueOrDefault(primaryOld, "");
            string targetFid = targetFactionIdOfIndex(primaryOld);
            string display = DescribeLegacyPlayer(player);
            int controlledCount = doc.Controls.Count(c => c.PlayerId == player.Id);

            string? boundKey = TryMatchBindingKey(player, oldFid, targetFid, requestedBindings);
            if (boundKey is not null && boundKeys.Add(boundKey))
                clans.Bindings.Add(new SaveBinding(boundKey, targetFid));

            accounts.Add(new CoopMigratedAccount(
                player.Id,
                display,
                player.Account?.Provider,
                player.Account?.Subject,
                primaryOld,
                oldFid,
                targetFid,
                string.Equals(targetFid, hostFactionId, StringComparison.Ordinal),
                boundKey,
                controlledCount));
        }

        // Also allow direct --bind clan_1=key_... or --bind 204-gamedata.base=key_... even when not matched to a player record.
        var validTargets = clans.Clans.Select(c => c.Id).Append(hostFactionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (token, key) in requestedBindings)
        {
            if (boundKeys.Contains(key)) continue;
            string? matchedTarget = validTargets.FirstOrDefault(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase));
            if (matchedTarget is not null && boundKeys.Add(key))
                clans.Bindings.Add(new SaveBinding(key, matchedTarget));
        }

        return accounts;
    }

    static string? TryMatchBindingKey(
        LegacyPlayer player,
        string oldFactionId,
        string targetFactionId,
        Dictionary<string, string> requestedBindings)
    {
        if (requestedBindings.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(player.DisplayName) && requestedBindings.TryGetValue(player.DisplayName.Trim(), out string? k1))
            return k1;
        if (player.Account is { } acc)
        {
            if (requestedBindings.TryGetValue(acc.Subject, out string? k2)) return k2;
            if (requestedBindings.TryGetValue($"{acc.Provider}:{acc.Subject}", out string? k3)) return k3;
        }

        if (requestedBindings.TryGetValue("#" + player.Id.ToString(CultureInfo.InvariantCulture), out string? k4))
            return k4;
        if (requestedBindings.TryGetValue(player.Id.ToString(CultureInfo.InvariantCulture), out string? k5))
            return k5;
        if (oldFactionId.Length > 0 && requestedBindings.TryGetValue(oldFactionId, out string? k6))
            return k6;
        if (requestedBindings.TryGetValue(targetFactionId, out string? k7))
            return k7;

        return null;
    }

    static List<CoopMigratedClan> BuildClanSummaries(SaveClans clans, IReadOnlyList<CoopMigratedAccount> accounts)
    {
        var summaries = new List<CoopMigratedClan>(clans.Clans.Count);
        foreach (var clan in clans.Clans)
        {
            var clanPlatoons = clans.Platoons.Where(p => p.FactionId == clan.Id).ToList();
            int squadCount = clanPlatoons.Count;
            int charCount = clanPlatoons.Sum(p => p.Characters.Count);
            int rockCount = CountClanRocks(clan.Rocks);
            var members = accounts
                .Where(a => string.Equals(a.TargetFactionId, clan.Id, StringComparison.Ordinal))
                .Select(a => a.DisplayName)
                .ToList();

            summaries.Add(new CoopMigratedClan(
                clan.Id,
                clan.Name,
                clan.FactionName,
                clan.Money,
                squadCount,
                charCount,
                clan.Outposts.Count,
                clan.Sites.Count,
                clan.Properties.Count,
                rockCount,
                members));
        }

        return summaries;
    }

    static int CountClanRocks(SaveKeys? rocks)
    {
        if (rocks is null) return 0;
        int n = 0;
        while (rocks.Strings.ContainsKey("meitou rock" + n.ToString(CultureInfo.InvariantCulture)))
            n++;
        return n;
    }

    static int ReadCameraSquadAiMask(FcsRecord camera)
    {
        ReadOnlySpan<(int Bit, string Key)> keys =
        [
            (1, "ditch"),
            (2, "sleep"),
            (4, "sit"),
            (8, "heal"),
            (16, "help"),
            (32, "rescue"),
            (64, "share"),
            (128, "feed"),
            (256, "shootfirst"),
            (512, "meitou heal neutrals"),
            (1024, "meitou heal all"),
            (2048, "meitou skip carried"),
        ];

        int mask = DefaultSquadAiMask;
        foreach (var (bit, key) in keys)
        {
            if (camera.Bools.TryGetValue(key, out bool on))
                mask = on ? mask | bit : mask & ~bit;
        }

        return mask;
    }

    static List<string> ToRepeatedSaveIds(IReadOnlyList<string> rawCompleted, out Dictionary<string, int> counts)
    {
        counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<string>(rawCompleted.Count);
        foreach (string raw in rawCompleted)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            int rep = counts.GetValueOrDefault(raw);
            counts[raw] = rep + 1;
            result.Add(FormatResearchCopyId(raw, rep));
        }

        return result;
    }

    static string FormatResearchCopyId(string id, int repetition) =>
        repetition < 1 ? id : $"{id}.{(repetition + 1).ToString(CultureInfo.InvariantCulture)}";

    static bool TryParseCampInstance(string raw, out int site, out string townId)
    {
        site = 0;
        townId = "";
        string trimmed = raw.StartsWith(CampInstancePrefix, StringComparison.Ordinal)
            ? raw[CampInstancePrefix.Length..]
            : raw;
        int colon = trimmed.IndexOf(':');
        if (colon <= 0 || colon >= trimmed.Length - 1) return false;
        if (!int.TryParse(trimmed.AsSpan(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out site))
            return false;

        townId = trimmed[(colon + 1)..];
        return townId.Length > 0;
    }

    static float ReadMatrixFloat(IReadOnlyList<float> flat, int stride, int row, int col)
    {
        int idx = row * stride + col;
        return (uint)idx < (uint)flat.Count ? flat[idx] : 0f;
    }

    static bool ReadMatrixBool(IReadOnlyList<bool> flat, int stride, int row, int col)
    {
        int idx = row * stride + col;
        return (uint)idx < (uint)flat.Count && flat[idx];
    }

    static int NextRecordId(SaveFile file)
    {
        int highest = file.Records.Count == 0 ? 0 : file.Records.Max(r => r.Id);
        file.Data.NextId = Math.Max(file.Data.NextId, highest) + 1;
        return file.Data.NextId;
    }

    static void ClearNumberedStrings(FcsRecord record, string prefix)
    {
        for (int k = 0; record.Strings.Remove(prefix + k.ToString(CultureInfo.InvariantCulture)); k++)
        {
        }
    }

    static void ClearNumberedFloats(FcsRecord record, string prefix)
    {
        for (int k = 0; record.Floats.Remove(prefix + k.ToString(CultureInfo.InvariantCulture)); k++)
        {
        }
    }

    #endregion

    #region Report Serialization

    static void WriteMigrationReport(string path, CoopMigrationReport report)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

        w.WriteStartObject();
        w.WriteString("sourceCheckpoint", report.SourceCheckpoint);
        w.WriteString("targetSaveDirectory", report.TargetSaveDirectory);
        w.WriteString("migratedUtc", report.MigratedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        w.WriteNumber("legacySchemaVersion", report.LegacySchemaVersion);
        w.WriteString("hostFactionId", report.HostFactionId);
        w.WriteString("hostDisplayName", report.HostDisplayName);
        w.WriteNumber("hostMoney", report.HostMoney);
        w.WriteNumber("hostSquadCount", report.HostSquadCount);
        w.WriteNumber("hostCharacterCount", report.HostCharacterCount);
        w.WriteNumber("preservedRuntimeNpcFactions", report.PreservedRuntimeNpcFactions);

        w.WriteStartArray("accounts");
        foreach (var a in report.Accounts)
        {
            w.WriteStartObject();
            w.WriteNumber("coopPlayerId", a.CoopPlayerId);
            w.WriteString("displayName", a.DisplayName);
            if (a.AccountProvider is not null) w.WriteString("provider", a.AccountProvider);
            if (a.AccountSubject is not null) w.WriteString("subject", a.AccountSubject);
            w.WriteNumber("oldFactionIndex", a.OldFactionIndex);
            w.WriteString("oldFactionId", a.OldFactionId);
            w.WriteString("targetFactionId", a.TargetFactionId);
            w.WriteBoolean("isHostFaction", a.IsHostFaction);
            if (a.BoundPlayerKey is not null) w.WriteString("boundPlayerKey", a.BoundPlayerKey);
            w.WriteNumber("controlledCharacters", a.ControlledCharacters);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        w.WriteStartArray("clans");
        foreach (var c in report.Clans)
        {
            w.WriteStartObject();
            w.WriteString("clanId", c.ClanId);
            w.WriteString("name", c.Name);
            if (c.FactionName is not null) w.WriteString("factionName", c.FactionName);
            w.WriteNumber("money", c.Money);
            w.WriteNumber("squadCount", c.SquadCount);
            w.WriteNumber("characterCount", c.CharacterCount);
            w.WriteNumber("outpostCount", c.OutpostCount);
            w.WriteNumber("siteCount", c.SiteCount);
            w.WriteNumber("propertyCount", c.PropertyCount);
            w.WriteNumber("rockCount", c.RockCount);
            w.WriteStartArray("memberAccounts");
            foreach (string m in c.MemberAccounts) w.WriteStringValue(m);
            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();

        w.WriteStartArray("bindings");
        foreach (var b in report.Bindings)
        {
            w.WriteStartObject();
            w.WriteString("player", b.PlayerId);
            w.WriteString("faction", b.Faction);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        w.WriteStartArray("treaties");
        foreach (var t in report.Treaties)
        {
            w.WriteStartObject();
            w.WriteString("a", t.A);
            w.WriteString("b", t.B);
            w.WriteNumber("treaty", (int)t.Treaty);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    #endregion

    #region Legacy PlayerRegistrySave JSON Parser (Schemas 2..11)

    sealed record LegacyFactionDef(string Id, string Name, string Template);
    sealed record LegacyCatalogue(int Version, int ContentCount, IReadOnlyList<LegacyFactionDef> Factions);
    sealed record LegacyDiplomacy(
        int Version,
        IReadOnlyList<string> Factions,
        IReadOnlyList<float> Relations,
        IReadOnlyList<bool> Coexistence,
        IReadOnlyList<bool> Wars,
        IReadOnlyList<int> Ranks,
        IReadOnlyList<float> GlobalTrust,
        int PlayerFaction);
    sealed record LegacyAccountId(string Provider, string Subject);
    sealed record LegacyMembership(int Faction, int Permissions, ulong Revision);
    sealed record LegacyPlayer(
        ulong Id,
        int ViewedFaction,
        IReadOnlyList<LegacyMembership> Memberships,
        LegacyAccountId? Account,
        string? DisplayName);
    sealed record LegacyControl(ulong PlayerId, ulong Entity, int Faction, ulong Revision);
    sealed record LegacyRank(int Faction, int Rank);
    sealed record LegacyResearchQueueItem(string Id, float Seconds);
    sealed record LegacyResearch(
        IReadOnlyList<string> Completed,
        IReadOnlyList<LegacyResearchQueueItem> Queue,
        IReadOnlyList<string> Paid);
    sealed record LegacyFactionResources(
        int Faction,
        long Money,
        string? Name,
        IReadOnlyList<LegacyRank> Ranks,
        LegacyResearch Research);
    sealed record LegacyParty(IReadOnlyList<ulong> Members);
    sealed record LegacyPlayerMap(
        ulong PlayerId,
        IReadOnlyList<(string Instance, int Flags)> Towns,
        IReadOnlyList<(string Instance, int Flags)> Camps,
        IReadOnlyList<int> KnownFactions);

    sealed record LegacyRegistryDoc(
        int Version,
        LegacyCatalogue? Catalogue,
        LegacyDiplomacy? Diplomacy,
        IReadOnlyList<LegacyPlayer> Players,
        IReadOnlyList<LegacyControl> Controls,
        IReadOnlyList<int> PlayerOwnedFactions,
        IReadOnlyList<LegacyFactionResources> Resources,
        IReadOnlyList<LegacyParty> Parties,
        IReadOnlyList<LegacyPlayerMap> PlayerMaps);

    static LegacyRegistryDoc ParseLegacyRegistry(byte[] utf8Json)
    {
        using var doc = JsonDocument.Parse(utf8Json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Legacy Coop metadata must be a JSON object.");

        int version = ReadInt(root, "Version", 11);
        if (version is < 2 or > 11)
            throw new InvalidDataException($"Unsupported legacy Coop PlayerRegistrySave schema version {version} (expected 2..11).");

        LegacyCatalogue? catalogue = null;
        if (TryGetProp(root, "Catalogue", out var catEl) && catEl.ValueKind == JsonValueKind.Object)
        {
            var defs = new List<LegacyFactionDef>();
            if (TryGetProp(catEl, "Factions", out var facsEl) && facsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in facsEl.EnumerateArray())
                    defs.Add(new LegacyFactionDef(ReadStr(item, "Id") ?? "", ReadStr(item, "Name") ?? "", ReadStr(item, "Template") ?? ""));
            }

            catalogue = new LegacyCatalogue(ReadInt(catEl, "Version", 1), ReadInt(catEl, "ContentCount", defs.Count), defs);
        }

        LegacyDiplomacy? diplomacy = null;
        if (TryGetProp(root, "Diplomacy", out var dipEl) && dipEl.ValueKind == JsonValueKind.Object)
        {
            diplomacy = new LegacyDiplomacy(
                ReadInt(dipEl, "Version", 1),
                ReadStringArray(dipEl, "Factions"),
                ReadFloatArray(dipEl, "Relations"),
                ReadBoolArray(dipEl, "Coexistence"),
                ReadBoolArray(dipEl, "Wars"),
                ReadIntArray(dipEl, "Ranks"),
                ReadFloatArray(dipEl, "GlobalTrust"),
                ReadInt(dipEl, "PlayerFaction", 0));
        }

        var players = new List<LegacyPlayer>();
        var controls = new List<LegacyControl>();
        var playerOwnedFactions = new List<int>();
        if (TryGetProp(root, "Authority", out var authEl) && authEl.ValueKind == JsonValueKind.Object)
        {
            playerOwnedFactions.AddRange(ReadIntArray(authEl, "PlayerOwnedFactions"));

            if (TryGetProp(authEl, "Players", out var plArr) && plArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in plArr.EnumerateArray())
                {
                    ulong pid = ReadWrappedUlong(item, "Id");
                    int viewed = ReadInt(item, "ViewedFaction", -1);
                    var memberships = new List<LegacyMembership>();
                    if (TryGetProp(item, "Memberships", out var memArr) && memArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in memArr.EnumerateArray())
                        {
                            memberships.Add(new LegacyMembership(
                                ReadInt(m, "Faction", -1),
                                ReadInt(m, "Permissions", 0),
                                ReadUlong(m, "Revision", 0)));
                        }
                    }

                    LegacyAccountId? account = null;
                    if (TryGetProp(item, "Account", out var accEl) && accEl.ValueKind == JsonValueKind.Object)
                    {
                        string? prov = ReadStr(accEl, "Provider");
                        string? subj = ReadStr(accEl, "Subject");
                        if (!string.IsNullOrEmpty(prov) || !string.IsNullOrEmpty(subj))
                            account = new LegacyAccountId(prov ?? "", subj ?? "");
                    }

                    players.Add(new LegacyPlayer(pid, viewed, memberships, account, ReadStr(item, "DisplayName")));
                }
            }

            if (TryGetProp(authEl, "Controls", out var ctrlArr) && ctrlArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in ctrlArr.EnumerateArray())
                {
                    controls.Add(new LegacyControl(
                        ReadWrappedUlong(c, "Player"),
                        ReadWrappedUlong(c, "Entity"),
                        ReadInt(c, "Faction", -1),
                        ReadUlong(c, "Revision", 0)));
                }
            }
        }

        var resources = new List<LegacyFactionResources>();
        if (TryGetProp(root, "Resources", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in resArr.EnumerateArray())
            {
                var ranks = new List<LegacyRank>();
                if (TryGetProp(r, "Ranks", out var rkArr) && rkArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rk in rkArr.EnumerateArray())
                        ranks.Add(new LegacyRank(ReadInt(rk, "Faction", -1), ReadInt(rk, "Rank", 0)));
                }

                var research = new LegacyResearch([], [], []);
                if (TryGetProp(r, "Research", out var rsEl) && rsEl.ValueKind == JsonValueKind.Object)
                {
                    var queue = new List<LegacyResearchQueueItem>();
                    if (TryGetProp(rsEl, "Queue", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var q in qArr.EnumerateArray())
                        {
                            string? qid = ReadStr(q, "Id");
                            if (!string.IsNullOrEmpty(qid))
                                queue.Add(new LegacyResearchQueueItem(qid, ReadFloat(q, "Seconds", 0f)));
                        }
                    }

                    research = new LegacyResearch(
                        ReadStringArray(rsEl, "Completed"),
                        queue,
                        ReadStringArray(rsEl, "Paid"));
                }

                resources.Add(new LegacyFactionResources(
                    ReadInt(r, "Faction", -1),
                    ReadLong(r, "Money", 0),
                    ReadStr(r, "Name"),
                    ranks,
                    research));
            }
        }

        var parties = new List<LegacyParty>();
        if (TryGetProp(root, "Parties", out var partiesObj))
        {
            JsonElement partyArr = partiesObj;
            if (partiesObj.ValueKind == JsonValueKind.Object)
                TryGetProp(partiesObj, "Parties", out partyArr);

            if (partyArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in partyArr.EnumerateArray())
                {
                    var members = new List<ulong>();
                    if (TryGetProp(p, "Members", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in mArr.EnumerateArray())
                        {
                            ulong val = UnwrapUlong(m);
                            if (val != 0) members.Add(val);
                        }
                    }

                    if (members.Count > 0) parties.Add(new LegacyParty(members));
                }
            }
        }

        var playerMaps = new List<LegacyPlayerMap>();
        if (TryGetProp(root, "PlayerMaps", out var pmArr) && pmArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var pm in pmArr.EnumerateArray())
            {
                ulong pid = ReadWrappedUlong(pm, "Player");
                playerMaps.Add(new LegacyPlayerMap(
                    pid,
                    ReadPlaces(pm, "Towns"),
                    ReadPlaces(pm, "Camps"),
                    ReadIntArray(pm, "Factions")));
            }
        }

        return new LegacyRegistryDoc(
            version,
            catalogue,
            diplomacy,
            players,
            controls,
            playerOwnedFactions,
            resources,
            parties,
            playerMaps);
    }

    static List<(string Instance, int Flags)> ReadPlaces(JsonElement parent, string propName)
    {
        var list = new List<(string, int)>();
        if (!TryGetProp(parent, propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            string? inst = ReadStr(item, "Instance");
            int flags = ReadInt(item, "Flags", 0);
            if (!string.IsNullOrEmpty(inst) && flags != 0)
                list.Add((inst, flags));
        }

        return list;
    }

    static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    static string? ReadStr(JsonElement obj, string name) =>
        TryGetProp(obj, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static int ReadInt(JsonElement obj, string name, int fallback) =>
        TryGetProp(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : fallback;

    static long ReadLong(JsonElement obj, string name, long fallback) =>
        TryGetProp(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : fallback;

    static ulong ReadUlong(JsonElement obj, string name, ulong fallback) =>
        TryGetProp(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out ulong n) ? n : fallback;

    static float ReadFloat(JsonElement obj, string name, float fallback) =>
        TryGetProp(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out float n) ? n : fallback;

    static ulong ReadWrappedUlong(JsonElement obj, string name) =>
        TryGetProp(obj, name, out var v) ? UnwrapUlong(v) : 0UL;

    static ulong UnwrapUlong(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out ulong direct)) return direct;
        if (v.ValueKind == JsonValueKind.Object && TryGetProp(v, "Value", out var inner)
            && inner.ValueKind == JsonValueKind.Number && inner.TryGetUInt64(out ulong wrapped))
        {
            return wrapped;
        }

        return 0UL;
    }

    static List<string> ReadStringArray(JsonElement obj, string name)
    {
        var list = new List<string>();
        if (TryGetProp(obj, name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    list.Add(s);
            }
        }

        return list;
    }

    static List<int> ReadIntArray(JsonElement obj, string name)
    {
        var list = new List<int>();
        if (TryGetProp(obj, name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n))
                    list.Add(n);
            }
        }

        return list;
    }

    static List<float> ReadFloatArray(JsonElement obj, string name)
    {
        var list = new List<float>();
        if (TryGetProp(obj, name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out float n))
                    list.Add(n);
            }
        }

        return list;
    }

    static List<bool> ReadBoolArray(JsonElement obj, string name)
    {
        var list = new List<bool>();
        if (TryGetProp(obj, name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    list.Add(item.GetBoolean());
            }
        }

        return list;
    }

    #endregion
}
