using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared.Base.Database;
using RomManagerShared.Utils;

namespace RomManagerShared.Base;

/// <summary>
/// Core service that creates <see cref="QueuedOperation"/> instances for all
/// ROM management tasks. Keeps operation creation logic testable and out of the UI.
/// </summary>
public sealed class RomOperationService
{
    private readonly OperationQueue _queue;
    private readonly IServiceProvider _services;

    public OperationQueue Queue => _queue;

    private readonly OperationJournal? _journal;
    private readonly ConcurrentDictionary<int, Guid> _journalOps = [];

    public RomOperationService(OperationQueue queue, IServiceProvider services, OperationJournal? journal = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _journal = journal;
        _queue.OperationsCleared += ops =>
        {
            // Clearing the list forgets the undo history too, except for operations that stopped halfway (failed
            // or cancelled with files already moved): those stay in the journal and come back after a restart.
            foreach (var op in ops)
            {
                if (!_journalOps.TryRemove(op.Id, out var id)) continue;
                if (op.State is OperationState.Failed or OperationState.Cancelled && op.HasUndoableChanges) continue;
                _journal?.Remove(id);
            }
        };
    }

    // ── Rename ────────────────────────────────────────────────────────────

    /// <summary>
    /// Enqueue a rename operation for a single ROM using the given format template.
    /// Supports undo (reverts to the original file or folder name), also after a restart.
    /// </summary>
    public QueuedOperation EnqueueRename(Rom rom, string formatString) =>
        EnqueuePathOperation([rom], $"Rename: {Path.GetFileName(rom.Path)}", $"Rename using template: {formatString}", "Rename",
            async ct =>
            {
                var results = await FileRenamer.RenameFilesAsync([rom], formatString, AppLog.For<FileRenamer>(), ct);
                var result = results.FirstOrDefault();
                if (result is not null && !result.Success)
                    throw new InvalidOperationException(result.ErrorMessage ?? "Rename failed");
                return null;
            });

    /// <summary>
    /// Enqueue a bulk rename operation for multiple ROMs.
    /// Supports undo (reverts all renames).
    /// </summary>
    public QueuedOperation EnqueueBulkRename(IReadOnlyList<Rom> roms, string formatString) =>
        EnqueuePathOperation(roms, $"Rename {roms.Count} ROM(s)", $"Rename using template: {formatString}", "Rename",
            async ct =>
            {
                var results = await FileRenamer.RenameFilesAsync(roms, formatString, AppLog.For<FileRenamer>(), ct);
                return Summarise("Rename", "renamed", results.Count(r => r.Success && r.Changed),
                    [.. results.Where(r => !r.Success).Select(r => (r.SourcePath, r.ErrorMessage))]);
            });

    // ── Move ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Enqueue a move operation that relocates ROMs to a target directory.
    /// Supports undo (moves files back to their original locations).
    /// </summary>
    public QueuedOperation EnqueueMove(IReadOnlyList<Rom> roms, string targetRoot, string? commonSourceRoot = null) =>
        EnqueuePathOperation(roms,
            $"Move {roms.Count} ROM(s) → {Path.GetFileName(targetRoot.TrimEnd(Path.DirectorySeparatorChar))}",
            $"Move to: {targetRoot}", "Move",
            async ct =>
            {
                var results = await new RomMover(targetRoot).MoveFilesAsync(roms, commonSourceRoot, ct);
                return Summarise("Move", "moved", results.Count(r => r.Success && r.Changed),
                    [.. results.Where(r => !r.Success).Select(r => (r.SourcePath, r.ErrorMessage))]);
            });

    // ── Group by game ─────────────────────────────────────────────────────

