namespace AvaloniaUI.ViewModels;

// Save data: find, open, back up and restore a game's saves. File work runs off the UI thread with values read
// from Settings beforehand (Settings is only touched on the UI thread).
public abstract partial class ConsoleViewModelBase
{
    /// <summary>The emulator configured for the row's console (Settings → Emulators), or null.</summary>
    public static string? EmulatorPathFor(RomViewModel rom, string consoleName) =>
        Settings.Instance.Emulators.GetValueOrDefault(rom.Console.Length > 0 ? rom.Console : consoleName)?.Path;

    /// <summary>Saves of a row, looked up with its console's emulator (Settings → Emulators).</summary>
    public static IReadOnlyList<SaveLocation> FindSaves(RomViewModel rom, string consoleName) =>
        FindSaves(rom, consoleName, EmulatorPathFor(rom, consoleName));

    /// <summary>Saves of a row with an emulator path read beforehand (safe off the UI thread).</summary>
    public static IReadOnlyList<SaveLocation> FindSaves(RomViewModel rom, string consoleName, string? emulator)
    {
        var console = rom.Console.Length > 0 ? rom.Console : consoleName;
        try { return SaveData.Find(console, rom.RomSource, emulator); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[Saves] {rom.Path}: {ex.Message}");
            return [];
        }
    }

    /// <summary>Where save backups go: &lt;base folder&gt;/SaveBackups/&lt;console&gt;/.</summary>
    public string SaveBackupFolder(RomViewModel rom) =>
        Path.Combine(RomManagerConfiguration.UnderBase("SaveBackups"), rom.Console.Length > 0 ? rom.Console : ConsoleName);

    private static string Stamp() => DateTime.Now.ToString("yyyy-MM-dd HHmmss", System.Globalization.CultureInfo.InvariantCulture);

    [RelayCommand]
    private Task OpenSaveFolder(IReadOnlyList<RomViewModel> roms) => GuardAsync(async () =>
    {
        if (roms.FirstOrDefault() is not { } rom) return;
        var emulator = EmulatorPathFor(rom, ConsoleName);
        var saves = await Task.Run(() => FindSaves(rom, ConsoleName, emulator));
        if (saves.Count == 0)
        {
            StatusMessage = string.Format(Strings.Console_NoSavesFound, rom.Title);
            return;
        }
        Shell.RevealInExplorer(saves[0].Path);
    }, nameof(OpenSaveFolder));

    /// <summary>Zips each selected game's saves into the backup folder (one zip per game, dated).</summary>
    [RelayCommand]
    private async Task BackupSaves(IReadOnlyList<RomViewModel> roms)
    {
        if (roms.Count == 0) return;
        int done = 0;
        string? folder = null;
        // Snapshot of what the background work needs (Settings and folders are read here).
        var work = roms.Select(r => (Rom: r, Emulator: EmulatorPathFor(r, ConsoleName), Folder: SaveBackupFolder(r))).ToList();
        try
        {
            await Task.Run(() =>
            {
                foreach (var (rom, emulator, backupFolder) in work)
                {
                    var saves = FindSaves(rom, ConsoleName, emulator);
                    if (saves.Count == 0) continue;
                    folder = backupFolder;
                    var name = FileRenamer.SanitizeFileName($"{rom.Title} {Stamp()}.zip");
                    SaveData.Backup(saves, Path.Combine(backupFolder, name));
                    done++;
                    AppLog.Info($"[Saves] Backed up {saves.Count} save location(s) of {rom.Title} to {Path.Combine(backupFolder, name)}");
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AppLog.Warn($"[Saves] Backup failed: {ex.Message}");
            StatusMessage = string.Format(Strings.Console_Error, ex.Message);
            return;
        }
        catch (Exception ex)
        {
            AppLog.Error("[Saves] Backup failed", ex);
            OnCommandFailed(ex);
            return;
        }
        StatusMessage = done == 0 ? Strings.Console_NoSavesToBackUp : string.Format(Strings.Console_SavesBackedUp, done, folder);
        if (done > 0 && folder is not null) Shell.RevealInExplorer(folder);
    }

    /// <summary>Puts a backup back after showing where it goes; the current saves are backed up first.</summary>
    [RelayCommand]
    private async Task RestoreSaves(IReadOnlyList<RomViewModel> roms)
    {
        if (roms.FirstOrDefault() is not { } rom) return;
        try
        {
            if (await Dialogs.PickFileAsync(Strings.Console_RestoreSaves, Strings.Console_SaveBackups, "zip") is not { } zip) return;
            try
            {
                var targets = await Task.Run(() => SaveData.Contents(zip));
                if (!await Dialogs.PreviewAsync(Strings.Console_RestoreSaves, string.Format(Strings.Console_RestoreSavesSummary, rom.Title),
                        targets.Select(t => t.Path), Strings.Console_Restore))
                    return;
                var emulator = EmulatorPathFor(rom, ConsoleName);
                var backup = Path.Combine(SaveBackupFolder(rom), FileRenamer.SanitizeFileName($"{rom.Title} before restore {Stamp()}.zip"));
                var console = rom.Console.Length > 0 ? rom.Console : ConsoleName;
                // Only the game's own save locations (emulator folders, saves next to the ROM) may be written;
                // everything the backup would overwrite is zipped first.
                await Task.Run(() => SaveData.Restore(zip, SaveData.AllowedTargets(console, rom.RomSource, emulator), backup));
                AppLog.Info($"[Saves] Restored {zip} for {rom.Title}");
                StatusMessage = string.Format(Strings.Console_SavesRestored, rom.Title);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppLog.Warn($"[Saves] Restore of {zip} failed: {ex.Message}");
                StatusMessage = string.Format(Strings.Console_Error, ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("[Saves] Restore failed", ex);
            OnCommandFailed(ex);
        }
    }
}
