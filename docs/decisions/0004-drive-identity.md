# ADR 0004 — Drive identity and the drive catalog

- Status: accepted; H1–H3 and the core of H4 done 2026-11-24
- Date: 2026-11-24

## Context

Users with several drives (two nearly full HDDs, a USB disk, a share) need to know which drive holds which game,
update and DLC, including drives that are not plugged in. Moving data between drives is often impossible
(no free space), so organizing must stay on each drive.

Today:

- `LibraryFiles` rows are keyed by absolute path. A drive that comes back as `F:` instead of `E:` looks like a new
  folder: its old rows are kept (offline) *and* every file is parsed again under the new path.
- Offline roots keep their cached rows (`LibraryScanner`, "offline" block), but once the folder is removed from
  Settings, its rows are deleted on the next scan.
- Nothing records a drive's label, size, free space or when it was last seen.
- `LibraryFiles` is a disposable cache: `DatabaseStartup` may rebuild it (it copies only overrides and hashes).

## Options

| Option | Pros | Cons |
|---|---|---|
| A. Drive letter / mount path | Nothing to do | Breaks on every letter change; meaningless on another PC |
| B. Marker file at the volume root (`.rommanager-volume.json` with a GUID) | Same id everywhere, every OS and FS | Writes to the user's drive; read-only or full drives can't be labelled; cloned drives share the id |
| C. OS volume id (Windows volume serial, Linux/macOS filesystem UUID) | Nothing written; works on read-only drives | Serial changes on reformat (correct: different data); FAT serial is 32-bit (collisions very rare, mitigated with FS type + capacity) |
| **D. C, with B as an opt-in fallback** | Works with no writes in the common case | Two code paths |

## Decision

**D.**

1. `VolumeId` (core, `RomManagerShared/Utils/Volumes.cs`): `VolumeInfo Resolve(string path)` returns
   `{ Id, Label, FileSystem, TotalBytes, FreeBytes, MountPath, Kind (Fixed/Removable/Network) }`.
   - Windows: `GetVolumePathNameW` → `GetVolumeInformationW` (serial, label, FS). Id =
     `win:{serial:X8}:{fs}:{totalBytes / 1 GiB}`.
   - Linux: `/proc/self/mountinfo` → device → `/dev/disk/by-uuid/*` link. Id = `uuid:{uuid}`.
   - macOS: identified by mount point for now (`mount:/Volumes/X`); a marker file gives a real identity.
     Later: `getattrlist(ATTR_VOL_UUID)` by P/Invoke (no `diskutil`: ADR 0002, no external programs in the scan path).
   - Network share: Id = `net:{normalised UNC or host:/export}`, path-based.
   - If a `.rommanager-volume.json` marker exists at the volume root, its GUID wins (`marker:{guid}`).
     Written only when the user runs **"Label this drive"**, never during a scan.
   - Results are cached per mount path for the length of a scan; nothing here may block on a sleeping drive
     longer than the existing offline check does.
2. New table `Volumes` (`Id` PK, `Label`, `UserName` (user-set display name), `FileSystem`, `TotalBytes`,
   `FreeBytes`, `LastMountPath`, `LastSeenUtc`, `Kind`, `Source` = Scanned/Imported).
3. `LibraryFiles` gains `VolumeId` and `VolumePath` (path relative to the volume root). `Path` stays absolute
   (current mount) so existing code keeps working. Rows written before this migration get both on their next scan
   without re-parsing (no `ScanVersion` bump).
4. **Remap** (`VolumeCatalog.DetectMovesAsync/ApplyAsync`, `DriveRemap` in the UI, before each console scan): a
   known volume mounted somewhere other than its `LastMountPath` moved. Its rows get `newMount + VolumePath`, the
   paths inside their rom snapshots and path-keyed overrides follow, and every folder in Settings under the old mount
   point is rewritten. Two drives that swap letters swap at once. Folders from `config.json` are not rewritten (they
   show as offline). Logged.
5. **Catalog rows outlive Settings**: a missing file's row is deleted only when its own drive was looked at (a
   scanned folder on that drive, or the drive is plugged in). Otherwise (drive unplugged and its folder removed, or
   another drive now at that letter) it is marked `Detached` (new column). They are not parsed or watched, are shown read-only, and go away only with
   **"Forget drive"** or when their volume is scanned again and the file is gone.
6. `Volumes` and detached rows are user data: `DatabaseStartup` copies them on rebuild like
   `RomMetadataOverrides` (moves toward "user data in a store that is never auto-reset", ROADMAP "Later").

## Consequences

- A drive keeps its identity across letters, machines (for C on NTFS/exFAT/ext4) and Settings changes.
- A reformatted drive is a new drive (old catalog stays until forgotten). That is the correct answer.
- Two FAT drives with the same serial, FS and size merge: documented, and "Label this drive" fixes it.
- Every rom row can say which drive it is on: grid column, filters, missing update/DLC reports, organize and
  placement rules (Phase H of the roadmap) build on this.
