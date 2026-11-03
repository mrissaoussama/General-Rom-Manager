using System.Text;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.Wii.Parsers;

/// <summary>
/// WBFS file: "WBFS" magic, then the HD sector size as a power of two at 0x08. The first disc's header (game ID at
/// +0, title at +0x20) is stored in the second HD sector.
/// </summary>
public class WiiWBFSRomParser : IRomParser<WiiConsole>, IContentSniffer
{
    private const int TitleIDLength = 6;
    private const int TitleNameOffset = 0x20;
    private const int TitleNameLength = 0x40;

    public List<string> Extensions { get; set; } = ["wbfs"];

    public bool CanParse(string path, ReadOnlySpan<byte> header) => header.Length >= 4 && header[..4].SequenceEqual("WBFS"u8);

    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> roms = [];
        try
        {
            using var fs = FileUtils.OpenRead(path);
            var head = new byte[12];
            if (fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length || !CanParse(path, head))
            {
                AppLog.Warn($"{Path.GetFileName(path)}: no WBFS magic");
                return Task.FromResult(roms);
            }
            int shift = head[8];
            if (shift is < 9 or > 16)
            {
                AppLog.Warn($"{Path.GetFileName(path)}: invalid WBFS sector size 2^{shift}");
                return Task.FromResult(roms);
            }
            long discHeader = 1L << shift;
            var disc = new byte[TitleNameOffset + TitleNameLength];
            fs.Position = discHeader;
            if (fs.ReadAtLeast(disc, disc.Length, throwOnEndOfStream: false) < disc.Length)
            {
                AppLog.Warn($"{Path.GetFileName(path)}: WBFS file too short");
                return Task.FromResult(roms);
            }
            string titleID = Encoding.ASCII.GetString(disc, 0, TitleIDLength).TrimEnd('\0', ' ');
            if (!NintendoGameCode.IsValid(titleID.Length >= 4 ? titleID[..4] : titleID))
            {
                AppLog.Warn($"{Path.GetFileName(path)}: no game ID in the WBFS disc header");
                return Task.FromResult(roms);
            }
            string titleName = Encoding.ASCII.GetString(disc, TitleNameOffset, TitleNameLength).Split('\0')[0].Trim();
            WiiGame wiiRom = new()
            {
                TitleID = titleID,
                Path = path,
            };
            wiiRom.AddTitleName(titleName.Length > 0 ? titleName : Path.GetFileNameWithoutExtension(path));
            wiiRom.AddRegion(NintendoDiscHeader.RegionFromGameId(wiiRom.TitleID));
            roms.Add(wiiRom);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Error parsing WBFS file: {ex.Message}");
        }
        return Task.FromResult(roms);
    }
}
