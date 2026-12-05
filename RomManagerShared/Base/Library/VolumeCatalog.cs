using Microsoft.EntityFrameworkCore;
using RomManagerShared.Base.Database;
using RomManagerShared.Utils;

namespace RomManagerShared.Base.Library;

/// <summary>
/// A known drive that is now mounted somewhere else (E:\ → F:\). <see cref="OldMountTaken"/>: another known drive
/// that did not move holds the old mount point now, so only this drive's rows follow it (found by drive ID); paths
/// kept by letter (Settings, path-keyed overrides) stay, they are the other drive's.
/// </summary>
public sealed record VolumeMove(string VolumeId, string Name, string OldMount, string NewMount, bool OldMountTaken = false);

/// <summary>
/// The drives the library has seen (ADR 0004): records them during scans and follows a drive to its new letter or
/// mount point, so its rows are not parsed again.
/// </summary>
public sealed class VolumeCatalog(AppDbContext db, IVolumeResolver? resolver = null)
{
    private IVolumeResolver Resolver => resolver ?? Volumes.Resolver;

    /// <summary>Adds or refreshes the volume (label, space, mount point, last seen). Saved with the next SaveChanges.</summary>
    public async Task<LibraryVolume> RecordAsync(VolumeInfo info, CancellationToken ct = default)
    {
        var volume = db.Volumes.Local.FirstOrDefault(v => v.Id == info.Id)
                     ?? await db.Volumes.FirstOrDefaultAsync(v => v.Id == info.Id, ct);
        if (volume is null)
        {
            volume = new LibraryVolume { Id = info.Id };
            db.Volumes.Add(volume);
        }
        volume.Label = info.Label;
        volume.FileSystem = info.FileSystem;
        volume.TotalBytes = info.TotalBytes;
        volume.FreeBytes = info.FreeBytes;
        volume.LastMountPath = info.MountPath;
        volume.LastSeenUtc = DateTime.UtcNow;
        volume.Kind = info.Kind;
        volume.Source = VolumeSource.Scanned;
        return volume;
    }

    /// <summary>Known drives that are mounted now, but not where they were last seen.</summary>
    public async Task<IReadOnlyList<VolumeMove>> DetectMovesAsync(CancellationToken ct = default)
    {
        var known = await db.Volumes.AsNoTracking()
            .Where(v => v.Source == VolumeSource.Scanned && v.LastMountPath != null)
            .ToListAsync(ct);
        if (known.Count == 0) return [];
        var mounted = await Task.Run(() => Resolver.MountedVolumes(), ct);
        var byId = mounted.ToDictionary(v => v.Id);
        // Mount points still held by the known drive last seen there: a drive whose old letter one of them holds did
        // not leave it now, its record is stale (drive A was Y: once, Y: is drive B since). Following that
        // "move" would send everything on Y: to the other drive's new letter.
        var held = known.Where(v => byId.TryGetValue(v.Id, out var now)
                && string.Equals(Volumes.WithSeparator(now.MountPath), Volumes.WithSeparator(v.LastMountPath!), FileUtils.PathComparison))
            .Select(v => Volumes.WithSeparator(v.LastMountPath!))
            .ToHashSet(FileUtils.PathComparer);
        var moves = new List<VolumeMove>();
        foreach (var volume in known)
        {
            if (!byId.TryGetValue(volume.Id, out var now)) continue;
            var oldMount = Volumes.WithSeparator(volume.LastMountPath!);
            var newMount = Volumes.WithSeparator(now.MountPath);
            if (string.Equals(newMount, oldMount, FileUtils.PathComparison)) continue;
            moves.Add(new VolumeMove(volume.Id, volume.DisplayName, oldMount, newMount, held.Contains(oldMount)));
        }
        return moves;
    }

