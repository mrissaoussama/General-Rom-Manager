using System.IO.Compression;
using AwesomeAssertions;
using RomManagerShared;
using RomManagerShared.Base;
using RomManagerShared.Base.Library;
using RomManagerShared.Interfaces;
using RomManagerShared.Switch;
using RomManagerShared.Switch.Parsers;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>
/// Regressions from importing a drive of Switch .xcz, split Wii .wbfs sets, Wii U update folders and a folder with a
/// game next to its .rar volumes: none were moved. Also ROMs read from .zip/.7z/.rar.
/// </summary>
public sealed class ImportArchiveAndSplitTests : IDisposable
{
    private sealed class Wii;
    private sealed class WiiU;
    private sealed class Ds;

    private static readonly ConsoleDescriptor WiiConsole = new(typeof(Wii), "Wii", "Nintendo Wii");
    private static readonly ConsoleDescriptor WiiUConsole = new(typeof(WiiU), "WiiU", "Nintendo Wii U");
    private static readonly ConsoleDescriptor DsConsole = new(typeof(Ds), "DS", "Nintendo DS");

    private readonly string _dir = Directory.CreateTempSubdirectory("import-fix").FullName;
    private string Library => Path.Combine(_dir, "library");

    public void Dispose() => Directory.Delete(_dir, true);

    private static LibraryImport Import() => new([WiiConsole, WiiUConsole, DsConsole], new Dictionary<Type, IReadOnlyCollection<string>>
    {
        [typeof(Wii)] = ["wbfs", "iso"],
        [typeof(WiiU)] = ["tmd", "wud"],
        [typeof(Ds)] = ["nds"],
    });