    /// <summary>
    /// Puts each game and its updates and DLC into a folder named after the game (<see cref="RomGrouping"/>).
    /// <paramref name="library"/> is every rom of the console, so roms sharing a moved file follow it. Undoable.
    /// </summary>
    public QueuedOperation EnqueueGroupByGame(IReadOnlyList<(Rom Rom, string Destination)> plan, IReadOnlyList<Rom> library)
    {
        var moving = plan.Where(p => p.Rom.Path is not null).Select(p => p.Rom.Path!).ToHashSet(FileUtils.PathComparer);
        var affected = library.Where(r => r.Path is not null && moving.Contains(r.Path)).ToList();
        return EnqueuePathOperation(affected, $"Group {plan.Count} file(s) by game", "One folder per game", "Move",
            ct => Task.Run(() =>
            {
                var (moved, failed) = RomGrouping.Execute(plan, library, ct);
                return Summarise("Group", "moved", moved, failed);
            }, ct));
    }

    // ── Import ("Add to library") ─────────────────────────────────────────

    /// <summary>
    /// Moves or copies the planned files into the library folder (<see cref="LibraryImport"/>). Undo moves them back
    /// (journaled, also after a restart) or deletes the copies.
    /// </summary>
    public QueuedOperation EnqueueImport(IReadOnlyList<Library.ImportItem> plan, Library.ImportMode mode)
    {
        var count = plan.Count(i => i.WillChange);
        var name = $"{(mode == Library.ImportMode.Copy ? "Copy" : "Move")} {count} item(s) into the library";
        Library.ImportResult? result = null;
        JournalEntry? entry = null;
        QueuedOperation? op = null;
        op = new QueuedOperation
        {
            Name = name,
            Description = string.Join(", ", plan.Where(i => i.WillChange).Select(i => i.Console!.DisplayName).Distinct()),
            Category = "Import",
            ExecuteAsync = async (ct, progress) =>
            {
                // Import catches cancellation itself and returns what it did so far, so that part can be undone.
                result = await Task.Run(() => Library.LibraryImport.Execute(plan, mode, progress, ct), CancellationToken.None);
                op!.HasUndoableChanges = result.Undo.Count > 0 || result.Created.Count > 0;
                if (result.Undo.Count > 0 && _journal is not null)
                {
                    entry = _journal.Add(name, "Import", [.. result.Undo]);
                    _journalOps[op!.Id] = entry.Id;
                }
                if (result.Cancelled)
                {
                    AppLog.Info($"[Import] Cancelled after {result.Done} item(s).");
                    throw new OperationCanceledException(ct);
                }
                op!.Warning = Summarise("Import", mode == Library.ImportMode.Copy ? "copied" : "moved", result.Done,
                    [.. result.Failed.Select(f => (f.Path, (string?)f.Error))]);
            },
            UndoAsync = ct => Task.Run(() =>
            {
                if (result is null) return;
                ApplyRestorePlan(result.Undo, ct);
                Library.LibraryImport.DeleteCreated(result.Created);
                if (entry is not null) _journal?.Remove(entry.Id);
            }, ct),
        };
        return _queue.Enqueue(op);
    }

    // Logs the outcome. Everything failed: throws (the operation fails). Some failed: the operation's warning.
    private static string? Summarise(string kind, string verb, int ok, IReadOnlyList<(string Path, string? Error)> failed)
    {
        if (failed.Count == 0)
        {
            AppLog.Info($"[{kind}] Done: {ok} {verb}.");
            return null;
        }
        foreach (var (path, error) in failed) AppLog.Warn($"[{kind}] {path}: {error}");
        var first = $"{Path.GetFileName(failed[0].Path)}: {failed[0].Error}";
        if (ok == 0)
            throw new InvalidOperationException($"All {failed.Count} failed ({first})");
        return $"{failed.Count} of {ok + failed.Count} failed ({first})";
    }

