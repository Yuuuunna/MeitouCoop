using System.Security.Cryptography;
using System.Text;
using Meitou.Content;
using Meitou.Data.World;

namespace Meitou.Data.Parity;

/// <summary>
/// The SHA-256 digests of one mod's files, which make its <see cref="ModParityEntry"/>: the data file, the <c>leveldata</c> folder, the <c>.xml</c>
/// collision files, the Lua scripts and, of a non-server-only code mod, its DLLs and manifest. Reads the mod's folder alone, so a downloaded mod can
/// be checked before it is enabled (<see cref="ModSyncVerifier"/>). Other files (textures, meshes, sounds) do not change the simulation and are not
/// read.
/// </summary>
static class ModFolderDigests
{
    /// <summary>
    /// The digest recorded for a file that could not be read, so a mod with a locked file differs from the server's.
    /// </summary>
    const string Unreadable = "unreadable";

    /// <summary>
    /// The extensions of the programs a code mod's folder holds (the manifest's <c>assemblies</c>, and native libraries beside them, which its load
    /// context takes by any name in the folder: <c>libfoo.so.1</c> too, see <see cref="IsProgram"/>).
    /// </summary>
    static readonly string[] ProgramExtensions = [".dll", ".so", ".dylib"];

    /// <summary>
    /// The entry of the mod <paramref name="mod"/>; when <paramref name="includeCode"/> is false (a hybrid server-only code mod whose data assets
    /// remain client-visible without its C# assemblies), omits <see cref="ModParityEntry.CodeFiles"/> and marks <see cref="ModParityEntry.HasCode"/>
    /// false.
    /// </summary>
    public static ModParityEntry ForMod(ModInfo mod, bool includeCode = true)
    {
        bool hasClientCode = includeCode && mod.HasCode;
        var files = Classify(mod, hasClientCode);
        var level = Digests(files.Level);
        var collision = Digests(files.Collision);
        return new ModParityEntry(mod.Name, ModParityKind.Mod, WorkshopItem.IdOf(mod) ?? 0, hasClientCode, FileDigest(mod.Path),
            Group(level), Group(collision), Digests(files.Scripts), Digests(files.Code));
    }

    /// <summary>
    /// The entry of the core file <paramref name="name"/> at <paramref name="path"/>.
    /// </summary>
    public static ModParityEntry ForCore(string name, string path) =>
        new(name, ModParityKind.Core, 0, false, FileDigest(path), ModFileGroup.None, ModFileGroup.None, [], []);

    /// <summary>
    /// Whether <paramref name="mod"/> carries any client-affecting non-code data files: at least one FCS record in its <c>.mod</c> file, or any
    /// <c>leveldata</c>, <c>.xml</c> collision, or <c>.lua</c> script file.
    /// </summary>
    public static bool HasClientDataPayload(ModInfo mod)
    {
        var files = Classify(mod, includeCode: false);
        if (files.Level.Count > 0 || files.Collision.Count > 0 || files.Scripts.Count > 0) return true;
        return HasModFileRecords(mod.Path);
    }

    /// <summary>
    /// Reads the FCS header of <paramref name="modFilePath"/> (types 15..17) to check whether it defines or modifies at least one record. Empty 0-byte
    /// stub <c>.mod</c> files carry zero records; unreadable or malformed non-empty files return true so they are never silently omitted from parity.
    /// </summary>
    static bool HasModFileRecords(string modFilePath)
    {
        try
        {
            if (!File.Exists(modFilePath)) return false;

            using var stream = new FileStream(modFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length == 0) return false;

            using var r = new BinaryReader(stream);
            int type = r.ReadInt32();
            if (type == 16)
            {
                r.ReadInt32(); // version
                for (int i = 0; i < 4; i++)
                {
                    uint len = r.ReadUInt32();
                    stream.Seek(len, SeekOrigin.Current);
                }
            }
            else if (type == 17)
            {
                uint headerLen = r.ReadUInt32();
                stream.Seek(headerLen, SeekOrigin.Current);
            }
            else if (type != 15)
            {
                return true;
            }

            r.ReadInt32(); // next numeric id
            int recordCount = r.ReadInt32();
            return recordCount > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return true;
        }
    }

    /// <summary>
    /// The SHA-256 of the file at <paramref name="path"/>, lower-case hex; empty when there is no such file, <see cref="Unreadable"/> when it cannot be read.
    /// </summary>
    public static string FileDigest(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unreadable;
        }
    }

    /// <summary>
    /// Whether a file of a code mod's folder is a program: a DLL or a native library (<c>.so</c> with a version suffix too).
    /// </summary>
    static bool IsProgram(string name) =>
        ProgramExtensions.Contains(Path.GetExtension(name).ToLowerInvariant()) || name.Contains(".so.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A file of a mod: its path relative to the mod's folder (forward slashes) and its full path.
    /// </summary>
    readonly record struct ModFile(string Path, string Full);

    /// <summary>
    /// The files of a mod's folder that count, by list.
    /// </summary>
    sealed class ModFileSets
    {
        /// <summary>
        /// The <c>leveldata</c> folder's files.
        /// </summary>
        public readonly List<ModFile> Level = [];

        /// <summary>
        /// The <c>.xml</c> files outside it.
        /// </summary>
        public readonly List<ModFile> Collision = [];

        /// <summary>
        /// The Lua scripts.
        /// </summary>
        public readonly List<ModFile> Scripts = [];

        /// <summary>
        /// A code mod's programs and manifest.
        /// </summary>
        public readonly List<ModFile> Code = [];
    }

    /// <summary>
    /// The files of the mod's folder that count, sorted into their lists.
    /// </summary>
    static ModFileSets Classify(ModInfo mod, bool includeCode)
    {
        var sets = new ModFileSets();
        foreach (var file in FilesOf(mod.Folder))
        {
            string extension = Path.GetExtension(file.Path).ToLowerInvariant();
            bool root = !file.Path.Contains('/');
            if (file.Path.StartsWith(WorldLevelData.ModDirectory + "/", StringComparison.OrdinalIgnoreCase)) sets.Level.Add(file);
            else if (extension == ".lua") sets.Scripts.Add(file);
            else if (extension == ".xml") sets.Collision.Add(file);
            else if (includeCode && root && (IsProgram(file.Path) || file.Path == ModList.CodeManifestFile)) sets.Code.Add(file);
        }

        return sets;
    }

    /// <summary>
    /// Every file under <paramref name="folder"/> but links, in ordinal path order.
    /// </summary>
    static IEnumerable<ModFile> FilesOf(string folder)
    {
        var links = FileAttributes.ReparsePoint;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = links };
        return Directory.EnumerateFiles(folder, "*", options)
            .Select(full => new ModFile(Path.GetRelativePath(folder, full).Replace('\\', '/'), full))
            .OrderBy(f => f.Path, StringComparer.Ordinal);
    }

    /// <summary>
    /// The digest of each file, in the list's order.
    /// </summary>
    static ModFileDigest[] Digests(List<ModFile> files)
    {
        var digests = new ModFileDigest[files.Count];
        Parallel.For(0, files.Count, i => digests[i] = new ModFileDigest(files[i].Path, FileDigest(files[i].Full)));
        return digests;
    }

    /// <summary>
    /// One digest over the files' paths and digests.
    /// </summary>
    static ModFileGroup Group(ModFileDigest[] files)
    {
        var text = new StringBuilder();
        foreach (var file in files) text.Append(file.Path).Append('\0').Append(file.Digest).Append('\n');

        return new ModFileGroup(files.Length, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
    }
}
