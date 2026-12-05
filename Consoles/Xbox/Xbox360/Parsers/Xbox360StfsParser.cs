using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.Xbox360.Configuration;
namespace RomManagerShared.Xbox360.Parsers;

/// <summary>
/// STFS packages (<c>CON </c>, <c>LIVE</c>, <c>PIRS</c>): Games on Demand, Xbox Live Arcade, DLC and title updates,
/// usually stored without an extension as <c>&lt;TitleID&gt;/&lt;content type&gt;/&lt;hash name&gt;</c>
/// (00007000 GoD, 000D0000 XBLA, 00000002 DLC, 000B0000 title update). Extensionless files are matched with the
/// empty extension and ruled in or out by their magic; <c>.stfs</c>/<c>.god</c> copies are accepted too.
/// A GoD game is the header file plus its <c>.data</c> folder: it is a folder-format rom (the content-type folder).
/// Of the files without an extension, only STFS hash names and files in that folder layout are claimed
/// (<see cref="Claims"/>): other extensionless files (a Vita game's <c>keystone</c>) are not opened.
/// </summary>
public class Xbox360StfsParser : IRomParser<Xbox360Console>, IContentSniffer, IPathFilter
{
    public const uint ContentGamesOnDemand = 0x00007000;
    public const uint ContentArcade = 0x000D0000;
    public const uint ContentMarketplace = 0x00000002;
    public const uint ContentInstaller = 0x000B0000;

    private const int ContentTypeOffset = 0x344;
    private const int TitleIdOffset = 0x360;
    private const int DisplayNameOffset = 0x411;
    private const int TitleNameOffset = 0x1691;
    private const int NameLength = 0x80;
    private const int ThumbnailSizeOffset = 0x1712;
    private const int ThumbnailOffset = 0x171A;
    private const int MaxThumbnail = 0x4000;
    private const int HeaderLength = ThumbnailOffset + MaxThumbnail;

    public List<string> Extensions { get; set; } = ["", "stfs", "god"];

    public bool CanParse(string path, ReadOnlySpan<byte> header) => IsStfs(header);

    /// <summary>
    /// <c>.stfs</c>/<c>.god</c> files; without an extension, a hash name (32+ hex digits, how the console names
    /// packages) or a file in <c>&lt;TitleID&gt;/&lt;content type&gt;/</c> (two 8-hex-digit folders).
    /// </summary>
    public bool Claims(string path)
    {
        if (Path.GetExtension(path).Length > 0) return true;
        var name = Path.GetFileName(path);
        if (name.Length >= 32 && IsHex(name)) return true;
        var parent = Path.GetDirectoryName(path);
        var grandParent = parent is null ? null : Path.GetDirectoryName(parent);
        return IsHex8(Path.GetFileName(parent)) && IsHex8(Path.GetFileName(grandParent));
    }

    private static bool IsHex8(string? name) => name is { Length: 8 } && IsHex(name);

    private static bool IsHex(string name) => name.All(char.IsAsciiHexDigit);

    public static bool IsStfs(ReadOnlySpan<byte> header) =>
        header.Length >= 4 && (header[..4].SequenceEqual("CON "u8) || header[..4].SequenceEqual("LIVE"u8) || header[..4].SequenceEqual("PIRS"u8));

    public Task<List<Rom>> ProcessFile(string path)
    {
        var header = new byte[HeaderLength];
        int read;
        using (var stream = FileUtils.OpenRead(path))
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (!IsStfs(header.AsSpan(0, read)) || read < ThumbnailOffset)
        {
            AppLog.Info($"{Path.GetFileName(path)}: not an STFS package");
            return Task.FromResult(new List<Rom>());
        }

        uint contentType = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(ContentTypeOffset));
        uint titleId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(TitleIdOffset));
        Rom rom = contentType switch
        {
            ContentMarketplace => new Xbox360DLC(),
            ContentInstaller => new Xbox360Update(),
            ContentGamesOnDemand or ContentArcade => new Xbox360Game(),
            _ => new Xbox360Game(),
        };
        if (contentType is not (ContentGamesOnDemand or ContentArcade or ContentMarketplace or ContentInstaller))
        {
            AppLog.Info($"{Path.GetFileName(path)}: STFS content type 0x{contentType:X8} is not a game, DLC or update");
            return Task.FromResult(new List<Rom>());
        }

        rom.TitleID = titleId.ToString("X8", CultureInfo.InvariantCulture);
        rom.Path = path;
        // A GoD header is useless without its .data folder: the content-type folder is the unit.
        rom.IsFolderFormat = contentType == ContentGamesOnDemand;

        var displayName = Utf16BigEndian(header.AsSpan(DisplayNameOffset, NameLength));
        var titleName = Utf16BigEndian(header.AsSpan(TitleNameOffset, NameLength));
        var name = rom is Xbox360Game ? FirstNonEmpty(titleName, displayName) : FirstNonEmpty(displayName, titleName);
        rom.AddTitleName(name ?? Path.GetFileNameWithoutExtension(path));

        uint thumbSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(ThumbnailSizeOffset));
        if (thumbSize is > 8 and <= MaxThumbnail && ThumbnailOffset + thumbSize <= read)
        {
            var png = header.AsSpan(ThumbnailOffset, (int)thumbSize);
            if (png[..8].SequenceEqual(PngMagic))
            {
                try { rom.Icon = SaveThumbnail(png.ToArray(), rom.TitleID, rom is Xbox360Game ? "Thumbnail.png" : Path.GetFileName(path) + ".png"); }
                catch (Exception ex) { AppLog.Warn($"{Path.GetFileName(path)}: thumbnail: {ex.Message}"); }
            }
        }
        return Task.FromResult(new List<Rom> { rom });
    }

    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static string Utf16BigEndian(ReadOnlySpan<byte> data) =>
        Encoding.BigEndianUnicode.GetString(data).Split('\0')[0].Trim();

    private static string SaveThumbnail(byte[] png, string titleId, string fileName)
    {
        var folder = Path.Combine(Xbox360Configuration.GetThumbnailCachePath(), titleId);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, fileName);
        File.WriteAllBytes(file, png);
        return file;
    }
}
