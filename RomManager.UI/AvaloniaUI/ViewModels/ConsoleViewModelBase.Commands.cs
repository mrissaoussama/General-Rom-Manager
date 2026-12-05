namespace AvaloniaUI.ViewModels;

// Rom commands of a console page. Bodies that touch files run through GuardAsync: an error is logged and shown
// instead of reaching the dispatcher.
public abstract partial class ConsoleViewModelBase
{
    // ── Page commands ─────────────────────────────────────────────────────

    /// <summary>Forgets offline folders that are gone for good (removes them from Settings), then rescans.</summary>
    [RelayCommand]
    private Task RemoveOfflineFolders() => GuardAsync(RemoveOfflineFoldersAsync, nameof(RemoveOfflineFolders));

    private async Task RemoveOfflineFoldersAsync()
    {
        if (OfflineFolders.Count == 0 || !await Dialogs.ConfirmAsync(Strings.Console_RemoveFolders,
                string.Format(Strings.Console_StopUsingForTheirRomsLeaveTheLibraryOnTheNextSca, string.Join(", ", OfflineFolders), DisplayName),
                Strings.Console_Remove))
            return;
        var settings = Settings.Instance;
        foreach (var folder in OfflineFolders)
        {
            if (settings.ConsoleLibraryPaths.TryGetValue(ConsoleName, out var primary) && string.Equals(primary, folder, FileUtils.PathComparison))
                settings.ConsoleLibraryPaths.Remove(ConsoleName);
            if (settings.ConsoleExtraLibraryPaths.TryGetValue(ConsoleName, out var extra))
                extra.RemoveAll(p => string.Equals(p, folder, FileUtils.PathComparison));
        }
        settings.Save();
        OfflineFolders = [];
        await LoadData();
    }

    [RelayCommand]
    private Task ShowUnrecognized() => GuardAsync(async () =>
    {
        if (await Dialogs.PreviewAsync(Strings.Console_NotRecognised,
                Strings.Console_TheseFilesHaveAMatchingExtensionButNoParserCould,
                Unrecognized.Select(u => $"{u.Path}  —  {u.Reason}"), Strings.Console_MoveToFolder))
            await MoveUnrecognizedAsync();
    }, nameof(ShowUnrecognized));

    // Moves the unrecognised files elsewhere (keeping their sub-folders) after a preview, then rescans.
    private async Task MoveUnrecognizedAsync()
    {
        if (Unrecognized.Count == 0 || await Dialogs.PickFolderAsync(Strings.Console_MoveUnrecognisedFilesTo) is not { } target) return;
        var files = Unrecognized.Select(u => new Rom { Path = u.Path }).ToList();
        var mover = new RomMover(target);
        var plan = await Task.Run(() => mover.PreviewMoves(files));
        if (!await Dialogs.PreviewAsync(Strings.Console_MoveUnrecognisedFiles, string.Format(Strings.Console_FileSWillBeMovedTo, files.Count, target),
                plan.Select(m => $"{m.SourcePath}  →  {m.DestinationPath}"), Strings.Console_Move))
            return;
        var results = await mover.MoveFilesAsync(files);
        var failed = results.Count(r => !r.Success);
        StatusMessage = failed == 0 ? string.Format(Strings.Console_MovedFileSTo, results.Count, target)
            : string.Format(Strings.Console_MovedFailed, results.Count - failed, failed, results.First(r => !r.Success).ErrorMessage);
        await LoadData();
    }

    [RelayCommand]
    private Task CheckMissingUpdates() => GuardAsync(CheckMissingUpdatesAsync, nameof(CheckMissingUpdates));

    protected virtual Task CheckMissingUpdatesAsync() => Task.CompletedTask;

    [RelayCommand]
    private Task CheckMissingDlc() => GuardAsync(CheckMissingDlcAsync, nameof(CheckMissingDlc));

    protected virtual Task CheckMissingDlcAsync() => Task.CompletedTask;

    /// <summary>Games with a newer update than the library has; null when unsupported or no version database.</summary>
    public virtual Task<int?> CountMissingUpdatesAsync() => Task.FromResult<int?>(null);

    /// <summary>The console's loaded DATs (empty when none). Can parse DAT files: call it off the UI thread.</summary>
    public virtual IReadOnlyList<RomManagerShared.Utils.Dat.DatIndex> GetDatIndexes() => [];

    /// <summary>Have/miss against this console's DATs; null when it has no DAT files.</summary>
    public virtual Task<RomManagerShared.Utils.Dat.DatCoverage?> GetDatCoverageAsync() =>
        Task.FromResult<RomManagerShared.Utils.Dat.DatCoverage?>(null);

    // ── Rom commands (parameter: the selected rows) ───────────────────────

    [RelayCommand]
    private void RevealInExplorer(IReadOnlyList<RomViewModel> roms)
    {
        if (roms.FirstOrDefault() is { } r) Shell.RevealInExplorer(r.Path);
    }

    [RelayCommand]
    private void OpenWithDefaultApp(IReadOnlyList<RomViewModel> roms)
    {
        if (roms.FirstOrDefault() is { } r && File.Exists(r.Path)) Shell.OpenWithDefaultApp(r.Path);
    }