    // Rename and move share undo: remember where every rom was, journal the moves that put it back.
    private QueuedOperation EnqueuePathOperation(IReadOnlyList<Rom> roms, string name, string description,
        string category, Func<CancellationToken, Task<string?>> execute)
    {
        var originalPaths = roms.Select(r => (r, r.Path)).ToList(); // not a dictionary: Rom equality depends on Path
        JournalEntry? entry = null;
        QueuedOperation? op = null;

        op = new QueuedOperation
        {
            Name = name,
            Description = description,
            Category = category,
            ExecuteAsync = async (ct, progress) =>
            {
                try
                {
                    op!.Warning = await execute(ct);
                }
                finally
                {
                    // Also after a partial failure or a cancel: whatever did move can be put back.
                    var plan = BuildRestorePlan(originalPaths);
                    op!.HasUndoableChanges = plan.Count > 0;
                    if (plan.Count > 0 && _journal is not null)
                    {
                        entry = _journal.Add(name, category, plan);
                        _journalOps[op!.Id] = entry.Id;
                    }
                    await RekeyOverridesAsync([.. plan.Select(m => new PathMove(m.To, m.From, m.IsDirectory))]);
                    NotifyFilesChanged(category, roms, [.. plan.Select(m => new LibraryFileChange(m.To, m.From))]);
                }
                progress.Report(100);
            },
            UndoAsync = async ct =>
            {
                var plan = BuildRestorePlan(originalPaths);
                await Task.Run(() => RestorePaths(originalPaths, ct), ct);
                if (entry is not null) _journal?.Remove(entry.Id);
                await RekeyOverridesAsync(plan);
                NotifyFilesChanged(category, roms, [.. plan.Select(m => new LibraryFileChange(m.From, m.To))]);
            },
        };
        return _queue.Enqueue(op);
    }

