namespace RomManagerShared.Base.Library;

/// <summary>One scanned file and the roms parsed from it.</summary>
public class LibraryFile
{
    public int Id { get; set; }
    public required string Console { get; set; }
    public required string Path { get; set; }
    public long Size { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public int ScanVersion { get; set; }
    public DateTime ScannedUtc { get; set; }
    /// <summary><see cref="TitleInfoProviderManager{T}.DataFingerprint"/> at parse time (null = none).</summary>
    public string? DataFingerprint { get; set; }
    /// <summary>Why the file produced no roms (logged parser errors); null when it parsed.</summary>
    public string? Error { get; set; }
    /// <summary>Polymorphic JSON from <see cref="RomSnapshot"/>.</summary>
    public string RomsJson { get; set; } = "[]";
    /// <summary>The <see cref="LibraryVolume"/> the file is on; null for rows not scanned since volumes were added.</summary>
    public string? VolumeId { get; set; }
    /// <summary><see cref="Path"/> relative to the volume's mount point, so the row follows the drive to another letter.</summary>
    public string? VolumePath { get; set; }
    /// <summary>
    /// The file is on a drive that is not plugged in and under no configured ROM folder: kept as part of the drive
    /// catalog, not shown on console pages, not parsed or watched (ADR 0004).
    /// </summary>
    public bool Detached { get; set; }
}
