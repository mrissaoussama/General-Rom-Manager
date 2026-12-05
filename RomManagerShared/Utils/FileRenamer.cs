using Microsoft.Extensions.Logging;
using RomManagerShared.Base;
using RomManagerShared.Utils.Disc;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace RomManagerShared.Utils;

/// <summary>Result of a single rename operation (real or dry-run).</summary>
public sealed record RenameResult(
    string SourcePath,
    string DestinationPath,
    bool Success,
    bool WasDryRun,
    string? ErrorMessage = null)
{
    /// <summary>Track files of a .cue/.gdi set renamed with the sheet (full paths), empty otherwise.</summary>
    public IReadOnlyList<(string From, string To)> TrackRenames { get; init; } = [];

    public bool Changed => !string.Equals(SourcePath, DestinationPath, StringComparison.Ordinal);
}

public partial class FileRenamer
{
    // Invalid on Windows and FAT/exFAT (SD cards), whatever OS renames the file: ROMs get copied to those.
    private static readonly char[] _invalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*',
        .. Enumerable.Range(0, 32).Select(i => (char)i)];

    // Windows device names: "CON.nsp" cannot be opened there.
    private static readonly HashSet<string> _reservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private const int MaxFileNameLength = 255;

    /// <summary>The error a rename reports when the template gives an empty name.</summary>
    public const string EmptyNameError = "The template gives an empty file name";

    /// <summary>The template names the title, but no name is known for it (no title database entry): the name is kept.</summary>
    public const string NoTitleNameError = "No title name known for it: name kept";

    // The template has {TitleName} and none of the roms has a name: renaming would drop the name the file has.
    private static bool LacksTitleName(IEnumerable<Rom> roms, string template) =>
        NormalizeTemplate(template).Contains("{TitleName}", StringComparison.OrdinalIgnoreCase)
        && roms.All(r => r.Titles is not { Count: > 0 } titles || titles.All(t => IsNoName(t.Value)));

    // No name, or only an ID standing in for one ("00050000-10143500").
    private static bool IsNoName(string? title) => string.IsNullOrWhiteSpace(title) || IdOnlyRegex().IsMatch(title);

    [GeneratedRegex(@"^[0-9A-Fa-f]{8}-?[0-9A-Fa-f]{8}$")]
    private static partial Regex IdOnlyRegex();

    /// <summary>The error a rename reports when the template has a placeholder the rom does not know.</summary>
    public const string UnknownPlaceholderError = "Unknown placeholder";

    /// <summary>Placeholders every rom understands (the rename dialog shows these).</summary>
    public static readonly IReadOnlyList<string> GeneralPlaceholders =
    [
        "{TitleName}", "{TitleID}", "{Region}", "{Version}", "{Publisher}", "{Developer}", "{ReleaseDate}", "{Year}",
        "{Platform}", "{ProductCode}", "{Size}", "{Genres}", "{Players}", "{Languages}", "{Type}", "{MinFirmware}",
        "{DLCCount}", "{FileName}",
    ];

    /// <summary>
    /// Placeholders of a title folder's template (<see cref="GenerateFolderName"/>): the general ones about the title,
    /// and {NoGame} ("No Game" when the folder holds only the update and/or DLC).
    /// </summary>
    public static readonly IReadOnlyList<string> FolderPlaceholders =
    [
        "{TitleName}", "{TitleID}", "{Region}", "{Version}", "{DLCCount}", "{NoGame}", "{Publisher}", "{Developer}",
        "{ReleaseDate}", "{Year}", "{Platform}", "{Genres}", "{Players}", "{Languages}", "{MinFirmware}",
    ];

    /// <summary>The folder template used when none is set.</summary>
    public const string DefaultFolderTemplate = "[{TitleID}] {TitleName} [v{Version}] [{DLCCount} DLC] [{NoGame}]";

    /// <summary>What {NoGame} gives for a folder without its base game.</summary>
    public const string NoGameText = "No Game";

    // Spellings of the general placeholders that the grid uses as column names ("Product Code", "Min Firmware"...).
    private static readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Title"] = "TitleName", ["Name"] = "TitleName", ["MinimumFirmware"] = "MinFirmware",
        ["NumberOfPlayers"] = "Players", ["RomType"] = "Type", ["Regions"] = "Region",
    };

    // ── Public API ────────────────────────────────────────────────────────

    /// <summary>The error a rename reports for a folder that is not where the console's layout wants it.</summary>
    public const string MisplacedError = "Not in the console's folder layout: use \"Fix folder names\" first";

    /// <summary>
    /// Preview renames without touching any files. <paramref name="library"/> (every rom of the console) names the
    /// folders of whole titles by all their roms, not only the selected ones. <paramref name="folderFormat"/> names
    /// title folders (null: <paramref name="formatString"/>); single-title folders (a Wii U dump) use the file template.
    /// </summary>
    public static IReadOnlyList<RenameResult> PreviewRenames(IEnumerable<Rom> romList, string formatString,
        IReadOnlyList<Rom>? library = null, string? folderFormat = null)
        => RenameCore(romList, formatString, dryRun: true, logger: null, library, folderFormat);

    /// <summary>
    /// Rename files synchronously.  Prefer the async overload for UI use.
    /// </summary>
    public static IReadOnlyList<RenameResult> RenameFiles(
        IEnumerable<Rom> romList,
        string formatString,
        ILogger? logger = null,
        IReadOnlyList<Rom>? library = null,
        string? folderFormat = null)
        => RenameCore(romList, formatString, dryRun: false, logger, library, folderFormat);

    /// <summary>
    /// Rename files asynchronously with cancellation support.
    /// </summary>
    public static Task<IReadOnlyList<RenameResult>> RenameFilesAsync(
        IEnumerable<Rom> romList,
        string formatString,
        ILogger? logger = null,
        CancellationToken ct = default,
        IReadOnlyList<Rom>? library = null,
        string? folderFormat = null)
        => Task.Run(() => RenameCore(romList, formatString, dryRun: false, logger, library, folderFormat, ct), ct);

    /// <summary>What <see cref="RenameFilesAsync"/> would do, without touching any file.</summary>
    public static IReadOnlyList<RenameResult> PreviewRename(IEnumerable<Rom> romList, string formatString,
        IReadOnlyList<Rom>? library = null, string? folderFormat = null)
        => RenameCore(romList, formatString, dryRun: true, logger: null, library, folderFormat);

    /// <summary>
    /// The roms a rename of <paramref name="roms"/> can move besides them: the other roms in the title folders it
    /// renames (the update and DLC next to a selected game), so undo can put them back too.
    /// </summary>
    public static IReadOnlyList<Rom> AffectedRoms(IReadOnlyList<Rom> roms, IReadOnlyList<Rom> library)
    {
        var folders = roms.Where(r => !string.IsNullOrEmpty(r.Path))
            .Select(r => FolderLayouts.GameFolder(r) ?? FolderLayouts.FileGameFolder(r, library))
            .OfType<string>().ToHashSet(FileUtils.PathComparer);
        if (folders.Count == 0) return roms;
        return [.. roms.Concat(library.Where(r => r.Path is not null && folders.Any(f => Volumes.IsUnder(r.Path!, f)))).Distinct()];
    }

    // ── Core implementation ───────────────────────────────────────────────

    private static IReadOnlyList<RenameResult> RenameCore(
        IEnumerable<Rom> romList,
        string formatString,
        bool dryRun,
        ILogger? logger,
        IReadOnlyList<Rom>? library,
        string? folderFormat,
        CancellationToken ct = default)
    {
        var results = new List<RenameResult>();
        var folderTemplate = string.IsNullOrWhiteSpace(folderFormat) ? formatString : folderFormat;

        if (romList is null)
        {
            logger?.LogWarning("RenameFiles: romList was null");
            return results;
        }

        var list = romList.Where(r => !string.IsNullOrEmpty(r.Path)).ToList();
        var all = library is { Count: > 0 } ? [.. library.Concat(list).Distinct()] : list;

        // A title folder out of place (a Vita DLC in <TitleID>/<label> without addcont/): renaming it would lose the name
        // the console needs. "Fix folder names" puts it back first.
        var misplaced = list.Where(r => r.IsFolderFormat && r is IFolderLayout l
                                        && l.RepairPath(Path.TrimEndingDirectorySeparator(RomUtils.GetRomBaseFolder(r))) is not null).ToList();
        foreach (var folder in misplaced.Select(RomUtils.GetRomBaseFolder).Distinct(FileUtils.PathComparer))
            results.Add(new RenameResult(folder, folder, false, dryRun, MisplacedError));
        list = [.. list.Except(misplaced)];

        // Folder-format roms are renamed by their game folder: renaming the marker file (code/app.xml,
        // sce_sys/param.sfo, default.xbe) would break the game.
        // A title in a console's installed layout (Vita app/PCSE00421) without a per-game folder yet gets one named by
        // the template (the layout folders keep their names, inside it); see FolderLayouts.
        var inLayout = list.Where(r => FolderLayouts.GameFolder(r) is null && r.IsFolderFormat && r is IFolderLayout layout
                                       && layout.LayoutPath(Path.TrimEndingDirectorySeparator(RomUtils.GetRomBaseFolder(r))) is not null).ToList();
        if (inLayout.Count > 0)
        {
            results.AddRange(RenameIntoGameFolders(inLayout, folderTemplate, dryRun, logger, all, ct));
            list = [.. list.Except(inLayout)];
        }

        // A title in a per-game folder is renamed by that folder, which holds the game, its update and DLC: they are
        // one group, named after the game.
        var romGroups = list
            .GroupBy(r => FolderLayouts.GameFolder(r) ?? (r.IsFolderFormat ? RomUtils.GetRomBaseFolder(r) : r.Path!), FileUtils.PathComparer);

        // Names given out by this run: a preview must see that two roms map to the same name, as the real run does
        // (where the first rename has already created the file).
        var claimed = new HashSet<string>(FileUtils.PathComparer);
        var renamedFolders = new HashSet<string>(FileUtils.PathComparer);
        foreach (var group in romGroups)
        {
            ct.ThrowIfCancellationRequested();
            var isFolder = Directory.Exists(group.Key);
            var result = isFolder
                ? ProcessFolder(group.Key, [.. group.OrderBy(r => r switch { Game => 0, Update => 1, DLC => 2, _ => 3 })], formatString, folderTemplate, dryRun, logger, claimed, all)
                : ProcessGroup(group.ToList(), formatString, dryRun, logger, claimed);
            if (result.Success && result.Changed) claimed.Add(result.DestinationPath);
            if (isFolder) renamedFolders.UnionWith([Path.TrimEndingDirectorySeparator(group.Key), result.DestinationPath]);
            results.Add(result);
        }

        // Files in their title's folder (a PS4 game with its update and DLC): the folder is named after the title too.
        // Done after the files, so a real run finds them under their new names.
        var fileFolders = list.Where(r => !r.IsFolderFormat)
            .Select(r => (Rom: r, Folder: FolderLayouts.FileGameFolder(r, all)))
            .Where(x => x.Folder is not null && !renamedFolders.Contains(x.Folder))
            .GroupBy(x => x.Folder!, FileUtils.PathComparer);
        foreach (var group in fileFolders)
        {
            ct.ThrowIfCancellationRequested();
            var id = RomRelations.BaseTitleId(group.First().Rom.TitleID);
            var titleRoms = all.Where(r => r.Path is not null && Volumes.IsUnder(r.Path, group.Key)
                                           && string.Equals(RomRelations.BaseTitleId(r.TitleID), id, StringComparison.Ordinal)).ToList();
            if (UnknownPlaceholders(titleRoms[0], folderTemplate) is [var unknown, ..])
            {
                results.Add(new RenameResult(group.Key, group.Key, false, dryRun, $"{UnknownPlaceholderError} {unknown}"));
                continue;
            }
            var result = MoveFolder(group.Key, GenerateFolderName(titleRoms, folderTemplate), all, dryRun, logger, claimed);
            if (result.Success && result.Changed) claimed.Add(result.DestinationPath);
            results.Add(result);
        }

        return results;
    }

    private static IEnumerable<RenameResult> RenameIntoGameFolders(List<Rom> roms, string formatString, bool dryRun, ILogger? logger,
        IReadOnlyList<Rom> all, CancellationToken ct)
    {
        if (UnknownPlaceholders(roms[0], formatString) is [var unknown, ..])
            return roms.Select(r => RomUtils.GetRomBaseFolder(r)).Distinct(FileUtils.PathComparer)
                .Select(f => new RenameResult(f, f, false, dryRun, $"{UnknownPlaceholderError} {unknown}")).ToList();
        var plan = FolderLayouts.PlanGroupByGame(roms, title => GenerateFolderName(TitleRoms(title, all), formatString));
        if (dryRun)
            return plan.Select(m => new RenameResult(m.From, m.To, m.WillMove, true, m.Skip)).ToList();
        ct.ThrowIfCancellationRequested();
        var (_, failed) = FolderLayouts.Execute(plan, ct);
        var errors = failed.ToDictionary(f => f.Path, f => f.Error, FileUtils.PathComparer);
        foreach (var move in plan.Where(m => m.WillMove && !errors.ContainsKey(m.From)))
            logger?.LogInformation("Moved '{Source}' → '{Dest}'", move.From, move.To);
        return plan.Select(m => m.WillMove
            ? errors.TryGetValue(m.From, out var error)
                ? new RenameResult(m.From, m.To, false, false, error)
                : new RenameResult(m.From, m.To, true, false)
            : new RenameResult(m.From, m.From, m.Skip is "Already in the game's folder", false, m.Skip)).ToList();
    }

    /// <summary>Every rom of <paramref name="all"/> with the title ID of <paramref name="title"/> (which are always in).</summary>
    public static IReadOnlyList<Rom> TitleRoms(IReadOnlyList<Rom> title, IEnumerable<Rom> all)
    {
        var ids = title.Select(r => RomRelations.BaseTitleId(r.TitleID)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return ids.Count == 0 ? title : [.. title.Concat(all.Where(r => RomRelations.BaseTitleId(r.TitleID) is { } id && ids.Contains(id))).Distinct()];
    }

    private static RenameResult ProcessFolder(string folder, IList<Rom> roms, string formatString, string folderFormat, bool dryRun,
        ILogger? logger, HashSet<string> claimed, IReadOnlyList<Rom> all)
    {
        var perGame = string.Equals(FolderLayouts.GameFolder(roms[0]), folder, FileUtils.PathComparison);
        if (UnknownPlaceholders(roms[0], perGame ? folderFormat : formatString) is [var unknown, ..])
            return new RenameResult(folder, folder, false, dryRun, $"{UnknownPlaceholderError} {unknown}");
        if (LacksTitleName(perGame ? TitleRoms([.. roms], [.. all.Where(r => r.Path is not null && Volumes.IsUnder(r.Path, folder))]) : roms,
                perGame ? folderFormat : formatString))
            return new RenameResult(folder, folder, false, dryRun, NoTitleNameError);
        // The console finds the title by this folder's name (Vita app/PCSE00421, PS3 game/BLUS30001): left as it is.
        if (roms[0] is IFolderLayout layout && layout.KeepsFolderName(folder))
        {
            logger?.LogInformation("Kept folder '{Folder}': its name is part of the console's layout", folder);
            return new RenameResult(folder, folder, true, dryRun);
        }
        // A per-game folder holds a whole title (game, updates, DLC, also packages next to them): named after the game.
        if (perGame)
        {
            var inside = all.Where(r => r.Path is not null && Volumes.IsUnder(r.Path, folder)).ToList();
            return MoveFolder(folder, GenerateFolderName(TitleRoms([.. roms], inside), folderFormat), all, dryRun, logger, claimed);
        }
        // The template's extension comes from the marker file; folders have none, except a split game's folder
        // (Game.nsp/00, 01 …), which keeps its ".nsp".
        var name = SplitFile.IsFolderPart(roms[0].Path!)
            ? SanitizeFileName(GenerateFileName(roms, formatString)) is { Length: > 0 } stem ? stem + Path.GetExtension(folder) : ""
            : SanitizeFileName(Path.GetFileNameWithoutExtension(GenerateFileName(roms, formatString)));
        return MoveFolder(folder, name, [.. roms], dryRun, logger, claimed);
    }

    // Renames a folder to name (made unique); the roms in it (of `inside`) get their new paths.
    private static RenameResult MoveFolder(string folder, string name, IReadOnlyList<Rom> inside, bool dryRun, ILogger? logger,
        HashSet<string> claimed)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        if (name.Length == 0)
            return new RenameResult(folder, folder, false, dryRun, EmptyNameError);
        if (string.Equals(name, Path.GetFileName(folder), StringComparison.Ordinal))
            return new RenameResult(folder, folder, true, dryRun);

        var parent = Path.GetDirectoryName(folder) ?? "";
        var target = Path.Combine(parent, name);
        // The folder itself is no collision: on Windows and macOS a case-only rename ("game 1" → "Game 1") finds it.
        for (int i = 1; !string.Equals(target, folder, FileUtils.PathComparison)
                        && (Directory.Exists(target) || File.Exists(target) || claimed.Contains(target)); i++)
            target = Path.Combine(parent, $"{name} ({i})");
        if (dryRun)
            return new RenameResult(folder, target, true, WasDryRun: true);
        try
        {
            if (string.Equals(target, folder, FileUtils.PathComparison))
            {
                // Case-only change: through a temporary name, which every file system accepts.
                var temp = Path.Combine(parent, $"{name}.rename-{Guid.NewGuid():N}");
                Directory.Move(folder, temp);
                try { Directory.Move(temp, target); }
                catch
                {
                    Directory.Move(temp, folder);
                    throw;
                }
            }
            else
                Directory.Move(folder, target);
            foreach (var rom in inside.Where(r => r.Path is not null && Volumes.IsUnder(r.Path, folder)))
                rom.Path = Path.Combine(target, Path.GetRelativePath(folder, rom.Path!));
            logger?.LogInformation("Renamed folder '{Source}' → '{Dest}'", folder, target);
            return new RenameResult(folder, target, true, false);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to rename folder '{Folder}'", folder);
            return new RenameResult(folder, target, false, false, ex.Message);
        }
    }
    private static RenameResult ProcessGroup(
        IList<Rom> romGroup,
        string formatString,
        bool dryRun,
        ILogger? logger,
        HashSet<string> claimed)
    {
        // BUG FIX: romGroup.First().Path is already absolute — do NOT combine with directory
        string sourcePath = romGroup.First().Path!;
        if (UnknownPlaceholders(romGroup[0], formatString) is [var unknown, ..])
            return new RenameResult(sourcePath, sourcePath, false, dryRun, $"{UnknownPlaceholderError} {unknown}");
        string newFileNameSanitized = SanitizeFileName(GenerateFileName(romGroup, formatString));

        // A template whose placeholders are all empty would leave just the extension (".nsp").
        if (newFileNameSanitized.Length <= SplitFile.FullExtension(newFileNameSanitized).Length)
            return new RenameResult(sourcePath, sourcePath, false, dryRun, EmptyNameError);
        if (LacksTitleName(romGroup, formatString))
            return new RenameResult(sourcePath, sourcePath, false, dryRun, NoTitleNameError);

        // Nothing to do
        if (string.Equals(newFileNameSanitized, Path.GetFileName(sourcePath), StringComparison.Ordinal))
            return new RenameResult(sourcePath, sourcePath, true, dryRun);

        string directory = Path.GetDirectoryName(sourcePath) ?? "";
        string newFilePath = BuildUniqueDestPath(directory, newFileNameSanitized, sourcePath, claimed);
        // "Game (1).nsz" next to "Game.nsz": the unique name is the one it has, nothing to rename.
        if (string.Equals(newFilePath, sourcePath, StringComparison.Ordinal))
            return new RenameResult(sourcePath, sourcePath, true, dryRun);

        // A .cue/.gdi set: tracks named after the sheet are renamed with it and the sheet is rewritten to match.
        var (moves, renames, names) = PlanTrackRenames(romGroup[0], sourcePath, newFilePath);
        var trackRenames = moves.Skip(1).ToList();
        if (dryRun)
            return new RenameResult(sourcePath, newFilePath, true, WasDryRun: true) { TrackRenames = trackRenames };

        try
        {
            RomMover.MoveFileSet(moves);
            try
            {
                if (renames.Count > 0 && DiscSheet.IsSheet(newFilePath)) DiscSheet.RewriteReferences(newFilePath, renames);
            }
            catch
            {
                RomMover.MoveFileSet([.. moves.Select(m => (m.To, m.From)).Reverse()]);
                throw;
            }
            logger?.LogInformation("Renamed '{Source}' → '{Dest}'{Tracks}", Path.GetFileName(sourcePath), Path.GetFileName(newFilePath),
                moves.Count > 1 ? $" with {moves.Count - 1} track(s)" : "");

            foreach (var rom in romGroup)
            {
                rom.Path = newFilePath;
                if (names is not null) rom.CompanionFiles = [.. names];
            }

            return new RenameResult(sourcePath, newFilePath, true, false) { TrackRenames = trackRenames };
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to rename '{Source}'", sourcePath);
            return new RenameResult(sourcePath, newFilePath, false, false, ex.Message);
        }
    }

    /// <summary>
    /// The moves that rename a sheet and the tracks named after it (<see cref="DiscSheet.RenamedReference"/>), the
    /// reference rewrites for the sheet, and the rom's companion names afterwards (null when it has none).
    /// </summary>
    internal static (List<(string From, string To)> Moves, Dictionary<string, string> Renames, List<string>? Names)
        PlanTrackRenames(Rom rom, string sourcePath, string newFilePath)
    {
        var moves = new List<(string, string)> { (sourcePath, newFilePath) };
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var written = RomUtils.GetCompanionNames(rom);
        if (written.Count == 0) return (moves, renames, null);

        var dir = Path.GetDirectoryName(sourcePath) ?? "";
        // "Game.iso.0" → "Game": the other parts ("Game.iso.1") are named after the same stem.
        var oldStem = StemOf(sourcePath);
        var newStem = StemOf(newFilePath);
        var names = new List<string>(written.Count);
        foreach (var name in written)
        {
            var renamed = DiscSheet.RenamedReference(name, oldStem, newStem);
            var from = DiscSheet.Resolve(dir, name);
            if (renamed is null || !File.Exists(from))
            {
                names.Add(name);
                continue;
            }
            moves.Add((from, DiscSheet.Resolve(dir, renamed)));
            renames[name] = renamed;
            names.Add(renamed);
        }
        return (moves, renames, names);
    }

    // A file name without its extension; for a split game's part without the whole ".iso.0".
    private static string StemOf(string path)
    {
        var name = Path.GetFileName(path);
        return name[..^SplitFile.FullExtension(name).Length];
    }

    // ── File name generation ──────────────────────────────────────────────

    private static readonly string[] _versionPlaceholders    = ["{Version}"];
    private static readonly string[] _dlcPlaceholders        = ["{DLCCount}"];

    /// <summary>
    /// Supported placeholders:
    ///   {TitleName}, {TitleID}, {Region}, {Version}, {DLCCount},
    ///   {Publisher}, {Developer}, {ReleaseDate}, {Platform}, {ProductCode},
    ///   {Size}, {Genres}, {Players}, {Type}, {MinFirmware}, {Description}, {Year}, {Languages}, {FileName}
    /// plus the console-specific properties of the rom's type ({Firmware}...). Names are case-insensitive and may
    /// have spaces ("{Product Code}"). Bracket variants [v{Version}], [d{DLCCount}], [{Region}] are stripped when empty.
    /// </summary>
    public static string GenerateFileName(IEnumerable<Rom> romGroup, string formatString) =>
        Generate(romGroup as IList<Rom> ?? romGroup.ToList(), formatString, folder: false);

    /// <summary>
    /// The name of the folder that holds one title (a game with its updates and DLC, or only some of them):
    /// <paramref name="titleRoms"/> are all of that title's roms. {TitleName} is the game's name (<see cref="GameTitle"/>,
    /// never a DLC's own name), {Version} the latest update's, {DLCCount} counts the DLC. The name always has the title
    /// ID in it, which is how the folder is found again. Empty when the template gives nothing.
    /// </summary>
    public static string GenerateFolderName(IReadOnlyList<Rom> titleRoms, string formatString)
    {
        if (titleRoms.Count == 0) return "";
        var ordered = titleRoms.OrderBy(r => r switch { Game => 0, Update => 1, DLC => 2, _ => 3 }).ToList();
        var name = SanitizeFileName(Generate(ordered, formatString, folder: true));
        if (RomRelations.BaseTitleId(ordered[0].TitleID) is { } id && !name.Contains(id, StringComparison.OrdinalIgnoreCase))
            name = SanitizeFileName(name.Length == 0 ? $"[{id}]" : $"{name} [{id}]");
        return name;
    }

    /// <summary>
    /// The game's name for a title: the game's own, else an update's (updates carry the game's name), else the one in a
    /// loaded title list (<see cref="TitleNames"/>), else the part the DLC names share ("KILLZONE: Cow Skin Pack", "KILLZONE: Saito Skin Pack" → "KILLZONE"). Null when only DLC
    /// with nothing in common is there: a folder is never named after one DLC.
    /// </summary>
    public static string? GameTitle(IEnumerable<Rom> titleRoms)
    {
        var list = titleRoms.ToList();
        static string? First(IEnumerable<Rom> roms) =>
            roms.SelectMany(r => r.Titles ?? []).Select(t => t.Value?.Trim()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (First(list.OfType<Game>()) is { } game) return game;
        if (First(list.OfType<Update>()) is { } update) return update;
        if (First(list.Where(r => r is not DLC)) is { } other) return other;
        // Only DLC: the game's name from a title list, when one is loaded.
        if (list.Select(r => TitleNames.Find(r.TitleID)).FirstOrDefault(n => n is not null) is { } listed) return listed;
        var dlcTitles = list.OfType<DLC>().Select(d => First([d])).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (dlcTitles.Count == 0) return null;
        // "Game - DLC", "Game: DLC": the game part, when every DLC has the same one.
        var heads = dlcTitles.Select(TitleHead).ToList();
        if (heads.All(h => h is not null) && heads.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            return GameName(heads[0]!);
        if (dlcTitles.Count < 2) return null;
        // "Bloodborne The Old Hunters", "Bloodborne Messenger Top Hat DLC" → "Bloodborne": the shared words.
        var prefix = dlcTitles.Aggregate((a, b) => a[..a.Zip(b).TakeWhile(p => p.First == p.Second).Count()]);
        // Whole words only: "Cloak of Fate", "Cloud Pack" share "Clo", which is no name.
        if (!dlcTitles.All(t => t.Length == prefix.Length || !char.IsLetterOrDigit(t[prefix.Length])))
        {
            var cut = prefix.LastIndexOfAny([' ', '-', ':', '_']);
            prefix = cut < 0 ? "" : prefix[..cut];
        }
        return GameName(prefix);
    }

    // Words DLC names start or end with that are no game's name ("Pack 01", "Costume Change: …", "… Bonus Weapon").
    private static readonly HashSet<string> _dlcWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Pack", "Packs", "Package", "Additional", "Added", "Add-on", "Costume", "Costumes", "Outfit", "Outfits", "Bonus", "Extra",
        "DLC", "Set", "Character", "Characters", "Music", "BGM", "Song", "Songs", "New", "Special", "Item", "Items", "Weapon",
        "Weapons", "Map", "Maps", "Skin", "Skins", "Theme", "Themes", "Avatar", "Avatars", "Stage", "Stages", "Episode",
        "Scenario", "Mission", "Missions", "Quest", "Upgrade", "Booster", "Season", "Pass", "Expansion", "Content", "Free",
        "Trial", "Job", "Idol", "Lobby", "Arena", "Mode", "Bundle", "Volume", "Vol", "Catalog", "Edition", "Swimsuit", "Swimsuits",
    };

    // A candidate game name from DLC names, without the DLC words at its end; null when it is only DLC words.
    private static string? GameName(string candidate)
    {
        var words = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && _dlcWords.Contains(words[^1].Trim('-', ':', '_', '–', '—', '.', ',')))
            words.RemoveAt(words.Count - 1);
        if (words.Count == 0 || _dlcWords.Contains(words[0].Trim('-', ':', '_', '–', '—', '.', ','))) return null;
        var name = string.Join(' ', words).TrimEnd(' ', '-', ':', '_', '–', '—', ',');
        return name.Length >= 3 ? name : null;
    }

    // The game part of a DLC name: "Game - DLC", "Game: DLC", "Game – DLC"; null when there is none.
    private static string? TitleHead(string title)
    {
        foreach (var sep in new[] { " - ", ": ", " – ", " — ", "_ " })
        {
            var i = title.IndexOf(sep, StringComparison.Ordinal);
            if (i >= 3) return title[..i].Trim();
        }
        return null;
    }

    private static string Generate(IList<Rom> romList, string formatString, bool folder)
    {
        Rom rom = romList.First();
        string fn = NormalizeTemplate(formatString);

        // Core fields
        // Region names once each ("USA,USA" when two sources gave the same).
        string regionStr = (rom.Regions?.Count > 0 && rom.Regions.First() != Region.Unknown)
            ? string.Join(",", rom.Regions.Where(r => r != Region.Unknown).Distinct())
            : "";
        string version = (folder
            ? romList.Where(r => r is Update).Concat(romList.Where(r => r is Game))
                .Where(r => !string.IsNullOrWhiteSpace(r.Version)).MaxBy(r => VersionKey.Parse(r.Version))?.Version
            : GetVersion(romList)) ?? "";
        var title = folder ? GameTitle(romList) ?? "" : rom.Titles?.FirstOrDefault()?.Value ?? "";
        ReplacePlaceholder(ref fn, "{TitleName}", WithoutTemplateTags(title, fn, rom, regionStr));
        if (folder) ReplacePlaceholder(ref fn, "{TitleID}", RomRelations.BaseTitleId(rom.TitleID) ?? "");
        ReplacePlaceholder(ref fn, "{TitleID}",      rom.TitleID ?? "");
        ReplacePlaceholder(ref fn, "{ProductCode}",  rom.ProductCode ?? "");
        ReplacePlaceholder(ref fn, "{Publisher}",    rom.Publisher ?? "");
        ReplacePlaceholder(ref fn, "{Developer}",    rom.Developer ?? "");
        ReplacePlaceholder(ref fn, "{Platform}",     GetPlatformName(rom));

        // Release date — use year only when full date unavailable
        // Gregorian whatever the user's locale (a Hijri or Thai calendar would give another year).
        string relDate = rom.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
        ReplacePlaceholders(ref fn, ["[{ReleaseDate}]", "({ReleaseDate})"], relDate.Length == 0 ? "" : null);
        ReplacePlaceholder(ref fn, "{ReleaseDate}", relDate);
        string year = rom.ReleaseDate?.ToString("yyyy", CultureInfo.InvariantCulture) ?? "";
        ReplacePlaceholders(ref fn, ["[{Year}]", "({Year})"], year.Length == 0 ? "" : null);
        ReplacePlaceholder(ref fn, "{Year}", year);

        // Languages ("English,French")
        string languages = rom.Languages is { Count: > 0 } langs
            ? string.Join(",", langs.Where(l => l != Language.Unknown).Distinct().Select(l => l.ToString()))
            : "";
        ReplacePlaceholders(ref fn, ["[{Languages}]", "({Languages})"], languages.Length == 0 ? "" : null);
        ReplacePlaceholder(ref fn, "{Languages}", languages);

        // Size — formatted human-readable
        string sizeStr = rom.Size.HasValue ? FileUtils.FormatFileSize(rom.Size.Value) : "";
        ReplaceOptional(ref fn, "Size", sizeStr);

        // Genres — comma-separated
        string genresStr = (rom.Genres?.Any() == true) ? string.Join(", ", rom.Genres) : "";
        ReplaceOptional(ref fn, "Genres", genresStr);

        // Players
        string playersStr = rom.NumberOfPlayers > 0 ? rom.NumberOfPlayers.ToString() : "";
        ReplaceOptional(ref fn, "Players", playersStr);

        // ROM type (Game, Update, DLC, Homebrew)
        string typeStr = folder ? "" : rom switch { Game => "Game", Update => "Update", DLC => "DLC", Homebrew => "Homebrew", _ => "" };
        ReplaceOptional(ref fn, "Type", typeStr);

        // Min firmware
        string fwStr = rom.MinimumFirmware ?? "";
        ReplaceOptional(ref fn, "MinFirmware", fwStr);

        // Description (first available, truncated for file name safety)
        string descStr = rom.Descriptions?.FirstOrDefault()?.Value ?? "";
        if (descStr.Length > 80) descStr = descStr[..80];
        ReplaceOptional(ref fn, "Description", descStr);

        // Region — strip bracket variant when empty / unknown
        ReplaceOptional(ref fn, "Region", regionStr);

        // Version: a folder's is the game's latest (a DLC's own version is not the game's).
        if (version.Length == 0)
            ReplacePlaceholders(ref fn, ["[v{Version}]", "v{Version}", "[{Version}]", "{Version}"], "");
        else
            ReplacePlaceholders(ref fn, _versionPlaceholders, version);

        // A title's folder without its base game (only the update and/or DLC); never in a file's name.
        ReplaceOptional(ref fn, "NoGame", folder && !romList.Any(r => r is Game) ? NoGameText : "");

        // DLC count: a game's file with its DLC, or a title's folder.
        int dlcCount = GetDLCCount(romList);
        if ((rom is not Game && !folder) || dlcCount == 0)
        {
            // "[{DLCCount} DLC]", "(d{DLCCount})"…: the brackets go with the empty count.
            fn = DlcCountBracketRegex().Replace(fn, "");
            ReplacePlaceholders(ref fn, ["d{DLCCount}", "{DLCCount}"], "");
        }
        else
            ReplacePlaceholders(ref fn, _dlcPlaceholders, dlcCount.ToString(CultureInfo.InvariantCulture));

        // Anything left is a console property ({Firmware}, {Category}...) or unknown (left as is).
        fn = PlaceholderRegex().Replace(fn, m =>
            ConsoleProperty(rom, m.Groups[1].Value) is { } p ? Format(p.GetValue(rom)) : m.Value);
        fn = CollapseSpacesRegex().Replace(EmptyBracketsRegex().Replace(fn, ""), " ").Trim();
        if (folder) return fn;

        // Last, so braces in the current name are never read as placeholders.
        string fileName = SplitFile.IsFolderPart(rom.Path ?? "")
            ? Path.GetFileNameWithoutExtension(Path.GetDirectoryName(rom.Path!) ?? "")
            : StemOf(Path.TrimEndingDirectorySeparator(rom.Path ?? ""));
        ReplacePlaceholder(ref fn, "{FileName}", fileName);

        // A split game's first part keeps its whole extension (".iso.0", ".xc0").
        fn += SplitFile.FullExtension(romList.First().Path ?? "");
        return fn;
    }

    // A trailing "[v1.0]", "(USA)", "[0100…]" … at the end of a title, or a leading "[ID] ".
    [GeneratedRegex(@"\s*[\[(](?<tag>[^\[\]()]*)[\])]\s*$")]
    private static partial Regex TrailingTagRegex();

    [GeneratedRegex(@"^\s*[\[(](?<tag>[^\[\]()]*)[\])]\s*")]
    private static partial Regex LeadingTagRegex();

    [GeneratedRegex(@"^v\d[\w.]*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTagRegex();

    /// <summary>
    /// The title without the tags the template adds itself: a title read from a file name that an earlier rename made
    /// ("Game [v00]") would otherwise get them again on every rename ("Game [v00] [v00]"). Only tags at its ends go,
    /// and only those of placeholders in <paramref name="template"/>: a version tag, the rom's region or title ID.
    /// </summary>
    internal static string WithoutTemplateTags(string title, string template, Rom rom, string region)
    {
        bool version = template.Contains("{Version}", StringComparison.Ordinal);
        bool regions = template.Contains("{Region}", StringComparison.Ordinal) && region.Length > 0;
        bool ids = template.Contains("{TitleID}", StringComparison.Ordinal) && !string.IsNullOrEmpty(rom.TitleID);
        bool codes = template.Contains("{ProductCode}", StringComparison.Ordinal) && !string.IsNullOrEmpty(rom.ProductCode);
        bool Added(string tag) =>
            (version && VersionTagRegex().IsMatch(tag.Trim()))
            || (regions && string.Equals(tag.Trim(), region, StringComparison.OrdinalIgnoreCase))
            || (ids && string.Equals(tag.Trim(), rom.TitleID, StringComparison.OrdinalIgnoreCase))
            || (codes && string.Equals(tag.Trim(), rom.ProductCode, StringComparison.OrdinalIgnoreCase));
        var result = title;
        while (TrailingTagRegex().Match(result) is { Success: true } m && Added(m.Groups["tag"].Value) && m.Index > 0)
            result = result[..m.Index];
        while (LeadingTagRegex().Match(result) is { Success: true } m && Added(m.Groups["tag"].Value) && m.Length < result.Length)
            result = result[m.Length..];
        return result.Trim();
    }

    /// <summary>Placeholders of the template that <paramref name="rom"/> has no value for, e.g. a typo.</summary>
    public static IReadOnlyList<string> UnknownPlaceholders(Rom rom, string formatString)
    {
        var known = GeneralPlaceholders.Concat(FolderPlaceholders).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. PlaceholderRegex().Matches(NormalizeTemplate(formatString))
            .Select(m => m.Value)
            .Where(token => !known.Contains(token) && token != "{Description}" && ConsoleProperty(rom, token[1..^1]) is null)
            .Distinct()];
    }

    /// <summary>Placeholders for the console-specific properties of <paramref name="romTypes"/> (e.g. "{Firmware}").</summary>
    public static IReadOnlyList<string> ConsolePlaceholders(IEnumerable<Type> romTypes) =>
        [.. romTypes.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(p => p.DeclaringType != typeof(Rom) && IsSimple(p.PropertyType)
                && p.GetCustomAttribute<UiPropertyAttribute>(true) is { Visible: true })
            .Select(p => "{" + p.Name + "}")
            .Distinct()];

    // "{Product Code}" → "{ProductCode}", "{title}" → "{TitleName}": the grid's column names work too.
    private static string NormalizeTemplate(string formatString) =>
        PlaceholderRegex().Replace(formatString, m =>
        {
            var name = m.Groups[1].Value.Replace(" ", "", StringComparison.Ordinal);
            if (_aliases.TryGetValue(name, out var alias)) name = alias;
            var general = GeneralPlaceholders.Concat(FolderPlaceholders).Concat(["{Description}"])
                .FirstOrDefault(g => string.Equals(g[1..^1], name, StringComparison.OrdinalIgnoreCase));
            return general ?? "{" + name + "}";
        });

    // A public property of the rom's own type (below Rom) with a plain value, matched by name or display name.
    private static PropertyInfo? ConsoleProperty(Rom rom, string name) =>
        rom.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.DeclaringType != typeof(Rom) && p.CanRead && p.GetIndexParameters().Length == 0 && IsSimple(p.PropertyType))
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.GetCustomAttribute<UiPropertyAttribute>(true)?.DisplayName.Replace(" ", "", StringComparison.Ordinal), name, StringComparison.OrdinalIgnoreCase));

    private static bool IsSimple(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(DateOnly) || type == typeof(DateTime);
    }

    private static string Format(object? value) => value switch
    {
        null => "",
        bool b => b ? "Yes" : "",
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    // ── Helper: placeholder replacement ──────────────────────────────────

    private static void ReplacePlaceholder(ref string input, string placeholder, string replacement)
    {
        input = input.Replace(placeholder, replacement, StringComparison.Ordinal).Trim();
        // Collapse double spaces introduced by empty replacements
        input = CollapseSpacesRegex().Replace(input, " ").Trim();
    }

    // "[{X}]"/"({X})" disappear with their brackets when the value is empty; otherwise only "{X}" is replaced.
    private static void ReplaceOptional(ref string input, string name, string value)
    {
        var token = "{" + name + "}";
        if (value.Length == 0)
            ReplacePlaceholders(ref input, ["[" + token + "]", "(" + token + ")", token], "");
        else
            ReplacePlaceholder(ref input, token, value);
    }

    // A null value leaves the placeholders alone (used to drop a bracketed placeholder only when it is empty).
    private static void ReplacePlaceholders(ref string input, string[] placeholders, string? value)
    {
        if (value is null) return;
        foreach (var ph in placeholders)
            ReplacePlaceholder(ref input, ph, value);
    }

    // ── Helper: versioning + DLC ──────────────────────────────────────────

    // A group's version is its latest update's, else the first rom's.
    private static string? GetVersion(IList<Rom> romGroup)
    {
        if (romGroup.Count == 1)
            return romGroup[0].Version;

        return romGroup.OfType<Update>().Where(u => !string.IsNullOrWhiteSpace(u.Version))
                   .MaxBy(u => VersionKey.Parse(u.Version))?.Version
               ?? romGroup.FirstOrDefault(r => r is not DLC)?.Version;
    }

    // Each DLC once: a second copy of the same package ("… (1).pkg") is not another DLC.
    private static int GetDLCCount(IList<Rom> romGroup)
        => romGroup.OfType<DLC>()
            .DistinctBy(d => !string.IsNullOrWhiteSpace(d.ProductCode) ? d.ProductCode
                : d.Titles?.FirstOrDefault()?.Value is { Length: > 0 } t ? t : d.Path, StringComparer.OrdinalIgnoreCase)
            .Count();

    // ── Helper: platform name ─────────────────────────────────────────────

    private static string GetPlatformName(Rom rom)
    {
        // Attempt to extract from the ROM's actual type name for a readable label
        string typeName = rom.GetType().Name;
        // Strip common suffixes (Rom, Game, Update, DLC)
        return Regex.Replace(typeName, @"(Rom|Game|Update|DLC)$", "", RegexOptions.IgnoreCase);
    }

    // ── Helper: unique destination path ──────────────────────────────────

    private static string BuildUniqueDestPath(string directory, string fileName, string sourcePath, HashSet<string> claimed)
    {
        string ext = SplitFile.FullExtension(fileName);
        string nameNoExt = fileName[..^ext.Length];
        string candidate = Path.Combine(directory, fileName);
        int counter = 1;

        // BUG FIX: was `sourcePath != newFileName` (comparing full path to filename)
        // Correct: skip collision check when candidate == source (nothing to do)
        while ((File.Exists(candidate) || Directory.Exists(candidate) || claimed.Contains(candidate)) &&
               !string.Equals(candidate, sourcePath, FileUtils.PathComparison))
        {
            candidate = Path.Combine(directory, $"{nameNoExt} ({counter}){ext}");
            counter++;
        }

        return candidate;
    }

    // ── Helper: sanitize file name ────────────────────────────────────────

    /// <summary>
    /// A name that works on Windows, FAT/exFAT and Unix: invalid characters become '_', trailing dots and spaces
    /// go (Windows drops them silently), device names get a '_' and the name is cut to 255 characters with its
    /// extension kept.
    /// </summary>
    public static string SanitizeFileName(string fileName)
    {
        string result = new(fileName.Select(c => _invalidChars.Contains(c) ? '_' : c).ToArray());
        result = CollapseSpacesRegex().Replace(result, " ").Trim().TrimEnd('.', ' ');
        string ext = Path.GetExtension(result);
        string stem = result[..^ext.Length].TrimEnd('.', ' ');
        if (_reservedNames.Contains(stem)) stem += "_";
        if (stem.Length + ext.Length > MaxFileNameLength)
            stem = stem[..Math.Max(0, MaxFileNameLength - ext.Length)].TrimEnd('.', ' ');
        return stem + ext;
    }

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex CollapseSpacesRegex();

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex PlaceholderRegex();

    // "[]" or "()" left by a console placeholder with no value.
    [GeneratedRegex(@"\[\s*\]|\(\s*\)")]
    private static partial Regex EmptyBracketsRegex();

    [GeneratedRegex(@"\[[^\[\]{}]*\{DLCCount\}[^\[\]{}]*\]|\([^(){}]*\{DLCCount\}[^(){}]*\)")]
    private static partial Regex DlcCountBracketRegex();
}
