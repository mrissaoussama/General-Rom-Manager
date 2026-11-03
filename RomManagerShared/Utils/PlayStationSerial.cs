using System.Text.RegularExpressions;
using RomManagerShared.Base;

namespace RomManagerShared.Utils;

/// <summary>Region from a PlayStation disc serial prefix (SLUS_…, SCES_…, SLPM_…), as on PS1 and PS2 discs.</summary>
public static partial class PlayStationSerial
{
    [GeneratedRegex("^(SCUS|SLUS)", RegexOptions.IgnoreCase)] private static partial Regex Usa();
    [GeneratedRegex("^(SCES|SLES|SCED)", RegexOptions.IgnoreCase)] private static partial Regex Europe();
    [GeneratedRegex("^(SCPS|SLPS|SLPM|SIPS|SCPM)", RegexOptions.IgnoreCase)] private static partial Regex Japan();
    [GeneratedRegex("^(SLKA|SCKA)", RegexOptions.IgnoreCase)] private static partial Regex Korea();
    [GeneratedRegex("^(SCAJ|SLAJ)", RegexOptions.IgnoreCase)] private static partial Regex Asia();

    public static Region RegionOf(string? serial) => TryRegionOf(serial) ?? Region.Unknown;

    /// <summary>The region, or null when the name does not start with a known serial prefix.</summary>
    public static Region? TryRegionOf(string? serial)
    {
        var name = Path.GetFileName(serial ?? "");
        if (Usa().IsMatch(name)) return Region.USA;
        if (Europe().IsMatch(name)) return Region.Europe;
        if (Japan().IsMatch(name)) return Region.Japan;
        if (Korea().IsMatch(name)) return Region.Korea;
        if (Asia().IsMatch(name)) return Region.Asia;
        return null;
    }
}
