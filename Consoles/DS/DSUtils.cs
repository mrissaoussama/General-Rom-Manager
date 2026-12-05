using RomManagerShared.Base;
using RomManagerShared.Utils;
namespace RomManagerShared.DS;

public static class DSUtils
{
    public static string GetGameType(char firstCharacter)
    {
        return firstCharacter switch
        {
            'A' or 'B' or 'C' => "NDS common",
            'D' => "DSi-exclusive",
            'H' => "DSiWare (system utilities and browser)",
            'I' => "NDS and DSi-enhanced games with built-in Infrared port",
            'K' => "DSiWare (dsiware games and flipnote)",
            'N' => "NDS Nintendo Channel demo's Japan",
            'T' or 'Y' => "NDS many games",
            'U' => "NDS and DSi uncommon extra hardware",
            'V' => "DSi-enhanced games",
            _ => "Unknown category",
        };
    }

    /// <summary>Region and language from the game code's last letter (shared Nintendo table).</summary>
    public static void GetRegionAndLanguage(Rom DSrom)
    {
        if (DSrom.TitleID is not { Length: >= 4 } code) return;
        NintendoGameCode.Apply(DSrom, code[..4]);
    }
}
