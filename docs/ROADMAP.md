# Roadmap v7

Written 2026-11-03 after [v6](ROADMAP-v6.md), from a full review of the code base (core, console modules, UI,
plugins, tests, build) and the multi-file plan in [MULTI-FILE-ROMS.md](MULTI-FILE-ROMS.md).

Legend: **[P0]** data safety or correctness, **[P1]** high value, **[P2]** nice to have.
IDs (`A1`, `B3`, …) are referenced from commits and tests.

---

## Phase 0: Dependencies and build

- [x] **[P2]** Avalonia 12.1.4 → 12.1.5, CHDSharp 1.5.2 → 1.6.2. Everything else is current; transitive packages
      (HarfBuzzSharp, SQLitePCLRaw, Roslyn) follow Avalonia/EF and are not pinned by hand.
- [x] **[P2]** CI: NuGet cache, run the tests on every OS in the release workflow (only Windows today).
- [x] **[P2]** Plugin template and SamplePlugin: `EnableDynamicLoading`, Abstractions reference without runtime
      assets, so a plugin that uses a NuGet package ships its DLLs.

## Phase A: Data safety (core)

- [x] **[P0] A1** `Trash`: `FOF_NOCONFIRMATION` silently deleted items too big for the Recycle Bin. Add
      `FOF_WANTNUKEWARNING` and fail instead of deleting permanently.
- [x] **[P0] A2** `RomMover`: a failed copy deleted the destination even when it existed before (undo onto a
      re-created folder wiped it). Refuse an existing destination; on failure remove only what this call created.
      Same in `LibraryImport.CopyEntry`.
- [x] **[P1] A3** `RomMover`: copy fallback only for cross-volume moves (a locked file on the same volume no longer
      leaves a half-deleted source); common root with trailing separator, never `..` outside the target; a failed
      space check or `CreateDirectory` reports failure; no space check for same-volume moves; space check on the
      real mount on Linux/macOS.
- [x] **[P1] A4** Undo after cancel or partial failure: operations with a non-empty undo plan stay undoable;
      their journal entry is kept. Import catches cancellation and returns its partial result (with undo).
      Undo runs through the queue's semaphore; `Cancel` cannot overwrite a completed state.
- [x] **[P1] A5** Save restore only writes under known save roots (emulator folders, next to the ROM) and
      backs up every target in the manifest first.
- [x] **[P1] A6** `DatabaseStartup`: only reset on schema/corruption errors (not a locked or full disk); copy
      `RomMetadataOverrides` and `RomHashes` into the rebuilt database. Invariant timestamp in the file name.
- [x] **[P1] A7** `FileDownloader`: download to `.part` and move into place, timeout + cancellation, failures
      reported; one shared `HttpClient`. Same for the UI download manager.
- [x] **[P1] A8** Scans skip inaccessible folders (`System Volume Information`, `$RECYCLE.BIN` at a drive root).
- [x] **[P1] A9** One cached row that no longer deserialises is re-parsed instead of breaking the console page.
- [x] **[P1] A10** Culture: `{Size}` in file names, timestamps in file names, 1G1R revision parsing
      (`Rev 1.1` < `Rev 2`, `rev a`).
- [x] **[P2] A11** `OpenDiscImage` leaks its stream on failure; `CsoStream` checks header/index sizes;
      `EmulatorLauncher` passes arguments as a list.
- [x] **[P2] A12** Metadata overrides keyed by path follow renames and moves.
- [x] **[P2] A13** `LibraryWatcher`: re-creates a watcher whose folder came back; no timer after `Dispose`.
- [ ] **[P2] A14** (partly done: helpers still used by tests or modules kept) Remove dead code (`GenericSingleFileRomOrganizer`, `VersionInfoProviderManager`, `RomHashIdentifier`,
      `DuplicateDetector.FindDuplicates`, unused `FileUtils`/`RomUtils`/`FileRenamer`/`RomMover` helpers,
      `MoveFileToErrorFiles` which wrote next to ROMs).

## Phase B: Console modules (parsers and title databases)

- [x] **[P0] B1** SNES and Saturn roms had no `Path` (no DAT names, rename/move/hash skipped them).
- [x] **[P0] B2** PS3 `PARAM.SFO` in HDD/RPCS3 layout resolved to `dev_hdd0/game` (every title as one game):
      2 levels only under `PS3_GAME`. Core guard: a base folder at or above a library root falls back to the
      marker file (MULTI-FILE A).
