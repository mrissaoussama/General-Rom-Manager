using HtmlAgilityPack;
using RomManagerShared.Base;
using RomManagerShared.Base.Interfaces;
using RomManagerShared.Configuration;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
namespace RomManagerShared.WiiU;
public class WiiUWikiBrewTitleDTO : IExternalRomFormat<WiiUConsole>
{
    public int Id { get; set; }
    public string? TitleID { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public string? Versions { get; set; }
    public string? Region { get; set; }
    public string? CompanyCode { get; set; }
    public string? ProductCode { get; set; }
    public string? TitleType { get; set; }
    public static Rom ToRom(Rom rom, WiiUWikiBrewTitleDTO title)
    {
        if (title.Region == "JPN")
            rom.AddRegion(RomManagerShared.Base.Region.Japan);
        if (title.Region == "EUR")
            rom.AddRegion(Base.Region.Europe);
        if (title.Region == "USA")
            rom.AddRegion(Base.Region.USA);
        // DB name goes first so it replaces file-name placeholders in the UI.
        // A row with no description has its title ID as one ("00050000-10143500"): not a name.
        if (!string.IsNullOrWhiteSpace(title.Description)
            && !string.Equals(title.Description.Replace("-", "", StringComparison.Ordinal), title.TitleID, StringComparison.OrdinalIgnoreCase))
            rom.Titles = [new RomTitle { Value = title.Description }, .. (rom.Titles ?? []).Where(t => t.Value != title.Description)];
        if (string.IsNullOrEmpty(rom.ProductCode))
            rom.ProductCode = title.ProductCode;
        if (title.TitleID is not null && rom.TitleID is null)
            rom.TitleID = title.TitleID;
        return rom;
    }
}
public class TableData
{
    public List<string> ColumnNames { get; set; } = [];
    public List<List<string>> Rows { get; set; } = [];
}

/// <summary>
/// The WiiUBrew title database page, parsed into <see cref="WiiUWikiBrewTitleDTO"/>s. The HTML is cached under
/// <c>Cache/WiiU</c> for 7 days; a stale copy is used when the download fails (offline). Loaded once per process.
/// </summary>
public static class WiiUWikiBrewScraper
{
    public const string Url = "https://wiiubrew.org/wiki/Title_database";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static volatile Index? _index;

    private sealed record Index(List<WiiUWikiBrewTitleDTO> Titles, Dictionary<string, WiiUWikiBrewTitleDTO> ById);

    /// <summary>The parsed titles (empty until loaded).</summary>
    public static IReadOnlyList<WiiUWikiBrewTitleDTO> Titles => _index?.Titles ?? [];

    public static string CacheFile => Path.Combine(RomManagerConfiguration.GetCachePath(), "WiiU", "wiiubrew-title-database.html");

    public static async Task EnsureLoadedAsync()
    {
        if (_index is not null) return;
        await Gate.WaitAsync();
        try
        {
            if (_index is not null) return;
            var html = await LoadHtmlAsync();
            _index = Build(string.IsNullOrEmpty(html) ? [] : Parse(html));
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Kept for callers of the old API: loads (once) and returns the titles.</summary>
    public static async Task<List<WiiUWikiBrewTitleDTO>> ScrapeTitles()
    {
        await EnsureLoadedAsync();
        return [.. Titles];
    }

    public static WiiUWikiBrewTitleDTO? Find(string? titleId, string? productCode)
    {
        var index = _index;
        if (index is null) return null;
        if (titleId is not null && index.ById.TryGetValue(titleId, out var byId))
            return byId;
        if (string.IsNullOrEmpty(productCode)) return null;
        return index.Titles.FirstOrDefault(x => x.ProductCode != null && productCode.Contains(x.ProductCode, StringComparison.OrdinalIgnoreCase));
    }

    private static Index Build(List<WiiUWikiBrewTitleDTO> titles)
    {
        var byId = new Dictionary<string, WiiUWikiBrewTitleDTO>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in titles)
            if (!string.IsNullOrEmpty(title.TitleID))
                byId.TryAdd(title.TitleID, title);
        return new Index(titles, byId);
    }

    private static async Task<string?> LoadHtmlAsync()
    {
        string cache;
        try { cache = CacheFile; }
        catch (Exception ex)
        {
            AppLog.Warn($"[WiiU] No cache folder: {ex.Message}");
            return await FileDownloader.DownloadHtmlContent(Url);
        }

        var info = new FileInfo(cache);
        if (info.Exists && DateTime.UtcNow - info.LastWriteTimeUtc < CacheTtl)
            return await ReadCacheAsync(cache);

        var html = await FileDownloader.DownloadHtmlContent(Url);
        if (!string.IsNullOrEmpty(html))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                var temp = cache + ".tmp";
                await File.WriteAllTextAsync(temp, html);
                File.Move(temp, cache, overwrite: true);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[WiiU] Could not cache the WiiUBrew title database: {ex.Message}");
            }
            return html;
        }
        if (info.Exists)
        {
            AppLog.Warn("[WiiU] WiiUBrew unreachable; using the cached title database.");
            return await ReadCacheAsync(cache);
        }
        AppLog.Warn("[WiiU] Failed to retrieve HTML content from WiiUBrew.");
        return null;
    }

