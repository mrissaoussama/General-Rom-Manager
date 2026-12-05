using System.ComponentModel;


namespace AvaloniaUI.ViewModels;

/// <summary>Library overview: totals across consoles plus one tile per console.</summary>
public sealed partial class DashboardViewModel : ViewModelBase
{
    private readonly Action<ConsoleViewModelBase> _open;
    private bool _pending;

    public ObservableCollection<ConsoleViewModelBase> Consoles { get; }

    [ObservableProperty] private int _totalRoms;
    [ObservableProperty] private int _games;
    [ObservableProperty] private int _updates;
    [ObservableProperty] private int _dlcs;
    [ObservableProperty] private int _unidentified;
    [ObservableProperty] private string _totalSize = "0 B";
    [ObservableProperty] private int _duplicates;
    [ObservableProperty] private int _notRecognised;
    /// <summary>Null until a console with a version database reports a count.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMissingUpdates))]
    private int? _missingUpdates;
    public bool HasMissingUpdates => MissingUpdates is not null;
    private int _missingUpdatesRun;
    // Missing-update count per console, computed once after each scan of that console (not on every change).
    private readonly Dictionary<ConsoleViewModelBase, int?> _missingByConsole = new(ReferenceEqualityComparer.Instance);

    public bool HasConsoles => Consoles.Count > 0;

    // Sidebar entry name for screen readers.
    public override string ToString() => Strings.Main_Dashboard;

    public DashboardViewModel(ObservableCollection<ConsoleViewModelBase> consoles, Action<ConsoleViewModelBase> open)
    {
        Consoles = consoles;
        _open = open;
        _ = new ItemSubscriptions<ConsoleViewModelBase>(consoles, OnConsoleChanged, () =>
        {
            OnPropertyChanged(nameof(HasConsoles));
            ScheduleRecalculate();
        });
        RefreshDats();
        // Consoles that already have roms count from the start, not only after their next change.
        if (consoles.Count > 0) ScheduleRecalculate();
    }

    private void OnConsoleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConsoleViewModelBase.LastScanned) && sender is ConsoleViewModelBase scanned)
            _missingByConsole.Remove(scanned);
        if (e.PropertyName is nameof(ConsoleViewModelBase.RomCount) or nameof(ConsoleViewModelBase.Roms)
            or nameof(ConsoleViewModelBase.DuplicateCount) or nameof(ConsoleViewModelBase.Unrecognized)
            or nameof(ConsoleViewModelBase.LastScanned))
            ScheduleRecalculate();
    }

    // Coalesce bursts (a scan replaces the list, then rows change) into one pass.
    private void ScheduleRecalculate()
    {
        if (_pending) return;
        _pending = true;
        Dispatcher.UIThread.Post(Recalculate, DispatcherPriority.Background);
    }

    public void Recalculate()
    {
        _pending = false;
        var roms = Consoles.SelectMany(c => c.Roms).ToList();
        TotalRoms = roms.Count;
        Games = roms.Count(r => r.RomSource is Game);
        Updates = roms.Count(r => r.RomSource is Update);
        Dlcs = roms.Count(r => r.RomSource is DLC);
        Unidentified = roms.Count(r => !r.HasTitle || string.IsNullOrEmpty(r.TitleID));
        TotalSize = FileUtils.FormatFileSize(FileUtils.SizeOnDisk(roms.Select(r => r.RomSource)));
        Duplicates = Consoles.Sum(c => c.DuplicateCount);
        NotRecognised = Consoles.Sum(c => c.Unrecognized.Count);
        _ = CountMissingUpdatesAsync();
    }

    // Counts consoles not counted since their last scan; a newer run discards the result of an older one.
    private async Task CountMissingUpdatesAsync()
    {
        var run = ++_missingUpdatesRun;
        try
        {
            var consoles = Consoles.ToList();
            foreach (var gone in _missingByConsole.Keys.Where(c => !consoles.Contains(c)).ToList())
                _missingByConsole.Remove(gone);
            foreach (var console in consoles.Where(c => !_missingByConsole.ContainsKey(c) && !c.IsLoading))
            {
                var n = await console.CountMissingUpdatesAsync();
                if (run != _missingUpdatesRun) return;
                _missingByConsole[console] = n;
            }
            int? total = null;
            foreach (var n in _missingByConsole.Values.OfType<int>())
                total = (total ?? 0) + n;
            MissingUpdates = total;
        }
        catch (Exception ex) { AppLog.Warn($"[Dashboard] Missing update count failed: {ex.Message}"); }
    }

    [RelayCommand]
    private void Open(ConsoleViewModelBase console) => _open(console);

    // ── DAT files (No-Intro / Redump) ─────────────────────────────────────

    [ObservableProperty] private string _datSummary = "";

    public string DatDirectory { get; set; } = RomManagerShared.Utils.Dat.DatIndex.DatDirectory;

    [RelayCommand]
    public void RefreshDats()
    {
        try
        {
            var count = Directory.Exists(DatDirectory)
                ? Directory.EnumerateFiles(DatDirectory, "*.*", SearchOption.AllDirectories)
                    .Count(f => f.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                : 0;
            DatSummary = count == 0
                ? Strings.Dashboard_NoDATFilesAddNoIntroDATsToNameCartridgeROMsByHas
                : string.Format(Strings.Dashboard_DatFilesFound, count);
        }
        catch (Exception ex) { DatSummary = string.Format(Strings.Dashboard_CannotReadDATFolder, ex.Message); }
    }

    /// <summary>Per console: how many games of its DAT sets the library has, and the missing ones.</summary>
    [RelayCommand]
    private Task ShowDatCoverage() => GuardAsync(ShowDatCoverageAsync, nameof(ShowDatCoverage));

    private async Task ShowDatCoverageAsync()
    {
        List<string> lines = [];
        int consoles = 0;
        foreach (var console in Consoles.ToList())
        {
            if (await console.GetDatCoverageAsync() is not { Total: > 0 } coverage) continue;
            consoles++;
            lines.Add(string.Format(Strings.Dashboard_OfMissing, console.DisplayName, coverage.Have.Count, coverage.Total, coverage.Have.Count * 100.0 / coverage.Total, coverage.Missing.Count));
            lines.AddRange(coverage.Missing.Select(m => "    " + m));
        }
        var summary = consoles == 0
            ? Strings.Dashboard_NoConsoleHasDATFilesYetAddNoIntroOrRedumpDATsToT
            : Strings.Dashboard_GamesAreCountedAsPresentWhenAFileSHashMatchesThe;
        await Dialogs.PreviewAsync(Strings.Dashboard_DATHaveMiss, summary, lines, Strings.Console_Close, showCancel: false);
    }

    [RelayCommand]
    private void OpenDatFolder()
    {
        Directory.CreateDirectory(DatDirectory);
        Shell.OpenWithDefaultApp(DatDirectory);
    }
}
