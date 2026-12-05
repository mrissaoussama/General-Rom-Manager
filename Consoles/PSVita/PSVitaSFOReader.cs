using RomManagerShared.Base;
using RomManagerShared.PSVita;
using RomManagerShared.Utils;

namespace RomManagerShared.PSVita;

public static class PSVitaSFOReader
{
    public static Rom? ParseSFO(MemoryStream stream) => GetData(ParamSfo.Read(stream.ToArray()));

    public static Rom? ParseSFO(byte[] data) => GetData(ParamSfo.Read(data));

    private static Rom? GetData(ParamSfo sfo)
    {
        var category = sfo.Category.ToUpperInvariant();
        // gd: application, gc: game card application, gp: patch, ac: additional content. A suffix marks other kinds of
        // the same thing: gdc/gpc are non-game apps (Facebook, WeatherNation) and their patches, gdb/gdd system apps.
        Rom? rom = category switch
        {
            _ when category.StartsWith("GD", StringComparison.Ordinal) || category.StartsWith("GC", StringComparison.Ordinal) => new PSVitaGame(),
            _ when category.StartsWith("GP", StringComparison.Ordinal) => new PSVitaUpdate(),
            _ when category.StartsWith("AC", StringComparison.Ordinal) => new PSVitaDLC(),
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
