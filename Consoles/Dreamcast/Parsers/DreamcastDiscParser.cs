using CHDSharp;
using CHDSharp.Models;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.Utils.Disc;
namespace RomManagerShared.Dreamcast.Parsers;

/// <summary>Reads IP.BIN from the high-density data track (LBA 45000) of GDI sets and GD-ROM CHDs.</summary>
public class DreamcastDiscParser : IRomParser<DreamcastConsole>
{
    private const int HighDensityLba = 45000;
    public List<string> Extensions { get; set; } = ["gdi", "chd"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        try
        {
            var (ip, size, tracks) = path.EndsWith(".gdi", StringComparison.OrdinalIgnoreCase)
                ? ReadGdi(path)
                : (ReadChd(path), FileUtils.GetFileSize(path), null);
            if (ip is null)
                return Task.FromResult<List<Rom>>([]);

            var game = new DreamcastGame
            {
                TitleID = ip.ProductNumber,
                ProductCode = ip.ProductNumber,
                Version = ip.Version,
                Publisher = ip.Publisher,
                ReleaseDate = ip.ReleaseDate,
                DiscNumber = ip.DiscNumber,
                Path = path,
                Size = size,
                CompanionFiles = tracks,
            };
            game.AddTitleName(string.IsNullOrEmpty(ip.Title) ? Path.GetFileNameWithoutExtension(path) : ip.Title);
            foreach (var region in ip.Regions) game.AddRegion(region);
            if (ip.Regions.Count == 0) game.AddRegion(Region.Unknown);
            return Task.FromResult<List<Rom>>([game]);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Dreamcast] {path}: {ex.Message}");
            return Task.FromResult<List<Rom>>([]);
        }
    }

    // Every track is a companion of the sheet and counts towards the size; IP.BIN comes from a data track.
    private static (DreamcastIpBin? Ip, long Size, List<string>? Tracks) ReadGdi(string gdiPath)
    {
        var dir = Path.GetDirectoryName(gdiPath)!;
        var tracks = GdiSheet.ReadFile(gdiPath);
        if (tracks.Count == 0)
        {
            AppLog.Warn($"[Dreamcast] {Path.GetFileName(gdiPath)}: the GDI lists no track");
            return (null, 0, null);
        }
        var names = tracks.Select(t => t.File).Distinct(StringComparer.Ordinal).ToList();
        if (DiscSheet.MissingFiles(gdiPath, names) is [var missing, ..] all)
        {
            AppLog.Warn($"[Dreamcast] {Path.GetFileName(gdiPath)}: incomplete set, {all.Count} track file(s) missing ('{missing}')");
            return (null, 0, null);
        }

        var size = names.Sum(n => Math.Max(0, FileUtils.GetFileSize(DiscSheet.Resolve(dir, n))));
        foreach (var track in tracks.Where(t => t.Type == 4).OrderBy(t => t.Lba >= HighDensityLba ? 0 : 1))
        {
            using var fs = FileUtils.OpenRead(DiscSheet.Resolve(dir, track.File));
            if (DreamcastIpBin.Read(fs, track.SectorSize, 0) is { } ip)
                return (ip, size, names);
        }
        return (null, size, names);
    }

    // CHD CD frames are 2448 bytes; check the first frame of each data track, high-density area first.
    private static DreamcastIpBin? ReadChd(string path)
    {
        var error = ChdFile.Open(path, out var chd, CancellationToken.None);
        if (chd is null)
            throw new InvalidDataException($"CHD open failed: {error}");
        ChdFile.OpenAsStream(chd, true, out var stream);
        using (stream)
        {
            var frameSize = chd.UnitBytes > 0 ? (int)chd.UnitBytes : 2448;
            List<long> frames = [.. (chd.Tracks ?? [])
                .Where(t => t.TrackType != ChdTrackType.Audio)
                .OrderBy(t => t.PhysFrameOfs >= HighDensityLba ? 0 : 1)
                .SelectMany(t => new[] { (long)t.StartFrame + t.PreGap, (long)t.StartFrame })
                .Distinct()];
            if (frames.Count == 0) frames.Add(0);
            foreach (var frame in frames)
                if (DreamcastIpBin.Read(stream, frameSize, frame) is { } ip)
                    return ip;
            return null;
        }
    }
}
