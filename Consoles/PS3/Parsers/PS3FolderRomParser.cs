using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;

namespace RomManagerShared.PS3.Parsers;

/// <summary>Extracted games: <c>PS3_GAME/PARAM.SFO</c> (disc) or <c>game/&lt;TitleID&gt;/PARAM.SFO</c> (HDD/RPCS3).</summary>
public class PS3FolderRomParser : IRomParser<PS3Console>
{
    public List<string> Extensions { get; set; } = ["sfo"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> list = [];
        try
        {
            byte[] data;
            using (var stream = FileUtils.OpenRead(path))
            {
                data = new byte[stream.Length];
                stream.ReadExactly(data);
            }
            if (PS3Utils.IsPS3SFO(data) && PS3SFOReader.ParseSFO(data) is { } rom)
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
