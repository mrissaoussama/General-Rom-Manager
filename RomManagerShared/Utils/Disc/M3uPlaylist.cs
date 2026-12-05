using RomManagerShared.Base;

namespace RomManagerShared.Utils.Disc;

/// <summary>
/// <c>.m3u</c> playlists of multi-disc games: one disc file per line (relative to the playlist, or absolute), <c>#</c>
/// lines are comments. When discs are renamed or moved, <see cref="Follow"/> keeps the playlists that list them working.
/// </summary>
public static class M3uPlaylist
{
    public const string Extension = ".m3u";

    public static bool IsPlaylist(string? path) =>
        path is not null && string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>An entry line's name and where it sits in <paramref name="line"/>; null for blank and comment lines.</summary>
    public static (string Name, int Start, int Length)? ParseEntryLine(string line)
    {
        var start = 0;
        while (start < line.Length && char.IsWhiteSpace(line[start])) start++;
        if (start == line.Length || line[start] == '#') return null;
        var name = line[start..].TrimEnd();
        return DiscSheet.IsValidName(name) ? (name, start, name.Length) : null;
    }

    /// <summary>The entries of the playlist, as written, in order. Empty when it cannot be read.</summary>
    public static IReadOnlyList<string> Entries(string path)
    {
        try
        {
            return [.. DiscSheet.ReadLines(path).Select(ParseEntryLine).OfType<(string Name, int, int)>().Select(e => e.Name)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[M3U] {path}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Updates the playlists that list a disc of <paramref name="moves"/> (old → new full path). Playlists are looked
    /// for in each old disc's folder and the folder above it. A playlist whose discs all moved into one other folder,
    /// from its own folder, moves there too; otherwise its entries are rewritten to reach the discs where they are now.
    /// Returns the moves that undo this (playlist now → before, with its entries to write back); a failure is logged
    /// and leaves that playlist as it was.
    /// </summary>
    public static List<PathMove> Follow(IReadOnlyList<(string Old, string New)> moves)
    {
        var undo = new List<PathMove>();
        var changed = moves.Where(m => !string.Equals(m.Old, m.New, FileUtils.PathComparison))
            .GroupBy(m => Path.GetFullPath(m.Old), FileUtils.PathComparer)
            .ToDictionary(g => g.Key, g => Path.GetFullPath(g.First().New), FileUtils.PathComparer);
        if (changed.Count == 0) return undo;

        var folders = changed.Keys.Select(Path.GetDirectoryName).OfType<string>()
            .SelectMany(d => new[] { d, Path.GetDirectoryName(d) }).OfType<string>()
            .Distinct(FileUtils.PathComparer);
        var playlists = folders.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*" + Extension))
            .Where(IsPlaylist)
            .Distinct(FileUtils.PathComparer);

        foreach (var playlist in playlists)
        {
            try
            {
                if (FollowOne(playlist, changed) is { } step) undo.Add(step);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"[M3U] Could not update '{playlist}': {ex.Message}");
            }
        }
        return undo;
    }

    private static PathMove? FollowOne(string playlist, IReadOnlyDictionary<string, string> changed)
    {
        var dir = Path.GetDirectoryName(playlist)!;
        var entries = Entries(playlist);
        var moved = entries.Select(e => (Entry: e, Now: changed.GetValueOrDefault(DiscSheet.Resolve(dir, e))))
            .Where(e => e.Now is not null).ToList();
        if (moved.Count == 0) return null;

        // Every disc left the playlist's folder for the same new one: the playlist goes along.
        var target = playlist;
        var newDirs = moved.Select(m => Path.GetDirectoryName(m.Now!)!).Distinct(FileUtils.PathComparer).ToList();
        if (moved.Count == entries.Count && newDirs is [var newDir]
            && !string.Equals(newDir, dir, FileUtils.PathComparison)
            && entries.All(e => DiscSheet.IsLocalReference(e) && !e.Contains('/') && !e.Contains('\\')))
        {
            var candidate = Path.Combine(newDir, Path.GetFileName(playlist));
            if (!File.Exists(candidate)) target = candidate;
        }

        var targetDir = Path.GetDirectoryName(target)!;
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (entry, now) in moved)
            renames[entry] = Written(entry, targetDir, now!);
        // Entries of discs that did not move, seen from the playlist's new folder (none when it stays).
        if (!string.Equals(target, playlist, FileUtils.PathComparison))
            foreach (var entry in entries.Where(e => !renames.ContainsKey(e)))
                renames[entry] = Written(entry, targetDir, DiscSheet.Resolve(dir, entry));

        var rewrites = renames.Where(r => !string.Equals(r.Key, r.Value, StringComparison.Ordinal))
            .ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
        if (rewrites.Count == 0 && string.Equals(target, playlist, FileUtils.PathComparison)) return null;

        if (!string.Equals(target, playlist, FileUtils.PathComparison)) File.Move(playlist, target);
        try
        {
            DiscSheet.RewriteReferences(target, rewrites);
        }
        catch
        {
            if (!string.Equals(target, playlist, FileUtils.PathComparison)) File.Move(target, playlist);
            throw;
        }
        AppLog.Info($"[M3U] Updated '{Path.GetFileName(playlist)}'" + (target == playlist ? "" : $" and moved it to '{targetDir}'"));
        var back = rewrites.ToDictionary(r => r.Value, r => r.Key, StringComparer.Ordinal);
        return new PathMove(target, playlist, false, back.Count > 0 ? back : null);
    }

    // How a playlist in <folder> names <file>: relative when it can be (another drive cannot), with '/' (read on every
    // OS, emulators on Linux and Android need it) unless the entry used '\'.
    private static string Written(string entry, string folder, string file)
    {
        if (Path.IsPathRooted(entry)) return file;
        var relative = Path.GetRelativePath(folder, file);
        if (Path.IsPathRooted(relative)) return relative;
        return entry.Contains('\\') ? relative.Replace('/', '\\') : relative.Replace('\\', '/');
    }

    /// <summary>
    /// The playlists next to <paramref name="roms"/> without walking the library: in each folder that holds two or more
    /// disc files, and the folder above it. Folders outside <paramref name="roots"/> (when given) are skipped, so an
    /// offline share is never touched. Unreadable folders are skipped.
    /// </summary>
    public static List<string> FindNear(IEnumerable<Rom> roms, IReadOnlyList<string>? roots = null, CancellationToken ct = default)
    {
        var under = roots?.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).ToList();
        bool Inside(string dir) => under is null
            || under.Any(r => string.Equals(dir, r, FileUtils.PathComparison) || dir.StartsWith(r + Path.DirectorySeparatorChar, FileUtils.PathComparison));
        var folders = roms.Where(r => !r.IsFolderFormat && !string.IsNullOrEmpty(r.Path))
            .GroupBy(r => Path.GetDirectoryName(Path.GetFullPath(r.Path!)) ?? "", FileUtils.PathComparer)
            .Where(g => g.Key.Length > 0 && g.Select(r => r.Path).Distinct(FileUtils.PathComparer).Count() > 1)
            .SelectMany(g => new[] { g.Key, Path.GetDirectoryName(g.Key) }).OfType<string>()
            .Where(Inside)
            .Distinct(FileUtils.PathComparer);
        var found = new List<string>();
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            try { found.AddRange(Directory.EnumerateFiles(folder, "*" + Extension).Where(IsPlaylist)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>
    /// Sets <see cref="Rom.Playlist"/> on every disc of <paramref name="roms"/> that one of <paramref name="playlists"/>
    /// lists (the first playlist, in path order, when several do) and clears it on the others. Unreadable playlists are
    /// skipped.
    /// </summary>
    public static void Assign(IReadOnlyCollection<Rom> roms, IEnumerable<string> playlists)
    {
        var discs = new Dictionary<string, List<Rom>>(FileUtils.PathComparer);
        foreach (var rom in roms)
        {
            rom.Playlist = null;
            if (rom.IsFolderFormat || string.IsNullOrEmpty(rom.Path)) continue;
            var key = Path.GetFullPath(rom.Path);
            if (!discs.TryGetValue(key, out var list)) discs[key] = list = [];
            list.Add(rom);
        }
        foreach (var playlist in playlists.Select(Path.GetFullPath).Distinct(FileUtils.PathComparer).Order(FileUtils.PathComparer))
        {
            var dir = Path.GetDirectoryName(playlist)!;
            foreach (var entry in Entries(playlist))
                foreach (var rom in discs.GetValueOrDefault(DiscSheet.Resolve(dir, entry)) ?? [])
                    rom.Playlist ??= playlist;
        }
    }

    /// <summary>
    /// A new playlist for <paramref name="discs"/> (two or more files in one folder): named after the first disc without
    /// its disc tag ("Game (Disc 1).cue" → "Game.m3u", a free name if that one is taken), listing the discs by name.
    /// Null when the discs are fewer than two or in different folders.
    /// </summary>
    // "Disc 2" before "Disc 10".
    private static readonly StringComparer DiscOrder = StringComparer.Create(
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.CompareOptions.NumericOrdering | System.Globalization.CompareOptions.IgnoreCase);

    public static (string Path, IReadOnlyList<string> Entries)? Plan(IEnumerable<string> discs)
    {
        var files = discs.Select(Path.GetFullPath).Distinct(FileUtils.PathComparer)
            .OrderBy(Path.GetFileName, DiscOrder).ToList();
        if (files.Count < 2 || files.Any(IsPlaylist)) return null;
        var dir = Path.GetDirectoryName(files[0]);
        if (dir is null || files.Any(f => !string.Equals(Path.GetDirectoryName(f), dir, FileUtils.PathComparison))) return null;

        var stem = DiscTag.Strip(Path.GetFileNameWithoutExtension(files[0]));
        var path = Path.Combine(dir, stem + Extension);
        for (int i = 1; File.Exists(path); i++) path = Path.Combine(dir, $"{stem} ({i}){Extension}");
        return (path, [.. files.Select(Path.GetFileName).OfType<string>()]);
    }

    /// <summary>Writes a new playlist (UTF-8, one entry per line); fails if the file exists.</summary>
    public static void Create(string path, IReadOnlyList<string> entries)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)) { NewLine = "\n" };
        foreach (var entry in entries) writer.WriteLine(entry);
    }
}