    private string Write(string relative, int size)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private string Zip(string relative, params (string Name, int Size)[] entries)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, size) in entries)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
            stream.Write(new byte[size]);
        }
        return path;
    }

    private IReadOnlyList<ImportItem> Plan(LibraryImport import, params string[] sources) =>
        import.Plan(sources, Library, ImportMode.Move, ct: TestContext.Current.CancellationToken);

    [Fact]
    public void AWbfsSetInManyParts_IsMovedAsOneGameFolder()
    {
        // The first part is a third of the game: the other parts are the game too, not "other files".
        Write("wbfs/Game 2 [RABC01]/RABC01.wbfs", 4000);
        Write("wbfs/Game 2 [RABC01]/RABC01.wbf1", 4000);
        Write("wbfs/Game 2 [RABC01]/RABC01.wbf2", 4000);
        Write("wbfs/Game 2 [RABC01]/RABC01.wbf3", 3000);

        var plan = Plan(Import(), Path.Combine(_dir, "wbfs", "Game 2 [RABC01]"));

        var item = plan.Should().ContainSingle().Subject;
        item.WillChange.Should().BeTrue();
        item.IsDirectory.Should().BeTrue();
        item.Destination.Should().Be(Path.Combine(Library, "Nintendo Wii", "Game 2 [RABC01]"));
    }

    // A "switch" folder of many games and a tool was moved whole into the console folder: its games go on their own,
    // the tool stays.
    [Fact]
    public void AFolderOfSeveralGamesOfOneConsole_IsBrokenIntoThem()
    {
        var import = new LibraryImport([DsConsole], new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(Ds)] = ["nds"] });
        Write("switch/Game 2.nds", 4000);
        Write("switch/Game 3.nds", 4000);
        Write("switch/tools/manager.exe", 100);

        var plan = Plan(import, Path.Combine(_dir, "switch"));

        plan.Select(i => Path.GetFileName(i.Source)).Should().BeEquivalentTo(["Game 2.nds", "Game 3.nds"]);
        plan.Should().AllSatisfy(i => i.WillChange.Should().BeTrue());
    }

    [Theory]
    [InlineData(new[] { "Game 1 [0100AAAA00010000].nsp", "Game 1 [0100AAAA00010800][v65536].nsp", "Game 1 DLC 1 [0100AAAA00011001].nsp" }, true)]
    [InlineData(new[] { "Game 1 (Disc 1).cue", "Game 1 (Disc 1).bin", "Game 1 (Disc 2).cue", "Game 1 (Disc 2).bin" }, true)]
    [InlineData(new[] { "game.iso", "disc2.iso" }, true)]
    [InlineData(new[] { "RABC01.wbfs", "RABC01.wbf1", "RABC01.wbf2" }, true)]
    [InlineData(new[] { "Game 1 [0100AAAA00010000].nsp", "Game 2 [0100BBBB00010000].nsp" }, false)]
    [InlineData(new[] { "Game 2.gba", "Game 3.gba" }, false)]
    [InlineData(new[] { "Game 1 [0100AAAA00010000].xci", "Game 1 (XCI).part1.rar", "Game 1 (XCI).part2.rar" }, false)]
    public void IsOneGame_TellsAGameFolderFromACollection(string[] names, bool one)
    {
        var files = names.Select(n => new FileInfo(Write("set/" + n, 10))).ToList();
        LibraryImport.IsOneGame(Path.Combine(_dir, "set"), files).Should().Be(one);
    }

    // A folder held two games with only .wbf1-3 left: the folder was skipped with no word on why.
    [Fact]
    public void AFolderOfIncompleteGames_SaysWhatIsMissing()
    {
        Write("wbfs/Game 4 [RXYZ01]/RXYZ01.wbf1", 4000);
        Write("wbfs/Game 4 [RXYZ01]/RXYZ01.wbf2", 4000);
        Write("wbfs/readme.txt", 10);
        Write("DATA/Game 1 [AXYZ01]/content/dt01", 4000);
        Write("DATA/Game 1 [AXYZ01]/meta/meta.xml", 10);

        var plan = Plan(Import(), Path.Combine(_dir, "wbfs"), Path.Combine(_dir, "DATA"));

        plan.Should().AllSatisfy(i => i.WillChange.Should().BeFalse());
        plan.Single(i => i.Source.EndsWith("wbfs")).Skip.Should().Contain("first part missing: RXYZ01.wbfs");
        plan.Single(i => i.Source.EndsWith("DATA")).Skip.Should().Contain("Wii U title without code/app.xml: Game 1 [AXYZ01]");
    }

    [Fact]
    public void AFolderOfOtherFiles_HasItsGamesAddedOnTheirOwn()
    {
        var game = Write("Downloads2/Game.nds", 100);
        Write("Downloads2/movie.mkv", 100_000);

        var plan = Plan(Import(), Path.Combine(_dir, "Downloads2"));

        plan.Should().ContainSingle(i => i.WillChange).Which.Source.Should().Be(game);
        plan.Should().NotContain(i => i.IsDirectory && i.WillChange);
    }

    [Fact]
    public void AFolderOfWiiUTitles_IsBrokenIntoTheTitles()
    {
        // Each title: title.tmd with its .app/.h3 content (no parser reads .app, yet they are the game).
        foreach (var title in new[] { "Game 5 [0005000E10100100] (v272)", "Game 6 [0005000E10100200] (v272)" })
        {
            Write($"DATA/USA/UPDATES/{title}/title.tmd", 10);
            Write($"DATA/USA/UPDATES/{title}/00000001.app", 5000);
            Write($"DATA/USA/UPDATES/{title}/00000001.h3", 100);
        }

        var plan = Plan(Import(), Path.Combine(_dir, "DATA"));

        plan.Where(i => i.WillChange).Select(i => Path.GetFileName(i.Source)).Should()
            .BeEquivalentTo("Game 5 [0005000E10100100] (v272)", "Game 6 [0005000E10100200] (v272)");
        plan.Should().OnlyContain(i => !i.WillChange || i.Destination!.StartsWith(Path.Combine(Library, "Nintendo Wii U")));
    }

    [Fact]
    public void AFolderOfWiiGameFolders_IsBrokenIntoTheGames()
    {
        Write("wbfs/Game 2 [RABC01]/RABC01.wbfs", 4000);
        Write("wbfs/Game 2 [RABC01]/RABC01.wbf1", 4000);
        Write("wbfs/GAME 3 [SGHL01]/SLSEXJ.wbfs", 4000);
        Write("wbfs/BrawlBuilder.exe", 100);

        var plan = Plan(Import(), Path.Combine(_dir, "wbfs"));

        plan.Where(i => i.WillChange).Select(i => Path.GetFileName(i.Source)).Should()
            .BeEquivalentTo("Game 2 [RABC01]", "GAME 3 [SGHL01]");
    }

    [Fact]
    public void FilesWithoutAnExtensionInAnArchive_DoNotMakeItARom()
    {
        var import = new LibraryImport([DsConsole], new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(Ds)] = ["", "nds"] });
        var zip = Zip("incoming/Module.zip", ("META-INF/com/google/android/update-binary", 100));

        Plan(import, zip).Should().ContainSingle().Which.WillChange.Should().BeFalse();
    }

    [Fact]
    public void AnEmptyFile_IsNotImported()
    {
        var empty = Write("incoming/Broken.nds", 0);

        Plan(Import(), empty).Should().ContainSingle().Which.Skip.Should().Be(LibraryImport.EmptyFileReason);
    }

    [Fact]
    public void AnArchive_GoesToTheConsoleOfWhatIsInIt()
    {
        var zip = Zip("incoming/Game 7.zip", ("Game 7.nds", 100), ("readme.txt", 10));
        var other = Zip("incoming/Pictures.zip", ("a.jpg", 100));

        var plan = Plan(Import(), zip, other);

        plan.Should().Contain(i => i.Source == zip && i.Console == DsConsole && i.WillChange);
        plan.Should().Contain(i => i.Source == other && !i.WillChange);
    }

    [Fact]
    public void AGameNextToItsArchive_IsMovedWithIt()
    {
        // Folder: the game plus the archive it came in (as downloaded), slightly bigger. Both are the game: the folder
        // goes whole (a real game folder fell short of "half ROMs" by 1,654 bytes).
        Write("Game (NDS)/Game.nds", 1000);
        Zip("Game (NDS)/Game.zip", ("Game.nds", 1000), ("info.nfo", 200));

        var plan = Plan(Import(), Path.Combine(_dir, "Game (NDS)"));

        plan.Should().ContainSingle().Which.Should().Match<ImportItem>(i => i.WillChange && i.IsDirectory);
    }

    [Theory]
    [InlineData("Game.part1.rar", "rar", 0)]
    [InlineData("Game.part02.rar", "rar", 1)]
    [InlineData("Game.rar", null, 0)]
    [InlineData("Game.r00", "rar", 1)]
    [InlineData("Game.r11", "rar", 12)]
    public void RarVolumes_AreSplitParts(string name, string? logical, int index)
    {
        var path = Path.Combine(_dir, name);
        SplitFile.LogicalExtension(path).Should().Be(logical);
        SplitFile.PartIndex(path).Should().Be(index);
    }

    [Theory]
    [InlineData("Game.part3.rar", "Game.part1.rar")]
    [InlineData("Game.part03.rar", "Game.part01.rar")]
    [InlineData("Game.r02", "Game.rar")]
    [InlineData("Game.wbf3", "Game.wbfs")]
    [InlineData("Game.iso.02", "Game.iso.00")]
    [InlineData("Game.xc1", "Game.xc0")]
    [InlineData("Game.nds", "Game.nds")]
    public void FirstPart_IsFoundByName(string name, string first) =>
        Path.GetFileName(SplitFile.FirstPart(Path.Combine(_dir, name))).Should().Be(first);

    [Fact]
    public void RarVolumes_AreCompanionsAndOnlyTheFirstIsListed()
    {
        var first = Write("set/Game.part1.rar", 3);
        Write("set/Game.part2.rar", 3);
        Write("set/Game.part3.rar", 3);
        var old = Write("old/Game.rar", 3);
        Write("old/Game.r00", 3);

        SplitFile.Parts(first).Select(Path.GetFileName).Should().Equal("Game.part1.rar", "Game.part2.rar", "Game.part3.rar");
        SplitFile.Parts(old).Select(Path.GetFileName).Should().Equal("Game.rar", "Game.r00");
        SplitFile.FullExtension("Game.part1.rar").Should().Be(".part1.rar");
        FileUtils.GetFileInfosWithExtensions(_dir, ["rar"], 1, null, TestContext.Current.CancellationToken).Select(f => f.Name).Should().BeEquivalentTo("Game.part1.rar", "Game.rar");
    }

    [Fact]
    public void Switch_ReadsXcz() =>
        new SwitchRomNSPXCIParser().Extensions.Should().Contain("xcz");
}