- [x] **[P0] B3** Wii U cdecrypt ran inside the ROM folder and left `content/` behind: runs in `Cache/Temp`,
      with a timeout, and everything it made is removed.
- [x] **[P0] B4** SNES region: full country-code table (Japan showed as Europe). `.smc` accepted. Header detection
      scores LoROM/HiROM/ExHiROM and never throws on odd sizes.
- [x] **[P0] B5** PS2 (MULTI-FILE A): disc images are not folder formats; extracted folders get an `IFolderLayout`
      (boot file → 1 level); OPL parts and `SOUND.01`-style files are not games; more serial prefixes.
- [x] **[P1] B6** Switch titledb: keyed by title ID (blawar files are keyed by nsuId, so enrichment never matched);
      the base game of an update/DLC is `id & ~0x1FFF`; related-game lookups no longer write the game's data onto
      the DLC; the parser's version is never replaced by the DB's; invariant parsing.
- [x] **[P1] B7** N64: no garbage developer from byte 0x3B; title ID is the 4-char game code.
- [x] **[P1] B8** 3DS: CIA/3DS opened through a read-only stream (no whole-file read, no read/write mapping);
      region files that are missing are skipped, not fatal.
- [x] **[P1] B9** Xbox: ISO streams disposed (files stayed locked after a scan); unique temp file for xextool;
      one `.xbe` parser, `default.xbe` only; ISO parsers check the platform.
- [x] **[P1] B10** Wii GameTDB: region/language strings mapped instead of `Enum.Parse` throwing; dictionary lookup.
- [x] **[P1] B11** GBA: game code validated, full region table. DS/GBA/Wii U: one shared Nintendo region helper.
- [x] **[P1] B12** Saturn: magic check, header at 0 or 0x10, 112-byte title, every region letter.
- [x] **[P1] B13** PS3/Vita SFO categories: `GD` is an update on PS3; Vita `gd/gc` game, `gp` patch, `ac` DLC.
- [x] **[P1] B14** Wii U WikiBrew scrape: cached on disk with a TTL, https, short IDs no longer abort it.
- [x] **[P2] B15** Streams through `FileUtils.OpenRead`; culture fixes (Switch `ToUpper`, Saturn date, 3DS/Wii
      `int.Parse`); WAD common key kept in memory; Vita folder roms use the marker file as `Path`; PS1 vs PS2 sniffing.
- [x] **[P2] B16** Dead code: always-false `Is*Rom` helpers, `PSVitaRomOrganizer`, unused SNES/PS2 helpers.
- [x] **[P1] B17** New: encrypted CIA title ID/version from the plain header/TMD; DS DAT provider; Xbox 360 STFS
      (`CON `/`LIVE`/`PIRS`) title ID, name and icon without xextool.
- [x] **[P1] B19** Import on a PS4/Vita drive: Vita PSN `.pkg` parser; PS3/PSP package header checks look at the
      content type (Vita packages read as "PS3 or PSP"); `.VPK` in capitals parsed; files without an extension only
      count for Xbox 360 when their header is STFS (Vita folders were Xbox 360); a title ID in a name
      (`[TitleIdPrefixes]` on the console) decides game folders, Vita `app/patch/addcont` folders and unreadable
      packages; system folders left out; the plan shows rows and progress as it goes.
- [x] **[P0] B20** Installed layouts (Vita `app/<ID>`, `patch/<ID>`, `addcont/<ID>/<label>`; PS3 `game/<ID>`; Xbox 360
      `00007000`): rename never renames those folders (`IFolderLayout.KeepsFolderName`; a bulk rename had renamed
      3,500 Vita folders and broken the layout). Readable names go on a per-game folder around the layout
      (`Game [PCSE00421]/app/PCSE00421`, `FolderLayouts`): "One folder per game" creates it, rename acts on it and
      keeps the title ID in its name. "Fix folder names" puts back the title ID / DLC label from `param.sfo`
      (harness: `fixnames <Console> <folder> [--apply]`). Library folders can hold chosen consoles only.
- [ ] **[P2] B18** Later: Saturn/PCE CD cue, Sega CD, 32X, Atari 7800/Lynx, WonderSwan, NGP, Virtual Boy, PS3 ISO,
      GameTDB `wiiutdb.xml`, NSZ/XCZ metadata (ZstdSharp).

## Phase C: Multi-file roms