    // Metadata overrides of roms without a title ID are keyed by path: they follow the files (best effort).
    private async Task RekeyOverridesAsync(IReadOnlyList<PathMove> moves)
    {
        if (moves.Count == 0) return;
        try
        {
            using var scope = _services.CreateScope();
            if (scope.ServiceProvider.GetService<AppDbContext>() is not { } db) return;
            await new Library.MetadataOverrideStore(db).RekeyPathsAsync(moves, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn($"[Overrides] Could not move metadata overrides with their files: {ex.Message}");
        }
    }

    /// <summary>Tells plugins (<see cref="ILibraryHooks.OnFilesChangedAsync"/>) about renamed, moved or deleted files, in the background.</summary>
    public void NotifyFilesChanged(string category, IReadOnlyList<Rom> roms, IReadOnlyList<LibraryFileChange> files)
    {
        if (files.Count == 0 || _services.GetService<PluginManager>() is not { Plugins.Count: > 0 } plugins) return;
        var kind = category switch
        {
            "Rename" => LibraryFileChangeKind.Renamed,
            "Delete" => LibraryFileChangeKind.Deleted,
            _ => LibraryFileChangeKind.Moved,
        };
        var consoles = roms.Select(r => ConsoleModules.ConsoleOf(r.GetType())).Distinct().ToList();
        var console = consoles is [{ } only] ? ConsoleModules.Describe(only).Id : "";
        _ = Task.Run(() => plugins.NotifyFilesChangedAsync(new LibraryFilesChanged(console, kind, files)));
    }

    /// <summary>Re-adds journaled operations from earlier sessions to the queue as undoable.</summary>
    public void RestoreJournal()
    {
        if (_journal is null) return;
        foreach (var entry in _journal.Entries)
        {
            var op = new QueuedOperation
            {
                Name = entry.Name,
                Description = "From an earlier session",
                Category = entry.Category,
                ExecuteAsync = (_, _) => Task.CompletedTask,
                UndoAsync = async ct =>
                {
                    await Task.Run(() => ApplyRestorePlan(entry.Undo, ct), ct);
                    _journal.Remove(entry.Id);
                    if (entry.Category is "Rename" or "Move") await RekeyOverridesAsync(entry.Undo);
                },
            };
            _journalOps[op.Id] = entry.Id;
            _queue.AddCompleted(op, entry.CompletedAt);
        }
    }

    /// <summary>
    /// The moves that put every changed rom back. Each file or folder appears once; folder-format roms
    /// move as their whole folder, never just the marker file the parser opened.
    /// </summary>
    public static List<PathMove> BuildRestorePlan(IEnumerable<(Rom Rom, string? Original)> originalPaths)
    {
        var plan = new List<PathMove>();
        var units = originalPaths
            .Where(p => p.Original is not null && p.Rom.Path is not null && p.Rom.Path != p.Original)
            .GroupBy(p => p.Rom.IsFolderFormat ? RomUtils.GetRomBaseFolder(p.Rom) : p.Rom.Path!, FileUtils.PathComparer);
        foreach (var unit in units)
        {
            var (rom, original) = unit.First();
            if (rom.IsFolderFormat && !string.Equals(unit.Key, rom.Path, FileUtils.PathComparison))
            {
                // The marker file's path inside the folder is the same before and after the move.
                var inside = Path.GetRelativePath(unit.Key, rom.Path!);
                var originalFolder = original![..^inside.Length].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                plan.Add(new PathMove(unit.Key, originalFolder, true));
            }
            else
            {
                plan.Add(new PathMove(unit.Key, original!, Directory.Exists(unit.Key)));
            }
        }
        return plan;
    }

    /// <summary>Moves files and folders back. Entries whose current location no longer exists are skipped.</summary>
    public static void ApplyRestorePlan(IEnumerable<PathMove> plan, CancellationToken ct = default)
    {
        foreach (var move in plan)
        {
            ct.ThrowIfCancellationRequested();
            if (move.IsDirectory ? !Directory.Exists(move.From) : !File.Exists(move.From))
            {
                AppLog.Warn($"[Undo] '{move.From}' is gone; not restoring it to '{move.To}'.");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
            if (move.IsDirectory) RomMover.MoveDirectoryVerified(move.From, move.To, ct);
            else File.Move(move.From, move.To);
        }
    }

    /// <summary>Undo for rename/move: applies <see cref="BuildRestorePlan"/> and points every rom back.</summary>
    public static void RestorePaths(IEnumerable<(Rom Rom, string? Original)> originalPaths, CancellationToken ct = default)
    {
        var list = originalPaths.ToList();
        var plan = BuildRestorePlan(list);
        ApplyRestorePlan(plan, ct);
        foreach (var (rom, original) in list)
        {
            if (rom.Path is null || original is null) continue;
            var move = plan.FirstOrDefault(m => m.IsDirectory
                ? rom.Path.StartsWith(m.From + Path.DirectorySeparatorChar, FileUtils.PathComparison)
                : string.Equals(rom.Path, m.From, FileUtils.PathComparison));
            if (move is null) continue;
            rom.Path = move.IsDirectory ? Path.Combine(move.To, Path.GetRelativePath(move.From, rom.Path)) : original;
        }
    }

    // ── Convert ───────────────────────────────────────────────────────────

    /// <summary>
    /// Converts each rom's file with a user-supplied tool (chdman, DolphinTool, …). Originals are kept; the
    /// output lands next to them. Undo deletes the files the conversion created.
    /// </summary>
    public QueuedOperation EnqueueConvert(IReadOnlyList<Rom> roms, ConversionTool tool, string exePath)
    {
        var inputs = roms.Where(r => !r.IsFolderFormat && r.Path is not null && tool.Accepts(r.Path))
            .Select(r => r.Path!).Distinct(FileUtils.PathComparer).ToList();
        var created = new List<string>();
        QueuedOperation? op = null;
        op = new QueuedOperation
        {
            Name = $"Convert {inputs.Count} file(s) → {tool.DisplayName}",
            Category = "Convert",
            ExecuteAsync = async (ct, progress) =>
            {
                int done = 0, failed = 0;
                string? firstError = null;
                foreach (var input in inputs)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var output = await ToolConverter.ConvertAsync(tool, exePath, input, ct);
                        lock (created) created.Add(output);
                        // A later failure or cancel still lets Undo delete what was converted so far.
                        op!.HasUndoableChanges = true;
                        AppLog.Info($"[Convert] {Path.GetFileName(input)} → {Path.GetFileName(output)}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failed++;
                        firstError ??= ex.Message;
                        AppLog.Warn($"[Convert] {input}: {ex.Message}");
                    }
                    progress.Report(++done * 100.0 / inputs.Count);
                }
                if (failed > 0 && failed == inputs.Count)
                    throw new InvalidOperationException($"All {failed} conversion(s) failed: {firstError}");
                if (failed > 0)
                    op!.Warning = $"{failed} of {inputs.Count} failed ({firstError})";
            },
            UndoAsync = ct => Task.Run(() =>
            {
                lock (created)
                    foreach (var file in created.Where(File.Exists)) File.Delete(file);
            }, ct),
        };
        return _queue.Enqueue(op);
    }

    // ── Hash Calculation ──────────────────────────────────────────────────

    /// <summary>
    /// Enqueue hash calculation for selected ROMs. Computed hashes are saved
    /// to the database via <see cref="RomHashRepository"/>.
    /// </summary>
    public QueuedOperation EnqueueHashCalculation(IReadOnlyList<Rom> roms, Action<IReadOnlyList<Rom>>? onCompleted = null)
    {
        return _queue.Enqueue(new QueuedOperation
        {
            Name = $"Calculate Hashes ({roms.Count} ROM{(roms.Count == 1 ? "" : "s")})",
            Category = "Tools",
            ExecuteAsync = async (ct, progress) =>
            {
                var done = await HashUtils.HashRomsAsync(roms, SaveHashesToDbAsync, progress, ct);
                AppLog.Info($"[Hash] Finished calculating hashes for {done}/{roms.Count} ROM(s).");
                try
                {
                    // Keep them with the library so the grid and Properties show them after a restart.
                    using var scope = _services.CreateScope();
                    if (scope.ServiceProvider.GetService<Library.LibraryScanner>() is { } scanner)
                        await scanner.UpdateCachedHashesAsync(roms.Where(r => r.Hashes is { Count: > 0 }), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLog.Warn($"[Hash] Could not store hashes with the library: {ex.Message}");
                }
                onCompleted?.Invoke(roms);
            },
        });
    }

    /// <summary>Persist computed hashes to the database.</summary>
    private async Task SaveHashesToDbAsync(IEnumerable<RomHash> hashes)
    {
        try
        {
            using var scope = _services.CreateScope();
            var repo = scope.ServiceProvider.GetService<RomHashRepository>();
            if (repo is null) return;
            await repo.AddIfNewRange(hashes);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Hash] DB save failed: {ex.Message}");
        }
    }

    // ── Execute an IConsoleRomAction via the queue ────────────────────────

    /// <summary>
    /// Enqueue any <see cref="IConsoleRomAction"/> to run through the
    /// operation queue. The action's own ExecuteAsync is called inside.
    /// </summary>
    public QueuedOperation EnqueueAction(IConsoleRomAction action, IReadOnlyList<Rom> roms)
    {
        QueuedOperation? op = null;
        op = new QueuedOperation
        {
            Name = action.Name,
            Category = action.Category,
            ExecuteAsync = async (ct, progress) =>
            {
                try
                {
                    using (var scope = _services.CreateScope())
                        await action.ExecuteAsync(roms, scope.ServiceProvider, ct, progress);
                    progress.Report(100);
                }
                finally
                {
                    // Taken right after this run, also when it failed or was cancelled part way (what it already
                    // changed stays undoable); a later run of the same action must not change what this undo restores.
                    if (action is IUndoableRomAction { CanUndo: true } undoable && undoable.CaptureUndo() is { } undo)
                    {
                        op!.UndoAsync = async undoCt =>
                        {
                            using var scope = _services.CreateScope();
                            await undo(scope.ServiceProvider, undoCt);
                        };
                        op.HasUndoableChanges = true;
                    }
                }
            },
        };
        return _queue.Enqueue(op);
    }
}