/// <summary>ROMs read from inside archives by <see cref="RomParserExecutor{T}"/>.</summary>
public sealed class ArchiveParsingTests : IDisposable
{
    private sealed class FakeParser(List<string> extensions, Func<string, List<Rom>> parse) : IRomParser<SwitchConsole>
    {
        public List<string> Extensions { get; set; } = extensions;
        public Task<List<Rom>> ProcessFile(string path) => Task.FromResult(parse(path));
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("archive").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Zip(string name, params (string Name, byte[] Content)[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            using var stream = zip.CreateEntry(entryName).Open();
            stream.Write(content);
        }
        return path;
    }

    [Fact]
    public async Task TheRomsOfAnArchivedFile_AreTheArchives()
    {
        string? seen = null;
        var parser = new FakeParser(["nsp"], path =>
        {
            seen = File.ReadAllText(path);
            return [new Game { TitleID = "0100A", Path = path, Size = 5 }];
        });
        var executor = new RomParserExecutor<SwitchConsole>([parser]);
        var zip = Zip("Game.zip", ("sub/Game.nsp", "HELLO"u8.ToArray()), ("readme.txt", "x"u8.ToArray()));

        executor.Claims(zip).Should().BeTrue();
        var result = await executor.ParseAsync(zip, TestContext.Current.CancellationToken);

        seen.Should().Be("HELLO");
        var rom = result.Roms.Should().ContainSingle().Subject;
        rom.Path.Should().Be(zip);
        rom.Size.Should().BeNull(); // the scanner gives it the archive's size
        Directory.EnumerateDirectories(FileUtils.GetTempDirectory(), "archive-*").Should().BeEmpty();
    }