The whole of [MULTI-FILE-ROMS.md](MULTI-FILE-ROMS.md) Phase B/C: `CueSheet`/`GdiSheet` readers in core,
`Rom.CompanionFiles`, `RomUtils.GetRomFiles`, move/rename/delete/hash/group as one unit, sheet rewrite on rename,
incomplete-set errors, `.m3u` handling. Plus:

- [x] **[P0] C1** Sheet readers and `GetRomFiles`; move, group, delete and undo act on every file of a set.
- [x] **[P1] C2** Rename renames tracks and rewrites `FILE` lines; cue sets sum every track for the size.
- [x] **[P1] C3** Import: companions come from what the sheet references, not a name prefix ("Sonic.cue"
      claimed "Sonic 2.iso").
- [x] **[P1] C4** Incomplete sets are reported as such.
- [x] **[P2] C5** `.m3u` grouping, per-track DAT verify, split files.
  - [x] Per-track hashing and DAT verify for `.cue`/`.gdi` sets; rename preview lists the tracks.
  - [x] `.m3u` playlists follow renamed/moved discs; "Create .m3u playlist" batch action.
  - [x] `.m3u` grouping: with "Group" on, the discs a playlist lists sit under one header named after disc 1
        without its disc tag (`Rom.Playlist`, set after each scan, not stored). Cached rows group before the scan
        ends (`M3uPlaylist.FindNear`); the folder watcher sees `.m3u` changes. Discs without a playlist group by
        title without the disc tag.
  - [x] Discs are not duplicates of each other: duplicate detection, the duplicates filter and 1G1R key on the disc
        number too (`IMultiDiscRom` for GameCube, Dreamcast, Xbox 360; else the "(Disc n)" tag, `DiscTag`). Before,
        "remove duplicates" and 1G1R could trash disc 2.
  - [x] Split files (`SplitFile`): `Game.iso.0/.1`, `Game.xc0`/`.ns0`, `Game.wbfs` + `.wbf1`, `Game.nsp/00`. Part 0
        is the rom; the other parts are its companions (move, rename, delete, undo, import). Parsed as the whole
        game's extension, read through all parts (`FileUtils.OpenDiscImage`, Switch NSP/XCI), sized and hashed as one
        file, verified against DATs as one. A change to a later part alone is not seen by the incremental scan.
  - [ ] ParserHarness on real PS1/Dreamcast files (none on the dev machine).

## Phase D: Plugins

