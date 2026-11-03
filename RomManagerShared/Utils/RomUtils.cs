using RomManagerShared.Base;
using System.Reflection;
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

        var levels = rom is IFolderLayout layout ? layout.FolderLevelsAboveMarker(Path.GetFileName(rom.Path).ToLowerInvariant()) : 0;
        if (levels <= 0) return rom.Path;
        string? folder = rom.Path;
        for (int i = 0; i < levels && folder is not null; i++) folder = Path.GetDirectoryName(folder);
        return folder ?? rom.Path;
    }
}
