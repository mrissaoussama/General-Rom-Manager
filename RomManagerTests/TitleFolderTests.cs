using AwesomeAssertions;
using RomManagerShared.Base;
using RomManagerShared.PSVita;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>
/// One folder per title: named after the game (never one DLC), with its latest update and DLC count; titles without
/// their game; Vita DLC out of place put back; licenses going with their title.
/// </summary>
public sealed class TitleFolderTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("titles").FullName;
    private const string Template = "[{TitleID}] {TitleName} [v{Version}] [{DLCCount} DLC]";

    public void Dispose() => Directory.Delete(_dir, true);

    private T Pkg<T>(string relative, string id, string title, string? version = null) where T : Rom, new()
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, relative);
        var rom = new T { TitleID = id, Path = path, Version = version };
        rom.AddTitleName(title);
        return rom;
    }

    private T Vita<T>(string folder, string id, string title, string? contentId = null, string? version = null) where T : Rom, new()
    {
        var sfo = Path.Combine(_dir, folder, "sce_sys", "param.sfo");
        Directory.CreateDirectory(Path.GetDirectoryName(sfo)!);
        File.WriteAllText(sfo, "x");
        var rom = new T { TitleID = id, Path = sfo, IsFolderFormat = true, Version = version,
            ProductCode = contentId ?? $"UP9000-{id}_00-0000000000000000" };
        rom.AddTitleName(title);
        return rom;
    }

    [Theory]
    [InlineData(new[] { "KILLZONE: Cow Skin Pack", "KILLZONE: Saito Skin Pack" }, "KILLZONE")]
    [InlineData(new[] { "inFAMOUS Second Son - EXIST", "inFAMOUS Second Son - JOS" }, "inFAMOUS Second Son")]
    [InlineData(new[] { "inFAMOUS Second Son - EXIST", "inFAMOUS Second Son - JOS", "inFAMOUS™ Second Son - Cole's Jacket" }, "inFAMOUS")]
    [InlineData(new[] { "Pack 01", "Pack 02" }, null)]
    [InlineData(new[] { "Costume Change: Angelwear" }, null)]
    [InlineData(new[] { "Earth Defense Force Bonus Weapon Electro", "Earth Defense Force Bonus Weapon Laser" }, "Earth Defense Force")]
    [InlineData(new[] { "Valkyria Revolution DLC Song", "Valkyria Revolution DLC Outfit" }, "Valkyria Revolution")]
    [InlineData(new[] { "Bloodborne The Old Hunters", "Bloodborne Messenger Top Hat DLC" }, "Bloodborne")]
    [InlineData(new[] { "Ancient Bow", "Cloak of Fate" }, null)]
    [InlineData(new[] { "Reki Outfit" }, null)]
    [InlineData(new[] { "inFAMOUS First Light - D.U.P. Fetch Costume" }, "inFAMOUS First Light")]
    public void GameTitle_OfOnlyDlc_IsWhatTheirNamesShare(string[] dlcNames, string? expected)
    {
        var dlcs = dlcNames.Select(n => { var d = new DLC { TitleID = "CUSA00001" }; d.AddTitleName(n); return (Rom)d; });
        FileRenamer.GameTitle(dlcs).Should().Be(expected);
    }

    [Fact]
    public void FolderName_IsTheGamesWithTheLatestUpdateAndTheDlcCount()
    {
        var game = new Game { TitleID = "CUSA00223", Version = "01.00" };
        game.AddTitleName("inFAMOUS Second Son");
        var old = new Update { TitleID = "CUSA00223", Version = "01.02" };
        var latest = new Update { TitleID = "CUSA00223", Version = "01.10" };
        var dlc = new DLC { TitleID = "CUSA00223", Version = "01.00", ProductCode = "UP9000-CUSA00223_00-EXIST" };
        dlc.AddTitleName("inFAMOUS Second Son - EXIST");
        var copy = new DLC { TitleID = "CUSA00223", Version = "01.00", ProductCode = "UP9000-CUSA00223_00-EXIST" };

        FileRenamer.GenerateFolderName([dlc, old, game, latest, copy], Template)
            .Should().Be("[CUSA00223] inFAMOUS Second Son [v01.10] [1 DLC]");
        FileRenamer.GenerateFolderName([game], Template).Should().Be("[CUSA00223] inFAMOUS Second Son [v01.00]");
        // Only DLC with nothing in common: never named after one of them; the ID is always there.
        var bow = new DLC { TitleID = "CUSA08809", Version = "01.00" };
        bow.AddTitleName("Ancient Bow");
        FileRenamer.GenerateFolderName([bow], Template).Should().Be("[CUSA08809] [1 DLC]");
        FileRenamer.GenerateFolderName([bow], "{TitleName}").Should().Be("[CUSA08809]");
    }

    [Fact]
    public void NoGame_MarksAFolderWithoutItsBaseGame()
    {
        var game = new Game { TitleID = "CUSA00190" };
        game.AddTitleName("KILLZONE");
        var update = new Update { TitleID = "CUSA00190", Version = "01.81" };
        update.AddTitleName("KILLZONE");

        FileRenamer.GenerateFolderName([update], FileRenamer.DefaultFolderTemplate).Should().Be("[CUSA00190] KILLZONE [v01.81] [No Game]");
        FileRenamer.GenerateFolderName([game, update], FileRenamer.DefaultFolderTemplate).Should().Be("[CUSA00190] KILLZONE [v01.81]");
        var file = Pkg<Update>("kz.pkg", "CUSA00190", "KILLZONE", "01.81");
        FileRenamer.GenerateFileName([file], "{TitleName} [{NoGame}]").Should().Be("KILLZONE.pkg", "a file is never marked");
    }

    [Fact]
    public void Rename_NamesTitleFoldersWithTheFolderTemplate_AndFilesWithTheFileTemplate()
    {
        var update = Pkg<Update>(Path.Combine("KZ [CUSA00190]", "kz.pkg"), "CUSA00190", "KILLZONE", "01.81");

        var results = FileRenamer.PreviewRenames([update], "{TitleName} v{Version}", [update], FileRenamer.DefaultFolderTemplate);

        results.Select(r => Path.GetFileName(r.DestinationPath)).Should().BeEquivalentTo(
            ["KILLZONE v01.81.pkg", "[CUSA00190] KILLZONE [v01.81] [No Game]"]);
    }

    [Fact]
    public void DlcCount_StaysOutOfFileNames()
    {
        var dlc = Pkg<DLC>("a.pkg", "CUSA00223", "inFAMOUS Second Son - EXIST", "01.00");
        FileRenamer.GenerateFileName([dlc], "[{TitleID}] {TitleName} [{DLCCount} DLC]")
            .Should().Be("[CUSA00223] inFAMOUS Second Son - EXIST.pkg");
    }

    [Fact]
    public void GroupByGame_PutsUpdatesAndDlcWithoutTheirGameIntoOneFolder_PerRegion()
    {
        var update = Pkg<Update>("kz.pkg", "CUSA00190", "KILLZONE SHADOW FALL", "01.81");
        var dlc = Pkg<DLC>("kz cow.pkg", "CUSA00190", "KILLZONE SHADOW FALL: Cow Skin Pack");
        var other = Pkg<DLC>("eu cow.pkg", "CUSA00191", "KILLZONE SHADOW FALL: Cow Skin Pack");
        Rom[] all = [update, dlc, other];
        RomRelations.Link(all);

        var plan = RomGrouping.Plan(all, all, t => FileRenamer.GenerateFolderName(t, Template));

        var us = Path.Combine(_dir, "[CUSA00190] KILLZONE SHADOW FALL [v01.81] [1 DLC]");
        var eu = Path.Combine(_dir, "[CUSA00191] KILLZONE SHADOW FALL [1 DLC]");
        plan.Select(p => p.Destination).Should().BeEquivalentTo(
            [Path.Combine(us, "kz.pkg"), Path.Combine(us, "kz cow.pkg"), Path.Combine(eu, "eu cow.pkg")]);
    }

    [Fact]
    public void Rename_RenamesTheFilesAndTheirTitleFolder_FromAFolderNamedAfterTheGame()
    {
        var game = Pkg<Game>(Path.Combine("The Order_ 1886", "base.pkg"), "CUSA00035", "The Order: 1886", "01.00");
        var update = Pkg<Update>(Path.Combine("The Order_ 1886", "patch.pkg"), "CUSA00035", "The Order: 1886", "01.02");
        var dlc = Pkg<DLC>(Path.Combine("The Order_ 1886", "dlc.pkg"), "CUSA00035", "The Knight's Arsenal DLC", "01.00");
        Rom[] all = [game, update, dlc];

        var results = FileRenamer.RenameFiles([game], "[{TitleID}] {TitleName} [v{Version}]", library: all);

        results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
        var folder = Path.Combine(_dir, "[CUSA00035] The Order_ 1886 [v01.02]");
        game.Path.Should().Be(Path.Combine(folder, "[CUSA00035] The Order_ 1886 [v01.00].pkg"));
        dlc.Path.Should().Be(Path.Combine(folder, "dlc.pkg"), "it was not selected, but it is in the renamed folder");
        File.Exists(dlc.Path).Should().BeTrue();
        FileRenamer.AffectedRoms([game], all).Should().BeEquivalentTo(all);
    }

    [Fact]
    public void Rename_LeavesAFolderOfSeveralTitlesAlone()
    {
        var a = Pkg<Game>(Path.Combine("PS4", "a.pkg"), "CUSA00001", "PS4");
        var b = Pkg<Game>(Path.Combine("PS4", "b.pkg"), "CUSA00002", "Other");

        FileRenamer.PreviewRenames([a], "{TitleName}", [a, b])
            .Should().ContainSingle().Which.DestinationPath.Should().Be(Path.Combine(_dir, "PS4", "PS4.pkg"));
    }

    [Fact]
    public void VitaDlcOutOfPlace_IsPutBackIntoAddcont()
    {
        // PCSE01275/LABEL without addcont/, and addcont/ID/ID/<renamed> nested once too often.
        var loose = Vita<PSVitaDLC>(Path.Combine("PS Vita", "PCSE01275", "ADDCONTDLCD00051"), "PCSE01275", "DLC 51",
            "UP0001-PCSE01275_00-ADDCONTDLCD00051");
        var nested = Vita<PSVitaDLC>(Path.Combine("PS Vita", "addcont", "PCSG01102", "PCSG01102", "[PCSG01102] Episode"), "PCSG01102",
            "Episode", "JP0001-PCSG01102_00-EPISODE000000001");

        var plan = FolderLayouts.PlanNameFixes([loose, nested]);

        plan.Select(m => (m.To, m.WillMove)).Should().BeEquivalentTo([
            (Path.Combine(_dir, "PS Vita", "addcont", "PCSE01275", "ADDCONTDLCD00051"), true),
            (Path.Combine(_dir, "PS Vita", "addcont", "PCSG01102", "EPISODE000000001"), true)]);
        FileRenamer.PreviewRenames([loose], Template).Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(FileRenamer.MisplacedError, "renaming would lose the DLC's label");

        FolderLayouts.Execute(plan, Ct).Failed.Should().BeEmpty();
        Directory.Exists(Path.Combine(_dir, "PS Vita", "PCSE01275")).Should().BeFalse("the emptied folder goes");
        Directory.Exists(Path.Combine(_dir, "PS Vita", "addcont", "PCSG01102", "PCSG01102")).Should().BeFalse();
        FolderLayouts.PlanNameFixes([loose, nested]).Should().BeEmpty();
    }

    [Fact]
    public void GroupByGame_DlcJoinsTheFolderItsGameAlreadyHas()
    {
        var game = Vita<PSVitaGame>(Path.Combine("PS Vita", "[PCSG01102] Attack on Titan 2", "app", "PCSG01102"), "PCSG01102", "Attack on Titan 2");
        var dlc = Vita<PSVitaDLC>(Path.Combine("PS Vita", "addcont", "PCSG01102", "AT2SCENARIO00000"), "PCSG01102", "Episode",
            "JP0001-PCSG01102_00-AT2SCENARIO00000");

        var plan = FolderLayouts.PlanGroupByGame([game, dlc], t => FileRenamer.GenerateFolderName(t, Template));

        plan.Should().ContainSingle().Which.To.Should().Be(
            Path.Combine(_dir, "PS Vita", "[PCSG01102] Attack on Titan 2", "addcont", "PCSG01102", "AT2SCENARIO00000"));
    }

    [Fact]
    public void GroupByGame_TakesTheTitlesLicensesAlong()
    {
        var game = Vita<PSVitaGame>(Path.Combine("PS Vita", "app", "PCSA00107"), "PCSA00107", "Killzone Mercenary");
        var license = Path.Combine(_dir, "PS Vita", "license", "addcont", "PCSA00107", "P000000000001957");
        Directory.CreateDirectory(license);
        File.WriteAllText(Path.Combine(license, "6488b73b912a753a492e2714e9b38bc7.rif"), "rif");

        var plan = FolderLayouts.PlanGroupByGame([game], t => FileRenamer.GenerateFolderName(t, "{TitleName}"));
        FolderLayouts.Execute(plan, Ct).Failed.Should().BeEmpty();

        var gameFolder = Path.Combine(_dir, "PS Vita", "Killzone Mercenary [PCSA00107]");
        File.Exists(Path.Combine(gameFolder, "license", "addcont", "PCSA00107", "P000000000001957", "6488b73b912a753a492e2714e9b38bc7.rif"))
            .Should().BeTrue();
        Directory.Exists(Path.Combine(_dir, "PS Vita", "license")).Should().BeFalse("the emptied license folders go");
    }
}
