using System.Globalization;
using Meitou.Data.Save;

static class SaveArchiveTool
{
    public static int Compress(string[] args)
    {
        if (args is not [var saveDir, var archivesRoot])
        {
            Console.Error.WriteLine("usage: meitou-tools save-compress <save-dir> <archives-root>");
            return 2;
        }

        try
        {
            var info = SaveArchiveStore.CreateArchive(saveDir, archivesRoot);
            double ratio = info.UncompressedBytes > 0
                ? (double)info.CompressedBytes / info.UncompressedBytes * 100.0
                : 100.0;
            Console.WriteLine($"Archived '{info.Manifest.SaveName}' -> {info.DirectoryPath}");
            Console.WriteLine($"  files: {info.Manifest.Files.Count}, raw: {FormatBytes(info.UncompressedBytes)}, "
                + $"packed: {FormatBytes(info.CompressedBytes)} ({ratio:F1}%), sha256: {info.Manifest.ArchiveSha256}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"save-compress failed: {ex.Message}");
            return 1;
        }
    }

    public static int Extract(string[] args)
    {
        if (args is not [var archiveDir, var targetSaveDir])
        {
            Console.Error.WriteLine("usage: meitou-tools save-extract <archive-dir> <target-save-dir>");
            return 2;
        }

        try
        {
            var manifest = SaveArchiveStore.ExtractToDirectory(archiveDir, targetSaveDir);
            Console.WriteLine($"Extracted '{manifest.SaveName}' ({manifest.Kind}, {manifest.Files.Count} files) -> {Path.GetFullPath(targetSaveDir)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"save-extract failed: {ex.Message}");
            return 1;
        }
    }

    public static int Prune(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: meitou-tools save-prune <archives-root> [--max-gib 2]");
            return 2;
        }

        string archivesRoot = args[0];
        double maxGiB = SaveArchiveRetention.DefaultMaxSizeGiB;

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--max-gib" && i + 1 < args.Length)
            {
                if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out maxGiB) || maxGiB < 0)
                {
                    Console.Error.WriteLine("--max-gib expects a non-negative number (0 disables pruning).");
                    return 2;
                }
            }
            else
            {
                Console.Error.WriteLine($"unknown option '{args[i]}'; usage: meitou-tools save-prune <archives-root> [--max-gib 2]");
                return 2;
            }
        }

        try
        {
            var result = SaveArchiveRetention.Prune(archivesRoot, maxGiB);
            Console.WriteLine($"Pruned '{Path.GetFullPath(archivesRoot)}' (target {maxGiB.ToString("0.##", CultureInfo.InvariantCulture)} GiB): "
                + $"kept {result.KeptCount} ({FormatBytes(result.KeptBytes)}), deleted {result.DeletedCount} ({FormatBytes(result.FreedBytes)} freed)");
            foreach (string deleted in result.DeletedDirectories)
                Console.WriteLine($"  removed {Path.GetFileName(deleted)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"save-prune failed: {ex.Message}");
            return 1;
        }
    }

    public static int MigrateCoopSave(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: meitou-tools migrate-coop-save <checkpoint-path> <target-save-dir> "
                + "[--host-account <name>] [--bind <account>=<key_hex>]...");
            return 2;
        }

        string checkpointPath = args[0];
        string targetSaveDir = args[1];
        string? hostAccount = null;
        var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--host-account" when i + 1 < args.Length:
                    hostAccount = args[++i];
                    break;
                case "--bind" when i + 1 < args.Length:
                    string spec = args[++i];
                    int eq = spec.IndexOf('=');
                    if (eq <= 0 || eq == spec.Length - 1)
                    {
                        Console.Error.WriteLine($"invalid --bind '{spec}': expected <account>=<key_hex>");
                        return 2;
                    }

                    bindings[spec[..eq].Trim()] = spec[(eq + 1)..].Trim();
                    break;
                default:
                    Console.Error.WriteLine($"unknown or incomplete option '{args[i]}'");
                    return 2;
            }
        }

        try
        {
            var report = CoopCheckpointMigrator.Migrate(
                checkpointPath,
                targetSaveDir,
                new CoopMigrationOptions
                {
                    HostAccount = hostAccount,
                    AccountBindings = bindings,
                });

            Console.WriteLine($"Migrated Coop checkpoint (schema v{report.LegacySchemaVersion}) -> {report.TargetSaveDirectory}");
            Console.WriteLine($"  host faction: {report.HostDisplayName} ({report.HostFactionId}), "
                + $"{report.HostMoney} cats, {report.HostSquadCount} squad(s), {report.HostCharacterCount} character(s)");
            Console.WriteLine($"  clans migrated: {report.Clans.Count}, treaties: {report.Treaties.Count}, "
                + $"bindings: {report.Bindings.Count}, runtime NPC factions preserved: {report.PreservedRuntimeNpcFactions}");

            foreach (var clan in report.Clans)
            {
                string members = clan.MemberAccounts.Count > 0 ? string.Join(", ", clan.MemberAccounts) : "unassigned";
                Console.WriteLine($"    {clan.ClanId,-8} {clan.Name,-22} {clan.Money,9} cats  "
                    + $"{clan.SquadCount} squad(s), {clan.CharacterCount} char(s), {clan.OutpostCount} outpost(s), "
                    + $"{clan.SiteCount} site(s), {clan.PropertyCount} house(s), {clan.RockCount} rock(s)  [{members}]");
            }

            foreach (var acc in report.Accounts)
            {
                string keyNote = acc.BoundPlayerKey is not null ? $" -> bound {acc.BoundPlayerKey}" : "";
                Console.WriteLine($"  account {acc.DisplayName} (#{acc.CoopPlayerId}) -> {acc.TargetFactionId}{keyNote}");
            }

            Console.WriteLine($"  report: {Path.Combine(report.TargetSaveDirectory, CoopCheckpointMigrator.MigrationReportFileName)}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
                                       or System.Text.Json.JsonException or Meitou.Data.Fcs.FcsFormatException)
        {
            Console.Error.WriteLine($"migrate-coop-save failed: {ex.Message}");
            return 1;
        }
    }

    static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):F2} GiB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):F2} MiB",
        >= 1024L => $"{bytes / 1024.0:F1} KiB",
        _ => $"{bytes} B",
    };
}
