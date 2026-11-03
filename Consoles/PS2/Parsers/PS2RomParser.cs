using DiscUtils;
using DiscUtils.Iso9660;
using DiscUtils.Udf;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.PS2.Parsers;

/// <summary>
/// Disc images (iso/cso/zso/chd): the boot ELF named by SYSTEM.CNF's BOOT2 is the title ID. Discs whose SYSTEM.CNF
/// only has BOOT are PS1 and are left to the PS1 module. Extracted games: a boot file (SLUS_200.90, an ELF) at the
/// root of the game folder; only those are folder-format roms.
/// </summary>
public class PS2RomParser : IRomParser<PS2Console>
{
    public List<string> Extensions { get; set; } = PS2Utils.Extensions;

    public Task<List<Rom>> ProcessFile(string path)
    {
        List<Rom> list = [];
        if (!PS2Utils.IsPS2TitleIDFile(path))
            return Task.FromResult(list);
        string extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        switch (extension)
        {
            case "chd":
                ParseChd(path, list);
                break;
            case "iso" or "cso" or "zso":
                ParseImage(path, list);
                break;
            default:
                ParseBootFile(path, list);
                break;
        }
        return Task.FromResult(list);
    }

    private static void ParseBootFile(string path, List<Rom> list)
    {
        if (PS2Utils.GetRegionFile(path) is not { } region)
            return;
        if (!IsElf(path))
        {
            AppLog.Info($"{Path.GetFileName(path)}: not an ELF, not a PS2 boot file");
            return;
        }
        var game = new PS2Game { TitleID = Path.GetFileName(path), IsFolderFormat = true, Path = path };
        game.AddRegion(region);
        list.Add(game);
    }

    private static bool IsElf(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using var stream = FileUtils.OpenRead(path);
        return stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic.SequenceEqual("\u007FELF"u8);
    }

    private static void ParseChd(string path, List<Rom> list)
    {
        // CHD frames aren't plain ISO sectors; read SYSTEM.CNF directly.
        using var chd = FileUtils.OpenDiscImage(path);
        var reader = new RawCdReader(chd);
        var cnf = SystemCnf.Parse(reader.ReadRootFile("SYSTEM.CNF"));
        if (cnf is { IsPs1: true })
        {
            AppLog.Info($"{Path.GetFileName(path)}: PS1 disc (SYSTEM.CNF has BOOT, not BOOT2)");
            return;
        }
        var boot = cnf?.Boot2;
        IEnumerable<string> candidates = boot is not null && PS2Utils.GetRegionFile(boot) is not null ? [boot] : reader.RootFileNames();
        AddCandidates(path, candidates, firstOnly: boot is not null, list);
    }

    private static void ParseImage(string path, List<Rom> list)
    {
        using var isoStream = FileUtils.OpenDiscImage(path);
        using DiscFileSystem? disc = CDReader.Detect(isoStream) ? new CDReader(isoStream, true)
            : UdfReader.Detect(isoStream) ? new UdfReader(isoStream)
            : null;
        if (disc is null)
            return;

        var cnf = ReadSystemCnf(disc);
        if (cnf is { IsPs1: true })
        {
            AppLog.Info($"{Path.GetFileName(path)}: PS1 disc (SYSTEM.CNF has BOOT, not BOOT2)");
            return;
        }
        // SYSTEM.CNF names the boot ELF, which is the title ID. Fall back to scanning the root
        // (no SYSTEM.CNF, or a cheat disc booting a custom ELF).
        var bootFile = cnf?.Boot2;
        if (bootFile is not null && PS2Utils.GetRegionFile(bootFile) is null)
            bootFile = null;
        IEnumerable<string> candidates = bootFile is not null
            ? [bootFile]
            : disc.Root.GetFiles().Select(file => file.Name.Split(';')[0]);
        AddCandidates(path, candidates, firstOnly: bootFile is not null, list);
    }

    private static void AddCandidates(string path, IEnumerable<string> candidates, bool firstOnly, List<Rom> list)
    {
        foreach (var file in candidates)
        {
            if (PS2Utils.GetRegionFile(file) is not { } region) continue;
            var game = new PS2Game { TitleID = file, Path = path };
            game.AddRegion(region);
            list.Add(game);
            if (firstOnly) break;
        }
    }

    private static SystemCnf? ReadSystemCnf(DiscFileSystem disc)
    {
        if (!disc.FileExists("SYSTEM.CNF"))
            return null;
        using var stream = disc.OpenFile("SYSTEM.CNF", FileMode.Open, FileAccess.Read);
        using var reader = new StreamReader(stream);
        return SystemCnf.Parse(reader.ReadToEnd());
    }
}
