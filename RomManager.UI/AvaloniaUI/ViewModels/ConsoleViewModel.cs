using System.Globalization;
using Avalonia.Data.Converters;
using RomManagerShared.Utils.Disc;


namespace AvaloniaUI.ViewModels;

/// <summary>What the settings window and shell need from a console page.</summary>
public interface IConsoleViewModel
{
    string ConsoleName { get; }
    ObservableCollection<RomViewModel> Roms { get; }
    bool IsLoading { get; }
    Task LoadData();
    Task Rescan();
    void CancelScan();
    /// <summary>
    /// PropName is either a direct <see cref="RomViewModel"/> property (UsesDictionaryLookup=false)
    /// or a key in <see cref="RomViewModel.PropertiesDictionary"/>.
    /// </summary>
    IReadOnlyList<(string PropName, string Header, bool UsesDictionaryLookup)> GetColumnDescriptors();
    IEnumerable<IConsoleRomAction> GetContextActionsForSelection(IEnumerable<Rom> selectedRoms);
    IReadOnlyList<ConsoleRequirement> GetAllRequirements();
    IReadOnlyList<ConsoleRequirement> GetUnmetRequirements();
}

public sealed partial class ConsoleViewModel<T> : ConsoleViewModelBase where T : GamingConsole
{
    private readonly Type _consoleType = typeof(T);
    private readonly IServiceProvider _serviceProvider;
    private readonly List<LibraryWatcher> _watchers = [];
    private readonly ILibraryRoots _roots;
    // One scope for the page's lifetime: the manager, its parsers and title-info providers (and their title
    // databases) are created and loaded once, not per scan. The library database is not in it (one per load).
    private IServiceScope? _scope;
    // Fingerprint of the title-database files when Setup last ran; Setup runs again only when they changed.
    private string? _setupFingerprint;
    private bool _setupDone;
    private readonly SemaphoreSlim _setupGate = new(1, 1);

    public ConsoleViewModel(string consoleName, IServiceProvider serviceProvider)
        : base(consoleName, serviceProvider.GetService<ImageCache>())
    {
        _serviceProvider = serviceProvider;
        _roots = serviceProvider.GetService<ILibraryRoots>() ?? new LibraryRoots();
        RefreshRequirements();
        var manager = Manager;
        CanCheckUpdates = manager is IMissingUpdateReporter;
        CanCheckDlc = manager is IMissingDlcReporter;
    }

