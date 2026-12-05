using RomManagerShared.Base;

namespace RomManagerShared.Utils;

/// <summary>"Put each game in its own folder": a game file and its updates and DLC go into a folder named after it.</summary>
public static class RomGrouping
{
    /// <summary>
    /// Where each file of <paramref name="roms"/> would go: into its title's folder, next to the game (else its update,
    /// else its first DLC). A title is a game with its updates and DLC (<see cref="RomRelations.Link"/>), or updates and
    /// DLC whose game is not there, by title ID (another region's DLC is another title). The folder is named by
    /// <paramref name="folderName"/> (given the title's roms; default: the game's name, <see cref="FileRenamer.GameTitle"/>,
    /// else the title ID). Files join a folder the title already has (a per-game folder with its ID, or one named after
    /// the game). Folder-format roms, files already in place and files of a title whose game is in a console's layout
    /// without a per-game folder yet are left alone. <paramref name="library"/> is every rom of the console.
    /// </summary>
    public static IReadOnlyList<(Rom Rom, string Destination)> Plan(IEnumerable<Rom> roms, IReadOnlyList<Rom>? library = null,
        Func<IReadOnlyList<Rom>, string?>? folderName = null)
    {
        var selected = roms.ToList();
        var all = library is null ? selected : [.. library.Concat(selected).Distinct()];
        var plan = new List<(Rom, string)>();
        var seen = new HashSet<string>(FileUtils.PathComparer);
        var files = selected.Where(r => !r.IsFolderFormat && !string.IsNullOrEmpty(r.Path) && File.Exists(r.Path));
        foreach (var title in files.GroupBy(TitleKey, StringComparer.Ordinal))
        {
            var titleRoms = title.Concat(all.Where(r => string.Equals(TitleKey(r), title.Key, StringComparison.Ordinal)))
                .Distinct().OrderBy(r => r switch { Game => 0, Update => 1, DLC => 2, _ => 3 }).ToList();
            var anchor = titleRoms.FirstOrDefault(r => !r.IsFolderFormat && r.Path is not null);
            if (anchor is null) continue;

            string? target = titleRoms.Select(FolderLayouts.GameFolder).FirstOrDefault(f => f is not null);
            if (target is null)
            {
                // The game is a folder in the console's layout: its per-game folder comes first ("One folder per game"
                // on it), then the packages join it.
                if (titleRoms.Any(r => r.IsFolderFormat && r is Game)) continue;
                target = titleRoms.Where(r => !r.IsFolderFormat).Select(r => FolderLayouts.FileGameFolder(r, all)).FirstOrDefault(f => f is not null);
            }
            if (target is null)
            {
                var name = FileRenamer.SanitizeFileName(folderName is null
                    ? FileRenamer.GameTitle(titleRoms) ?? RomRelations.BaseTitleId(anchor.TitleID) ?? ""
                    : folderName(titleRoms) ?? "");
                if (name.Length == 0) continue;
                var anchorDir = Path.GetDirectoryName(anchor.Path)!;
                // The game already sits in its folder: its updates/DLC join it there.
                target = string.Equals(Path.GetFileName(anchorDir), name, FileUtils.PathComparison)
                    ? anchorDir
                    : Path.Combine(anchorDir, name);
            }
            foreach (var rom in title)
            {
                var destination = Path.Combine(target, Path.GetFileName(rom.Path!));
                if (string.Equals(destination, rom.Path, FileUtils.PathComparison) || !seen.Add(rom.Path!)) continue;
                plan.Add((rom, destination));
            }
        }
        return plan;
    }

    // The title a rom belongs to: its linked game's ID, else its own; a rom without one is a title of its own.
    private static string TitleKey(Rom rom)
    {
        var game = rom switch { Update { RelatedGame: { } g } => g, DLC { RelatedGame: { } g } => g, _ => null };
        return RomRelations.BaseTitleId(game?.TitleID ?? rom.TitleID) ?? "\0" + (game?.Path ?? rom.Path);
    }

    /// <summary>
    /// Moves the planned files (each file once, a sheet with its tracks; roms sharing a file all get the new path).
    /// A file whose destination exists is skipped. Returns the number moved and the failures.
    /// </summary>
    public static (int Moved, List<(string Path, string? Error)> Failed) Execute(IReadOnlyList<(Rom Rom, string Destination)> plan,
        IEnumerable<Rom> library, CancellationToken ct = default)
    {
        var failed = new List<(string, string?)>();
        int moved = 0;
        var sharing = library.Where(r => r.Path is not null).GroupBy(r => r.Path!, FileUtils.PathComparer)
            .ToDictionary(g => g.Key, g => g.ToList(), FileUtils.PathComparer);
        foreach (var (rom, destination) in plan)
        {
            ct.ThrowIfCancellationRequested();
            var source = rom.Path!;
            try
            {
                if (File.Exists(destination)) throw new IOException("A file with this name is already there");
                // A .cue/.gdi set moves with its tracks, or not at all.
                RomMover.MoveFileSet(RomMover.PlanSetMove(rom, destination));
                foreach (var other in sharing.GetValueOrDefault(source) ?? [rom]) other.Path = destination;
                rom.Path = destination;
                moved++;
                AppLog.Info($"[Group] '{source}' → '{destination}'");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add((source, ex.Message));
            }
        }
        return (moved, failed);
    }
}
