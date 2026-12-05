namespace RomManagerShared.Base.Library;

/// <summary>
/// A library folder (one sub-folder per console) and the consoles it holds: <c>C:\Games</c> for PS4 and PS3,
/// <c>D:\Roms</c> for PS2 and PS1. No consoles listed: every console. <paramref name="Subfolder"/> (e.g.
/// "RomManager") puts the console folders in <c>&lt;Path&gt;/&lt;Subfolder&gt;</c> instead of straight in
/// <paramref name="Path"/> (handy for a drive's root).
/// </summary>
public sealed record LibraryFolder(string Path, IReadOnlyCollection<string>? Consoles = null, string? Subfolder = null)
{
    /// <summary>The sub-folder a newly added library folder gets.</summary>
    public const string DefaultSubfolder = "RomManager";

    /// <summary>The folder that holds the console folders.</summary>
    public string Root => string.IsNullOrWhiteSpace(Subfolder) ? Path : System.IO.Path.Combine(Path, Subfolder.Trim());

    /// <summary>The console's folder in it.</summary>
    public string ConsoleFolder(ConsoleDescriptor console) => System.IO.Path.Combine(Root, LibraryImport.ConsoleFolderName(console));

    /// <summary>True when the folder holds the console with id <paramref name="consoleId"/>.</summary>
    public bool Takes(string consoleId) =>
        Consoles is not { Count: > 0 } || Consoles.Contains(consoleId, StringComparer.OrdinalIgnoreCase);
}
