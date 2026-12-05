using RomManagerShared.Base;
using RomManagerShared.Configuration;
using RomManagerShared.Utils;

namespace RomManagerShared.PSVita.TitleInfoProviders;

/// <summary><c>Consoles:Vita</c> in config.json.</summary>
public sealed class PSVitaConfigSection
{
    /// <summary>
    /// Tab-separated title lists with "Title ID" and "Name" columns (NoPayStation's game list by default). Only those two
    /// columns are kept; empty: no list is downloaded.
    /// </summary>
    public string[] TitleListUrls { get; set; } = ["https://nopaystation.com/tsv/PSV_GAMES.tsv"];

    /// <summary>Where the names are kept (title ID, tab, name), under the base folder.</summary>
    public string TitleNamesPath { get; set; } = "Data/PSVita/title-names.tsv";

    /// <summary>Days before the list is downloaded again.</summary>
    public int RefreshDays { get; set; } = 30;
}

/// <summary>
/// Game names by title ID (<see cref="TitleNames"/>), so a title folder holding only DLC is named after its game.
/// Downloads the configured lists once (then every <see cref="PSVitaConfigSection.RefreshDays"/> days) and keeps just
/// the title IDs and names; the rest of the list (links, keys) is thrown away.
/// </summary>
public class PSVitaTitleNameProvider : TitleInfoProvider<PSVitaConsole>
{
    private static PSVitaConfigSection Section => RomManagerConfiguration.ForConsole<PSVitaConfigSection>("Vita");

    public override async Task LoadTitleDatabaseAsync()
    {
        var path = RomManagerConfiguration.UnderBase(Section.TitleNamesPath);
        try
        {
            var stale = !File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-Math.Max(1, Section.RefreshDays));
            if (stale && Section.TitleListUrls.Length > 0) await RefreshAsync(path);
            if (!File.Exists(path)) return;
            using var reader = new StreamReader(FileUtils.OpenRead(path));
            TitleNames.Register(TitleNames.ReadTsv(reader, "Title ID", "Name"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[Vita] Title names: {ex.Message}");
        }
    }

    // Downloads each list next to the names file, keeps its IDs and names, deletes the download.
    private static async Task RefreshAsync(string path)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in Section.TitleListUrls.Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            var download = path + ".download";
            try
            {
                if (!await FileDownloader.StartFileDownload(url, download)) continue;
                using (var reader = new StreamReader(FileUtils.OpenRead(download)))
                    foreach (var (id, name) in TitleNames.ReadTsv(reader, "Title ID", "Name"))
                        names.TryAdd(id, name);
            }
            finally
            {
                if (File.Exists(download)) File.Delete(download);
            }
        }
        if (names.Count == 0) return; // offline: keep the old list
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await File.WriteAllLinesAsync(temp, ["Title ID\tName", .. names.Select(n => $"{n.Key}\t{n.Value.Replace('\t', ' ')}")]);
        File.Move(temp, path, overwrite: true);
        AppLog.Info($"[Vita] Title names: {names.Count} titles");
    }
}
