using RomManagerShared.Utils;

namespace RomManagerShared.Base.Library;

/// <summary>
/// One title folder found inside an imported folder of a console stored as title folders (Vita): where it is, where
/// it goes in the console's layout (<c>app/PCSE00421</c>), its roms, and the folders that go with it (licenses), each
/// with its place in the layout.
/// </summary>
public sealed record ImportTitle(string Folder, string LayoutPath, string TitleId, IReadOnlyList<Rom> Roms,
    IReadOnlyList<(string Source, string LayoutPath)> Companions);

/// <summary>Finds the titles of a folder for "Add to library", so each goes into its own named folder (<see cref="ImportTitle"/>).</summary>
public static class ImportTitles
{
    /// <summary>
    /// The titles in <paramref name="folder"/> that <paramref name="executor"/>'s parsers read as folders with a place
    /// in the console's layout (<see cref="IFolderLayout.TitleLayoutPath"/>): in the layout already (<c>app/PCSE00421</c>)
    /// or loose (<c>My Game/sce_sys/param.sfo</c>). Empty for consoles without a layout: their folders import whole.
    /// Licenses are taken from <paramref name="folder"/> or the picked folders <paramref name="scope"/> (a picked drive
    /// whose <c>app</c> and <c>license</c> are imported separately).
    /// </summary>
    public static IReadOnlyList<ImportTitle> Find(IRomParserExecutor executor, string folder, IEnumerable<string>? scope = null,
        CancellationToken ct = default)
    {
        var allowed = (scope ?? []).Append(folder).ToList();
        var files = FileUtils.GetFileInfosWithExtensions(folder, executor.GetSupportedExtensions(), ScanOptions.DefaultParallelism,
            executor.SubfoldersToList, ct).Select(f => f.FullName).Where(executor.Claims).ToList();
        var roms = new List<Rom>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var rom in executor.ParseAsync(file, ct).GetAwaiter().GetResult().Roms)
                {
                    rom.Path ??= file;
                    // The console keeps no layout (a PS4 package, a Wii U folder): the folder imports whole, the
                    // rest is not parsed.
                    if (rom is not IFolderLayout l || l.TitleLayoutPath() is null)
                    {
                        if (roms.Count == 0) return [];
                        continue;
                    }
                    roms.Add(rom);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppLog.Warn($"[Import] {file}: {ex.Message}");
            }
        }

        var titles = new List<ImportTitle>();
        var companionsTaken = new HashSet<string>(FileUtils.PathComparer);
        foreach (var unit in roms.Where(r => r.IsFolderFormat)
                     .GroupBy(r => Path.TrimEndingDirectorySeparator(RomUtils.GetRomBaseFolder(r)), FileUtils.PathComparer))
        {
            var rom = unit.First();
            var layout = (IFolderLayout)rom;
            var inLayout = layout.LayoutPath(unit.Key);
            if ((inLayout ?? layout.TitleLayoutPath()) is not { } place) continue;
            var id = rom.TitleID!.Trim().ToUpperInvariant();
            // Licenses next to the layout (license/app/<ID>, license/addcont/<ID>) go with the title, once.
            var companions = new List<(string, string)>();
            if (inLayout is not null)
            {
                var root = Path.TrimEndingDirectorySeparator(unit.Key[..^inLayout.Length]);
                foreach (var relative in layout.CompanionFolders(id))
                {
                    var source = Path.Combine(root, relative);
                    if (Directory.Exists(source) && allowed.Any(a => Volumes.IsUnder(source, a)) && companionsTaken.Add(source))
                        companions.Add((source, relative));
                }
            }
            titles.Add(new ImportTitle(unit.Key, place, id, [.. unit], companions));
        }
        // Packages of the console next to the folders (a Vita .vpk, .pkg): into the title's folder, as they are. One
        // inside a title folder moves with it.
        var folders = titles.Select(t => t.Folder).Concat(titles.SelectMany(t => t.Companions.Select(c => c.Source))).ToList();
        foreach (var file in roms.Where(r => !r.IsFolderFormat && !folders.Any(f => Volumes.IsUnder(r.Path!, f)))
                     .GroupBy(r => r.Path!, FileUtils.PathComparer))
            titles.Add(new ImportTitle(file.Key, Path.GetFileName(file.Key), file.First().TitleID!.Trim().ToUpperInvariant(), [.. file], []));
        return titles;
    }
}
