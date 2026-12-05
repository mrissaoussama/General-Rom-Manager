using AwesomeAssertions;
using AvaloniaUI.Utils;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RomManagerShared;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Base.Library;
using RomManagerShared.Interfaces;
using RomManagerShared.Switch;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>Roadmap H1–H4 / ADR 0004: drive identity, letter changes, rows of unplugged drives.</summary>
public sealed class DriveCatalogTests : IDisposable
{
    /// <summary>Each "drive" is a temp folder; moving the folder and its entry here is a letter change.</summary>
    private sealed class FakeVolumes : IVolumeResolver
    {
        public Dictionary<string, string> Mounts { get; } = [];

        public VolumeInfo? Resolve(string path) =>
            Mounts.Where(m => Directory.Exists(m.Value) && Volumes.IsUnder(Path.GetFullPath(path), m.Value))
                .OrderByDescending(m => m.Value.Length)
                .Select(m => Info(m.Key, m.Value))
                .FirstOrDefault();

        public IReadOnlyList<VolumeInfo> MountedVolumes() =>
            [.. Mounts.Where(m => Directory.Exists(m.Value)).Select(m => Info(m.Key, m.Value))];

        private static VolumeInfo Info(string id, string mount) =>
            new(id, Volumes.WithSeparator(mount), "Label " + id, "NTFS", 1000, 400, VolumeKind.Fixed);
    }

