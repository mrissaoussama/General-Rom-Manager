using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace RomManagerShared.Utils;

public enum VolumeKind { Unknown, Fixed, Removable, Network, Optical }

/// <summary>
/// A mounted volume (drive, partition, share). <see cref="Id"/> stays the same when the volume is mounted somewhere
/// else (another drive letter, another mount point); <see cref="MountPath"/> is where it is now.
/// </summary>
public sealed record VolumeInfo(string Id, string MountPath, string? Label, string? FileSystem, long TotalBytes, long FreeBytes,
    VolumeKind Kind);

/// <summary>Finds the volume a path is on (see ADR 0004).</summary>
public interface IVolumeResolver
{
    /// <summary>The volume <paramref name="path"/> is on; null when it is not mounted or cannot be identified.</summary>
    VolumeInfo? Resolve(string path);

    /// <summary>Every volume mounted now.</summary>
    IReadOnlyList<VolumeInfo> MountedVolumes();
}

/// <summary>
/// Volume identity: the Windows volume serial, the Linux filesystem UUID, a share's path, or the GUID in an optional
/// <see cref="MarkerFileName"/> at the volume root (which wins over the others). Never writes anything itself except
/// through <see cref="WriteMarker"/>.
/// </summary>
public static class Volumes
{
    /// <summary>Written at a volume root by "Label this drive" only.</summary>
    public const string MarkerFileName = ".rommanager-volume.json";

    /// <summary>The resolver for this OS. Tests replace it.</summary>
    public static IVolumeResolver Resolver { get; set; } = new SystemVolumeResolver();

    /// <summary><paramref name="folder"/> with exactly one trailing separator, for prefix tests.</summary>
    public static string WithSeparator(string folder)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        return trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar)
            ? trimmed : trimmed + Path.DirectorySeparatorChar;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it.</summary>
    public static bool IsUnder(string path, string folder) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(folder), FileUtils.PathComparison)
        || path.StartsWith(WithSeparator(folder), FileUtils.PathComparison);

    /// <summary>The marker GUID at <paramref name="mountPath"/>, or null when there is none (or it cannot be read).</summary>
    public static string? ReadMarker(string mountPath)
    {
        var file = Path.Combine(mountPath, MarkerFileName);
        try
        {
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("id", out var id) && Guid.TryParse(id.GetString(), out var guid)
                ? guid.ToString("D") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Gives the volume at <paramref name="mountPath"/> a marker file, so it keeps its identity on any OS and
    /// filesystem. Keeps an existing marker. Returns the new volume id.
    /// </summary>
    public static string WriteMarker(string mountPath)
    {
        if (ReadMarker(mountPath) is { } existing) return "marker:" + existing;
        var id = Guid.NewGuid().ToString("D");
        var file = Path.Combine(mountPath, MarkerFileName);
        File.WriteAllText(file, JsonSerializer.Serialize(new { id, createdUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) }));
        return "marker:" + id;
    }
}

