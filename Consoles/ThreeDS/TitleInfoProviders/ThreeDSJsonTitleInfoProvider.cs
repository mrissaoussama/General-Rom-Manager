using System.Globalization;
using System.Text.Json;
using RomManagerShared.Base;
using RomManagerShared.Base.Interfaces;
using RomManagerShared.Interfaces;
using RomManagerShared.ThreeDS.Configuration;
using RomManagerShared.Utils;
namespace RomManagerShared.ThreeDS.TitleInfoProviders;

/// <summary>3dsdb-style region lists (arrays of {TitleID, Name, Version, Product Code, Publisher, Size, UID}).</summary>
public class ThreeDSJsonTitleInfoProvider : TitleInfoProvider<ThreeDSConsole>
{
    public Dictionary<string, JsonElement>? TitlesJson { get; set; }

    public ThreeDSJsonTitleInfoProvider()
    {
        Source = ThreeDSConfiguration.GetTitleDBPath();
    }

    public override async Task LoadTitleDatabaseAsync()
    {
        if (TitlesJson is not null || string.IsNullOrEmpty(Source))
            return;
        var regionfiles = ThreeDSConfiguration.GetTitleDBRegionFilenames();
        if (regionfiles is null || regionfiles.Length == 0)
        {
            AppLog.Warn("3ds Region files unavailable");
            return;
        }
        // Source is the folder of the region files.
        if (regionfiles.Any(f => !File.Exists(Path.Combine(Source, f))))
        {
            try { await ThreeDSDownloads.DownloadRegionFiles(); }
            catch (Exception ex) { AppLog.Warn($"3DS title DB download failed: {ex.Message}"); }
        }

        var titles = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var regionFile in regionfiles)
        {
            string regionFilePath = Path.Combine(Source, regionFile);
            if (!File.Exists(regionFilePath))
            {
                AppLog.Warn($"3DS title DB file missing: '{regionFilePath}'");
                continue;
            }
            try
            {
                List<JsonElement>? regionTitles;
                await using (var stream = FileUtils.OpenRead(regionFilePath))
                    regionTitles = await JsonSerializer.DeserializeAsync<List<JsonElement>>(stream);
                foreach (var title in regionTitles ?? [])
                {
                    if (String(title, "TitleID") is { Length: > 0 } titleId)
                        titles[titleId] = title;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Error reading 3DS title DB '{regionFilePath}': {ex.Message}");
            }
        }
        TitlesJson = titles;
    }

    public override Task<Rom> GetTitleInfo(Rom rom)
    {
        if (rom.TitleID is not null && TitlesJson is not null && TitlesJson.TryGetValue(rom.TitleID, out var titleInfoElement))
        {
            ThreeDSJsonDTO titleInfoDto = JsonElementToDto(titleInfoElement);
            if (titleInfoDto.Name is not null) rom.AddTitleName(titleInfoDto.Name);
            bool noVersion = string.IsNullOrEmpty(rom.Version) || rom.Version == "0"
                || !int.TryParse(rom.Version, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) || version < 0;
            if (noVersion && titleInfoDto.Version is not null)
                rom.Version = titleInfoDto.Version;
            // The file's own values win: the DB lists the eShop size, and blank fields must not clear what the header gave.
            if (string.IsNullOrWhiteSpace(rom.Publisher)) rom.Publisher = titleInfoDto.Publisher;
            if (string.IsNullOrWhiteSpace(rom.ProductCode)) rom.ProductCode = titleInfoDto.ProductCode;
            if (rom.Size is not > 0 && titleInfoDto.Size > 0) rom.Size = titleInfoDto.Size;
        }

        // Encrypted cartridge dumps have no readable icon: show GameTDB's box art (downloaded when first shown).
        if (rom is Game && string.IsNullOrWhiteSpace(rom.Icon) && string.IsNullOrWhiteSpace(rom.Thumbnail))
            rom.Thumbnail = ThreeDSUtils.GameTdbCoverUrl(rom.ProductCode);

        return Task.FromResult(rom);
    }

    private static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static ThreeDSJsonDTO JsonElementToDto(JsonElement titleInfoElement)
    {
        return new ThreeDSJsonDTO
        {
            Name = String(titleInfoElement, "Name"),
            UID = String(titleInfoElement, "UID"),
            TitleID = String(titleInfoElement, "TitleID"),
            Version = String(titleInfoElement, "Version") is { } v ? ThreeDSJsonDTO.NormalizeVersion(v) : null,
            ProductCode = String(titleInfoElement, "Product Code"),
            Publisher = String(titleInfoElement, "Publisher"),
            Size = ThreeDSJsonDTO.ParseSize(String(titleInfoElement, "Size") ?? ""),
        };
    }

    public string GetRelatedGameRomName(string titleID)
    {
        titleID = titleID.Replace("0004008C", "00040000", StringComparison.OrdinalIgnoreCase);
        if (TitlesJson is not null && TitlesJson.TryGetValue(titleID, out var titleInfoElement))
            return String(titleInfoElement, "Name") ?? "";
        return "";
    }
}
public class ThreeDSJsonDTO : IExternalRomFormat<ThreeDSConsole>
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? UID { get; set; }
    public string? TitleID { get; set; }
    public string? Version { get; set; }
    public long Size { get; set; }
    public string? ProductCode { get; set; }
    public string? Publisher { get; set; }
    public static string NormalizeVersion(string version)
    {
        return string.Equals(version, "N/A", StringComparison.OrdinalIgnoreCase) ? "0" : version;
    }
    public static long ParseSize(string size)
    {
        if (string.Equals(size, "0B [N/A]", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        string sizeInBytes = size.Split(' ')[0];
        return long.TryParse(sizeInBytes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sizeValue) ? sizeValue : 0;
    }
}