    [Fact]
    public async Task AnArchiveWithoutThisConsolesFiles_IsNotClaimed()
    {
        var executor = new RomParserExecutor<SwitchConsole>([new FakeParser(["nsp"], _ => [])]);
        var zip = Zip("Pictures.zip", ("a.jpg", [1, 2, 3]));

        executor.Claims(zip).Should().BeFalse();
        (await executor.ParseAsync(zip, TestContext.Current.CancellationToken)).Roms.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEntryOverTheLimit_IsNotExtracted_AndSaysWhy()
    {
        var parsed = false;
        var executor = new RomParserExecutor<SwitchConsole>([new FakeParser(["nsp"], _ => { parsed = true; return []; })]);
        var zip = Zip("Big.zip", ("Big.nsp", new byte[2048]));
        var limit = RomArchive.MaxExtractBytes;
        RomArchive.MaxExtractBytes = 1024;
        try
        {
            var result = await executor.ParseAsync(zip, TestContext.Current.CancellationToken);

            parsed.Should().BeFalse();
            result.Diagnostics.Should().Contain(m => m.Contains("limit for files read from archives"));
        }
        finally { RomArchive.MaxExtractBytes = limit; }
    }

    [Fact]
    public async Task AnEmptyFile_SaysSo()
    {
        var executor = new RomParserExecutor<SwitchConsole>([new FakeParser(["nsp"], _ => throw new EndOfStreamException())]);
        var path = Path.Combine(_dir, "Empty.nsp");
        File.WriteAllBytes(path, []);

        var result = await executor.ParseAsync(path, TestContext.Current.CancellationToken);

        result.Diagnostics.Should().Contain(m => m.Contains("empty file (0 bytes)"));
    }

    [Fact]
    public void AFileAnotherProgramWrites_IsInUse()
    {
        if (!OperatingSystem.IsWindows()) return; // sharing modes are a Windows lock
        var path = Path.Combine(_dir, "copying.iso");
        using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            FileUtils.IsInUse(path).Should().BeTrue();
        }
        FileUtils.IsInUse(path).Should().BeFalse();
    }
}

public class RenameTagTests
{
    private static Game Rom(string path, string title, params Region[] regions)
    {
        var rom = new Game { Path = path, Version = "00", Regions = [.. regions] };
        rom.AddTitleName(title);
        return rom;
    }

