using System.Globalization;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.Wii.Parsers;

public class WiiWadRomParser : IRomParser<WiiConsole>, IContentSniffer
{
    public List<string> Extensions { get; set; } = ["wad"];

    /// <summary>
    /// A Wii WAD starts with its header size (0x20) and type ("Is", "ib" or "Bk"); PC games and Doom use ".wad" for
    /// files of their own.
    /// </summary>
    public bool CanParse(string path, ReadOnlySpan<byte> header) =>
        header.Length >= 8 && header[..4].SequenceEqual(new byte[] { 0, 0, 0, 0x20 })
        && (header.Slice(4, 2).SequenceEqual("Is"u8) || header.Slice(4, 2).SequenceEqual("ib"u8) || header.Slice(4, 2).SequenceEqual("Bk"u8));

    public Task<List<Rom>> ProcessFile(string path)
    {
        WadInfo wadInfo = new();
        // Header, ticket, TMD and the banner content only; channel WADs can be hundreds of MB.
        byte[] wadfile = WadInfo.LoadWadHeadAndBanner(path);
        if (!WadInfo.IsThisWad(wadfile))
        {
            AppLog.Warn($"{Path.GetFileName(path)}: not a WAD");
            return Task.FromResult(new List<Rom>());
        }
        WiiWadGame wiiWadGame = new()
        {
            TitleID = wadInfo.GetTitleID(wadfile, 0),
            ChannelType = wadInfo.GetChannelType(wadfile, 0),
            Version = wadInfo.GetTitleVersion(wadfile).ToString(CultureInfo.InvariantCulture),
            Path = path,
        };
        string? title = null;
        try
        {
            var titles = wadInfo.GetChannelTitles(wadfile);
            title = titles.Length > 1 ? titles[1] : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{Path.GetFileName(path)}: channel title: {ex.Message}");
        }
        wiiWadGame.AddTitleName(string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(path) : title.Trim());
        if (wiiWadGame.TitleID is { Length: 4 })
            wiiWadGame.AddRegion(NintendoDiscHeader.RegionFromGameId(wiiWadGame.TitleID));
        return Task.FromResult(new List<Rom> { wiiWadGame });
    }
}
