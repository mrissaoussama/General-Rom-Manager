using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;

namespace RomManagerShared.PSVita.Parsers;

/// <summary>Extracted titles: <c>&lt;title&gt;/sce_sys/param.sfo</c>. Path is the marker; the layout gives the folder.</summary>
public class PSVitaFolderRomParser : IRomParser<PSVitaConsole>
{
    public List<string> Extensions { get; set; } = ["sfo"];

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
