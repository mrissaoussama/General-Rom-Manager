// Runs every console's parsers (wired exactly like the app) against real files.
// Usage:
//   ParserHarness <ConsoleTypeName> <directory> [maxFiles]
//   ParserHarness all <paths.json> [maxFiles]      paths.json: { "PS4Console": "Y:\roms\PS4", ... }
//   add --library to run the incremental scanner twice (temp DB) and compare timings
//   add --snapshot <file> to save results, --compare <file> to diff against a saved snapshot (exit 2 on diff)
//   add --json to print one JSON document (per file: console, ms, roms, reason) on stdout; progress goes to stderr
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared;
using RomManagerShared.Base;
using Microsoft.EntityFrameworkCore;
using RomManagerShared.Base.Database;
using RomManagerShared.Base.Library;
using RomManagerShared.Configuration;
using RomManagerShared.Interfaces;
using RomManagerShared.Utils;

if (args.Length < 2)
{
    Console.WriteLine("Usage: ParserHarness <ConsoleTypeName|all> <directory|paths.json> [maxFiles]");
    return 1;
}

// --json: stdout carries only the JSON document.
var stdout = Console.Out;
var jsonOutput = args.Contains("--json");
if (jsonOutput) Console.SetOut(Console.Error);

var configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
RomManagerConfiguration.Load(configPath);

var services = new ServiceCollection();
services.AddLogging();
// Console modules are referenced by the harness, so they sit next to it.
ConsoleModules.Load("RomManager.Consoles.*.dll", AppContext.BaseDirectory);
ConsoleModules.Register(services);
services.AddDbContext<AppDbContext>(_ => { }, ServiceLifetime.Scoped);
services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<AppDbContext>());
var provider = services.BuildServiceProvider();

// import <folder>: the "Add to library" plan of a folder (console of each entry, or why it is skipped), as the app
// detects it.
if (args[0] == "import")
{
    using var scope = provider.CreateScope();
    var extensions = new Dictionary<Type, IReadOnlyCollection<string>>();
    var executors = new Dictionary<Type, IRomParserExecutor>();
    foreach (var d in ConsoleModules.Descriptors)
        if (scope.ServiceProvider.GetService(typeof(RomParserExecutor<>).MakeGenericType(d.ConsoleType)) is IRomParserExecutor executor)
        {
            executors[d.ConsoleType] = executor;
            extensions[d.ConsoleType] = executor.GetSupportedExtensions();
        }
    var import = new LibraryImport(ConsoleModules.Descriptors, extensions, (console, path, header) => executors[console].MightParse(path, header),
        (console, path) => executors[console].Claims(path));
    var watch = Stopwatch.StartNew();
    var last = 0L;
    var lookWatch = Stopwatch.StartNew();
    string? lookingAt = null;
    var looking = new SyncProgress<string>(f =>
    {
        if (lookingAt is not null) Console.Error.WriteLine($"   listed {lookWatch.ElapsedMilliseconds,7}ms {lookingAt}");
        Console.Error.WriteLine($"   looking in {f}");
        lookingAt = f;
        lookWatch.Restart();
    });
    var plan = import.Plan(LibraryImport.Entries(args[1]), args[1], ImportMode.Move,
        new SyncProgress<ImportProgress>(p =>
        {
            var ms = watch.ElapsedMilliseconds;
            if (ms - last > 500) Console.Error.WriteLine($"   slow: {ms - last}ms {Path.GetFileName(p.Last.Source)}");
            last = ms;
        }), looking: looking);
    foreach (var item in plan.OrderBy(i => i.Console?.DisplayName).ThenBy(i => i.Source, StringComparer.OrdinalIgnoreCase))
        Console.WriteLine($"{item.Console?.DisplayName ?? "-",-22} {(item.Skip is null ? "" : "[" + item.Skip + "] ")}{Path.GetRelativePath(args[1], item.Source)}");
    Console.WriteLine($"## {plan.Count} entries in {watch.ElapsedMilliseconds}ms: " + string.Join(", ",
        plan.GroupBy(i => i.Console?.DisplayName ?? "skipped").Select(g => $"{g.Key} {g.Count()}")));
    return 0;
}

