using System.Globalization;
using System.Text;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;

namespace RomManagerShared.SegaSaturn.Parsers;

/// <summary>
/// Reads the Saturn system ID (first sector of the disc): "SEGA SEGASATURN " at 0 (2048-byte sectors) or at 0x10
/// (raw 2352-byte sectors, after sync + header). Layout from there: product number 0x20 (10), version 0x2A (6),
/// date 0x30 (8, YYYYMMDD), device info 0x38 (8), area symbols 0x40 (10), peripherals 0x50 (16), title 0x60 (112).
/// </summary>
public class SegaSaturnRomParser : IRomParser<SegaSaturnConsole>, IContentSniffer
{
    private static readonly byte[] Magic = "SEGA SEGASATURN "u8.ToArray();
    private const int HeaderSize = 0x100;

    public List<string> Extensions { get; set; } = ["mdf"];

    public bool CanParse(string path, ReadOnlySpan<byte> header) => FindHeader(header) >= 0;

    /// <summary>Offset of the system ID (0 or 0x10), or -1.</summary>
    public static int FindHeader(ReadOnlySpan<byte> data)
    {
        foreach (int offset in (int[])[0, 0x10])
            if (data.Length >= offset + Magic.Length && data.Slice(offset, Magic.Length).SequenceEqual(Magic))
                return offset;
        return -1;
    }

    public Task<List<Rom>> ProcessFile(string path)
    {
        var buffer = new byte[0x10 + HeaderSize];
        int read;
        using (var stream = FileUtils.OpenRead(path))
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);

        int start = FindHeader(buffer.AsSpan(0, read));
        if (start < 0 || read < start + HeaderSize)
        {
            AppLog.Warn($"{Path.GetFileName(path)}: no Sega Saturn system ID (\"SEGA SEGASATURN\")");
            return Task.FromResult(new List<Rom>());
        }
        var h = new ArraySegment<byte>(buffer, start, HeaderSize);
        string Field(int offset, int length) => Encoding.ASCII.GetString(h.Array!, h.Offset + offset, length).RemoveTrailingNullTerminators().Trim();

        var rom = new SegaSaturnGame
        {
            Path = path,
            TitleID = Field(0x20, 10),
            Version = Field(0x2A, 6),
            Size = FileUtils.GetFileSize(path),
        };
        if (DateOnly.TryParseExact(Field(0x30, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            rom.ReleaseDate = date;
        foreach (var region in RegionsOf(Field(0x40, 10)))
            rom.AddRegion(region);
        var title = Field(0x60, 112);
        rom.AddTitleName(title.Length > 0 ? title : Path.GetFileNameWithoutExtension(path));
        return Task.FromResult(new List<Rom> { rom });
    }

    /// <summary>Area symbols: J Japan, T Asia NTSC (Taiwan, Philippines), U North America, B Brazil, K Korea,
    /// A East Asia PAL, E Europe, L Latin America.</summary>
    public static IEnumerable<Region> RegionsOf(string areas)
    {
        var seen = new HashSet<Region>();
        foreach (char c in areas)
        {
            Region? region = char.ToUpperInvariant(c) switch
            {
                'J' => Region.Japan,
                'T' => Region.Taiwan,
                'U' => Region.USA,
                'B' => Region.Brazil,
                'K' => Region.Korea,
                'A' => Region.Asia,
                'E' => Region.Europe,
                'L' => Region.Brazil,
                _ => null,
            };
            if (region is { } r && seen.Add(r)) yield return r;
        }
        if (seen.Count == 0) yield return Region.Unknown;
    }
}
