# Multi-file and folder ROMs

Written 2026-10-28 after a review of how the app handles games that are more than one file: game folders
(Wii U, PS3, Vita, Xbox), sheet-based disc sets (`.cue`/`.gdi` + tracks), multi-disc playlists (`.m3u`) and split
files.

Legend: **[P0]** data safety or correctness, **[P1]** high value, **[P2]** nice to have.

---

## Where we are

**Folder formats work.** `Rom.IsFolderFormat` + `IFolderLayout` (`RomManager.Abstractions/Base/Rom.cs`) find the game
folder from the marker file the parser opened (`param.sfo` → 2 levels up, `app.xml` → 2, `title.tmd` → 1,
`default.xbe`/`default.xex` → 1). Rename (`FileRenamer.ProcessFolder`), move (`RomMover.MoveFolder`, verified copy
across volumes), undo (`RomOperationService.BuildRestorePlan`), hashing (`HashUtils.CalculateRomFolderHashes`) and
size on disk (`LibraryScanner`) all act on the whole folder.

**Update 2026-11-04 (roadmap v7 C1–C4):** sheet sets now move, group, rename, delete and undo as one unit and
import takes what the sheet references; the table below describes the state before that.

**Sheet sets only work for scan and import.** `LibraryImport.FindCompanions` keeps `.cue`/`.gdi`/`.m3u`/`.ccd`/`.mds`
sets together when importing. `PS1DiscParser` follows the cue to its first track, `DreamcastDiscParser` reads every
gdi track. Everything after the scan (move, rename, delete, hash, verify, group) sees only the sheet file.

---

## Phase A: Bugs

- [x] **[P0]** PS2 disc images are flagged `IsFolderFormat = true` (`PS2RomParser.cs`, the iso/cso/zso/chd branches)
      but `PS2Game` has no `IFolderLayout`, so the base folder is the image path itself. Effects:
  - "Calculate hashes" throws: `CalculateRomFolderHashes` calls `Directory.EnumerateFiles` on a file.
  - Verify skips PS2 (`ConsoleViewModelBase.VerifySelection` filters out folder formats).
  - Convert to CHD/CSO skips PS2 ISOs (`RomOperationService.EnqueueConvert`).
  - "One folder per game" (`RomGrouping.Plan`) and save-data lookup (`SaveData`) skip PS2.

  Fix: only the extracted-folder branch is a folder format. Bump `LibraryScanner.ScanVersion`.
- [x] **[P0]** Extracted PS2 folders (a `SLUS_200.90` boot file at the root) resolve to 0 levels, so rename and move
      act on the boot ELF alone; renaming it breaks the game. Add `IFolderLayout` to `PS2Game` (boot file → 1 level).
- [x] **[P1]** PS1 size is the first track's (`PS1DiscParser`), Dreamcast sums all tracks. Make cue sets sum every
      `FILE` entry.
- [x] **[P1]** Guard `GetRomBaseFolder`: a base folder equal to (or above) a library root means the layout is wrong.
      Fall back to the marker file and log, so a whole library is never renamed, moved, hashed or sized as one game.

## Phase B: Companion files (cue/gdi sets)

Today a cue set is one file to every operation:

| Operation | What happens now |
|---|---|
| Move (`RomMover.MoveOne`, `RomGrouping`) | Only the `.cue` moves; the bins stay behind and the set is broken |
| Rename (`FileRenamer.ProcessGroup`) | Only the `.cue` is renamed; still loads, but bins keep old names and drift |
| Delete (`DeleteFilesAsync`) | Only the `.cue` goes to the trash; bins stay on disk, invisible to the app |
| Hash / Verify | Hashes the cue text; Redump DATs list per-track hashes, so cue sets never verify |
| Duplicates | Size compares the sheet or first track, not the set |

Plan:

- [x] **[P0]** Core sheet readers in `RomManagerShared/Utils/Disc/`: `CueSheet` (`FILE "x" BINARY`, quoted or not),
      `GdiSheet` (moved out of `DreamcastDiscParser`), later `CcdSheet`/`MdsSheet`. They return the referenced files,
      resolved relative to the sheet. PS1 and Dreamcast parsers use them.
- [x] **[P0]** `Rom.CompanionFiles` (relative to the sheet, not persisted as absolute paths): filled by parsers from the
      sheet. One helper, `RomUtils.GetRomFiles(rom)`, returns sheet + companions (or the folder for folder formats);
      every operation goes through it.
