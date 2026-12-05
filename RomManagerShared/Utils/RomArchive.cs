using System.Collections.Concurrent;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace RomManagerShared.Utils;

/// <summary>
/// ROMs packed in a .zip, .7z or .rar (multi-volume too: <c>Game.part1.rar</c>, <c>Game.rar</c> + <c>.r00</c>,
/// <c>Game.7z.001</c>). The archive is the rom's file: it is listed, moved and renamed like any other; to parse it the
/// entries a console reads are extracted to the cache's temp folder (<see cref="FileUtils.GetTempDirectory"/>), never
/// next to the archive. Entries bigger than <see cref="MaxExtractBytes"/> are not extracted (the scan says so).
/// </summary>
public static class RomArchive
{
    /// <summary>The archive formats read (lowercase, no dot).</summary>
    public static IReadOnlyList<string> Extensions { get; } = ["zip", "7z", "rar"];

    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The largest entry that is extracted to be parsed (and the largest archive extracted whole). Bigger ones are
    /// listed as not recognised with the reason, so the user can unpack them.
    /// </summary>
    public static long MaxExtractBytes { get; set; } = 4L * 1024 * 1024 * 1024;

    // Entries this big are extracted one at a time: several at once could fill the cache drive.
    private const long LargeEntryBytes = 256L * 1024 * 1024;
    private static readonly SemaphoreSlim LargeExtractions = new(1, 1);

    /// <summary>One file in an archive: its path inside (forward slashes) and uncompressed size.</summary>
    public sealed record Entry(string Name, long Size)
    {
        /// <summary>The extension a parser would see (<see cref="SplitFile.ExtensionOf"/> of the name).</summary>
        public string Extension => SplitFile.ExtensionOf(Name);
    }

    /// <summary>True for the first part of a .zip/.7z/.rar (a later volume is not an archive of its own).</summary>
    public static bool IsArchive(string path) =>
        ExtensionSet.Contains(SplitFile.ExtensionOf(path)) && SplitFile.PartIndex(path) <= 0;

    /// <summary>True for an archive extension ("zip", "7z", "rar"), without the dot.</summary>
    public static bool IsArchiveExtension(string extension) => ExtensionSet.Contains(extension.TrimStart('.'));

    private sealed record Listing(long Length, DateTime WriteUtc, IReadOnlyList<Entry> Entries);
    private static readonly ConcurrentDictionary<string, Listing> Listings = new(FileUtils.PathComparer);

    /// <summary>
    /// The files in the archive (folders left out), cached until the archive changes. Empty when it cannot be read
    /// (damaged, encrypted headers, a volume missing): the reason is logged.
    /// </summary>
    public static IReadOnlyList<Entry> List(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        if (Listings.TryGetValue(path, out var known) && known.Length == info.Length && known.WriteUtc == info.LastWriteTimeUtc)
            return known.Entries;
        IReadOnlyList<Entry> entries;
        try
        {
            using var archive = Open(path);
            entries = [.. archive.Entries.Where(e => !e.IsDirectory && e.Key is { Length: > 0 })
                .Select(e => new Entry(e.Key!.Replace('\\', '/'), e.Size))];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn($"[Archive] {Path.GetFileName(path)}: cannot be read ({ex.Message})");
            entries = [];
        }
        Listings[path] = new Listing(info.Length, info.LastWriteTimeUtc, entries);
        return entries;
    }

    /// <summary>The extensions of the files in the archive (<see cref="Entry.Extension"/>), first parts of split files only.</summary>
    public static IEnumerable<string> EntryExtensions(string path) =>
        List(path).Where(e => SplitFile.PartIndex(e.Name) <= 0).Select(e => e.Extension);

    /// <summary>
    /// Opens the archive, with all its volumes: RAR volumes as a set, byte-split ones (<c>Game.7z.001</c>) read as one.
    /// Read-only, shared.
    /// </summary>
    public static IArchive Open(string path)
    {
        var parts = SplitFile.Parts(path);
        var options = new ReaderOptions { LeaveStreamOpen = false };
        if (parts.Count == 1) return ArchiveFactory.OpenArchive(FileUtils.OpenRead(path), options);
        // Game.part1.rar / Game.rar + .r00: RAR volumes, each with its own headers. Game.7z.001: bytes split in pieces.
        if (string.Equals(Path.GetExtension(path), ".rar", StringComparison.OrdinalIgnoreCase))
        {
            var streams = new List<Stream>(parts.Count);
            try
            {
                foreach (var part in parts) streams.Add(FileUtils.OpenRead(part));
                return ArchiveFactory.OpenArchive(streams, options);
            }
            catch
            {
                foreach (var s in streams) s.Dispose();
                throw;
            }
        }
        return ArchiveFactory.OpenArchive(SplitFile.OpenRead(path), options);
    }

