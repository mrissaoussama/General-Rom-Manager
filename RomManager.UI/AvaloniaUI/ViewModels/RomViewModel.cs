namespace AvaloniaUI.ViewModels;

/// <summary>
/// One row of a console page. The strings the grid, filters and search read are computed once (the rom does not
/// change under a row: an operation that changes it replaces the row); the property list is built on first use.
/// </summary>
public partial class RomViewModel : ViewModelBase
{
    private readonly Rom _rom;

    /// <summary>Exposes the underlying domain model for backend operations.</summary>
    public Rom RomSource => _rom;

    public string TitleID { get; private set; } = "";
    public string Title { get; private set; } = "";
    /// <summary>False when the rom has no title at all (<see cref="Title"/> then shows "Unknown").</summary>
    public bool HasTitle { get; private set; }
    public string Region { get; private set; } = "";
    /// <summary>The regions one by one (<see cref="Region"/> joins them), for the region filter.</summary>
    public IReadOnlyList<string> RegionNames { get; private set; } = [];
    public string Version { get; private set; } = "";
    public string RomType { get; private set; } = "";
    public string Path { get; private set; } = "";
    /// <summary>File extension in upper case without the dot (e.g. "NSP"), or "" when there is none.</summary>
    public string Format { get; private set; } = "";
    /// <summary>Known languages from the rom and its titles; "Unknown" is left out.</summary>
    public IReadOnlyList<string> LanguageNames { get; private set; } = [];
    /// <summary>Title, title ID, path and type in lower case (invariant), for the search box.</summary>
    public string SearchKey { get; private set; } = "";

    // Typed values for sorting the Size / Release date / Version columns (their text does not sort).
    public long SizeBytes => _rom.Size ?? 0;
    public DateOnly ReleaseDateValue => _rom.ReleaseDate ?? DateOnly.MinValue;
    public VersionKey VersionSortKey { get; private set; }

    /// <summary>Group header text when the list is grouped by game (set by the console page that owns the row).</summary>
    public string GroupKey { get; set; } = "";
    /// <summary>Owning console name (shown in the all-consoles view).</summary>
    public string Console { get; init; } = "";

    public RomViewModel(Rom rom)
    {
        _rom = rom;
        Refresh();
    }