    [RelayCommand]
    private Task CopyTitleIds(IReadOnlyList<RomViewModel> roms) => Shell.CopyAsync(string.Join(", ", roms.Select(r => r.TitleID)));

    [RelayCommand]
    private Task CopyTitles(IReadOnlyList<RomViewModel> roms) => Shell.CopyAsync(string.Join(Environment.NewLine, roms.Select(r => r.Title)));

    [RelayCommand]
    private Task CopyFileNames(IReadOnlyList<RomViewModel> roms) =>
        Shell.CopyAsync(string.Join(Environment.NewLine, roms.Select(r => Path.GetFileName(r.Path))));

    [RelayCommand]
    private Task Rename(IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (Operations is null || roms.Count == 0) return;
        var library = Roms.Select(r => r.RomSource).ToList();
        if (await Dialogs.AskRenameTemplatesAsync([.. roms.Select(r => r.RomSource)],
                FileRenamer.ConsolePlaceholders(roms.Select(r => r.RomSource.GetType()).Distinct()), ConsoleName,
                Settings.Instance.RenameFormatString, Settings.Instance.FolderRenameFormatString, library) is not var (format, folderFormat))
            return;

        Settings.Instance.RenameFormatString = format;
        Settings.Instance.FolderRenameFormatString = folderFormat;
        Settings.Instance.Save();
        // The whole library: a title's folder is named by all its roms (DLC count, latest update), selected or not.
        var op = Operations.EnqueueBulkRename([.. roms.Select(r => r.RomSource)], format, library,
            string.IsNullOrWhiteSpace(folderFormat) ? null : folderFormat);
        Track(op, roms);
    }, nameof(Rename));

    /// <summary>
    /// Renames the roms at or under <paramref name="paths"/> (what an import just added) with the saved templates, so
    /// they are named like the rest of the library. Null when no template is saved or no rom is there.
    /// </summary>
    public QueuedOperation? RenameAdded(IReadOnlyCollection<string> paths)
    {
        var format = Settings.Instance.RenameFormatString;
        if (Operations is null || string.IsNullOrWhiteSpace(format) || paths.Count == 0) return null;
        var added = Roms.Where(r => r.RomSource.Path is { } p && paths.Any(a => RomManagerShared.Utils.Volumes.IsUnder(p, a))).ToList();
        if (added.Count == 0) return null;
        var folderFormat = Settings.Instance.FolderRenameFormatString;
        var op = Operations.EnqueueBulkRename([.. added.Select(r => r.RomSource)], format, [.. Roms.Select(r => r.RomSource)],
            string.IsNullOrWhiteSpace(folderFormat) ? null : folderFormat);
        Track(op, added);
        return op;
    }

    /// <summary>This console's ROM folders (primary, extra and library-folder ones); empty for the all-consoles view.</summary>
    public virtual IReadOnlyList<string> LibraryRootFolders => [];

    /// <summary>Lets the console's view model add a folder to its ROM folders (Settings → ROM folders).</summary>
    protected virtual void AddRootFolder(string folder) { }

    /// <summary>The page of the console a row belongs to (on the all-consoles page, that console's page).</summary>
    protected virtual ConsoleViewModelBase OwnerOf(RomViewModel row) => this;

    private enum MoveTargetKind { Folder, Auto, SameDrive }

    // Each console's own folder (Auto: on the ROM's drive first; SameDrive: only there), then the console's other ROM
    // folders (drives, shares); "Other folder…" opens a picker. Folder null with kind Folder: cancelled.
    private async Task<(string? Folder, MoveTargetKind Kind)> ChooseMoveTargetAsync(IReadOnlyList<RomViewModel> roms)
    {
        var current = roms.Select(r => r.Path).ToList();
        var roots = LibraryRootFolders;
        var owners = roms.Select(OwnerOf).Distinct().ToList();
        var (folders, perConsole) = await Task.Run(() => (roots.Where(Directory.Exists)
            .Where(f => !current.All(p => p.StartsWith(Path.TrimEndingDirectorySeparator(f) + Path.DirectorySeparatorChar, FileUtils.PathComparison)))
            .ToList(), owners.Any(o => o.LibraryRootFolders.Count > 0)));
        // No console folder to pick from: straight to the folder picker.
        if (!perConsole && folders.Count == 0)
            return (await Dialogs.PickFolderAsync(Strings.Console_SelectTargetDirectory), MoveTargetKind.Folder);
        var choices = perConsole ? new List<string> { Strings.Console_MoveAuto, Strings.Console_MoveSameDrive } : [];
        choices.AddRange(folders);
        var choice = new ChooseFolderDialogViewModel(Strings.Console_Move, string.Format(Strings.Console_MoveToWhichFolder, DisplayName), choices);
        if (await Dialogs.ShowAsync(choice))
            return choice.Selected == Strings.Console_MoveAuto ? (null, MoveTargetKind.Auto)
                : choice.Selected == Strings.Console_MoveSameDrive ? (null, MoveTargetKind.SameDrive)
                : (choice.Selected, MoveTargetKind.Folder);
        if (!choice.PickOther) return (null, MoveTargetKind.Folder);
        return (await Dialogs.PickFolderAsync(Strings.Console_SelectTargetDirectory), MoveTargetKind.Folder);
    }

    /// <summary>
    /// Where a rom goes with "each console's folder": the ROM folder of its console that already holds it (it stays),
    /// else one on its drive (an existing one first), else (unless <paramref name="sameDriveOnly"/>) the console's
    /// first one. Null: it stays where it is.
    /// </summary>
    public static string? TargetFor(string path, IReadOnlyList<string> roots, bool sameDriveOnly)
    {
        if (roots.Count == 0 || path.Length == 0) return null;
        var onDrive = roots.Where(r => FileUtils.IsSameVolume(r, path)).ToList();
        if (roots.FirstOrDefault(r => RomManagerShared.Utils.Volumes.IsUnder(path, r)) is { } holding
            && (!sameDriveOnly || onDrive.Contains(holding, FileUtils.PathComparer)))
            return holding;
        if (onDrive.Count > 0) return onDrive.FirstOrDefault(Directory.Exists) ?? onDrive[0];
        return sameDriveOnly ? null : roots.FirstOrDefault(Directory.Exists) ?? roots[0];
    }

    [RelayCommand]
    private Task Move(IReadOnlyList<RomViewModel> roms) => GuardAsync(() => MoveAsync(roms), nameof(Move));

    private async Task MoveAsync(IReadOnlyList<RomViewModel> roms)
    {
        if (Operations is null || roms.Count == 0) return;
        var (target, kind) = await ChooseMoveTargetAsync(roms);
        List<(string Target, List<RomViewModel> Rows)> groups;
        var staying = 0;
        if (kind == MoveTargetKind.Folder)
        {
            if (target is null) return;
            groups = [(target, roms.ToList())];
        }
        else
        {
            // Each rom to its own console's folder: on the all-consoles page, the consoles differ.
            var owners = roms.Select(OwnerOf).Distinct().ToList();
            var assigned = await Task.Run(() =>
            {
                var rootsOf = owners.ToDictionary(o => o, o => o.LibraryRootFolders);
                return roms.Select(r => (Row: r, Target: TargetFor(r.Path, rootsOf[OwnerOf(r)], kind == MoveTargetKind.SameDrive))).ToList();
            });
            var moving = assigned.Where(a => a.Target is not null && !RomManagerShared.Utils.Volumes.IsUnder(a.Row.Path, a.Target)).ToList();
            staying = assigned.Count - moving.Count;
            groups = [.. moving.GroupBy(a => a.Target!, FileUtils.PathComparer).Select(g => (g.Key, g.Select(a => a.Row).ToList()))];
        }

        // Dry run first: the user sees every destination (folder structure kept) before anything moves.
        var previews = await Task.Run(() => groups.Select(g =>
        {
            var sources = g.Rows.Select(r => r.RomSource).ToList();
            return (g.Target, g.Rows, Sources: sources, Plan: new RomMover(g.Target).PreviewMoves(sources), Bytes: FileUtils.SizeOnDisk(sources));
        }).ToList());
        var changed = previews.SelectMany(p => p.Plan).Where(m => m.Changed).ToList();
        if (changed.Count == 0)
        {
            StatusMessage = staying > 0 ? string.Format(Strings.Console_MoveStaying, staying) : Strings.Console_NothingToMoveFilesAreAlreadyThere;
            return;
        }
        var where = kind switch
        {
            MoveTargetKind.Auto => Strings.Console_MoveEachConsoleFolder,
            MoveTargetKind.SameDrive => Strings.Console_MoveEachConsoleFolderSameDrive,
            _ => target!,
        };
        var message = string.Format(Strings.Console_MoveFileSTo, changed.Count, FileUtils.FormatFileSize(previews.Sum(p => p.Bytes)), where)
                      + (staying > 0 ? " " + string.Format(Strings.Console_MoveStaying, staying) : "");
        if (!await Dialogs.PreviewAsync(Strings.Console_Move, message,
                changed.Select(m => $"{m.SourcePath}  →  {m.DestinationPath}"), Strings.Console_Move))
            return;
        if (kind == MoveTargetKind.Folder)
        {
            // Outside every ROM folder, the next scan would drop the moved roms from the library.
            var inLibrary = LibraryRootFolders.Any(f => string.Equals(Path.TrimEndingDirectorySeparator(target!), Path.TrimEndingDirectorySeparator(f), FileUtils.PathComparison)
                || target!.StartsWith(Path.TrimEndingDirectorySeparator(f) + Path.DirectorySeparatorChar, FileUtils.PathComparison));
            if (!inLibrary && LibraryRootFolders.Count > 0
                && await Dialogs.ConfirmAsync(Strings.Console_Move, string.Format(Strings.Console_AddMoveTargetAsFolder, target, DisplayName), Strings.Main_AddFolder))
                AddRootFolder(target!);
        }
        foreach (var preview in previews.Where(p => p.Plan.Any(m => m.Changed)))
            Track(Operations.EnqueueMove(preview.Sources, preview.Target), preview.Rows);
    }

    [RelayCommand]
    private Task Delete(IReadOnlyList<RomViewModel> roms) => GuardAsync(() => DeleteAsync(roms), nameof(Delete));

    private async Task DeleteAsync(IReadOnlyList<RomViewModel> roms)
    {
        // One file can hold several roms (e.g. an NSP with a game and its update); delete per file.
        var paths = roms.Select(r => r.Path).Where(p => p.Length > 0).Distinct(FileUtils.PathComparer).ToList();
        var folders = await Task.Run(() => paths.Where(Directory.Exists).ToList());
        // A .cue/.gdi set goes to the trash with its tracks.
        var sets = roms.Where(r => r.Path.Length > 0 && !folders.Contains(r.Path, FileUtils.PathComparer)).Select(r => r.RomSource).ToList();
        var files = await Task.Run(() => paths.Except(folders, FileUtils.PathComparer)
            .Concat(sets.SelectMany(RomUtils.GetCompanionFiles).Where(File.Exists))
            .Distinct(FileUtils.PathComparer).ToList());
        if (files.Count == 0)
        {
            StatusMessage = folders.Count > 0 ? Strings.Console_FolderROMsAreNotDeletedFromHereRemoveTheFolderIn : Strings.Console_NothingToDelete;
            return;
        }
        var skipped = folders.Count == 0 ? "" : string.Format(Strings.Console_FolderROMSInTheSelectionAreSkipped, folders.Count);
        if (!await Dialogs.ConfirmAsync(Strings.Console_Delete, string.Format(Strings.Console_MoveFileToTheRecycleBinTrash, files.Count, skipped), Strings.Console_MoveToTrash))
            return;

        var deleted = new List<string>();
        try
        {
            await DeleteFilesAsync(files, deleted);
        }
        finally
        {
            // One removal for the whole batch: the view, the filter sets and the dashboard refresh once.
            var gone = deleted.ToHashSet(FileUtils.PathComparer);
            RemoveRows([.. Roms.Where(r => gone.Contains(r.Path))]);
            Operations?.NotifyFilesChanged("Delete", [.. roms.Select(r => r.RomSource)], [.. deleted.Select(p => new LibraryFileChange(p, null))]);
        }
    }

    private async Task DeleteFilesAsync(List<string> files, List<string> deleted)
    {
        List<(string Path, string Reason)> notTrashed = [];
        foreach (var path in files)
        {
            try
            {
                await Task.Run(() =>
                {
                    if (File.Exists(path)) Trash.MoveToTrash(path);
                });
                deleted.Add(path);
            }
            catch (Exception ex) { notTrashed.Add((path, ex.Message)); }
        }
        if (notTrashed.Count == 0)
        {
            StatusMessage = string.Format(Strings.Console_MovedFileToTheTrash, files.Count);
            return;
        }

        // No trash for these (network drive, USB stick, unsupported OS): only delete permanently when asked.
        if (!await Dialogs.ConfirmAsync(Strings.Console_DeletePermanently,
                string.Format(Strings.Console_FileSCouldNotBeMovedToTheTrashDeleteThemPermanen, notTrashed.Count, notTrashed[0].Reason),
                Strings.Console_DeletePermanently2))
        {
            StatusMessage = string.Format(Strings.Console_FileSKept, notTrashed.Count);
            return;
        }
        foreach (var (path, _) in notTrashed)
        {
            try
            {
                await Task.Run(() =>
                {
                    if (File.Exists(path)) File.Delete(path);
                });
                deleted.Add(path);
            }
            catch (Exception ex) { StatusMessage = string.Format(Strings.Console_DeleteFailed, ex.Message); }
        }
    }

    /// <summary>
    /// 1G1R: keeps one version of each game (Settings → region priority) and moves the others to a folder,
    /// after a preview. The move is an ordinary queued, undoable operation.
    /// </summary>
    [RelayCommand]
    private Task OneGameOneRom() => GuardAsync(OneGameOneRomAsync, nameof(OneGameOneRom));

    private async Task OneGameOneRomAsync()
    {
        if (Operations is null) return;
        var priority = RomManagerShared.Utils.Dat.OneGameOneRom.ParsePriority(Settings.Instance.RegionPriority);
        var library = Roms.Select(r => r.RomSource).ToList();
        var groups = await Task.Run(() => RomManagerShared.Utils.Dat.OneGameOneRom.Select(library, priority, GetDatIndexes()));
        if (groups.Count == 0)
        {
            StatusMessage = Strings.Console_1G1REveryGameHasASingleVersion;
            return;
        }
        var others = groups.SelectMany(g => g.Others).ToList();
        var lines = groups.SelectMany(g => new[] { string.Format(Strings.Console_Keep, g.Game, Path.GetFileName(g.Keep.Path)) }
            .Concat(g.Others.Select(o => string.Format(Strings.Console_Move2, Path.GetFileName(o.Path)))));
        if (!await Dialogs.PreviewAsync(Strings.Console_OneGameOneRomTitle,
                string.Format(Strings.Console_GameSHaveSeveralVersionsRegionPriorityOthersCoun, groups.Count, string.Join(", ", priority), others.Count),
                lines, Strings.Console_MoveOthers))
            return;
        if (await Dialogs.PickFolderAsync(Strings.Console_MoveTheOtherVersionsTo) is not { } target) return;
        var moving = new HashSet<object>(others, ReferenceEqualityComparer.Instance);
        var rows = Roms.Where(r => moving.Contains(r.RomSource)).ToList();
        Track(Operations.EnqueueMove(others, target), rows);
    }

    /// <summary>Lists which dumps a DAT confirmed and which it did not (bad dumps, hacks, or missing from the DAT).</summary>
    [RelayCommand]
    private Task Verify() => GuardAsync(async () =>
    {
        if ((await Task.Run(GetDatIndexes)).Count == 0)
        {
            StatusMessage = Strings.Console_NoDATForThisConsoleAddNoIntroOrRedumpDATsToTheDA;
            return;
        }
        var library = Roms.Select(r => r.RomSource).ToList();
        var result = await Task.Run(() => RomManagerShared.Utils.Dat.DatVerification.Compute(library));
        var total = result.Verified.Count + result.Unmatched.Count;
        await Dialogs.PreviewAsync(Strings.Console_Verify2,
            string.Format(Strings.Console_OfDumpSMatchADATEntryExactlyTheseDoNotABadOrModi, result.Verified.Count, total, result.Unmatched.Count),
            result.Unmatched.Select(r => $"{r.Titles?.FirstOrDefault()?.Value ?? "?"}  —  {r.Path}"), Strings.Console_Close, showCancel: false);
    }, nameof(Verify));

    /// <summary>Keeps one file of each set of identical roms and moves the other copies, after a preview (undoable).</summary>
    [RelayCommand]
    private Task ResolveDuplicates() => GuardAsync(ResolveDuplicatesAsync, nameof(ResolveDuplicates));

    private async Task ResolveDuplicatesAsync()
    {
        if (Operations is null) return;
        var library = Roms.Select(r => r.RomSource).ToList();
        var groups = await Task.Run(() => DuplicateDetector.FindExactCopies(library));
        if (groups.Count == 0)
        {
            StatusMessage = Strings.Console_NoDuplicateFiles;
            return;
        }
        var others = groups.SelectMany(g => g.Redundant).ToList();
        var lines = groups.SelectMany(g => new[] { string.Format(Strings.Console_Keep, g.Preferred.Titles?.FirstOrDefault()?.Value ?? g.GroupKey, g.Preferred.Path) }
            .Concat(g.Redundant.Select(o => string.Format(Strings.Console_Move2, o.Path))));
        if (!await Dialogs.PreviewAsync(Strings.Console_Duplicates2,
                string.Format(Strings.Console_RomSAreStoredMoreThanOnceSameTitleIDTypeAndVersi, groups.Count, others.Count),
                lines, Strings.Console_MoveCopies))
            return;
        if (await Dialogs.PickFolderAsync(Strings.Console_MoveTheDuplicateCopiesTo) is not { } target) return;
        var moving = new HashSet<object>(others, ReferenceEqualityComparer.Instance);
        Track(Operations.EnqueueMove(others, target), [.. Roms.Where(r => moving.Contains(r.RomSource))]);
    }

    /// <summary>Exports the rows that pass the current filters.</summary>
    [RelayCommand]
    private async Task ExportShown()
    {
        var rows = RomsView.Cast<RomViewModel>()
            .Select(r => ExportRow.From(r.Console.Length > 0 ? r.Console : ConsoleName, r.RomSource)).ToList();
        try
        {
            if (await Shell.ExportAsync(Dialogs, $"{ConsoleName}.csv", rows) is { } path)
                StatusMessage = string.Format(Strings.Console_ExportedRowsTo, rows.Count, path);
        }
        catch (Exception ex) { StatusMessage = string.Format(Strings.Console_ExportFailed, ex.Message); }
    }

    /// <summary>Conversions that apply to some of <paramref name="roms"/> and whose program is present.</summary>
    public static IReadOnlyList<ConversionTool> AvailableConversions(IReadOnlyList<RomViewModel> roms) =>
        [.. ConversionTools.All.Where(t => roms.Any(r => t.Accepts(r.Path)) && File.Exists(Settings.Instance.ToolPath(t)))];

    /// <summary>
    /// Queues a conversion of the selected files (originals are kept). The program is pinned to its SHA-256 on first
    /// use; if it changed since, the user confirms before it runs.
    /// </summary>
    public Task ConvertAsync(ConversionTool tool, IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (Operations is null) return;
        var exe = Settings.Instance.ToolPath(tool);
        try
        {
            if (ToolPins.Default is { } pins && File.Exists(exe))
            {
                if (await Task.Run(() => pins.Check(exe)) == ToolPinStatus.Changed
                    && !await Dialogs.ConfirmAsync(Strings.Console_ToolChangedTitle, string.Format(Strings.Console_ToolChanged, tool.DisplayName, exe), Strings.Console_RunAnyway))
                    return;
                await Task.Run(() => pins.Pin(exe));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Convert] {exe}: cannot check the program: {ex.Message}");
            StatusMessage = string.Format(Strings.Console_Error, ex.Message);
            return;
        }
        Track(Operations.EnqueueConvert([.. roms.Select(r => r.RomSource)], tool, exe), roms);
    }, "Convert");

    /// <summary>
    /// Starts the emulator configured for the rom's console (Settings → Emulators). When none is set, offers to pick
    /// the program now (saved with the default arguments).
    /// </summary>
    [RelayCommand]
    private Task LaunchInEmulator(IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (roms.FirstOrDefault() is not { } rom) return;
        var console = rom.Console.Length > 0 ? rom.Console : ConsoleName;
        if (!Settings.Instance.Emulators.TryGetValue(console, out var emulator) || string.IsNullOrWhiteSpace(emulator.Path))
        {
            AppLog.Info($"[Emulator] No emulator set for {console}");
            StatusMessage = string.Format(Strings.Console_NoEmulatorSetForAddOneInSettingsEmulators, console);
            if (!await Dialogs.ConfirmAsync(Strings.Console_EmulatorTitle, string.Format(Strings.Console_NoEmulatorChoose, console), Strings.Console_ChooseEmulator)
                || await Dialogs.PickFileAsync(string.Format(Strings.Settings_EmulatorFor, DisplayName), Strings.Settings_Programs,
                    Strings.Settings_Exe, "*") is not { } exe)
                return;
            emulator = new EmulatorSettings { Path = exe };
            Settings.Instance.Emulators[console] = emulator;
            Settings.Instance.Save();
            AppLog.Info($"[Emulator] {console}: set to {exe}");
        }
        try
        {
            EmulatorLauncher.Launch(emulator.Path, emulator.Arguments, rom.Path);
            AppLog.Info($"[Emulator] Started {emulator.Path} for {rom.Path}");
            StatusMessage = string.Format(Strings.Console_StartedEmulator, Path.GetFileNameWithoutExtension(emulator.Path), rom.Title);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Emulator] {emulator.Path} for {rom.Path}: {ex.Message}");
            StatusMessage = string.Format(Strings.Console_CouldNotStartTheEmulator, ex.Message);
            await Dialogs.ShowAsync(new ConfirmDialogViewModel(Strings.Console_EmulatorTitle, StatusMessage, Strings.Console_Close, showCancel: false));
        }
    }, nameof(LaunchInEmulator));

    /// <summary>CRC32, MD5 and SHA1 of the selected files, shown when done and kept with the library.</summary>
    [RelayCommand]
    private void CalculateHashes(IReadOnlyList<RomViewModel> roms)
    {
        if (Operations is null || roms.Count == 0) return;
        var op = Operations.EnqueueHashCalculation([.. roms.Select(r => r.RomSource)], hashed =>
            Dispatcher.UIThread.Post(() => _ = GuardAsync(async () =>
            {
                // One line per file: a .cue/.gdi set or a game folder has several.
                var lines = hashed.Where(r => r.Hashes is { Count: > 0 })
                    .SelectMany(r => r.Hashes!.Where(h => h.Description == "Local")
                        .GroupBy(h => (h.Filename, h.Extension))
                        .Select(f => $"{f.Key.Filename}{(string.IsNullOrEmpty(f.Key.Extension) ? "" : "." + f.Key.Extension)}  "
                            + string.Join("  ", f.GroupBy(h => h.Type).Select(g => $"{g.Key}: {g.Last().Value}"))))
                    .ToList();
                await Dialogs.PreviewAsync(Strings.Console_Hashes,
                    string.Format(Strings.Console_HashedFiles, hashed.Count(r => r.Hashes is { Count: > 0 }), hashed.Count), lines, Strings.Console_Close, showCancel: false);
            }, nameof(CalculateHashes))));
        Track(op, roms);
    }

    /// <summary>
    /// Hashes the selected files and checks them against the console's DATs: which are good dumps (and of what), which
    /// no DAT lists. Works for disc images too, which the scan does not hash by default.
    /// </summary>
    [RelayCommand]
    private Task VerifySelection(IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (Operations is null || roms.Count == 0) return;
        var indexes = await Task.Run(GetDatIndexes);
        if (indexes.Count == 0)
        {
            StatusMessage = Strings.Console_NoDATForThisConsoleAddNoIntroOrRedumpDATsToTheDA;
            return;
        }
        var files = roms.Select(r => r.RomSource).Where(r => !r.IsFolderFormat || SplitFile.IsFolderPart(r.Path ?? "")).DistinctBy(r => r.Path, FileUtils.PathComparer).ToList();
        var op = Operations.EnqueueHashCalculation(files, hashed => Dispatcher.UIThread.Post(() => _ = GuardAsync(async () =>
        {
            var checks = hashed.Select(r => RomManagerShared.Utils.Dat.DatVerifier.Verify(r, indexes)).ToList();
            var good = checks.Count(c => c.Verdict == RomManagerShared.Utils.Dat.DatVerdict.Verified);
            AppLog.Info($"[{ConsoleName}] Verified {good} of {checks.Count} file(s) against DATs");
            await Dialogs.ShowAsync(new TableDialogViewModel(Strings.Console_Verify2,
                string.Format(Strings.Console_VerifiedSelection, good, checks.Count),
                [Strings.Console_ColumnFile, Strings.Console_ColumnResult, Strings.Console_ColumnDatEntry],
                [.. checks.Select(c => (IReadOnlyList<string>)[Path.GetFileName(c.Rom.Path ?? ""), c.Verdict switch
                {
                    RomManagerShared.Utils.Dat.DatVerdict.Verified => Strings.Console_GoodDump,
                    RomManagerShared.Utils.Dat.DatVerdict.NotInDat when c.Misses.Count > 0 =>
                        string.Format(Strings.Console_TracksNotInDat, string.Join(", ", c.Misses)),
                    RomManagerShared.Utils.Dat.DatVerdict.NotInDat => Strings.Console_NotInDat,
                    _ => Strings.Console_NotHashed,
                }, c.Match?.Game ?? ""])]));
        }, nameof(VerifySelection))));
        Track(op, roms);
    }, nameof(VerifySelection));

    /// <summary>Writes an .m3u playlist listing the selected discs (one folder), named after the game (undoable).</summary>
    [RelayCommand]
    private void CreatePlaylist(IReadOnlyList<RomViewModel> roms)
    {
        if (Operations is null) return;
        var discs = roms.Where(r => !r.RomSource.IsFolderFormat && r.RomSource.Path is not null).ToList();
        if (RomManagerShared.Utils.Disc.M3uPlaylist.Plan(discs.Select(r => r.RomSource.Path!)) is not { } plan)
        {
            StatusMessage = Strings.Console_PlaylistNeedsDiscs;
            return;
        }
        var op = Operations.EnqueueCreatePlaylist(plan.Path, plan.Entries, [.. discs.Select(r => r.RomSource)]);
        // The discs now group as one game.
        Track(op, discs, RegroupRows);
        StatusMessage = string.Format(Strings.Console_PlaylistCreating, Path.GetFileName(plan.Path), plan.Entries.Count);
    }

    /// <summary>Moves each selected game with its updates and DLC into a folder named after the game (undoable).</summary>
    [RelayCommand]
    private Task GroupByGame(IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (Operations is null || roms.Count == 0) return;
        // A selected title takes all its roms along (the game's updates and DLC, or the updates and DLC of a title
        // whose game is not there), selected or not. Another region's DLC is another title.
        var library = Roms.Select(r => r.RomSource).ToList();
        var picked = roms.Select(r => r.RomSource).ToList();
        var ids = picked.Select(r => RomRelations.BaseTitleId(r.TitleID)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var selected = picked
            .SelectMany(r => r is Game g ? [g, .. g.Updates ?? [], .. g.DLCs ?? []] : new[] { r })
            .Concat(library.Where(r => RomRelations.BaseTitleId(r.TitleID) is { } id && ids.Contains(id)))
            .Distinct().ToList();
        // The folder gets the title folder template's name (game name, latest update, DLC count, no game).
        var template = Settings.Instance.FolderRenameFormatString is { Length: > 0 } t ? t : FileRenamer.DefaultFolderTemplate;
        string? FolderName(IReadOnlyList<Rom> title) => FileRenamer.GenerateFolderName(FileRenamer.TitleRoms(title, library), template);
        // Titles in a console's installed layout (Vita app/patch/addcont) go into a per-game folder, the layout inside
        // it; every folder of a selected title goes, selected or not.
        var (plan, folders) = await Task.Run(() => (RomGrouping.Plan(selected, library, FolderName),
            FolderLayouts.PlanGroupByGame(selected, FolderName)));
        var moving = folders.Where(f => f.WillMove).ToList();
        if (plan.Count == 0 && moving.Count == 0)
        {
            StatusMessage = Strings.Console_NothingToGroup;
            return;
        }
        if (!await Dialogs.PreviewAsync(Strings.Console_GroupByGame,
                string.Format(Strings.Console_GroupByGameSummary, plan.Count + moving.Count),
                plan.Select(p => $"{p.Rom.Path}  →  {p.Destination}").Concat(moving.Select(f => $"{f.From}  →  {f.To}")),
                Strings.Console_Move))
            return;
        if (plan.Count > 0) Track(Operations.EnqueueGroupByGame(plan, library), roms);
        if (moving.Count > 0)
            Track(Operations.EnqueueFolderMoves(moving, library, $"Group {moving.Count} folder(s) by game", "One folder per game"), roms);
    }, nameof(GroupByGame));

    /// <summary>
    /// Gives title folders in a console's installed layout the name the console expects (Vita: the title ID, the DLC
    /// label from the content ID), after a preview; undoable. Repairs folders renamed by hand, another tool or an
    /// older version of the app.
    /// </summary>
    [RelayCommand]
    private Task FixFolderNames(IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (Operations is null || roms.Count == 0) return;
        var library = Roms.Select(r => r.RomSource).ToList();
        var plan = await Task.Run(() => FolderLayouts.PlanNameFixes(roms.Select(r => r.RomSource)));
        if (plan.Count == 0)
        {
            StatusMessage = Strings.Console_NoFolderNamesToFix;
            return;
        }
        var moving = plan.Where(m => m.WillMove).ToList();
        if (!await Dialogs.PreviewAsync(Strings.ConsoleView_FixFolderNames,
                string.Format(Strings.Console_FixFolderNamesSummary, moving.Count, plan.Count - moving.Count),
                plan.Select(m => m.WillMove ? $"{m.From}  →  {Path.GetFileName(m.To)}" : $"{m.From}  ({m.Skip})"),
                Strings.Rename_Rename) || moving.Count == 0)
            return;
        Track(Operations.EnqueueFolderMoves(moving, library, $"Fix {moving.Count} folder name(s)", "Folder names the console expects"), roms);
    }, nameof(FixFolderNames));

    /// <summary>Saves the selected rows as CSV or JSON (the same columns as Library → Export).</summary>
    [RelayCommand]
    private async Task ExportSelection(IReadOnlyList<RomViewModel> roms)
    {
        if (roms.Count == 0) return;
        var rows = roms.Select(r => ExportRow.From(r.Console.Length > 0 ? r.Console : ConsoleName, r.RomSource)).ToList();
        try
        {
            if (await Shell.ExportAsync(Dialogs, $"{DisplayName} selection.csv", rows) is { } path)
                StatusMessage = string.Format(Strings.Console_ExportedRowsTo, rows.Count, path);
        }
        catch (Exception ex) { StatusMessage = string.Format(Strings.Console_ExportFailed, ex.Message); }
    }

    /// <summary>The rows of the selected games' updates and DLC and of the selected updates'/DLC's games.</summary>
    public IReadOnlyList<RomViewModel> RelatedRows(IReadOnlyList<RomViewModel> roms)
    {
        var related = roms.Select(r => r.RomSource).SelectMany(r => r switch
        {
            Game g => (IEnumerable<Rom>)[.. g.Updates ?? [], .. g.DLCs ?? []],
            Update { RelatedGame: { } g } => [g, .. g.Updates ?? [], .. g.DLCs ?? []],
            DLC { RelatedGame: { } g } => [g, .. g.Updates ?? [], .. g.DLCs ?? []],
            _ => [],
        }).ToHashSet(ReferenceEqualityComparer.Instance);
        var selected = roms.ToHashSet(ReferenceEqualityComparer.Instance);
        return [.. Roms.Where(r => related.Contains(r.RomSource) && !selected.Contains(r))];
    }

    [RelayCommand]
    private Task ViewProperties(IReadOnlyList<RomViewModel> roms) =>
        roms.FirstOrDefault() is { } r ? GuardAsync(() => Dialogs.ShowPropertiesAsync(r, _images, ShowRom), nameof(ViewProperties)) : Task.CompletedTask;

    public void RunAction(IConsoleRomAction action, IReadOnlyList<RomViewModel> roms)
    {
        if (Operations is null) return;
        try { Track(Operations.EnqueueAction(action, [.. roms.Select(r => r.RomSource)]), roms); }
        catch (Exception ex)
        {
            StatusMessage = string.Format(Strings.Console_ActionFailed, ex.Message);
            AppLog.Warn($"[Action] '{action.Name}' failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Rebuilds the affected rows once the operation ends (in any way: a failed or cancelled move may have moved
    /// some files), so paths and names refresh. An operation that finished before we subscribed is handled too.
    /// </summary>
    // Operations of this page that have not finished. While any runs, a folder change does not start a rescan (it
    // would read files the operation is about to move: on a network share the move then fails with "access denied");
    // the page rescans once they are done.
    private int _activeOperations;
    private bool _rescanWhenIdle;

    /// <summary>Rescans now, or once this page's running operations are done.</summary>
    protected void RescanWhenIdle()
    {
        if (Volatile.Read(ref _activeOperations) > 0) _rescanWhenIdle = true;
        else if (!IsLoading && !IsDisposed) _ = LoadData();
    }

    private void Track(QueuedOperation op, IReadOnlyList<RomViewModel> roms, Action? onFinished = null)
    {
        OperationQueued?.Invoke();
        var rows = roms.ToList();
        var queue = Operations!.Queue;
        var finished = 0;
        Interlocked.Increment(ref _activeOperations);

        void Finish()
        {
            if (Interlocked.Exchange(ref finished, 1) == 1) return;
            queue.OperationStateChanged -= OnChanged;
            var idle = Interlocked.Decrement(ref _activeOperations) == 0;
            Dispatcher.UIThread.Post(() =>
            {
                foreach (var row in rows) ReplaceRow(row);
                onFinished?.Invoke();
                if (idle && _rescanWhenIdle)
                {
                    _rescanWhenIdle = false;
                    RescanWhenIdle();
                }
            });
        }

        void OnChanged(QueuedOperation changed)
        {
            if (changed.Id == op.Id && changed.IsFinished) Finish();
        }

        queue.OperationStateChanged += OnChanged;
        if (op.IsFinished) Finish();
    }
}