    private IServiceProvider Services
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return (_scope ??= _serviceProvider.CreateScope()).ServiceProvider;
        }
    }

    private ConsoleManager<T>? Manager => Services.GetService<ConsoleManager<T>>();

    /// <summary>Loads the title databases off the UI thread: the first time, after a full rescan, or when their files changed.</summary>
    private async Task EnsureSetupAsync(ConsoleManager<T> manager, bool force, CancellationToken ct)
    {
        await _setupGate.WaitAsync(ct);
        try
        {
            var fingerprint = await Task.Run(() => manager.TitleInfoProviderManager?.DataFingerprint ?? "", ct);
            if (_setupDone && !force && fingerprint == _setupFingerprint) return;
            await Task.Run(manager.Setup, ct);
            // Read again: loading can download or create the files the fingerprint covers.
            _setupFingerprint = await Task.Run(() => manager.TitleInfoProviderManager?.DataFingerprint ?? "", CancellationToken.None);
            _setupDone = true;
        }
        finally { _setupGate.Release(); }
    }

    public override IReadOnlyList<string> LibraryRootFolders => _roots.GetRoots(_consoleType);

    protected override void AddRootFolder(string folder)
    {
        var settings = Settings.Instance;
        if (_roots.GetRoots(_consoleType).Count == 0)
            settings.ConsoleLibraryPaths[ConsoleName] = folder;
        else
            settings.ConsoleExtraLibraryPaths[ConsoleName] = [.. settings.ConsoleExtraLibraryPaths.GetValueOrDefault(ConsoleName) ?? [], folder];
        settings.Save();
        AppLog.Info($"[{ConsoleName}] Added ROM folder {folder}");
    }

    public override IReadOnlyList<RomManagerShared.Utils.Dat.DatIndex> GetDatIndexes()
    {
        if (IsDisposed) return [];
        return [.. Services.GetServices<ITitleInfoProvider<T>>()
            .OfType<RomManagerShared.Utils.Dat.IDatSource>()
            .Select(s => s.Index).OfType<RomManagerShared.Utils.Dat.DatIndex>()];
    }

    public override async Task<RomManagerShared.Utils.Dat.DatCoverage?> GetDatCoverageAsync()
    {
        var indexes = await Task.Run(GetDatIndexes);
        if (indexes.Count == 0) return null;
        var library = Roms.Select(r => r.RomSource).ToList();
        return await Task.Run(() => RomManagerShared.Utils.Dat.DatCoverage.Compute(indexes, library));
    }

    public override async Task<int?> CountMissingUpdatesAsync()
    {
        if (!CanCheckUpdates || Roms.Count == 0 || IsDisposed) return null;
        try
        {
            // Online checks (PS4) run only when asked for, never for the dashboard total.
            if (Manager is not IMissingUpdateReporter { HasVersionDatabase: true, IsOnline: false } reporter)
                return null;
            var library = Roms.Select(r => r.RomSource).ToList();
            return (await Task.Run(() => reporter.FindMissingUpdatesAsync(library))).Count;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{ConsoleName}] Missing update count failed: {ex.Message}");
            return null;
        }
    }

    protected override async Task CheckMissingDlcAsync()
    {
        if (Manager is not IMissingDlcReporter reporter) return;
        try
        {
            StatusMessage = Strings.Console_CheckingForMissingDLC;
            var library = Roms.Select(r => r.RomSource).ToList();
            var missing = await Task.Run(() => reporter.FindMissingDlcAsync(library));
            StatusMessage = missing.Count == 0 ? Strings.Console_NoMissingDLCFound : string.Format(Strings.Console_DLCMissing, missing.Count);
            var summary = missing.Count == 0
                ? Strings.Console_TheTitleDatabaseListsNoDLCForYourGamesThatTheLib
                : string.Format(Strings.Console_DLCListedInTheTitleDatabaseForGamesInTheLibraryA, missing.Count);
            await Dialogs.PreviewAsync(Strings.Console_MissingDLC2, summary,
                missing.Select(m => $"{m.Game}: {m.Dlc}  [{m.TitleId}]"), Strings.Console_Close, showCancel: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{ConsoleName}] Missing DLC check failed: {ex}");
            StatusMessage = string.Format(Strings.Console_MissingDLCCheckFailed, ex.Message);
        }
    }

    protected override async Task CheckMissingUpdatesAsync()
    {
        if (Manager is not IMissingUpdateReporter reporter) return;
        try
        {
            if (!reporter.HasVersionDatabase)
            {
                if (!await Dialogs.ConfirmAsync(Strings.Console_MissingUpdates, reporter.SetupPrompt, reporter.IsOnline ? Strings.Console_Allow : Strings.Console_Download))
                    return;
                StatusMessage = Strings.Console_DownloadingVersionDatabase;
                await reporter.DownloadVersionDatabaseAsync();
                if (!reporter.HasVersionDatabase)
                {
                    StatusMessage = Strings.Console_VersionDatabaseDownloadFailedSeeLog;
                    return;
                }
            }

            StatusMessage = Strings.Console_CheckingForMissingUpdates;
            var library = Roms.Select(r => r.RomSource).ToList();
            var missing = await Task.Run(() => reporter.FindMissingUpdatesAsync(library));
            StatusMessage = missing.Count == 0 ? Strings.Console_AllGamesAreUpToDate : string.Format(Strings.Console_GameSHaveNewerUpdates, missing.Count);
            var summary = missing.Count == 0
                ? Strings.Console_EveryGameInTheLibraryHasItsLatestUpdate
                : string.Format(Strings.Console_GameSHaveANewerUpdateThanTheNewestOneInTheLibrar, missing.Count);
            await Dialogs.PreviewAsync(Strings.Console_MissingUpdates, summary,
                missing.Select(m => $"{m.Title}  [{m.Game.TitleID}]  v{m.InstalledVersion} → v{m.LatestVersion}"),
                Strings.Console_Close, showCancel: false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{ConsoleName}] Missing update check failed: {ex}");
            StatusMessage = string.Format(Strings.Console_MissingUpdateCheckFailed, ex.Message);
        }
    }

    public override IEnumerable<IConsoleRomAction> GetContextActionsForSelection(IEnumerable<Rom> selectedRoms)
    {
        if (IsDisposed) return [];
        // The page's scope: actions stay valid after the menu closes (they run later, in the queue).
        var backendActions = (Manager as IHasContextMenuActions)?.GetContextMenuActions() ?? [];

        var pluginManager = Services.GetService<PluginManager>();
        var pluginActions = pluginManager is null
            ? []
            : pluginManager.GetPluginsForConsole(ConsoleName)
                .Where(p => Settings.Instance.IsPluginEnabled(p.PluginName))
                .SelectMany(p => p.Options.Select((opt, i) => (IConsoleRomAction)new PluginRomAction(p, i, opt, pluginManager.PluginDirectory(p), ConsoleName)));

        var roms = selectedRoms.ToList();
        return backendActions.Concat(pluginActions).Where(a => a.CanExecute(roms)).ToList();
    }

    public override IReadOnlyList<ConsoleRequirement> GetAllRequirements()
    {
        try
        {
            return Manager?.GetAllRequirements() ?? [];
        }
        catch { return []; }
    }

    // A new scan cancels the running one and waits for it to stop, so two scans never write the same rows.
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    protected override async Task LoadAsync(bool fullRescan)
    {
        if (IsDisposed) return;
        ScanCts?.Cancel();
        using var cts = ScanCts = new CancellationTokenSource();
        var ct = cts.Token;
        var libraryKey = _consoleType.Name;
        await _scanGate.WaitAsync();
        try
        {
            ct.ThrowIfCancellationRequested();
            IsLoading = true;
            IsIndeterminate = true;
            LoadError = null;
            StatusMessage = Strings.Console_LoadingLibrary;
            var manager = Manager ?? throw new InvalidOperationException($"No manager registered for {ConsoleName}");
            // The library database: one context per load (EF contexts are not long-lived or thread-safe).
            using var dbScope = _serviceProvider.CreateScope();
            var scanner = dbScope.ServiceProvider.GetRequiredService<LibraryScanner>();

            var cached = await scanner.LoadCachedAsync(libraryKey, ct);
            ShowRoms(cached);

            // A drive that came back under another letter: rows and Settings follow it before the folders are listed.
            if ((await DriveRemap.RunAsync(_serviceProvider, ct)).Count > 0)
                ShowRoms(cached = await scanner.LoadCachedAsync(libraryKey, ct));
            // Off the UI thread: the library folders' console folders are looked up on every drive (shares are slow).
            var roots = await Task.Run(() => _roots.GetRoots(_consoleType), ct);
            var reachable = await Task.Run(() => roots.Where(Directory.Exists).ToList(), ct);
            OfflineFolders = [.. roots.Except(reachable)];
            if (reachable.Count == 0)
            {
                StatusMessage = cached.Count > 0
                    ? string.Format(Strings.Console_ROMsCachedROMFolderNotFound, cached.Count)
                    : string.Format(Strings.Console_ROMPathNotConfiguredOrNotFoundFor, ConsoleName);
                return;
            }

            StatusMessage = cached.Count > 0 ? string.Format(Strings.Console_ROMsCheckingForChanges, cached.Count) : Strings.Console_Scanning;
            // The cached rows group by playlist before the scan is done (playlists next to the discs, reachable folders only).
            var cachedPlaylists = cached.Count > 0
                ? Task.Run(() => M3uPlaylist.FindNear(cached, reachable, ct), ct)
                : Task.FromResult(new List<string>());
            await EnsureSetupAsync(manager, force: fullRescan, ct);
            if (await cachedPlaylists is { Count: > 0 } near)
            {
                await Task.Run(() => M3uPlaylist.Assign(cached, near), ct);
                RegroupRows();
            }

            var progress = new ThrottledProgress<ScanProgress>(p =>
            {
                if (ct.IsCancellationRequested) return;
                IsIndeterminate = p.Total == 0;
                ProgressPercent = p.Total > 0 ? p.Processed * 100.0 / p.Total : 0;
                if (p.CurrentFile is not null)
                    StatusMessage = string.Format(Strings.Console_Scanning2, p.Processed + 1, p.Total, Path.GetFileName(p.CurrentFile));
            });
            // Settings belong to the UI thread; the scan reads a copy of the options.
            var options = roots.Distinct().ToDictionary(r => r, r => Settings.Instance.GetScanOptions(ConsoleName, r));
            var roms = await scanner.ScanAsync(manager, libraryKey, roots, fullRescan, progress, ct,
                root => options.TryGetValue(root, out var o) ? o : ScanOptions.For(root, null, null));
            ShowRoms(roms);
            StatusMessage = scanner.Unrecognized.Count == 0
                ? string.Format(Strings.Console_LoadedROMs, Roms.Count)
                : string.Format(Strings.Console_LoadedROMsFileSNotRecognised, Roms.Count, scanner.Unrecognized.Count);
            Unrecognized = scanner.Unrecognized;
            LastScanned = DateTime.Now;
            if (scanner.Unrecognized.Count > 0)
                AppLog.Info($"[{ConsoleName}] Not recognised:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", scanner.Unrecognized.Select(u => $"{u.Path}: {u.Reason}")));
            if (_serviceProvider.GetService<PluginManager>() is { Plugins.Count: > 0 } plugins)
            {
                var scan = LibraryScanCompleted.Diff(ConsoleName, cached, roms);
                var disabled = Settings.Instance.PluginSettings.Where(p => !p.Enabled).Select(p => p.PluginName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                _ = Task.Run(() => plugins.NotifyScanCompletedAsync(scan, p => !disabled.Contains(p.PluginName)), CancellationToken.None);
            }
            // A playlist added, edited or deleted regroups its discs.
            await EnsureWatchersAsync(reachable, [.. manager.RomParserExecutor.GetSupportedExtensions(), M3uPlaylist.Extension.TrimStart('.'), .. RomArchive.Extensions]);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = Strings.Console_ScanCancelled;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{ConsoleName}] LoadData failed: {ex}");
            StatusMessage = string.Format(Strings.Console_Error, ex.Message);
            LoadError = ex.Message;
        }
        finally
        {
            _scanGate.Release();
            if (ScanCts == cts) ScanCts = null;
            ProgressPercent = 100;
            IsIndeterminate = false;
            IsLoading = false;
        }
    }

    // Rescan (incrementally) when files change under any of the ROM folders.
    // Watchers are created off the UI thread: each one opens the folder (a round trip to a share).
    private async Task EnsureWatchersAsync(IReadOnlyList<string> reachable, IEnumerable<string> extensions)
    {
        if (IsDisposed) return;
        // A watcher covers its sub-folders: none for a folder inside another one (each costs the system resources).
        var wanted = reachable.Where(r => !reachable.Any(o => !string.Equals(o, r, FileUtils.PathComparison)
                                                              && RomManagerShared.Utils.Volumes.IsUnder(r, o))).ToList();
        if (_watchers.Select(w => w.Root).SequenceEqual(wanted)) return;
        DisposeWatchers();
        var exts = extensions.ToList();
        var prune = Manager is { } m ? m.RomParserExecutor.SubfoldersToList : (Func<string, IReadOnlyCollection<string>, IEnumerable<string>?>?)null;
        var name = ConsoleName;
        var created = await Task.Run(() => wanted.Select(root =>
        {
            try { return new LibraryWatcher(root, exts, subfoldersToList: prune); }
            catch (Exception ex)
            {
                AppLog.Warn($"[{name}] Folder watcher unavailable for {root}: {ex.Message}");
                return null;
            }
        }).OfType<LibraryWatcher>().ToList());
        // The page closed or another load made its own meanwhile.
        if (IsDisposed || _watchers.Count > 0)
        {
            foreach (var w in created) w.Dispose();
            return;
        }
        foreach (var watcher in created)
        {
            watcher.Changed += () => Dispatcher.UIThread.Post(RescanWhenIdle);
            _watchers.Add(watcher);
        }
    }

    private void DisposeWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        DisposeWatchers();
        // A scan still running holds the gate; the scope goes once it has stopped.
        var scope = _scope;
        _scope = null;
        if (scope is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _scanGate.WaitAsync();
                _scanGate.Release();
                scope.Dispose();
            }
            catch (Exception ex) { AppLog.Warn($"[{ConsoleName}] Dispose: {ex.Message}"); }
        });
    }

    public override IReadOnlyList<(string PropName, string Header, bool UsesDictionaryLookup)> GetColumnDescriptors()
    {
        var result = new List<(string, string, bool)>
        {
            // Direct RomViewModel properties
            ("TitleID",      "Title ID",     false),
            ("Title",        "Title",        false),
            ("RomType",      "Type",         false),
            ("Region",       "Region",       false),
            ("Version",      "Version",      false),
            // PropertiesDictionary keys
            ("FileName",     "File Name",    true),
            ("Publisher",    "Publisher",    true),
            ("Developer",    "Developer",    true),
            ("Languages",    "Languages",    true),
            ("Size",         "Size",         true),
            ("Release Date", "Release Date", true),
            ("Product Code", "Product Code", true),
            ("Players",      "Players",      true),
            ("Genres",       "Genres",       true),
            ("Description",  "Description",  true),
            ("Alt Titles",   "Alt Titles",   true),
            ("Min Firmware", "Min Firmware", true),
            ("Rating",       "Rating",       true),
            ("Hashes",       "Hashes",       true),
            ("IsDemo",       "Demo",         true),
            ("File Path",    "File Path",    true),
        };

        foreach (var prop in GetConsoleSpecificProperties())
        {
            var attr = prop.GetCustomAttribute<UiPropertyAttribute>(true)!;
            if (attr.Visible)
                result.Add((prop.Name, string.IsNullOrEmpty(attr.DisplayName) ? prop.Name : attr.DisplayName, true));
        }
        return result;
    }

    // [UiProperty] members declared on this console's rom types (e.g. SwitchGame, SwitchUpdate).
    private static List<PropertyInfo> GetConsoleSpecificProperties()
    {
        var baseRomProps = typeof(Rom).GetProperties().Select(p => p.Name).ToHashSet();
        return ConsoleModules.RomTypesOf(typeof(T))
            .SelectMany(t => t.GetProperties()
                .Where(p => !baseRomProps.Contains(p.Name) && p.GetCustomAttribute<UiPropertyAttribute>(true) is not null)
                .OrderBy(p => p.GetCustomAttribute<UiPropertyAttribute>(true)!.Order))
            .GroupBy(p => p.Name)
            .Select(g => g.First())
            .ToList();
    }
}

