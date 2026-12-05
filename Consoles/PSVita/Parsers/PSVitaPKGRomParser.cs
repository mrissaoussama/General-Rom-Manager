using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.Utils.PKGUtils;

namespace RomManagerShared.PSVita.Parsers;

/// <summary>
/// PSN packages of Vita games, updates and DLC (<c>UP0102-PCSE00005_00-….pkg</c>, as NoPayStation downloads them).
/// The header and PARAM.SFO are read with the public package keys; the game data stays encrypted.
/// </summary>
public class PSVitaPKGRomParser : IRomParser<PSVitaConsole>, IContentSniffer
{
    public List<string> Extensions { get; set; } = ["pkg"];

    // PSP packages have the same package type: the content type in the header tells them apart.
    public bool CanParse(string path, ReadOnlySpan<byte> header) =>
        FileMagic.IsPkg3(header) && PsnPkgReader.PlatformOf(header) == PsnPlatform.PSV;

    public Task<List<Rom>> ProcessFile(string path)
    {
        try
        {
            if (!PsnPkgReader.IsPkg3(path))
                return Task.FromResult<List<Rom>>([]);
            var info = PsnPkgReader.Read(path);
            if (info.Platform != PsnPlatform.PSV)
                return Task.FromResult<List<Rom>>([]);

            Rom rom = info.Kind switch
            {
                PsnPkgKind.DLC => new PSVitaDLC(),
                PsnPkgKind.Update => new PSVitaUpdate(),
                PsnPkgKind.Game => new PSVitaGame(),
                _ => new PSVitaGame(),
            };
            PsnPkgRomMapper.Fill(rom, info, path);
            if (rom.Titles is not { Count: > 0 } || string.IsNullOrWhiteSpace(rom.Titles[0].Value))
                rom.AddTitleName(info.ContentId);
            return Task.FromResult<List<Rom>>([rom]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Warn($"[Vita PKG] {path}: {ex.Message}");
            return Task.FromResult<List<Rom>>([]);
        }
    }
}