- [x] **[P1] D1** Plugin identity: one validated id (no path characters), unique (a user plugin can't claim a
      bundled plugin's name and read its secrets), `PluginName` must equal the attribute.
- [x] **[P1] D2** Services handed to plugins are an allow-list; `IServiceProvider`, `IServiceScopeFactory`,
      `PluginManager`, `LibraryScanner`, HTTP factories are never exposed without permission.
- [x] **[P1] D3** Plugin data lives under `<Base>/PluginData/<id>` (re-importing a zip wiped settings and secrets);
      re-import replaces the plugin after a restart instead of half-deleting a loaded one.
- [x] **[P1] D4** Changes made before a plugin action failed or was cancelled can still be undone.
- [x] **[P1] D5** Approval pins every DLL in the plugin folder, hashed from the bytes that are loaded.
- [x] **[P2] D6** Only assemblies the plugin contract needs are shared with the host; dependencies aren't probed as
      plugins; failed `InitializeAsync` disposes the plugin; hooks get a timeout and run independently;
      `UpdateMetadataAsync` safe in parallel; approvals stored atomically beside settings; zip import capped;
      secrets created with mode 0600; API version major.minor.
- [x] **[P2] D7** Bundled plugins: IGDB secret in the request body, per-game error handling, 429 back-off,
      main-game matching; GameTDB and RAWG per-item errors and throttling; Playlists sorts ordinally; URLs not logged.
- [ ] **[P2] D8** Later (API): first-class metadata providers, media kinds, read-only rom access, custom columns,
      shared HTTP helper with rate limits — prerequisites for RetroAchievements and ScreenScraper.

## Phase E: UI

- [x] **[P0] E1** Global exception handling (dispatcher + unobserved tasks); commands log and show errors
      instead of closing the app.
- [x] **[P1] E2** Title databases load off the UI thread and once per console (not on every scan).
- [x] **[P1] E3** Closing (or installing an update) while operations run asks first.
- [x] **[P1] E4** Download manager: entries updated on the UI thread, `.part` files, cancel is not "completed",
      errors shown, retry.
- [x] **[P1] E5** Rescans keep selection, sort and scroll; renamed rows stay selected.
- [x] **[P1] E6** "All consoles" scans can be cancelled; removed console pages dispose their watchers.
- [x] **[P1] E7** Operations and Downloads panels scroll; the console toolbar wraps / overflows on small windows.
- [x] **[P1] E8** Search is debounced; row strings cached; property reflection cached per type; removals batched;
      progress throttled.
- [x] **[P1] E9** Broken 1G1R string ("$Europe…others.Count"); remaining hard-coded strings to `Strings.resx`;
      `LocalizationTests` reject `$`/code in values.
- [x] **[P2] E10** Subscriptions not duplicated on refresh; cover loads cancellable and bounded; menu icons cached;
      context-menu selection O(n); save backup/restore and DAT parsing off the UI thread; typed sort for
      size/date/version; "no matches" and load-error states; accessibility names and contrast.
- [ ] **[P2] E11** (started: page view model split into list/filter, commands and saves partial files) Later: split `ConsoleViewModelBase` (list / commands / scan controller), keyed incremental row
      store shared by console pages and Library, VM lifetimes owned by a factory, settings injected.

## Phase F: Performance on big libraries

- [x] **[P1] F1** DAT indexes built once per console and invalidated by fingerprint (not re-listed per rom).
- [x] **[P1] F2** `HashCache` saves batched; `RomHashRepository` batched with an index.
- [x] **[P2] F3** Scanner: `AsNoTracking` for unchanged rows, file info reused from the listing.
- [x] **[P2] F4** Log sink: buffered writer, size-based rotation.
- [x] **[P2] F5** Console registry built once at load.
- [x] **[P1] F6** Listing in parallel (one folder level at a time, several folders at once), pruned by the parsers
      (`IFolderPruner`: a Vita game only needs `sce_sys/param.sfo`); network drives parse 4 files at once like local
      ones; the network poll of the folder watcher uses the same listing. U:\ (Vita share): listing 77 s → 4 s.

## Phase G: Tests and tools

- [x] **[P1] G1** Tests never touch the real `settings.json` or base folder (module initializer).
- [x] **[P1] G2** Regression tests for every P0/P1 fixed above; parser fixtures for SNES region/path, Saturn,
      GBA, PS3 layout, PS2 images.
- [x] **[P2] G3** ParserHarness: `--json` without a count, sorted file order, timed-out parses not misattributed,
      temp DB removed.
- [x] **[P2] G4** Timing-based tests replaced by awaited completions.

## Phase H: Drives — catalog, in-place organize, placement

Goal: several drives (often all nearly full) act as one library without data crossing drives unless asked. Know
which drive holds every game, update and DLC, plugged in or not. Design: [ADR 0004](decisions/0004-drive-identity.md).
Order: H1–H6 first (everything else needs volume identity).

### Drive catalog

- [x] **[P1] H1** `Volumes` (core): resolve a path to a volume id, label, FS, size, free space (Windows serial,
      Linux FS UUID, network path, macOS mount point; opt-in `.rommanager-volume.json` marker wins). Tests with a fake resolver.
- [x] **[P1] H2** Migration: `Volumes` table; `LibraryFiles.VolumeId`, `VolumePath`, `Detached`. Filled on the next
      scan without re-parsing. `DatabaseStartup` copies `Volumes` and detached rows on rebuild.
- [x] **[P0] H3** Remap on letter change: a missing root whose volume is mounted elsewhere is rewritten in Settings
      (`DriveRemap`, before each console scan) and its rows re-pointed (`VolumeCatalog`), with no re-parse. Test: same files under `E:` → `F:` → zero
      parses, overrides and hashes follow.
- [ ] **[P1] H4** (core done: detached rows, also when another drive takes the letter) Catalog outlives Settings: rows under no configured root become `Detached` (read-only, not
      watched) instead of deleted. "Forget drive" removes a volume and its rows (confirm). Rename/move/delete/hash
      are disabled for offline and detached rows.
- [ ] **[P1] H5** UI: `Drive` grid column (label or user name, offline marker) and filter; Dashboard "Drives" section,
      one card per volume: name, online/last seen, capacity/free bar, games/updates/DLC per console, actions
      (rename drive, label drive, export, forget). Offline rows dimmed.
- [ ] **[P1] H6** Cross-drive reports: missing update/DLC and the details pane say where each related item is
      ("Update v1.2: on *Archive HDD* (offline)"); search covers offline and detached drives.
- [ ] **[P2] H7** Export/import a drive's catalog: JSON (format version, volume, files with relative path, size,
      mtime, rom snapshots) and flat CSV (console, title, title id, type, version, region, path, size). Importing
      JSON adds an `Imported` volume with detached rows; a real scan of that volume replaces them. Optional
      "write the catalog to the drive root after each scan" (off by default; the only write to a ROM drive outside an
      operation, so opt-in per drive).

