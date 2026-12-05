using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.Utils.PKGUtils;

namespace RomManagerShared.PS3.Parsers;

public class PS3PKGRomParser : IRomParser<PS3Console>, IContentSniffer
{
    // Vita and PSP packages share the package type: the content type in the header tells them apart.
    public bool CanParse(string path, ReadOnlySpan<byte> header) =>
        FileMagic.IsPkg3(header) && PsnPkgReader.PlatformOf(header) is PsnPlatform.PS3 or PsnPlatform.Unknown;

    public PS3PKGRomParser()
    {
        Extensions = ["pkg"];
    }
    public List<string> Extensions { get; set; }

    public Task<List<Rom>> ProcessFile(string path)
    {
        try
        {
            if (!PsnPkgReader.IsPkg3(path))
                return Task.FromResult<List<Rom>>([]);
            var info = PsnPkgReader.Read(path);
            if (info.Platform != PsnPlatform.PS3)
                return Task.FromResult<List<Rom>>([]);

            Rom rom = info.Kind switch
            {
                PsnPkgKind.DLC => new PS3DLC(),
                PsnPkgKind.Update => new PS3Update(),
                _ => new PS3Game(),
            };
            return Task.FromResult<List<Rom>>([PsnPkgRomMapper.Fill(rom, info, path)]);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[PS3 PKG] {path}: {ex.Message}");
            return Task.FromResult<List<Rom>>([]);
        }
    }
}
