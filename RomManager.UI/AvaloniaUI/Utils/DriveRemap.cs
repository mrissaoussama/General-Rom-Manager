using Microsoft.Extensions.DependencyInjection;
using RomManagerShared.Base.Database;

namespace AvaloniaUI.Utils;

/// <summary>
/// Follows drives that came back under another letter or mount point (ADR 0004): the library rows are re-pointed
/// (<see cref="VolumeCatalog.ApplyAsync"/>) and the ROM folders in Settings rewritten, before a scan would see the old
/// folders as offline and parse every file again under the new one. Call from the UI thread (it edits Settings).
/// </summary>
public static class DriveRemap
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTime _lastCheckUtc;

    /// <summary>Checks at most this often: console pages loading together share one check.</summary>
    public static TimeSpan Cooldown { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The drives that moved (empty when none). Errors are logged, never thrown: a scan must still run.</summary>
    public static async Task<IReadOnlyList<VolumeMove>> RunAsync(IServiceProvider services, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _lastCheckUtc < Cooldown) return [];
            using var scope = services.CreateScope();
            var catalog = new VolumeCatalog(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var moves = await Task.Run(() => catalog.DetectMovesAsync(ct), ct);
            if (moves.Count > 0)
            {
                await Task.Run(() => catalog.ApplyAsync(moves, ct), ct);
                RebaseSettings(Settings.Instance, moves);
                Settings.Instance.Save();
            }
            _lastCheckUtc = DateTime.UtcNow;
            return moves;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Error("[Volumes] Could not check for drives that changed letter", ex);
            return [];
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Points every folder in <paramref name="settings"/> that was on a moved drive at its new mount point.</summary>
    public static void RebaseSettings(Settings settings, IReadOnlyList<VolumeMove> moves)
    {
        // A folder at a letter another known drive still holds is that drive's: it stays.
        moves = [.. moves.Where(m => !m.OldMountTaken)];
        if (moves.Count == 0) return;
        foreach (var key in settings.ConsoleLibraryPaths.Keys.ToList())
            settings.ConsoleLibraryPaths[key] = VolumeCatalog.Rebase(settings.ConsoleLibraryPaths[key], moves);
        foreach (var list in settings.ConsoleExtraLibraryPaths.Values)
            for (int i = 0; i < list.Count; i++) list[i] = VolumeCatalog.Rebase(list[i], moves);
        for (int i = 0; i < settings.LibraryFolders.Count; i++)
            settings.LibraryFolders[i] = VolumeCatalog.Rebase(settings.LibraryFolders[i], moves);
        settings.LibraryFolderConsoles = settings.LibraryFolderConsoles
            .GroupBy(kv => VolumeCatalog.Rebase(kv.Key, moves))
            .ToDictionary(g => g.Key, g => g.First().Value);
    }
}