### Organize in place (feature 1)

- [ ] **[P1] H8** `RomOrganizer` (core): path template per console, relative to the library root holding the file.
      `/` separates folders and each segment is sanitised; extension kept. Placeholders: the rename set plus
      `{BaseTitle}` / `{BaseTitleID}` (the linked game for updates/DLC, so they land in their game's folder) and
      `{Console}`. Default: `{BaseTitle} [{BaseTitleID}]/{TitleName} [{Type}][v{Version}]`. Settings:
      `OrganizeTemplates[consoleId]`, editor with live preview (reuse the rename dialog).
- [ ] **[P0] H9** Safety rules, enforced in the planner and checked again when executing: the destination is on the
      **same volume** as the source (compare volume ids, not drive letters; this catches junctions and mount
      points); never outside the file's root; existing destination → skip with reason; two roms → one destination
      → both skipped; `.cue`/`.gdi`/`.m3u` sets and split files move as one unit (`RomMover.PlanSetMove`, sheet
      rewrite); folder-format roms move as their folder; roms sharing a file move once. Folders emptied by the
      operation are removed (only those, only inside the root). Journaled, undoable after restart.
- [ ] **[P1] H10** "Organize" command (selection, console, or a whole drive from its card): plan → preview grouped
      by drive with skip reasons → enqueue. An update/DLC whose game is on another drive stays on its own drive
      under the same `{BaseTitle}` folder name, so both drives have the same layout.
- [ ] **[P2] H11** Auto-organize after scan, per console (off by default). Runs without a dialog only when every move
      in the plan is same-volume and nothing conflicts; otherwise a status-bar notice "N files to organize, M
      conflicts — Review". Never while another operation on the console runs; the watcher ignores its own moves.
      Always in the operations panel and undoable.

### Placement: choosing the drive (feature 1, "automatic")

- [ ] **[P1] H12** `PlacementPolicy` (core): for each item, the destination root among the console's library folders,
      with the reason shown in the plan. Rules in order, each can be switched off in Settings:
      1. the user picked a folder → that folder;
      2. update/DLC → its base game's folder, if that is on the same volume as the source or fits there;
      3. a library folder on the **same volume** as the source → that (instant move, no copy);
      4. the library folder with the **most free space** that fits the item plus a reserve
         (`Settings.MinFreeSpaceGB`, default 2 GB);
      5. nothing fits → item skipped with "No drive has room (needs X)".
      Free space is counted down as the plan assigns items, so a batch does not overfill one drive.
- [ ] **[P1] H13** Used by Add to library (folder picker becomes "Automatic" by default), Move (pre-selects the
      suggestion, still editable) and the download manager when it saves into the library.
- [ ] **[P2] H14** "Free up a drive" plan: for a full drive, suggest moves of whole games (with their updates/DLC) to
      drives that fit them. Shown as a plan only; nothing is automatic across drives.

Tests: volume resolver fakes (letter change, two drives, junction into another volume), planner rules (same
volume, conflicts, sets, shared files, base game on another drive), placement order and running free space,
detached rows surviving a scan and a DB rebuild, export → import round trip.

## Carried over from v6

- [ ] **[P2]** Edit metadata of several roms at once (publisher, developer, genres) through the override store.
- [ ] **[P2]** RetroAchievements (needs D8 and per-console RA hashing in core).
- [ ] **[P2]** ScreenScraper (needs D8 and developer credentials).
- [ ] **[P2]** Ryujinx saves, PCSX2/DuckStation memory cards, RetroArch `saves`.

## Later: architecture

- One file-operation engine (plan → journal step → execute → mark done) for rename, move, group, import, undo and
  trash, with crash resume; every file list from `RomUtils.GetRomFiles`.
- User data (overrides, hashes) in a store that is never auto-reset; `LibraryFiles` stays a disposable cache.
- Static singletons (`RomManagerConfiguration`, `Settings.Instance`, `HashCache.Default`, `DatIndex.Cache`,
  `ConsoleModules`) become injected services.
- `RomOperationService` split into one command per operation; the queue owns undo.
- `Rom.Equals` by reference with explicit key comparers where (TitleID, Path) is meant.
