using RomManagerShared.Base;
using RomManagerShared.Utils.Disc;
namespace RomManagerShared.Utils;

public class RomUtils
{
    /// <summary>Replaces characters that are not allowed in file names with spaces.</summary>
    public static string GetCleanName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;

        char[] invalidChars = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalidChars.Contains(c) ? ' ' : c).ToArray());
    }

    /// <summary>The folder that holds a folder-format rom, found from the marker file the parser opened.</summary>
    public static string GetRomBaseFolder(Rom rom)
    {
        if (rom.Path is null)
            throw new ArgumentException("rom path invalid");
        if (!rom.IsFolderFormat)
            return rom.Path;
        // A split game in its own folder: Game.nsp/00 → Game.nsp.
        if (SplitFile.IsFolderPart(rom.Path) && Path.GetDirectoryName(rom.Path) is { } splitFolder)
            return splitFolder;

        var levels = rom is IFolderLayout layout ? layout.FolderLevelsAboveMarker(Path.GetFileName(rom.Path).ToLowerInvariant()) : 0;
        if (levels <= 0) return rom.Path;
        string? folder = rom.Path;
        for (int i = 0; i < levels && folder is not null; i++) folder = Path.GetDirectoryName(folder);
        return folder ?? rom.Path;
    }

    /// <summary>
    /// The files a sheet-based rom (<c>.cue</c>, <c>.gdi</c>) references, as written in the sheet: the parser's
    /// <see cref="Rom.CompanionFiles"/>, else read from the sheet now. For the first part of a split game
    /// (<see cref="SplitFile"/>) its other parts, by name, read from disk. Empty for other roms.
    /// </summary>
    public static IReadOnlyList<string> GetCompanionNames(Rom rom)
    {
        if (rom.Path is null || rom.IsFolderFormat) return [];
        if (SplitFile.PartIndex(rom.Path) == 0)
            return [.. SplitFile.Parts(rom.Path).Skip(1).Select(Path.GetFileName).OfType<string>()];
        if (!DiscSheet.IsSheet(rom.Path)) return [];
        if (rom.CompanionFiles is { } known) return known;
        return File.Exists(rom.Path) ? DiscSheet.ReadFiles(rom.Path) : [];
    }

    /// <summary>Full paths of <see cref="GetCompanionNames"/>, without the sheet itself, each once.</summary>
    public static IReadOnlyList<string> GetCompanionFiles(Rom rom)
    {
        var names = GetCompanionNames(rom);
        if (names.Count == 0) return [];
        var dir = Path.GetDirectoryName(rom.Path!) ?? "";
        var sheet = Path.GetFullPath(rom.Path!);
        return [.. names.Select(n => DiscSheet.Resolve(dir, n))
            .Where(f => !string.Equals(f, sheet, FileUtils.PathComparison))
            .Distinct(FileUtils.PathComparer)];
    }

    /// <summary>
    /// Everything that makes up <paramref name="rom"/> on disk: the game folder for folder formats, else the file plus
    /// the tracks its sheet references. Operations that move, rename, delete or size a rom go through this.
    /// </summary>
    public static IReadOnlyList<string> GetRomFiles(Rom rom)
    {
        if (rom.Path is null) return [];
        if (rom.IsFolderFormat) return [GetRomBaseFolder(rom)];
        return [rom.Path, .. GetCompanionFiles(rom)];
    }

    /// <summary>
    /// Companion files that sit in or under the sheet's folder, with their path relative to it. These move with the
    /// sheet (the relative path is kept, so the sheet still finds them). Absolute or <c>..</c> references stay put.
    /// </summary>
    public static IReadOnlyList<(string Path, string Relative)> GetMovableCompanions(Rom rom)
    {
        if (rom.Path is null) return [];
        var sheet = Path.GetFullPath(rom.Path);
        var dir = Path.GetDirectoryName(sheet) ?? "";
        var list = new List<(string, string)>();
        foreach (var name in GetCompanionNames(rom))
        {
            if (!DiscSheet.IsLocalReference(name))
            {
                AppLog.Warn($"[Sheet] {rom.Path}: '{name}' is outside the sheet's folder and stays where it is.");
                continue;
            }
            var file = DiscSheet.Resolve(dir, name);
            if (!string.Equals(file, sheet, FileUtils.PathComparison)) list.Add((file, Path.GetRelativePath(dir, file)));
        }
        return [.. list.DistinctBy(c => c.Item1, FileUtils.PathComparer)];
    }
}
