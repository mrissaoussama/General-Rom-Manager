using RomManagerShared.Base;

namespace RomManagerShared.Utils;

/// <summary>
/// Nintendo 4-character game codes (GBA AMTE, DS ATRP, Wii RMGE, Wii U WUP-P-ARPE): the last letter is the
/// destination. One table for every console; the 'A' letter differs (Asia on GBA/DS, all regions on Wii U).
/// </summary>
public static class NintendoGameCode
{
    /// <summary>True for 4 ASCII letters or digits.</summary>
    public static bool IsValid(string? code) => code is { Length: 4 } && code.All(char.IsAsciiLetterOrDigit);

    /// <summary>Regions and (when the letter implies one) the language of a destination letter.</summary>
    public static (Region[] Regions, Language? Language) Destination(char letter, bool aMeansAllRegions = false) =>
        char.ToUpperInvariant(letter) switch
        {
            'A' => aMeansAllRegions ? ([Region.World], null) : ([Region.Asia], null),
            'B' => ([Region.Unknown], null),
            'C' => ([Region.China], Language.Chinese),
            'D' => ([Region.Germany], Language.German),
            'E' => ([Region.USA], Language.English),
            'F' => ([Region.France], Language.French),
            'H' => ([Region.Netherlands], Language.Dutch),
            'I' => ([Region.Italy], Language.Italian),
            'J' => ([Region.Japan], Language.Japanese),
            'K' => ([Region.Korea], Language.Korean),
            'L' => ([Region.USA], Language.English),
            'M' => ([Region.Sweden], Language.Swedish),
            'N' => ([Region.Norwegia], Language.Norwegian),
            'O' => ([Region.World], null),
            'P' => ([Region.Europe], null),
            'Q' => ([Region.Denmark], Language.Danish),
            'R' => ([Region.Russia], Language.Russian),
            'S' => ([Region.Spain], Language.Spanish),
            'T' => ([Region.USA, Region.Australia], Language.English),
            'U' => ([Region.Australia], Language.English),
            'V' => ([Region.Europe, Region.Australia], null),
            'W' or 'X' or 'Y' or 'Z' => ([Region.Europe], null),
            _ => ([Region.Unknown], null),
        };

    /// <summary>Adds the regions and language of the code's last letter to <paramref name="rom"/>.</summary>
    public static void Apply(Rom rom, string code, bool aMeansAllRegions = false)
    {
        if (string.IsNullOrEmpty(code)) return;
        var (regions, language) = Destination(code[^1], aMeansAllRegions);
        foreach (var region in regions) rom.AddRegion(region);
        if (language is { } l) rom.AddLanguage(l);
    }
}
