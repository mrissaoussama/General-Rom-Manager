using RomManagerShared.Base;
using RomManagerShared.PS3;
using RomManagerShared.Utils;

namespace RomManagerShared.PS3;

public static class PS3SFOReader
{
    public static Rom? ParseSFO(MemoryStream stream) => GetData(ParamSfo.Read(stream.ToArray()));

    public static Rom? ParseSFO(byte[] data) => GetData(ParamSfo.Read(data));

    private static Rom? GetData(ParamSfo sfo)
    {
        var category = sfo.Category.ToUpperInvariant();
        // GD is game data: patches (and installed disc data) of a game. Saves, media and unknown categories are skipped.
        Rom? rom = category switch
        {
            "DG" or "HG" or "2G" or "2P" or "1P" or "MN" or "PE" or "PP" => new PS3Game(),
            "GD" => new PS3Update(),
            "2D" => new PS3DLC(),
            _ => null,
        };
        if (rom == null) return null;
        rom.TitleID = sfo.TitleId;
        rom.ProductCode = sfo.ContentId;
        if (sfo.Title is { } title) rom.AddTitleName(title);
        rom.Version = sfo.AppVersion;
        rom.MinimumFirmware = sfo.MinimumFirmware;
        return rom;
    }
}
