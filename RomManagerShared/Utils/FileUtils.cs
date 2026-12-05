using System.Globalization;
using Microsoft.Extensions.Logging;
using RomManagerShared.Base;
using RomManagerShared.Configuration;
using RomManagerShared.Logging;

namespace RomManagerShared.Utils;

public class FileUtils
{
    public static List<string> ExcludedFolders;

    static FileUtils()
    {
        ExcludedFolders = ["ErrorFiles"];
    }
    /// <summary>How the OS compares paths: case-sensitive on Linux, not on Windows and (by default) macOS.</summary>
    public static StringComparer PathComparer { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public static StringComparison PathComparison { get; } = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Recursive enumeration that skips folders it cannot read (<c>System Volume Information</c>,
    /// <c>$RECYCLE.BIN</c> at a drive root, both marked System on Windows) instead of throwing. Hidden files are
    /// still listed.
    /// </summary>
    public static EnumerationOptions RecursiveSafe => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.System,
    };

    /// <summary>Read-only, shared open. Use for all ROM access.</summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    /// <summary>
    /// Read-only view of a disc image; transparently decompresses .cso, .zso and .chd.
    /// CHD CD images keep their 2448-byte frames, so read them with <see cref="RawCdReader"/>.
    /// </summary>
    public static Stream OpenDiscImage(string path)
    {
        if (path.EndsWith(".chd", StringComparison.OrdinalIgnoreCase))
        {
            var error = CHDSharp.ChdFile.OpenAsStream(path, out var chd, CancellationToken.None);
            return chd ?? throw new InvalidDataException($"CHD open failed: {error}");
        }
        // A split image (Game.iso.0, .1 …) reads as one.
        var file = SplitFile.OpenRead(path);
        if (!path.EndsWith(".cso", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".zso", StringComparison.OrdinalIgnoreCase))
            return file;
        try
        {
            return CsoStream.TryOpen(file) ?? throw new InvalidDataException("Unsupported CSO/ZSO variant");
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// True when another program holds <paramref name="path"/> open without sharing reads (a copy writing it): opening it
    /// read-only fails with a sharing or lock violation.
    /// </summary>
    public static bool IsInUse(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33) // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Scratch folder under the cache (with trailing separator). Never the ROM folder.</summary>
    public static string GetTempDirectory()
    {
        var cache = RomManagerConfiguration.GetCachePath();
        var dir = Path.Combine(string.IsNullOrEmpty(cache) ? Path.GetTempPath() : cache, "Temp");
        Directory.CreateDirectory(dir);
        return dir + Path.DirectorySeparatorChar;
    }

    public static long GetFileSize(string filePath)
    {
        if (File.Exists(filePath))
        {
            FileInfo fileInfo = new(filePath);
            return fileInfo.Length; // Size in bytes
        }
        return -1; // Return -1 if the file doesn't exist
    }
    /// <summary>Total size of the files under <paramref name="directory"/> (sub-folders included).</summary>
    public static long GetDirectorySize(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles("*", RecursiveSafe).Sum(f => f.Length);

    /// <summary>
    /// Bytes on disk taken by <paramref name="roms"/>: each file counts once (an NSP holding a game and its update is
    /// one file), using the largest size any of its roms reports.
    /// </summary>
    public static long SizeOnDisk(IEnumerable<Rom> roms) =>
        roms.Where(r => !string.IsNullOrEmpty(r.Path))
            .GroupBy(r => r.Path!, PathComparer)
            .Sum(g => g.Max(r => r.Size ?? 0));

    public static List<string> GetFilesInDirectoryWithExtensions(string directory, IEnumerable<string> extensions) =>
        [.. GetFileInfosWithExtensions(directory, extensions).Select(f => f.FullName)];

    /// <summary>
    /// The files under <paramref name="directory"/> whose extension (lowercase, no dot) is in
    /// <paramref name="extensions"/>, plus the first part of split games of those extensions (<c>Game.iso.0</c>,
    /// <c>Game.xc0</c>, <c>Game.nsp/00</c>; see <see cref="SplitFile"/>). Inaccessible folders are skipped.
    /// </summary>
    public static IEnumerable<FileInfo> GetFileInfosWithExtensions(string directory, IEnumerable<string> extensions,
        int parallelism, Func<string, IReadOnlyCollection<string>, IEnumerable<string>?>? subfoldersToList,
        CancellationToken ct = default)
    {
        var set = extensions as ISet<string> ?? extensions.ToHashSet();
        var found = new System.Collections.Concurrent.ConcurrentBag<FileInfo>();
        List<DirectoryInfo> level = [new DirectoryInfo(directory)];
        // One level of folders at a time, several folders at once: on a network share each listing waits for a round
        // trip, so they overlap. A folder is listed once (files and sub-folders in one call).
        while (level.Count > 0)
        {
            var next = new System.Collections.Concurrent.ConcurrentBag<DirectoryInfo>();
            Parallel.ForEach(level, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = ct }, dir =>
            {
                List<FileSystemInfo> entries;
                try { entries = [.. dir.EnumerateFileSystemInfos("*", ListOne)]; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return; }
                var folders = new List<DirectoryInfo>();
                foreach (var entry in entries)
                {
                    if (entry is DirectoryInfo sub) folders.Add(sub);
                    else if (entry is FileInfo file && Wanted(file, set)) found.Add(file);
                }
                if (folders.Count == 0) return;
                var keep = subfoldersToList?.Invoke(dir.FullName, [.. folders.Select(f => f.Name)]) is { } names
                    ? new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) : null;
                foreach (var sub in folders.Where(f => keep is null || keep.Contains(f.Name))) next.Add(sub);
            });
            level = [.. next];
        }
        return found.OrderBy(f => f.FullName, StringComparer.Ordinal);
    }

    // One folder, no recursion; System folders (System Volume Information, $RECYCLE.BIN) and unreadable ones skipped.
    private static readonly EnumerationOptions ListOne = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.System,
    };

    private static bool Wanted(FileInfo f, ISet<string> set)
    {
        var fileExtension = f.Extension.TrimStart('.').ToLowerInvariant();
        var folderName = f.DirectoryName ?? "";
        // A later part of a split game (Game.part2.rar, Game.wbf1) is never listed: the first part stands for it.
        return (set.Contains(fileExtension)
                || (SplitFile.LogicalExtension(f.FullName) is { } logical && set.Contains(logical)))
            && SplitFile.PartIndex(f.FullName) <= 0
            && !ExcludedFolders.Any(folderName.Contains);
    }

    public static IEnumerable<FileInfo> GetFileInfosWithExtensions(string directory, IEnumerable<string> extensions)
    {
        var set = extensions as ISet<string> ?? extensions.ToHashSet();
        return new DirectoryInfo(directory)
            .EnumerateFiles("*", RecursiveSafe)
            .Where(f =>
            {
                var fileExtension = f.Extension.TrimStart('.').ToLowerInvariant();
                var folderName = f.DirectoryName ?? "";
                return (set.Contains(fileExtension)
                        || (SplitFile.LogicalExtension(f.FullName) is { } logical && set.Contains(logical)))
                    && SplitFile.PartIndex(f.FullName) <= 0
                    && !ExcludedFolders.Any(folderName.Contains);
            });
    }

    /// <summary>
    /// The root of the volume <paramref name="path"/> is on: the drive or share on Windows; on Linux and macOS the
    /// longest mount point that contains it (not just "/"). "" when it cannot be found.
    /// </summary>
    public static string VolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            return Path.GetPathRoot(full) ?? "";
        string best = "";
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                var root = drive.RootDirectory.FullName;
                var withSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
                if ((string.Equals(full, root, PathComparison) || full.StartsWith(withSep, PathComparison)) && root.Length > best.Length)
                    best = root;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return best.Length > 0 ? best : Path.GetPathRoot(full) ?? "";
    }

