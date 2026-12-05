using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared;

/// <summary>The console-independent face of <see cref="RomParserExecutor{T}"/>.</summary>
public interface IRomParserExecutor
{
    List<string> GetSupportedExtensions();

    /// <summary>Parses a file and returns the roms with what the parsers logged.</summary>
    Task<ParseResult> ParseAsync(string file, CancellationToken ct = default);

    /// <summary>False when every parser for the file's extension rules the header out.</summary>
    bool MightParse(string path, ReadOnlySpan<byte> header);

    /// <summary>True when a parser takes the file's extension and, for an <see cref="IPathFilter"/>, its path.</summary>
    bool Claims(string path);

    /// <summary>The sub-folders worth listing, from the parsers' <see cref="IFolderPruner"/>s (null: all).</summary>
    IEnumerable<string>? SubfoldersToList(string folder, IReadOnlyCollection<string> subfolders);
}

public class RomParserExecutor<T> : IRomParserExecutor where T : GamingConsole
{
    public List<IRomParser<T>> Parsers = [];

    public RomParserExecutor(IEnumerable<IRomParser<T>> titleparsers)
    {
        Parsers = [.. titleparsers.OrderByDescending(p => p.Extensions.Count)];
    }

    public async Task<List<Rom>> ExecuteParsers(string file) => await ExecuteParsers(file, CancellationToken.None);

    /// <summary>Parses <paramref name="file"/> and returns the roms with what the parsers logged.</summary>
    public async Task<ParseResult> ParseAsync(string file, CancellationToken ct = default)
    {
        bool ruledOut = false;
        var (roms, messages) = await ParseDiagnostics.CaptureAsync(async () =>
        {
            var (found, all) = await Execute(file, ct);
            ruledOut = all;
            return found;
        });
        return new ParseResult(roms, messages) { OtherConsole = ruledOut && roms.Count == 0 };
    }

    public async Task<List<Rom>> ExecuteParsers(string file, CancellationToken ct) => (await Execute(file, ct)).Roms;

