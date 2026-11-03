# Roadmap v7

Written 2026-11-03 after [v6](ROADMAP-v6.md), from a full review of the code base (core, console modules, UI,
plugins, tests, build) and the multi-file plan in [MULTI-FILE-ROMS.md](MULTI-FILE-ROMS.md).

Legend: **[P0]** data safety or correctness, **[P1]** high value, **[P2]** nice to have.
IDs (`A1`, `B3`, …) are referenced from commits and tests.

---

## Phase 0: Dependencies and build

- [x] **[P2]** Avalonia 12.1.4 → 12.1.5, CHDSharp 1.5.2 → 1.6.2. Everything else is current; transitive packages
      (HarfBuzzSharp, SQLitePCLRaw, Roslyn) follow Avalonia/EF and are not pinned by hand.
- [ ] **[P2]** CI: NuGet cache, run the tests on every OS in the release workflow (only Windows today).
- [ ] **[P2]** Plugin template and SamplePlugin: `EnableDynamicLoading`, Abstractions reference without runtime
      assets, so a plugin that uses a NuGet package ships its DLLs.

## Phase A: Data safety (core)

- [ ] **[P0] A1** `Trash`: `FOF_NOCONFIRMATION` silently deleted items too big for the Recycle Bin. Add
      `FOF_WANTNUKEWARNING` and fail instead of deleting permanently.
- [ ] **[P0] A2** `RomMover`: a failed copy deleted the destination even when it existed before (undo onto a
      re-created folder wiped it). Refuse an existing destination; on failure remove only what this call created.
      Same in `LibraryImport.CopyEntry`.
- [ ] **[P1] A3** `RomMover`: copy fallback only for cross-volume moves (a locked file on the same volume no longer
      leaves a half-deleted source); common root with trailing separator, never `..` outside the target; a failed
      space check or `CreateDirectory` reports failure; no space check for same-volume moves; space check on the
      real mount on Linux/macOS.
- [ ] **[P1] A4** Undo after cancel or partial failure: operations with a non-empty undo plan stay undoable;
      their journal entry is kept. Import catches cancellation and returns its partial result (with undo).
      Undo runs through the queue's semaphore; `Cancel` cannot overwrite a completed state.
- [ ] **[P1] A5** Save restore only writes under known save roots (emulator folders, next to the ROM) and
      backs up every target in the manifest first.
- [ ] **[P1] A6** `DatabaseStartup`: only reset on schema/corruption errors (not a locked or full disk); copy
      `RomMetadataOverrides` and `RomHashes` into the rebuilt database. Invariant timestamp in the file name.
- [ ] **[P1] A7** `FileDownloader`: download to `.part` and move into place, timeout + cancellation, failures
      reported; one shared `HttpClient`. Same for the UI download manager.
- [ ] **[P1] A8** Scans skip inaccessible folders (`System Volume Information`, `$RECYCLE.BIN` at a drive root).
- [ ] **[P1] A9** One cached row that no longer deserialises is re-parsed instead of breaking the console page.
- [ ] **[P1] A10** Culture: `{Size}` in file names, timestamps in file names, 1G1R revision parsing
      (`Rev 1.1` < `Rev 2`, `rev a`).
- [ ] **[P2] A11** `OpenDiscImage` leaks its stream on failure; `CsoStream` checks header/index sizes;
      `EmulatorLauncher` passes arguments as a list.
- [ ] **[P2] A12** Metadata overrides keyed by path follow renames and moves.
- [ ] **[P2] A13** `LibraryWatcher`: re-creates a watcher whose folder came back; no timer after `Dispose`.
- [ ] **[P2] A14** Remove dead code (`GenericSingleFileRomOrganizer`, `VersionInfoProviderManager`, `RomHashIdentifier`,
      `DuplicateDetector.FindDuplicates`, unused `FileUtils`/`RomUtils`/`FileRenamer`/`RomMover` helpers,
      `MoveFileToErrorFiles` which wrote next to ROMs).

## Phase B: Console modules (parsers and title databases)

- [ ] **[P0] B1** SNES and Saturn roms had no `Path` (no DAT names, rename/move/hash skipped them).
- [ ] **[P0] B2** PS3 `PARAM.SFO` in HDD/RPCS3 layout resolved to `dev_hdd0/game` (every title as one game):
      2 levels only under `PS3_GAME`. Core guard: a base folder at or above a library root falls back to the
      marker file (MULTI-FILE A).
