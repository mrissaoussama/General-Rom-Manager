using System.Collections.Concurrent;

namespace RomManagerShared.Utils;

/// <summary>
/// Game names by title ID from the title lists console modules load (Vita: <c>PSVitaTitleNameProvider</c>). Names a
/// title's folder when only its DLC are in the library (<see cref="FileRenamer.GameTitle"/>): a DLC's own name is no
/// game's.
/// </summary>
public static partial class TitleNames
{
    private static readonly ConcurrentDictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The game's name for <paramref name="titleId"/>; null when no loaded list has it.</summary>
    public static string? Find(string? titleId) =>
        RomRelations.BaseTitleId(titleId) is { } id && _names.TryGetValue(id, out var name) ? name : null;

    /// <summary>Adds names (a title already known keeps its name).</summary>
    public static void Register(IEnumerable<KeyValuePair<string, string>> names)
    {
        foreach (var (id, name) in names)
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                _names.TryAdd(id.Trim(), name.Trim());
    }

    /// <summary>Forgets every name (tests).</summary>
    public static void Clear() => _names.Clear();

    /// <summary>
    /// Title ID → name from a tab-separated list with a header row naming the columns (<paramref name="idColumn"/>,
    /// <paramref name="nameColumn"/>); the first name of a title wins. Other columns are ignored.
    /// </summary>
    public static Dictionary<string, string> ReadTsv(TextReader reader, string idColumn, string nameColumn)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var header = reader.ReadLine()?.Split('\t');
        if (header is null) return names;
        int id = Array.FindIndex(header, h => h.Trim().Equals(idColumn, StringComparison.OrdinalIgnoreCase));
        int name = Array.FindIndex(header, h => h.Trim().Equals(nameColumn, StringComparison.OrdinalIgnoreCase));
        if (id < 0 || name < 0) return names;
        while (reader.ReadLine() is { } line)
        {
            var cells = line.Split('\t');
            if (cells.Length <= Math.Max(id, name)) continue;
            var key = cells[id].Trim();
            // "Death Mark (3.61+!) [3.68]", "Best of Board Games (DEMO - needs DLC to unlock full)": the name only.
            var value = TagsRegex().Replace(cells[name], "").Trim();
            if (key.Length > 0 && value.Length > 0) names.TryAdd(key, value);
        }
        return names;
    }

    // Firmware notes and demo marks lists put after a name.
    [System.Text.RegularExpressions.GeneratedRegex(@"(\s*(\(\d+\.\d+\+?!?\)|\[\d+\.\d+\]|\(DEMO[^)]*\)))+\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex TagsRegex();
}
