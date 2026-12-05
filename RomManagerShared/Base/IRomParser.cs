using RomManagerShared.Interfaces;

namespace RomManagerShared.Base;

public interface IRomParser<T> where T : GamingConsole
{
    List<string> Extensions { get; set; }

    Task<List<Rom>> ProcessFile(string path);

    /// <summary>
    /// Cancellable parse. Parsers doing long reads (compressed or large disc images) override this; the default
    /// calls <see cref="ProcessFile(string)"/>, and the executor still stops between parsers when cancelled.
    /// </summary>
    Task<List<Rom>> ProcessFile(string path, CancellationToken ct) => ProcessFile(path);
}

/// <summary>
/// Optional for parsers: rules a file out from its first bytes, before the parser opens it. Lets formats
/// that share an extension (<c>.iso</c>, <c>.pkg</c>) go to the right parser and console, and gives a clear
/// "not recognised" reason.
/// </summary>
public interface IContentSniffer
{
    /// <summary>False when <paramref name="header"/> (the first <see cref="FileMagic.HeaderLength"/> bytes,
    /// fewer for short files) is certainly not this parser's format.</summary>
    bool CanParse(string path, ReadOnlySpan<byte> header);
}

/// <summary>
/// Optional for parsers whose extension list is broad (files without an extension): the parser only claims the paths
/// this accepts, by name or place. Other files with that extension are not opened, parsed or reported as not recognised.
/// </summary>
public interface IPathFilter
{
    bool Claims(string path);
}

/// <summary>
/// Optional for parsers of folder formats: which sub-folders of a folder can hold this parser's files, so a scan does
/// not list a game's thousands of data files (a Vita game only needs <c>sce_sys/param.sfo</c>).
/// </summary>
public interface IFolderPruner
{
    /// <summary>The sub-folders of <paramref name="folder"/> worth listing (by name); null when all are.</summary>
    IEnumerable<string>? SubfoldersToList(string folder, IReadOnlyCollection<string> subfolders);
}

/// <summary>What a file parsed to, with what the parsers logged; <see cref="UnidentifiedReason"/> is set when empty.</summary>
public sealed record ParseResult(List<Rom> Roms, IReadOnlyList<string> Diagnostics)
{
    /// <summary>
    /// Every parser for the file's extension ruled its header out: another console's file (a PS4 pkg in a folder the
    /// Vita scans). Not listed as "not recognised".
    /// </summary>
    public bool OtherConsole { get; init; }

    public string? UnidentifiedReason => Roms.Count == 0 ? Utils.ParseDiagnostics.Summarize(Diagnostics) : null;
}
