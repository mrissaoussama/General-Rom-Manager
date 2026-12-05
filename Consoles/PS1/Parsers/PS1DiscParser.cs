using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.Utils.Disc;
namespace RomManagerShared.PS1.Parsers;

/// <summary>
/// Reads the serial from SYSTEM.CNF. Cue sheets point at the data track (the first <c>FILE</c>); every track becomes
/// a companion of the sheet and counts towards the size. Loose track bins are not indexed.
/// </summary>
public class PS1DiscParser : IRomParser<PS1Console>, IContentSniffer
{
    // A 2352-byte-sector image renamed to .iso has no PVD at 0x8000 and is still tried.
    public bool CanParse(string path, ReadOnlySpan<byte> header) =>
        !FileMagic.HasExtension(path, "iso")
        || (FileMagic.IsoSystemId(header) is { } id
            ? id.StartsWith("PLAYSTATION", StringComparison.Ordinal) && FileMagic.IsoSystemCnf(path, header)?.IsPs2 != true
            : FileMagic.IsRawCd(header));

    public List<string> Extensions { get; set; } = ["cue", "iso", "chd"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        try
        {
            var image = path;
            List<string>? companions = null;
            long size;
            if (path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase))
            {
                var tracks = DiscSheet.ReadFiles(path);
                if (tracks.Count == 0)
                {
                    AppLog.Warn($"[PS1] {Path.GetFileName(path)}: the cue sheet lists no FILE");
                    return Task.FromResult<List<Rom>>([]);
                }
                if (DiscSheet.MissingFiles(path, tracks) is [var missing, ..] all)
                {
                    AppLog.Warn($"[PS1] {Path.GetFileName(path)}: incomplete set, {all.Count} track file(s) missing ('{missing}')");
                    return Task.FromResult<List<Rom>>([]);
                }
                var dir = Path.GetDirectoryName(path) ?? "";
                image = DiscSheet.Resolve(dir, tracks[0]);
                companions = [.. tracks];
                size = tracks.Sum(t => Math.Max(0, FileUtils.GetFileSize(DiscSheet.Resolve(dir, t))));
            }
            else
            {
                if (!File.Exists(image)) return Task.FromResult<List<Rom>>([]);
                size = FileUtils.GetFileSize(image);
            }

            using var fs = FileUtils.OpenDiscImage(image);
            var cnf = SystemCnf.Parse(new RawCdReader(fs).ReadRootFile("SYSTEM.CNF"));
            if (cnf is { IsPs2: true })
            {
                AppLog.Info($"{Path.GetFileName(path)}: PS2 disc (SYSTEM.CNF has BOOT2)");
                return Task.FromResult<List<Rom>>([]);
            }
            var serial = cnf?.Boot;
            if (string.IsNullOrEmpty(serial))
                return Task.FromResult<List<Rom>>([]);

            var game = new PS1Game { TitleID = serial, Path = path, Size = size, CompanionFiles = companions };
            game.AddTitleName(Path.GetFileNameWithoutExtension(path));
            game.AddRegion(PlayStationSerial.RegionOf(serial));
            return Task.FromResult<List<Rom>>([game]);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[PS1] {path}: {ex.Message}");
            return Task.FromResult<List<Rom>>([]);
        }
    }
}
