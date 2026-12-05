using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared.Base;
using RomManagerShared.PSVita;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>
/// Titles in the Vita installed layout (app/patch/addcont): names put back, one folder per game around the layout,
/// rename acting on that folder.
/// </summary>
public sealed class FolderLayoutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("layout").FullName;
    private string Vita => Path.Combine(_dir, "PS Vita");

    public void Dispose() => Directory.Delete(_dir, true);

    private T Title<T>(string folder, string titleId, string title, string? contentId = null) where T : Rom, new()
    {
        var sfo = Path.Combine(Vita, folder, "sce_sys", "param.sfo");
        Directory.CreateDirectory(Path.GetDirectoryName(sfo)!);
        File.WriteAllText(sfo, "x");
        var rom = new T { TitleID = titleId, Path = sfo, IsFolderFormat = true, ProductCode = contentId ?? $"UP9000-{titleId}_00-0000000000000000" };
        rom.AddTitleName(title);
        return rom;
    }

    private string Folder(Rom rom) => RomUtils.GetRomBaseFolder(rom);

    [Fact]
    public void RenamedLayoutFolders_GetTheirTitleIdOrDlcLabelBack()
    {
        var game = Title<PSVitaGame>(Path.Combine("app", "[PCSE00421] Get Off My Lawn! [v01.00]"), "PCSE00421", "Get Off My Lawn!");
        var patch = Title<PSVitaUpdate>(Path.Combine("patch", "PCSE00421"), "PCSE00421", "Get Off My Lawn!");
        var dlc = Title<PSVitaDLC>(Path.Combine("addcont", "PCSA00017", "[PCSA00017] Cloud Costume"), "PCSA00017", "Cloud Costume",
            "UP9000-PCSA00017_00-LBPDLCSQEXCO0002");
        var loose = Title<PSVitaGame>(Path.Combine("dumps", "My Game"), "PCSE00999", "My Game");

        var plan = FolderLayouts.PlanNameFixes([game, patch, dlc, loose]);

        plan.Select(m => m.To).Should().BeEquivalentTo([
            Path.Combine(Vita, "app", "PCSE00421"),
            Path.Combine(Vita, "addcont", "PCSA00017", "LBPDLCSQEXCO0002"),
        ]);
        var (moved, failed) = FolderLayouts.Execute(plan, Ct);
        moved.Should().Be(2);
        failed.Should().BeEmpty();
        game.Path.Should().Be(Path.Combine(Vita, "app", "PCSE00421", "sce_sys", "param.sfo"));
        File.Exists(dlc.Path).Should().BeTrue();
    }

    [Fact]
    public void ANameThatIsTaken_IsSkippedWithTheReason()
    {
        Directory.CreateDirectory(Path.Combine(Vita, "app", "PCSE00421"));
        var game = Title<PSVitaGame>(Path.Combine("app", "Lawn"), "PCSE00421", "Get Off My Lawn!");

        var move = FolderLayouts.PlanNameFixes([game]).Should().ContainSingle().Subject;

        move.WillMove.Should().BeFalse();
        move.Skip.Should().Contain("PCSE00421");
    }

    [Fact]
    public void GroupByGame_PutsGameUpdateAndDlcIntoOneFolder_WithTheLayoutInside()
    {
        var game = Title<PSVitaGame>(Path.Combine("app", "PCSE00421"), "PCSE00421", "Get Off My Lawn!");
        var patch = Title<PSVitaUpdate>(Path.Combine("patch", "PCSE00421"), "PCSE00421", "Get Off My Lawn!");
        var dlc = Title<PSVitaDLC>(Path.Combine("addcont", "PCSE00421", "LAWNDLC000000001"), "PCSE00421", "Extra Lawn");
        var other = Title<PSVitaGame>(Path.Combine("app", "PCSG00666"), "PCSG00666", "Ayakashi");

        var plan = FolderLayouts.PlanGroupByGame([game, patch, dlc, other]);
        FolderLayouts.Execute(plan, Ct).Failed.Should().BeEmpty();

        var lawn = Path.Combine(Vita, "Get Off My Lawn! [PCSE00421]");
        Folder(game).Should().Be(Path.Combine(lawn, "app", "PCSE00421"));
        Folder(patch).Should().Be(Path.Combine(lawn, "patch", "PCSE00421"));
        Folder(dlc).Should().Be(Path.Combine(lawn, "addcont", "PCSE00421", "LAWNDLC000000001"));
        Folder(other).Should().Be(Path.Combine(Vita, "Ayakashi [PCSG00666]", "app", "PCSG00666"));
        Directory.Exists(Path.Combine(Vita, "patch")).Should().BeFalse("the folders the moves emptied go");
        Directory.Exists(Path.Combine(Vita, "addcont")).Should().BeFalse();

        FolderLayouts.PlanGroupByGame([game, patch, dlc, other]).Should().BeEmpty("they are in their game's folder now");
        FolderLayouts.GameFolder(dlc).Should().Be(lawn);
    }

    [Fact]
    public async Task Rename_RenamesTheGameFolder_KeepsTheTitleIdInIt_AndNeverTheLayoutFolders()
    {
        var game = Title<PSVitaGame>(Path.Combine("Lawn [PCSE00421]", "app", "PCSE00421"), "PCSE00421", "Get Off My Lawn!");
        var patch = Title<PSVitaUpdate>(Path.Combine("Lawn [PCSE00421]", "patch", "PCSE00421"), "PCSE00421", "Get Off My Lawn!");

        var results = await FileRenamer.RenameFilesAsync([patch, game], "{TitleName}", null, Ct);

        results.Should().ContainSingle().Which.Success.Should().BeTrue();
        var renamed = Path.Combine(Vita, "Get Off My Lawn! [PCSE00421]");
        Folder(game).Should().Be(Path.Combine(renamed, "app", "PCSE00421"));
        Folder(patch).Should().Be(Path.Combine(renamed, "patch", "PCSE00421"));
    }

    [Fact]
    public async Task TheQueuedOperation_MovesFolders_AndUndoPutsThemBack()
    {
        var game = Title<PSVitaGame>(Path.Combine("app", "[PCSE00421] Lawn"), "PCSE00421", "Get Off My Lawn!");
        var before = game.Path;
        var queue = new OperationQueue();
        var service = new RomOperationService(queue, new ServiceCollection().BuildServiceProvider());

        var op = service.EnqueueFolderMoves(FolderLayouts.PlanNameFixes([game]), [game], "Fix", "Fix");
        for (int i = 0; i < 500 && !op.IsFinished; i++) await Task.Delay(20, Ct);

        op.State.Should().Be(OperationState.Completed);
        Directory.Exists(Path.Combine(Vita, "app", "PCSE00421")).Should().BeTrue();
        await queue.UndoAsync(op);
        game.Path.Should().Be(before);
        File.Exists(before).Should().BeTrue();
    }
}

