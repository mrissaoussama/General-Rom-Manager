using System.IO.Compression;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;
using RomManagerShared.Wii.Configuration;
using System.Globalization;
using System.Xml;
namespace RomManagerShared.Wii.TitleInfoProviders;

public class WiiGameTDBXmlRomDTO
{
    public int Id { get; set; }
    public string TitleID { get; set; } = "";
    public string Region { get; set; } = "";
    public string Languages { get; set; } = "";
    public string Developer { get; set; } = "";
    public string Publisher { get; set; } = "";
    public int? ReleaseDate { get; set; }
    public int Players { get; set; } // Players attribute for input
    public string Version { get; set; } = ""; // Version attribute for rom
    public long? Size { get; set; } // Size attribute for rom
    public string? Title { get; internal set; }
    public string? Synopsis { get; internal set; }
}
public class WiiGameTDBInfoProvider : ITitleInfoProvider<WiiConsole>
{
    public string Source { get; set; } = "";
    public List<WiiGameTDBXmlRomDTO> TitleList { get; private set; } = [];
    private Dictionary<string, WiiGameTDBXmlRomDTO> _byId = new(StringComparer.OrdinalIgnoreCase);

    public async Task LoadTitleDatabaseAsync()
    {
        Source = WiiConfiguration.GetGameTDBPath();
        try
        {
            if (!File.Exists(Source))
                await DownloadAsync(WiiConfiguration.GetGameTDBUrl(), Source);
            List<WiiGameTDBXmlRomDTO> titles = [];
            var byId = new Dictionary<string, WiiGameTDBXmlRomDTO>(StringComparer.OrdinalIgnoreCase);
            XmlDocument xmlDoc = new();
            xmlDoc.Load(Source);
            if (xmlDoc.SelectNodes("//game") is { } gameNodes)
            {
                foreach (XmlNode gameNode in gameNodes)
                {
                    var romDto = DeserializeGameElement(gameNode);
                    titles.Add(romDto);
                    if (romDto.TitleID.Length > 0) byId.TryAdd(romDto.TitleID, romDto);
                }
            }
            TitleList = titles;
            _byId = byId;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Error loading Wii XML title database: {ex.Message}");
        }
    }
    /// <summary>Downloads GameTDB's database to <paramref name="target"/>; a zip download is unpacked (its XML file).</summary>
    private static async Task DownloadAsync(string url, string target)
    {
        if (!url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await FileDownloader.StartFileDownload(url, target);
            return;
        }
        var zip = target + ".zip";
        await FileDownloader.StartFileDownload(url, zip);
        try
        {
            using var archive = ZipFile.OpenRead(zip);
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"{url} holds no XML file");
            entry.ExtractToFile(target, overwrite: true);
        }
        finally { File.Delete(zip); }
    }

    public Task<Rom> GetTitleInfo(Rom rom)
    {
        try
        {
            if (rom.TitleID is { Length: > 0 } id && _byId.TryGetValue(id, out var romDto))
                rom = MapToIRom(romDto, rom);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Error getting title info from Wii XML file: {ex.Message}");
        }
        return Task.FromResult(rom);
    }

    private static WiiGameTDBXmlRomDTO DeserializeGameElement(XmlNode gameNode)
    {
        var romDto = new WiiGameTDBXmlRomDTO();
        foreach (XmlNode propertyNode in gameNode.ChildNodes)
        {
            switch (propertyNode.Name)
            {
                case "id":
                    romDto.TitleID = propertyNode.InnerText;
                    break;
                case "region":
                    romDto.Region = propertyNode.InnerText;
                    break;
                case "languages":
                    romDto.Languages = propertyNode.InnerText;
                    break;
                case "locale":
                    XmlNode? enLocaleNode = gameNode.SelectSingleNode("locale[@lang='EN']");
                    //look for english title, if it doesn't exist use the first locale
                    enLocaleNode ??= gameNode.SelectSingleNode("locale");
                    if (enLocaleNode != null)
                    {
                        romDto.Title = enLocaleNode.SelectSingleNode("title")?.InnerText;
                        romDto.Synopsis = enLocaleNode.SelectSingleNode("synopsis")?.InnerText;
                    }
                    break;
                case "developer":
                    romDto.Developer = propertyNode.InnerText;
                    break;
                case "publisher":
                    romDto.Publisher = propertyNode.InnerText;
                    break;
                case "date":
                    if (Int(propertyNode.Attributes?["year"]?.Value) is { } year
                        && Int(propertyNode.Attributes?["month"]?.Value) is { } month
                        && Int(propertyNode.Attributes?["day"]?.Value) is { } day)
                        romDto.ReleaseDate = (year * 10000) + (month * 100) + day;
                    break;
                case "input":
                    if (Int(propertyNode.Attributes?["players"]?.Value) is { } players)
                        romDto.Players = players;
                    break;
                case "rom":
                    if (propertyNode.Attributes?["version"]?.Value is { } version)
                        romDto.Version = version;
                    if (long.TryParse(propertyNode.Attributes?["size"]?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
                        romDto.Size = size;
                    break;
            }
        }
        return romDto;
    }

    private static int? Int(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static Rom MapToIRom(WiiGameTDBXmlRomDTO romDto, Rom rom)
    {
        // The disc's own ID, version and size stay; GameTDB fills names and descriptive fields.
        if (romDto.Title is not null) rom.AddTitleName(romDto.Title);
        if (string.IsNullOrEmpty(rom.Version) && !string.IsNullOrEmpty(romDto.Version)) rom.Version = romDto.Version;
        if (RegionOf(romDto.Region) is { } region) rom.AddRegion(region);
        if (!string.IsNullOrEmpty(romDto.Publisher)) rom.Publisher = romDto.Publisher;
        foreach (var language in LanguagesOf(romDto.Languages)) rom.AddLanguage(language);
        if (!string.IsNullOrEmpty(romDto.Developer)) rom.Developer = romDto.Developer;
        rom.Size ??= romDto.Size;
        if (romDto.Synopsis is not null) rom.AddDescription(romDto.Synopsis);
        if (romDto.Players > 0) rom.NumberOfPlayers = romDto.Players;
        if (romDto.ReleaseDate is { } releaseDate
            && DateOnly.TryParseExact(releaseDate.ToString("D8", CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            rom.ReleaseDate = date;
        return rom;
    }

    /// <summary>GameTDB region: NTSC-U, NTSC-J, NTSC-K, NTSC-T, PAL, ALL.</summary>
    public static Region? RegionOf(string? region) => region?.Trim().ToUpperInvariant() switch
    {
        "NTSC-U" => Region.USA,
        "NTSC-J" => Region.Japan,
        "NTSC-K" => Region.Korea,
        "NTSC-T" => Region.Taiwan,
        "PAL" => Region.Europe,
        "ALL" => Region.World,
        _ => null,
    };

    /// <summary>GameTDB languages: "EN,FR,DE".</summary>
    public static IEnumerable<Language> LanguagesOf(string? languages)
    {
        foreach (var code in (languages ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var language = code.ToUpperInvariant() switch
            {
                "EN" => Language.English,
                "JA" => Language.Japanese,
                "FR" => Language.French,
                "DE" => Language.German,
                "ES" => Language.Spanish,
                "IT" => Language.Italian,
                "NL" => Language.Dutch,
                "PT" => Language.Portuguese,
                "SE" or "SV" => Language.Swedish,
                "DK" or "DA" => Language.Danish,
                "NO" => Language.Norwegian,
                "RU" => Language.Russian,
                "KO" => Language.Korean,
                "ZHTW" => Language.TraditionalChinese,
                "ZHCN" => Language.SimplifiedChinese,
                "ZH" => Language.Chinese,
                _ => Language.Unknown,
            };
            if (language != Language.Unknown) yield return language;
        }
    }
}