// fixnames <ConsoleTypeName> <folder> [--apply]: folders of an installed layout (Vita app/patch/addcont) that do not
// have the name the console expects, as FolderLayouts.PlanNameFixes plans them. Dry run unless --apply; with --apply
// the moves are written to fixnames-<time>.json (From/To, to undo by hand) next to the harness.
if (args[0] == "fixnames")
{
    var type = ConsoleModules.ConsoleTypes.First(t => t.Name == args[1]);
    using var scope = provider.CreateScope();
    var executor = (IRomParserExecutor)scope.ServiceProvider.GetRequiredService(typeof(RomParserExecutor<>).MakeGenericType(type));
    var watch = Stopwatch.StartNew();
    var files = FileUtils.GetFileInfosWithExtensions(args[2], [.. executor.GetSupportedExtensions(), .. RomArchive.Extensions], ScanOptions.DefaultParallelism,
        executor.SubfoldersToList).Select(f => f.FullName).Where(executor.Claims).ToList();
    Console.WriteLine($"## {files.Count} file(s) to parse ({watch.ElapsedMilliseconds}ms)");
    if (args.Contains("--diff-old"))
    {
        var old = FileUtils.GetFilesInDirectoryWithExtensions(args[2], executor.GetSupportedExtensions()).Where(executor.Claims).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in old.Except(files, StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"   ONLY OLD {f} -> {string.Join(", ", (await executor.ParseAsync(f)).Roms.Select(r => r.GetType().Name + " " + r.TitleID))}");
        return 0;
    }
    var roms = new List<Rom>();
    foreach (var file in files) roms.AddRange((await executor.ParseAsync(file)).Roms);
    var plan = FolderLayouts.PlanNameFixes(roms);
    foreach (var move in plan)
        Console.WriteLine(move.WillMove ? $"   {move.From}  →  {Path.GetFileName(move.To)}" : $"   SKIP {move.From}: {move.Skip}");
    Console.WriteLine($"## {roms.Count} rom(s), {plan.Count(m => m.WillMove)} folder(s) to rename, {plan.Count(m => !m.WillMove)} skipped ({watch.ElapsedMilliseconds}ms)");
    if (!args.Contains("--apply")) return 0;
    var log = Path.Combine(AppContext.BaseDirectory, $"fixnames-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}.json");
    var (moved, failed) = FolderLayouts.Execute(plan);
    File.WriteAllText(log, JsonSerializer.Serialize(plan.Where(m => m.WillMove && !failed.Any(f => f.Path == m.From))
        .Select(m => new { m.From, m.To }), new JsonSerializerOptions { WriteIndented = true }));
    foreach (var (path, error) in failed) Console.WriteLine($"   FAILED {path}: {error}");
    Console.WriteLine($"## renamed {moved}, failed {failed.Count}; log: {log}");
    return failed.Count == 0 ? 0 : 3;
}

