using System.Collections.Specialized;
using System.Globalization;
using Avalonia.Collections;


namespace AvaloniaUI.ViewModels;

/// <summary>
/// Console-independent page state: rom list, filtering, grouping and selection. Rom commands are in
/// ConsoleViewModelBase.Commands.cs, save data in ConsoleViewModelBase.Saves.cs; scanning is in the subclasses.
/// </summary>
public abstract partial class ConsoleViewModelBase : ViewModelBase, IConsoleViewModel, IDisposable
{
    private readonly ImageCache? _images;
    private readonly RomCollection _rows = [];

    /// <summary>Every row of the page. Bulk changes raise one Reset (see <see cref="RomCollection"/>).</summary>
    public ObservableCollection<RomViewModel> Roms => _rows;
    /// <summary>The filtered, sorted and grouped rows; one instance for the page's lifetime, so sort and grouping survive rescans.</summary>
    public DataGridCollectionView RomsView { get; }

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusMessage = Strings.Main_Ready;
    [ObservableProperty] private RomViewModel? _selectedRom;
    [ObservableProperty] private RomDetailsViewModel? _details;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isGrouped;
    [ObservableProperty] private string? _requirementsWarning;
    [ObservableProperty] private bool _isCardView;
    /// <summary>Why the last load failed (shown instead of the empty state); null when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadError), nameof(ShowEmptyState), nameof(ShowLoadError))]
    private string? _loadError;
    /// <summary>Files from the last scan that matched an extension but parsed to nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnrecognizedText))]
    private IReadOnlyList<UnrecognizedFile> _unrecognized = [];

    public string? UnrecognizedText => Unrecognized.Count == 0 ? null : string.Format(Strings.Console_FileSNotRecognised, Unrecognized.Count);

    /// <summary>Configured ROM folders that could not be reached at the last scan; their roms come from the cache.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OfflineText), nameof(HasOfflineFolders))]
    private IReadOnlyList<string> _offlineFolders = [];

    public bool HasOfflineFolders => OfflineFolders.Count > 0;

    public string? OfflineText => OfflineFolders.Count switch
    {
        0 => null,
        1 => string.Format(Strings.Console_FolderNotReachableItsRomsAreShownFromTheLastScan, OfflineFolders[0]),
        _ => string.Format(Strings.Console_FoldersNotReachableTheirRomsAreShownFromTheLastS, OfflineFolders.Count, string.Join(", ", OfflineFolders)),
    };

    /// <summary>When the last scan of this console finished (this session).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastScanText))]
    private DateTime? _lastScanned;

    public string LastScanText => LastScanned is not { } t ? Strings.Console_NotScannedYet
        : t.Date == DateTime.Today ? string.Format(Strings.Console_ScannedAt, t) : string.Format(Strings.Console_Scanned, t);

    /// <summary>Files sharing title ID, type and version with another file.</summary>
    public int DuplicateCount => _duplicates.Count;
    public bool HasDuplicates => _duplicates.Count > 0;

    /// <summary>True for consoles whose manager can report missing updates (shows the "Missing updates" button).</summary>
    [ObservableProperty] private bool _canCheckUpdates;

    /// <summary>True for consoles whose manager can list missing DLC (shows the "Missing DLC" button).</summary>
    [ObservableProperty] private bool _canCheckDlc;

    /// <summary>Stable console id (settings keys, plugin matching).</summary>
    public string ConsoleName { get; }
    /// <summary>Name shown in the UI; defaults to <see cref="ConsoleName"/>.</summary>
    public string DisplayName { get; private set; } = "";
    public string Badge { get; private set; } = "";
    public string Manufacturer { get; private set; } = "";
    public IBrush BadgeBrush => ManufacturerBrush(Manufacturer);

    // List items (sidebar) are announced by screen readers through ToString.
    public override string ToString() => DisplayName;

    /// <summary>Applies the console's display data (set once by the shell after construction).</summary>
    public void Describe(ConsoleDescriptor descriptor)
    {
        DisplayName = descriptor.DisplayName;
        Badge = descriptor.Badge;
        Manufacturer = descriptor.Manufacturer;
    }

