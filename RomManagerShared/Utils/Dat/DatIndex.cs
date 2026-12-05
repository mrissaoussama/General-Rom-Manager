using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using RomManagerShared.Base;

namespace RomManagerShared.Utils.Dat;

public sealed record DatEntry(string Game, string RomName, long Size, string? Crc, string? Sha1, string? Serial);

/// <summary>
/// Hash lookup over Logiqx XML DATs (No-Intro, Redump). DATs are user-supplied: No-Intro requires a
/// login, so nothing is downloaded automatically.
/// </summary>
public sealed partial class DatIndex
{
    private readonly Dictionary<string, DatEntry> _bySha1 = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Crc, long Size), DatEntry> _byCrc = [];
    private readonly HashSet<string> _games = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _parents = new(StringComparer.Ordinal);

    /// <summary>Every game (set) name in the loaded DATs.</summary>
    public IReadOnlyCollection<string> Games => _games;

    public int Count => _byCrc.Count + _bySha1.Count(kv => kv.Value.Crc is null);

    public static DatIndex Load(IEnumerable<string> datFiles)
    {
        var index = new DatIndex();
        foreach (var file in datFiles)
        {
            try { index.Add(file); }
            catch (Exception ex) { AppLog.Warn($"[DAT] {file}: {ex.Message}"); }
        }
        return index;
    }

    public void Add(string datPath)
    {
        using var stream = FileUtils.OpenRead(datPath);
        Add(stream);
    }

    public void Add(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true });
        string? game = null;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (reader.Name is "game" or "machine")
            {
                game = reader.GetAttribute("name");
                if (game is not null)
                {
                    _games.Add(game);
                    if (reader.GetAttribute("cloneof") is { Length: > 0 } parent) _parents[game] = parent;
                }
            }
            else if (reader.Name == "rom" && game is not null)
            {
                long.TryParse(reader.GetAttribute("size"), out var size);
                var entry = new DatEntry(game, reader.GetAttribute("name") ?? "", size,
                    reader.GetAttribute("crc")?.ToLowerInvariant(), reader.GetAttribute("sha1")?.ToLowerInvariant(),
                    reader.GetAttribute("serial"));
                if (entry.Sha1 is not null) _bySha1.TryAdd(entry.Sha1, entry);
                if (entry.Crc is not null) _byCrc.TryAdd((entry.Crc, size), entry);
            }
        }
    }

    /// <summary>The parent set of a clone (parent/clone DATs), or the game itself.</summary>
    public string ParentOf(string game) => _parents.GetValueOrDefault(game, game);

    public bool HasCloneInfo => _parents.Count > 0;

    public DatEntry? Find(string? sha1, string? crc, long size)
    {
        if (sha1 is not null && _bySha1.TryGetValue(sha1, out var hit)) return hit;
        return crc is not null && _byCrc.TryGetValue((crc.ToLowerInvariant(), size), out hit) ? hit : null;
    }

    // ── No-Intro naming: "Title (Region, Region) (Rev 1) [b]" ──────────────

    [GeneratedRegex(@"\s*(\([^)]*\)|\[[^\]]*\])")]
    private static partial Regex TagRegex();

    public static string CleanTitle(string datName) => TagRegex().Replace(datName, "").Trim();

    public static List<Region> RegionsFromName(string datName)
    {
        var first = Regex.Match(datName, @"\(([^)]*)\)");
        if (!first.Success) return [];
        var regions = new List<Region>();
        foreach (var part in first.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries))
        {
            var region = part switch
            {
                "UK" => Region.UnitedKingdom,
                "Hong Kong" => Region.HongKong,
                "Norway" => Region.Norwegia,
                _ => Enum.TryParse<Region>(part.Replace(" ", ""), true, out var r) ? r : Region.Unknown,
            };
            if (region != Region.Unknown && !regions.Contains(region)) regions.Add(region);
        }
        return regions;
    }

    // ── Catalog: DATs on disk, matched to a console by file name ──────────

    // The DAT folder is listed at most once per RecheckInterval (or after Invalidate), not once per rom. Each console
    // (DAT name filter) keeps one index, replaced when its files' fingerprint changes.
    private sealed record Listing(string Directory, long ReadAt, IReadOnlyList<(string Path, string Name, long Length, long Ticks)> Files);
    private sealed record ConsoleEntry(Listing Listing, string Key, string Fingerprint, DatIndex? Index);

    /// <summary>How long a listing of the DAT folder is trusted before it is read again.</summary>
    public static TimeSpan RecheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    private static readonly object ListingLock = new();
    private static Listing? _listing;
    private static readonly ConcurrentDictionary<(System.Reflection.MethodInfo, Type?), ConsoleEntry> Cache = new();
    private static readonly ConcurrentDictionary<(System.Reflection.MethodInfo, Type?), object> LoadLocks = new();

    /// <summary>Folder holding user DATs (config key <c>GlobalPaths:Dats</c>, default Data/DAT).</summary>
    public static string DatDirectory =>
        Path.GetFullPath(Configuration.RomManagerConfiguration.GetDatsPath());

    /// <summary>Makes the next lookup list the DAT folder again (a scan calls this when it starts).</summary>
    public static void Invalidate()
    {
        lock (ListingLock) _listing = null;
    }

    /// <summary>Index of every DAT whose file name passes <paramref name="match"/>; cached until the files change.</summary>
    public static DatIndex? ForConsole(Func<string, bool> match) => ForConsole(DatDirectory, match);

    /// <summary><see cref="ForConsole(Func{string, bool})"/> over another folder (tests).</summary>
    internal static DatIndex? ForConsole(string directory, Func<string, bool> match)
    {
        var key = (match.Method, match.Target?.GetType());
        var entry = Current(directory, match, key);
        if (entry.Key.Length == 0) return null;
        if (entry.Index is not null) return entry.Index;
        // Load outside the listing lock; one load per console at a time.
        lock (LoadLocks.GetOrAdd(key, _ => new object()))
        {
            if (Cache.TryGetValue(key, out var again) && again.Key == entry.Key && again.Index is not null)
                return again.Index;
            var files = entry.Listing.Files.Where(f => match(f.Name)).Select(f => f.Path).ToList();
            var loaded = entry with { Index = Load(files) };
            Cache[key] = loaded;
            return loaded.Index;
        }
    }

    /// <summary>Changes when a matching DAT is added, removed or rewritten; empty when there are none.</summary>
    public static string Fingerprint(Func<string, bool> match) => Fingerprint(DatDirectory, match);

    internal static string Fingerprint(string directory, Func<string, bool> match) =>
        Current(directory, match, (match.Method, match.Target?.GetType())).Fingerprint;

    // The console's entry for the current listing; a new listing with other files drops the old index.
    private static ConsoleEntry Current(string directory, Func<string, bool> match, (System.Reflection.MethodInfo, Type?) key)
    {
        var listing = GetListing(directory);
        if (Cache.TryGetValue(key, out var entry) && ReferenceEquals(entry.Listing, listing))
            return entry;
        var files = listing.Files.Where(f => match(f.Name)).ToList();
        var fileKey = string.Join("|", files.Select(f => $"{f.Path}:{f.Length}:{f.Ticks}"));
        if (entry is not null && entry.Key == fileKey)
            entry = entry with { Listing = listing };
        else
            entry = new ConsoleEntry(listing, fileKey,
                fileKey.Length == 0 ? "" : Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(fileKey))), null);
        Cache[key] = entry;
        return entry;
    }

    private static Listing GetListing(string dir)
    {
        lock (ListingLock)
        {
            var now = Environment.TickCount64;
            if (_listing is { } l && l.Directory == dir && now - l.ReadAt < (long)RecheckInterval.TotalMilliseconds)
                return l;
            List<(string, string, long, long)> files = [];
            try
            {
                if (Directory.Exists(dir))
                    files = [.. new DirectoryInfo(dir).EnumerateFiles("*", FileUtils.RecursiveSafe)
                        .Where(f => f.Extension.Equals(".dat", StringComparison.OrdinalIgnoreCase)
                                 || f.Extension.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase)
                        .Select(f => (f.FullName, f.Name, f.Length, f.LastWriteTimeUtc.Ticks))];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"[DAT] {dir}: {ex.Message}");
            }
            return _listing = new Listing(dir, now, files);
        }
    }
}