/// <summary>Resolves volumes through the OS (no external programs, ADR 0002).</summary>
public sealed class SystemVolumeResolver : IVolumeResolver
{
    private static readonly HashSet<string> NetworkFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "nfs", "nfs4", "cifs", "smb3", "smbfs", "fuse.sshfs", "9p", "afpfs", "davfs", "fuse.rclone",
    };

    /// <summary>
    /// How long a drive may take to answer. A mapped share whose server is gone blocks in the OS for minutes (and the
    /// thread cannot be cancelled): past this it counts as offline and the caller goes on.
    /// </summary>
    public static TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public VolumeInfo? Resolve(string path)
    {
        var probe = Task.Run(() => ResolveNow(path));
        return probe.Wait(ProbeTimeout) ? probe.Result : null;
    }

    private VolumeInfo? ResolveNow(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var info = OperatingSystem.IsWindows() ? ResolveWindows(full)
                : OperatingSystem.IsLinux() ? ResolveLinux(full)
                : ResolveByMountPoint(full);
            if (info is null) return null;
            return Volumes.ReadMarker(info.MountPath) is { } marker ? info with { Id = "marker:" + marker } : info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public IReadOnlyList<VolumeInfo> MountedVolumes()
    {
        var list = new List<VolumeInfo>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return list; }
        // All drives at once, each with ProbeTimeout: a share that does not answer is left out (offline), not waited on.
        var probes = drives.Select(drive => Task.Run(() =>
        {
            try
            {
                if (drive.DriveType is DriveType.Ram or DriveType.NoRootDirectory || !drive.IsReady) return null;
                // Pseudo filesystems on Linux (proc, sysfs, tmpfs, overlay…) report as Unknown or Ram.
                if (!OperatingSystem.IsWindows() && drive.DriveType == DriveType.Unknown) return null;
                return ResolveNow(drive.RootDirectory.FullName) is { } info
                       && string.Equals(Volumes.WithSeparator(info.MountPath), Volumes.WithSeparator(drive.RootDirectory.FullName), FileUtils.PathComparison)
                    ? info : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        })).ToArray();
        try { Task.WaitAll(probes, ProbeTimeout); }
        catch (AggregateException) { }
        list.AddRange(probes.Where(p => p.IsCompletedSuccessfully && p.Result is not null).Select(p => p.Result!));
        return [.. list.DistinctBy(v => v.Id)];
    }

    // ── Windows ───────────────────────────────────────────────────────────

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static VolumeInfo? ResolveWindows(string full)
    {
        var mountBuffer = new StringBuilder(1024);
        if (!GetVolumePathName(full, mountBuffer, mountBuffer.Capacity)) return null;
        var mount = Volumes.WithSeparator(mountBuffer.ToString());
        var label = new StringBuilder(261);
        var fs = new StringBuilder(261);
        if (!GetVolumeInformation(mount, label, label.Capacity, out var serial, out _, out _, fs, fs.Capacity)) return null;
        GetDiskFreeSpaceEx(mount, out var free, out var total, out _);
        var kind = GetDriveType(mount) switch
        {
            2 => VolumeKind.Removable,
            3 => VolumeKind.Fixed,
            4 => VolumeKind.Network,
            5 => VolumeKind.Optical,
            _ => VolumeKind.Unknown,
        };
        var fileSystem = fs.ToString();
        // The serial alone is 32 bits (FAT); the filesystem and size make a collision between two drives very unlikely.
        var id = string.Create(CultureInfo.InvariantCulture, $"win:{serial:X8}:{fileSystem.ToUpperInvariant()}:{total >> 30}");
        return new VolumeInfo(id, mount, NullIfEmpty(label.ToString()), NullIfEmpty(fileSystem), (long)total, (long)free, kind);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string rootPathName, StringBuilder volumeName, int volumeNameSize,
        out uint serialNumber, out uint maxComponentLength, out uint fileSystemFlags, StringBuilder fileSystemName, int fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDriveTypeW")]
    private static extern uint GetDriveType(string rootPathName);

    // ── Linux ─────────────────────────────────────────────────────────────

    private sealed record MountEntry(string MountPoint, string FileSystem, string Source);

    private static VolumeInfo? ResolveLinux(string full)
    {
        if (!Directory.Exists(full) && !File.Exists(full)) return null;
        MountEntry? best = null;
        foreach (var entry in ReadMountInfo())
            if (Volumes.IsUnder(full, entry.MountPoint) && (best is null || entry.MountPoint.Length > best.MountPoint.Length))
                best = entry;
        if (best is null) return null;
        var (total, free) = Space(best.MountPoint);
        string id;
        VolumeKind kind;
        if (NetworkFileSystems.Contains(best.FileSystem))
        {
            id = "net:" + best.Source;
            kind = VolumeKind.Network;
        }
        else
        {
            kind = VolumeKind.Fixed;
            id = best.Source.StartsWith("/dev/", StringComparison.Ordinal) && DeviceLink("/dev/disk/by-uuid", best.Source) is { } uuid
                ? "uuid:" + uuid
                : "mount:" + best.MountPoint; // no UUID (e.g. a bind mount): identified by where it is mounted
        }
        var label = best.Source.StartsWith("/dev/", StringComparison.Ordinal) ? DeviceLink("/dev/disk/by-label", best.Source) : null;
        return new VolumeInfo(id, Volumes.WithSeparator(best.MountPoint), label is null ? Path.GetFileName(Path.TrimEndingDirectorySeparator(best.MountPoint)) : Unescape(label),
            best.FileSystem, total, free, kind);
    }

    private static IEnumerable<MountEntry> ReadMountInfo()
    {
        string[] lines;
        try { lines = File.ReadAllLines("/proc/self/mountinfo"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var line in lines)
        {
            // "36 35 98:0 /mnt1 /mnt2 rw,noatime master:1 - ext3 /dev/root rw"
            var split = line.Split(" - ", 2);
            if (split.Length != 2) continue;
            var left = split[0].Split(' ');
            var right = split[1].Split(' ');
            if (left.Length < 5 || right.Length < 2) continue;
            yield return new MountEntry(Unescape(left[4]), right[0], Unescape(right[1]));
        }
    }

    // The name of the link in a /dev/disk/by-* folder that points at the device.
    private static string? DeviceLink(string folder, string device)
    {
        try
        {
            var target = File.ResolveLinkTarget(device, returnFinalTarget: true)?.FullName ?? device;
            foreach (var link in Directory.EnumerateFileSystemEntries(folder))
                if (File.ResolveLinkTarget(link, returnFinalTarget: true) is { } resolved
                    && string.Equals(resolved.FullName, target, StringComparison.Ordinal))
                    return Path.GetFileName(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // mountinfo escapes space, tab, newline and backslash as \ooo octal; by-label names use \xHH.
    private static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 3 < value.Length)
            {
                var next = value.AsSpan(i + 1, 3);
                if (next[0] == 'x' && int.TryParse(next[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                {
                    sb.Append((char)hex);
                    i += 3;
                    continue;
                }
                if (next[0] is >= '0' and <= '7' && next[1] is >= '0' and <= '7' && next[2] is >= '0' and <= '7')
                {
                    sb.Append((char)((next[0] - '0') * 64 + (next[1] - '0') * 8 + (next[2] - '0')));
                    i += 3;
                    continue;
                }
            }
            sb.Append(value[i]);
        }
        return sb.ToString();
    }

    // ── macOS and others ──────────────────────────────────────────────────

    // No stable id without DiskArbitration: identified by mount point (a marker file gives a real identity).
    private static VolumeInfo? ResolveByMountPoint(string full)
    {
        if (!Directory.Exists(full) && !File.Exists(full)) return null;
        var root = FileUtils.VolumeRoot(full);
        if (root.Length == 0) return null;
        var drive = new DriveInfo(root);
        var kind = drive.DriveType switch
        {
            DriveType.Network => VolumeKind.Network,
            DriveType.Removable => VolumeKind.Removable,
            DriveType.CDRom => VolumeKind.Optical,
            _ => VolumeKind.Fixed,
        };
        var (total, free) = Space(root);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        return new VolumeInfo("mount:" + Path.TrimEndingDirectorySeparator(root), Volumes.WithSeparator(root),
            name.Length > 0 ? name : root, NullIfEmpty(drive.DriveFormat), total, free, kind);
    }

    private static (long Total, long Free) Space(string mount)
    {
        try
        {
            var drive = new DriveInfo(mount);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return (0, 0); }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