    /// <summary>
    /// Points every row of the moved drives at the new mount point: the row's path, the paths stored in its roms and
    /// path-keyed metadata overrides. Nothing is parsed again. A stale row of another drive at a new path is dropped.
    /// Returns the number of rows moved.
    /// </summary>
    public async Task<int> ApplyAsync(IReadOnlyList<VolumeMove> moves, CancellationToken ct = default)
    {
        if (moves.Count == 0) return 0;
        var ids = moves.Select(m => m.VolumeId).ToHashSet();
        var rows = await db.LibraryFiles.Where(f => f.VolumeId != null && ids.Contains(f.VolumeId)).ToListAsync(ct);
        var byVolume = moves.ToDictionary(m => m.VolumeId);
        var targets = new Dictionary<LibraryFile, string>();
        foreach (var row in rows)
        {
            var move = byVolume[row.VolumeId!];
            targets[row] = row.VolumePath is { } relative ? Path.Combine(move.NewMount, relative) : Rebase(row.Path, [move]);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // A row of an unplugged drive can sit at a path a moved row now takes (unique per console and path).
        var moving = rows.Select(r => r.Id).ToHashSet();
        var newPaths = targets.Values.ToList();
        var clashing = await db.LibraryFiles.Where(f => !moving.Contains(f.Id) && newPaths.Contains(f.Path)).ToListAsync(ct);
        var taken = targets.Select(t => (t.Key.Console, t.Value)).ToHashSet();
        db.LibraryFiles.RemoveRange(clashing.Where(c => taken.Contains((c.Console, c.Path))));

        // Two drives can swap letters: park every row on a unique path first, so no update hits the unique index.
        foreach (var row in rows) row.Path = $"{targets[row]}?remap={row.Id}";
        await db.SaveChangesAsync(ct);
        foreach (var row in rows)
        {
            var move = byVolume[row.VolumeId!];
            row.Path = targets[row];
            if (RomSnapshot.TryDeserialize(row.RomsJson, out var roms, out _) && roms.Count > 0)
            {
                foreach (var rom in roms) RebaseRom(rom, move);
                row.RomsJson = RomSnapshot.Serialize(roms);
            }
        }
        foreach (var volume in await db.Volumes.Where(v => ids.Contains(v.Id)).ToListAsync(ct))
            volume.LastMountPath = byVolume[volume.Id].NewMount;
        await db.SaveChangesAsync(ct);
        await new MetadataOverrideStore(db).RekeyPathsAsync(
            moves.Where(m => !m.OldMountTaken).Select(m => new PathMove(m.OldMount, m.NewMount, IsDirectory: true)), ct);
        await transaction.CommitAsync(ct);
        AppLog.Info($"[Volumes] {string.Join(", ", moves.Select(m => $"'{m.Name}' {m.OldMount} → {m.NewMount}"))}: {rows.Count} file(s) re-pointed.");
        return rows.Count;
    }

    /// <summary>
    /// <paramref name="path"/> under the new mount point of the move whose old mount point contains it (the longest
    /// one); unchanged when none does. Moves apply at once, so two drives that swapped letters swap paths.
    /// </summary>
    public static string Rebase(string path, IReadOnlyList<VolumeMove> moves)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var move = moves.Where(m => Volumes.IsUnder(path, m.OldMount)).MaxBy(m => m.OldMount.Length);
        if (move is null) return path;
        var relative = Path.GetRelativePath(move.OldMount, path);
        return relative == "." ? move.NewMount : Path.Combine(move.NewMount, relative);
    }

    // The rom's own paths (file, images extracted next to it); cache paths and URLs are not under the mount.
    private static void RebaseRom(Rom rom, VolumeMove move)
    {
        IReadOnlyList<VolumeMove> one = [move];
        if (rom.Path is not null) rom.Path = Rebase(rom.Path, one);
        if (rom.Icon is not null) rom.Icon = Rebase(rom.Icon, one);
        if (rom.Thumbnail is not null) rom.Thumbnail = Rebase(rom.Thumbnail, one);
        if (rom.Banner is not null) rom.Banner = Rebase(rom.Banner, one);
        if (rom.Images is { Count: > 0 } images)
            for (int i = 0; i < images.Count; i++) images[i] = Rebase(images[i], one);
    }
}