- [ ] **[P0] B3** Wii U cdecrypt ran inside the ROM folder and left `content/` behind: runs in `Cache/Temp`,
      with a timeout, and everything it made is removed.
- [ ] **[P0] B4** SNES region: full country-code table (Japan showed as Europe). `.smc` accepted. Header detection
      scores LoROM/HiROM/ExHiROM and never throws on odd sizes.
- [ ] **[P0] B5** PS2 (MULTI-FILE A): disc images are not folder formats; extracted folders get an `IFolderLayout`
      (boot file → 1 level); OPL parts and `SOUND.01`-style files are not games; more serial prefixes.
- [ ] **[P1] B6** Switch titledb: keyed by title ID (blawar files are keyed by nsuId, so enrichment never matched);
      the base game of an update/DLC is `id & ~0x1FFF`; related-game lookups no longer write the game's data onto
      the DLC; the parser's version is never replaced by the DB's; invariant parsing.
- [ ] **[P1] B7** N64: no garbage developer from byte 0x3B; title ID is the 4-char game code.
- [ ] **[P1] B8** 3DS: CIA/3DS opened through a read-only stream (no whole-file read, no read/write mapping);
      region files that are missing are skipped, not fatal.
- [ ] **[P1] B9** Xbox: ISO streams disposed (files stayed locked after a scan); unique temp file for xextool;
      one `.xbe` parser, `default.xbe` only; ISO parsers check the platform.
- [ ] **[P1] B10** Wii GameTDB: region/language strings mapped instead of `Enum.Parse` throwing; dictionary lookup.
- [ ] **[P1] B11** GBA: game code validated, full region table. DS/GBA/Wii U: one shared Nintendo region helper.
- [ ] **[P1] B12** Saturn: magic check, header at 0 or 0x10, 112-byte title, every region letter.
- [ ] **[P1] B13** PS3/Vita SFO categories: `GD` is an update on PS3; Vita `gd/gc` game, `gp` patch, `ac` DLC.
- [ ] **[P1] B14** Wii U WikiBrew scrape: cached on disk with a TTL, https, short IDs no longer abort it.
- [ ] **[P2] B15** Streams through `FileUtils.OpenRead`; culture fixes (Switch `ToUpper`, Saturn date, 3DS/Wii
      `int.Parse`); WAD common key kept in memory; Vita folder roms use the marker file as `Path`; PS1 vs PS2 sniffing.
- [ ] **[P2] B16** Dead code: always-false `Is*Rom` helpers, `PSVitaRomOrganizer`, unused SNES/PS2 helpers.
- [ ] **[P1] B17** New: encrypted CIA title ID/version from the plain header/TMD; DS DAT provider; Xbox 360 STFS
      (`CON `/`LIVE`/`PIRS`) title ID, name and icon without xextool.
- [ ] **[P2] B18** Later: Saturn/PCE CD cue, Sega CD, 32X, Atari 7800/Lynx, WonderSwan, NGP, Virtual Boy, PS3 ISO,
      GameTDB `wiiutdb.xml`, NSZ/XCZ metadata (ZstdSharp).

## Phase C: Multi-file roms

The whole of [MULTI-FILE-ROMS.md](MULTI-FILE-ROMS.md) Phase B/C: `CueSheet`/`GdiSheet` readers in core,
`Rom.CompanionFiles`, `RomUtils.GetRomFiles`, move/rename/delete/hash/group as one unit, sheet rewrite on rename,
incomplete-set errors, `.m3u` handling. Plus:

- [ ] **[P0] C1** Sheet readers and `GetRomFiles`; move, group, delete and undo act on every file of a set.
- [ ] **[P1] C2** Rename renames tracks and rewrites `FILE` lines; cue sets sum every track for the size.
- [ ] **[P1] C3** Import: companions come from what the sheet references, not a name prefix ("Sonic.cue"
      claimed "Sonic 2.iso").
- [ ] **[P1] C4** Incomplete sets are reported as such.
- [ ] **[P2] C5** `.m3u` grouping, per-track DAT verify, split files.

## Phase D: Plugins