    [Fact]
    public void ARenamedName_DoesNotGetTheTagsAgain()
    {
        var rom = Rom("C:/roms/x.nds", "Game 8 [v00] [v00] [v00]");

        FileRenamer.GenerateFileName([rom], "{TitleName} [{Region}] [v{Version}]").Should().Be("Game 8 [v00].nds");
    }

    [Fact]
    public void ARegionGivenTwice_IsWrittenOnce()
    {
        var rom = Rom("C:/roms/x.wbfs", "GAME 9 [USA]", Region.USA, Region.USA);

        FileRenamer.GenerateFileName([rom], "{TitleName} [{Region}]").Should().Be("GAME 9 [USA].wbfs");
    }

    // Regression: "Game (1).nsz" next to "Game.nsz" was "renamed" to itself on every rename.
    [Fact]
    public void ACopyWhoseNumberedNameIsTheUniqueOne_IsNotRenamed()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "Game 10.nsz"), "a");
            var copy = Path.Combine(dir, "Game 10 (1).nsz");
            File.WriteAllText(copy, "b");
            var rom = new Game { Path = copy, TitleID = "0100A5C00D162000" };
            rom.AddTitleName("Game 10");

            var result = FileRenamer.PreviewRename([rom], "{TitleName}").Should().ContainSingle().Subject;

            result.Changed.Should().BeFalse();
        }
        finally { Directory.Delete(dir, true); }
    }

    // A DLC with no title database entry was renamed "[ID] [v0].nsp", dropping the name its file had.
    [Theory]
    [InlineData(null)]
    [InlineData("00050000-10100100")] // an ID standing in for the name
    public void ARomWithNoTitleName_KeepsItsName(string? title)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var file = Path.Combine(dir, "Game 1 DLC 1 [0100000000011001].nsp");
            File.WriteAllText(file, "a");
            var rom = new DLC { Path = file, TitleID = "0100000000011001", Version = "0" };
            if (title is not null) rom.AddTitleName(title);

            var result = FileRenamer.PreviewRename([rom], "[{TitleID}] {TitleName} [v{Version}]").Should().ContainSingle().Subject;

            result.Changed.Should().BeFalse();
            result.ErrorMessage.Should().Be(FileRenamer.NoTitleNameError);
        }
        finally { Directory.Delete(dir, true); }
    }

    // A Wii U database row with no description replaced the game's name with its title ID.
    [Fact]
    public void AWiiUDatabaseRowWithoutAName_KeepsTheGamesName()
    {
        var rom = new RomManagerShared.WiiU.WiiUGame { TitleID = "0005000010100100" };
        rom.AddTitleName("Wii U Game");

        RomManagerShared.WiiU.WiiUWikiBrewTitleDTO.ToRom(rom,
            new RomManagerShared.WiiU.WiiUWikiBrewTitleDTO { TitleID = "0005000010100100", Description = "00050000-10100100" });

        rom.Titles!.Select(t => t.Value).Should().Equal("Wii U Game");
    }

    [Fact]
    public void TagsThatAreNotTheTemplates_Stay()
    {
        var rom = Rom("C:/roms/x.nds", "Game (Beta) [Hack]");

        FileRenamer.GenerateFileName([rom], "{TitleName} [v{Version}]").Should().Be("Game (Beta) [Hack] [v00].nds");
    }
}
