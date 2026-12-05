using RomManagerShared.Utils;

namespace RomManagerShared.Base.Library;

/// <summary>
/// Folders an import does not look into: names ("Program Files", any folder called that) and full paths
/// (<c>D:\Backups</c>, that folder and below). Blank entries are ignored. Immutable.
/// </summary>
public sealed class FolderSkipList
{
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _paths = [];

    public FolderSkipList(IEnumerable<string> entries)
    {
        var kept = new List<string>();
        foreach (var raw in entries)
        {
            var entry = raw.Trim();
            if (entry.Length == 0) continue;
            kept.Add(entry);
            if (Path.IsPathRooted(entry)) _paths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry)));
            else _names.Add(Path.TrimEndingDirectorySeparator(entry));
        }
        Entries = kept;
    }

    /// <summary>The entries as given (trimmed, blanks dropped).</summary>
    public IReadOnlyList<string> Entries { get; }

    /// <summary>True when <paramref name="folder"/> is skipped: its name is listed, or it is (under) a listed path.</summary>
    public bool Skips(string folder)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        return _names.Contains(Path.GetFileName(trimmed)) || _paths.Any(p => Volumes.IsUnder(trimmed, p));
    }

    /// <summary>True when the sub-folder <paramref name="name"/> of <paramref name="parent"/> is skipped.</summary>
    public bool Skips(string parent, string name) =>
        _names.Contains(name) || _paths.Count > 0 && _paths.Any(p => Volumes.IsUnder(Path.Combine(parent, name), p));
}
