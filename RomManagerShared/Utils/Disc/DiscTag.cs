using System.Text.RegularExpressions;
using RomManagerShared.Base;

namespace RomManagerShared.Utils.Disc;

/// <summary>
/// The disc part of a multi-disc game's name: " (Disc 1)", " [CD2]", " (Disk 2 of 3)". Discs of one game share the
/// rest of their name, so grouping, duplicate and 1G1R checks need the disc number to keep them apart.
/// </summary>
public static partial class DiscTag
{
    [GeneratedRegex(@"\s*[\(\[]\s*(?:disc|disk|cd)\s*(?<n>\d+)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex TagRegex();

    /// <summary>The name without its disc tag: "Game (Disc 1) (USA)" → "Game (USA)"; the name itself when nothing is left.</summary>
    public static string Strip(string name)
    {
        var stripped = TagRegex().Replace(name, "").Trim();
        return stripped.Length > 0 ? stripped : name;
    }

    /// <summary>The disc number a name's tag gives ("Game (Disc 2)" → 2), or 0 when it has none.</summary>
    public static int NumberIn(string? name) =>
        name is not null && TagRegex().Match(name) is { Success: true } m
        && int.TryParse(m.Groups["n"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? n : 0;

    /// <summary>
    /// Which disc <paramref name="rom"/> is: what the parser read (<see cref="IMultiDiscRom"/>), else the tag in its
    /// title or file name; 0 when unknown. A single-disc game is 1 or 0.
    /// </summary>
    public static int NumberOf(Rom rom)
    {
        if (rom is IMultiDiscRom { DiscNumber: > 0 } disc) return disc.DiscNumber;
        var fromTitle = NumberIn(rom.Titles?.FirstOrDefault()?.Value);
        return fromTitle > 0 ? fromTitle : NumberIn(Path.GetFileName(rom.Path));
    }

    /// <summary>
    /// Disc number for comparing roms: 1 and "unknown" are the same (a single-disc game, or disc 1 of one), so only a
    /// later disc stands apart.
    /// </summary>
    public static int KeyOf(Rom rom) => Math.Max(1, NumberOf(rom));
}
