namespace RomManagerShared.Utils.Disc;

/// <summary>
/// Sheets that describe a disc as several files (<c>.cue</c>, <c>.gdi</c>): the files they reference, as written
/// (relative to the sheet's folder, or absolute). Operations act on the sheet and these files as one unit
/// (<see cref="RomUtils.GetRomFiles"/>).
/// </summary>
public static class DiscSheet
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".cue", ".gdi" };

    /// <summary>True when <paramref name="path"/> is a sheet whose referenced files belong to it.</summary>
    public static bool IsSheet(string? path) => path is not null && Extensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// The files <paramref name="sheetPath"/> references, as written, each once, in sheet order. Empty when the file
    /// is not a sheet or cannot be read.
    /// </summary>
    public static IReadOnlyList<string> ReadFiles(string sheetPath)
    {
        try
        {
            var lines = ReadLines(sheetPath);
            return Path.GetExtension(sheetPath).ToLowerInvariant() switch
            {
                ".cue" => CueSheet.Files(lines),
                ".gdi" => [.. GdiSheet.Read(lines).Select(t => t.File).Distinct(StringComparer.Ordinal)],
                _ => [],
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[Sheet] {sheetPath}: {ex.Message}");
            return [];
        }
    }

    /// <summary>The referenced files of <paramref name="sheetPath"/> that are not on disk, as written in the sheet.</summary>
    public static IReadOnlyList<string> MissingFiles(string sheetPath, IEnumerable<string> referenced)
    {
        var dir = Path.GetDirectoryName(sheetPath) ?? "";
        return [.. referenced.Where(f => !File.Exists(Resolve(dir, f)))];
    }

    /// <summary>
    /// True for a reference in the sheet's folder or below it: those move with the sheet. Absolute and <c>..</c>
    /// references point elsewhere and stay put.
    /// </summary>
    public static bool IsLocalReference(string written) =>
        !Path.IsPathRooted(written) && !written.Split('/', '\\').Contains("..");

    /// <summary>A referenced file's full path: relative names are resolved against the sheet's folder.</summary>
    public static string Resolve(string sheetFolder, string referenced) =>
        Path.GetFullPath(Path.Combine(sheetFolder, referenced));

    /// <summary>
    /// The name <paramref name="written"/> (a reference as written in a sheet) takes when the sheet is renamed from
    /// <paramref name="oldStem"/> to <paramref name="newStem"/>: a file name starting with the old stem gets the new one,
    /// with the rest kept (<c>Game (Track 01).bin</c> → <c>New (Track 01).bin</c>); its folder part is kept. Null when the
    /// track keeps its name (another name, or an absolute or <c>..</c> reference).
    /// </summary>
    public static string? RenamedReference(string written, string oldStem, string newStem)
    {
        if (!IsLocalReference(written)) return null;
        var slash = written.LastIndexOfAny(['/', '\\']);
        var fileName = written[(slash + 1)..];
        if (oldStem.Length == 0 || !fileName.StartsWith(oldStem, StringComparison.OrdinalIgnoreCase)) return null;
        var renamed = written[..(slash + 1)] + newStem + fileName[oldStem.Length..];
        return string.Equals(renamed, written, StringComparison.Ordinal) ? null : renamed;
    }

    /// <summary>
    /// Rewrites the file references of the sheet at <paramref name="sheetPath"/> (cue <c>FILE</c> lines, gdi track lines,
    /// <c>.m3u</c> entries):
    /// each one found in <paramref name="renames"/> (as written → new) is replaced; everything else, line endings and the
    /// text encoding (UTF-8 with or without BOM, else Latin-1) stay as they were. Written through a temporary file.
    /// </summary>
    public static void RewriteReferences(string sheetPath, IReadOnlyDictionary<string, string> renames)
    {
        if (renames.Count == 0) return;
        var bytes = File.ReadAllBytes(sheetPath);
        var hasBom = bytes is [0xEF, 0xBB, 0xBF, ..];
        System.Text.Encoding encoding;
        string text;
        try
        {
            encoding = new System.Text.UTF8Encoding(hasBom, throwOnInvalidBytes: true);
            text = encoding.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        }
        catch (System.Text.DecoderFallbackException)
        {
            encoding = System.Text.Encoding.Latin1;
            text = encoding.GetString(bytes);
        }

        var isGdi = string.Equals(Path.GetExtension(sheetPath), ".gdi", StringComparison.OrdinalIgnoreCase);
        var isM3u = M3uPlaylist.IsPlaylist(sheetPath);
        // Odd entries are the line breaks, kept as they are.
        var parts = System.Text.RegularExpressions.Regex.Split(text, @"(\r\n|\n|\r)");
        var firstLine = true;
        for (int i = 0; i < parts.Length; i += 2)
        {
            var line = parts[i];
            if (isGdi && firstLine && line.Trim().Length > 0) { firstLine = false; continue; }
            (string Name, int Start, int Length)? entry = isGdi
                ? GdiSheet.ParseTrackLine(line) is { } t ? (t.Track.File, t.Start, t.Length) : null
                : isM3u ? M3uPlaylist.ParseEntryLine(line) : CueSheet.ParseFileLine(line);
            if (entry is not { } e || !renames.TryGetValue(e.Name, out var replacement)) continue;
            // A playlist line is the name as is; cue and gdi need quotes around a name with spaces.
            var quoted = e.Start > 0 && line[e.Start - 1] == '"';
            if (!isM3u && !quoted && replacement.Any(char.IsWhiteSpace)) replacement = "\"" + replacement + "\"";
            parts[i] = line[..e.Start] + replacement + line[(e.Start + e.Length)..];
        }
        var result = string.Concat(parts);

        // A Latin-1 sheet keeps its encoding unless a new name needs characters it cannot hold.
        if (encoding is not System.Text.UTF8Encoding && encoding.GetString(encoding.GetBytes(result)) != result)
            encoding = new System.Text.UTF8Encoding(false);
        var temp = sheetPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (hasBom) stream.Write([0xEF, 0xBB, 0xBF]);
                stream.Write(encoding.GetBytes(result));
            }
            File.Move(temp, sheetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // Read-only, shared: sheets sit next to the tracks an emulator may have open.
    internal static List<string> ReadLines(string path)
    {
        using var stream = FileUtils.OpenRead(path);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    // Names that cannot be a file: empty, or with characters no path may hold.
    internal static bool IsValidName(string name) =>
        name.Length > 0 && name.IndexOfAny(Path.GetInvalidPathChars()) < 0;
}

/// <summary>Cue sheets: <c>FILE "Game (Track 01).bin" BINARY</c>, or unquoted <c>FILE Game.bin BINARY</c>.</summary>
public static class CueSheet
{
    /// <summary>Every <c>FILE</c> entry, each once, in order.</summary>
    public static List<string> Files(IEnumerable<string> lines)
    {
        var files = new List<string>();
        foreach (var line in lines)
            if (ParseFileLine(line) is { } entry && !files.Contains(entry.Name, StringComparer.Ordinal))
                files.Add(entry.Name);
        return files;
    }

    /// <summary>The first <c>FILE</c> entry, or null.</summary>
    public static string? FirstFile(IEnumerable<string> lines) =>
        lines.Select(ParseFileLine).FirstOrDefault(e => e is not null)?.Name;

    /// <summary>
    /// A <c>FILE</c> line's name, and where it sits in <paramref name="line"/> (start index, length), so a rename can
    /// replace just the name. Null for other lines.
    /// </summary>
    public static (string Name, int Start, int Length)? ParseFileLine(string line)
    {
        var start = 0;
        while (start < line.Length && char.IsWhiteSpace(line[start])) start++;
        if (line.Length - start < 5 || !line.AsSpan(start, 4).Equals("FILE", StringComparison.OrdinalIgnoreCase)
            || !char.IsWhiteSpace(line[start + 4]))
            return null;
        var i = start + 4;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        if (i >= line.Length) return null;

        if (line[i] == '"')
        {
            var end = line.IndexOf('"', i + 1);
            if (end <= i + 1) return null;
            var quoted = line[(i + 1)..end];
            return DiscSheet.IsValidName(quoted) ? (quoted, i + 1, quoted.Length) : null;
        }

        // Unquoted: the file type (BINARY, MOTOROLA, WAVE…) is the last word.
        var rest = line[i..].TrimEnd();
        var space = rest.LastIndexOfAny([' ', '\t']);
        var name = space > 0 ? rest[..space].TrimEnd() : rest;
        return DiscSheet.IsValidName(name) ? (name, i, name.Length) : null;
    }
}

/// <summary>
/// GDI sheets (Dreamcast): a track count, then one line per track:
/// <c>&lt;track&gt; &lt;lba&gt; &lt;type 4=data/0=audio&gt; &lt;sector size&gt; &lt;file&gt; &lt;offset&gt;</c>; the file may be quoted.
/// </summary>
public static class GdiSheet
{
    public sealed record Track(int Number, long Lba, int Type, int SectorSize, string File);

    /// <summary>The tracks of the sheet at <paramref name="path"/> (opened read-only).</summary>
    public static List<Track> ReadFile(string path) => Read(DiscSheet.ReadLines(path));

    public static List<Track> Read(IEnumerable<string> lines)
    {
        var tracks = new List<Track>();
        foreach (var line in lines.Skip(1))
            if (ParseTrackLine(line) is { } entry)
                tracks.Add(entry.Track);
        return tracks;
    }

    /// <summary>A track line, and where its file name sits in <paramref name="line"/>. Null for anything else.</summary>
    public static (Track Track, int Start, int Length)? ParseTrackLine(string line)
    {
        var trimmedStart = line.Length - line.TrimStart().Length;
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return null;
        string file;
        string[] fields;
        int start;
        var quote = trimmed.IndexOf('"');
        if (quote >= 0)
        {
            var end = trimmed.IndexOf('"', quote + 1);
            if (end < 0) return null;
            file = trimmed[(quote + 1)..end];
            fields = trimmed[..quote].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            start = trimmedStart + quote + 1;
        }
        else
        {
            fields = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 5) return null;
            file = fields[4];
            start = trimmedStart + IndexOfField(trimmed, 4);
        }
        if (fields.Length < 4 || !int.TryParse(fields[0], out var number) || !long.TryParse(fields[1], out var lba)
            || !int.TryParse(fields[2], out var type) || !int.TryParse(fields[3], out var sectorSize)
            || !DiscSheet.IsValidName(file))
            return null;
        return (new Track(number, lba, type, sectorSize, file), start, file.Length);
    }

    // Start of the n-th space-separated field (0-based).
    private static int IndexOfField(string s, int n)
    {
        int i = 0;
        for (int field = 0; ; field++)
        {
            while (i < s.Length && s[i] == ' ') i++;
            if (field == n) return i;
            while (i < s.Length && s[i] != ' ') i++;
        }
    }
}