- [x] **[P0]** Move and "one folder per game" move the sheet and every companion as one unit. Undo
      (`BuildRestorePlan`) records every file. A failure part way puts back what already moved (same as
      `LibraryImport`).
- [x] **[P0]** Delete trashes the whole set.
- [x] **[P1]** Rename renames companions too and rewrites the sheet's `FILE` lines: `Game.cue` →
      `New (Track 01).bin`, keeping the track suffix after the old stem. Undo restores the old sheet text.
      The preview lists the tracks under the sheet (`RenameResult.TrackRenames`).
- [x] **[P1]** Hash each track; `DatVerifier` matches a set when every track matches the DAT game's roms (Redump),
      all under one DAT game. Verify result names the tracks that miss (`DatCheck.Misses`).
- [x] **[P1]** A sheet that points at missing files: the scan records "incomplete set: <file> missing" as the parse
      error instead of "not recognised".
- [ ] **[P2]** Bins referenced by two sheets (`.cue` + `.ccd` side by side): move/rename once, never delete while
      another sheet in the library still uses them.
- [ ] **[P2]** After a cue → CHD conversion, offer to trash the old set as one item.

## Phase C: Multi-disc games (.m3u)

- [x] **[P1]** Moving or renaming a disc that an `.m3u` lists carries the `.m3u` along and rewrites its entries
      (`M3uPlaylist.Follow`, run by every rename/move/group operation; undoable, journaled). Playlists are looked for
      next to the disc and one folder up. The playlist moves only when all its discs left its folder for one other
      folder; otherwise its entries are rewritten to reach the discs (`/` separators unless the entry used `\`).
- [x] **[P1]** `.m3u` grouping: the scan lists playlists in the same folder walk (they are not parsed unless a
      console's parsers take `.m3u`) and sets `Rom.Playlist` on the discs they list (`M3uPlaylist.Assign`; not stored,
      so a new playlist groups without re-parsing). With "Group" on, a playlist's discs sit under one header named after
      disc 1's title without the disc tag, with the disc count; "Create .m3u playlist" regroups at once. Not grouped
      until the scan finishes (the cached load has no playlists).
- [x] **[P2]** Discs without a playlist group by title without the disc tag. GameCube, Dreamcast and Xbox 360 discs
      carry their number (`IMultiDiscRom`); duplicate detection, the duplicates filter and 1G1R keep discs apart
      (`DiscTag.KeyOf`).
- [x] **[P2]** "Create .m3u" action for a selection of discs of one game (Batch menu; named after the game without
      the disc tag; undo deletes it unless it was edited).

## Phase D: Formats not covered yet

- [ ] **[P1]** Saturn: `.cue` (only `.mdf` today). PC Engine CD: `.cue`.
- [ ] **[P2]** `.ccd/.img/.sub` and `.mds/.mdf` sheets are known to import but no parser reads them.
- [ ] **[P2]** Loose `.bin` without a sheet: decide whether to ignore or read it as a raw image (PS1 only).
- [x] **[P2]** Split files (`RomManagerShared/Utils/SplitFile.cs`): `.iso.0/.1` (any extension, 1–3 digits),
      Switch `.xc0`/`.ns0`, Wii `.wbfs` + `.wbf1`, Switch split folders (`Game.nsp/00`, `01`; a folder-format rom
      whose folder keeps its `.nsp` on rename). Part 0 is the rom, the other parts its companions. Listing, parser
      dispatch, console detection on import, size, hashing (one stream, named like the whole file) and DAT verify
      treat the parts as one file. Xbox 360 GoD `Data0000…` outside the expected layout is still not handled.

## Edge cases to test

- Sheet paths: subfolders (`FILE "tracks/x.bin"`), absolute paths, non-UTF-8 sheets, names with quotes/spaces,
  unquoted names, case mismatch on Linux.
- Rename where the new name collides with an existing track file.
- Move across volumes with one track failing to copy.
- Read-only share: rename fails cleanly, nothing half-renamed.
- Folder-format rom whose layout is wrong (marker at the library root).

## Tests

Synthetic fixtures under `RomManagerTests`: a cue with two bins, a gdi with three tracks, an m3u with two cues, an
extracted PS2 folder, a PS2 ISO. Cover move/rename/delete/undo/hash per fixture. Run `tools/ParserHarness` with
`--snapshot`/`--compare` on PS1, PS2 and Dreamcast before and after the parser changes.
