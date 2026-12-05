using RomManagerShared.Base;

namespace RomManagerShared.Utils;

/// <summary>
/// A planned move of a title's folder: <see cref="Roms"/> are the roms inside it (they get the new path).
/// <see cref="Skip"/> says why it does not happen.
/// </summary>
public sealed record FolderMove(string From, string To, IReadOnlyList<Rom> Roms, string? Skip = null)
{
    public bool WillMove => Skip is null;
}

/// <summary>
/// Titles stored in a console's installed layout (<see cref="IFolderLayout.LayoutPath"/>: Vita <c>app/PCSE00421</c>,
/// <c>patch/…</c>, <c>addcont/…/LABEL</c>), where folder names are fixed. The readable name goes on a per-game folder
/// around the layout, which holds the layout of that one title and has its title ID in its name:
/// <code>Get Off My Lawn! [PCSE00421]/app/PCSE00421
///                               /patch/PCSE00421
///                               /addcont/PCSE00421/LABEL</code>
/// Rename acts on that folder (<see cref="GameFolder"/>); <see cref="PlanGroupByGame"/> creates it;
/// <see cref="PlanNameFixes"/> puts back names another tool or an older version changed.
/// </summary>
public static class FolderLayouts
{
    // Each title's folder once, with the roms inside it.
    private static IEnumerable<(string Folder, IFolderLayout Layout, List<Rom> Roms)> Units(IEnumerable<Rom> roms) =>
        roms.Where(r => r.IsFolderFormat && r is IFolderLayout && !string.IsNullOrEmpty(r.Path))
            .GroupBy(r => Path.TrimEndingDirectorySeparator(RomUtils.GetRomBaseFolder(r)), FileUtils.PathComparer)
            .Select(g => (g.Key, (IFolderLayout)g.First(), g.ToList()));

    /// <summary>
    /// Folders in the layout whose name is not the one the console expects (each back to its own name), and title
    /// folders out of place in it (<see cref="IFolderLayout.RepairPath"/>), each to where it belongs.
    /// </summary>
    public static IReadOnlyList<FolderMove> PlanNameFixes(IEnumerable<Rom> roms)
    {
        var plan = new List<FolderMove>();
        var taken = new HashSet<string>(FileUtils.PathComparer);
        foreach (var (folder, layout, unitRoms) in Units(roms))
        {
            if (layout.RepairPath(folder) is { } repaired)
            {
                plan.Add(new FolderMove(folder, repaired, unitRoms,
                    !taken.Add(repaired) ? "Another folder of the selection goes there"
                    : Directory.Exists(repaired) || File.Exists(repaired) ? $"'{repaired}' is already there" : null));
                continue;
            }
            if (layout.ExpectedFolderName(folder) is not { Length: > 0 } expected
                || string.Equals(Path.GetFileName(folder), expected, StringComparison.Ordinal))
                continue;
            var target = Path.Combine(Path.GetDirectoryName(folder)!, expected);
            var caseOnly = string.Equals(target, folder, StringComparison.OrdinalIgnoreCase);
            string? skip = null;
            if (!taken.Add(target)) skip = "Another folder of the selection gets this name";
            else if (!caseOnly && (Directory.Exists(target) || File.Exists(target))) skip = $"'{expected}' is already there";
            plan.Add(new FolderMove(folder, target, unitRoms, skip));
        }
        return plan;
    }

    /// <summary>
    /// Moves each title's folders into a per-game folder named "&lt;title&gt; [&lt;title ID&gt;]" next to the layout
    /// (<c>PS Vita/app/PCSE00421</c> → <c>PS Vita/Get Off My Lawn! [PCSE00421]/app/PCSE00421</c>). Titles already in
    /// such a folder are left alone. The game's title names the folder (else its update's, else the title ID).
    /// </summary>
    public static IReadOnlyList<FolderMove> PlanGroupByGame(IEnumerable<Rom> roms) => PlanGroupByGame(roms, null);

