using RomManagerShared.Utils;
using RomManagerShared.Utils.Disc;

namespace RomManagerShared.Base.Library;

/// <summary>What "Add to library" does with the files it is given.</summary>
public enum ImportMode
{
    /// <summary>Move each file into <c>&lt;library folder&gt;/&lt;console&gt;/</c>.</summary>
    Move,
    /// <summary>Copy each file there; the originals stay.</summary>
    Copy,
    /// <summary>Leave the files where they are and add their folder to each console found in it.</summary>
    KeepInPlace,
}

/// <summary>
/// One unit of an import: a file with its companions (the tracks of a .cue, the discs of an .m3u) or a whole game
/// folder. <see cref="Destination"/> is where <see cref="Source"/> goes; companions go next to it.
/// <see cref="Skip"/> says why nothing happens to it.
/// </summary>
public sealed record ImportItem(string Source, bool IsDirectory, IReadOnlyList<string> Companions, ConsoleDescriptor? Console,
    string? Destination, string? Skip)
{
    public bool WillChange => Skip is null && Console is not null;
}

/// <summary>Planning progress: <see cref="Done"/> of <see cref="Total"/> items, the last one planned.</summary>
public sealed record ImportProgress(int Done, int Total, ImportItem Last);

/// <summary>
/// What an import did: the moves to undo it and the files that failed. <see cref="Cancelled"/>: it stopped early;
/// what it did so far is still in <see cref="Undo"/> and <see cref="Created"/>.
/// </summary>
public sealed record ImportResult(IReadOnlyList<PathMove> Undo, IReadOnlyList<string> Created, IReadOnlyList<(string Path, string Error)> Failed, int Done,
    bool Cancelled = false)
{
    /// <summary>Source folders the move left empty and that were deleted (undo creates them again).</summary>
    public IReadOnlyList<string> RemovedFolders { get; init; } = [];
}

