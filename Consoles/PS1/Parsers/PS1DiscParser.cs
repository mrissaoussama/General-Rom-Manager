using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.PS1.Parsers;

/// <summary>Reads the serial from SYSTEM.CNF. Cue sheets point at the data track; loose track bins are not indexed.</summary>
public class PS1DiscParser : IRomParser<PS1Console>, IContentSniffer
{
    // A 2352-byte-sector image renamed to .iso has no PVD at 0x8000 and is still tried.
    public bool CanParse(string path, ReadOnlySpan<byte> header) =>
        !FileMagic.HasExtension(path, "iso") || FileMagic.IsoSystemId(header) is not { } id || id.StartsWith("PLAYSTATION", StringComparison.Ordinal);

    public List<string> Extensions { get; set; } = ["cue", "iso", "chd"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        try
        {
            var image = path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase) ? FirstTrackFile(path) : path;
            if (image is null || !File.Exists(image))
                return Task.FromResult<List<Rom>>([]);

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

            var game = new PS1Game { TitleID = serial, Path = path, Size = FileUtils.GetFileSize(image) };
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

    // FILE "Game (Track 01).bin" BINARY, or unquoted: FILE Game.bin BINARY
    private static string? FirstTrackFile(string cuePath)
    {
        using var stream = FileUtils.OpenRead(cuePath);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("FILE", StringComparison.OrdinalIgnoreCase) || trimmed.Length < 5 || !char.IsWhiteSpace(trimmed[4])) continue;
            var rest = trimmed[4..].Trim();
            string name;
            if (rest.StartsWith('"'))
            {
                var end = rest.IndexOf('"', 1);
                if (end <= 1) continue;
                name = rest[1..end];
            }
            else
            {
                // The file type (BINARY, MOTOROLA, WAVE…) is the last word.
                var space = rest.LastIndexOf(' ');
                name = space > 0 ? rest[..space].Trim() : rest;
            }
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
            return Path.Combine(Path.GetDirectoryName(cuePath)!, name);
        }
        return null;
    }
}
