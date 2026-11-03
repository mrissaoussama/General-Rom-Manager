using System.Globalization;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.SNES.Parsers;

public class SNESRomParser : IRomParser<SNESConsole>
{
    public List<string> Extensions { get; set; } = ["sfc", "smc"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        var metadata = SNESMetadataReader.GetMetadata(path);
        if (metadata is null)
        {
            AppLog.Warn($"{Path.GetFileName(path)}: no SNES header found");
            return Task.FromResult(new List<Rom>());
        }
        SNESGame rom = new()
        {
            Path = path,
            Version = metadata.VersionNumber.ToString(CultureInfo.InvariantCulture),
            Size = FileUtils.GetFileSize(path),
        };
        rom.AddTitleName(metadata.Name.Length > 0 ? metadata.Name : Path.GetFileNameWithoutExtension(path));
        rom.AddRegion(SNESMetadataReader.RegionOf(metadata.CountryCode));
        return Task.FromResult(new List<Rom> { rom });
    }
}
