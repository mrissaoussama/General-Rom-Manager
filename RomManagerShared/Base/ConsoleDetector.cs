using System.Reflection;
using System.Text.RegularExpressions;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;

namespace RomManagerShared.Base;

/// <summary>Guesses which console a folder belongs to from the file extensions inside it (and, for shared
/// extensions, the files' first bytes), or from a title ID in its name.</summary>
public static partial class ConsoleDetector
{
    public sealed record Guess(Type Console, double Score, int Files);

    /// <summary>Reads the header of a file with a shared extension and says whether a console may own it.</summary>
    public delegate bool HeaderCheck(Type console, string path, ReadOnlySpan<byte> header);

    /// <summary>True when the console's parsers would look at the file at all (<see cref="IRomParserExecutor.Claims"/>:
    /// the extension, and a parser's <see cref="IPathFilter"/>, e.g. only a Wii U game's <c>code/app.xml</c>).</summary>
    public delegate bool PathCheck(Type console, string path);

    /// <summary>
    /// Scores each console by the files whose extension it parses. Extensions shared by several consoles
    /// (iso, pkg) count for each of them proportionally less, so unique formats decide. With
    /// <paramref name="check"/>, up to <paramref name="sniffLimit"/> such files (and files without an extension, which
    /// only header checks can claim) are opened: only the consoles whose parsers accept the header share them, and a
    /// file that none accepts does not count. Files without an extension beyond the limit do not count either.
    /// </summary>
    public static IReadOnlyList<Guess> Rank(IEnumerable<string> files, IReadOnlyDictionary<Type, IReadOnlyCollection<string>> extensionsByConsole,
        HeaderCheck? check = null, int sniffLimit = 50, PathCheck? claims = null)
    {
        var owners = extensionsByConsole
            .SelectMany(kv => kv.Value.Select(e => (Ext: e.TrimStart('.').ToLowerInvariant(), Console: kv.Key)))
            .GroupBy(x => x.Ext)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Console).Distinct().ToList());

        var scores = new Dictionary<Type, (double Score, int Files)>();
        var documentLimit = 200;
        foreach (var file in files)
        {
            // An archive counts as what is in it: the consoles of its files (headers read when they share an extension).
            if (Utils.RomArchive.IsArchive(file))
            {
                if (ArchiveOwners(file, owners, check, ref sniffLimit) is { Count: > 0 } inside)
                    foreach (var console in inside)
                    {
                        var (score, count) = scores.GetValueOrDefault(console);
                        scores[console] = (score + 1.0 / inside.Count, count + 1);
                    }
                continue;
            }
            // A split game's part counts as the whole game's extension ("Game.iso.1" → iso).
            var ext = Utils.SplitFile.ExtensionOf(file);
            if (!owners.TryGetValue(ext, out var consoles)) continue;
            if (claims is not null)
            {
                consoles = [.. consoles.Where(c => claims(c, file))];
                if (consoles.Count == 0) continue;
            }
            if (check is not null && DocumentExtensions.Contains(ext))
            {
                // Past the budget they do not count: the ones checked already tell whether these are ROMs.
                if (documentLimit-- <= 0) continue;
                consoles = Sniff(file, consoles, check);
                if (consoles.Count == 0) continue;
            }
            else if (check is not null && (consoles.Count > 1 || ext.Length == 0))
            {
                if (sniffLimit-- > 0) consoles = Sniff(file, consoles, check);
                else if (ext.Length == 0) continue;
                if (consoles.Count == 0) continue;
            }
            foreach (var console in consoles)
            {
                var (score, count) = scores.GetValueOrDefault(console);
                scores[console] = (score + 1.0 / consoles.Count, count + 1);
            }
        }
        return [.. scores.Select(kv => new Guess(kv.Key, kv.Value.Score, kv.Value.Files)).OrderByDescending(g => g.Score)];
    }

    // The consoles the files in an archive belong to: each file's extension, its header when the extension is shared.
    private static List<Type> ArchiveOwners(string archive, Dictionary<string, List<Type>> owners, HeaderCheck? check, ref int sniffLimit)
    {
        var found = new List<Type>();
        foreach (var entry in Utils.RomArchive.List(archive).Where(e => Utils.SplitFile.PartIndex(e.Name) <= 0).Take(200))
        {
            // Files without an extension in an archive are not ROMs read from it (only header and place tell them apart).
            if (entry.Extension.Length == 0 || Utils.RomArchive.IsArchiveExtension(entry.Extension)
                || !owners.TryGetValue(entry.Extension, out var consoles)) continue;
            if (check is not null && (consoles.Count > 1 || DocumentExtensions.Contains(entry.Extension)) && sniffLimit-- > 0
                && Utils.RomArchive.ReadHeader(archive, entry, FileMagic.HeaderLength) is { } header)
            {
                var place = Path.Combine(Path.GetDirectoryName(archive) ?? "", Path.GetFileName(entry.Name));
                consoles = [.. consoles.Where(c => check(c, place, header))];
            }
            foreach (var console in consoles)
                if (!found.Contains(console)) found.Add(console);
        }
        return found;
    }

    // ROM extensions that other programs use too (Markdown ".md", PC games' and Doom's ".wad"): their header is
    // always checked.
    // SQL Server databases are ".mdf" (Saturn images too), disk images and data files ".img"/".bin".
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase) { "md", "wad", "vpk", "mdf", "img", "bin" };

    private static List<Type> Sniff(string file, List<Type> consoles, HeaderCheck check)
    {
        byte[] header;
        try { header = FileMagic.ReadHeader(file); }
        catch (IOException) { return consoles; }
        catch (UnauthorizedAccessException) { return consoles; }
        return [.. consoles.Where(c => check(c, file, header))];
    }

    // "CUSA00190", "PCSE-00005", "[PCSG00758_V2.0]": four letters and five digits, not inside a longer word or number.
    [GeneratedRegex(@"(?<![A-Za-z])([A-Za-z]{4})[-_]?(\d{5})(?!\d)")]
    private static partial Regex TitleIdPattern();

    /// <summary>Title ID prefix → console, from <see cref="TitleIdPrefixesAttribute"/> on the given consoles.</summary>
    public static IReadOnlyDictionary<string, Type> TitleIdOwners(IEnumerable<Type> consoles)
    {
        var owners = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var console in consoles)
            foreach (var prefix in console.GetCustomAttribute<TitleIdPrefixesAttribute>()?.Prefixes ?? [])
                if (!owners.TryAdd(prefix, console) && owners[prefix] != console) shared.Add(prefix);
        foreach (var prefix in shared) owners.Remove(prefix); // two consoles claim it: it decides nothing
        return owners;
    }

    /// <summary>The console of the title IDs in <paramref name="name"/> (null when none, or they disagree).</summary>
    public static Type? FromName(string name, IReadOnlyDictionary<string, Type> owners)
    {
        Type? found = null;
        foreach (Match match in TitleIdPattern().Matches(name))
        {
            if (!owners.TryGetValue(match.Groups[1].Value, out var console)) continue;
            if (found is not null && found != console) return null;
            found = console;
        }
        return found;
    }

    /// <summary>
    /// The console most names under <paramref name="folder"/> point at (its own name first, then the files and folders
    /// in it, then one level down, e.g. <c>app/PCSE00421</c>); null when there is no title ID or no majority. The names
    /// of a level only count when at least half of its entries carry a title ID: one game in a downloads folder does not
    /// make the folder that game's console's.
    /// </summary>
    public static Type? FromFolderNames(string folder, IReadOnlyDictionary<string, Type> owners, int limit = 2000)
    {
        if (owners.Count == 0) return null;
        if (FromName(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), owners) is { } own) return own;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true };
        List<string> entries;
        try { entries = [.. Directory.EnumerateFileSystemEntries(folder, "*", options).Take(limit)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var prefix = Path.TrimEndingDirectorySeparator(folder).Length + 1;
        foreach (var level in entries.GroupBy(e => e.Length > prefix && e[prefix..].Contains(Path.DirectorySeparatorChar) ? 1 : 0).OrderBy(g => g.Key))
        {
            var votes = new Dictionary<Type, int>();
            int named = 0, all = 0;
            foreach (var entry in level)
            {
                all++;
                if (FromName(Path.GetFileName(entry), owners) is not { } console) continue;
                named++;
                votes[console] = votes.GetValueOrDefault(console) + 1;
            }
            if (named == 0 || named * 2 < all) continue;
            var best = votes.MaxBy(v => v.Value);
            return best.Value * 2 > named ? best.Key : null;
        }
        return null;
    }

    /// <summary>Files under <paramref name="root"/>, two levels deep and capped, so big shares stay fast.</summary>
    public static IEnumerable<string> SampleFiles(string root, int limit = 5000)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
        return Directory.EnumerateFiles(root, "*", options).Take(limit);
    }
}
