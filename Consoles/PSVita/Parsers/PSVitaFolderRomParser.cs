using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;

namespace RomManagerShared.PSVita.Parsers;

/// <summary>Extracted titles: <c>&lt;title&gt;/sce_sys/param.sfo</c>. Path is the marker; the layout gives the folder.</summary>
public class PSVitaFolderRomParser : IRomParser<PSVitaConsole>, IPathFilter, IFolderPruner
{
    /// <summary>
    /// A game, update or DLC folder (it has <c>sce_sys</c>) only needs its <c>sce_sys/param.sfo</c>: its data folders
    /// (often thousands of files) are not listed. Inside <c>sce_sys</c>, no sub-folder is.
    /// </summary>
    public IEnumerable<string>? SubfoldersToList(string folder, IReadOnlyCollection<string> subfolders)
    {
        if (string.Equals(Path.GetFileName(folder), "sce_sys", StringComparison.OrdinalIgnoreCase)) return [];
        // addcont/<TitleID> can have a sce_sys of its own (keys, no param.sfo) next to its DLC folders: listed whole.
        if (string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder))), "addcont",
                StringComparison.OrdinalIgnoreCase))
            return null;
        return subfolders.Contains("sce_sys", StringComparer.OrdinalIgnoreCase) ? ["sce_sys"] : null;
    }

    public List<string> Extensions { get; set; } = ["sfo"];

    /// <summary>
    /// Only <c>sce_sys/param.sfo</c>: games keep other .sfo files in their data (save templates, DLC packs inside an
    /// update, <c>psp2/package</c>), which are not titles.
    /// </summary>
    public bool Claims(string path) =>
        Path.GetFileName(path).Equals("param.sfo", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "sce_sys", StringComparison.OrdinalIgnoreCase);

    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> list = [];
        if (!Path.GetFileName(path).Equals("param.sfo", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(list);
        try
        {
            using var memoryStream = new MemoryStream();
            using (var fileStream = FileUtils.OpenRead(path))
                fileStream.CopyTo(memoryStream);

            if (PSVitaUtils.IsPSVitaSFO(memoryStream) && PSVitaSFOReader.ParseSFO(memoryStream.ToArray()) is { } rom)
            {
                rom.IsFolderFormat = true;
                rom.Path = path;
                list.Add(rom);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{path}: {ex.Message}");
        }
        return Task.FromResult(list);
    }
}