// Adapts an IPlugin option into an IConsoleRomAction for the context menu. One instance per menu entry, so it can
// remember what its run changed for Undo.
internal sealed class PluginRomAction(IPlugin plugin, int optionIndex, PluginOption option, string? pluginDirectory, string consoleId)
    : IConsoleRomAction, IUndoableRomAction
{
    private IReadOnlyList<RomManagerShared.Base.Library.MetadataChange> _changes = [];

    public string Name => option.Name;
    public string Description => option.Description ?? option.Name;
    // A relative icon path is a file shipped next to the plugin.
    public string? IconKey => option.IconKey is { } key && pluginDirectory is not null && !Path.IsPathRooted(key)
        && File.Exists(Path.Combine(pluginDirectory, key)) ? Path.Combine(pluginDirectory, key) : option.IconKey;
    public string Category => option.Category ?? plugin.PluginName;
    public bool SupportsBulk => true;
    public bool CanUndo => _changes.Count > 0;

    public bool CanExecute(IEnumerable<Rom> selectedRoms)
    {
        try { return option.CanExecutePredicate?.Invoke(selectedRoms) ?? true; }
        catch (Exception ex)
        {
            AppLog.Warn($"[Plugins] {plugin.PluginName}: '{option.Name}' CanExecute failed: {ex.Message}");
            return false;
        }
    }

    public async Task ExecuteAsync(IEnumerable<Rom> selectedRoms, IServiceProvider services,
        CancellationToken cancellationToken = default, IProgress<double>? progress = null)
    {
        var pm = services.GetRequiredService<PluginManager>();
        try
        {
            _changes = await pm.ExecuteAsync(plugin.PluginName, optionIndex, selectedRoms.ToList(), progress, cancellationToken, consoleId);
        }
        catch (Exception ex) when (ex is PluginRunException or PluginRunCanceledException)
        {
            // Metadata saved before the failure or cancel stays undoable.
            _changes = PluginManager.ChangesOf(ex);
            throw;
        }
    }

    public Task UndoAsync(IServiceProvider services, CancellationToken cancellationToken = default) =>
        services.GetRequiredService<PluginManager>().UndoMetadataAsync(_changes, cancellationToken);

    // This run's changes, so running the action again does not change what this undo restores.
    public Func<IServiceProvider, CancellationToken, Task>? CaptureUndo()
    {
        var changes = _changes;
        return changes.Count == 0 ? null
            : (services, ct) => services.GetRequiredService<PluginManager>().UndoMetadataAsync(changes, ct);
    }
}

public class DictionaryItemConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Dictionary<string, string> dict && parameter is string key && dict.TryGetValue(key, out var val) ? val : "";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value;
}
