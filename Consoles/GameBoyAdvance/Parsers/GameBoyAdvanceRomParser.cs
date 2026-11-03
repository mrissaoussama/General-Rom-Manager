using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.GameBoyAdvance.Parsers;

/// <summary>
/// Header at 0xA0: title (12), game code (4), maker (2). Homebrew and hacks often carry garbage codes: then there is
/// no title ID (no collisions between unrelated files) and the name comes from the header title or the file name.
/// </summary>
public class GameBoyAdvanceRomParser : IRomParser<GameBoyAdvanceConsole>
{
    public List<string> Extensions { get; set; } = ["gba", "agb"];

    public Task<List<Rom>> ProcessFile(string path)
    {
        var metadata = GameBoyAdvanceMetadataReader.GetMetadata(path);
        var rom = new GameBoyAdvanceGame
        {
            Version = metadata.VersionCode,
            Size = FileUtils.GetFileSize(path),
            Path = path,
        };
        var title = metadata.Title.Trim();
        rom.AddTitleName(IsPrintable(title) ? title : Path.GetFileNameWithoutExtension(path));

        var code = metadata.GameCode;
        if (NintendoGameCode.IsValid(code))
        {
            rom.TitleID = code;
            NintendoGameCode.Apply(rom, code);
        }
        else
        {
            AppLog.Info($"{Path.GetFileName(path)}: no valid game code in the header");
        }
        return Task.FromResult(new List<Rom> { rom });
    }

    private static bool IsPrintable(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.All(c => c is >= ' ' and <= '~');
}
