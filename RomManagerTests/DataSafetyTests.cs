using System.Globalization;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Base.Library;
using RomManagerShared.Interfaces;
using RomManagerShared.Logging;
using RomManagerShared.Switch;
using RomManagerShared.Utils;
using RomManagerShared.Utils.Dat;

namespace RomManagerTests;

/// <summary>Regression tests for roadmap v7 Phase A (data safety) and Phase F (performance).</summary>
public sealed class DataSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("datasafety").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string Write(string relative, string content = "x")
    {
        var path = Path.GetFullPath(Path.Combine(_dir, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task WaitFinished(QueuedOperation op)
    {
        for (int i = 0; i < 500 && !op.IsFinished; i++) await Task.Delay(20, Ct);
        op.IsFinished.Should().BeTrue();
    }

    private AppDbContext NewDb(out string path)
    {
        path = Path.Combine(_dir, $"{Guid.NewGuid():N}.db");
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path}").Options);
        db.Database.Migrate();
        return db;
    }

    // ── A2: never delete a destination this call did not create ───────────

    [Fact]
    public void A2_MoveDirectoryVerified_RefusesAnExistingDestination()
    {
        var src = Path.GetDirectoryName(Write("src/game/a.bin", "a"))!;
        var mine = Write("dst/game/keep.txt", "mine");
        var dest = Path.GetDirectoryName(mine)!;

        var act = () => RomMover.MoveDirectoryVerified(src, dest, Ct);

        act.Should().Throw<IOException>();
        File.ReadAllText(mine).Should().Be("mine");
        File.Exists(Path.Combine(src, "a.bin")).Should().BeTrue();
    }

    [Fact]
    public void A2_CopyDirectoryVerified_OnFailure_RemovesOnlyWhatItCreated()
    {
        var src = Path.GetDirectoryName(Write("src/game/a.bin", "a"))!;
        var existing = Path.Combine(_dir, "existing");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "other.txt"), "other");
        var dest = Path.Combine(existing, "new", "deeper", "game");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var act = () => RomMover.CopyDirectoryVerified(src, dest, cancelled.Token);

        act.Should().Throw<OperationCanceledException>();
        Directory.Exists(Path.Combine(existing, "new")).Should().BeFalse("the folders this copy created are removed");
        File.ReadAllText(Path.Combine(existing, "other.txt")).Should().Be("other");
        File.Exists(Path.Combine(src, "a.bin")).Should().BeTrue();
    }

    [Fact]
    public void A2_UndoOntoAReCreatedFolder_FailsInsteadOfWipingIt()
    {
        var moved = Path.GetDirectoryName(Write("library/Game/data.bin", "game"))!;
        var original = Path.Combine(_dir, "roms", "Game");
        var userFile = Write("roms/Game/new save.sav", "precious");

        var act = () => RomOperationService.ApplyRestorePlan([new PathMove(moved, original, true)], Ct);

        act.Should().Throw<IOException>();
        File.ReadAllText(userFile).Should().Be("precious");
        File.ReadAllText(Path.Combine(moved, "data.bin")).Should().Be("game");
    }

    [Fact]
    public void A2_ImportCopy_DoesNotTouchADestinationThatAppearedAfterThePlan()
    {
        var source = Path.GetDirectoryName(Write("incoming/Game/disc.iso", "new"))!;
        var destination = Path.Combine(_dir, "library", "Console", "Game");
        var plan = new List<ImportItem> { new(source, true, [], new ConsoleDescriptor(typeof(string), "X", "X"), destination, null) };
        var theirs = Write("library/Console/Game/theirs.bin", "theirs"); // appeared after the plan was shown

        var result = LibraryImport.Execute(plan, ImportMode.Copy, null, Ct);

        result.Failed.Should().ContainSingle();
        result.Created.Should().BeEmpty();
        File.ReadAllText(theirs).Should().Be("theirs");
        File.Exists(Path.Combine(destination, "disc.iso")).Should().BeFalse();
    }

    // ── A3: common root, relative paths, failures reported ────────────────

    [Fact]
    public void A3_FindCommonRoot_EndsWithASeparator_AndADriveRootIsAbsolute()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_dir))!;

        RomMover.FindCommonRoot([Path.Combine(root, "a", "x"), Path.Combine(root, "b")]).Should().Be(root);
        RomMover.FindCommonRoot([Path.Combine(_dir, "a", "b"), Path.Combine(_dir, "a", "c")])
            .Should().Be(Path.Combine(_dir, "a") + Path.DirectorySeparatorChar);
    }

    [Fact]
    public void A3_RelativeUnder_NeverClimbsOutOfTheTarget()
    {
        RomMover.RelativeUnder(Path.Combine(_dir, "a"), Path.Combine(_dir, "b", "game.nes")).Should().Be("game.nes");
        RomMover.RelativeUnder(Path.Combine(_dir, "a"), Path.Combine(_dir, "a", "sub", "game.nes")).Should().Be(Path.Combine("sub", "game.nes"));
        RomMover.RelativeUnder("", Path.Combine(_dir, "game.nes")).Should().Be("game.nes");
    }

    [Fact]
    public void A3_MoveWithASourceRootThatDoesNotContainTheFile_LandsInTheTarget()
    {
        var file = Write("roms/game.nes");
        var target = Path.Combine(_dir, "target");
        var rom = new Game { Path = file };

        var result = new RomMover(target).MoveFiles([rom], commonSourceRoot: Path.Combine(_dir, "elsewhere", "deep"))
            .Should().ContainSingle().Subject;

        result.Success.Should().BeTrue();
        rom.Path.Should().Be(Path.Combine(target, "game.nes"));
    }

    [Fact]
    public async Task A3_ATargetThatCannotBeCreated_FailsTheOperation()
    {
        var file = Write("roms/game.nes");
        var blocker = Write("blocker"); // a file where the target folder's parent should be
        var service = new RomOperationService(new OperationQueue(), new ServiceCollection().BuildServiceProvider());

        var results = new RomMover(Path.Combine(blocker, "target")).MoveFiles([new Game { Path = file }]);
        results.Should().ContainSingle().Which.Success.Should().BeFalse();

        var op = service.EnqueueMove([new Game { Path = file }], Path.Combine(blocker, "target"));
        await WaitFinished(op);
        op.State.Should().Be(OperationState.Failed);
        File.Exists(file).Should().BeTrue();
    }

    // ── A4: undo after cancel or failure ──────────────────────────────────

    [Fact]
    public async Task A4_ACancelledOperationThatChangedFiles_StaysUndoable_AndKeepsItsJournalEntry()
    {
        var a = Write("src/a-" + Guid.NewGuid().ToString("N") + ".nes");
        var b = Write("src/b-" + Guid.NewGuid().ToString("N") + ".nes");
        var journalPath = Path.Combine(_dir, "journal.json");
        var queue = new OperationQueue();
        var service = new RomOperationService(queue, new ServiceCollection().BuildServiceProvider(), new OperationJournal(journalPath));
        QueuedOperation? op = null;
        // Cancel as soon as the first file has moved: the second one is never touched.
        void OnLog(string entry)
        {
            if (entry.Contains(Path.GetFileName(a), StringComparison.Ordinal) && entry.Contains("Moved", StringComparison.Ordinal))
                queue.Cancel(op!);
        }
        LogSink.LogAdded += OnLog;
        try
        {
            var roms = new List<Rom> { new Game { Path = a }, new Game { Path = b } };
            op = service.EnqueueMove(roms, Path.Combine(_dir, "dst"), Path.Combine(_dir, "src"));
            await WaitFinished(op);
        }
        finally { LogSink.LogAdded -= OnLog; }

        op.State.Should().Be(OperationState.Cancelled);
        File.Exists(a).Should().BeFalse();
        File.Exists(b).Should().BeTrue();
        op.CanUndo.Should().BeTrue();

        queue.ClearFinished();
        new OperationJournal(journalPath).Entries.Should().ContainSingle("a half-done operation keeps its undo");

        var later = new OperationQueue();
        new RomOperationService(later, new ServiceCollection().BuildServiceProvider(), new OperationJournal(journalPath)).RestoreJournal();
        var restored = later.Operations.Should().ContainSingle().Subject;
        await later.UndoAsync(restored);
        restored.State.Should().Be(OperationState.Undone);
        File.Exists(a).Should().BeTrue();
    }

    [Fact]
    public async Task A4_CancelDuringTheRun_DoesNotOverwriteCompleted()
    {
        var queue = new OperationQueue();
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var op = queue.Enqueue("ignores cancel", async (_, _) =>
        {
            started.SetResult();
            await release.Task; // finishes its work whatever the token says
        });
        await started.Task.WaitAsync(Ct);

        queue.Cancel(op);
        op.State.Should().Be(OperationState.Running, "a running operation is asked to stop, not marked cancelled");
        release.SetResult();
        await WaitFinished(op);

        op.State.Should().Be(OperationState.Completed);
        queue.Cancel(op);
        op.State.Should().Be(OperationState.Completed);
    }

    [Fact]
    public async Task A4_AFailedUndo_CanBeRetried()
    {
        var queue = new OperationQueue();
        int attempts = 0;
        var op = queue.Enqueue("work", (_, _) => Task.CompletedTask, _ =>
            ++attempts == 1 ? throw new IOException("locked") : Task.CompletedTask);
        await WaitFinished(op);

        await queue.UndoAsync(op);
        op.State.Should().Be(OperationState.Failed);
        op.ErrorMessage.Should().Contain("locked");
        op.CanUndo.Should().BeTrue();

        await queue.UndoAsync(op);
        op.State.Should().Be(OperationState.Undone);
        op.CanUndo.Should().BeFalse();
    }

    [Fact]
    public async Task A4_AFailedOperationWithChanges_IsUndoable_WithoutChanges_IsNot()
    {
        var queue = new OperationQueue();
        QueuedOperation? partial = null;
        partial = new QueuedOperation
        {
            Name = "partial",
            ExecuteAsync = (_, _) =>
            {
                partial!.HasUndoableChanges = true;
                throw new IOException("disk full");
            },
            UndoAsync = _ => Task.CompletedTask,
        };
        queue.Enqueue(partial);
        var nothing = queue.Enqueue("nothing", (_, _) => throw new IOException("x"), _ => Task.CompletedTask);
        await WaitFinished(partial);
        await WaitFinished(nothing);

        partial.State.Should().Be(OperationState.Failed);
        partial.CanUndo.Should().BeTrue();
        nothing.CanUndo.Should().BeFalse();
    }

    [Fact]
    public void A4_CancelledImport_ReturnsWhatItDid_WithItsUndo()
    {
        var console = new ConsoleDescriptor(typeof(string), "X", "X");
        var lib = Path.Combine(_dir, "library", "X");
        var plan = new[] { "one.iso", "two.iso", "three.iso" }
            .Select(n => new ImportItem(Write("in/" + n), false, [], console, Path.Combine(lib, n), null)).ToList();
        using var cts = new CancellationTokenSource();
        var cancelAfterFirst = new SyncProgress(_ => cts.Cancel());

        var result = LibraryImport.Execute(plan, ImportMode.Move, cancelAfterFirst, cts.Token);

        result.Cancelled.Should().BeTrue();
        result.Done.Should().Be(1);
        result.Undo.Should().ContainSingle().Which.From.Should().Be(Path.Combine(lib, "one.iso"));
        File.Exists(Path.Combine(_dir, "in", "two.iso")).Should().BeTrue();

        RomOperationService.ApplyRestorePlan(result.Undo, Ct);
        File.Exists(Path.Combine(_dir, "in", "one.iso")).Should().BeTrue();
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class CountingAction : IConsoleRomAction, IUndoableRomAction
    {
        private int _lastRun;
        public List<int> Undone { get; } = [];
        public string Name => "Count";
        public string Description => Name;
        public string? IconKey => null;
        public string Category => "Test";
        public bool SupportsBulk => true;
        public bool CanExecute(IEnumerable<Rom> selectedRoms) => true;
        public bool CanUndo => _lastRun > 0;

        public Task ExecuteAsync(IEnumerable<Rom> selectedRoms, IServiceProvider services, CancellationToken cancellationToken = default,
            IProgress<double>? progress = null)
        {
            _lastRun++;
            return Task.CompletedTask;
        }

        public Task UndoAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        {
            Undone.Add(_lastRun);
            return Task.CompletedTask;
        }

        public Func<IServiceProvider, CancellationToken, Task>? CaptureUndo()
        {
            var run = _lastRun;
            return (_, _) => { Undone.Add(run); return Task.CompletedTask; };
        }
    }

    [Fact]
    public async Task A4_AnActionsUndo_RestoresItsOwnRun()
    {
        var queue = new OperationQueue();
        var service = new RomOperationService(queue, new ServiceCollection().BuildServiceProvider());
        var action = new CountingAction();

        var first = service.EnqueueAction(action, []);
        await WaitFinished(first);
        var second = service.EnqueueAction(action, []);
        await WaitFinished(second);

        await queue.UndoAsync(first);

        action.Undone.Should().Equal(1);
    }

    private sealed class FailingAfterChangeAction : IConsoleRomAction, IUndoableRomAction
    {
        public bool Changed { get; private set; }
        public bool Undone { get; private set; }
        public string Name => "Fails";
        public string Description => Name;
        public string? IconKey => null;
        public string Category => "Test";
        public bool SupportsBulk => true;
        public bool CanExecute(IEnumerable<Rom> selectedRoms) => true;
        public bool CanUndo => Changed;

        public Task ExecuteAsync(IEnumerable<Rom> selectedRoms, IServiceProvider services, CancellationToken cancellationToken = default,
            IProgress<double>? progress = null)
        {
            Changed = true;
            throw new IOException("network went away");
        }

        public Task UndoAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        {
            Undone = true;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A4_ActionThatFailsAfterChangingSomething_StaysUndoable()
    {
        var queue = new OperationQueue();
        var service = new RomOperationService(queue, new ServiceCollection().BuildServiceProvider());
        var action = new FailingAfterChangeAction();

        var op = service.EnqueueAction(action, []);
        await WaitFinished(op);

        op.State.Should().Be(OperationState.Failed);
        op.CanUndo.Should().BeTrue();
        await queue.UndoAsync(op);
        action.Undone.Should().BeTrue();
    }

    // ── A5: save restore stays inside the game's save locations ───────────

    [Fact]
    public void A5_Restore_RefusesAManifestThatPointsOutsideTheSaveLocations()
    {
        var rom = new Game { Path = Write("roms/Zelda.gba"), TitleID = "ZELD" };
        var save = Write("roms/Zelda.sav", "v1");
        var victim = Path.GetDirectoryName(Write("documents/Important/file.txt", "precious"))!;
        var zip = Path.Combine(_dir, "backup.zip");
        SaveData.Backup([new SaveLocation(save, false, "test"), new SaveLocation(victim, true, "crafted")], zip);
        File.WriteAllText(save, "v2");
        var allowed = SaveData.AllowedTargets("GBA", rom, null, Path.Combine(_dir, "appdata"), Path.Combine(_dir, "documents"));

        var act = () => SaveData.Restore(zip, allowed);

        act.Should().Throw<InvalidDataException>().WithMessage("*Important*");
        File.ReadAllText(Path.Combine(victim, "file.txt")).Should().Be("precious");
        File.ReadAllText(save).Should().Be("v2", "nothing is restored when one target is refused");
    }

    [Fact]
    public void A5_Restore_BacksUpEveryTargetFirst()
    {
        var rom = new Game { Path = Write("roms/Zelda.gba"), TitleID = "ZELD" };
        var save = Write("roms/Zelda.sav", "v1");
        var zip = Path.Combine(_dir, "backup.zip");
        SaveData.Backup([new SaveLocation(save, false, "test")], zip);
        File.WriteAllText(save, "v2");
        var kept = Path.Combine(_dir, "before.zip");

        SaveData.Restore(zip, SaveData.AllowedTargets("GBA", rom, null, Path.Combine(_dir, "appdata"), Path.Combine(_dir, "documents")), kept)
            .Should().Be(kept);

        File.ReadAllText(save).Should().Be("v1");
        SaveData.Contents(kept).Should().ContainSingle().Which.Path.Should().Be(save);
        using var archive = System.IO.Compression.ZipFile.OpenRead(kept);
        using var reader = new StreamReader(archive.Entries.First(e => e.Name.EndsWith(".sav", StringComparison.Ordinal)).Open());
        reader.ReadToEnd().Should().Be("v2");
    }

    [Fact]
    public void A5_WhyNotAllowed_RejectsRelativePathsAndTheRootItself()
    {
        var root = Path.Combine(_dir, "emu", "saves");
        var allowed = new SaveRestoreTargets([root], []);

        SaveData.WhyNotAllowed("relative/save", true, allowed).Should().NotBeNull();
        SaveData.WhyNotAllowed(root, true, allowed).Should().NotBeNull();
        SaveData.WhyNotAllowed(Path.Combine(root, "..", "other"), true, allowed).Should().NotBeNull();
        SaveData.WhyNotAllowed(Path.Combine(root, "GAME01"), true, allowed).Should().BeNull();
    }

    // ── A6: database reset only for a broken file, and keeps overrides/hashes ──

    [Theory]
    [InlineData(5, false)]  // SQLITE_BUSY
    [InlineData(6, false)]  // SQLITE_LOCKED
    [InlineData(13, false)] // SQLITE_FULL
    [InlineData(10, false)] // SQLITE_IOERR
    [InlineData(11, true)]  // SQLITE_CORRUPT
    [InlineData(26, true)]  // SQLITE_NOTADB
    [InlineData(1, true)]   // SQLITE_ERROR (a migration step failed)
    public void A6_OnlyCorruptionOrSchemaErrorsResetTheDatabase(int code, bool reset) =>
        DatabaseStartup.IsBrokenDatabase(new SqliteException("x", code)).Should().Be(reset);

    [Fact]
    public void A6_IOErrorsDoNotResetTheDatabase() =>
        DatabaseStartup.IsBrokenDatabase(new IOException("disk full")).Should().BeFalse();

    [Fact]
    public void A6_ARebuiltDatabase_KeepsOverridesAndHashes()
    {
        string path;
        using (var db = NewDb(out path))
        {
            db.RomMetadataOverrides.Add(new RomMetadataOverride { Console = "NES", RomKey = "path:/a.nes", RomType = "Game", Title = "Kept" });
            db.RomHashes.Add(new RomHash { Value = "abc", Filename = "a", Extension = ".nes" });
            db.SaveChanges();
            // A migration that is recorded as not applied but whose index exists: re-applying it fails.
            db.Database.ExecuteSqlRaw("DELETE FROM __EFMigrationsHistory WHERE MigrationId = (SELECT MAX(MigrationId) FROM __EFMigrationsHistory)");
        }
        SqliteConnection.ClearAllPools();

        var aside = DatabaseStartup.MigrateOrReset(
            () => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path}").Options), path);

        aside.Should().NotBeNull();
        Path.GetFileName(aside).Should().MatchRegex(@"\.broken-\d{8}-\d{6}$");
        using var rebuilt = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path}").Options);
        rebuilt.RomMetadataOverrides.Should().ContainSingle().Which.Title.Should().Be("Kept");
        rebuilt.RomHashes.Should().ContainSingle().Which.Value.Should().Be("abc");
    }

    // ── A8: scans skip folders they cannot read ───────────────────────────

    [Fact]
    public void A8_EnumerationSkipsSystemAndInaccessibleFolders()
    {
        var rom = Write("lib/game.nes");
        var hidden = Path.Combine(_dir, "lib", "System Volume Information");
        Write("lib/System Volume Information/junk.nes");
        if (OperatingSystem.IsWindows())
            new DirectoryInfo(hidden).Attributes |= FileAttributes.System | FileAttributes.Hidden;
        else
            File.SetUnixFileMode(hidden, UnixFileMode.None);
        try
        {
            var files = FileUtils.GetFilesInDirectoryWithExtensions(Path.Combine(_dir, "lib"), ["nes"]);

            files.Should().Contain(rom);
            if (OperatingSystem.IsWindows() || Environment.UserName != "root")
                files.Should().HaveCount(1);
        }
        finally
        {
            if (OperatingSystem.IsWindows()) new DirectoryInfo(hidden).Attributes = FileAttributes.Directory;
            else File.SetUnixFileMode(hidden, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void A8_HiddenFilesAreStillListed()
    {
        var rom = Write("lib/hidden.nes");
        if (OperatingSystem.IsWindows()) File.SetAttributes(rom, FileAttributes.Hidden);

        FileUtils.GetFilesInDirectoryWithExtensions(Path.Combine(_dir, "lib"), ["nes"]).Should().Contain(rom);
    }

    // ── A9: one unreadable cached row ─────────────────────────────────────

    private sealed class TitleParser : IRomParser<SwitchConsole>
    {
        public int Calls;
        public List<string> Extensions { get; set; } = ["nsp"];
        public Task<List<Rom>> ProcessFile(string path)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<List<Rom>>([new SwitchGame { TitleID = Path.GetFileNameWithoutExtension(path), Path = path }]);
        }
    }

    [Fact]
    public async Task A9_AnUnreadableCachedRow_IsSkippedOnLoad_AndReparsedOnScan()
    {
        var root = Path.Combine(_dir, "switch");
        Write("switch/A.nsp");
        Write("switch/B.nsp");
        using var db = NewDb(out _);
        var parser = new TitleParser();
        var manager = new ConsoleManager<SwitchConsole>(new RomParserExecutor<SwitchConsole>([parser]));
        var scanner = new LibraryScanner(db);
        (await scanner.ScanAsync(manager, "Switch", root, ct: Ct)).Should().HaveCount(2);

        var row = db.LibraryFiles.Single(f => f.Path.EndsWith("B.nsp"));
        row.RomsJson = "[{\"Type\":\"RomManagerShared.Base.Game\",\"Data\":{\"Size\":\"not a number\"}}]";
        db.SaveChanges();

        using var fresh = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(db.Database.GetDbConnection().ConnectionString).Options);
        (await new LibraryScanner(fresh).LoadCachedAsync("Switch", Ct)).Select(r => r.TitleID).Should().Equal("A");

        var rescanned = await new LibraryScanner(fresh).ScanAsync(manager, "Switch", root, ct: Ct);
        rescanned.Select(r => r.TitleID).Should().BeEquivalentTo(["A", "B"]);
        parser.Calls.Should().Be(3, "only the unreadable row is parsed again");
    }

    // ── A10: culture ──────────────────────────────────────────────────────

    [Fact]
    public void A10_FormatFileSize_IsTheSameInEveryCulture()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            FileUtils.FormatFileSize(1536).Should().Be("1.50 KB");
            FileUtils.FormatFileSize(1536L * 1024 * 1024 * 1024).Should().Be("1.50 TB");
            FileUtils.FormatFileSize(3L * 1024 * 1024 / 2).Should().Be("1.50 MB");
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData("2", "1.1")]
    [InlineData("1.10", "1.9")]
    [InlineData("B", "a")]
    [InlineData("b", "A")]
    [InlineData("1", "")]
    public void A10_RevisionsCompareByTheirParts(string newer, string older) =>
        OneGameOneRom.RevisionKey(newer).CompareTo(OneGameOneRom.RevisionKey(older)).Should().BePositive();

    [Fact]
    public void A10_RevLowerCaseLettersCountAsLetters() =>
        OneGameOneRom.RevisionKey("a").Should().Be(OneGameOneRom.RevisionKey("A"));

    private static Game Named(string name)
    {
        var rom = new Game { Path = $"/roms/{name}.gb" };
        rom.AddTitleName(DatIndex.CleanTitle(name));
        rom.Regions = DatIndex.RegionsFromName(name);
        rom.Hashes = [new RomHash { Type = HashTypeEnum.SHA1, Value = name, IsVerified = true, Description = name }];
        return rom;
    }

    [Fact]
    public void A10_OneGameOneRom_KeepsRev2OverRev1Point1()
    {
        var rev11 = Named("Metroid (USA) (Rev 1.1)");
        var rev2 = Named("Metroid (USA) (Rev 2)");

        OneGameOneRom.Select([rev2, rev11], OneGameOneRom.DefaultPriority).Should().ContainSingle().Which.Keep.Should().BeSameAs(rev2);
        OneGameOneRom.Select([rev11, rev2], OneGameOneRom.DefaultPriority).Should().ContainSingle().Which.Keep.Should().BeSameAs(rev2);
    }

    // ── A11: CSO index checked against the file ───────────────────────────

    [Fact]
    public void A11_ACsoWhoseIndexDoesNotFitTheFile_IsRejected()
    {
        var header = new byte[0x18 + 8];
        BitConverter.GetBytes(0x4F534943u).CopyTo(header, 0); // "CISO"
        BitConverter.GetBytes(0x18u).CopyTo(header, 4);
        BitConverter.GetBytes(1L << 40).CopyTo(header, 8); // claims a 1 TB image: far more index than the file holds
        BitConverter.GetBytes(0x800u).CopyTo(header, 0x10);

        var act = () => CsoStream.TryOpen(new MemoryStream(header));

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void A11_OpenDiscImage_ReleasesTheFileWhenTheCsoIsBad()
    {
        var path = Path.Combine(_dir, "bad.cso");
        var header = new byte[0x18 + 8];
        BitConverter.GetBytes(0x4F534943u).CopyTo(header, 0);
        BitConverter.GetBytes(0x18u).CopyTo(header, 4);
        BitConverter.GetBytes(1L << 40).CopyTo(header, 8);
        BitConverter.GetBytes(0x800u).CopyTo(header, 0x10);
        File.WriteAllBytes(path, header);

        FluentActions.Invoking(() => FileUtils.OpenDiscImage(path)).Should().Throw<InvalidDataException>();

        File.Delete(path); // would fail on Windows if the stream had leaked
        File.Exists(path).Should().BeFalse();
    }

    // ── A12: path-keyed overrides follow the file ─────────────────────────

    [Fact]
    public async Task A12_RekeyPaths_MovesFileAndFolderOverrides()
    {
        using var db = NewDb(out _);
        var oldFile = Path.Combine(_dir, "old", "a.nes");
        var oldFolder = Path.Combine(_dir, "old", "Game");
        db.RomMetadataOverrides.AddRange(
            new RomMetadataOverride { Console = "NES", RomKey = "path:" + oldFile, RomType = "Game", Title = "File" },
            new RomMetadataOverride { Console = "WiiU", RomKey = "path:" + Path.Combine(oldFolder, "code", "app.xml"), RomType = "Game", Title = "Folder" },
            new RomMetadataOverride { Console = "NES", RomKey = "0100ABC", RomType = "Game", Title = "By title ID" });
        await db.SaveChangesAsync(Ct);
        var newFile = Path.Combine(_dir, "new", "b.nes");
        var newFolder = Path.Combine(_dir, "new", "Game");

        var changed = await new MetadataOverrideStore(db).RekeyPathsAsync(
            [new PathMove(oldFile, newFile, false), new PathMove(oldFolder, newFolder, true)], Ct);

        changed.Should().Be(2);
        db.RomMetadataOverrides.Select(o => o.RomKey).Should().BeEquivalentTo(
            ["path:" + newFile, "path:" + Path.Combine(newFolder, "code", "app.xml"), "0100ABC"]);
    }

    [Fact]
    public async Task A12_RenamingARomWithoutTitleId_KeepsItsOverride()
    {
        var dbPath = Path.Combine(_dir, "ov.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        using (var db = new AppDbContext(options)) db.Database.Migrate();
        var services = new ServiceCollection().AddScoped(_ => new AppDbContext(options)).BuildServiceProvider();
        var file = Write("roms/old.nes");
        var rom = new Game { Path = file, Titles = [new() { Value = "New" }] };
        using (var db = new AppDbContext(options))
        {
            db.RomMetadataOverrides.Add(new RomMetadataOverride { Console = "", RomKey = MetadataOverrideStore.RomKey(rom), RomType = typeof(Game).FullName!, Title = "Mine" });
            db.SaveChanges();
        }
        var queue = new OperationQueue();
        var op = new RomOperationService(queue, services).EnqueueRename(rom, "{TitleName}");
        await WaitFinished(op);

        rom.Path.Should().Be(Path.Combine(_dir, "roms", "New.nes"));
        using (var db = new AppDbContext(options))
            db.RomMetadataOverrides.Single().RomKey.Should().Be(MetadataOverrideStore.RomKey(rom));

        await queue.UndoAsync(op);
        using (var db = new AppDbContext(options))
            db.RomMetadataOverrides.Single().RomKey.Should().Be("path:" + file);
    }

    // ── A13: the watcher comes back after an error ────────────────────────

    [Fact]
    public async Task A13_Watcher_IsRecreatedAfterAnError_AndStaysQuietAfterDispose()
    {
        var root = Path.Combine(_dir, "watched");
        Directory.CreateDirectory(root);
        int changes = 0;
        var watcher = new LibraryWatcher(root, ["nsp"], TimeSpan.FromMilliseconds(100));
        watcher.Changed += () => Interlocked.Increment(ref changes);

        watcher.SimulateError(new InternalBufferOverflowException("overflow"));
        for (int i = 0; i < 100 && !watcher.IsWatching; i++) await Task.Delay(20, Ct);
        watcher.IsWatching.Should().BeTrue();
        await Task.Delay(300, Ct);
        var afterError = Volatile.Read(ref changes);
        afterError.Should().BeGreaterThan(0, "an error asks for a rescan");

        File.WriteAllText(Path.Combine(root, "new.nsp"), "x");
        for (int i = 0; i < 100 && Volatile.Read(ref changes) == afterError; i++) await Task.Delay(20, Ct);
        Volatile.Read(ref changes).Should().BeGreaterThan(afterError, "the new watcher sees files");

        watcher.Dispose();
        var atDispose = Volatile.Read(ref changes);
        File.WriteAllText(Path.Combine(root, "late.nsp"), "x");
        await Task.Delay(300, Ct);
        Volatile.Read(ref changes).Should().Be(atDispose);
    }

    [Fact]
    public async Task A13_AWatcherThatKeepsFailingAtOnce_StopsRetrying_AndPolls()
    {
        // Windows out of resources for change notifications (many folders watched on a share) fails every new
        // watcher at once: re-creating it in a loop froze the app and filled the log.
        var root = Path.Combine(_dir, "failing");
        Directory.CreateDirectory(root);
        using var watcher = new LibraryWatcher(root, ["nsp"], TimeSpan.FromMilliseconds(100), TimeSpan.Zero);

        for (int failure = 0; failure < 3; failure++)
        {
            for (int i = 0; i < 300 && !watcher.IsWatching; i++) await Task.Delay(20, Ct);
            watcher.SimulateError(new IOException("Insufficient system resources exist to complete the requested service."));
        }

        watcher.GaveUpWatching.Should().BeTrue();
        watcher.IsPolling.Should().BeTrue("the folder is still checked for changes");
        await Task.Delay(300, Ct);
        watcher.IsWatching.Should().BeFalse("no new watcher after giving up");
    }

    // ── Renamer: case-only folder rename, preview collisions ──────────────

    [Fact]
    public async Task Rename_ACaseOnlyFolderRename_KeepsTheName()
    {
        var folder = Path.Combine(_dir, "zelda");
        Write("zelda/code/app.xml", "<app/>");
        var rom = new RomManagerShared.WiiU.WiiUGame
        {
            Path = Path.Combine(folder, "code", "app.xml"), IsFolderFormat = true, Titles = [new() { Value = "Zelda" }],
        };

        var result = (await FileRenamer.RenameFilesAsync([rom], "{TitleName}", null, Ct)).Should().ContainSingle().Subject;

        result.Success.Should().BeTrue();
        Path.GetFileName(result.DestinationPath).Should().Be("Zelda");
        new DirectoryInfo(_dir).GetDirectories().Select(d => d.Name).Should().Contain("Zelda").And.NotContain("Zelda (1)");
    }

    [Fact]
    public async Task Rename_PreviewShowsTwoRomsMappingToTheSameName_AsTheRealRunDoes()
    {
        var a = new Game { Path = Write("roms/a.nes"), Titles = [new() { Value = "Same" }] };
        var b = new Game { Path = Write("roms/b.nes"), Titles = [new() { Value = "Same" }] };

        var preview = FileRenamer.PreviewRename([a, b], "{TitleName}");
        var real = await FileRenamer.RenameFilesAsync([a, b], "{TitleName}", null, Ct);

        preview.Select(r => Path.GetFileName(r.DestinationPath)).Should().Equal("Same.nes", "Same (1).nes");
        real.Select(r => Path.GetFileName(r.DestinationPath)).Should().Equal(preview.Select(r => Path.GetFileName(r.DestinationPath)));
    }

    // ── F1: DAT indexes cached per console ────────────────────────────────

    private static bool MatchTestSystem(string fileName) => fileName.StartsWith("TestSystem", StringComparison.OrdinalIgnoreCase);

    private static string Dat(params string[] games) =>
        "<?xml version=\"1.0\"?><datafile>" + string.Concat(games.Select(g =>
            $"<game name=\"{g}\"><rom name=\"{g}.bin\" size=\"1\" crc=\"0000000{g.Length}\" sha1=\"{g.ToLowerInvariant()}\"/></game>")) + "</datafile>";

    [Fact]
    public void F1_DatIndex_IsBuiltOnce_AndRebuiltWhenTheDatsChange()
    {
        var dats = Path.Combine(_dir, "dats");
        Directory.CreateDirectory(dats);
        File.WriteAllText(Path.Combine(dats, "TestSystem (A).dat"), Dat("Alpha"));
        File.WriteAllText(Path.Combine(dats, "Other.dat"), Dat("Ignored"));
        DatIndex.Invalidate();

        var first = DatIndex.ForConsole(dats, MatchTestSystem);
        first.Should().NotBeNull();
        first!.Games.Should().Equal("Alpha");
        DatIndex.ForConsole(dats, MatchTestSystem).Should().BeSameAs(first);
        var fingerprint = DatIndex.Fingerprint(dats, MatchTestSystem);
        fingerprint.Should().NotBeEmpty();

        File.WriteAllText(Path.Combine(dats, "TestSystem (B).dat"), Dat("Beta"));
        DatIndex.Invalidate();

        var second = DatIndex.ForConsole(dats, MatchTestSystem);
        second.Should().NotBeSameAs(first);
        second!.Games.Should().BeEquivalentTo(["Alpha", "Beta"]);
        DatIndex.Fingerprint(dats, MatchTestSystem).Should().NotBe(fingerprint);
    }

    [Fact]
    public void F1_NoMatchingDats_GivesNoIndexAndNoFingerprint()
    {
        var dats = Path.Combine(_dir, "nodats");
        Directory.CreateDirectory(dats);
        DatIndex.Invalidate();

        DatIndex.ForConsole(dats, MatchTestSystem).Should().BeNull();
        DatIndex.Fingerprint(dats, MatchTestSystem).Should().BeEmpty();
    }

    // ── F2: hashes stored in one batch ────────────────────────────────────

    [Fact]
    public async Task F2_RomHashRepository_AddsOnlyNewHashes()
    {
        using var db = NewDb(out _);
        var repo = new RomHashRepository(db);

        (await repo.AddIfNewRange([new RomHash { Value = "a", Filename = "x" }, new RomHash { Value = "b", Filename = "x" },
            new RomHash { Value = "a", Filename = "x" }], Ct)).Should().Be(2);
        (await repo.AddIfNewRange([new RomHash { Value = "a", Filename = "x" }, new RomHash { Value = "a", Filename = "y" }], Ct)).Should().Be(1);

        db.RomHashes.Count().Should().Be(3);
    }
}
