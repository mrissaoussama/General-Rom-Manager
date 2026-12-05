using RomManagerShared.Utils;

namespace RomManagerShared.Base.Library;

/// <summary>Creating and cleaning up the console folders of library folders.</summary>
public static class LibraryFolderMaintenance
{
    /// <summary>Creates the folder of every console each library folder holds; returns how many were created.</summary>
    public static int CreateConsoleFolders(IEnumerable<LibraryFolder> folders, IEnumerable<ConsoleDescriptor> consoles)
    {
        int created = 0;
        var all = consoles.ToList();
        foreach (var library in folders)
            foreach (var console in all.Where(c => library.Takes(c.Id)))
            {
                var folder = library.ConsoleFolder(console);
                if (Directory.Exists(folder)) continue;
                Directory.CreateDirectory(folder);
                created++;
            }
        return created;
    }

    /// <summary>
    /// Deletes every console folder (of any console, held or not) in the library folders that has no file in it, at
    /// any depth; then a library folder's sub-folder ("RomManager") when that left it empty. Returns how many folders
    /// went, and the first error (the rest is still done).
    /// </summary>
    public static (int Removed, string? Error) RemoveEmptyConsoleFolders(IEnumerable<LibraryFolder> folders,
        IEnumerable<ConsoleDescriptor> consoles)
    {
        int removed = 0;
        string? error = null;
        var all = consoles.ToList();
        foreach (var library in folders)
        {
            foreach (var console in all)
            {
                var folder = library.ConsoleFolder(console);
                if (TryRemoveIfNoFiles(folder, ref error)) removed++;
            }
            if (library.Root != library.Path && TryRemoveIfNoFiles(library.Root, ref error)) removed++;
        }
        return (removed, error);
    }

    private static bool TryRemoveIfNoFiles(string folder, ref string? error)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            if (Directory.EnumerateFiles(folder, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0,
                }).Any())
                return false;
            Directory.Delete(folder, recursive: true); // only empty sub-folders are left in it
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error ??= $"{folder}: {ex.Message}";
            AppLog.Warn($"[Library] Removing empty folder '{folder}': {ex.Message}");
            return false;
        }
    }
}
