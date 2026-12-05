# RomManager

Cross-platform ROM library manager (.NET 10 + Avalonia). Scans ROM folders per console, parses
headers/containers, enriches metadata from title databases, and offers rename/move/dedupe/hash
actions plus a plugin system.

Docs: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · [docs/ROADMAP.md](docs/ROADMAP.md) (v7 plan; v1–v6 in ROADMAP-v1.md … ROADMAP-v6.md) ·
[docs/decisions/](docs/decisions/) (ADRs).

## Build / run / test

```sh
dotnet build RomManager.UI/AvaloniaUI.Desktop/AvaloniaUI.Desktop.csproj
dotnet run   --project RomManager.UI/AvaloniaUI.Desktop
dotnet test --project RomManagerTests/RomManagerTests.csproj
# Parser smoke test against real ROM files (see tools/ParserHarness/README.md)
dotnet run --project tools/ParserHarness -- PS4Console "Y:\roms\PS4" 5
```

- SDK pinned in `global.json` (10.0.103, rollForward latestFeature).
- Package versions live in `Directory.Packages.props` (central package management); `PackageReference`
  items carry no `Version`. Solution file: `RomManager.slnx`.
- Desktop is the only head (Android/Browser heads were removed; see git history).
- Warnings are errors in every project (the solution builds with zero warnings). Vendored code in
  `Consoles/Xbox/ISO2GOD` and `Consoles/ThreeDS/Ctr` is marked `#nullable disable warnings`.

## Layout

| Path | What |
|---|---|
| `RomManager.Abstractions/` | Plugin contract (`IPlugin`, `IPluginContext`) and rom model (`Rom`, `Game`, enums); namespaces `RomManagerShared.Base`/`.Utils`, forwarded from RomManagerShared |
| `RomManagerShared/` | Core library: scanning, library DB (EF Core), operations, DAT matching, plugins, utils. No console code |
| `Consoles/<Name>/` | One module assembly per console (`RomManager.Consoles.<Name>`): `<Name>Console` with `[ConsoleInfo]`, parsers, title-info providers, manager, options. Copied to `<app>/Consoles/`; removing a DLL removes that console |
| `RomManagerShared/Base/` | `ConsoleManager<T>`, `OperationQueue`, library scanner, actions |
| `RomManagerShared/Utils/` | File/hash/download utils, `PluginManager`, renamer, mover, duplicate detector, DAT matching (`Utils/Dat`) |
| `RomManager.UI/AvaloniaUI/` | UI library: `App.axaml.cs` (DI composition root), ViewModels, AXAML Views (`MainView` shell, `DashboardView`, `ConsoleView`, `RomDetailsView`); `ViewLocator` maps VM → view |
| `RomManager.UI/AvaloniaUI.Desktop/` | Desktop head (the only head that matters) |
| `SkyEditor.IO/` | Vendored binary IO lib (net10.0) used by 3DS code |
| `RomManagerTests/` | xunit v3 + AwesomeAssertions: parsers (synthetic fixtures), scanner, DB, DI, view models, plugins |
| `SamplePlugin/` | Reference plugin implementation |
| `tools/ParserHarness/` | Console app that runs every console's parsers on real files |

## How the pipeline works (short)

1. `ConsoleModules.Load` (ADR 0003) loads `Consoles/*.dll`; `ConsoleModules.Register` reflects over them and, for every `GamingConsole`
   subtype `T`, registers (scoped): all `IRomParser<T>`, `ITitleInfoProvider<T>`,
   `IUpdateVersionProvider<T>`, `IRomOrganizer<T>`, `RomParserExecutor<T>`,
   `TitleInfoProviderManager<T>`, and `ConsoleManager<T>` (or its subclass, e.g. `SwitchManager`).
   **New implementations are picked up automatically — no manual registration.**
2. `ConsoleViewModel<T>.LoadData` → `LibraryScanner.LoadCachedAsync` (instant) →
   `ConsoleManager<T>.Setup()` (loads title DBs) → `LibraryScanner.ScanAsync`: unchanged files come from
   the `LibraryFiles` table, new/changed ones are parsed in parallel and enriched.
