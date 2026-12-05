using Microsoft.Extensions.Logging;
using RomManagerShared.Base;

namespace RomManagerShared.Utils;

/// <summary>Result of a single ROM move operation.</summary>
public sealed record MoveResult(
    string SourcePath,
    string DestinationPath,
    bool Success,
    bool WasDryRun,
    string? ErrorMessage = null)
{
    public bool Changed => !string.Equals(SourcePath, DestinationPath, FileUtils.PathComparison);
}

/// <summary>
/// Moves ROM files to a structured target directory.
/// Preserves the relative sub-structure inside targetRoot by default.
/// </summary>
public sealed class RomMover
{
    private readonly string _targetRoot;
    private readonly ILogger? _logger;

    /// <param name="logger">Where moves are logged; the app log when not given.</param>
    public RomMover(string targetRoot, ILogger? logger = null)
    {
        _targetRoot = targetRoot ?? throw new ArgumentNullException(nameof(targetRoot));
        _logger = logger ?? AppLog.For<RomMover>();
    }

    // ── Public API ────────────────────────────────────────────────────────

    /// <summary>Preview moves without touching any files.</summary>
    public IReadOnlyList<MoveResult> PreviewMoves(IEnumerable<Rom> roms, string? commonSourceRoot = null)
        => MoveCore(roms, commonSourceRoot, dryRun: true);

    /// <summary>Move files synchronously.</summary>
    public IReadOnlyList<MoveResult> MoveFiles(IEnumerable<Rom> roms, string? commonSourceRoot = null)
        => MoveCore(roms, commonSourceRoot, dryRun: false);

    /// <summary>Move files asynchronously with cancellation support.</summary>
    public Task<IReadOnlyList<MoveResult>> MoveFilesAsync(
        IEnumerable<Rom> roms,
        string? commonSourceRoot = null,
        CancellationToken ct = default)
        => Task.Run(() => MoveCore(roms, commonSourceRoot, dryRun: false, ct), ct);

    // ── Core ──────────────────────────────────────────────────────────────

