using RomManagerShared.Base;
using RomManagerShared.Base.Interfaces;
using RomManagerShared.Interfaces;
using RomManagerShared.Switch.Configuration;
using RomManagerShared.Utils;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace RomManagerShared.Switch.TitleInfoProviders;

public class LongToStringConverter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt64(out long versionNumber))
            {
                return versionNumber;
            }
        }
        else if (reader.TokenType == JsonTokenType.String)
        {
            string? versionString = reader.GetString();
            if (versionString != null && long.TryParse(versionString, NumberStyles.Integer, CultureInfo.InvariantCulture, out long version))
            {
                return version;
            }
        }
        return null;
    }

    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        throw new NotImplementedException();
    }
}
public class SwitchJsonRomDTO : IExternalRomFormat<SwitchConsole>
{
    public int Id { get; set; }
    [JsonPropertyName("name")]
    public string? TitleName { get; set; }
    [JsonPropertyName("id")]
    public string? TitleID { get; set; }
    [JsonPropertyName("version")]
    [JsonConverter(typeof(LongToStringConverter))]
    public long? Version { get; set; }
    [JsonPropertyName("region")]
    public string? Region { get; set; }
    [JsonPropertyName("iconUrl")]
    public string? Icon { get; set; }
    [JsonPropertyName("rating")]
    public int? Rating { get; set; }
    [JsonPropertyName("publisher")]
    public string? Publisher { get; set; }
    [JsonPropertyName("ratingContent")]
    public List<string>? RatingContent { get; set; }
    [JsonPropertyName("category")]
    public List<string>? Genres { get; set; }
    [JsonPropertyName("languages")]
    public List<string>? Languages { get; set; }
    [JsonPropertyName("developer")]
    public string? Developer { get; set; }
    [JsonPropertyName("size")]
    public long? Size { get; set; }
    [JsonPropertyName("description")]
    public string? Description { get; set; }
    [JsonPropertyName("isDemo")]
    public bool? IsDemo { get; set; }
    [JsonPropertyName("numberOfPlayers")]
    public int? NumberOfPlayers { get; set; }
    [JsonPropertyName("releaseDate")]
    public int? ReleaseDate { get; set; }
    [JsonPropertyName("bannerUrl")]
    public string? Banner { get; set; }
    [JsonPropertyName("nsuId")]
    public long? NsuID { get; set; }
    [JsonPropertyName("screenshots")]
    public List<string>? Images { get; set; }
}

/// <summary>
/// blawar/titledb region files (<c>US.en.json</c>, …). They are keyed by eShop nsuId, so entries are re-keyed by their
/// <c>"id"</c> (the title ID) when loaded; the first file that lists a title wins.
/// </summary>
public class SwitchJsonTitleInfoProvider : TitleInfoProvider<SwitchConsole>
{
    // Kept alive: the elements in TitlesDatabase point into them (no per-entry copies).
    private readonly List<JsonDocument> _documents = [];

    /// <summary>Title ID (16 hex digits, case-insensitive) → titledb entry.</summary>
    public Dictionary<string, JsonElement>? TitlesDatabase { get; set; }

    public override async Task LoadTitleDatabaseAsync()
    {
        await SwitchDownloads.DownloadGlobalTitleDBFile();
        await SwitchDownloads.DownloadTitleDBFiles();

        Source = SwitchConfiguration.GetTitleDBPath();
        if (TitlesDatabase is not null)
            return;
        var db = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(Source))
        {
            TitlesDatabase = db;
            return; // no TitleDB folder configured
        }
        if (!Directory.Exists(Source))
        {
            try { Directory.CreateDirectory(Source); }
            catch (Exception ex)
            {
                AppLog.Warn($"[SwitchTitleDB] Could not create directory '{Source}': {ex.Message}");
                TitlesDatabase = db;
                return;
            }
        }

        var globalJsonPath = Path.Combine(Source, SwitchConfiguration.GetGlobalTitleDBPath());
        if (File.Exists(globalJsonPath))
            await LoadFileAsync(db, globalJsonPath);
        else
            AppLog.Warn($"[SwitchTitleDB] Global titledb not found at '{globalJsonPath}'. Run 'Check for Updates' to download.");

