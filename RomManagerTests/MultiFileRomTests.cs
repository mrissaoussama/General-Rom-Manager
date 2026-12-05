using System.Text;
using AwesomeAssertions;
using RomManagerShared.Base;
using RomManagerShared.PS1;
using RomManagerShared.Utils;
using RomManagerShared.Utils.Dat;
using RomManagerShared.Utils.Disc;

namespace RomManagerTests;

/// <summary>Roadmap v7 phase C: .cue/.gdi sets act as one unit (move, group, rename, delete, undo).</summary>
public sealed class MultiFileRomTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("multifile").FullName;
    private string Source => Path.Combine(_dir, "src");
    private string Target => Path.Combine(_dir, "dst");

    public MultiFileRomTests() => Directory.CreateDirectory(Source);

    public void Dispose() => Directory.Delete(_dir, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Write(string relative, string content = "x")
    {
        var path = Path.Combine(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // Game.cue with two tracks named after it; CompanionFiles as the PS1 parser fills them.
    private PS1Game CueSet(string stem = "Game", string trackFolder = "")
    {
        var tracks = new[] { $"{trackFolder}{stem} (Track 01).bin", $"{trackFolder}{stem} (Track 02).bin" };
        foreach (var t in tracks) Write(t, t);
        var cue = Write($"{stem}.cue", string.Concat(tracks.Select((t, i) => $"FILE \"{t}\" BINARY\r\n  TRACK 0{i + 1} MODE2/2352\r\n")));
        var game = new PS1Game { TitleID = "SLUS_000.01", Path = cue, CompanionFiles = [.. tracks] };
        game.AddTitleName("New Name");
        return game;
    }

    // ── Sheet readers ─────────────────────────────────────────────────────

    [Fact]
    public void CueSheet_ReadsQuotedUnquotedAndIndentedFileLines()
    {
        CueSheet.Files([
            "REM comment",
            "FILE \"Game (Track 01).bin\" BINARY",
            "  file Game2.bin BINARY",
            "\tFILE \"Game (Track 01).bin\" BINARY",
            "FILE \"tracks/Audio.wav\" WAVE",
            "FILENAME x",
        ]).Should().Equal("Game (Track 01).bin", "Game2.bin", "tracks/Audio.wav");
    }

    [Fact]
    public void GdiSheet_ReadsTracksWithQuotedAndBareNames()
    {
        var tracks = GdiSheet.Read(["3", "1 0 4 2352 track01.bin 0", "2 756 0 2352 \"Track 2.raw\" 0", "3 45000 4 2352 track03.bin 0", ""]);

        tracks.Select(t => t.File).Should().Equal("track01.bin", "Track 2.raw", "track03.bin");
        tracks[2].Lba.Should().Be(45000);
    }

    [Fact]
    public void GetRomFiles_ReturnsSheetAndTracks_AndReadsTheSheetWhenTheParserDidNot()
    {
        var game = CueSet();
        var expected = new[] { game.Path!, Path.Combine(Source, "Game (Track 01).bin"), Path.Combine(Source, "Game (Track 02).bin") };

        RomUtils.GetRomFiles(game).Should().Equal(expected);
        game.CompanionFiles = null;
        RomUtils.GetRomFiles(game).Should().Equal(expected, "an older cached row has no CompanionFiles");
    }

    [Fact]
    public void RewriteReferences_KeepsLineEndingsAndQuotesNamesWithSpaces()
    {
        var cue = Write("a.cue", "FILE a.bin BINARY\r\n  TRACK 01 MODE1/2352\r\nFILE \"b.bin\" BINARY\r\n");

        DiscSheet.RewriteReferences(cue, new Dictionary<string, string> { ["a.bin"] = "New Name.bin", ["b.bin"] = "c.bin" });

        File.ReadAllText(cue).Should().Be("FILE \"New Name.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\nFILE \"c.bin\" BINARY\r\n");
    }

    [Fact]
    public void RewriteReferences_KeepsALatin1Sheet()
    {
        var cue = Path.Combine(Source, "café.cue");
        File.WriteAllBytes(cue, Encoding.Latin1.GetBytes("REM Café\nFILE \"Café.bin\" BINARY\n"));

        DiscSheet.RewriteReferences(cue, new Dictionary<string, string> { ["Café.bin"] = "Crème.bin" });

        Encoding.Latin1.GetString(File.ReadAllBytes(cue)).Should().Be("REM Café\nFILE \"Crème.bin\" BINARY\n");
    }

    [Fact]
    public void RewriteReferences_GdiKeepsTheTrackCountLine()
    {
        var gdi = Write("disc.gdi", "2\n1 0 4 2352 disc01.bin 0\n2 600 0 2352 disc02.raw 0\n");

        DiscSheet.RewriteReferences(gdi, new Dictionary<string, string> { ["disc01.bin"] = "New 01.bin" });

        File.ReadAllText(gdi).Should().Be("2\n1 0 4 2352 \"New 01.bin\" 0\n2 600 0 2352 disc02.raw 0\n");
    }

    [Theory]
    [InlineData("Game (Track 01).bin", "Game", "New", "New (Track 01).bin")]
    [InlineData("tracks/game.bin", "Game", "New", "tracks/New.bin")]
    [InlineData("Other.bin", "Game", "New", null)]
    [InlineData("../Game.bin", "Game", "New", null)]
    public void RenamedReference_FollowsTheSheetStem(string written, string oldStem, string newStem, string? expected) =>
        DiscSheet.RenamedReference(written, oldStem, newStem).Should().Be(expected);

    // ── Move, group, undo (C1) ────────────────────────────────────────────

    [Fact]
    public void Move_TakesTracksAlong_AndUndoBringsThemBack()
    {
        var game = CueSet(trackFolder: "tracks/");
        var original = new List<(Rom, string?, IReadOnlyList<string>?)> { (game, game.Path, [.. game.CompanionFiles!]) };

        new RomMover(Target).MoveFiles([game], Source).Should().ContainSingle().Which.Success.Should().BeTrue();

        game.Path.Should().Be(Path.Combine(Target, "Game.cue"));
        File.Exists(Path.Combine(Target, "tracks", "Game (Track 01).bin")).Should().BeTrue();
        File.Exists(Path.Combine(Target, "tracks", "Game (Track 02).bin")).Should().BeTrue();
        Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories).Should().BeEmpty();

        RomOperationService.RestorePaths(original, Ct);

        game.Path.Should().Be(Path.Combine(Source, "Game.cue"));
        File.ReadAllText(Path.Combine(Source, "tracks", "Game (Track 02).bin")).Should().Be("tracks/Game (Track 02).bin");
        Directory.EnumerateFiles(Target, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public void Move_FailsWholeSetWhenATrackIsInTheWay()
    {
        var game = CueSet();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "Game (Track 02).bin"), "someone else's");

        new RomMover(Target).MoveFiles([game], Source).Should().ContainSingle().Which.Success.Should().BeFalse();

        game.Path.Should().Be(Path.Combine(Source, "Game.cue"));
        File.Exists(Path.Combine(Source, "Game (Track 01).bin")).Should().BeTrue("the tracks moved so far go back");
        File.Exists(Path.Combine(Target, "Game.cue")).Should().BeFalse();
        File.ReadAllText(Path.Combine(Target, "Game (Track 02).bin")).Should().Be("someone else's");
    }

    [Fact]
    public void GroupByGame_MovesTheSetIntoTheGameFolder()
    {
        var game = CueSet();

        var plan = RomGrouping.Plan([game]);
        var (moved, failed) = RomGrouping.Execute(plan, [game], Ct);

        moved.Should().Be(1);
        failed.Should().BeEmpty();
        var folder = Path.Combine(Source, "New Name");
        game.Path.Should().Be(Path.Combine(folder, "Game.cue"));
        File.Exists(Path.Combine(folder, "Game (Track 01).bin")).Should().BeTrue();
        File.Exists(Path.Combine(folder, "Game (Track 02).bin")).Should().BeTrue();
    }

    // ── Rename (C2) ───────────────────────────────────────────────────────

    [Fact]
    public void Rename_RenamesTracksAndRewritesTheSheet_AndUndoRestoresBoth()
    {
        var game = CueSet();
        var sheetBefore = File.ReadAllText(game.Path!);
        var original = new List<(Rom, string?, IReadOnlyList<string>?)> { (game, game.Path, [.. game.CompanionFiles!]) };

        var result = FileRenamer.RenameFiles([game], "{TitleName}").Should().ContainSingle().Subject;

        result.Success.Should().BeTrue(result.ErrorMessage);
        game.Path.Should().Be(Path.Combine(Source, "New Name.cue"));
        game.CompanionFiles.Should().Equal("New Name (Track 01).bin", "New Name (Track 02).bin");
        File.ReadAllText(Path.Combine(Source, "New Name (Track 01).bin")).Should().Be("Game (Track 01).bin");
        DiscSheet.ReadFiles(game.Path!).Should().Equal("New Name (Track 01).bin", "New Name (Track 02).bin");
        RomUtils.GetRomFiles(game).Should().OnlyContain(f => File.Exists(f));

        RomOperationService.RestorePaths(original, Ct);

        game.Path.Should().Be(Path.Combine(Source, "Game.cue"));
        game.CompanionFiles.Should().Equal("Game (Track 01).bin", "Game (Track 02).bin");
        File.ReadAllText(game.Path!).Should().Be(sheetBefore);
        Directory.EnumerateFiles(Source).Select(Path.GetFileName).Should().BeEquivalentTo(["Game.cue", "Game (Track 01).bin", "Game (Track 02).bin"]);
    }

    [Fact]
    public void PreviewRename_ListsTheTracksWithoutTouchingThem()
    {
        var game = CueSet();

        var result = FileRenamer.PreviewRename([game], "{TitleName}").Should().ContainSingle().Subject;

        result.TrackRenames.Select(t => (Path.GetFileName(t.From), Path.GetFileName(t.To))).Should().Equal(
            ("Game (Track 01).bin", "New Name (Track 01).bin"), ("Game (Track 02).bin", "New Name (Track 02).bin"));
        game.Path.Should().Be(Path.Combine(Source, "Game.cue"));
        Directory.EnumerateFiles(Source).Select(Path.GetFileName).Should().BeEquivalentTo(["Game.cue", "Game (Track 01).bin", "Game (Track 02).bin"]);
    }

    [Fact]
    public void Rename_LeavesTracksWithOtherNamesAlone()
    {
        Write("data.bin");
        var cue = Write("Game.cue", "FILE \"data.bin\" BINARY\n");
        var game = new PS1Game { Path = cue, CompanionFiles = ["data.bin"] };
        game.AddTitleName("Other");

        FileRenamer.RenameFiles([game], "{TitleName}").Single().Success.Should().BeTrue();

        File.Exists(Path.Combine(Source, "data.bin")).Should().BeTrue();
        File.ReadAllText(game.Path!).Should().Be("FILE \"data.bin\" BINARY\n");
    }

    [Fact]
    public void Rename_FailsWithoutChangesWhenATrackNameIsTaken()
    {
        var game = CueSet();
        Write("New Name (Track 02).bin", "taken");

        FileRenamer.RenameFiles([game], "{TitleName}").Single().Success.Should().BeFalse();

        game.Path.Should().Be(Path.Combine(Source, "Game.cue"));
        File.Exists(Path.Combine(Source, "Game (Track 01).bin")).Should().BeTrue();
        File.Exists(Path.Combine(Source, "Game (Track 02).bin")).Should().BeTrue();
        File.ReadAllText(Path.Combine(Source, "New Name (Track 02).bin")).Should().Be("taken");
    }

    // ── Parsers (C2 size, C4 incomplete sets) ─────────────────────────────

    [Fact]
    public async Task Ps1Parser_ReportsAnIncompleteSet()
    {
        var cue = Write("Game.cue", "FILE \"Game (Track 01).bin\" BINARY\nFILE \"Game (Track 02).bin\" BINARY\n");
        Write("Game (Track 01).bin");

        var (roms, messages) = await ParseDiagnostics.CaptureAsync(() => new RomManagerShared.PS1.Parsers.PS1DiscParser().ProcessFile(cue));

        roms.Should().BeEmpty();
        messages.Should().Contain(m => m.Contains("incomplete set", StringComparison.Ordinal) && m.Contains("Track 02", StringComparison.Ordinal));
    }

    // ── Hash and verify per track (C5) ────────────────────────────────────

    private static async Task<DatIndex> DatOf(string game, params string[] tracks)
    {
        var roms = new StringBuilder();
        foreach (var track in tracks)
        {
            var (sha1, crc, size) = await RomManagerShared.Utils.Dat.DiscDatTitleInfoProvider<PS1Console>.HashAsync(track);
            roms.Append($"<rom name=\"{Path.GetFileName(track)}\" size=\"{size}\" crc=\"{crc}\" sha1=\"{sha1}\"/>");
        }
        var index = new DatIndex();
        index.Add(new MemoryStream(Encoding.UTF8.GetBytes(
            $"<?xml version=\"1.0\"?><datafile><game name=\"{game}\">{roms}</game></datafile>")));
        return index;
    }

    [Fact]
    public async Task Hash_CoversEveryTrack_AndVerifyMatchesTheSetPerTrack()
    {
        var game = CueSet();
        var tracks = RomUtils.GetCompanionFiles(game);
        var index = await DatOf("Game (USA)", [.. tracks]);

        await HashUtils.CalculateRomHashes(game, HashUtils.DefaultTypes, ct: Ct);

        game.Hashes!.Select(h => h.Filename + "." + h.Extension).Distinct()
            .Should().BeEquivalentTo(["Game.cue", "Game (Track 01).bin", "Game (Track 02).bin"]);
        DatVerifier.Verify(game, [index]).Should().Match<DatCheck>(c => c.Verdict == DatVerdict.Verified && c.Match!.Game == "Game (USA)");

        File.WriteAllText(tracks[1], "modified");
        await HashUtils.CalculateRomHashes(game, HashUtils.DefaultTypes, ct: Ct);

        var check = DatVerifier.Verify(game, [index]);
        check.Verdict.Should().Be(DatVerdict.NotInDat);
        check.Misses.Should().Equal("Game (Track 02).bin");
    }

    [Fact]
    public async Task Verify_RejectsTracksFromTwoDifferentGames()
    {
        var game = CueSet();
        var tracks = RomUtils.GetCompanionFiles(game);
        var first = await DatOf("Game (USA)", tracks[0]);
        var second = await DatOf("Other Game (Europe)", tracks[1]);

        await HashUtils.CalculateRomHashes(game, HashUtils.DefaultTypes, ct: Ct);

        var check = DatVerifier.Verify(game, [first, second]);
        check.Verdict.Should().Be(DatVerdict.NotInDat);
        check.Misses.Should().Equal("Game (Track 02).bin");
    }
}