    private sealed class CountingParser : IRomParser<SwitchConsole>
    {
        public int Calls;
        public List<string> Extensions { get; set; } = ["nsp"];
        public Task<List<Rom>> ProcessFile(string path)
        {
            Interlocked.Increment(ref Calls);
            var rom = new SwitchGame { TitleID = Path.GetFileNameWithoutExtension(path), Path = path, Icon = Path.ChangeExtension(path, ".png") };
            rom.AddTitleName(File.ReadAllText(path));
            return Task.FromResult<List<Rom>>([rom]);
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _dbPath;
    private readonly AppDbContext _db;
    private readonly FakeVolumes _volumes = new();
    private readonly CountingParser _parser = new();
    private readonly ConsoleManager<SwitchConsole> _manager;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public DriveCatalogTests()
    {
        _dbPath = Path.Combine(_dir, "lib.db");
        _db = NewContext();
        _db.Database.Migrate();
        _manager = new ConsoleManager<SwitchConsole>(new RomParserExecutor<SwitchConsole>([_parser]));
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private AppDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    // A drive with a "Switch" folder holding the given files (name → title).
    private string Drive(string id, string folder, params (string Name, string Title)[] files)
    {
        var mount = Path.Combine(_dir, folder);
        var roms = Path.Combine(mount, "Switch");
        Directory.CreateDirectory(roms);
        foreach (var (name, title) in files) File.WriteAllText(Path.Combine(roms, name), title);
        _volumes.Mounts[id] = mount;
        return roms;
    }

    private Task<List<Rom>> Scan(params string[] roots) =>
        new LibraryScanner(_db, _volumes).ScanAsync(_manager, "Switch", roots, false, null, _ct, _ => ScanOptions.Default);

    [Fact]
    public async Task H1_AScan_RecordsTheDriveAndWhereEachFileIsOnIt()
    {
        var roots = Drive("vol-a", "E", ("a.nsp", "A"));

        await Scan(roots);

        var volume = _db.Volumes.Should().ContainSingle().Subject;
        volume.Id.Should().Be("vol-a");
        volume.Label.Should().Be("Label vol-a");
        volume.LastMountPath.Should().Be(Volumes.WithSeparator(Path.Combine(_dir, "E")));
        var row = _db.LibraryFiles.Should().ContainSingle().Subject;
        row.VolumeId.Should().Be("vol-a");
        row.VolumePath.Should().Be(Path.Combine("Switch", "a.nsp"));
        row.Detached.Should().BeFalse();
    }

    [Fact]
    public async Task H3_ADriveBackUnderAnotherLetter_IsFollowedWithoutParsingAgain()
    {
        var root = Drive("vol-a", "E", ("a.nsp", "A"));
        await Scan(root);
        _db.RomMetadataOverrides.Add(new RomMetadataOverride
        {
            Console = "SwitchConsole", RomKey = "path:" + Path.Combine(root, "a.nsp"), RomType = "x", Title = "Mine",
        });
        await _db.SaveChangesAsync(_ct);

        // The drive comes back as F:.
        var newMount = Path.Combine(_dir, "F");
        Directory.Move(Path.Combine(_dir, "E"), newMount);
        _volumes.Mounts["vol-a"] = newMount;
        var catalog = new VolumeCatalog(_db, _volumes);
        var moves = await catalog.DetectMovesAsync(_ct);
        moves.Should().ContainSingle().Which.NewMount.Should().Be(Volumes.WithSeparator(newMount));
        (await catalog.ApplyAsync(moves, _ct)).Should().Be(1);

        var newRoot = VolumeCatalog.Rebase(root, moves);
        newRoot.Should().Be(Path.Combine(newMount, "Switch"));
        var roms = await Scan(newRoot);

        _parser.Calls.Should().Be(1, "the file did not change, only the drive letter");
        var rom = roms.Should().ContainSingle().Subject;
        rom.Path.Should().Be(Path.Combine(newRoot, "a.nsp"));
        rom.Icon.Should().Be(Path.Combine(newRoot, "a.png"));
        _db.RomMetadataOverrides.Single().RomKey.Should().Be("path:" + Path.Combine(newRoot, "a.nsp"));
        _db.Volumes.Single().LastMountPath.Should().Be(Volumes.WithSeparator(newMount));
        (await catalog.DetectMovesAsync(_ct)).Should().BeEmpty();
    }

    // Regression: drive A had been Y: once and was X: now; Y: was another known drive (drive B) that had not
    // moved. The "move Y: → X:" rewrote the library folder Y:\ to X:\, and moves to Y:\ went to another drive.
    [Fact]
    public async Task H3_ADriveLeavingALetterAnotherKnownDriveHolds_DoesNotTakeThatLettersFolders()
    {
        var y = Directory.CreateDirectory(Path.Combine(_dir, "Y")).FullName;
        var x = Directory.CreateDirectory(Path.Combine(_dir, "X")).FullName;
        _db.Volumes.Add(new LibraryVolume { Id = "vol-share-d", LastMountPath = Volumes.WithSeparator(y), Source = VolumeSource.Scanned });
        _db.Volumes.Add(new LibraryVolume { Id = "vol-a", LastMountPath = Volumes.WithSeparator(y), Source = VolumeSource.Scanned });
        await _db.SaveChangesAsync(_ct);
        _volumes.Mounts["vol-share-d"] = y;
        _volumes.Mounts["vol-a"] = x;

        var catalog = new VolumeCatalog(_db, _volumes);
        var moves = await catalog.DetectMovesAsync(_ct);

        var move = moves.Should().ContainSingle().Subject;
        move.VolumeId.Should().Be("vol-a");
        move.OldMountTaken.Should().BeTrue();
        var settings = new Settings { LibraryFolders = [y, x] };
        DriveRemap.RebaseSettings(settings, moves);
        settings.LibraryFolders.Should().Equal(y, x);
        await catalog.ApplyAsync(moves, _ct);
        (await catalog.DetectMovesAsync(_ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task H3_TwoDrivesThatSwapLetters_SwapRowsWithSamePaths()
    {
        var rootE = Drive("vol-a", "E", ("same.nsp", "On A"));
        var rootF = Drive("vol-b", "F", ("same.nsp", "On B"));
        await Scan(rootE, rootF);

        var e = Path.Combine(_dir, "E");
        var f = Path.Combine(_dir, "F");
        Directory.Move(e, e + "-tmp");
        Directory.Move(f, e);
        Directory.Move(e + "-tmp", f);
        _volumes.Mounts["vol-a"] = f;
        _volumes.Mounts["vol-b"] = e;
        var catalog = new VolumeCatalog(_db, _volumes);
        var moves = await catalog.DetectMovesAsync(_ct);
        moves.Should().HaveCount(2);
        await catalog.ApplyAsync(moves, _ct);

        var roms = await Scan(rootE, rootF);
        _parser.Calls.Should().Be(2);
        roms.Single(r => r.Path == Path.Combine(rootF, "same.nsp")).Titles![0].Value.Should().Be("On A");
        roms.Single(r => r.Path == Path.Combine(rootE, "same.nsp")).Titles![0].Value.Should().Be("On B");
    }

    [Fact]
    public async Task H4_AnUnpluggedDriveWhoseFolderIsRemoved_StaysInTheCatalog_AndComesBackWithoutParsing()
    {
        var home = Drive("vol-home", "C", ("home.nsp", "Home"));
        var archive = Drive("vol-archive", "E", ("old.nsp", "Old"));
        await Scan(home, archive);

        // Unplugged, then its folder removed from the library.
        var mount = Path.Combine(_dir, "E");
        Directory.Move(mount, mount + "-away");
        var roms = await Scan(home);

        roms.Select(r => r.TitleID).Should().Equal("home");
        var kept = _db.LibraryFiles.AsNoTracking().Single(r => r.VolumeId == "vol-archive");
        kept.Detached.Should().BeTrue();
        (await new LibraryScanner(_db, _volumes).LoadCachedAsync("Switch", _ct)).Select(r => r.TitleID).Should().Equal("home");

        // Plugged back in and added again: the row is used as it is.
        Directory.Move(mount + "-away", mount);
        roms = await Scan(home, archive);
        roms.Select(r => r.TitleID).Should().BeEquivalentTo(["home", "old"]);
        _parser.Calls.Should().Be(2);
        _db.LibraryFiles.AsNoTracking().Should().OnlyContain(r => !r.Detached);
    }

    [Fact]
    public async Task H4_ARemovedFolderOnAPluggedInDrive_LeavesTheLibrary()
    {
        var home = Drive("vol-home", "C", ("home.nsp", "Home"));
        var other = Drive("vol-home2", "D", ("gone.nsp", "Gone"));
        await Scan(home, other);

        await Scan(home);

        _db.LibraryFiles.AsNoTracking().Select(r => r.VolumePath).Should().Equal(Path.Combine("Switch", "home.nsp"));
    }

    [Fact]
    public async Task H4_AnotherDriveAtTheSameLetter_DoesNotDeleteTheFirstDrivesRows()
    {
        var root = Drive("vol-a", "E", ("a.nsp", "A"));
        await Scan(root);

        // Drive A unplugged; drive B is plugged in and gets the same letter and has the same folder.
        var mount = Path.Combine(_dir, "E");
        Directory.Move(mount, mount + "-a");
        _volumes.Mounts.Remove("vol-a");
        Drive("vol-b", "E", ("b.nsp", "B"));

        var roms = await Scan(root);

        roms.Select(r => r.TitleID).Should().Equal("b");
        var rows = _db.LibraryFiles.AsNoTracking().ToList();
        rows.Should().HaveCount(2);
        rows.Single(r => r.VolumeId == "vol-a").Detached.Should().BeTrue();
        rows.Single(r => r.VolumeId == "vol-b").Detached.Should().BeFalse();
    }

    [Fact]
    public async Task H2_ARebuiltDatabase_KeepsVolumesAndDetachedRows()
    {
        var home = Drive("vol-home", "C", ("home.nsp", "Home"));
        var archive = Drive("vol-archive", "E", ("old.nsp", "Old"));
        await Scan(home, archive);
        Directory.Move(Path.Combine(_dir, "E"), Path.Combine(_dir, "E-away"));
        await Scan(home);
        _db.Database.ExecuteSqlRaw("DELETE FROM __EFMigrationsHistory WHERE MigrationId = (SELECT MAX(MigrationId) FROM __EFMigrationsHistory)");
        _db.Dispose();
        SqliteConnection.ClearAllPools();

        DatabaseStartup.MigrateOrReset(NewContext, _dbPath).Should().NotBeNull();

        using var rebuilt = NewContext();
        rebuilt.Volumes.Select(v => v.Id).Should().BeEquivalentTo(["vol-home", "vol-archive"]);
        rebuilt.LibraryFiles.Should().ContainSingle().Which.VolumeId.Should().Be("vol-archive");
    }

    [Fact]
    public void Rebase_UsesTheLongestOldMount_AndAppliesAllMovesAtOnce()
    {
        var e = Volumes.WithSeparator(Path.Combine(_dir, "E"));
        var f = Volumes.WithSeparator(Path.Combine(_dir, "F"));
        var inner = Volumes.WithSeparator(Path.Combine(_dir, "E", "mnt"));
        var x = Volumes.WithSeparator(Path.Combine(_dir, "X"));
        IReadOnlyList<VolumeMove> moves = [new("a", "A", e, f), new("b", "B", f, e), new("c", "C", inner, x)];

        VolumeCatalog.Rebase(Path.Combine(e, "Roms", "g.nsp"), moves).Should().Be(Path.Combine(f, "Roms", "g.nsp"));
        VolumeCatalog.Rebase(Path.Combine(f, "Roms"), moves).Should().Be(Path.Combine(e, "Roms"));
        VolumeCatalog.Rebase(Path.Combine(inner, "g.nsp"), moves).Should().Be(Path.Combine(x, "g.nsp"));
        VolumeCatalog.Rebase(e, moves).Should().Be(f);
        VolumeCatalog.Rebase(Path.Combine(_dir, "Elsewhere", "g.nsp"), moves).Should().Be(Path.Combine(_dir, "Elsewhere", "g.nsp"));
        VolumeCatalog.Rebase("https://example.org/e.png", moves).Should().Be("https://example.org/e.png");
    }

    [Fact]
    public void DriveRemap_RewritesEveryRomFolderInSettings()
    {
        var e = Volumes.WithSeparator(Path.Combine(_dir, "E"));
        var f = Volumes.WithSeparator(Path.Combine(_dir, "F"));
        var settings = new Settings
        {
            ConsoleLibraryPaths = new() { ["Switch"] = Path.Combine(e, "Switch") },
            ConsoleExtraLibraryPaths = new() { ["PS4"] = [Path.Combine(e, "PS4"), Path.Combine(_dir, "Other")] },
            LibraryFolders = [Path.Combine(e, "Games")],
        };

        DriveRemap.RebaseSettings(settings, [new VolumeMove("a", "A", e, f)]);

        settings.ConsoleLibraryPaths["Switch"].Should().Be(Path.Combine(f, "Switch"));
        settings.ConsoleExtraLibraryPaths["PS4"].Should().Equal(Path.Combine(f, "PS4"), Path.Combine(_dir, "Other"));
        settings.LibraryFolders.Should().Equal(Path.Combine(f, "Games"));
    }

    [Fact]
    public void TheSystemResolver_IdentifiesTheTempDrive_AndListsIt()
    {
        var resolver = new SystemVolumeResolver();
        var volume = resolver.Resolve(_dir);
        volume.Should().NotBeNull();
        volume!.Id.Should().NotBeNullOrEmpty();
        Volumes.IsUnder(_dir, volume.MountPath).Should().BeTrue();
        resolver.Resolve(_dir)!.Id.Should().Be(volume.Id, "the same drive always gets the same id");
        resolver.Resolve(Path.Combine(_dir, "missing", "file.nsp"))?.Id.Should().Be(volume.Id);
    }

    [Fact]
    public void AMarkerFile_GivesTheDriveItsId()
    {
        Volumes.ReadMarker(_dir).Should().BeNull();
        var id = Volumes.WriteMarker(_dir);
        id.Should().StartWith("marker:");
        Volumes.WriteMarker(_dir).Should().Be(id, "an existing marker is kept");
        Volumes.ReadMarker(_dir).Should().Be(id["marker:".Length..]);
    }
}
