namespace AvaloniaUI.ViewModels;

/// <summary>A line of the "Add to library" preview; unticked lines are left out of the import.</summary>
public sealed partial class ImportRow(string source, string console, string outcome, bool willChange) : ObservableObject
{
    public string Source { get; } = source;
    public string Console { get; } = console;
    public string Outcome { get; } = outcome;
    public bool WillChange { get; } = willChange;

    /// <summary>The full path (the row shows the name).</summary>
    public string? FullPath { get; init; }

    /// <summary>Imported when ticked (skipped lines cannot be ticked).</summary>
    [ObservableProperty] private bool _isChecked = willChange;

    /// <summary>Called with the row when it is ticked or unticked.</summary>
    internal Action<ImportRow>? Toggled { get; set; }

    partial void OnIsCheckedChanged(bool value) => Toggled?.Invoke(this);
}

/// <summary>
/// What was picked in "Add to library" (a folder, a drive, or some files), searched on its own in the background:
/// more can be added while it runs, and it can be removed.
/// </summary>
public sealed partial class ImportSource : ObservableObject
{
    internal ImportSource(string label, IReadOnlyList<string> folders, IReadOnlyList<string>? files)
    {
        Label = label;
        Folders = folders;
        Entries = files;
    }

    /// <summary>The folder or drive, or "3 file(s)".</summary>
    public string Label { get; }

    /// <summary>The picked folders (their entries are what is imported); empty for picked files.</summary>
    public IReadOnlyList<string> Folders { get; }

    /// <summary>What is imported: the picked files, or the folders' entries once listed.</summary>
    internal IReadOnlyList<string>? Entries { get; set; }

    internal List<ImportItem> Items { get; set; } = [];
    internal int Run;
    internal CancellationTokenSource? Cts;
    internal Task Task = Task.CompletedTask;
    internal int Done, Total;

    [ObservableProperty] private bool _isRunning;
    /// <summary>"Looking in Y:\Games…", "12 item(s)", or the error.</summary>
    [ObservableProperty] private string? _status;
}

/// <summary>
/// File → Add to library: pick folders, drives or files (each is searched in the background as soon as it is added,
/// several at once), a library folder and what to do (move, copy, keep in place), and see where each file goes before
/// anything happens. Changing the mode or library folder plans everything again.
/// </summary>
public sealed partial class AddToLibraryViewModel : DialogViewModel
{
    private readonly LibraryImport _import;
    private int _planRun;
    private readonly List<ImportSource> _jobs = [];

    private readonly IReadOnlyList<LibraryFolder> _folders;