    /// <summary>
    /// Like <see cref="PlanGroupByGame(IEnumerable{Rom})"/>, with the per-game folder's name from
    /// <paramref name="folderName"/> (the title's roms, game first; null or empty: the title is skipped with that
    /// reason). The name always keeps the title ID, which is how the folder is found again.
    /// </summary>
    public static IReadOnlyList<FolderMove> PlanGroupByGame(IEnumerable<Rom> roms, Func<IReadOnlyList<Rom>, string?>? folderName)
    {
        var plan = new List<FolderMove>();
        var units = Units(roms)
            .Select(u => (u.Folder, u.Roms, Layout: u.Layout.LayoutPath(u.Folder), Kind: u.Layout))
            .Where(u => u.Layout is not null && !string.IsNullOrWhiteSpace(u.Roms[0].TitleID))
            .ToList();
        // Titles that already have a per-game folder: the rest of the title joins it (same parent folder only).
        var existing = units.Select(u => (Root: LayoutRoot(u.Folder, u.Layout!), Id: u.Roms[0].TitleID!.ToUpperInvariant()))
            .Where(t => Path.GetFileName(t.Root).Contains(t.Id, StringComparison.OrdinalIgnoreCase))
            .GroupBy(t => (Parent: Path.GetDirectoryName(t.Root) ?? "", t.Id))
            .ToDictionary(g => (g.Key.Parent.ToUpperInvariant(), g.Key.Id), g => g.First().Root);
        foreach (var title in units.GroupBy(u => (Root: LayoutRoot(u.Folder, u.Layout!), Id: u.Roms[0].TitleID!.ToUpperInvariant())))
        {
            var companions = title.First().Kind.CompanionFolders(title.Key.Id).ToList();
            if (Path.GetFileName(title.Key.Root).Contains(title.Key.Id, StringComparison.OrdinalIgnoreCase))
            {
                // Already in its folder: its licenses still next to the folder join it.
                if (Path.GetDirectoryName(title.Key.Root) is { } outside)
                    plan.AddRange(CompanionMoves(outside, title.Key.Root, companions));
                continue;
            }
            var all = title.SelectMany(u => u.Roms).OrderBy(r => r switch { Game => 0, Update => 1, DLC => 2, _ => 3 }).ToList();
            if (existing.TryGetValue((title.Key.Root.ToUpperInvariant(), title.Key.Id), out var joined))
            {
                foreach (var unit in title)
                {
                    var target = Path.Combine(joined, unit.Layout!);
                    plan.Add(new FolderMove(unit.Folder, target, unit.Roms,
                        Directory.Exists(target) || File.Exists(target) ? "Already in the game's folder" : null));
                }
                // Its licenses: planned with the per-game folder's own entry (above).
                continue;
            }
            string? name;
            if (folderName is null)
            {
                var title0 = TitleOf(all.OfType<Game>()) ?? TitleOf(all.OfType<Update>()) ?? TitleOf(all.Where(r => r is not DLC));
                name = title0 is null ? title.Key.Id : $"{title0} [{title.Key.Id}]";
            }
            else
                name = folderName(all);
            name = FileRenamer.SanitizeFileName(name ?? "");
            if (name.Length > 0 && !name.Contains(title.Key.Id, StringComparison.OrdinalIgnoreCase))
                name = FileRenamer.SanitizeFileName($"{name} [{title.Key.Id}]");
            if (name.Length == 0)
            {
                plan.AddRange(title.Select(u => new FolderMove(u.Folder, u.Folder, u.Roms, "The template gives an empty name")));
                continue;
            }
            var gameFolder = Path.Combine(title.Key.Root, name);
            foreach (var unit in title)
            {
                var target = Path.Combine(gameFolder, unit.Layout!);
                plan.Add(new FolderMove(unit.Folder, target, unit.Roms,
                    Directory.Exists(target) || File.Exists(target) ? "Already in the game's folder" : null));
            }
            plan.AddRange(CompanionMoves(title.Key.Root, gameFolder, companions));
        }
        return plan;
    }

    // A title's companion folders (licenses) that exist under `from`, each to the same place under `gameFolder`.
    private static IEnumerable<FolderMove> CompanionMoves(string from, string gameFolder, IEnumerable<string> companions)
    {
        foreach (var relative in companions)
        {
            var source = Path.Combine(from, relative);
            if (!Directory.Exists(source)) continue;
            var target = Path.Combine(gameFolder, relative);
            yield return new FolderMove(source, target, [], Directory.Exists(target) || File.Exists(target) ? "Already in the game's folder" : null);
        }
    }