/// <summary>Scans list folders in parallel and skip what parsers do not need.</summary>
public sealed class FastListingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("listing").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private void Write(string relative)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    [Fact]
    public void TheParallelListing_FindsWhatTheRecursiveOneFinds()
    {
        Write("a.nsp");
        Write(Path.Combine("x", "b.NSP"));
        Write(Path.Combine("x", "y", "z", "c.nsp"));
        Write(Path.Combine("x", "y", "notes.txt"));
        Write(Path.Combine("split", "Game.nsp", "00"));
        Write(Path.Combine("split", "Game.nsp", "01"));

        var old = FileUtils.GetFileInfosWithExtensions(_dir, ["nsp"]).Select(f => f.FullName).Order(StringComparer.Ordinal);
        var fast = FileUtils.GetFileInfosWithExtensions(_dir, ["nsp"], 4, null, TestContext.Current.CancellationToken).Select(f => f.FullName);

        fast.Should().Equal(old);
        fast.Should().HaveCount(4);
    }

    [Fact]
    public void VitaListing_OnlyLooksInsideSceSys_ExceptForAddcontTitleFolders()
    {
        Write(Path.Combine("app", "PCSE00421", "sce_sys", "param.sfo"));
        Write(Path.Combine("app", "PCSE00421", "data", "deep", "other.sfo"));
        Write(Path.Combine("app", "PCSE00421", "sce_sys", "livearea", "x.sfo"));
        Write(Path.Combine("addcont", "PCSA00107", "sce_sys", "keystone.sfo"));
        Write(Path.Combine("addcont", "PCSA00107", "P000000000001388", "sce_sys", "param.sfo"));
        var parser = new RomManagerShared.PSVita.Parsers.PSVitaFolderRomParser();

        var found = FileUtils.GetFileInfosWithExtensions(_dir, ["sfo"], 2, parser.SubfoldersToList, TestContext.Current.CancellationToken)
            .Select(f => Path.GetRelativePath(_dir, f.FullName));

        found.Should().BeEquivalentTo([
            Path.Combine("app", "PCSE00421", "sce_sys", "param.sfo"),
            Path.Combine("addcont", "PCSA00107", "sce_sys", "keystone.sfo"),
            Path.Combine("addcont", "PCSA00107", "P000000000001388", "sce_sys", "param.sfo"),
        ]);
    }
}