    /// <summary>Re-reads the rom's values (after something changed it in place).</summary>
    public void Refresh()
    {
        TitleID = _rom.TitleID ?? string.Empty;
        var title = _rom.Titles?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Value))?.Value;
        HasTitle = title is not null;
        Title = title ?? Strings.Rom_Unknown;
        RegionNames = _rom.Regions?.Any() == true ? [.. _rom.Regions.Select(r => r.ToString()).Distinct()] : [Strings.Rom_Unknown];
        Region = string.Join(", ", RegionNames);
        Version = _rom.Version ?? Strings.Rom_NotAvailable;
        VersionSortKey = VersionKey.Parse(_rom.Version);
        RomType = DetermineRomType();
        Path = _rom.Path ?? string.Empty;
        Format = System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
        LanguageNames = (_rom.Languages ?? [])
            .Concat(_rom.Titles?.Select(t => t.Language) ?? [])
            .Where(l => l != Language.Unknown).Distinct().Select(l => l.ToString()).ToList();
        SearchKey = string.Join('\n', Title, TitleID, Path, RomType).ToLowerInvariant();
        _properties = null;
        _propertiesDictionaryCache = null;
        OnPropertyChanged(string.Empty);
    }

    // ── Cover (cards view) ────────────────────────────────────────────────

    /// <summary>Shared cache for card covers; set at startup.</summary>
    public static ImageCache? CoverCache { get; set; }
    // At most a few covers decode at once, so scrolling a large library does not flood the thread pool.
    private static readonly SemaphoreSlim CoverLoads = new(4, 4);
    private Avalonia.Media.Imaging.Bitmap? _cover;
    private bool _coverRequested;
    // Cancelled by ReleaseCover so a load for a card that scrolled away stops (or is discarded).
    private CancellationTokenSource? _coverCts;

    /// <summary>Card cover, loaded on first access (i.e. when the card is realized).</summary>
    public Avalonia.Media.Imaging.Bitmap? Cover
    {
        get
        {
            if (!_coverRequested)
            {
                _coverRequested = true;
                _coverCts = new CancellationTokenSource();
                _ = LoadCoverAsync(_coverCts.Token);
            }
            return _cover;
        }
    }

    public string Initials => string.Concat(Title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Where(w => char.IsLetterOrDigit(w[0])).Take(2).Select(w => char.ToUpperInvariant(w[0])));

    /// <summary>Frees the decoded cover when its card is recycled; it reloads if the card is realized again.</summary>
    public void ReleaseCover()
    {
        _coverCts?.Cancel();
        _coverCts?.Dispose();
        _coverCts = null;
        _coverRequested = false;
        if (_cover is not { } old) return;
        _cover = null;
        OnPropertyChanged(nameof(Cover));
        old.Dispose();
    }

    private async Task LoadCoverAsync(CancellationToken ct)
    {
        var source = new[] { _rom.Icon, _rom.Thumbnail, _rom.Banner, _rom.Images?.FirstOrDefault() }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        if (source is null || CoverCache is null) return;
        try
        {
            await CoverLoads.WaitAsync(ct);
            Avalonia.Media.Imaging.Bitmap bitmap;
            try
            {
                var path = await CoverCache.GetAsync(source);
                if (path is null || ct.IsCancellationRequested) return;
                bitmap = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    using var fs = FileUtils.OpenRead(path);
                    return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(fs, 160);
                }, ct);
            }
            finally { CoverLoads.Release(); }
            if (ct.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }
            _cover = bitmap;
            OnPropertyChanged(nameof(Cover));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLog.Warn($"[Image] {source}: {ex.Message}"); }
    }

    // ── Properties (details pane, dictionary columns) ─────────────────────

    // Public, non-indexed properties of each rom type that are not on Rom itself nor links to other roms.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> DerivedProperties = new();
    private static readonly HashSet<string> BaseRomProperties = typeof(Rom).GetProperties().Select(p => p.Name).ToHashSet();

    private static PropertyInfo[] DerivedPropertiesOf(Type type) => DerivedProperties.GetOrAdd(type, t => [.. t.GetProperties()
        .Where(p => !BaseRomProperties.Contains(p.Name) && p.GetMethod?.IsPublic == true && p.GetIndexParameters().Length == 0
            && !typeof(Rom).IsAssignableFrom(p.PropertyType)
            && !typeof(IEnumerable<Rom>).IsAssignableFrom(p.PropertyType))]);

    private List<KeyValuePair<string, string>>? _properties;

    /// <summary>Every property of the rom as (key, text), built on first use.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Properties => _properties ??= BuildProperties();

    public string GetPropertyValue(string key) => PropertiesDictionary.GetValueOrDefault(key) ?? string.Empty;

    // Helper property to allow dynamic binding by key — cached lazily.
    private Dictionary<string, string>? _propertiesDictionaryCache;
    public Dictionary<string, string> PropertiesDictionary
        => _propertiesDictionaryCache ??= BuildPropertiesDictionary();

    private static readonly string[] StandardKeys = ["TitleID", "Title", "RomType", "Region", "Version",
        "FileName", "Publisher", "Developer", "Languages", "Genres", "Size", "Release Date", "Product Code", "Players",
        "Description", "Alt Titles", "Min Firmware", "Rating", "Hashes", "IsDemo", "File Path"];

    private Dictionary<string, string> BuildPropertiesDictionary()
    {
        var dict = new Dictionary<string, string>();
        foreach (var (key, value) in Properties) dict.TryAdd(key, value);
        // Ensure all standard + extended properties always exist (prevents binding errors)
        foreach (var prop in StandardKeys) dict.TryAdd(prop, string.Empty);
        return dict;
    }

    private List<KeyValuePair<string, string>> BuildProperties()
    {
        var list = new List<KeyValuePair<string, string>>();
        void Add(string key, string? value) => list.Add(new(key, value ?? string.Empty));

        Add("TitleID", TitleID);
        Add("Title", Title);
        Add("Type", RomType);
        Add("Region", Region);
        Add("Version", Version);
        Add("File Path", Path);
        Add("FileName", string.IsNullOrEmpty(Path) ? "" : System.IO.Path.GetFileName(Path));
        if (_rom.Size.HasValue)
            Add("Size", FileUtils.FormatFileSize(_rom.Size.Value));
        if (_rom.ReleaseDate.HasValue)
            Add("Release Date", _rom.ReleaseDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        Add("Publisher", _rom.Publisher);
        Add("Developer", _rom.Developer);
        if (_rom.Languages?.Any() == true)
            Add("Languages", string.Join(", ", _rom.Languages));
        if (_rom.Genres?.Any() == true)
            Add("Genres", string.Join(", ", _rom.Genres));
        if (_rom.NumberOfPlayers > 0)
            Add("Players", _rom.NumberOfPlayers.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(_rom.ProductCode))
            Add("Product Code", _rom.ProductCode);
        if (!string.IsNullOrEmpty(_rom.MinimumFirmware))
            Add("Min Firmware", _rom.MinimumFirmware);
        if (_rom.Descriptions?.Any() == true)
            Add("Description", _rom.Descriptions.FirstOrDefault()?.Value);
        // Alt Titles (all titles except the primary one)
        if (_rom.Titles?.Count > 1)
            Add("Alt Titles", string.Join("; ", _rom.Titles.Skip(1)
                .Where(t => !string.IsNullOrWhiteSpace(t.Value))
                .Select(t => $"{t.Value} [{t.Language}]")));
        if (_rom.Ratings?.FirstOrDefault() is { } rating)
            Add("Rating", $"{rating.Name} {rating.Age}+");
        if (_rom.Hashes?.Any() == true)
            Add("Hashes", string.Join("; ", _rom.Hashes.Select(h => $"{h.Type}: {h.Value}")));
        if (_rom.IsDemo)
            Add("IsDemo", Strings.Common_Yes);

        // Console-specific properties of the runtime type (links to other roms are sections of the details).
        var added = list.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in DerivedPropertiesOf(_rom.GetType()))
        {
            if (!added.Add(prop.Name)) continue;
            object? raw;
            try { raw = prop.GetValue(_rom); }
            catch (Exception ex)
            {
                AppLog.Warn($"[Rom] {prop.Name} of {Path}: {ex.Message}");
                continue;
            }
            Add(prop.Name, raw switch
            {
                null => Strings.Rom_NotAvailable,
                string text => text,
                System.Collections.IEnumerable items => string.Join(", ", items.Cast<object>()),
                var other => other.ToString() ?? Strings.Rom_NotAvailable,
            });
        }
        return list;
    }

    private string DetermineRomType() => _rom switch
    {
        Game => "Game",
        Update => "Update",
        DLC => "DLC",
        Homebrew => "Homebrew",
        _ => "Unknown",
    };
}