    private IReadOnlyList<MoveResult> MoveCore(
        IEnumerable<Rom> roms,
        string? commonSourceRoot,
        bool dryRun,
        CancellationToken ct = default)
    {
        var results = new List<MoveResult>();
        var romList = roms?.Where(r => !string.IsNullOrEmpty(r.Path)).ToList();
        if (romList is null || romList.Count == 0) return results;

        // Folder-format roms (Wii U, PS3, Xbox) move as their whole folder; roms sharing a file or folder move once. A rom
        // inside a folder that moves (a PS3 game's .pkg next to its PS3_GAME) goes with it, not after it on its own.
        var units = Nest(romList.GroupBy(UnitPath, FileUtils.PathComparer)
            .Select(g => (Path: g.Key, Roms: g.ToList())).ToList());

        // Infer common source root from the units' parent directories when not supplied
        string sourceRoot = commonSourceRoot
            ?? FindCommonRoot(units.Select(u => Path.GetDirectoryName(Path.GetFullPath(u.Path)) ?? u.Path));

        if (!dryRun)
        {
            // A folder that cannot be made fails every unit, so the operation reports it instead of "Done: 0 moved".
            try { Directory.CreateDirectory(_targetRoot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                var error = $"Cannot create '{_targetRoot}': {ex.Message}";
                _logger?.LogError("{Error}", error);
                return [.. units.Select(u => new MoveResult(u.Path, _targetRoot, false, false, error))];
            }
        }

        var full = 0;
        foreach (var unit in units)
        {
            ct.ThrowIfCancellationRequested();
            // Free space is checked per game: what fits moves, the rest stays and says why (a reserve is kept so the
            // drive never fills up).
            if (!dryRun && SpaceShortfall(_targetRoot, RomUtils.GetRomFiles(unit.Roms[0])) is { } shortfall)
            {
                full++;
                results.Add(new MoveResult(unit.Path, _targetRoot, false, false, shortfall));
                continue;
            }
            results.Add(Directory.Exists(unit.Path)
                ? MoveFolder(unit.Path, unit.Roms, sourceRoot, dryRun, ct)
                : MoveOne(unit.Roms[0], sourceRoot, dryRun, [.. unit.Roms.Skip(1)]));
        }
        if (full > 0) _logger?.LogWarning("{Count} item(s) not moved: not enough free space at '{Target}'", full, _targetRoot);

        return results;
    }

    // Units inside a folder unit join it: their roms' paths follow the folder.
    private static List<(string Path, List<Rom> Roms)> Nest(List<(string Path, List<Rom> Roms)> units)
    {
        var folders = units.Where(u => Directory.Exists(u.Path))
            .Select(u => (Prefix: Volumes.WithSeparator(Path.GetFullPath(u.Path)), Unit: u))
            .OrderBy(f => f.Prefix.Length).ToList();
        if (folders.Count == 0) return units;
        var result = new List<(string Path, List<Rom> Roms)>();
        foreach (var unit in units)
        {
            var full = Path.GetFullPath(unit.Path);
            var owner = folders.FirstOrDefault(f => !ReferenceEquals(f.Unit.Roms, unit.Roms) && full.StartsWith(f.Prefix, FileUtils.PathComparison));
            if (owner.Unit.Roms is { } roms) roms.AddRange(unit.Roms);
            else result.Add(unit);
        }
        return result;
    }

    private static string UnitPath(Rom rom) =>
        rom.IsFolderFormat ? RomUtils.GetRomBaseFolder(rom) : rom.Path!;

    /// <summary>
    /// <paramref name="path"/> relative to <paramref name="root"/>, or just its name when it is not under the root
    /// (another drive, or a relative path that would climb out with <c>..</c>).
    /// </summary>
    internal static string RelativeUnder(string root, string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (string.IsNullOrEmpty(root)) return name;
        string relative;
        try { relative = Path.GetRelativePath(root, path); }
        catch (ArgumentException) { return name; }
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return name;
        return relative;
    }

    private MoveResult MoveFolder(string folder, IReadOnlyList<Rom> roms, string sourceRoot, bool dryRun, CancellationToken ct)
    {
        var relative = RelativeUnder(sourceRoot, folder);
        var dest = Path.Combine(_targetRoot, relative);
        if (string.Equals(Path.GetFullPath(folder), Path.GetFullPath(dest), FileUtils.PathComparison))
            return new MoveResult(folder, dest, true, dryRun);
        for (int i = 1; Directory.Exists(dest) || File.Exists(dest); i++)
            dest = Path.Combine(_targetRoot, $"{relative} ({i})");
        if (dryRun)
            return new MoveResult(folder, dest, true, WasDryRun: true);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            MoveDirectoryVerified(folder, dest, ct);
            foreach (var rom in roms)
                rom.Path = Path.Combine(dest, Path.GetRelativePath(folder, rom.Path!));
            _logger?.LogInformation("Moved folder '{Folder}' → '{Dest}'", folder, dest);
            return new MoveResult(folder, dest, true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError(ex, "Failed to move folder '{Src}'", folder);
            return new MoveResult(folder, dest, false, false, ex.Message);
        }
    }

    /// <summary>
    /// Same volume: a rename (if a locked file makes it fail, the source stays whole). Across volumes: copy every
    /// file, check each copy's length, and only then delete the source. A failed copy removes only what it created
    /// and leaves the source untouched. <paramref name="dest"/> must not exist.
    /// </summary>
    public static void MoveDirectoryVerified(string source, string dest, CancellationToken ct = default)
    {
        if (Directory.Exists(dest) || File.Exists(dest))
            throw new IOException($"'{dest}' already exists");
        if (FileUtils.IsSameVolume(source, dest))
        {
            Directory.Move(source, dest);
            return;
        }
        CopyDirectoryVerified(source, dest, ct);
        Directory.Delete(source, recursive: true);
    }

    /// <summary>
    /// Copies a folder (empty sub-folders included) and checks each copy's length. <paramref name="dest"/> must not
    /// exist. On failure or cancellation, deletes only the files and folders this call created, then rethrows.
    /// </summary>
    public static void CopyDirectoryVerified(string source, string dest, CancellationToken ct = default)
    {
        if (Directory.Exists(dest) || File.Exists(dest))
            throw new IOException($"'{dest}' already exists");
        var createdFiles = new List<string>();
        var createdDirs = new List<string>();
        try
        {
            CreateTracked(dest, createdDirs);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(dest, Path.GetRelativePath(source, file));
                CreateTracked(Path.GetDirectoryName(target)!, createdDirs);
                File.Copy(file, target, overwrite: false);
                createdFiles.Add(target);
                if (new FileInfo(target).Length != new FileInfo(file).Length)
                    throw new IOException($"Copy of '{file}' is incomplete");
            }
            foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                CreateTracked(Path.Combine(dest, Path.GetRelativePath(source, dir)), createdDirs);
        }
        catch
        {
            RemoveCreated(createdFiles, createdDirs);
            throw;
        }
    }