    // RuledOut: every parser for the extension read the header and said it is not this console's file.
    private async Task<(List<Rom> Roms, bool RuledOut)> Execute(string file, CancellationToken ct)
    {
        if (RomArchive.IsArchive(file)) return (await ExecuteArchive(file, ct), false);
        if (IsEmptyFile(file))
        {
            AppLog.Warn($"{Path.GetFileName(file)}: empty file (0 bytes)");
            return ([], false);
        }
        List<Rom> mergedRomList = [];
        // The first part of a split game is parsed as the whole game's extension ("Game.iso.0" → iso).
        var extension = SplitFile.ExtensionOf(file);
        var compatibleParsers = Parsers.Where(x => Takes(x, file, extension)).ToList();

        // Read the header once, only when a parser can rule the file out from it.
        byte[]? header = null;
        if (compatibleParsers.Any(p => p is IContentSniffer) && File.Exists(file))
        {
            try { header = FileMagic.ReadHeader(file); }
            catch (Exception ex) { AppLog.Warn($"file '{file}': cannot read header: {ex.Message}"); }
        }

        int ruledOut = 0;
        foreach (var parser in compatibleParsers)
        {
            ct.ThrowIfCancellationRequested();
            if (header is not null && parser is IContentSniffer sniffer && !sniffer.CanParse(file, header))
            {
                ruledOut++;
                AppLog.Info($"{Path.GetFileName(file)}: not a {ConsoleModules.IdOf(typeof(T))} file ({parser.GetType().Name})");
                continue;
            }

            List<Rom>? parsedRomList;
            try
            {
                parsedRomList = await parser.ProcessFile(file, ct);
                parsedRomList?.RemoveAll(IsEmpty);
                if (parsedRomList == null || parsedRomList.Count == 0)
                {
                    continue;
                }

                // Merge parsed ROMs into already-accumulated results by TitleID.
                // Build the remove-list first to avoid modifying the collection during iteration.
                var toMerge = new List<Rom>();
                foreach (var parsedrom in parsedRomList)
                {
                    var existing = mergedRomList.FirstOrDefault(m =>
                        parsedrom.TitleID != null && parsedrom.TitleID == m.TitleID);
                    if (existing != null)
                    {
                        existing.MergeFrom(parsedrom);
                        toMerge.Add(parsedrom);
                    }
                }
                foreach (var r in toMerge) parsedRomList.Remove(r);
                mergedRomList.AddRange(parsedRomList);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"file '{file}' threw exception {ex.Message}.{Environment.NewLine}");
            }
        }
        // A damaged file of this console (unreadable header) stays "not recognised".
        return (mergedRomList, compatibleParsers.Count > 0 && ruledOut == compatibleParsers.Count && FileMagic.IsKnownFormat(header));
    }

    private static bool IsEmptyFile(string file)
    {
        try { return File.Exists(file) && new FileInfo(file).Length == 0 && SplitFile.PartIndex(file) <= 0 && !SplitFile.HasMoreParts(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // The entries of an archive a parser of this console takes (no archive inside an archive, first parts only).
    private bool TakesEntry(string archive, RomArchive.Entry entry) =>
        entry.Extension.Length > 0 && !RomArchive.IsArchiveExtension(entry.Extension) && SplitFile.PartIndex(entry.Name) <= 0
        && Parsers.Any(p => Takes(p, EntryPath(archive, entry), entry.Extension));

    // Where an entry would be if the archive were unpacked next to it (for parsers' path filters).
    private static string EntryPath(string archive, RomArchive.Entry entry) =>
        Path.Combine([Path.GetDirectoryName(archive) ?? "", .. entry.Name.Split('/', StringSplitOptions.RemoveEmptyEntries)]);

    // An archive: the entries this console reads are extracted to the cache and parsed; their roms are the archive's.
    private async Task<List<Rom>> ExecuteArchive(string archive, CancellationToken ct)
    {
        var entries = RomArchive.List(archive);
        if (entries.Count == 0)
        {
            AppLog.Warn($"{Path.GetFileName(archive)}: empty, damaged or encrypted archive");
            return [];
        }
        var wanted = entries.Where(e => TakesEntry(archive, e)).ToList();
        if (wanted.Count == 0)
        {
            AppLog.Info($"{Path.GetFileName(archive)}: no {ConsoleModules.IdOf(typeof(T))} file in the archive");
            return [];
        }
        foreach (var big in wanted.Where(e => e.Size > RomArchive.MaxExtractBytes))
            AppLog.Warn($"{Path.GetFileName(archive)}: '{big.Name}' is {FileUtils.FormatFileSize(big.Size)}, over the "
                        + $"{FileUtils.FormatFileSize(RomArchive.MaxExtractBytes)} limit for files read from archives: extract it to scan it");

        string folder;
        IReadOnlyList<(RomArchive.Entry Entry, string File)> files;
        try
        {
            (folder, files) = await RomArchive.ExtractAsync(archive, e => TakesEntry(archive, e), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn($"{Path.GetFileName(archive)}: cannot extract ({ex.Message})");
            return [];
        }
        try
        {
            List<Rom> merged = [];
            foreach (var (_, extracted) in files)
            {
                ct.ThrowIfCancellationRequested();
                var (roms, _) = await Execute(extracted, ct);
                foreach (var rom in roms)
                {
                    // The archive is the rom's file: it is what is moved, renamed and deleted.
                    rom.Path = archive;
                    rom.IsFolderFormat = false;
                    rom.CompanionFiles = null;
                    rom.Size = null;
                    var existing = merged.FirstOrDefault(m => rom.TitleID != null && rom.TitleID == m.TitleID && m.GetType() == rom.GetType());
                    if (existing is not null) existing.MergeFrom(rom);
                    else merged.Add(rom);
                }
            }
            return merged;
        }
        finally
        {
            RomArchive.DeleteExtracted(folder);
        }
    }

    // A parser that matched the extension but found nothing usable.
    private static bool IsEmpty(Rom rom) =>
        string.IsNullOrWhiteSpace(rom.TitleID) && string.IsNullOrWhiteSpace(rom.ProductCode)
        && (rom.Titles is null || rom.Titles.Count == 0);

    public bool MightParse(string path, ReadOnlySpan<byte> header)
    {
        if (RomArchive.IsArchive(path)) return Claims(path);
        var extension = SplitFile.ExtensionOf(path);
        foreach (var parser in Parsers)
            if (Takes(parser, path, extension) && (parser is not IContentSniffer sniffer || sniffer.CanParse(path, header)))
                return true;
        return false;
    }

    public IEnumerable<string>? SubfoldersToList(string folder, IReadOnlyCollection<string> subfolders)
    {
        HashSet<string>? wanted = null;
        foreach (var pruner in Parsers.OfType<IFolderPruner>())
        {
            if (pruner.SubfoldersToList(folder, subfolders) is not { } some) continue;
            (wanted ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).UnionWith(some);
        }
        return wanted;
    }

    public bool Claims(string path)
    {
        if (RomArchive.IsArchive(path)) return RomArchive.List(path).Any(e => TakesEntry(path, e));
        var extension = SplitFile.ExtensionOf(path);
        return Parsers.Any(p => Takes(p, path, extension));
    }

    private static bool Takes(IRomParser<T> parser, string path, string extension) =>
        parser.Extensions.Contains(extension) && (parser is not IPathFilter filter || filter.Claims(path));

    /// <summary>Every extension a parser accepts, once.</summary>
    public List<string> GetSupportedExtensions() =>
        [.. Parsers.SelectMany(p => p.Extensions).Distinct(StringComparer.OrdinalIgnoreCase)];

}