    /// <summary>
    /// The first <paramref name="length"/> bytes of an entry (fewer when it is shorter), decompressed; null when the
    /// archive cannot be read.
    /// </summary>
    public static byte[]? ReadHeader(string path, Entry entry, int length)
    {
        try
        {
            using var archive = Open(path);
            var found = archive.Entries.FirstOrDefault(e => !e.IsDirectory && e.Key is { } key
                && string.Equals(key.Replace('\\', '/'), entry.Name, StringComparison.Ordinal));
            if (found is null) return null;
            using var stream = found.OpenEntryStream();
            var buffer = new byte[(int)Math.Min(length, Math.Max(0, entry.Size))];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return read == buffer.Length ? buffer : buffer[..read];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn($"[Archive] {Path.GetFileName(path)} '{entry.Name}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Extracts the entries <paramref name="wanted"/> picks into a new folder under the cache's temp folder and returns
    /// it with the extracted files (by entry). An archive no bigger than <see cref="MaxExtractBytes"/> is extracted
    /// whole, so a .cue finds its tracks; else only the picked entries that are small enough. The caller deletes the
    /// folder (<see cref="DeleteExtracted"/>).
    /// </summary>
    public static async Task<(string Folder, IReadOnlyList<(Entry Entry, string File)> Files)> ExtractAsync(string path,
        Func<Entry, bool> wanted, CancellationToken ct = default)
    {
        var entries = List(path);
        var picked = entries.Where(e => wanted(e) && e.Size <= MaxExtractBytes).ToList();
        var folder = Path.Combine(FileUtils.GetTempDirectory(), "archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        if (picked.Count == 0) return (folder, []);
        var whole = entries.Sum(e => e.Size) <= MaxExtractBytes;
        var size = whole ? entries.Sum(e => e.Size) : picked.Sum(e => e.Size);
        var large = size >= LargeEntryBytes;
        if (large) await LargeExtractions.WaitAsync(ct);
        try
        {
            await Task.Run(() =>
            {
                var names = whole ? null : picked.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
                using var archive = Open(path);
                // Writes one entry; false for an entry left out (a folder, not picked, an unsafe name).
                bool Extract(SharpCompress.Common.IEntry entry, Func<Stream> open)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsDirectory || entry.Key is not { Length: > 0 } key) return false;
                    var name = key.Replace('\\', '/');
                    if (names is not null && !names.Contains(name)) return false;
                    if (SafeTarget(folder, name) is not { } target) return false;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var input = open();
                    input.CopyTo(output);
                    return true;
                }
                // Solid archives and 7z: entries come out in archive order, each block decompressed once.
                if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
                {
                    using var reader = archive.ExtractAllEntries();
                    while (reader.MoveToNextEntry()) Extract(reader.Entry, reader.OpenEntryStream);
                }
                else
                    foreach (var entry in archive.Entries) Extract(entry, entry.OpenEntryStream);
            }, ct);
        }
        catch
        {
            DeleteExtracted(folder);
            throw;
        }
        finally
        {
            if (large) LargeExtractions.Release();
        }
        var files = picked.Select(e => (Entry: e, File: SafeTarget(folder, e.Name)))
            .Where(x => x.File is not null && File.Exists(x.File))
            .Select(x => (x.Entry, x.File!)).ToList();
        return (folder, files);
    }

    // The entry's place in the extraction folder; null for a name that would leave it ("../x", "C:/x").
    private static string? SafeTarget(string folder, string name)
    {
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => FileRenamer.SanitizeFileName(p)).ToArray();
        if (parts.Length == 0 || parts.Any(p => p is "" or "." or "..")) return null;
        var target = Path.GetFullPath(Path.Combine([folder, .. parts]));
        return target.StartsWith(Volumes.WithSeparator(folder), FileUtils.PathComparison) ? target : null;
    }

    /// <summary>Deletes a folder <see cref="ExtractAsync"/> made; a failure is logged, never thrown.</summary>
    public static void DeleteExtracted(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[Archive] Could not delete '{folder}': {ex.Message}");
        }
    }
}