    /// <summary>Deletes the given files, then the given folders deepest first; a folder that is not empty stays.</summary>
    internal static void RemoveCreated(IEnumerable<string> files, IEnumerable<string> dirs)
    {
        foreach (var file in files)
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var dir in dirs.OrderByDescending(d => d.Length))
            try { Directory.Delete(dir, recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Creates a folder and its missing parents, adding the ones that did not exist to <paramref name="created"/>.</summary>
    internal static void CreateTracked(string dir, List<string> created)
    {
        var missing = new Stack<string>();
        for (var d = dir; !string.IsNullOrEmpty(d) && !Directory.Exists(d); d = Path.GetDirectoryName(d))
            missing.Push(d);
        foreach (var d in missing)
        {
            Directory.CreateDirectory(d);
            created.Add(d);
        }
    }

    private MoveResult MoveOne(Rom rom, string sourceRoot, bool dryRun, IReadOnlyList<Rom>? sameFile = null)
    {
        string src = rom.Path!;

        // Relative path from the source root, to preserve the structure
        string dest = Path.Combine(_targetRoot, RelativeUnder(sourceRoot, src));
        dest = GetUniqueDestPath(dest, src);

        if (dryRun)
            return new MoveResult(src, dest, true, WasDryRun: true);

        // Skip if already there
        if (string.Equals(src, dest, FileUtils.PathComparison))
            return new MoveResult(src, dest, true, false);

        try
        {
            // A .cue/.gdi set moves with its tracks, or not at all.
            MoveFileSet(PlanSetMove(rom, dest));
            rom.Path = dest;
            foreach (var other in sameFile ?? []) other.Path = dest;
            _logger?.LogInformation("Moved '{File}' → '{Dest}'", Path.GetFileName(src), dest);
            return new MoveResult(src, dest, true, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError(ex, "Failed to move '{Src}'", src);
            return new MoveResult(src, dest, false, false, ex.Message);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    /// <summary>
    /// The moves that take <paramref name="rom"/>'s file to <paramref name="destination"/>: the file first, then the
    /// tracks its sheet references (<see cref="RomUtils.GetMovableCompanions"/>), keeping their path relative to the
    /// sheet. Tracks that are not on disk are left out.
    /// </summary>
    public static List<(string From, string To)> PlanSetMove(Rom rom, string destination)
    {
        var moves = new List<(string, string)> { (rom.Path!, destination) };
        var destDir = Path.GetDirectoryName(destination)!;
        foreach (var (file, relative) in RomUtils.GetMovableCompanions(rom))
        {
            if (File.Exists(file)) moves.Add((file, Path.Combine(destDir, relative)));
            else AppLog.Warn($"[Move] {rom.Path}: track '{relative}' is missing; moving the rest of the set.");
        }
        return moves;
    }

    /// <summary>
    /// Moves files as one unit. Every destination is checked first (none may exist); if a move fails part way, the
    /// files already moved go back and the folders this call created are removed, then the error is rethrown.
    /// </summary>
    public static void MoveFileSet(IReadOnlyList<(string From, string To)> moves)
    {
        // A case-only rename ("game.bin" → "Game.bin") finds its own file: that is no collision.
        foreach (var (from, to) in moves)
            if (!string.Equals(from, to, FileUtils.PathComparison) && (File.Exists(to) || Directory.Exists(to)))
                throw new IOException($"'{to}' already exists");
        if (moves.Select(m => m.To).Distinct(FileUtils.PathComparer).Count() != moves.Count)
            throw new IOException("Two files of the set would get the same name");
        var done = new List<(string From, string To)>();
        var createdDirs = new List<string>();
        try
        {
            foreach (var (from, to) in moves)
            {
                if (string.Equals(from, to, StringComparison.Ordinal)) continue;
                CreateTracked(Path.GetDirectoryName(to)!, createdDirs);
                File.Move(from, to);
                done.Add((from, to));
            }
        }
        catch
        {
            for (int i = done.Count - 1; i >= 0; i--)
            {
                try { File.Move(done[i].To, done[i].From); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Error($"[Move] Could not put '{done[i].To}' back to '{done[i].From}': {ex.Message}");
                }
            }
            RemoveCreated([], createdDirs);
            throw;
        }
    }

    private static string GetUniqueDestPath(string dest, string sourcePath)
    {
        if (string.Equals(dest, sourcePath, FileUtils.PathComparison) || !Exists(dest))
            return dest;

        string dir = Path.GetDirectoryName(dest) ?? "";
        string name = Path.GetFileNameWithoutExtension(dest);
        string ext = Path.GetExtension(dest);
        int i = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name} ({i++}){ext}"); }
        while (Exists(candidate));
        return candidate;

        // A folder with the file's name is a collision too.
        static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>
    /// The deepest folder that contains every path, with a trailing separator (<c>C:\</c>, <c>/</c>), or "" when
    /// they share none (different drives).
    /// </summary>
    internal static string FindCommonRoot(IEnumerable<string> paths)
    {
        string[]? common = null;
        foreach (var p in paths)
        {
            var parts = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (common == null) { common = parts; continue; }
            int i = 0;
            while (i < common.Length && i < parts.Length &&
                   string.Equals(common[i], parts[i], FileUtils.PathComparison)) i++;
            common = common[..i];
        }
        if (common is null or { Length: 0 }) return "";
        return string.Join(Path.DirectorySeparatorChar, common) + Path.DirectorySeparatorChar;
    }

    // Free space on the target's volume for the units not already on it (a rename needs none).
    /// <summary>Free space kept on the target drive: 2% of it, at least 10 GB (the library's database may live there).</summary>
    internal static long Reserve(long driveSize) => Math.Max(10L * 1024 * 1024 * 1024, driveSize / 50);

    // Why the files do not fit on the target drive (null when they do, are on it already, or it cannot be told).
    private static string? SpaceShortfall(string targetRoot, IEnumerable<string> files)
    {
        try
        {
            var volume = FileUtils.VolumeRoot(targetRoot);
            if (string.IsNullOrEmpty(volume)) return null;
            long needed = files.Where(f => !FileUtils.IsSameVolume(f, targetRoot)).Sum(f =>
            {
                try
                {
                    return Directory.Exists(f) ? FileUtils.GetDirectorySize(f) : new FileInfo(f).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0L; }
            });
            if (needed == 0) return null;
            var drive = new DriveInfo(volume);
            var usable = drive.AvailableFreeSpace - Reserve(drive.TotalSize);
            return usable >= needed ? null
                : $"Not enough free space at '{targetRoot}': needs {FileUtils.FormatFileSize(needed)}, "
                  + $"{FileUtils.FormatFileSize(Math.Max(0, usable))} usable ({FileUtils.FormatFileSize(Reserve(drive.TotalSize))} kept free)";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // assume ok if detection fails
        }
    }
}
