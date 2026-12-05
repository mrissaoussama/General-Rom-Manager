using RomManagerShared.Utils;

namespace RomManagerShared.Base.Library;

/// <summary>Where a volume's rows came from: a scan of the drive, or a catalog file imported without the drive.</summary>
public enum VolumeSource { Scanned, Imported }

/// <summary>
/// A drive (volume) the library has seen, kept when it is unplugged so its games can still be found
/// (ADR 0004). <see cref="LibraryFile.VolumeId"/> points here.
/// </summary>
public class LibraryVolume
{
    /// <summary><see cref="VolumeInfo.Id"/>: stays the same when the drive gets another letter or mount point.</summary>
    public required string Id { get; set; }
    /// <summary>The volume label from the OS.</summary>
    public string? Label { get; set; }
    /// <summary>A name the user gave the drive; shown instead of the label.</summary>
    public string? UserName { get; set; }
    public string? FileSystem { get; set; }
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    /// <summary>Where the volume was mounted when last seen (with a trailing separator).</summary>
    public string? LastMountPath { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public VolumeKind Kind { get; set; }
    public VolumeSource Source { get; set; }

    /// <summary>The user's name, the label, or where it was mounted.</summary>
    public string DisplayName => UserName ?? Label ?? LastMountPath ?? Id;
}