3. `RomParserExecutor<T>.ParseAsync` runs every parser whose `Extensions` contains the file extension
   (skipping `IContentSniffer` parsers that rule out the file's header, see `FileMagic`) and merges results
   by `TitleID` (`Rom.MergeFrom`). A `.zip`/`.7z`/`.rar` (`RomArchive`, SharpCompress; RAR volumes are `SplitFile`
   parts) is parsed by extracting the entries the console reads to `Cache/Temp` (up to `RomArchive.MaxExtractBytes`);
   its roms keep the archive as their path.
4. Results are stored per file in `LibraryFiles` (JSON snapshot + parse error). What parsers log while
   parsing a file becomes its "not recognised" reason (`ParseDiagnostics`).

## Configuration

- `AvaloniaUI/config.json` (copied to output, shipped): `GlobalPaths` (BaseDirectory, empty = `%AppData%/GeneralRomManager`;
  Database, logs, plugins, cache), TitleDB URLs. Personal values (BaseDirectory, per-console `RomPath`) go in the
  git-ignored `AvaloniaUI/config.local.json`, layered on top and copied only in Debug. Bound to typed options: core
  `AppOptions` (`RomManagerConfiguration.Options`, also `IOptionsMonitor<AppOptions>` in DI); each module binds its own
  `Consoles:<Id>` section with `RomManagerConfiguration.ForConsole<T>(id)` (`<X>ConfigSection` classes; defaults in the
  property initialisers, so missing keys never read as null). File edits reload while running (not BaseDirectory).
- `settings.json` (`Settings.Instance`, via `ISettingsStore`/`JsonSettingsStore`): next to the exe if one is there
  (portable), else `%AppData%/RomManager/`. Atomic saves; a corrupt file is kept aside. User overrides (paths, columns, theme). Settings
  win over config.json for ROM paths. `ILibraryRoots` (`LibraryRoots`) gives each console's folders: the
  primary one plus `ConsoleExtraLibraryPaths`; all are scanned as one library.
- Switch keys: `%USERPROFILE%\.switch\prod.keys` and `title.keys` (requirement `switch.prod_keys`).
- Logs go to `GlobalPaths.ErrorLogs` via `AppLog.Info/Warn/Error` (MEL; category = calling file) — check it first when a parser
  "returns 0 roms": exceptions are caught and swallowed per parser.

## Conventions

- C# latest, nullable enabled, file-scoped namespaces, collection expressions (`[]`).
- Culture-independent code: `ToLowerInvariant`/`ToUpperInvariant` (`.editorconfig` makes CA1304/CA1311 errors),
  `CultureInfo.InvariantCulture` for dates/numbers that end up in file names or data, `VersionKey` to compare versions.
- Parsers implement `IRomParser<T>` with lowercase extension list; return `[]` (not null) on failure
  and log via `AppLog.Warn`. Implement `IHasRequirements` if the parser needs keys/files/tools.
- Console-specific ROM properties shown in the grid need `[UiProperty(...)]`.
- UI text lives in `AvaloniaUI/Resources/Strings.resx` (English only for now): AXAML uses `{x:Static res:Strings.Key}`,
  C# `Strings.Key` / `string.Format(Strings.Key, ...)`. Keys that are also data (property names, filter values) stay
  literal in code and are shown through `Labels.Property`/`Labels.Value`. Log messages stay plain English.
- **Open ROM files read-only**: `new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)`.
  Never bare `FileMode.Open` (requests write + exclusive lock; fails on read-only shares, locks
  emulators). Always dispose streams.
- Parsers must not write next to the ROM or into the base folder; extracted assets go under
  `RomManagerConfiguration.GetCachePath()`.
- No external programs in the scan path and no binaries in the repo (ADR 0002). Optional tools are
  user-supplied, default to `<BaseDirectory>/Tools/`, and run in `Cache/Temp`.
- Namespaces match folders in RomManagerShared (`NamespaceTests` enforces it; vendored `Consoles/ThreeDS/Ctr` keeps
  `DotNet3dsToolkit`). Persisted rom types are stored by full name: don't rename their namespaces.

## Adding a console

1. New project `Consoles/<Name>/RomManager.Consoles.<Name>.csproj` (just `<Project Sdk="Microsoft.NET.Sdk" />`;
   `Consoles/Directory.Build.props` adds the core reference) with `<Name>Console : GamingConsole` + `[ConsoleInfo]`,
   `<Name>Game : Rom` (+ Update/DLC), optional `<Name>Manager`, `Parsers/<X>Parser : IRomParser<<Name>Console>`.
   Add it to `RomManager.slnx`; the desktop head, tests and harness pick it up by glob. A module must not use
   another module's types: move shared code to core.
2. Point the console at a folder (Settings, or `Consoles.<Name>.RomPath` in `config.local.json`).
3. Run `tools/ParserHarness` against real files (use `--snapshot`/`--compare` around parser changes)
   and add a fixture-based test with a synthetic file.
4. Bump `LibraryScanner.ScanVersion` whenever parser output changes.

## Git

- Plain commit messages, no AI attribution / `Co-Authored-By` trailers.
- Don't commit ROMs, keys, `settings.json` with personal paths, `*.db`, or tool binaries.