- [ ] **[P1] D1** Plugin identity: one validated id (no path characters), unique (a user plugin can't claim a
      bundled plugin's name and read its secrets), `PluginName` must equal the attribute.
- [ ] **[P1] D2** Services handed to plugins are an allow-list; `IServiceProvider`, `IServiceScopeFactory`,
      `PluginManager`, `LibraryScanner`, HTTP factories are never exposed without permission.
- [ ] **[P1] D3** Plugin data lives under `<Base>/PluginData/<id>` (re-importing a zip wiped settings and secrets);
      re-import replaces the plugin after a restart instead of half-deleting a loaded one.
- [ ] **[P1] D4** Changes made before a plugin action failed or was cancelled can still be undone.
- [ ] **[P1] D5** Approval pins every DLL in the plugin folder, hashed from the bytes that are loaded.
- [ ] **[P2] D6** Only assemblies the plugin contract needs are shared with the host; dependencies aren't probed as
      plugins; failed `InitializeAsync` disposes the plugin; hooks get a timeout and run independently;
      `UpdateMetadataAsync` safe in parallel; approvals stored atomically beside settings; zip import capped;
      secrets created with mode 0600; API version major.minor.
- [ ] **[P2] D7** Bundled plugins: IGDB secret in the request body, per-game error handling, 429 back-off,
      main-game matching; GameTDB and RAWG per-item errors and throttling; Playlists sorts ordinally; URLs not logged.
- [ ] **[P2] D8** Later (API): first-class metadata providers, media kinds, read-only rom access, custom columns,
      shared HTTP helper with rate limits — prerequisites for RetroAchievements and ScreenScraper.

## Phase E: UI

- [ ] **[P0] E1** Global exception handling (dispatcher + unobserved tasks); commands log and show errors
      instead of closing the app.
- [ ] **[P1] E2** Title databases load off the UI thread and once per console (not on every scan).
- [ ] **[P1] E3** Closing (or installing an update) while operations run asks first.
- [ ] **[P1] E4** Download manager: entries updated on the UI thread, `.part` files, cancel is not "completed",
      errors shown, retry.
- [ ] **[P1] E5** Rescans keep selection, sort and scroll; renamed rows stay selected.
- [ ] **[P1] E6** "All consoles" scans can be cancelled; removed console pages dispose their watchers.
- [ ] **[P1] E7** Operations and Downloads panels scroll; the console toolbar wraps / overflows on small windows.
- [ ] **[P1] E8** Search is debounced; row strings cached; property reflection cached per type; removals batched;
      progress throttled.
- [ ] **[P1] E9** Broken 1G1R string ("$Europe…others.Count"); remaining hard-coded strings to `Strings.resx`;
      `LocalizationTests` reject `$`/code in values.
- [ ] **[P2] E10** Subscriptions not duplicated on refresh; cover loads cancellable and bounded; menu icons cached;
      context-menu selection O(n); save backup/restore and DAT parsing off the UI thread; typed sort for
      size/date/version; "no matches" and load-error states; accessibility names and contrast.
- [ ] **[P2] E11** Later: split `ConsoleViewModelBase` (list / commands / scan controller), keyed incremental row
      store shared by console pages and Library, VM lifetimes owned by a factory, settings injected.

## Phase F: Performance on big libraries

- [ ] **[P1] F1** DAT indexes built once per console and invalidated by fingerprint (not re-listed per rom).
- [ ] **[P1] F2** `HashCache` saves batched; `RomHashRepository` batched with an index.
- [ ] **[P2] F3** Scanner: `AsNoTracking` for unchanged rows, file info reused from the listing.
- [ ] **[P2] F4** Log sink: buffered writer, size-based rotation.
- [ ] **[P2] F5** Console registry built once at load.

## Phase G: Tests and tools

- [ ] **[P1] G1** Tests never touch the real `settings.json` or base folder (module initializer).
- [ ] **[P1] G2** Regression tests for every P0/P1 fixed above; parser fixtures for SNES region/path, Saturn,
      GBA, PS3 layout, PS2 images.
- [ ] **[P2] G3** ParserHarness: `--json` without a count, sorted file order, timed-out parses not misattributed,
      temp DB removed.
- [ ] **[P2] G4** Timing-based tests replaced by awaited completions.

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