// organize <ConsoleTypeName> <folder> <template> [--apply]: what the app's "Fix folder names", "One folder per game"
// and "Rename" do to the whole library, in that order (the library is parsed again after each step). Dry run unless
// --apply; with --apply every move is written to organize-<time>.json (From/To, in order, to undo by hand).
if (args[0] == "organize")
{
    var type = ConsoleModules.ConsoleTypes.First(t => t.Name == args[1]);
    var root = args[2];
    var template = args[3];
    var apply = args.Contains("--apply");
    // --rename-only: step 3 alone (what the app's Rename does after an import).
    var renameOnly = args.Contains("--rename-only");
    // --folder <template>: title folders' template (default FileRenamer.DefaultFolderTemplate).
    var folderAt = Array.IndexOf(args, "--folder");
    var folderTemplate = folderAt > 0 && folderAt + 1 < args.Length ? args[folderAt + 1] : FileRenamer.DefaultFolderTemplate;
    using var scope = provider.CreateScope();
    var executor = (IRomParserExecutor)scope.ServiceProvider.GetRequiredService(typeof(RomParserExecutor<>).MakeGenericType(type));
    var log = new List<object>();
    var failures = 0;
    // The console manager, set up and enriching as the app's scan does (title databases: names of DLC and updates).
    var manager = scope.ServiceProvider.GetRequiredService(typeof(ConsoleManager<>).MakeGenericType(type));
    await (Task)manager.GetType().GetMethod("Setup")!.Invoke(manager, null)!;
    var enrich = manager.GetType().GetMethod("EnrichAsync")!;

    async Task<List<Rom>> Parse()
    {
        var files = FileUtils.GetFileInfosWithExtensions(root, [.. executor.GetSupportedExtensions(), .. RomArchive.Extensions], ScanOptions.DefaultParallelism,
            executor.SubfoldersToList).Select(f => f.FullName).Where(executor.Claims).ToList();
        var roms = new List<Rom>();
        foreach (var file in files)
        {
            var parsed = (await executor.ParseAsync(file)).Roms;
            foreach (var rom in parsed) rom.Path ??= file;
            roms.AddRange(await (Task<List<Rom>>)enrich.Invoke(manager, [parsed, CancellationToken.None])!);
        }
        RomRelations.Link(roms);
        Console.WriteLine($"## {roms.Count} rom(s) in {files.Count} file(s)");
        return roms;
    }
    string Rel(string p) => Path.GetRelativePath(root, p);
    void Report(string step, IEnumerable<(string From, string To, string? Skip)> moves, List<(string Path, string? Error)>? failed = null)
    {
        Console.WriteLine($"# {step}");
        foreach (var (from, to, skip) in moves)
        {
            if (string.Equals(from, to, StringComparison.Ordinal) && skip is null) continue;
            var error = failed?.FirstOrDefault(f => f.Path == from).Error;
            Console.WriteLine(skip is not null ? $"   SKIP {Rel(from)}: {skip}"
                : error is not null ? $"   FAILED {Rel(from)}: {error}"
                : $"   {Rel(from)}  →  {Rel(to)}");
            if (skip is null && error is null && apply) log.Add(new { Step = step, From = from, To = to });
            if (error is not null) failures++;
        }
    }

    // 1. Title folders out of place in the console's layout, and layout names changed by hand.
    var library = await Parse();
    IReadOnlyList<FolderMove> fixes = renameOnly ? [] : FolderLayouts.PlanNameFixes(library);
    var fixFailed = apply ? FolderLayouts.Execute(fixes).Failed : [];
    Report("Fix folder names", fixes.Select(m => (m.From, m.To, m.Skip)), fixFailed);

    // 2. One folder per title (layout folders and packages), named by the template.
    if (apply && fixes.Any(m => m.WillMove)) library = await Parse();
    string? FolderName(IReadOnlyList<Rom> title) => FileRenamer.GenerateFolderName(FileRenamer.TitleRoms(title, library), folderTemplate);
    IReadOnlyList<FolderMove> folders = renameOnly ? [] : FolderLayouts.PlanGroupByGame(library, FolderName);
    var folderFailed = apply ? FolderLayouts.Execute(folders).Failed : [];
    Report("One folder per game (folders)", folders.Select(m => (m.From, m.To, m.Skip)), folderFailed);
    if (apply && folders.Any(m => m.WillMove)) library = await Parse();
    IReadOnlyList<(Rom Rom, string Destination)> files = renameOnly ? [] : RomGrouping.Plan(library, library, FolderName);
    var fileFailed = apply ? RomGrouping.Execute(files, library).Failed : [];
    Report("One folder per game (files)", files.Select(p => (p.Rom.Path!, p.Destination, (string?)null)), fileFailed);

    // 3. Rename every rom; title folders get the title's name.
    if (apply && files.Count > 0) library = await Parse();
    var renames = apply ? FileRenamer.RenameFiles(library, template, library: library, folderFormat: folderTemplate)
        : FileRenamer.PreviewRenames(library, template, library, folderTemplate);
    Report("Rename", renames.Select(r => (r.SourcePath, r.DestinationPath, r.Success ? null : r.ErrorMessage)));

    if (apply)
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"organize-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(log, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"## log: {path}");
    }
    return failures == 0 ? 0 : 3;
}

var paths = args[0] == "all"
    ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(args[1]))!
    : new Dictionary<string, string> { [args[0]] = args[1] };
// The count is optional: "--json" (or another option) in its place keeps the default.
var max = args.Length > 2 && int.TryParse(args[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count)
    ? count : 5;

var consoleTypes = ConsoleModules.ConsoleTypes;

// --library: run the real incremental scanner twice against a throwaway database.
if (args.Contains("--library"))
{
    var dbPath = Path.Combine(Path.GetTempPath(), $"harness-{Guid.NewGuid():N}.db");
    try
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options);
        db.Database.Migrate();
        var scanner = new LibraryScanner(db);
        var scan = typeof(LibraryScanner).GetMethod(nameof(LibraryScanner.ScanAsync))!;
        foreach (var ct in consoleTypes.Where(t => paths.ContainsKey(t.Name)))
        {
            using var scope = provider.CreateScope();
            var mgr = scope.ServiceProvider.GetRequiredService(typeof(ConsoleManager<>).MakeGenericType(ct));
            foreach (var pass in new[] { "first", "second" })
            {
                var sw = Stopwatch.StartNew();
                var task = (Task<List<Rom>>)scan.MakeGenericMethod(ct)
                    .Invoke(scanner, [mgr, ct.Name, paths[ct.Name], false, null, CancellationToken.None, null])!;
                var roms = await task;
                Console.WriteLine($"## {ct.Name} {pass} scan: {roms.Count} rom(s) in {sw.ElapsedMilliseconds}ms");
            }
        }
    }
    finally
    {
        // The throwaway database goes with the run (SQLite keeps pooled connections open until cleared).
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try { File.Delete(file); }
            catch (IOException ex) { Console.WriteLine($"Cannot delete {file}: {ex.Message}"); }
        }
    }
    return 0;
}