    // Badge colours keep white text at 4.5:1 or more.
    private static IBrush ManufacturerBrush(string manufacturer) => manufacturer switch
    {
        "Nintendo" => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)),
        "Sony" => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x1F, 0x4E, 0xA8)),
        "Microsoft" => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32)),
        "Sega" => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x15, 0x65, 0xC0)),
        "NEC" => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0xB2, 0x4A, 0x00)),
        _ => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x61, 0x61, 0x61)),
    };

    public int RomCount => Roms.Count;
    /// <summary>Nothing in the library yet (not "nothing matches the filters", not a failed load).</summary>
    public bool ShowEmptyState => !IsLoading && Roms.Count == 0 && LoadError is null;
    /// <summary>The library has roms but the filters hide all of them.</summary>
    public bool ShowNoMatches => !IsLoading && Roms.Count > 0 && RomsView.Count == 0;
    public bool HasLoadError => LoadError is not null;
    /// <summary>The last load failed and there is nothing (cached) to show.</summary>
    public bool ShowLoadError => !IsLoading && LoadError is not null && Roms.Count == 0;

    /// <summary>Set by the shell; rename/move/actions go through it.</summary>
    public RomOperationService? Operations { get; set; }
    /// <summary>Raised when an operation for this console was queued (the shell shows the operations panel).</summary>
    public event Action? OperationQueued;

    protected ConsoleViewModelBase(string consoleName, ImageCache? images)
    {
        ConsoleName = consoleName;
        DisplayName = consoleName;
        _images = images;
        RomsView = new DataGridCollectionView(_rows) { Filter = o => Matches((RomViewModel)o) };
        _rows.CollectionChanged += OnRomsCollectionChanged;
    }

    // ── Loading ───────────────────────────────────────────────────────────

    /// <summary>Shows the cached library, then scans for new or changed files.</summary>
    [RelayCommand]
    public Task LoadData() => LoadAsync(fullRescan: false);

    /// <summary>Re-parses every file, ignoring the cache.</summary>
    [RelayCommand]
    public Task Rescan() => LoadAsync(fullRescan: true);

    protected CancellationTokenSource? ScanCts;

    [RelayCommand]
    public virtual void CancelScan() => ScanCts?.Cancel();

    protected abstract Task LoadAsync(bool fullRescan);

    public abstract IReadOnlyList<(string PropName, string Header, bool UsesDictionaryLookup)> GetColumnDescriptors();
    public abstract IEnumerable<IConsoleRomAction> GetContextActionsForSelection(IEnumerable<Rom> selectedRoms);
    public abstract IReadOnlyList<ConsoleRequirement> GetAllRequirements();

    /// <summary>Columns shown before the user picks any.</summary>
    public virtual IReadOnlyList<string> DefaultColumns => ["TitleID", "Title", "RomType", "Region", "Version"];

    public IReadOnlyList<ConsoleRequirement> GetUnmetRequirements()
        => GetAllRequirements().Where(r => !r.IsOptional && !r.IsMet).ToList();

    public void RefreshRequirements()
    {
        var unmet = GetUnmetRequirements();
        RequirementsWarning = unmet.Count == 0
            ? null
            : string.Format(Strings.Console_MissingSomeFeaturesMayBeUnavailableCheckSettings, string.Join(", ", unmet.Select(r => r.DisplayName)));
    }

    protected void ShowRoms(IEnumerable<Rom> roms)
    {
        var list = roms.ToList();
        RomRelations.Link(list);
        SetRows([.. list.Select(r => new RomViewModel(r) { Console = ConsoleName })]);
    }

    /// <summary>
    /// Replaces the rows in place (one Reset): the view keeps its sort and grouping, and the selected rom stays
    /// selected (matched by path, title ID and type, since a rescan builds new rows).
    /// </summary>
    protected void SetRows(IReadOnlyList<RomViewModel> rows)
    {
        var selected = SelectedRom;
        AssignGroupKeys(rows);
        _rows.ReplaceAll(rows);
        if (selected is null) return;
        var match = rows.FirstOrDefault(r => SameRom(r, selected));
        if (!ReferenceEquals(SelectedRom, match)) SelectedRom = match;
        if (match is not null) RomRevealed?.Invoke(match);
    }

    private static bool SameRom(RomViewModel a, RomViewModel b) =>
        string.Equals(a.Path, b.Path, FileUtils.PathComparison) && a.TitleID == b.TitleID && a.RomType == b.RomType;

    /// <summary>Removes a deleted row; the all-consoles view forwards this to the owning console.</summary>
    public void RemoveRow(RomViewModel row) => RemoveRows([row]);

    /// <summary>Removes several rows at once (one refresh of the view, the filter sets and the pages listening).</summary>
    public virtual void RemoveRows(IReadOnlyCollection<RomViewModel> rows) => _rows.RemoveRange(rows);

    /// <summary>Swaps a row for a fresh one after an operation changed the rom; a selected row stays selected.</summary>
    public virtual void ReplaceRow(RomViewModel row)
    {
        var i = Roms.IndexOf(row);
        if (i < 0) return;
        var wasSelected = ReferenceEquals(SelectedRom, row);
        var fresh = new RomViewModel(row.RomSource) { GroupKey = row.GroupKey, Console = row.Console };
        if (_groupKeys.Remove(row, out var key)) _groupKeys[fresh] = key;
        Roms[i] = fresh;
        if (wasSelected) SelectedRom = fresh;
    }

    // ── View: filter + grouping ───────────────────────────────────────────

    public const string AnyOption = "All";
    public IReadOnlyList<string> TypeOptions { get; } = [AnyOption, "Game", "Update", "DLC", "Homebrew"];
    [ObservableProperty] private IReadOnlyList<string> _regionOptions = [AnyOption];
    [ObservableProperty] private string _typeFilter = AnyOption;
    [ObservableProperty] private string _regionFilter = AnyOption;
    [ObservableProperty] private IReadOnlyList<string> _languageOptions = [AnyOption];
    [ObservableProperty] private string _languageFilter = AnyOption;
    [ObservableProperty] private IReadOnlyList<string> _formatOptions = [AnyOption];
    [ObservableProperty] private string _formatFilter = AnyOption;
    /// <summary>Only rows whose title is missing or just the file name (unidentified).</summary>
    [ObservableProperty] private bool _unnamedOnly;
    public const string HasUpdate = "Has update", NoUpdate = "No update";
    public IReadOnlyList<string> UpdateOptions { get; } = [AnyOption, HasUpdate, NoUpdate];
    /// <summary>Games with or without an update in the library (other rows are hidden when set).</summary>
    [ObservableProperty] private string _updateFilter = AnyOption;
    /// <summary>Rows sharing title ID, type and version with another row.</summary>
    [ObservableProperty] private bool _duplicatesOnly;

    private HashSet<RomViewModel> _withUpdate = [];
    private HashSet<RomViewModel> _duplicates = [];
    // Group header per row for this page. The all-consoles page shares its rows with the console pages, so it keeps
    // its keys here instead of writing them into the rows.
    private readonly Dictionary<RomViewModel, string> _groupKeys = new(ReferenceEqualityComparer.Instance);

    /// <summary>False for a page that shows rows owned by other pages (the all-consoles view).</summary>
    protected virtual bool OwnsRows => true;

    public bool IsFiltered => SearchText.Length > 0 || TypeFilter != AnyOption || RegionFilter != AnyOption || UnnamedOnly
        || UpdateFilter != AnyOption || DuplicatesOnly || LanguageFilter != AnyOption || FormatFilter != AnyOption;

    /// <summary>Group header of <paramref name="row"/> in this page.</summary>
    public string GroupKeyOf(RomViewModel row) => _groupKeys.TryGetValue(row, out var key) ? key : row.GroupKey;

    private string BaseKey(RomViewModel r) => RomRelations.BaseTitleId(r.TitleID) ?? GroupKeyOf(r);

    private void ComputeSets()
    {
        var roms = _rows;
        var updated = roms.Where(r => r.RomType == "Update").Select(BaseKey).ToHashSet();
        _withUpdate = new HashSet<RomViewModel>(roms.Where(r => r.RomType == "Game"
            && (updated.Contains(BaseKey(r)) || (r.RomSource is Game { Updates.Count: > 0 }))), ReferenceEqualityComparer.Instance);
        _duplicates = new HashSet<RomViewModel>(roms.Where(r => r.TitleID.Length > 0)
            // Discs of one game share the title ID: disc 2 is no copy of disc 1.
            .GroupBy(r => (r.TitleID, r.RomType, r.Version, Disc: RomManagerShared.Utils.Disc.DiscTag.KeyOf(r.RomSource)))
            .Where(g => g.Count() > 1)
            .SelectMany(g => g), ReferenceEqualityComparer.Instance);
        OnPropertyChanged(nameof(DuplicateCount));
        OnPropertyChanged(nameof(HasDuplicates));
    }

    private bool Matches(RomViewModel r)
    {
        if (TypeFilter != AnyOption && r.RomType != TypeFilter) return false;
        if (RegionFilter != AnyOption && !r.RegionNames.Contains(RegionFilter)) return false;
        if (LanguageFilter != AnyOption && !r.LanguageNames.Contains(LanguageFilter)) return false;
        if (FormatFilter != AnyOption && r.Format != FormatFilter) return false;
        if (UnnamedOnly && !IsUnnamed(r)) return false;
        if (UpdateFilter != AnyOption && (r.RomType != "Game" || _withUpdate.Contains(r) != (UpdateFilter == HasUpdate))) return false;
        if (DuplicatesOnly && !_duplicates.Contains(r)) return false;
        return _appliedSearch.Length == 0 || r.SearchKey.Contains(_appliedSearch, StringComparison.Ordinal);
    }

    /// <summary>No title at all, or a title that is just the file name.</summary>
    public static bool IsUnnamed(RomViewModel r) =>
        !r.HasTitle || string.Equals(r.Title, Path.GetFileNameWithoutExtension(r.Path), StringComparison.OrdinalIgnoreCase);

    partial void OnTypeFilterChanged(string value) => RefreshFilter();
    partial void OnRegionFilterChanged(string value) => RefreshFilter();
    partial void OnLanguageFilterChanged(string value) => RefreshFilter();
    partial void OnFormatFilterChanged(string value) => RefreshFilter();
    partial void OnUnnamedOnlyChanged(bool value) => RefreshFilter();
    partial void OnUpdateFilterChanged(string value) => RefreshFilter();
    partial void OnDuplicatesOnlyChanged(bool value) => RefreshFilter();

    private void RefreshFilter()
    {
        RomsView.Refresh();
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(ShowNoMatches));
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchText = "";
        TypeFilter = AnyOption;
        RegionFilter = AnyOption;
        LanguageFilter = AnyOption;
        FormatFilter = AnyOption;
        UnnamedOnly = false;
        UpdateFilter = AnyOption;
        DuplicatesOnly = false;
    }

    private void UpdateRegionOptions()
    {
        RegionOptions = Options(RegionOptions, Roms.SelectMany(r => r.RegionNames));
        if (!RegionOptions.Contains(RegionFilter)) RegionFilter = AnyOption;
        LanguageOptions = Options(LanguageOptions, Roms.SelectMany(r => r.LanguageNames));
        if (!LanguageOptions.Contains(LanguageFilter)) LanguageFilter = AnyOption;
        FormatOptions = Options(FormatOptions, Roms.Select(r => r.Format).Where(f => f.Length > 0));
        if (!FormatOptions.Contains(FormatFilter)) FormatFilter = AnyOption;
    }

    // Keeps the current list instance when nothing changed so the ComboBox selection is not reset.
    private static IReadOnlyList<string> Options(IReadOnlyList<string> current, IEnumerable<string> values)
    {
        var sorted = values.Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
        return current.Skip(1).SequenceEqual(sorted) ? current : [AnyOption, .. sorted];
    }

    // Updates/DLC are grouped under their game's name (see RomRelations.BaseTitleId); the discs an .m3u lists under
    // the name of its first disc without the disc tag. Other discs group by title without the tag ("Game (Disc 2)" →
    // "Game"), so a game's discs sit together without a playlist too.
    private void AssignGroupKeys(IReadOnlyList<RomViewModel> roms)
    {
        var names = roms.Where(r => r.RomType == "Game" && RomRelations.BaseTitleId(r.TitleID) is not null)
            .GroupBy(r => RomRelations.BaseTitleId(r.TitleID)!)
            .ToDictionary(g => g.Key, g => g.First().Title);
        var playlists = roms.Where(r => r.RomSource.Playlist is not null)
            .GroupBy(r => r.RomSource.Playlist!, FileUtils.PathComparer)
            .ToDictionary(g => g.Key, PlaylistTitle, FileUtils.PathComparer);
        _groupKeys.Clear();
        foreach (var r in roms)
        {
            var key = r.RomSource.Playlist is { } p ? playlists[p]
                : RomManagerShared.Utils.Disc.DiscTag.Strip(
                    RomRelations.BaseTitleId(r.TitleID) is { } b && names.TryGetValue(b, out var n) ? n : r.Title);
            _groupKeys[r] = key;
            if (OwnsRows) r.GroupKey = key;
        }
    }

    /// <summary>Recomputes the group headers (e.g. after a playlist was created) and refreshes the view.</summary>
    protected void RegroupRows()
    {
        AssignGroupKeys(_rows);
        if (IsGrouped) RomsView.Refresh();
    }

    private static string PlaylistTitle(IEnumerable<RomViewModel> discs)
    {
        var first = discs.OrderBy(d => d.Path, PlaylistDiscOrder).First();
        return RomManagerShared.Utils.Disc.DiscTag.Strip(
            first.HasTitle ? first.Title : Path.GetFileNameWithoutExtension(first.RomSource.Playlist!));
    }

    private static readonly StringComparer PlaylistDiscOrder = StringComparer.Create(CultureInfo.InvariantCulture,
        CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);

    // ── Search (debounced) ────────────────────────────────────────────────

    /// <summary>How long typing must pause before the list filters; zero filters on every keystroke.</summary>
    public static TimeSpan SearchDelay { get; set; } = TimeSpan.FromMilliseconds(200);
    private string _appliedSearch = "";
    private CancellationTokenSource? _searchCts;

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(IsFiltered));
        _searchCts?.Cancel();
        // Clearing the box shows everything at once.
        if (value.Trim().Length == 0 || SearchDelay <= TimeSpan.Zero)
        {
            ApplySearch();
            return;
        }
        var cts = _searchCts = new CancellationTokenSource();
        _ = ApplySearchLaterAsync(cts.Token);
    }

    private async Task ApplySearchLaterAsync(CancellationToken ct)
    {
        try { await Task.Delay(SearchDelay, ct); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        if (Dispatcher.UIThread.CheckAccess()) ApplySearch();
        else Dispatcher.UIThread.Post(() => { if (!ct.IsCancellationRequested) ApplySearch(); });
    }

    /// <summary>Filters by the search text now (the debounce would otherwise do it shortly).</summary>
    public void ApplySearch()
    {
        _searchCts?.Cancel();
        var q = SearchText.Trim().ToLowerInvariant();
        if (q == _appliedSearch) return;
        _appliedSearch = q;
        RefreshFilter();
    }

    partial void OnIsGroupedChanged(bool value)
    {
        RomsView.GroupDescriptions.Clear();
        if (value) RomsView.GroupDescriptions.Add(new PageGroupDescription(this));
    }

    // Groups by this page's key for each row (see _groupKeys).
    private sealed class PageGroupDescription(ConsoleViewModelBase page) : DataGridGroupDescription
    {
        public override object GroupKeyFromItem(object item, int level, CultureInfo culture) =>
            item is RomViewModel row ? page.GroupKeyOf(row) : "";
    }

    private void OnRomsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Remove && e.OldItems is not null)
            foreach (RomViewModel r in e.OldItems) _groupKeys.Remove(r);
        ComputeSets();
        UpdateRegionOptions();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowNoMatches));
        OnPropertyChanged(nameof(ShowLoadError));
        OnPropertyChanged(nameof(RomCount));
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowNoMatches));
        OnPropertyChanged(nameof(ShowLoadError));
    }

    partial void OnSelectedRomChanged(RomViewModel? value)
    {
        Details = value is null ? null : new RomDetailsViewModel(value, _images);
        if (Details is not null) Details.NavigateRequested += ShowRom;
    }

    /// <summary>Selects the row of <paramref name="rom"/> (a related game, update or DLC), clearing filters that hide it.</summary>
    public void ShowRom(Rom rom)
    {
        if (Roms.FirstOrDefault(r => ReferenceEquals(r.RomSource, rom)) is not { } row) return;
        if (!Matches(row)) ClearFilters();
        SelectedRom = row;
        RomRevealed?.Invoke(row);
    }

    /// <summary>Raised by <see cref="ShowRom"/> and after a reload re-selected a row; the view scrolls the row into view.</summary>
    public event Action<RomViewModel>? RomRevealed;

    partial void OnDetailsChanged(RomDetailsViewModel? oldValue, RomDetailsViewModel? newValue) => oldValue?.Dispose();

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    [RelayCommand]
    private void SelectRom(RomViewModel rom) => SelectedRom = rom;

    // ── Errors and lifetime ───────────────────────────────────────────────

    // A failed command shows in the page's status line as well as in a dialog.
    protected override void OnCommandFailed(Exception ex)
    {
        StatusMessage = string.Format(Strings.Console_Error, ex.Message);
        base.OnCommandFailed(ex);
    }

    protected bool IsDisposed { get; private set; }

    /// <summary>Stops the page's work (scan, watchers, pending search) when the shell drops it.</summary>
    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;
        ScanCts?.Cancel();
        _searchCts?.Cancel();
        Details = null;
    }
}