        foreach (var regionFile in SwitchConfiguration.GetTitleDBRegionFiles() ?? [])
        {
            if (string.IsNullOrEmpty(regionFile)) continue;
            var regionPath = Path.Combine(Source, regionFile);
            if (string.Equals(Path.GetFullPath(regionPath), Path.GetFullPath(globalJsonPath), FileUtils.PathComparison)) continue;
            if (!File.Exists(regionPath)) { AppLog.Warn($"[SwitchTitleDB] Region file not found: {regionPath}"); continue; }
            await LoadFileAsync(db, regionPath);
        }
        TitlesDatabase = db;
    }

    private async Task LoadFileAsync(Dictionary<string, JsonElement> db, string path)
    {
        try
        {
            JsonDocument document;
            await using (var stream = FileUtils.OpenRead(path))
                document = await JsonDocument.ParseAsync(stream);
            _documents.Add(document);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                if (TitleIdOf(entry.Name, entry.Value) is { } id)
                    db.TryAdd(id, entry.Value);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[SwitchTitleDB] Error loading '{path}': {ex.Message}");
        }
    }

    /// <summary>The entry's "id", or the key when it is already a title ID (files keyed by title ID).</summary>
    public static string? TitleIdOf(string key, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String && SwitchUtils.TryParseTitleId(id.GetString(), out _))
            return id.GetString()!.ToUpperInvariant();
        return SwitchUtils.TryParseTitleId(key, out _) ? key.ToUpperInvariant() : null;
    }

    public override Task<Rom> GetTitleInfo(Rom rom)
    {
        // Not loaded yet (Setup skipped or download failed), or nothing to look up.
        if (TitlesDatabase is null || rom.TitleID is not { Length: > 0 } titleId)
            return Task.FromResult(rom);

        var metadataClass = SwitchUtils.GetRomMetadataClass(titleId) ?? rom.GetType();
        UpdateRomIfDifferentType(ref rom, metadataClass);
        try
        {
            if (TitlesDatabase.TryGetValue(titleId, out var titleInfo))
                MapToRom(rom, titleInfo);
            else
                AppLog.Info($"Title ID '{titleId}' not found in db");

            if (IsUpdateOrDLC(metadataClass) && HasNoRealTitle(rom, titleId))
                HandleUpdateOrDLCTitle(rom);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Error getting title info from JSON file: {ex.Message}");
        }
        return Task.FromResult(rom);
    }

    // No title, or only placeholder titles made of the title ID.
    private static bool HasNoRealTitle(Rom rom, string titleId) =>
        rom.Titles is null || rom.Titles.All(x => x.Value.Contains(titleId, StringComparison.OrdinalIgnoreCase));

    private static void UpdateRomIfDifferentType(ref Rom rom, Type metadataClass)
    {
        if (metadataClass != rom.GetType())
        {
            var metadataInstance = (Rom)Activator.CreateInstance(metadataClass)!;
            metadataInstance.MergeFrom(rom);
            rom = metadataInstance;
        }
    }

    private static bool IsUpdateOrDLC(Type metadataClass) =>
        metadataClass == typeof(SwitchUpdate) || metadataClass == typeof(SwitchDLC);

    private void HandleUpdateOrDLCTitle(Rom rom)
    {
        var name = GetRelatedGameName(rom);
        if (rom is SwitchDLC) name += " DLC";
        else if (rom is SwitchUpdate) name += " Update";
        if (rom.Version is not null and not "0")
            name += " " + rom.Version;
        name = name.Trim();

        if (rom.TitleID is { } id) rom.Titles?.RemoveAll(x => x.Value.Contains(id, StringComparison.OrdinalIgnoreCase));
        if (rom.Titles is null || rom.Titles.Count == 0)
            rom.AddTitleName(name);
        else
            rom.Titles[0].Value = name;
    }

    /// <summary>The base game's name (id &amp; ~0x1FFF), read into a scratch rom; also sets the related game ID.</summary>
    private string GetRelatedGameName(Rom rom)
    {
        if (TitlesDatabase is null || SwitchUtils.BaseTitleId(rom.TitleID) is not { } baseId) return string.Empty;
        switch (rom)
        {
            case SwitchUpdate update: update.RelatedGameTitleID = baseId; break;
            case SwitchDLC dlc: dlc.RelatedGameTitleID = baseId; break;
        }
        if (!TitlesDatabase.TryGetValue(baseId, out var titleInfo))
            return string.Empty;

        var game = new SwitchGame { TitleID = baseId };
        MapToRom(game, titleInfo);
        var name = game.Titles?.FirstOrDefault(x => !x.Value.Contains(baseId, StringComparison.OrdinalIgnoreCase))?.Value ?? string.Empty;
        switch (rom)
        {
            case SwitchUpdate update: update.RelatedGameTitleName = name; break;
            case SwitchDLC dlc: dlc.RelatedGameTitleName = name; break;
        }
        return name;
    }

    private static void MapToRom(Rom rom, JsonElement titleInfo)
    {
        if (titleInfo.ValueKind == JsonValueKind.Object && titleInfo.Deserialize<SwitchJsonRomDTO>() is { } romDto)
            CopyNonNullValues(romDto, rom);
    }

    private static void CopyNonNullValues(SwitchJsonRomDTO romDto, Rom rom)
    {
        rom.IsDemo = romDto.IsDemo ?? false;
        if (romDto.TitleName is not null && (rom.Titles is null || !rom.Titles.Any(x => x.Value.Contains(romDto.TitleName))))
        {
            rom.AddTitleName(romDto.TitleName);
            rom.Titles!.RemoveAll(x => (rom.TitleID is { } id && x.Value.Contains(id)) || (romDto.TitleID is { } dtoId && x.Value.Contains(dtoId)));
        }

        if (romDto.Description is not null)
            rom.AddDescription(romDto.Description);
        if (string.IsNullOrEmpty(rom.TitleID))
            rom.TitleID = romDto.TitleID ?? rom.TitleID;
        // The DB's version is the latest on the eShop, not the file's: the parser's version stays.
        if (romDto.Region is not null)
            rom.AddRegion(romDto.Region);
        rom.Icon = romDto.Icon ?? rom.Icon;

        var rating = new Rating();
        if (romDto.RatingContent is { Count: > 0 })
            rating.AddContent(romDto.RatingContent);
        if (romDto.Rating is not null)
            rating.Age = (int)romDto.Rating;
        rom.AddRating(rating);
        rom.Publisher = romDto.Publisher ?? rom.Publisher;
        rom.Developer = romDto.Developer ?? rom.Developer;
        rom.Size ??= romDto.Size; // the parser's size is the file's; the DB's is the eShop download
        if (romDto.Languages is not null)
        {
            foreach (var language in romDto.Languages)
                rom.AddLanguage(LanguageUtils.ConvertToLanguage(language));
        }
        rom.NumberOfPlayers = romDto.NumberOfPlayers ?? rom.NumberOfPlayers;
        if (romDto.ReleaseDate is { } releaseDate
            && DateOnly.TryParseExact(releaseDate.ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            rom.ReleaseDate = date;
        rom.Banner = romDto.Banner ?? rom.Banner;
        rom.Images = romDto.Images ?? rom.Images;
    }
}