    /// <summary>True when both paths are on the same volume, so moving between them is a rename.</summary>
    public static bool IsSameVolume(string a, string b)
    {
        var va = VolumeRoot(a);
        return va.Length > 0 && string.Equals(va, VolumeRoot(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Fired on the logging thread for every log entry (see <see cref="LogSink"/>).</summary>
    public static event Action<string>? LogAdded
    {
        add => LogSink.LogAdded += value;
        remove => LogSink.LogAdded -= value;
    }

    /// <summary>Logs an informational line. Kept for plugins; the app uses <see cref="AppLog"/>.</summary>
    public static void Log(string logText) => AppLog.For("FileUtils").LogInformation(logText);

    /// <summary>The last 500 log entries, for the log panel.</summary>
    public static IReadOnlyList<string> GetRecentLogs() => LogSink.GetRecent();

    /// <summary>Path to the active log file (buffered entries are written first, so it is complete when opened).</summary>
    public static string LogFilePath
    {
        get
        {
            LogSink.Flush();
            return LogSink.FilePath;
        }
    }

    /// <summary>
    /// Human-readable size ("1.50 GB"). Culture-independent: it ends up in file names (<c>{Size}</c>).
    /// </summary>
    public static string FormatFileSize(long bytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        int counter = 0;
        decimal number = bytes;

        // Divide by 1024 until the number is smaller than 1024 or we run out of suffixes
        while (Math.Round(number / 1024) >= 1 && counter < suffixes.Length - 1)
        {
            number /= 1024;
            counter++;
        }

        return number.ToString("n2", CultureInfo.InvariantCulture) + " " + suffixes[counter];
    }

    /// <summary>Byte-for-byte comparison (lengths first).</summary>
    public static bool AreFilesEqual(string file1, string file2)
    {
        if (!File.Exists(file1) || !File.Exists(file2)) return false;
        if (new FileInfo(file1).Length != new FileInfo(file2).Length) return false;
        using var fs1 = OpenRead(file1);
        using var fs2 = OpenRead(file2);
        var b1 = new byte[81920];
        var b2 = new byte[81920];
        int read;
        while ((read = fs1.Read(b1, 0, b1.Length)) > 0)
        {
            fs2.ReadExactly(b2, 0, read);
            if (!b1.AsSpan(0, read).SequenceEqual(b2.AsSpan(0, read))) return false;
        }
        return true;
    }
}
