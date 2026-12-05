using AwesomeAssertions;
using AvaloniaUI.ViewModels;
using RomManagerShared.Base;
using RomManagerShared.Base.Library;
using RomManagerShared.PSVita;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>Library folders that hold some consoles only (C: PS4 and PS3, D:\Roms PS2 and PS1).</summary>
public sealed class LibraryFolderTests : IDisposable
{
    private sealed class Ps4;
    private sealed class Ps2;
    private sealed class Gba;

    private static readonly ConsoleDescriptor Ps4Console = new(typeof(Ps4), "PS4", "PlayStation 4");
    private static readonly ConsoleDescriptor Ps2Console = new(typeof(Ps2), "PS2", "PlayStation 2");
    private static readonly ConsoleDescriptor GbaConsole = new(typeof(Gba), "GBA", "Game Boy Advance");

    private readonly string _dir = Directory.CreateTempSubdirectory("folders").FullName;
    private string C => Path.Combine(_dir, "C");
    private string D => Path.Combine(_dir, "D", "Roms");

    public void Dispose() => Directory.Delete(_dir, true);

    private static LibraryImport Import() => new([Ps4Console, Ps2Console, GbaConsole], new Dictionary<Type, IReadOnlyCollection<string>>
    {
        [typeof(Ps4)] = ["pkg"],
        [typeof(Ps2)] = ["iso"],
        [typeof(Gba)] = ["gba"],
    });

