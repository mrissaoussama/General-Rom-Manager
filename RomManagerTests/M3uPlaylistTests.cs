using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared.Base;
using RomManagerShared.Utils.Disc;

namespace RomManagerTests;

/// <summary>Roadmap v7 C5: .m3u playlists follow the discs they list when those are renamed or moved.</summary>
public sealed class M3uPlaylistTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m3u").FullName;
    private string Source => Path.Combine(_dir, "src");
    private string Target => Path.Combine(_dir, "dst");
    private string Playlist => Path.Combine(Source, "Game.m3u");

    private const string PlaylistText = "#EXTM3U\r\nGame (Disc 1).iso\r\n# second disc\r\nGame (Disc 2).iso\r\n";

    public M3uPlaylistTests()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Combine(Source, "Game (Disc 1).iso"), "1");
        File.WriteAllText(Path.Combine(Source, "Game (Disc 2).iso"), "2");
        File.WriteAllText(Playlist, PlaylistText);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private List<Rom> Discs() => [new Game { Path = Path.Combine(Source, "Game (Disc 1).iso") }, new Game { Path = Path.Combine(Source, "Game (Disc 2).iso") }];

    private static async Task WaitFinished(QueuedOperation op)
    {
        for (int i = 0; i < 500 && !op.IsFinished; i++) await Task.Delay(20, Ct);
        op.IsFinished.Should().BeTrue();
    }

    private static (OperationQueue, RomOperationService) Service()
    {
        var queue = new OperationQueue();
        return (queue, new RomOperationService(queue, new ServiceCollection().BuildServiceProvider()));
    }

    [Fact]
    public void Entries_SkipCommentsAndBlankLines() =>
        M3uPlaylist.Entries(Playlist).Should().Equal("Game (Disc 1).iso", "Game (Disc 2).iso");

    [Fact]
    public async Task Rename_RewritesThePlaylist_KeepingCommentsAndLineEndings_AndUndoRestoresIt()
    {
        var (queue, service) = Service();
        var op = service.EnqueueBulkRename(Discs(), "{FileName} X");
        await WaitFinished(op);
        op.State.Should().Be(OperationState.Completed);

        File.ReadAllText(Playlist).Should().Be("#EXTM3U\r\nGame (Disc 1) X.iso\r\n# second disc\r\nGame (Disc 2) X.iso\r\n");

        await queue.UndoAsync(op);

        File.ReadAllText(Playlist).Should().Be(PlaylistText);
        File.Exists(Path.Combine(Source, "Game (Disc 1).iso")).Should().BeTrue();
    }

    [Fact]
    public async Task MovingEveryDisc_TakesThePlaylistAlong_AndUndoBringsItBack()
    {
        var (queue, service) = Service();
        var op = service.EnqueueMove(Discs(), Target, Source);
        await WaitFinished(op);
        op.State.Should().Be(OperationState.Completed);

        File.Exists(Playlist).Should().BeFalse();
        File.ReadAllText(Path.Combine(Target, "Game.m3u")).Should().Be(PlaylistText);

        await queue.UndoAsync(op);

        File.ReadAllText(Playlist).Should().Be(PlaylistText);
        File.Exists(Path.Combine(Target, "Game.m3u")).Should().BeFalse();
    }

    [Fact]
    public void MovingOneDisc_PointsThePlaylistAtItsNewPlace()
    {
        var disc = Path.Combine(Source, "Game (Disc 2).iso");
        var moved = Path.Combine(Target, "Game (Disc 2).iso");
        Directory.CreateDirectory(Target);
        File.Move(disc, moved);

        var undo = M3uPlaylist.Follow([(disc, moved)]);

        M3uPlaylist.Entries(Playlist).Should().Equal("Game (Disc 1).iso", "../dst/Game (Disc 2).iso");
        RomOperationService.ApplyRestorePlan(undo, Ct);
        File.ReadAllText(Playlist).Should().Be(PlaylistText);
    }

    [Fact]
    public void GroupingDiscsIntoASubfolder_LeavesAPlaylistInTheFolderAboveWorking()
    {
        // The playlist sits one level above the discs, which move into a game folder below it.
        var parent = Path.Combine(_dir, "parent");
        var discs = Path.Combine(parent, "discs");
        Directory.CreateDirectory(discs);
        var disc = Path.Combine(discs, "a.chd");
        File.WriteAllText(disc, "a");
        var playlist = Path.Combine(parent, "a.m3u");
        File.WriteAllText(playlist, "discs/a.chd\n");
        var moved = Path.Combine(discs, "A", "a.chd");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(disc, moved);

        M3uPlaylist.Follow([(disc, moved)]);

        File.ReadAllText(playlist).Should().Be("discs/A/a.chd\n");
    }

    [Fact]
    public async Task CreatePlaylist_NamesItAfterTheGame_AndUndoDeletesIt()
    {
        File.Delete(Playlist);
        var planned = M3uPlaylist.Plan(Discs().Select(d => d.Path!).Reverse());
        planned.Should().NotBeNull();
        var plan = planned!.Value;
        plan.Path.Should().Be(Playlist);
        plan.Entries.Should().Equal("Game (Disc 1).iso", "Game (Disc 2).iso");

        var (queue, service) = Service();
        var discs = Discs();
        var op = service.EnqueueCreatePlaylist(plan.Path, plan.Entries, discs);
        await WaitFinished(op);
        File.ReadAllText(Playlist).Should().Be("Game (Disc 1).iso\nGame (Disc 2).iso\n");
        discs.Should().AllSatisfy(d => d.Playlist.Should().Be(Playlist));

        await queue.UndoAsync(op);
        File.Exists(Playlist).Should().BeFalse();
        discs.Should().AllSatisfy(d => d.Playlist.Should().BeNull());
    }

    [Fact]
    public void PlanPlaylist_TakesAFreeName_AndNeedsTwoDiscsInOneFolder()
    {
        M3uPlaylist.Plan(Discs().Select(d => d.Path!))!.Value.Path.Should().Be(Path.Combine(Source, "Game (1).m3u"));
        M3uPlaylist.Plan([Discs()[0].Path!]).Should().BeNull();
        M3uPlaylist.Plan([Discs()[0].Path!, Path.Combine(_dir, "other.iso")]).Should().BeNull();
    }

    [Fact]
    public void PlanPlaylist_ListsDiscsInNumericOrder()
    {
        var dir = Path.Combine(_dir, "many");
        Directory.CreateDirectory(dir);
        var discs = new[] { 10, 2, 1 }.Select(n => Path.Combine(dir, $"Big (Disc {n}).chd")).ToList();
        foreach (var d in discs) File.WriteAllText(d, "x");

        M3uPlaylist.Plan(discs)!.Value.Entries.Should().Equal("Big (Disc 1).chd", "Big (Disc 2).chd", "Big (Disc 10).chd");
    }

    [Fact]
    public void Assign_MarksTheDiscsAPlaylistLists_AndClearsTheRest()
    {
        var discs = Discs();
        var other = new Game { Path = Path.Combine(Source, "Other.iso"), Playlist = "stale.m3u" };
        var folder = new Game { Path = Path.Combine(Source, "Game (Disc 1).iso"), IsFolderFormat = true };

        M3uPlaylist.Assign([.. discs, other, folder], [Playlist, Path.Combine(_dir, "missing.m3u")]);

        discs.Should().AllSatisfy(d => d.Playlist.Should().Be(Playlist));
        other.Playlist.Should().BeNull();
        folder.Playlist.Should().BeNull();
    }

    [Theory]
    [InlineData("Game (Disc 1) (USA)", "Game (USA)")]
    [InlineData("Game [CD2]", "Game")]
    [InlineData("Game (Disk 2 of 3)", "Game")]
    [InlineData("(Disc 1)", "(Disc 1)")]
    public void DiscTag_Strip_DropsTheTag(string name, string expected) =>
        DiscTag.Strip(name).Should().Be(expected);
}