string? OptionValue(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
var snapshotPath = OptionValue("--snapshot");
var comparePath = OptionValue("--compare");
var results = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var report = new List<object>();

foreach (var ct in consoleTypes)
{
    if (!paths.TryGetValue(ct.Name, out var dir)) continue;
    var managerType = typeof(ConsoleManager<>).MakeGenericType(ct);
    var scope = provider.CreateScope();
    object mgr;
    try { mgr = scope.ServiceProvider.GetRequiredService(managerType); }
    catch (Exception ex) { Console.WriteLine($"## {ct.Name}: DI FAIL {ex.GetBaseException().Message}"); scope.Dispose(); continue; }

    var exec = mgr.GetType().GetProperty("RomParserExecutor")!.GetValue(mgr)!;
    var parsers = (System.Collections.IEnumerable)exec.GetType().GetField("Parsers")!.GetValue(exec)!;
    var exts = ((List<string>)exec.GetType().GetMethod("GetSupportedExtensions")!.Invoke(exec, null)!).Concat(RomArchive.Extensions).Distinct().ToList();
    Console.WriteLine($"## {ct.Name} [{mgr.GetType().Name}] parsers: {string.Join(",", parsers.Cast<object>().Select(p => p.GetType().Name))}");

    var sw = Stopwatch.StartNew();
    List<string> files;
    // Sorted, so the same files are picked on every run and snapshots compare like with like.
    // Only the files the parsers claim, as the scanner does (IPathFilter).
    var claims = (IRomParserExecutor)exec;
    try { files = FileUtils.GetFilesInDirectoryWithExtensions(dir, exts).Where(f => !f.Contains("$RECYCLE") && claims.Claims(f)).Order(StringComparer.Ordinal).Take(max).ToList(); }
    catch (Exception ex) { Console.WriteLine($"   enumerate FAIL {ex.Message}"); scope.Dispose(); continue; }
    Console.WriteLine($"   enumerate {sw.ElapsedMilliseconds}ms, testing {files.Count}");

    foreach (var f in files)
    {
        sw.Restart();
        // Each file's roms come from its own task's result, never from a list shared with other files: a parse that
        // timed out may still finish later and must not be credited to the next file.
        var parseFile = mgr.GetType().GetMethod("ParseFile")!;
        var (task, messages) = await ParseDiagnostics.CaptureAsync(async () =>
        {
            var t = (Task<List<Rom>>)parseFile.Invoke(mgr, [f])!;
            await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(90)));
            return t;
        });
        if (!task.IsCompleted)
        {
            Console.WriteLine($"   TIMEOUT {Path.GetFileName(f)}");
            report.Add(new { console = ct.Name, file = f, ms = sw.ElapsedMilliseconds, error = "timeout" });
            // The manager is still busy with that file (enrichment is not thread-safe): use a fresh one for the rest.
            // The old scope is left to the abandoned task.
            scope = provider.CreateScope();
            mgr = scope.ServiceProvider.GetRequiredService(managerType);
            continue;
        }
        if (task.IsFaulted)
        {
            Console.WriteLine($"   THROW {Path.GetFileName(f)}: {task.Exception!.GetBaseException().Message}");
            report.Add(new { console = ct.Name, file = f, ms = sw.ElapsedMilliseconds, error = task.Exception!.GetBaseException().Message });
            continue;
        }
        var added = task.Result;
        results[f] = RomSnapshot.Serialize(added);
        report.Add(new
        {
            console = ct.Name,
            file = f,
            ms = sw.ElapsedMilliseconds,
            roms = JsonDocument.Parse(results[f]).RootElement,
            reason = added.Count == 0 ? ParseDiagnostics.Summarize(messages) : null,
        });
        Console.WriteLine($"   {sw.ElapsedMilliseconds,6}ms {Path.GetFileName(f)} -> {added.Count} rom(s)");
        foreach (var r in added.Take(3))
            Console.WriteLine($"          {r.GetType().Name}: {r}");
    }
    scope.Dispose();
}
Console.WriteLine($"Parser errors are logged to {RomManagerConfiguration.GetErrorLogPath()}");
if (jsonOutput)
    stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    }));

if (snapshotPath is not null)
{
    File.WriteAllText(snapshotPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Snapshot written: {snapshotPath} ({results.Count} files)");
}
if (comparePath is not null)
{
    var baseline = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(comparePath))!;
    int diffs = 0;
    foreach (var (file, json) in results)
    {
        if (!baseline.TryGetValue(file, out var old)) { Console.WriteLine($"NEW     {file}"); diffs++; }
        else if (old != json) { Console.WriteLine($"CHANGED {file}\n  was: {old}\n  now: {json}"); diffs++; }
    }
    foreach (var file in baseline.Keys.Where(k => !results.ContainsKey(k)))
    {
        Console.WriteLine($"MISSING {file}");
        diffs++;
    }
    Console.WriteLine(diffs == 0 ? "Snapshot matches." : $"{diffs} difference(s).");
    return diffs == 0 ? 0 : 2;
}
return 0;

// Reports on the calling thread (Progress<T> posts to the thread pool, out of order).
sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