    private string File(string name)
    {
        var path = Path.Combine(_dir, "incoming", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public void EachItemGoesToALibraryFolderThatHoldsItsConsole()
    {
        IReadOnlyList<LibraryFolder> folders = [new(C, ["PS4", "PS3"]), new(D, ["PS2", "PS1"])];
        var pkg = File("game.pkg");
        var iso = File("game.iso");
        var gba = File("game.gba");

        var plan = Import().Plan([pkg, iso, gba], C, ImportMode.Move, ct: TestContext.Current.CancellationToken, folders: folders);

        plan.Single(i => i.Source == pkg).Destination.Should().Be(Path.Combine(C, "PlayStation 4", "game.pkg"));
        plan.Single(i => i.Source == iso).Destination.Should().Be(Path.Combine(D, "PlayStation 2", "game.iso"));
        var none = plan.Single(i => i.Source == gba);
        none.WillChange.Should().BeFalse();
        none.Skip.Should().Be("No library folder holds Game Boy Advance");
    }

    [Fact]
    public void AFolderWithoutAConsoleList_OrNotALibraryFolderYet_HoldsEverything()
    {
        var gba = File("game.gba");
        var other = Path.Combine(_dir, "Other");

        Import().Plan([gba], C, ImportMode.Move, ct: TestContext.Current.CancellationToken, folders: [new LibraryFolder(C)])
            .Single().Destination.Should().Be(Path.Combine(C, "Game Boy Advance", "game.gba"));
        Import().Plan([gba], other, ImportMode.Move, ct: TestContext.Current.CancellationToken, folders: [new LibraryFolder(C, ["PS4"])])
            .Single().Destination.Should().Be(Path.Combine(other, "Game Boy Advance", "game.gba"));
    }

    [Fact]
    public void SameDrive_SendsEachItemToTheLibraryFolderOnItsOwnDrive_AndNeverAcross()
    {
        var pkg = File("game.pkg");
        var iso = File("game.iso");
        var otherDrive = OperatingSystem.IsWindows() ? @"Q:\Library" : "/mnt/other/Library";
        IReadOnlyList<LibraryFolder> folders = [new(otherDrive), new(C, ["PS4"], "RomManager")];

        var plan = Import().Plan([pkg, iso], null, ImportMode.Move, ct: TestContext.Current.CancellationToken, folders: folders, sameDrive: true);

        plan.Single(i => i.Source == pkg).Destination.Should().Be(Path.Combine(C, "RomManager", "PlayStation 4", "game.pkg"));
        var iso0 = plan.Single(i => i.Source == iso);
        iso0.WillChange.Should().BeFalse("only a folder on another drive holds PS2");
        iso0.Skip.Should().Be("No library folder on this drive holds PlayStation 2");
    }

    [Fact]
    public void TheDefaultSubfolder_AppliesToEveryFolder_UnlessOneHasItsOwn()
    {
        var settings = new AvaloniaUI.Utils.Settings { LibraryFolders = [C, D, "E:\\"], DefaultLibrarySubfolder = "RomManager" };
        settings.LibraryFolderSubfolders[D] = "";
        settings.LibraryFolderSubfolders["E:\\"] = "Games";

        settings.LibraryFolderList().Select(f => f.Root).Should().Equal(
            Path.Combine(C, "RomManager"), D, Path.Combine("E:\\", "Games"));

        settings.DefaultLibrarySubfolder = "";
        settings.LibraryFolderList()[0].Root.Should().Be(C, "an empty default: the folder itself");
    }

    [Fact]
    public void SettingsFromBeforeTheDefault_KeepTheirFoldersWhereTheyAre()
    {
        var settings = new AvaloniaUI.Utils.Settings { LibraryFolders = [C, D] };

        settings.MigrateLibrarySubfolders().Should().BeTrue();
        settings.MigrateLibrarySubfolders().Should().BeFalse("once");

        settings.LibraryFolderList().Select(f => f.Root).Should().Equal(C, D);
        settings.LibraryFolders.Add("E:\\");
        settings.LibraryFolderList()[2].Root.Should().Be(Path.Combine("E:\\", "RomManager"), "a new folder gets the default");
    }

    [Fact]
    public void TheSettingsRow_FollowsTheDefault_OrItsOwnSubfolder()
    {
        var def = "RomManager";
        var row = new LibraryFolderRow(new LibraryFolder(C), usesDefault: true, () => def);
        row.ToFolder().Root.Should().Be(Path.Combine(C, "RomManager"));

        def = "";
        row.ToFolder().Root.Should().Be(C);

        row.UseDefault = false;
        row.Subfolder = "Mine";
        row.ToFolder().Root.Should().Be(Path.Combine(C, "Mine"));
    }

    private string FileAt(string relative)
    {
        var path = Path.Combine(_dir, "incoming", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public void AFolderMixingConsoles_IsLookedInto_AndAOneGameFolderStaysWhole()
    {
        var gameFolder = Path.Combine(_dir, "incoming", "Games", "PS2", "Game 1");
        FileAt(Path.Combine("Games", "PS2", "Game 1", "game 1.iso"));
        FileAt(Path.Combine("Games", "PS2", "Game 1", "game 1-disc2.iso"));
        FileAt(Path.Combine("Games", "PS4", "a.pkg"));
        FileAt(Path.Combine("Games", "PS4", "b.pkg"));
        var deep = FileAt(Path.Combine("Games", "GBA", "x", "y", "z", "deep.gba"));
        FileAt(Path.Combine("Games", "GBA", "x", "y", "z", "deep2.gba"));
        FileAt(Path.Combine("Games", "readme.txt"));

        var plan = Import().Plan([Path.Combine(_dir, "incoming", "Games")], C, ImportMode.Move, ct: TestContext.Current.CancellationToken);

        // A folder of one game (two discs) moves whole; a folder of several games is broken into them.
        plan.Where(i => i.WillChange).Select(i => (Path.GetFileName(i.Source), i.Console!.Id)).Should().BeEquivalentTo([
            ("PS2", "PS2"), ("a.pkg", "PS4"), ("b.pkg", "PS4"), ("deep.gba", "GBA"), ("deep2.gba", "GBA"),
        ]);
        plan.Should().NotContain(i => i.Source == gameFolder);
        Directory.Exists(Path.GetDirectoryName(deep)).Should().BeTrue();
    }

    [Fact]
    public void WhatIsInALibraryConsoleFolder_IsNotImportedAgain()
    {
        var inLibrary = Path.Combine(C, "PlayStation 4", "a.pkg");
        Directory.CreateDirectory(Path.GetDirectoryName(inLibrary)!);
        System.IO.File.WriteAllText(inLibrary, "x");
        var iso = File("game.iso");

        var plan = Import().Plan([.. LibraryImport.Entries(C), iso], C, ImportMode.Move, ct: TestContext.Current.CancellationToken, folders: [new LibraryFolder(C)]);

        plan.Single(i => i.Source == Path.Combine(C, "PlayStation 4")).Skip.Should().Be("Already in the library");
        plan.Single(i => i.Source == iso).WillChange.Should().BeTrue();
    }

    [Fact]
    public void AMove_RemovesTheFoldersItLeftEmpty_UpToThePickedOne_AndUndoNeedsNothingElse()
    {
        var picked = Path.Combine(_dir, "incoming", "dump");
        var gba = FileAt(Path.Combine("dump", "a", "b", "game.gba"));
        Directory.CreateDirectory(Path.Combine(picked, "a", "empty"));
        var other = FileAt(Path.Combine("dump", "keep", "notes.txt"));
        var plan = Import().Plan([gba], C, ImportMode.Move, ct: TestContext.Current.CancellationToken);

        var result = LibraryImport.Execute(plan, ImportMode.Move, null, TestContext.Current.CancellationToken, removeEmptied: [picked], keep: [C]);

        result.Done.Should().Be(1);
        Directory.Exists(Path.Combine(picked, "a")).Should().BeFalse("only empty folders were left in it");
        System.IO.File.Exists(other).Should().BeTrue();
        Directory.Exists(picked).Should().BeTrue("it still holds a file");
        result.RemovedFolders.Should().Contain(Path.Combine(picked, "a", "b"));

        RomOperationService.ApplyRestorePlan(result.Undo, TestContext.Current.CancellationToken);
        System.IO.File.Exists(gba).Should().BeTrue();
    }

    [Fact]
    public void ASubfolder_HoldsTheConsoleFolders()
    {
        var pkg = File("game.pkg");
        var iso = File("game.iso");
        IReadOnlyList<LibraryFolder> folders = [new(C, ["PS4"], "RomManager"), new(D, ["PS2"])];

        var plan = Import().Plan([pkg, iso], C, ImportMode.Move, ct: TestContext.Current.CancellationToken, folders: folders);

        plan.Single(i => i.Source == pkg).Destination.Should().Be(Path.Combine(C, "RomManager", "PlayStation 4", "game.pkg"));
        plan.Single(i => i.Source == iso).Destination.Should().Be(Path.Combine(D, "PlayStation 2", "game.iso"));
        new LibraryFolder(C, null, "RomManager").ConsoleFolder(Ps4Console).Should().Be(Path.Combine(C, "RomManager", "PlayStation 4"));
    }

    [Fact]
    public void RemovingEmptyConsoleFolders_KeepsTheOnesWithFiles_AndOtherFolders()
    {
        LibraryFolder library = new(C, ["PS4"], "RomManager");
        LibraryFolderMaintenance.CreateConsoleFolders([library], [Ps4Console, Ps2Console, GbaConsole]).Should().Be(1, "it holds PS4 only");
        Directory.CreateDirectory(Path.Combine(library.ConsoleFolder(Ps2Console), "empty", "deeper"));
        var kept = Path.Combine(library.ConsoleFolder(GbaConsole), "sub", "game.gba");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        System.IO.File.WriteAllText(kept, "x");
        var notAConsole = Directory.CreateDirectory(Path.Combine(library.Root, "Notes")).FullName;

        var (removed, error) = LibraryFolderMaintenance.RemoveEmptyConsoleFolders([library], [Ps4Console, Ps2Console, GbaConsole]);

        error.Should().BeNull();
        removed.Should().Be(2);
        Directory.Exists(library.ConsoleFolder(Ps4Console)).Should().BeFalse();
        Directory.Exists(library.ConsoleFolder(Ps2Console)).Should().BeFalse("only empty folders were in it");
        System.IO.File.Exists(kept).Should().BeTrue();
        Directory.Exists(notAConsole).Should().BeTrue("only console folders are touched");

        Directory.Delete(notAConsole);
        System.IO.File.Delete(kept);
        LibraryFolderMaintenance.RemoveEmptyConsoleFolders([library], [GbaConsole]).Removed.Should().Be(2, "the RomManager folder goes once empty");
        Directory.Exists(library.Root).Should().BeFalse();
        Directory.Exists(C).Should().BeTrue();
    }

    [Fact]
    public void TheSettingsRow_TicksAreTheFoldersConsoles_AndNoTickMeansAll()
    {
        var row = new LibraryFolderRow(new LibraryFolder(C, ["PS4"]));
        row.AllConsoles.Should().BeFalse();
        row.ToFolder().Consoles.Should().Equal("PS4");

        foreach (var choice in row.Choices) choice.IsChecked = false;
        row.ToFolder().Consoles.Should().BeNull("a folder never holds no console");

        row.Choices[0].IsChecked = true;
        row.AllConsoles = true;
        row.ToFolder().Consoles.Should().BeNull();
    }
}

/// <summary>Rename must not touch folders whose name is how the console finds the title.</summary>
public sealed class KeepFolderNameTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("keep").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private PSVitaGame VitaGame(string relativeFolder)
    {
        var sfo = Path.Combine(_dir, relativeFolder, "sce_sys", "param.sfo");
        Directory.CreateDirectory(Path.GetDirectoryName(sfo)!);
        File.WriteAllText(sfo, "x");
        var game = new PSVitaGame { TitleID = "PCSE00421", Path = sfo, IsFolderFormat = true };
        game.AddTitleName("Get Off My Lawn!");
        return game;
    }

    [Theory]
    [InlineData("app/PCSE00421", true)]
    [InlineData("patch/PCSE00421", true)]
    [InlineData("addcont/PCSA00003/SSDLC0000000001", true)]
    [InlineData("Vita dumps/Get Off My Lawn", false)]
    public void VitaFolders_InTheInstalledLayout_KeepTheirName(string folder, bool keeps) =>
        ((IFolderLayout)new PSVitaGame()).KeepsFolderName(Path.Combine(_dir, folder)).Should().Be(keeps);

    [Fact]
    public async Task Rename_PutsAVitaAppFolderInANamedGameFolder_KeepingItsName_AndRenamesALooseDump()
    {
        var installed = VitaGame(Path.Combine("app", "PCSE00421"));
        var loose = VitaGame(Path.Combine("dumps", "lawn"));

        var results = await FileRenamer.RenameFilesAsync([installed, loose], "{TitleName}", null,
            TestContext.Current.CancellationToken);

        results.Should().OnlyContain(r => r.Success);
        RomUtils.GetRomBaseFolder(installed).Should().Be(Path.Combine(_dir, "Get Off My Lawn! [PCSE00421]", "app", "PCSE00421"),
            "the template has no title ID: it is added, so the game folder is found again");
        Directory.Exists(Path.Combine(_dir, "app")).Should().BeFalse();
        Directory.Exists(Path.Combine(_dir, "dumps", "Get Off My Lawn!")).Should().BeTrue();

        // Renaming again renames the game folder; the layout folder inside keeps its name.
        await FileRenamer.RenameFilesAsync([installed], "[{TitleID}] {TitleName}", null, TestContext.Current.CancellationToken);
        RomUtils.GetRomBaseFolder(installed).Should().Be(Path.Combine(_dir, "[PCSE00421] Get Off My Lawn!", "app", "PCSE00421"));
    }
}