    private static async Task<string?> ReadCacheAsync(string path)
    {
        try { return await File.ReadAllTextAsync(path); }
        catch (Exception ex)
        {
            AppLog.Warn($"[WiiU] Could not read '{path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>Parses the title tables of the page.</summary>
    public static List<WiiUWikiBrewTitleDTO> Parse(string htmlContent)
    {
        List<WiiUWikiBrewTitleDTO> titles = [];
        HtmlDocument doc = new();
        doc.LoadHtml(htmlContent);
        var tables = doc.DocumentNode.SelectNodes("//table");
        if (tables is null) return titles;
        foreach (var table in tables)
            titles.AddRange(ProcessTableData(ExtractTableData(table)));
        return titles;
    }

    private static List<TableData> ExtractTableData(HtmlNode table)
    {
        List<TableData> tablesData = [];
        var rows = table.SelectNodes(".//tr");
        if (rows is null || rows.Count == 0) return tablesData;

        List<string> columnNames = [];
        if (rows.First().SelectNodes(".//th") is { } headerCells)
            foreach (var cell in headerCells)
                columnNames.Add(HtmlEntity.DeEntitize(cell.InnerText).Trim());

        List<List<string>> rowDataList = [];
        foreach (var row in rows.Skip(1))
        {
            List<string> rowData = [];
            if (row.SelectNodes(".//td") is { } cells)
                foreach (var cell in cells)
                    rowData.Add(HtmlEntity.DeEntitize(cell.InnerText).Trim());
            rowDataList.Add(rowData);
        }
        tablesData.Add(new TableData { ColumnNames = columnNames, Rows = rowDataList });
        return tablesData;
    }

    private static string TitleTypeOf(string titleId)
    {
        if (titleId.StartsWith("000700", StringComparison.OrdinalIgnoreCase)) return "Virtual Wii titles";
        if (titleId.Length < 8) return "Unknown";
        return titleId[..8].ToUpperInvariant() switch
        {
            "00050010" => "System Application Titles",
            "0005001B" => "System Data Archive Titles",
            "00050030" => "System Applet Titles",
            "00050000" => "eShop and disc titles",
            "0005000C" => "eShop title DLC",
            "0005000E" => "eShop title updates",
            "00050002" => "Kiosk Interactive Demo and eShop Demo",
            "00000007" => "Virtual Wii titles",
            _ => "Unknown",
        };
    }

    private static List<WiiUWikiBrewTitleDTO> ProcessTableData(List<TableData> tablesData)
    {
        List<WiiUWikiBrewTitleDTO> titles = [];
        foreach (var tableData in tablesData)
        {
            List<string> columnNames = tableData.ColumnNames;
            foreach (var rowData in tableData.Rows)
            {
                WiiUWikiBrewTitleDTO title = new();
                for (int i = 0; i < Math.Min(columnNames.Count, rowData.Count); i++)
                {
                    string columnName = columnNames[i];
                    string cellValue = rowData[i];

                    if (columnName.Contains("Title ID", StringComparison.OrdinalIgnoreCase))
                    {
                        title.TitleID = cellValue.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
                        title.Description = cellValue;
                        title.TitleType = TitleTypeOf(title.TitleID);
                    }
                    if (columnName.Contains("Description", StringComparison.Ordinal))
                        title.Description = cellValue.Replace("\n", " ", StringComparison.Ordinal);
                    if (columnName.Contains("Notes", StringComparison.Ordinal))
                        title.Notes = cellValue;
                    if (columnName.Contains("Versions", StringComparison.Ordinal))
                        title.Versions = cellValue;
                    if (columnName.Contains("Region", StringComparison.Ordinal))
                        title.Region = cellValue;
                    if (columnName.Contains("Company Code", StringComparison.Ordinal))
                        title.CompanyCode = cellValue;
                    if (columnName.Contains("Product Code", StringComparison.Ordinal))
                        title.ProductCode = cellValue.Length < 7 ? null : cellValue;
                }
                if (title.TitleID is not null || title.ProductCode is not null)
                    titles.Add(title);
            }
        }
        return titles;
    }
}
