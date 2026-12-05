using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared.Base;
using RomManagerShared.Base.Library;
using RomManagerShared.Utils;
using RomManagerShared.Utils.Dat;
using RomManagerShared.Utils.Disc;

namespace RomManagerTests;

/// <summary>Roadmap v7 C5: games split into parts (Game.iso.0/.1, Game.xc0, Game.wbfs + .wbf1, Game.nsp/00) act as one.</summary>
public sealed class SplitFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("split").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // Game.iso.0 = "AAAA", Game.iso.1 = "BB", Game.iso.2 = "C".
    private string SplitIso(string stem = "Game")
    {
        var first = Write($"{stem}.iso.0", "AAAA");
        Write($"{stem}.iso.1", "BB");
        Write($"{stem}.iso.2", "C");
        return first;
    }

    [Theory]
    [InlineData("Game.iso.0", "iso", 0)]
    [InlineData("Game.iso.01", "iso", 1)]
    [InlineData("Game.xc0", "xci", 0)]
    [InlineData("Game.ns2", "nsp", 2)]
    [InlineData("Game.wbf1", "wbfs", 1)]
    [InlineData("Game.wbfs", null, 0)]
    [InlineData("Game.iso", null, -1)]
    [InlineData("SLUS_200.90", null, -1)]
    [InlineData("Version 2.0", null, -1)]
    public void Recognises_Parts(string name, string? logical, int index)
    {
        var path = Path.Combine(_dir, name);
        SplitFile.LogicalExtension(path).Should().Be(logical);
        SplitFile.PartIndex(path).Should().Be(index);
    }

    [Fact]
    public void FolderParts_TakeTheFoldersExtension()
    {
        var first = Write(Path.Combine("Game.nsp", "00"), "AA");
        Write(Path.Combine("Game.nsp", "01"), "B");

        SplitFile.LogicalExtension(first).Should().Be("nsp");
        SplitFile.Parts(first).Select(Path.GetFileName).Should().Equal("00", "01");
        RomUtils.GetRomBaseFolder(new Game { Path = first, IsFolderFormat = true }).Should().Be(Path.Combine(_dir, "Game.nsp"));
        SplitFile.LogicalExtension(Write(Path.Combine("plain", "00"), "x")).Should().BeNull();
    }

    [Fact]
    public void Parts_StopAtTheFirstGap_AndKeepTheDigitCount()
    {
        Write("A.iso.00", "1");
        Write("A.iso.01", "2");
        Write("A.iso.03", "4");
        SplitFile.Parts(Path.Combine(_dir, "A.iso.00")).Select(Path.GetFileName).Should().Equal("A.iso.00", "A.iso.01");

        Write("W.wbfs", "1");
        Write("W.wbf1", "2");
        SplitFile.Parts(Path.Combine(_dir, "W.wbfs")).Select(Path.GetFileName).Should().Equal("W.wbfs", "W.wbf1");
    }

    [Fact]
    public void OpenRead_ReadsThePartsAsOne_WithSeeking()
    {
        using var stream = SplitFile.OpenRead(SplitIso());
        stream.Length.Should().Be(7);
        new StreamReader(stream).ReadToEnd().Should().Be("AAAABBC");

        stream.Position = 3;
        var buffer = new byte[3];
        stream.ReadAtLeast(buffer, 3).Should().Be(3);
        System.Text.Encoding.ASCII.GetString(buffer).Should().Be("ABB");
        stream.Seek(-1, SeekOrigin.End);
        stream.ReadByte().Should().Be('C');
        stream.ReadByte().Should().Be(-1);
    }

    [Fact]
    public void FileListing_TakesTheFirstPartOnly()
    {
        SplitIso();
        Write("Other.iso", "x");

        FileUtils.GetFileInfosWithExtensions(_dir, ["iso"]).Select(f => f.Name).Order()
            .Should().Equal("Game.iso.0", "Other.iso");
    }

    [Fact]
    public async Task Hashes_AreOfTheWholeGame()
    {
        var first = SplitIso();
        var joined = Write(Path.Combine("joined", "Game.iso"), "AAAABBC");

        var split = await HashUtils.CalculateRomHashes(new Game { Path = first }, [HashTypeEnum.SHA1], ct: Ct);
        var whole = await HashUtils.CalculateFileHashes(joined, [HashTypeEnum.SHA1], ct: Ct);

        split.Should().ContainSingle().Which.Value.Should().Be(whole[0].Value);
        split[0].Filename.Should().Be("Game");
        split[0].Extension.Should().Be("iso");
    }

    [Fact]
    public async Task DatVerify_MatchesTheWholeGame()
    {
        var payload = System.Text.Encoding.ASCII.GetBytes("AAAABBC");
        var sha1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(payload));
        var index = new DatIndex();
        index.Add(new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"""
            <?xml version="1.0"?>
            <datafile><header><name>T</name></header>
              <game name="Game (USA)"><rom name="Game.iso" size="7" sha1="{sha1}"/></game>
            </datafile>
            """)));
        var game = new Game { Path = SplitIso() };
        await HashUtils.CalculateRomHashes(game, [HashTypeEnum.SHA1], ct: Ct);

        DatVerifier.Verify(game, [index]).Verdict.Should().Be(DatVerdict.Verified);
    }

    private static (OperationQueue, RomOperationService) Service()
    {
        var queue = new OperationQueue();
        return (queue, new RomOperationService(queue, new ServiceCollection().BuildServiceProvider()));
    }

    private static async Task WaitFinished(QueuedOperation op)
    {
        for (int i = 0; i < 500 && !op.IsFinished; i++) await Task.Delay(20, Ct);
        op.IsFinished.Should().BeTrue();
    }

    [Fact]
    public async Task Rename_RenamesEveryPart_AndUndoPutsThemBack()
    {
        var game = new Game { Path = SplitIso() };
        game.AddTitleName("Quest");
        var (queue, service) = Service();

        var op = service.EnqueueBulkRename([game], "{Title}");
        await WaitFinished(op);
        op.State.Should().Be(OperationState.Completed);

        Directory.EnumerateFiles(_dir).Select(Path.GetFileName).Order().Should().Equal("Quest.iso.0", "Quest.iso.1", "Quest.iso.2");
        game.Path.Should().Be(Path.Combine(_dir, "Quest.iso.0"));

        await queue.UndoAsync(op);
        Directory.EnumerateFiles(_dir).Select(Path.GetFileName).Order().Should().Equal("Game.iso.0", "Game.iso.1", "Game.iso.2");
    }

    [Fact]
    public void Rename_OfAFolderSplitGame_KeepsTheFoldersExtension()
    {
        var first = Write(Path.Combine("Old.nsp", "00"), "A");
        Write(Path.Combine("Old.nsp", "01"), "B");
        var game = new Game { Path = first, IsFolderFormat = true };
        game.AddTitleName("Quest");

        FileRenamer.RenameFiles([game], "{Title}");

        Directory.Exists(Path.Combine(_dir, "Quest.nsp")).Should().BeTrue();
        game.Path.Should().Be(Path.Combine(_dir, "Quest.nsp", "00"));
    }

    [Fact]
    public void Move_TakesEveryPart()
    {
        var game = new Game { Path = SplitIso() };
        var target = Path.Combine(_dir, "dst", "Game.iso.0");

        RomMover.MoveFileSet(RomMover.PlanSetMove(game, target));

        Directory.EnumerateFiles(Path.Combine(_dir, "dst")).Select(Path.GetFileName).Order()
            .Should().Equal("Game.iso.0", "Game.iso.1", "Game.iso.2");
    }

    [Fact]
    public void Import_KeepsThePartsTogether()
    {
        var first = SplitIso();
        var import = new LibraryImport([new ConsoleDescriptor(typeof(SplitFileTests), "PS2", "PlayStation 2")],
            new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(SplitFileTests)] = ["iso"] });

        var item = import.Plan([first, Path.Combine(_dir, "Game.iso.1")], Path.Combine(_dir, "lib"), ImportMode.Move, ct: TestContext.Current.CancellationToken)
            .Should().ContainSingle().Subject;

        item.Source.Should().Be(first);
        item.Companions.Select(Path.GetFileName).Should().Equal("Game.iso.1", "Game.iso.2");
        item.Console!.Id.Should().Be("PS2");
    }

    private sealed class Disc : Game, IMultiDiscRom
    {
        public int DiscNumber { get; set; } = 1;
    }

    [Fact]
    public void Duplicates_AndOneGameOneRom_KeepEveryDiscApart()
    {
        Rom Make(int disc, string file, string title)
        {
            var rom = new Disc { TitleID = "GALE01", DiscNumber = disc, Path = Path.Combine(_dir, file) };
            rom.AddTitleName(title);
            return rom;
        }
        var disc1 = Make(1, "a1.iso", "Quest");
        var disc2 = Make(2, "a2.iso", "Quest");
        var copy = Make(1, "copy.iso", "Quest");

        DuplicateDetector.FindExactCopies([disc1, disc2, copy]).Should().ContainSingle()
            .Which.Roms.Should().BeEquivalentTo([disc1, copy]);
        new DuplicateDetector(DuplicateStrategy.TitleId | DuplicateStrategy.TitleName).FindDuplicates([disc1, disc2])
            .Should().BeEmpty();

        var tagged1 = new Game { Path = Path.Combine(_dir, "t1.cue") };
        tagged1.AddTitleName("Saga (Disc 1) (USA)");
        var tagged2 = new Game { Path = Path.Combine(_dir, "t2.cue") };
        tagged2.AddTitleName("Saga (Disc 2) (USA)");
        OneGameOneRom.Select([tagged1, tagged2], OneGameOneRom.DefaultPriority).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Game (Disc 2) (USA)", 2)]
    [InlineData("Game [CD3]", 3)]
    [InlineData("Game (USA)", 0)]
    public void DiscTag_NumberIn(string name, int expected) => DiscTag.NumberIn(name).Should().Be(expected);

    [Fact]
    public void FindNear_ListsPlaylistsNextToTheDiscs_OnlyUnderTheRoots()
    {
        var d1 = Write(Path.Combine("lib", "Quest", "Quest (Disc 1).cue"), "x");
        var d2 = Write(Path.Combine("lib", "Quest", "Quest (Disc 2).cue"), "x");
        var inside = Write(Path.Combine("lib", "Quest", "Quest.m3u"), "x");
        var above = Write(Path.Combine("lib", "Quest.m3u"), "x");
        Write(Path.Combine("Quest.m3u"), "x"); // above the root: never looked at
        var roms = new List<Rom> { new Game { Path = d1 }, new Game { Path = d2 } };

        M3uPlaylist.FindNear(roms, [Path.Combine(_dir, "lib")], Ct).Should().BeEquivalentTo([inside, above]);
    }
}