/// <summary>
/// "File → Add to library": sorts files into one folder per console under a library folder
/// (<c>D:\Games\Nintendo 3DS\…</c>), shown as a plan first. The console of each file comes from its extension and,
/// for extensions several consoles share, its header.
/// </summary>
public sealed partial class LibraryImport(IReadOnlyList<ConsoleDescriptor> consoles,
    IReadOnlyDictionary<Type, IReadOnlyCollection<string>> extensionsByConsole, ConsoleDetector.HeaderCheck? check = null,
    ConsoleDetector.PathCheck? claims = null)
{
    private IReadOnlyDictionary<string, Type>? _titleIdOwners;
    private IReadOnlyDictionary<string, Type> TitleIdOwners =>
        _titleIdOwners ??= ConsoleDetector.TitleIdOwners(consoles.Select(c => c.ConsoleType).Where(extensionsByConsole.ContainsKey));

    // Folders of the OS at a drive root: never part of an import.
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", "RECYCLER", "$Recycle.Bin", ".Trash-1000", ".Trashes", ".Spotlight-V100", ".fseventsd",
        "$WinREAgent", "$SysReset", "$Windows.~BT", "$Windows.~WS", "Config.Msi", "Recovery", "Boot",
    };

    /// <summary>
    /// The default skip list (<see cref="Excluded"/>): an installed OS's folders and programmers' folders, thousands
    /// of folders and never a ROM. Only names nobody gives a ROM folder: not "bin", "lib" or "packages".
    /// </summary>
    public static IReadOnlyList<string> DefaultExcludedFolders { get; } =
    [
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData", "Documents and Settings", "PerfLogs",
        "inetpub", "$WINDOWS.~BT", "Windows.old",
        "node_modules", ".git", ".svn", ".hg", ".vs", ".idea", ".vscode", "obj", "__pycache__", ".gradle", ".venv", ".cache",
    ];

    /// <summary>Why an item on the skip list is not imported.</summary>
    public const string ExcludedReason = "On the skip list";

    private FolderSkipList _skip = new(DefaultExcludedFolders);

    /// <summary>
    /// Folders an import never looks into: a name ("Program Files") skips every folder with that name, a full path
    /// (<c>D:\Backups</c>) that folder and what is in it. Set it between plans.
    /// </summary>
    public IReadOnlyCollection<string> Excluded
    {
        get => _skip.Entries;
        set => _skip = new FolderSkipList(value);
    }

    /// <summary>True when <paramref name="path"/> is on the skip list (<see cref="Excluded"/>).</summary>
    public bool IsExcluded(string path) => _skip.Skips(path);

    /// <summary>Why a folder that holds personal files or the library is not moved as a whole.</summary>
    public const string ProtectedReason = "Holds personal files or library folders: only the games inside are added";

    /// <summary>Why a folder whose files are mostly not ROMs, with no game found inside it, is not moved.</summary>
    public const string NotAGameFolderReason = "Mostly other files: not a game folder (add the games inside on their own)";

    /// <summary>Why an empty file (0 bytes: a failed download or copy) is not imported.</summary>
    public const string EmptyFileReason = "Empty file (0 bytes)";

    /// <summary>Why a folder with several consoles' games, too deep to break down, is not moved.</summary>
    public const string MixedReason = "Holds several consoles' games (add its sub-folders on their own)";

    /// <summary>
    /// Folders that are never moved or copied as a whole, nor any folder that holds one: the app's data, the
    /// consoles' ROM folders. Their games are found and added one by one. Drive roots and a user's own folders
    /// (<see cref="IsPersonalFolder"/>) are always protected.
    /// </summary>
    public IReadOnlyCollection<string> Protected { get; set; } = [];

    /// <summary>
    /// The titles in a folder of a console stored as title folders (Vita: each title found by its <c>param.sfo</c>,
    /// <see cref="ImportTitles.Find"/>), given the console, the folder and the picked folders. Each title then goes into
    /// its own folder in the library (<c>PS Vita/[PCSE00421] Game/app/PCSE00421</c>), joining one the title already has.
    /// Null, or no titles: the folder is imported whole.
    /// </summary>
    public Func<ConsoleDescriptor, string, IReadOnlyList<string>, IReadOnlyList<ImportTitle>>? FindTitles { get; set; }

    /// <summary>Why a folder holding title folders that are imported on their own is not moved whole.</summary>
    public const string TitlesGoAloneReason = "Its titles go to their own folders";

    /// <summary>The name of a title's folder from its roms (the folder template); null: <see cref="FileRenamer.DefaultFolderTemplate"/>.</summary>
    public Func<IReadOnlyList<Rom>, string?>? TitleFolderName { get; set; }

    /// <summary>True when <paramref name="folder"/> must not be moved as a whole (see <see cref="Protected"/>).</summary>
    public bool IsProtected(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return IsPersonalFolder(full) || Protected.Any(p => Volumes.IsUnder(Path.GetFullPath(p), full));
    }

    // The folders Windows, macOS and Linux keep in a user's home.
    private static readonly HashSet<string> UserFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Documents", "Downloads", "Desktop", "Pictures", "Music", "Videos", "Movies", "OneDrive", "Saved Games", "Favorites",
        "Links", "Contacts", "Searches", "3D Objects", "AppData", "Dropbox", "Google Drive", "iCloud Drive", "Public",
        "My Documents", "Library",
    };

    /// <summary>
    /// A drive root, a folder of users (<c>Users</c>, <c>home</c>), a user's home or one of its standard folders
    /// (<c>Documents</c>, <c>Downloads</c> …), on any drive (a backup of another PC's disk too), or one of this user's
    /// special folders.
    /// </summary>
    public static bool IsPersonalFolder(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var root = Path.GetPathRoot(full) ?? "";
        if (full.Length <= Path.TrimEndingDirectorySeparator(root).Length) return true;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && parts[0] is var top
            && (top.Equals("Users", StringComparison.OrdinalIgnoreCase) || top.Equals("home", StringComparison.OrdinalIgnoreCase)
                || top.Equals("Documents and Settings", StringComparison.OrdinalIgnoreCase)))
        {
            if (parts.Length <= 2) return true;
            if (parts.Length == 3 && UserFolderNames.Contains(parts[2])) return true;
        }
        if (parts.Length == 1 && UserFolderNames.Contains(parts[0])) return true; // D:\Downloads
        return SpecialFolders.Value.Any(s => string.Equals(s, full, FileUtils.PathComparison));
    }

    private static readonly Lazy<string[]> SpecialFolders = new(() =>
    [
        .. new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
        }.Select(Environment.GetFolderPath).Where(p => p.Length > 0).Select(Path.TrimEndingDirectorySeparator),
    ]);

    // Folders and files only a dumped game folder has (PS3/PS4/Vita, Wii U): such a folder is one game whatever its
    // other files are.
    private static readonly string[] GameFolderMarkers = ["sce_sys", "PS3_GAME", "USRDIR", "sce_module", "code", "title.tmd", "PARAM.SFO", "eboot.bin"];

    // A homebrew or custom-firmware pack (an SD card's layout): its .nsp/.nro files are tools, not games.
    private static readonly string[] HomebrewMarkers = ["atmosphere", "bootloader", "hbmenu.nro", "boot.dat", "luma", "SaltySD", "boot.firm"];

    private static bool IsHomebrewPack(string folder)
    {
        static bool Has(string dir) => HomebrewMarkers.Any(m => Directory.Exists(Path.Combine(dir, m)) || File.Exists(Path.Combine(dir, m)));
        try
        {
            if (Has(folder)) return true;
            var subs = Directory.GetDirectories(folder);
            return subs.Length == 1 && Has(subs[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasGameStructure(string folder)
    {
        static bool Has(string dir) => GameFolderMarkers.Any(m => Directory.Exists(Path.Combine(dir, m)) || File.Exists(Path.Combine(dir, m)));
        try
        {
            if (Has(folder)) return true;
            // "Game/Game [ID]/sce_sys": one folder inside.
            var subs = Directory.GetDirectories(folder);
            return subs.Length == 1 && Has(subs[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Files a game is made of besides the ones parsers read: Wii U content (title.tmd's .app/.h3, tickets), Switch
    // NCAs of an unpacked package. They count as the game when judging a folder.
    private static readonly HashSet<string> GameContentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "h3", "tik", "cert", "tmd", "nca", "ncz",
    };

    // A file that is part of a game: one a console reads (any part of a split game: .wbf3, .part2.rar, .iso.1), an
    // archive holding one, or game content (GameContentExtensions).
    private bool IsGameContent(string file)
    {
        var ext = SplitFile.ExtensionOf(file);
        if (GameContentExtensions.Contains(ext)) return true;
        if (RomArchive.IsArchiveExtension(ext)) return IsClaimed(SplitFile.FirstPart(file));
        return RomExtensions.Contains(ext);
    }

    // True when game files (IsGameContent) are at least half of what is in the folder (by size), counting at most a few
    // thousand files.
    private bool MostlyRoms(string folder, CancellationToken ct)
    {
        long total = 0, roms = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = MaxListingDepth, IgnoreInaccessible = true };
        // The volumes of one archive are judged once, by its first part.
        var archives = new Dictionary<string, bool>(FileUtils.PathComparer);
        try
        {
            var count = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                if ((++count & 255) == 0) ct.ThrowIfCancellationRequested();
                total += file.Length;
                bool game;
                if (RomArchive.IsArchiveExtension(SplitFile.ExtensionOf(file.FullName)))
                {
                    var first = SplitFile.FirstPart(file.FullName);
                    if (!archives.TryGetValue(first, out game)) archives[first] = game = IsGameContent(file.FullName);
                }
                else game = IsGameContent(file.FullName);
                if (game) roms += file.Length;
                // Already more other files than ROMs: decided.
                if (total - roms > roms && count > 20000) return false;
                if (count > 20000) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return roms * 2 >= total;
    }

    /// <summary>
    /// True when the ROM files listed in a folder are one game: one sheet (.m3u, else .cue/.gdi …) with its tracks, or
    /// files that share a game key. The key is a Switch / Wii U title ID's first 12 digits (a game, its update and
    /// DLC), else a disc ID's first 4 characters, else the file's name without its extensions; later parts of a split
    /// file are their first part's.
    /// </summary>
    internal static bool IsOneGame(string folder, IReadOnlyCollection<FileInfo> files)
    {
        var parts = files.Select(f => f.FullName).Where(f => SplitFile.PartIndex(f) <= 0).ToList();
        if (parts.Count <= 1) return true;
        var playlists = parts.Count(f => Path.GetExtension(f).Equals(".m3u", StringComparison.OrdinalIgnoreCase));
        if (playlists > 0) return playlists == 1;
        // With sheets, the other files are their tracks: the sheets tell the games ("Game (Disc 1).cue", "(Disc 2).cue").
        var sheets = parts.Where(f => SheetExtensions.Contains(Path.GetExtension(f))).ToList();
        return (sheets.Count > 0 ? sheets : parts).Select(GameKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;

        static string GameKey(string file)
        {
            var name = Path.GetFileName(file);
            if (HexTitleIdRegex().Match(name) is { Success: true } hex) return "id:" + hex.Value[..12].ToUpperInvariant();
            if (DiscIdRegex().Match(name) is { Success: true } disc) return "disc:" + disc.Value.Substring(1, 4);
            var stem = DiscNumberRegex().Replace(name[..^SplitFile.FullExtension(file).Length], "").Trim();
            // A game's discs named only by number (game.iso, disc2.iso): the folder is the game.
            return GenericDiscNameRegex().IsMatch(stem) ? "folder" : "name:" + stem;
        }
    }

    // "(Disc 2)", "[CD1]", " - Disk 3" in a file name.
    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[-_]?\s*[\(\[]?\b(disc|disk|cd)\s*\d+\b[\)\]]?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DiscNumberRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(game|disc|disk|cd)?\d*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex GenericDiscNameRegex();

    // A Wii U / Switch title ID in a folder name: "Game 5 [0005000E10100100] (v272)".
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![0-9A-Fa-f])0[0-9A-Fa-f]{15}(?![0-9A-Fa-f])")]
    private static partial System.Text.RegularExpressions.Regex HexTitleIdRegex();

    // A Wii / GameCube game ID in brackets: "Game 2 [RABC01]", "GAME 3 [SGHL01]".
    [System.Text.RegularExpressions.GeneratedRegex(@"\[[A-Z0-9]{6}\]")]
    private static partial System.Text.RegularExpressions.Regex DiscIdRegex();

    // How many levels below a folder game folders are looked for (two found: it is a collection).
    private const int CollectionDepth = 3;

    // A folder of a game by its look: its own markers (sce_sys, code, title.tmd …) or a title ID in its name.
    private bool LooksLikeGameFolder(string dir)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        if (ConsoleDetector.FromName(name, TitleIdOwners) is not null || HexTitleIdRegex().IsMatch(name) || DiscIdRegex().IsMatch(name))
            return true;
        return GameFolderMarkers.Any(m => Directory.Exists(Path.Combine(dir, m)) || File.Exists(Path.Combine(dir, m)));
    }

    // True when two or more game folders (LooksLikeGameFolder) are below the folder: it holds several games (a folder of
    // updates, an emulator's games folder), each to be imported on its own, not one game.
    private bool HoldsSeveralGames(string folder, CancellationToken ct)
    {
        var found = 0;
        var listed = 0;
        var level = new List<string> { folder };
        for (int depth = 0; depth < CollectionDepth && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var dir in level)
            {
                ct.ThrowIfCancellationRequested();
                string[] subs;
                try { subs = Directory.GetDirectories(dir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var sub in subs)
                {
                    if (++listed > MaxListedFolders || SystemFolders.Contains(Path.GetFileName(sub))) continue;
                    if (!LooksLikeGameFolder(sub)) next.Add(sub);
                    else if (++found >= 2) return true;
                }
            }
            level = next;
        }
        return false;
    }

    /// <summary>How deep a picked folder is listed (ROMs below that are not looked for).</summary>
    public const int MaxListingDepth = 6;

    /// <summary>
    /// How many folders of one picked folder are listed at most: a website copy or a programmer's folder has thousands,
    /// each a round trip on a share. Past it, what was found so far decides.
    /// </summary>
    public const int MaxListedFolders = 3000;

    /// <summary>How deep a folder that holds several consoles' games is broken down.</summary>
    public const int MaxBreakDownDepth = 5;

    // Sheets that name other files: those files travel with them.
    private static readonly HashSet<string> SheetExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cue", ".gdi", ".m3u", ".ccd", ".mds" };

    /// <summary>The folder a console's roms go in under a library folder: its display name, made file-name safe.</summary>
    public static string ConsoleFolderName(ConsoleDescriptor console) => FileRenamer.SanitizeFileName(console.DisplayName);

    /// <summary>The files and folders directly inside <paramref name="folder"/>: each is one unit of the import.</summary>
    public static IReadOnlyList<string> Entries(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder)
            .Where(e => !SystemFolders.Contains(Path.GetFileName(e)) && Path.GetFileName(e) != Volumes.MarkerFileName)
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// What would happen to <paramref name="sources"/> (files or game folders). With <see cref="ImportMode.KeepInPlace"/>
    /// or no <paramref name="libraryRoot"/>, items only get their console. Each item is reported to
    /// <paramref name="progress"/> as soon as it is planned (reading headers and listing folders takes a while on a
    /// big drive). With <paramref name="folders"/>, an item whose console <paramref name="libraryRoot"/> does not hold
    /// goes to a library folder that holds it (one on the same drive first, so the move is instant).
    /// With <paramref name="sameDrive"/> (and no <paramref name="libraryRoot"/>), each item goes to a library folder
    /// on its own drive that holds its console, and is skipped when there is none: nothing crosses drives.
    /// </summary>
    public IReadOnlyList<ImportItem> Plan(IEnumerable<string> sources, string? libraryRoot, ImportMode mode,
        IProgress<ImportProgress>? progress = null, CancellationToken ct = default, IReadOnlyList<LibraryFolder>? folders = null,
        bool sameDrive = false, IProgress<string>? looking = null)
    {
        var libraryFolders = LibraryConsoleFolders(libraryRoot, folders);
        var ranks = new Dictionary<string, IReadOnlyList<ConsoleDetector.Guess>>(FileUtils.PathComparer);
        var reasons = new Dictionary<string, string>(FileUtils.PathComparer);
        // The sources can be a stream (folders added while planning): read once, remembering each.
        var picked = new List<string>();
        var list = BreakDown(sources.Select(s => { var full = Path.GetFullPath(s); picked.Add(full); return full; })
                .Distinct(FileUtils.PathComparer), libraryFolders, ranks, reasons, looking, ct)
            .Distinct(FileUtils.PathComparer).ToList();
        var companions = FindCompanions(list);
        var attached = companions.Values.SelectMany(c => c).ToHashSet(FileUtils.PathComparer);
        var plan = new List<ImportItem>();
        var units = list.Where(s => !attached.Contains(s)).ToList();
        var titled = new List<(ConsoleDescriptor Console, string ConsoleFolder, IReadOnlyList<ImportTitle> Titles)>();
        foreach (var source in units)
        {
            ct.ThrowIfCancellationRequested();
            if (plan.Count > 0) progress?.Report(new ImportProgress(plan.Count, units.Count, plan[^1]));
            var isDirectory = Directory.Exists(source);
            var with = companions.GetValueOrDefault(source) ?? [];
            if (isDirectory && IsExcluded(source))
            {
                plan.Add(new ImportItem(source, isDirectory, with, null, null, ExcludedReason));
                continue;
            }
            var reason = reasons.GetValueOrDefault(source);
            if (reason is null && isDirectory && IsProtected(source)) reason = ProtectedReason;
            if (reason is not null)
            {
                plan.Add(new ImportItem(source, isDirectory, with, null, null, reason));
                continue;
            }
            if (libraryFolders.Any(f => Volumes.IsUnder(source, f)))
            {
                plan.Add(new ImportItem(source, isDirectory, with, null, null, "Already in the library"));
                continue;
            }
            var console = Classify(source, isDirectory, with, out var skip, ranks);
            if (console is null)
            {
                plan.Add(new ImportItem(source, isDirectory, with, null, null, skip));
                continue;
            }
            if (mode == ImportMode.KeepInPlace || (libraryRoot is null && !sameDrive))
            {
                plan.Add(new ImportItem(source, isDirectory, with, console, null, null));
                continue;
            }
            var root = libraryRoot is null
                ? (folders ?? []).FirstOrDefault(f => f.Takes(console.Id) && FileUtils.IsSameVolume(f.Path, source))?.Root
                : RootFor(console, source, libraryRoot, folders);
            if (root is null)
            {
                plan.Add(new ImportItem(source, isDirectory, with, console, null, libraryRoot is null
                    ? $"No library folder on this drive holds {console.DisplayName}"
                    : $"No library folder holds {console.DisplayName}"));
                continue;
            }
            var folder = Path.Combine(Path.GetFullPath(root), ConsoleFolderName(console));
            // A console stored as title folders (Vita): each title on its own, named, not the folder that holds them.
            if (isDirectory && FindTitles?.Invoke(console, source, picked) is { Count: > 0 } titles)
            {
                titled.Add((console, folder, titles));
                continue;
            }
            var destination = Path.Combine(folder, Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
            plan.Add(new ImportItem(source, isDirectory, with, console, destination, WhyNot(source, destination, with, folder)));
        }
        if (titled.Count > 0)
        {
            var titlePlan = PlanTitles(titled);
            // A folder that holds some of those titles' folders (a "license" folder) is not moved whole: they go alone.
            for (int i = 0; i < plan.Count; i++)
                if (plan[i].IsDirectory && plan[i].WillChange
                    && titlePlan.Any(t => !string.Equals(t.Source, plan[i].Source, FileUtils.PathComparison) && Volumes.IsUnder(t.Source, plan[i].Source)))
                    plan[i] = plan[i] with { Skip = TitlesGoAloneReason };
            plan.AddRange(titlePlan);
        }
        if (plan.Count > 0) progress?.Report(new ImportProgress(plan.Count, units.Count, plan[^1]));
        return plan;
    }

    // Each title's folders (and licenses) to <console folder>/<title folder>/<their place in the layout>. The title
    // folder is the one the library already has for the title (its ID in the name), else named from all the title's
    // roms found in this import.
    private List<ImportItem> PlanTitles(List<(ConsoleDescriptor Console, string ConsoleFolder, IReadOnlyList<ImportTitle> Titles)> titled)
    {
        var plan = new List<ImportItem>();
        var seen = new HashSet<string>(FileUtils.PathComparer);
        var all = titled.SelectMany(t => t.Titles.Select(title => (t.Console, t.ConsoleFolder, Title: title)));
        foreach (var group in all.GroupBy(x => (Folder: x.ConsoleFolder.ToUpperInvariant(), x.Title.TitleId)))
        {
            var (console, consoleFolder, _) = group.First();
            var id = group.Key.TitleId;
            var roms = group.SelectMany(x => x.Title.Roms).ToList();
            var name = ExistingTitleFolder(consoleFolder, id)
                       ?? FileRenamer.SanitizeFileName(TitleFolderName?.Invoke(roms) is { Length: > 0 } n ? n
                           : FileRenamer.GenerateFolderName(roms, FileRenamer.DefaultFolderTemplate));
            if (!FolderLayouts.NameHasId(name, id)) name = FileRenamer.SanitizeFileName($"{name} [{id}]".Trim());
            var titleFolder = Path.Combine(consoleFolder, name);
            foreach (var (_, _, title) in group)
            {
                if (seen.Add(title.Folder))
                {
                    var destination = Path.Combine(titleFolder, title.LayoutPath);
                    plan.Add(new ImportItem(title.Folder, Directory.Exists(title.Folder), [], console, destination,
                        WhyNot(title.Folder, destination, [], consoleFolder)));
                }
                foreach (var (source, layoutPath) in title.Companions.Where(c => seen.Add(c.Source)))
                {
                    var destination = Path.Combine(titleFolder, layoutPath);
                    plan.Add(new ImportItem(source, true, [], console, destination, WhyNot(source, destination, [], consoleFolder)));
                }
            }
        }
        return plan;
    }

    // The folder of the library's console folder that already holds the title (its ID in the name); null when none does.
    private static string? ExistingTitleFolder(string consoleFolder, string id)
    {
        try
        {
            return Directory.Exists(consoleFolder)
                ? Directory.EnumerateDirectories(consoleFolder).Select(Path.GetFileName).OfType<string>()
                    .FirstOrDefault(n => FolderLayouts.NameHasId(n, id))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The chosen folder when it holds the console (or is not a library folder yet), else a library folder that does,
    // on the source's drive first; null when none does.
    private static string? RootFor(ConsoleDescriptor console, string source, string libraryRoot, IReadOnlyList<LibraryFolder>? folders)
    {
        if (folders is not { Count: > 0 }) return libraryRoot;
        var chosen = folders.FirstOrDefault(f => string.Equals(Path.TrimEndingDirectorySeparator(f.Path),
            Path.TrimEndingDirectorySeparator(libraryRoot), FileUtils.PathComparison));
        if (chosen is null) return libraryRoot;
        if (chosen.Takes(console.Id)) return chosen.Root;
        var holding = folders.Where(f => f.Takes(console.Id)).ToList();
        return (holding.FirstOrDefault(f => FileUtils.IsSameVolume(f.Path, source)) ?? holding.FirstOrDefault())?.Root;
    }

    private static string? WhyNot(string source, string destination, IReadOnlyList<string> companions, string folder)
    {
        if (string.Equals(source, destination, FileUtils.PathComparison))
            return "Already in place";
        if (folder.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, FileUtils.PathComparison))
            return "The library folder is inside it";
        if (File.Exists(destination) || Directory.Exists(destination)
            || companions.Any(c => File.Exists(CompanionDestination(source, c, folder))))
            return "Something with this name is already there";
        return null;
    }

    // Every console's folder in the library folders: what is in them is not imported again.
    private List<string> LibraryConsoleFolders(string? libraryRoot, IReadOnlyList<LibraryFolder>? folders)
    {
        var roots = (folders ?? []).Select(f => f.Root).ToList();
        if (libraryRoot is not null && !roots.Contains(libraryRoot, FileUtils.PathComparer)) roots.Add(libraryRoot);
        return [.. roots.SelectMany(r => consoles.Select(c => Path.Combine(Path.GetFullPath(r), ConsoleFolderName(c))))
            .Where(Directory.Exists)];
    }

    /// <summary>
    /// The units of an import: a folder that is one game (a title ID in its name, or one console's files) stays
    /// whole; a folder with several consoles' files is broken down into its entries, down to
    /// <see cref="MaxBreakDownDepth"/> levels. Each picked folder is listed once (ROM extensions only, folders in
    /// parallel, OS and library console folders left out); its sub-folders are judged from that list.
    /// </summary>
    private IEnumerable<string> BreakDown(IEnumerable<string> sources, IReadOnlyList<string> libraryFolders,
        Dictionary<string, IReadOnlyList<ConsoleDetector.Guess>> ranks, Dictionary<string, string> reasons, IProgress<string>? looking,
        CancellationToken ct)
    {
        var skip = _skip;
        string? current = null;
        int[] listed = [0];
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(source) || skip.Skips(source) || libraryFolders.Any(f => Volumes.IsUnder(source, f))
                || !IsProtected(source) && ConsoleDetector.FromFolderNames(source, TitleIdOwners) is not null)
            {
                yield return source;
                continue;
            }
            looking?.Report(source);
            current = Path.TrimEndingDirectorySeparator(source);
            listed[0] = 0;
            var files = FileUtils.GetFileInfosWithExtensions(source, RomExtensions, ScanOptions.DefaultParallelism, Prune, ct).ToList();
            foreach (var unit in Visit(source, files, 0))
                yield return unit;
        }

        IEnumerable<string>? Prune(string folder, IReadOnlyCollection<string> subfolders) =>
            Depth(folder) >= MaxListingDepth || Interlocked.Add(ref listed[0], subfolders.Count) > MaxListedFolders ? []
            : subfolders.Where(s => !SystemFolders.Contains(s) && !skip.Skips(folder, s)
                                    && !libraryFolders.Any(f => Volumes.IsUnder(Path.Combine(folder, s), f)));

        // Levels below the picked folder (the listing hands folders out level by level).
        int Depth(string folder) => current is { } src && folder.Length > src.Length
            ? folder[src.Length..].Count(c => c == Path.DirectorySeparatorChar) : 0;

        List<string> Visit(string path, List<FileInfo> files, int depth)
        {
            ct.ThrowIfCancellationRequested();
            // A user's folders, the app's data, a ROM folder or one that holds them: never moved whole, its games are.
            var guarded = IsProtected(path);
            if (depth > 0 && !guarded && ConsoleDetector.FromFolderNames(path, TitleIdOwners) is not null)
                return [path];
            var guesses = ranks[path] = ConsoleDetector.Rank(files.Select(f => f.FullName), extensionsByConsole, check, claims: claims);
            // Nothing a console reads: a picked folder is listed (skipped), one found inside is dropped.
            if (guesses.Count == 0) return depth == 0 ? [path] : [];
            var tied = guesses.Count > 1 && Math.Abs(guesses[0].Score - guesses[1].Score) < 0.001;
            // Another console's files are more than a stray one: the folder is a collection, not a game.
            var mixed = guesses.Count > 1 && !tied && guesses[1].Files >= Math.Max(2, guesses[0].Files / 10);
            if (!(tied || mixed || guarded))
            {
                // One console's files, but are they what the folder is? A homebrew pack is tools, left alone.
                if (IsHomebrewPack(path))
                {
                    reasons[path] = NotAGameFolderReason;
                    return [path];
                }
                // A dumped game folder (sce_sys, code …) is one game, whatever else is in it.
                if (HasGameStructure(path)) return [path];
                // Several game folders inside (Wii U updates, an emulator's games): each goes on its own.
                var several = depth < MaxBreakDownDepth && HoldsSeveralGames(path, ct);
                // A folder of one game (its parts, update and DLC, a disc's tracks) moves whole; one of several games
                // (a "switch" or "games" folder) is broken into them, its other files (tools, downloads) left behind.
                if (!several && IsOneGame(path, files) && MostlyRoms(path, ct)) return [path];
                // A downloads folder with a game in it: the games inside are added on their own, not the folder.
                if (depth < MaxBreakDownDepth && BreakInto(path, files, depth) is { Count: > 0 } inside) return inside;
                if (several) return [path];
                reasons[path] = NotAGameFolderReason;
                return [path];
            }
            if (depth >= MaxBreakDownDepth)
            {
                if (guarded) return [];
                reasons[path] = MixedReason;
                return [path];
            }
            var units = BreakInto(path, files, depth);
            if (units.Count > 0) return units;
            if (guarded) return depth > 0 ? [] : [path];
            reasons[path] = MixedReason;
            return [path];
        }

        // The units inside a folder: each sub-folder judged on its own (Visit), each ROM file directly in it.
        List<string> BreakInto(string path, List<FileInfo> files, int depth)
        {
            var units = new List<string>();
            var prefix = Volumes.WithSeparator(path);
            foreach (var group in files.GroupBy(f => f.FullName[prefix.Length..].Split(Path.DirectorySeparatorChar, 2)[0], FileUtils.PathComparer))
            {
                var child = Path.Combine(path, group.Key);
                var inFolder = group.Where(f => f.FullName.Length > child.Length && f.FullName[child.Length] == Path.DirectorySeparatorChar).ToList();
                if (inFolder.Count > 0) units.AddRange(Visit(child, inFolder, depth + 1));
                else if (IsClaimed(child)) units.Add(child);
            }
            return units;
        }
    }

    private HashSet<string>? _romExtensions;

    // The extensions some console reads (lowercase, "" for files without one), and the disc sheets.
    private HashSet<string> RomExtensions => _romExtensions ??= new HashSet<string>(
        extensionsByConsole.Values.SelectMany(e => e).Select(e => e.TrimStart('.').ToLowerInvariant())
            .Concat(SheetExtensions.Select(e => e.TrimStart('.'))).Concat(RomArchive.Extensions),
        StringComparer.OrdinalIgnoreCase);

    // A file some console's parsers would look at (its extension, and their path filters: not every file without an
    // extension, not every .xml).
    private bool IsClaimed(string file)
    {
        if (SheetExtensions.Contains(Path.GetExtension(file))) return true;
        // An archive: one of its files is a ROM some console reads.
        if (RomArchive.IsArchive(file))
            return claims is null
                ? RomArchive.EntryExtensions(file).Any(e => e.Length > 0 && !RomArchive.IsArchiveExtension(e) && RomExtensions.Contains(e))
                : extensionsByConsole.Keys.Any(c => claims(c, file));
        var ext = SplitFile.ExtensionOf(file);
        var owners = extensionsByConsole.Where(kv => kv.Value.Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase)))
            .Select(kv => kv.Key);
        return claims is null ? owners.Any() : owners.Any(c => claims(c, file));
    }

    private ConsoleDescriptor? Classify(string source, bool isDirectory, IReadOnlyList<string> companions, out string? skip,
        Dictionary<string, IReadOnlyList<ConsoleDetector.Guess>>? ranks = null)
    {
        skip = null;
        // A title ID in the name (CUSA…, PCSE…) decides for a game folder or a folder of them (a Vita "app" folder),
        // without reading the files inside (thousands in an "addcont" folder); for a file, only when its header does
        // not settle it (unreadable, or a format several consoles share).
        if (isDirectory && ConsoleDetector.FromFolderNames(source, TitleIdOwners) is { } folderConsole)
            return Describe(folderConsole);
        var guesses = isDirectory && ranks?.GetValueOrDefault(source) is { } known ? known
            : ConsoleDetector.Rank(isDirectory ? ConsoleDetector.SampleFiles(source) : [source, .. companions], extensionsByConsole, check,
                claims: claims);
        if (!isDirectory && IsEmpty(source))
        {
            skip = EmptyFileReason;
            return null;
        }
        var named = isDirectory ? null : ConsoleDetector.FromName(Path.GetFileName(source), TitleIdOwners);
        var tied = guesses.Count > 1 && Math.Abs(guesses[0].Score - guesses[1].Score) < 0.001;
        if (named is not null && (guesses.Count == 0 || tied || guesses.Any(g => g.Console == named)))
            return Describe(named);
        if (guesses.Count == 0)
        {
            skip = isDirectory ? NothingInside(source) : "Not a ROM format";
            return null;
        }
        // Equal scores: a shared extension the headers could not settle (e.g. an .iso of an unknown disc).
        if (tied)
        {
            skip = $"Could be {Describe(guesses[0].Console).DisplayName} or {Describe(guesses[1].Console).DisplayName}; add it from that console's page";
            return null;
        }
        return Describe(guesses[0].Console);
    }

    internal const string NoRomFilesReason = "No ROM files inside";

    /// <summary>
    /// Why a folder holds nothing to add, when something in it looks like a game that cannot be: split parts whose
    /// first part is missing, a Wii U title without its code folder, ROMs in a hidden system folder (a Recycle Bin, or
    /// one chkdsk recovered into found.000). Looks a few levels deep, at most a few thousand entries.
    /// </summary>
    internal string NothingInside(string folder)
    {
        var orphans = new SortedSet<string>(FileUtils.PathComparer);
        var noCode = new SortedSet<string>(FileUtils.PathComparer);
        int inSystem = 0, seen = 0;
        var root = Path.GetFullPath(folder);
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true, AttributesToSkip = 0,
            };
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
            {
                if (++seen > 20_000) break;
                if (entry is DirectoryInfo dir)
                {
                    if (dir.Name.Equals("meta", StringComparison.OrdinalIgnoreCase) && dir.Parent is { } title
                        && File.Exists(Path.Combine(dir.FullName, "meta.xml")) && Directory.Exists(Path.Combine(title.FullName, "content"))
                        && !File.Exists(Path.Combine(title.FullName, "code", "app.xml")))
                        noCode.Add(title.Name);
                    continue;
                }
                var file = entry.FullName;
                if (SplitFile.PartIndex(file) > 0)
                {
                    var first = SplitFile.FirstPart(file);
                    if (!File.Exists(first)) orphans.Add(Path.GetFileName(first));
                    continue;
                }
                if (SplitFile.ExtensionOf(file) is { Length: > 0 } ext && RomExtensions.Contains(ext) && UnderSystemFolder(entry, root)) inSystem++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var why = new List<string>();
        if (orphans.Count > 0) why.Add($"first part missing: {string.Join(", ", orphans.Take(5))}{(orphans.Count > 5 ? ", …" : "")}");
        if (noCode.Count > 0) why.Add($"Wii U title without code/app.xml: {string.Join(", ", noCode.Take(3))}{(noCode.Count > 3 ? ", …" : "")}");
        if (inSystem > 0) why.Add($"{inSystem} ROM file(s) in a hidden system folder (Recycle Bin or chkdsk found.000), not added");
        return why.Count == 0 ? NoRomFilesReason : $"{NoRomFilesReason} ({string.Join("; ", why)})";

        static bool UnderSystemFolder(FileSystemInfo entry, string root)
        {
            for (var dir = (entry as FileInfo)?.Directory; dir is not null && dir.FullName.Length > root.Length; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.System) != 0) return true;
            return false;
        }
    }

    // A 0-byte file that is not the first part of a split game.
    private static bool IsEmpty(string file)
    {
        try { return new FileInfo(file) is { Exists: true, Length: 0 } && !SplitFile.HasMoreParts(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private ConsoleDescriptor Describe(Type console) =>
        consoles.FirstOrDefault(c => c.ConsoleType == console) ?? ConsoleModules.Describe(console);

    // A .cue/.gdi takes the files it references (in its folder or below, also when they were not selected): a name
    // prefix would let "Sonic.cue" claim "Sonic 2.iso". Other sheets (.m3u, .ccd, .mds) take the selected files whose
    // names start with their own, the longest matching sheet name winning ("Game 2.m3u" over "Game.m3u").
    private static Dictionary<string, List<string>> FindCompanions(IReadOnlyList<string> sources)
    {
        var result = new Dictionary<string, List<string>>(FileUtils.PathComparer);
        var claimed = new HashSet<string>(FileUtils.PathComparer);
        // A split game's first part takes its other parts (Game.iso.0 → .1, .2 …), selected or not.
        foreach (var first in sources.Where(s => File.Exists(s) && !SplitFile.IsFolderPart(s) && SplitFile.HasMoreParts(s)))
        {
            var parts = SplitFile.Parts(first).Skip(1).Where(claimed.Add).ToList();
            if (parts.Count > 0) result[first] = parts;
        }
        foreach (var sheet in sources.Where(s => DiscSheet.IsSheet(s) && File.Exists(s) && !claimed.Contains(s)))
        {
            var dir = Path.GetDirectoryName(sheet) ?? "";
            var files = DiscSheet.ReadFiles(sheet).Where(DiscSheet.IsLocalReference)
                .Select(f => DiscSheet.Resolve(dir, f))
                .Where(f => File.Exists(f) && !string.Equals(f, sheet, FileUtils.PathComparison) && claimed.Add(f))
                .ToList();
            if (files.Count > 0) result[sheet] = files;
        }

        var sheets = sources.Where(s => File.Exists(s) && SheetExtensions.Contains(Path.GetExtension(s)) && !DiscSheet.IsSheet(s))
            .Select(s => (Path: s, Dir: Path.GetDirectoryName(s), Stem: Path.GetFileNameWithoutExtension(s)))
            .ToList();
        if (sheets.Count == 0) return result;
        foreach (var file in sources.Where(s => File.Exists(s) && !SheetExtensions.Contains(Path.GetExtension(s)) && !claimed.Contains(s)))
        {
            var name = Path.GetFileName(file);
            var dir = Path.GetDirectoryName(file);
            var owner = sheets
                .Where(s => string.Equals(s.Dir, dir, FileUtils.PathComparison) && name.StartsWith(s.Stem, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.Stem.Length)
                .Select(s => s.Path)
                .FirstOrDefault();
            if (owner is null) continue;
            if (!result.TryGetValue(owner, out var list)) result[owner] = list = [];
            list.Add(file);
        }
        return result;
    }

    // A track keeps its place relative to the sheet ("tracks/Game (Track 2).bin"), so the sheet still finds it.
    private static string CompanionDestination(string source, string companion, string folder)
    {
        var relative = Path.GetRelativePath(Path.GetDirectoryName(source) ?? "", companion);
        return DiscSheet.IsLocalReference(relative) ? Path.Combine(folder, relative) : Path.Combine(folder, Path.GetFileName(companion));
    }

    /// <summary>
    /// Moves or copies the items that will change. A failed item is left where it was (a partial copy is removed);
    /// the others go on. Moves are returned as undo steps; copies as the files created.
    /// </summary>
    public static ImportResult Execute(IReadOnlyList<ImportItem> plan, ImportMode mode, IProgress<double>? progress = null, CancellationToken ct = default)
        => Execute(plan, mode, progress, ct, removeEmptied: null);

    /// <summary>
    /// Like <see cref="Execute(IReadOnlyList{ImportItem}, ImportMode, IProgress{double}?, CancellationToken)"/>; after a
    /// move, with <paramref name="removeEmptied"/>, the folders the moved items were in are deleted when nothing but
    /// empty folders is left in them, up to (and with) the folders <paramref name="removeEmptied"/> lists (the picked
    /// ones). Drive roots and library folders stay.
    /// </summary>
    public static ImportResult Execute(IReadOnlyList<ImportItem> plan, ImportMode mode, IProgress<double>? progress, CancellationToken ct,
        IReadOnlyCollection<string>? removeEmptied, IReadOnlyCollection<string>? keep = null)
    {
        var result = ExecuteCore(plan, mode, progress, ct);
        if (mode != ImportMode.Move || removeEmptied is null || result.Undo.Count == 0) return result;
        var removed = RemoveEmptiedFolders(result.Undo.Select(m => m.To), removeEmptied, keep ?? []);
        return result with { RemovedFolders = removed };
    }

    /// <summary>
    /// Deletes the parent folders of <paramref name="movedFrom"/> that hold no file any more (at any depth), walking up
    /// to a folder of <paramref name="limits"/> (deleted too when empty, e.g. the picked "X:\verifiednsp"). Never a drive
    /// root or a folder of <paramref name="keep"/>. Returns what was deleted.
    /// </summary>
    public static IReadOnlyList<string> RemoveEmptiedFolders(IEnumerable<string> movedFrom, IReadOnlyCollection<string> limits,
        IReadOnlyCollection<string> keep)
    {
        var removed = new List<string>();
        var limitSet = limits.Select(l => Path.TrimEndingDirectorySeparator(Path.GetFullPath(l))).ToList();
        var keepSet = keep.Select(k => Path.TrimEndingDirectorySeparator(Path.GetFullPath(k))).ToList();
        foreach (var parent in movedFrom.Select(Path.GetDirectoryName).OfType<string>().Distinct(FileUtils.PathComparer)
                     .OrderByDescending(p => p.Length))
        {
            var dir = Path.TrimEndingDirectorySeparator(parent);
            // Only inside what was picked: a moved file's folder elsewhere (a .cue's tracks folder) is left alone.
            var limit = limitSet.FirstOrDefault(l => Volumes.IsUnder(dir, l));
            if (limit is null) continue;
            while (true)
            {
                if (Path.GetPathRoot(dir) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), dir, FileUtils.PathComparison)) break;
                if (keepSet.Any(k => Volumes.IsUnder(k, dir))) break;
                try
                {
                    if (!Directory.Exists(dir)) { }
                    else if (Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Any()) break;
                    else
                    {
                        Directory.Delete(dir, recursive: true);
                        removed.Add(dir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn($"[Import] Could not remove empty folder '{dir}': {ex.Message}");
                    break;
                }
                if (string.Equals(dir, limit, FileUtils.PathComparison)) break;
                dir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(dir) ?? dir);
            }
        }
        if (removed.Count > 0) AppLog.Info($"[Import] Removed {removed.Count} emptied folder(s).");
        return removed;
    }

    private static ImportResult ExecuteCore(IReadOnlyList<ImportItem> plan, ImportMode mode, IProgress<double>? progress, CancellationToken ct)
    {
        var undo = new List<PathMove>();
        var created = new List<string>();
        var failed = new List<(string, string)>();
        var items = plan.Where(i => i.WillChange && i.Destination is not null).ToList();
        int attempted = 0, done = 0;
        foreach (var item in items)
        {
            // Cancelled: stop, and return what was done so far so it can be undone.
            if (ct.IsCancellationRequested)
                return new ImportResult(undo, created, failed, done, Cancelled: true);
            var folder = Path.GetDirectoryName(item.Destination!)!;
            var steps = new List<(string From, string To, bool IsDirectory)> { (item.Source, item.Destination!, item.IsDirectory) };
            steps.AddRange(item.Companions.Select(c => (c, CompanionDestination(item.Source, c, folder), false)));
            var finished = new List<(string From, string To, bool IsDirectory)>();
            try
            {
                Directory.CreateDirectory(folder);
                foreach (var step in steps)
                {
                    // Checked again here: the plan was made earlier, something may have appeared since.
                    if (File.Exists(step.To) || Directory.Exists(step.To))
                        throw new IOException($"'{step.To}' already exists");
                    // Last guard: a drive, a user's home or one of its folders is never moved, whatever the plan says.
                    if (step.IsDirectory && mode == ImportMode.Move && IsPersonalFolder(step.From))
                        throw new IOException($"'{step.From}' holds personal files: not moved");
                    Directory.CreateDirectory(Path.GetDirectoryName(step.To)!);
                    if (mode == ImportMode.Copy) CopyEntry(step.From, step.To, step.IsDirectory, ct);
                    else if (step.IsDirectory) RomMover.MoveDirectoryVerified(step.From, step.To, ct);
                    else File.Move(step.From, step.To);
                    finished.Add(step);
                }
                foreach (var step in finished)
                {
                    if (mode == ImportMode.Copy) created.Add(step.To);
                    else undo.Add(new PathMove(step.To, step.From, step.IsDirectory));
                }
                done++;
                AppLog.Info($"[Import] {(mode == ImportMode.Copy ? "Copied" : "Moved")} '{item.Source}' → '{item.Destination}'");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // Put back what this item already moved, so a game never ends up split between two folders.
                foreach (var step in finished.AsEnumerable().Reverse())
                    try
                    {
                        if (mode == ImportMode.Copy) Delete(step.To, step.IsDirectory);
                        else if (step.IsDirectory) RomMover.MoveDirectoryVerified(step.To, step.From);
                        else File.Move(step.To, step.From);
                    }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                    {
                        AppLog.Warn($"[Import] Could not put back '{step.To}': {rollback.Message}");
                    }
                if (ex is OperationCanceledException)
                    return new ImportResult(undo, created, failed, done, Cancelled: true);
                failed.Add((item.Source, ex.Message));
                AppLog.Warn($"[Import] {item.Source}: {ex.Message}");
            }
            progress?.Report(++attempted * 100.0 / items.Count);
        }
        return new ImportResult(undo, created, failed, done);
    }

    /// <summary>Deletes what a copy import created (its undo).</summary>
    public static void DeleteCreated(IEnumerable<string> created)
    {
        foreach (var path in created)
            try { Delete(path, Directory.Exists(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"[Import] Could not delete '{path}': {ex.Message}");
            }
    }

    private static void Delete(string path, bool isDirectory)
    {
        if (isDirectory) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    private static void CopyEntry(string from, string to, bool isDirectory, CancellationToken ct)
    {
        if (!isDirectory)
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(from, to, overwrite: false);
            return;
        }
        // Refuses an existing destination; a failed copy removes only what it created.
        RomMover.CopyDirectoryVerified(from, to, ct);
    }
}
