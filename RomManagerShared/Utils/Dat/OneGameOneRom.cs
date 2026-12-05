using System.Text.RegularExpressions;
using RomManagerShared.Base;
using RomManagerShared.Utils.Disc;

namespace RomManagerShared.Utils.Dat;

/// <summary>One game of a 1G1R selection: the rom to keep and the other versions of the same game.</summary>
public sealed record OneGameOneRomGroup(string Game, Rom Keep, IReadOnlyList<Rom> Others);

/// <summary>
/// "One game, one ROM": groups regional versions and revisions of the same game and keeps the best one
/// by a region priority list. Games are grouped by their DAT parent when a parent/clone DAT is loaded,
/// otherwise by title without tags ("Zelda (USA) (Rev 1)" → "Zelda"). Only base games take part; updates,
/// DLC and roms without a title are left alone.
/// </summary>
public static partial class OneGameOneRom
{
    public static readonly IReadOnlyList<Region> DefaultPriority = [Region.USA, Region.World, Region.Europe, Region.Japan];

    /// <summary>Groups with more than one version; single versions need no choice.</summary>
    public static IReadOnlyList<OneGameOneRomGroup> Select(IEnumerable<Rom> library, IReadOnlyList<Region> priority,
        IEnumerable<DatIndex>? dats = null)
    {
        var indexes = dats?.ToList() ?? [];
        return [.. library
            .Where(r => r is Game && Name(r) is not null)
            // Discs of one game share its clean title ("Game (Disc 2)" → "Game"): each disc is chosen on its own.
            .GroupBy(r => (Game: GroupKey(r, indexes).ToUpperInvariant(), Disc: DiscTag.KeyOf(r)))
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var ranked = g.OrderBy(r => Score(r, priority))
                    .ThenByDescending(r => Revision().Match(Name(r) ?? "") is { Success: true } m ? RevisionKey(m.Groups[1].Value) : default)
                    .ThenByDescending(r => VersionKey.Parse(r.Version))
                    .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
                var game = GroupKey(ranked[0], indexes);
                return new OneGameOneRomGroup(g.Key.Disc > 1 ? $"{game} (Disc {g.Key.Disc})" : game, ranked[0], ranked[1..]);
            })
            .OrderBy(g => g.Game, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Parses "USA, Europe, Japan" (names or No-Intro spellings) into a priority list.</summary>
    public static List<Region> ParsePriority(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [.. DefaultPriority];
        var regions = DatIndex.RegionsFromName($"({text})");
        return regions.Count > 0 ? regions : [.. DefaultPriority];
    }

    // The DAT name the rom was verified against, else its first title.
    private static string? Name(Rom rom) =>
        rom.Hashes?.FirstOrDefault(h => h.IsVerified && !string.IsNullOrEmpty(h.Description))?.Description
        ?? rom.Titles?.FirstOrDefault()?.Value;

    private static string GroupKey(Rom rom, List<DatIndex> dats)
    {
        var name = Name(rom)!;
        foreach (var dat in dats)
            if (dat.HasCloneInfo && dat.Games.Contains(name)) return DatIndex.CleanTitle(dat.ParentOf(name));
        return DatIndex.CleanTitle(name);
    }

    [GeneratedRegex(@"\((Beta|Proto|Prototype|Sample|Demo|Kiosk|Debug|Pirate|Unl)[^)]*\)|\[b\]", RegexOptions.IgnoreCase)]
    private static partial Regex UnwantedTag();

    [GeneratedRegex(@"\(Rev ([0-9A-Z.]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex Revision();

    // Lower is better: unwanted dumps last, then region priority (the newest revision and version come next).
    private static (int Unwanted, int Region) Score(Rom rom, IReadOnlyList<Region> priority)
    {
        var name = Name(rom) ?? "";
        var regions = rom.Regions is { Count: > 0 } r ? r : DatIndex.RegionsFromName(name);
        var regionRank = regions.Select(x => IndexOf(priority, x)).Where(i => i >= 0).DefaultIfEmpty(priority.Count).Min();
        var unwanted = rom.IsDemo || UnwantedTag().IsMatch(name) ? 1 : 0;
        return (unwanted, regionRank);
    }

    private static int IndexOf(IReadOnlyList<Region> list, Region region)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i] == region) return i;
        return -1;
    }

    /// <summary>
    /// Orders No-Intro revisions: numbers by their parts ("1.1" &lt; "2", "1.10" &gt; "1.9"), letters as A=1, B=2…
    /// whatever their case ("rev a" = "Rev A").
    /// </summary>
    internal static VersionKey RevisionKey(string rev)
    {
        if (rev.Any(char.IsAsciiDigit)) return VersionKey.Parse(rev);
        long value = 0;
        foreach (var c in rev.ToUpperInvariant())
        {
            if (c is < 'A' or > 'Z') continue;
            value = Math.Min(value * 26 + (c - 'A' + 1), int.MaxValue);
        }
        return VersionKey.Parse(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