    /// <param name="folders">The library folders with the consoles each holds; items go to one that holds theirs.</param>
    public AddToLibraryViewModel(LibraryImport import, IEnumerable<string> libraryFolders, IReadOnlyList<LibraryFolder>? folders = null)
    {
        _import = import;
        _folders = folders ?? [];
        LibraryFolders = [.. libraryFolders];
        // With library folders on several drives, each item stays on its drive by default (instant moves, and no
        // drive fills up with another's games).
        if (_folders.Select(f => Path.GetPathRoot(Path.GetFullPath(f.Path))).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            LibraryFolders.Insert(0, SameDriveChoice);
        _libraryFolder = LibraryFolders.FirstOrDefault();
        _excludedText = string.Join(Environment.NewLine, import.Excluded);
    }

    /// <summary>The "Into" choice that sends each item to the library folder on its own drive.</summary>
    public static string SameDriveChoice => Strings.Import_SameDrive;

    /// <summary>Each item goes to the library folder on its own drive (<see cref="SameDriveChoice"/>).</summary>
    public bool IsSameDrive => LibraryFolder == SameDriveChoice;

    public override string Title => Strings.Import_Title;
    public override double Width => 860;
    public override double Height => 600;
    public override bool CanResize => true;

    /// <summary>Everything imported: the picked files and the picked folders' entries.</summary>
    public ObservableCollection<string> Sources { get; } = [];
    /// <summary>What was picked, each searched on its own.</summary>
    public ObservableCollection<ImportSource> Picked { get; } = [];
    public ObservableCollection<string> LibraryFolders { get; }
    public ObservableCollection<ImportRow> Rows { get; } = [];
    public IReadOnlyList<ImportItem> Plan { get; private set; } = [];

    [ObservableProperty] private string? _libraryFolder;
    [ObservableProperty] private ImportMode _mode = ImportMode.Move;
    [ObservableProperty] private string _summary = Strings.Import_PickSomething;
    [ObservableProperty] private bool _isPlanning;
    /// <summary>Items planned so far, in percent (the rows appear as they are found).</summary>
    [ObservableProperty] private double _planProgress;
    /// <summary>The consoles found and how many items each (one folder is created per console).</summary>
    [ObservableProperty] private string? _consoleCounts;
    /// <summary>The folder picked as source, when one was (Keep in place adds it to the library).</summary>
    [ObservableProperty] private string? _sourceFolder;

    /// <summary>The skip list being edited, one folder name or path per line (<see cref="ApplyExcludedCommand"/>).</summary>
    [ObservableProperty] private string _excludedText;

    /// <summary>Raised with the new skip list when it is applied (the app saves it).</summary>
    public event Action<IReadOnlyList<string>>? ExcludedChanged;

    /// <summary>The folders (or drives) picked as source; their entries are what is imported.</summary>
    public IReadOnlyList<string> SourceFolders => [.. _jobs.SelectMany(j => j.Folders)];

    /// <summary>Only the items that will be added are listed (not the skipped ones).</summary>
    [ObservableProperty] private bool _hideSkipped;

    partial void OnHideSkippedChanged(bool value) => Refresh();

    /// <summary>After a move, the source folders left without files are deleted (the picked ones too, not drive roots).</summary>
    [ObservableProperty] private bool _removeEmptiedFolders = true;

    /// <summary>After a move or copy, what was added is renamed with the saved templates (like the rest of the library).</summary>
    [ObservableProperty] private bool _renameAdded = !string.IsNullOrWhiteSpace(Settings.Instance.RenameFormatString);

    /// <summary>A rename template is saved (the "rename" box is offered).</summary>
    public bool CanRenameAdded => !string.IsNullOrWhiteSpace(Settings.Instance.RenameFormatString);

    /// <summary>The drives and devices to pick from (<see cref="LoadDrivesCommand"/>).</summary>
    public ObservableCollection<DriveChoice> Drives { get; } = [];

    public bool IsMove { get => Mode == ImportMode.Move; set { if (value) Mode = ImportMode.Move; } }
    public bool IsCopy { get => Mode == ImportMode.Copy; set { if (value) Mode = ImportMode.Copy; } }
    public bool IsKeep { get => Mode == ImportMode.KeepInPlace; set { if (value) Mode = ImportMode.KeepInPlace; } }
    public bool NeedsLibraryFolder => Mode != ImportMode.KeepInPlace;

    partial void OnModeChanged(ImportMode value)
    {
        OnPropertyChanged(nameof(IsMove));
        OnPropertyChanged(nameof(IsCopy));
        OnPropertyChanged(nameof(IsKeep));
        OnPropertyChanged(nameof(NeedsLibraryFolder));
        _ = RebuildAsync();
    }

    partial void OnLibraryFolderChanged(string? value)
    {
        OnPropertyChanged(nameof(IsSameDrive));
        _ = RebuildAsync();
    }

    // Sources whose line was unticked (kept when the rows are rebuilt or planned again).
    private readonly HashSet<string> _unticked = new(FileUtils.PathComparer);
    private bool _bulk;

    /// <summary>The planned items that will be added: those that change and whose line is ticked.</summary>
    public IReadOnlyList<ImportItem> Selected => [.. Plan.Where(i => i.WillChange && !_unticked.Contains(i.Source))];

    /// <summary>
    /// The header box: true when every line that can be added is ticked, false when none is, null in between. Setting
    /// it ticks or unticks every such line.
    /// </summary>
    public bool? AllChecked
    {
        get
        {
            var rows = Rows.Where(r => r.WillChange).ToList();
            if (rows.Count == 0 || rows.All(r => r.IsChecked)) return rows.Count > 0;
            return rows.Any(r => r.IsChecked) ? null : false;
        }
        set
        {
            // A click on the box in its mixed state ticks everything.
            var tick = value ?? true;
            _bulk = true;
            try
            {
                foreach (var row in Rows.Where(r => r.WillChange)) row.IsChecked = tick;
            }
            finally { _bulk = false; }
            if (tick) _unticked.Clear();
            else foreach (var item in _jobs.SelectMany(j => j.Items).Where(i => i.WillChange)) _unticked.Add(item.Source);
            SelectionChanged();
        }
    }

    private void OnRowToggled(ImportRow row)
    {
        if (row.FullPath is null) return;
        if (row.IsChecked) _unticked.Remove(row.FullPath);
        else _unticked.Add(row.FullPath);
        if (!_bulk) SelectionChanged();
    }

    private void SelectionChanged()
    {
        OnPropertyChanged(nameof(AllChecked));
        UpdateProgress();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private void AddRow(ImportItem item, ImportMode mode)
    {
        var row = Row(item, mode);
        row.IsChecked = item.WillChange && !_unticked.Contains(item.Source);
        row.Toggled = OnRowToggled;
        Rows.Add(row);
    }

    protected override bool CanConfirm() => !IsPlanning && Selected.Count > 0
        && (Mode == ImportMode.KeepInPlace || !string.IsNullOrWhiteSpace(LibraryFolder));

    [RelayCommand]
    private async Task PickFolder()
    {
        var folders = await Dialogs.PickFoldersAsync(Strings.Import_PickFolder);
        if (folders.Count > 0) await UseFoldersAsync(folders);
    }

    /// <summary>Lists the drives and devices (off the UI thread: a network drive can take a while to answer).</summary>
    [RelayCommand]
    private async Task LoadDrives()
    {
        var picked = Drives.Where(d => d.IsChecked).Select(d => d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var drives = await Task.Run(DriveChoice.Available);
        Drives.Clear();
        foreach (var drive in drives)
        {
            drive.IsChecked = picked.Contains(drive.Path);
            Drives.Add(drive);
        }
    }

    [RelayCommand]
    private async Task UseDrives()
    {
        var chosen = Drives.Where(d => d.IsChecked).Select(d => d.Path).ToList();
        foreach (var drive in Drives) drive.IsChecked = false;
        if (chosen.Count > 0) await UseFoldersAsync(chosen);
    }

    /// <summary>
    /// Adds <paramref name="folders"/> (folders or drive roots) to what is imported; each is searched on its own,
    /// at the same time as the others. A folder already picked (or inside one) is not added again. Completes when
    /// every search has finished.
    /// </summary>
    public async Task UseFoldersAsync(IReadOnlyList<string> folders)
    {
        foreach (var folder in folders.Select(Path.GetFullPath).Distinct(FileUtils.PathComparer))
        {
            if (_jobs.Any(j => j.Folders.Any(f => Volumes.IsUnder(folder, f)))) continue;
            // A drive picked after one of its folders replaces it.
            foreach (var inside in _jobs.Where(j => j.Folders.Count > 0 && j.Folders.All(f => Volumes.IsUnder(f, folder))).ToList())
                RemoveJob(inside);
            AddJob(new ImportSource(folder, [folder], null));
        }
        await WhenSearchedAsync();
    }

    [RelayCommand]
    private async Task PickFiles()
    {
        var files = await Dialogs.PickFilesAsync(Strings.Import_PickFiles);
        var fresh = files.Where(f => !Sources.Contains(f, FileUtils.PathComparer)).ToList();
        if (fresh.Count == 0) return;
        AddJob(new ImportSource(fresh.Count == 1 ? fresh[0] : string.Format(Strings.Import_Files, fresh.Count), [], fresh));
        await WhenSearchedAsync();
    }

    /// <summary>Stops searching <paramref name="source"/> and drops what it found.</summary>
    [RelayCommand]
    private void Remove(ImportSource source)
    {
        RemoveJob(source);
        Refresh();
    }

    /// <summary>Stops every search and drops everything picked.</summary>
    [RelayCommand]
    private void Clear()
    {
        foreach (var job in _jobs.ToList()) RemoveJob(job);
        _unticked.Clear();
        Refresh();
    }

    /// <summary>Uses the edited skip list (<see cref="ExcludedText"/>) and searches everything again.</summary>
    [RelayCommand]
    private async Task ApplyExcluded()
    {
        var list = ExcludedText.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        _import.Excluded = list;
        ExcludedText = string.Join(Environment.NewLine, _import.Excluded);
        ExcludedChanged?.Invoke([.. _import.Excluded]);
        // The folders' entries are listed again: one of them may be on the list now.
        foreach (var job in _jobs.Where(j => j.Folders.Count > 0)) job.Entries = null;
        await RebuildAsync();
    }

    [RelayCommand]
    private void ResetExcluded() => ExcludedText = string.Join(Environment.NewLine, LibraryImport.DefaultExcludedFolders);

    [RelayCommand]
    private async Task ChooseLibraryFolder()
    {
        if (await Dialogs.PickFolderAsync(Strings.Settings_ChooseLibraryFolder) is not { } folder) return;
        if (!LibraryFolders.Contains(folder, FileUtils.PathComparer)) LibraryFolders.Add(folder);
        LibraryFolder = folder;
    }

    /// <summary>
    /// Plans everything again (after a change of mode or library folder): every search restarts. Entries added to
    /// <see cref="Sources"/> directly are searched too. Completes when every search has finished.
    /// </summary>
    public async Task RebuildAsync()
    {
        var known = _jobs.Where(j => j.Entries is not null).SelectMany(j => j.Entries!).ToHashSet(FileUtils.PathComparer);
        var loose = Sources.Where(s => !known.Contains(s)).ToList();
        if (loose.Count > 0)
            AddJob(new ImportSource(loose.Count == 1 ? loose[0] : string.Format(Strings.Import_Files, loose.Count), [], loose), start: false);
        foreach (var job in _jobs) Start(job);
        Refresh();
        await WhenSearchedAsync();
    }

    private void AddJob(ImportSource job, bool start = true)
    {
        _jobs.Add(job);
        Picked.Add(job);
        if (job.Entries is not null)
            foreach (var entry in job.Entries)
                if (!Sources.Contains(entry, FileUtils.PathComparer)) Sources.Add(entry);
        if (start)
        {
            Start(job);
            Refresh();
        }
    }

    private void RemoveJob(ImportSource job)
    {
        job.Run = -1;
        Cancel(job);
        job.IsRunning = false;
        _jobs.Remove(job);
        Picked.Remove(job);
        if (job.Entries is not null)
        {
            var others = _jobs.Where(j => j.Entries is not null).SelectMany(j => j.Entries!).ToHashSet(FileUtils.PathComparer);
            foreach (var entry in job.Entries.Where(e => !others.Contains(e)).ToList()) Sources.Remove(entry);
        }
    }

    private async Task WhenSearchedAsync()
    {
        // Searches started meanwhile are waited for too.
        while (_jobs.Where(j => j.IsRunning).Select(j => j.Task).ToList() is { Count: > 0 } running)
            await Task.WhenAll(running);
    }

    // Starts (or restarts) one search; the older run of it stops and its reports are ignored.
    private void Start(ImportSource job)
    {
        Cancel(job);
        var run = job.Run = ++_planRun;
        var cts = job.Cts = new CancellationTokenSource();
        job.Items = [];
        job.Done = job.Total = 0;
        job.IsRunning = true;
        job.Status = Strings.Import_Planning;
        job.Task = SearchAsync(job, run, cts, Mode, IsSameDrive, IsSameDrive ? null : LibraryFolder);
    }

    // All of this runs on the UI thread except the listing and planning.
    private async Task SearchAsync(ImportSource job, int run, CancellationTokenSource cts, ImportMode mode, bool sameDrive, string? root)
    {
        var finished = false;
        try
        {
            await Task.Yield();
            var ct = cts.Token;
            if (job.Entries is null)
            {
                var entries = new List<string>();
                foreach (var folder in job.Folders)
                {
                    job.Status = string.Format(Strings.Import_LookingIn, folder);
                    try { entries.AddRange(await Task.Run(() => LibraryImport.Entries(folder), ct)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        job.Status = string.Format(Strings.Main_CannotRead, folder, ex.Message);
                        AppLog.Warn($"[Import] Cannot read '{folder}': {ex.Message}");
                    }
                }
                if (job.Run != run) return;
                job.Entries = entries;
                foreach (var entry in entries)
                    if (!Sources.Contains(entry, FileUtils.PathComparer)) Sources.Add(entry);
            }
            var sources = job.Entries.ToList();
            // Created on the UI thread: reports arrive here in order.
            var progress = new Progress<ImportProgress>(p =>
            {
                if (job.Run != run || finished) return;
                job.Items.Add(p.Last);
                job.Done = p.Done;
                job.Total = p.Total;
                job.Status = string.Format(Strings.Import_Looking, p.Done, p.Total, Path.GetFileName(Path.TrimEndingDirectorySeparator(p.Last.Source)));
                if (!HideSkipped || p.Last.WillChange) AddRow(p.Last, mode);
                UpdateProgress();
            });
            // Listing a big folder or a whole drive takes a while before the first item is planned.
            var looking = new Progress<string>(folder =>
            {
                if (job.Run == run && !finished && job.Items.Count == 0) job.Status = string.Format(Strings.Import_LookingIn, folder);
            });
            var plan = sources.Count == 0 ? []
                : await Task.Run(() => _import.Plan(sources, root, mode, progress, ct, _folders, sameDrive, looking), ct);
            finished = true;
            if (job.Run != run) return;
            job.Items = [.. plan];
            job.Status = string.Format(Strings.Import_SourceFound, plan.Count(i => i.WillChange), plan.Count);
        }
        catch (OperationCanceledException) when (job.Run != run)
        {
            // Restarted or removed.
        }
        catch (Exception ex)
        {
            if (job.Run != run) return;
            job.Items = [];
            job.Status = string.Format(Strings.Console_Error, ex.Message);
            AppLog.Warn($"[Import] Planning '{job.Label}' failed: {ex}");
        }
        finally
        {
            finished = true;
            if (job.Cts == cts) job.Cts = null;
            cts.Dispose();
            if (job.Run == run)
            {
                job.IsRunning = false;
                Refresh();
            }
        }
    }

    // The rows, plan and summary from every search (rows are rebuilt when a search finishes or is removed).
    private void Refresh()
    {
        var mode = Mode;
        var items = _jobs.SelectMany(j => j.Items).DistinctBy(i => i.Source, FileUtils.PathComparer).ToList();
        Rows.Clear();
        foreach (var item in items.Where(i => !HideSkipped || i.WillChange)) AddRow(item, mode);
        OnPropertyChanged(nameof(AllChecked));
        ConsoleCounts = CountByConsole(items);
        var folders = SourceFolders;
        SourceFolder = folders.Count == 1 && _jobs.All(j => j.Folders.Count > 0) ? folders[0] : null;
        IsPlanning = _jobs.Any(j => j.IsRunning);
        Plan = IsPlanning ? [] : items;
        UpdateProgress();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private void UpdateProgress()
    {
        var running = _jobs.Where(j => j.IsRunning).ToList();
        if (_jobs.Count == 0)
        {
            Summary = Strings.Import_PickSomething;
            ConsoleCounts = null;
            PlanProgress = 0;
            return;
        }
        if (running.Count > 0)
        {
            var total = running.Sum(j => j.Total);
            PlanProgress = total == 0 ? 0 : running.Sum(j => j.Done) * 100.0 / total;
            Summary = running.Count == 1 ? running[0].Status ?? Strings.Import_Planning
                : string.Format(Strings.Import_Searching, running.Count, _jobs.Sum(j => j.Items.Count));
            ConsoleCounts = CountByConsole([.. _jobs.SelectMany(j => j.Items)]);
            return;
        }
        PlanProgress = 100;
        var plan = Plan;
        var changing = Selected.Count;
        var root = IsSameDrive ? null : LibraryFolder;
        Summary = Mode == ImportMode.KeepInPlace
            ? string.Format(Strings.Import_SummaryKeep, changing, plan.Count, string.Join(", ", plan.Where(i => i.WillChange).Select(i => i.Console!.DisplayName).Distinct()))
            : string.Format(Mode == ImportMode.Move ? Strings.Import_SummaryMove : Strings.Import_SummaryCopy, changing, plan.Count,
                root ?? Strings.Import_SameDriveFolders);
    }

    private static void Cancel(ImportSource job)
    {
        try { job.Cts?.Cancel(); }
        catch (ObjectDisposedException) { } // it ended meanwhile
    }

    // "PS Vita: 62 · PlayStation 4: 91 · skipped: 2"
    private static string? CountByConsole(IReadOnlyList<ImportItem> items)
    {
        if (items.Count == 0) return null;
        var parts = items.Where(i => i.Console is not null).GroupBy(i => i.Console!.DisplayName)
            .OrderByDescending(g => g.Count()).Select(g => $"{g.Key}: {g.Count()}").ToList();
        var skipped = items.Count(i => i.Console is null);
        if (skipped > 0) parts.Add(string.Format(Strings.Import_SkippedCount, skipped));
        return string.Format(Strings.Import_ConsoleFolders, string.Join(" · ", parts));
    }

    private static ImportRow Row(ImportItem item, ImportMode mode)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(item.Source))
            + (item.Companions.Count > 0 ? string.Format(Strings.Import_AndCompanions, item.Companions.Count) : "");
        var outcome = item.Skip is { } skip ? string.Format(Strings.Import_Skipped, skip)
            : mode == ImportMode.KeepInPlace ? Strings.Import_StaysHere
            : "→ " + item.Destination;
        return new ImportRow(name, item.Console?.DisplayName ?? "?", outcome, item.WillChange) { FullPath = item.Source };
    }
}

/// <summary>A drive or device to import from.</summary>
public sealed partial class DriveChoice : ObservableObject
{
    public required string Path { get; init; }
    public required string Label { get; init; }
    [ObservableProperty] private bool _isChecked;

    /// <summary>Mounted drives that answer, with their name and free space ("U:\ (Games, network) 1.2 TB free").</summary>
    public static List<DriveChoice> Available()
    {
        var list = new List<DriveChoice>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.Ram) continue;
                if (!OperatingSystem.IsWindows() && drive.TotalSize == 0) continue; // /proc, /sys and the like
                var kind = drive.DriveType switch
                {
                    DriveType.Network => Strings.Import_DriveNetwork,
                    DriveType.Removable => Strings.Import_DriveRemovable,
                    _ => null,
                };
                var name = string.Join(", ", new[] { drive.VolumeLabel, kind }.Where(s => !string.IsNullOrWhiteSpace(s)));
                list.Add(new DriveChoice
                {
                    Path = drive.RootDirectory.FullName,
                    Label = string.Format(Strings.Import_DriveLabel, drive.RootDirectory.FullName, name, FileUtils.FormatFileSize(drive.AvailableFreeSpace)),
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }
}

/// <summary>Skipped rows of the import preview are dimmed.</summary>
public sealed class ImportRowOpacity : Avalonia.Data.Converters.IValueConverter
{
    public static readonly ImportRowOpacity Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        value is true ? 1.0 : 0.55;

    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