    /// <summary>
    /// The folder of a title stored as files (a PS4 game with its update and DLC packages): the rom's folder when its
    /// name has the title ID, or when it is named after the game and holds only that title's files (a folder made by an
    /// older version). Null for any other folder, which then is never renamed. <paramref name="library"/> is every rom of
    /// the console.
    /// </summary>
    public static string? FileGameFolder(Rom rom, IEnumerable<Rom> library)
    {
        if (rom.IsFolderFormat || string.IsNullOrEmpty(rom.Path) || RomRelations.BaseTitleId(rom.TitleID) is not { } id) return null;
        var dir = Path.GetDirectoryName(rom.Path);
        if (string.IsNullOrEmpty(dir) || string.Equals(Path.GetPathRoot(dir), dir, FileUtils.PathComparison)) return null;
        var name = Path.GetFileName(dir);
        if (NameHasId(name, id)) return dir;
        var files = library.Where(r => !r.IsFolderFormat && r.Path is not null
                                       && string.Equals(Path.GetDirectoryName(r.Path), dir, FileUtils.PathComparison)).ToList();
        if (files.Count == 0 || files.Any(r => !string.Equals(RomRelations.BaseTitleId(r.TitleID), id, StringComparison.Ordinal)))
            return null;
        return FileRenamer.GameTitle(files) is { } title
               && string.Equals(FileRenamer.SanitizeFileName(title), name, StringComparison.OrdinalIgnoreCase) ? dir : null;
    }

    /// <summary>
    /// The per-game folder around a title's layout folder (the layout root, when its name has the title ID), which
    /// rename acts on instead of the fixed folder; null when there is none.
    /// </summary>
    public static string? GameFolder(Rom rom)
    {
        if (!rom.IsFolderFormat || rom is not IFolderLayout layout || string.IsNullOrEmpty(rom.Path) || string.IsNullOrWhiteSpace(rom.TitleID))
            return null;
        var folder = Path.TrimEndingDirectorySeparator(RomUtils.GetRomBaseFolder(rom));
        if (layout.LayoutPath(folder) is not { } relative) return null;
        var root = LayoutRoot(folder, relative);
        return Path.GetFileName(root).Contains(rom.TitleID, StringComparison.OrdinalIgnoreCase) ? root : null;
    }

    /// <summary>
    /// Moves the planned folders (same drive: renames). A move whose target appeared since the plan is skipped.
    /// The roms inside get their new paths; layout folders the moves left empty (<c>app</c>, <c>addcont/ID</c>) go.
    /// </summary>
    public static (int Moved, List<(string Path, string? Error)> Failed) Execute(IReadOnlyList<FolderMove> plan,
        CancellationToken ct = default)
    {
        int moved = 0;
        var failed = new List<(string, string?)>();
        foreach (var move in plan.Where(m => m.WillMove))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (string.Equals(move.From, move.To, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(move.From, move.To, StringComparison.Ordinal))
                {
                    // Case-only rename: through a temporary name, which every file system accepts.
                    var temp = move.To + ".rename-" + Guid.NewGuid().ToString("N");
                    Directory.Move(move.From, temp);
                    Directory.Move(temp, move.To);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
                    RomMover.MoveDirectoryVerified(move.From, move.To, ct);
                }
                foreach (var rom in move.Roms)
                    rom.Path = Path.Combine(move.To, Path.GetRelativePath(move.From, rom.Path!));
                RemoveEmptyParents(move.From, levels: 2);
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add((move.From, ex.Message));
                AppLog.Warn($"[Folders] '{move.From}' → '{move.To}': {ex.Message}");
            }
        }
        return (moved, failed);
    }

    /// <summary>True when <paramref name="name"/> has the whole <paramref name="id"/> in it, not as part of a word ("1" is no ID of "batch1x").</summary>
    public static bool NameHasId(string name, string id)
    {
        if (id.Length == 0) return false;
        for (int i = name.IndexOf(id, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = name.IndexOf(id, i + 1, StringComparison.OrdinalIgnoreCase))
            if ((i == 0 || !char.IsLetterOrDigit(name[i - 1])) && (i + id.Length == name.Length || !char.IsLetterOrDigit(name[i + id.Length])))
                return true;
        return false;
    }

    private static string LayoutRoot(string folder, string layoutPath) =>
        Path.TrimEndingDirectorySeparator(folder[..^layoutPath.Length]);

    private static string? TitleOf(IEnumerable<Rom> roms) =>
        roms.SelectMany(r => r.Titles ?? []).Select(t => t.Value).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    // The "app" / "addcont/PCSE00421" folders a move emptied (they held the moved folder, so they were not empty before).
    private static void RemoveEmptyParents(string movedFolder, int levels)
    {
        var dir = Path.GetDirectoryName(movedFolder);
        for (int i = 0; i < levels && dir is not null; i++, dir = Path.GetDirectoryName(dir))
        {
            try
            {
                if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) return;
                Directory.Delete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        }
    }
}
