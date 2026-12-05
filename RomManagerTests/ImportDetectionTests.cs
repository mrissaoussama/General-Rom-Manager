using System.Buffers.Binary;
using System.Text;
using AwesomeAssertions;
using RomManagerShared.Base;
using RomManagerShared.Base.Library;
using RomManagerShared.Interfaces;
using RomManagerShared.PS3.Parsers;
using RomManagerShared.PSP.Parsers;
using RomManagerShared.PSVita.Parsers;
using RomManagerShared.Utils.PKGUtils;

namespace RomManagerTests;

/// <summary>
/// "Add to library" on a drive of PS4/Vita packages and Vita game folders: no Xbox 360 from files without an extension,
/// no "PS3 or PSP" for Vita packages, title IDs in names decide what headers cannot.
/// </summary>
public sealed class ImportDetectionTests : IDisposable
{
    [TitleIdPrefixes("CUSA")] private sealed class Ps4;
    [TitleIdPrefixes("PCSE", "PCSA", "PCSG")] private sealed class Vita;
    [TitleIdPrefixes("BLUS")] private sealed class Ps3;
    private sealed class Xbox360;

    private static readonly ConsoleDescriptor Ps4Console = new(typeof(Ps4), "PS4", "PlayStation 4");
    private static readonly ConsoleDescriptor VitaConsole = new(typeof(Vita), "PSVita", "PS Vita");
    private static readonly ConsoleDescriptor Ps3Console = new(typeof(Ps3), "PS3", "PlayStation 3");
    private static readonly ConsoleDescriptor XboxConsole = new(typeof(Xbox360), "Xbox360", "Xbox 360");

    private readonly string _dir = Directory.CreateTempSubdirectory("detect").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    // Header checks as the real parsers do them: PS4 "\x7FCNT", Vita/PS3 by package content type, Xbox "CON ".
    private static LibraryImport Import() => new([Ps4Console, VitaConsole, Ps3Console, XboxConsole],
        new Dictionary<Type, IReadOnlyCollection<string>>
        {
            [typeof(Ps4)] = ["pkg"],
            [typeof(Vita)] = ["pkg", "vpk", "sfo"],
            [typeof(Ps3)] = ["pkg", "sfo"],
            [typeof(Xbox360)] = ["", "stfs"],
        },
        (console, path, header) => console == typeof(Ps4) ? header.Length >= 4 && header[..4].SequenceEqual("\x7FCNT"u8)
            : console == typeof(Vita) ? Path.GetExtension(path) is ".vpk" or ".sfo" || new PSVitaPKGRomParser().CanParse(path, header)
            : console == typeof(Ps3) ? Path.GetExtension(path) == ".sfo" || new PS3PKGRomParser().CanParse(path, header)
            : header.Length >= 4 && header[..4].SequenceEqual("CON "u8));

    private string Write(string relative, byte[] content)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string Folder(string relative) => Directory.CreateDirectory(Path.Combine(_dir, relative)).FullName;

    /// <summary>A "\x7FPKG" header with one metadata entry: the content type.</summary>
    internal static byte[] Pkg3(ushort type, uint contentType, string contentId)
    {
        var h = new byte[0x200];
        BinaryPrimitives.WriteUInt32BigEndian(h, 0x7F504B47);
        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(4), 0x8000);
        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(6), type);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(8), 0xC0);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(0xC), 1);
        Encoding.ASCII.GetBytes(contentId).CopyTo(h, 0x30);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(0xC0), 2);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(0xC4), 4);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(0xC8), contentType);
        return h;
    }

    [Fact]
    public void PackageHeaders_TellVitaPspAndPs3Apart()
    {
        PsnPkgReader.PlatformOf(Pkg3(2, 0x15, "UP0102-PCSE00005_00-0000000000000000")).Should().Be(PsnPlatform.PSV);
        PsnPkgReader.PlatformOf(Pkg3(2, 0x16, "UP0102-PCSE00005_00-0000000000000000")).Should().Be(PsnPlatform.PSV);
        PsnPkgReader.PlatformOf(Pkg3(2, 0x7, "UP0001-ULUS00001_00-0000000000000000")).Should().Be(PsnPlatform.PSP);
        PsnPkgReader.PlatformOf(Pkg3(1, 0x4, "UP0001-BLUS00001_00-0000000000000000")).Should().Be(PsnPlatform.PS3);
        PsnPkgReader.PlatformOf("\x7FCNT"u8.ToArray().Concat(new byte[0x200]).ToArray()).Should().Be(PsnPlatform.Unknown);

        var vita = Pkg3(2, 0x16, "UP0102-PCSE00005_00-0000000000000000");
        new PSVitaPKGRomParser().CanParse("a.pkg", vita).Should().BeTrue();
        new PSPPKGRomParser().CanParse("a.pkg", vita).Should().BeFalse();
        new PS3PKGRomParser().CanParse("a.pkg", vita).Should().BeFalse();
    }

    [Fact]
    public void AVitaGameFolder_IsVita_NotXbox360FromItsFilesWithoutExtension()
    {
        var game = Folder("PCSE01111");
        Write(@"PCSE01111/sce_sys/keystone", [1, 2, 3, 4]);
        Write(@"PCSE01111/sce_pfs/pflist", [5, 6, 7, 8]);
        Write(@"PCSE01111/sce_sys/clearsign", [9, 9, 9, 9]);

        Import().Plan([game], null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken).Should().ContainSingle().Which.Console.Should().Be(VitaConsole);
    }

    [Fact]
    public void FilesWithoutExtension_CountOnlyWhenTheirHeaderMatches()
    {
        var folder = Folder("misc");
        Write(@"misc/keystone", [1, 2, 3, 4]);
        Write(@"misc/pflist", [5, 6, 7, 8]);

        Import().Plan([folder], null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken).Single().Skip.Should().NotBeNull();

        var live = Folder("live");
        Write(@"live/4D5307E6", [.. "CON "u8, 0, 0]);
        Import().Plan([live], null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken).Single().Console.Should().Be(XboxConsole);
    }

    [Fact]
    public void AVitaUx0Folder_IsVita_ByTheTitleIdsInside()
    {
        var app = Folder("app");
        Write(@"app/PCSE00421/eboot.bin", [1]);
        Write(@"app/PCSG00666/eboot.bin", [1]);
        Write(@"app/DirectoriesInX.csv", [1]);

        Import().Plan([app], null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken).Single().Console.Should().Be(VitaConsole);
    }

    [Fact]
    public async Task AnotherConsolesPackage_IsNotListedAsNotRecognised()
    {
        // A Vita library folder that also holds PS4 packages: the Vita's pkg parser rules them out by their header.
        var executor = new RomManagerShared.RomParserExecutor<RomManagerShared.PSVita.PSVitaConsole>([new PSVitaPKGRomParser()]);
        var ps4 = Write("UP9000-CUSA00900_00-SPDLCMESSENGER00.pkg", [.. "CNT"u8, .. new byte[64]]);
        var garbage = Write("garbage.pkg", [0xBD, 0xC4, 0x70, 0x42]);

        (await executor.ParseAsync(ps4, TestContext.Current.CancellationToken)).OtherConsole.Should().BeTrue();
        (await executor.ParseAsync(garbage, TestContext.Current.CancellationToken)).OtherConsole
            .Should().BeFalse("a damaged package could be this console's: it stays not recognised");
    }

    [Fact]
    public void Packages_GoToTheirConsole_AndAnUnreadablePackageFollowsTheTitleIdInItsName()
    {
        var vita = Write("UP0102-PCSE00005_00-00111COSPACARGAA.pkg", Pkg3(2, 0x16, "UP0102-PCSE00005_00-00111COSPACARGAA"));
        var ps4 = Write("UP9000-CUSA00900_00-SPDLCMESSENGER00.pkg", [.. "\x7FCNT"u8, .. new byte[64]]);
        var broken = Write("CUSA08014_v1.00-[DLPSGAME.COM].pkg", [0xBD, 0xC4, 0x70, 0x42, 0xA2, 0x27, 0xE7, 0xB3]);
        var nameless = Write("garbage.pkg", [0xBD, 0xC4, 0x70, 0x42]);

        var plan = Import().Plan([vita, ps4, broken, nameless], null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken);

        plan.Single(i => i.Source == vita).Console.Should().Be(VitaConsole);
        plan.Single(i => i.Source == ps4).Console.Should().Be(Ps4Console);
        plan.Single(i => i.Source == broken).Console.Should().Be(Ps4Console);
        var unknown = plan.Single(i => i.Source == nameless);
        unknown.Console.Should().BeNull();
        unknown.Skip.Should().Be("Not a ROM format");
    }

    [Fact]
    public void TitleIdsInNames_AreFoundInTheUsualSpellings_AndPrefixesTwoConsolesClaimDecideNothing()
    {
        var owners = ConsoleDetector.TitleIdOwners([typeof(Ps4), typeof(Vita), typeof(Ps3)]);

        ConsoleDetector.FromName("[GamesMega.Net]DengekiBunkoFightingClimax[PCSG00758_V2.0].vpk", owners).Should().Be(typeof(Vita));
        ConsoleDetector.FromName("CUSA-00190 Killzone.pkg", owners).Should().Be(typeof(Ps4));
        ConsoleDetector.FromName("PCSE003.vpk", owners).Should().BeNull();
        ConsoleDetector.FromName("XPCSE00005", owners).Should().BeNull();
        ConsoleDetector.FromName("PCSE00005 and CUSA00190", owners).Should().BeNull();
        ConsoleDetector.FromName("AMTR01693.vpk", owners).Should().BeNull();

        ConsoleDetector.TitleIdOwners([typeof(Ps4), typeof(SamePrefix)]).Should().NotContainKey("CUSA");
    }

    [TitleIdPrefixes("CUSA")] private sealed class SamePrefix;

    [Fact]
    public void Plan_ReportsEachItemAsItIsPlanned_AndLeavesOutSystemFolders()
    {
        Folder("$RECYCLE.BIN");
        Folder("System Volume Information");
        Write("a.vpk", [1]);
        Write("b.vpk", [1]);
        var reports = new List<ImportProgress>();

        var plan = Import().Plan(LibraryImport.Entries(_dir), null, ImportMode.KeepInPlace, new SyncProgress(reports.Add), TestContext.Current.CancellationToken);

        plan.Should().HaveCount(2);
        reports.Select(r => (r.Done, r.Total)).Should().Equal((1, 2), (2, 2));
        reports[^1].Last.Should().Be(plan[^1]);
    }

    private sealed class SyncProgress(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }
}

/// <summary>Parsers that take files without an extension (or a common one) claim only their own paths (IPathFilter).</summary>
public sealed class PathFilterTests
{
    [Theory]
    [InlineData(@"Content/0000000000000000/4D5307E6/00007000/0A1B2C3D4E5F60718293A4B5C6D7E8F901234567AB", true)]
    [InlineData(@"Xbox/Halo/4D5307E6/000D0000/Halo Arcade", true)]
    [InlineData(@"Games/0A1B2C3D4E5F60718293A4B5C6D7E8F901234567AB", true)]
    [InlineData(@"Games/Halo 3.stfs", true)]
    [InlineData(@"PS Vita/app/PCSE01111/sce_sys/keystone", false)]
    [InlineData(@"PS Vita/app/PCSE01111/sce_pfs/pflist", false)]
    [InlineData(@"Content/0000000000000000/4D5307E6/00007000/0A1B.data/Data0000", false)]
    public void Xbox360Packages_AreClaimedByNameOrPlace(string path, bool claimed) =>
        new RomManagerShared.Xbox360.Parsers.Xbox360StfsParser().Claims(Path.Combine("root", path)).Should().Be(claimed);

    [Theory]
    [InlineData(@"app/PCSE00421/sce_sys/param.sfo", true)]
    [InlineData(@"patch/PCSE00534/param.sfo", false)]
    [InlineData(@"patch/PCSE00222/psp2/package/param.sfo", false)]
    public void VitaFolders_AreClaimedBySceSysParamSfoOnly(string path, bool claimed) =>
        new PSVitaFolderRomParser().Claims(Path.Combine("root", path)).Should().Be(claimed);

    [Theory]
    [InlineData(@"Game/code/app.xml", true)]
    [InlineData(@"Battlefield 1/Data/settings.xml", false)]
    [InlineData(@"Game/meta/app.xml", false)]
    public void WiiUXml_OnlyAGamesCodeAppXml(string path, bool claimed) =>
        new RomManagerShared.WiiU.Parsers.WiiUXmlParser().Claims(Path.Combine("root", path)).Should().Be(claimed);

    [Theory]
    [InlineData(@"Okami/SLUS_211.15", true)]
    [InlineData(@"Android/data/cache.01", false)]
    [InlineData(@"Okami.iso", true)]
    public void PS2BootFiles_AreClaimedByTheirSerialName(string path, bool claimed) =>
        new RomManagerShared.PS2.Parsers.PS2RomParser().Claims(Path.Combine("root", path)).Should().Be(claimed);

    [Fact]
    public void PcGamesWadAndVpkFiles_AreNotWiiOrVitaFiles()
    {
        byte[] wiiWad = [0, 0, 0, 0x20, (byte)'I', (byte)'s', 0, 0];
        byte[] doomWad = [.. "IWAD"u8, 0, 0, 0, 0];
        new RomManagerShared.Wii.Parsers.WiiWadRomParser().CanParse("a.wad", wiiWad).Should().BeTrue();
        new RomManagerShared.Wii.Parsers.WiiWadRomParser().CanParse("doom.wad", doomWad).Should().BeFalse();

        byte[] zip = [0x50, 0x4B, 0x03, 0x04, 0, 0];
        byte[] valve = [0x34, 0x12, 0xAA, 0x55, 0, 0];
        new PSVitaVPKRomParser().CanParse("game.vpk", zip).Should().BeTrue();
        new PSVitaVPKRomParser().CanParse("pak01_dir.vpk", valve).Should().BeFalse();
    }

    [Fact]
    public void TheExecutor_AppliesPathFilters()
    {
        var executor = new RomManagerShared.RomParserExecutor<RomManagerShared.Xbox360.Xbox360Console>(
            [new RomManagerShared.Xbox360.Parsers.Xbox360StfsParser()]);
        executor.Claims(Path.Combine("x", "sce_sys", "keystone")).Should().BeFalse();
        executor.MightParse(Path.Combine("x", "sce_sys", "keystone"), "CON "u8).Should().BeFalse();
        executor.Claims(Path.Combine("x", "4D5307E6", "00000002", "dlc")).Should().BeTrue();
        executor.Claims("game.iso").Should().BeFalse();
    }
}

public sealed class AddToLibraryViewModelTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("plan").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    // Regression: the second plan cancelled the first one's disposed CancellationTokenSource (unobserved exception).
    [Fact]
    public async Task PlanningAgain_AfterOrDuringAPlan_DoesNotThrow()
    {
        var file = Path.Combine(_dir, "a.vpk");
        File.WriteAllBytes(file, [1]);
        var import = new LibraryImport([new ConsoleDescriptor(typeof(PathFilterTests), "Vita", "PS Vita")],
            new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(PathFilterTests)] = ["vpk"] });
        var vm = new AvaloniaUI.ViewModels.AddToLibraryViewModel(import, [_dir]);
        vm.Sources.Add(file);

        await vm.RebuildAsync();
        await vm.RebuildAsync();
        await Task.WhenAll(vm.RebuildAsync(), vm.RebuildAsync());

        vm.Plan.Should().ContainSingle().Which.Console!.Id.Should().Be("Vita");
        vm.IsPlanning.Should().BeFalse();
    }

    private LibraryImport VitaImport() => new([new ConsoleDescriptor(typeof(PathFilterTests), "Vita", "PS Vita")],
        new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(PathFilterTests)] = ["vpk"] });

    // Several folders are searched at once; one added while another runs joins it, and removing one drops its items.
    [Fact]
    public Task FoldersAdded_AreSearchedTogether_AndCanBeRemoved() => HeadlessSession.Instance.Dispatch(async () =>
    {
        var a = Directory.CreateDirectory(Path.Combine(_dir, "a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_dir, "b")).FullName;
        File.WriteAllBytes(Path.Combine(a, "one.vpk"), [1]);
        File.WriteAllBytes(Path.Combine(b, "two.vpk"), [1]);
        var vm = new AvaloniaUI.ViewModels.AddToLibraryViewModel(VitaImport(), [Path.Combine(_dir, "lib")]);

        var first = vm.UseFoldersAsync([a]);
        var second = vm.UseFoldersAsync([b, Path.Combine(a, "one.vpk")]); // a's file: already picked through a
        await Task.WhenAll(first, second);

        vm.Picked.Select(p => p.Label).Should().Equal(a, b);
        vm.Plan.Select(i => Path.GetFileName(i.Source)).Should().BeEquivalentTo(["one.vpk", "two.vpk"]);
        vm.IsPlanning.Should().BeFalse();

        vm.RemoveCommand.Execute(vm.Picked[0]);
        vm.Plan.Should().ContainSingle().Which.Source.Should().EndWith("two.vpk");
        vm.SourceFolders.Should().Equal(b);
        vm.SourceFolder.Should().Be(b);
    }, TestContext.Current.CancellationToken);

    // Rows have a tick box: an unticked one is left out of the import, the header box ticks or unticks them all.
    [Fact]
    public Task UntickedRows_AreLeftOut_AndTheHeaderBoxTicksAll() => HeadlessSession.Instance.Dispatch(async () =>
    {
        var a = Directory.CreateDirectory(Path.Combine(_dir, "a")).FullName;
        File.WriteAllBytes(Path.Combine(a, "one.vpk"), [1]);
        File.WriteAllBytes(Path.Combine(a, "two.vpk"), [1]);
        var vm = new AvaloniaUI.ViewModels.AddToLibraryViewModel(VitaImport(), [Path.Combine(_dir, "lib")]);
        await vm.UseFoldersAsync([a]);
        vm.AllChecked.Should().BeTrue();

        vm.Rows.Single(r => r.Source == "one.vpk").IsChecked = false;

        vm.AllChecked.Should().BeNull();
        vm.Selected.Should().ContainSingle().Which.Source.Should().EndWith("two.vpk");
        await vm.RebuildAsync(); // planned again: the choice stays
        vm.Selected.Should().ContainSingle();
        vm.Rows.Single(r => r.Source == "one.vpk").IsChecked.Should().BeFalse();

        vm.AllChecked = false;
        vm.Selected.Should().BeEmpty();
        vm.ConfirmCommand.CanExecute(null).Should().BeFalse();
        vm.AllChecked = true;
        vm.Selected.Should().HaveCount(2);
    }, TestContext.Current.CancellationToken);

    [Fact]
    public void TheSkipList_SkipsNamesAnywhereAndPathsWithWhatIsInThem()
    {
        var backups = Path.Combine(_dir, "Backups");
        var skip = new FolderSkipList(["Program Files", "  ", backups]);
        skip.Entries.Should().Equal("Program Files", backups);
        skip.Skips(Path.Combine(_dir, "Program Files")).Should().BeTrue();
        skip.Skips(_dir, "program files").Should().BeTrue();
        skip.Skips(Path.Combine(backups, "old")).Should().BeTrue();
        skip.Skips(_dir, "Backups").Should().BeTrue();
        skip.Skips(Path.Combine(_dir, "Games")).Should().BeFalse();
    }

    [Fact]
    public void FoldersOnTheSkipList_AreNotLookedInto()
    {
        var games = Directory.CreateDirectory(Path.Combine(_dir, "Games")).FullName;
        var tools = Directory.CreateDirectory(Path.Combine(games, "Tools", "deep")).FullName;
        var hidden = Directory.CreateDirectory(Path.Combine(_dir, "Hidden")).FullName;
        File.WriteAllBytes(Path.Combine(games, "a.vpk"), [1]);
        File.WriteAllBytes(Path.Combine(tools, "b.vpk"), [1]);
        File.WriteAllBytes(Path.Combine(hidden, "c.vpk"), [1]);
        var import = VitaImport();
        import.Excluded = ["Tools", hidden];

        var plan = import.Plan(LibraryImport.Entries(_dir), null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken);

        plan.Should().Contain(i => i.Source == hidden && i.Skip == LibraryImport.ExcludedReason);
        plan.Should().Contain(i => i.Source == games && i.WillChange);
        LibraryImport.DefaultExcludedFolders.Should().Contain("Program Files");
    }
}

// Regression: an import of whole drives moved Documents, Downloads, ROM folders and SQL Server databases into console
// folders.
public sealed class ImportSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("safety").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static LibraryImport Import() => new([new ConsoleDescriptor(typeof(ImportSafetyTests), "Vita", "PS Vita")],
        new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(ImportSafetyTests)] = ["vpk"] });

    private string Write(string relative, int size)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private IReadOnlyList<ImportItem> PlanAll(LibraryImport import) =>
        import.Plan(LibraryImport.Entries(_dir), null, ImportMode.KeepInPlace, ct: TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("", true)]
    [InlineData("Users", true)]
    [InlineData("Users/someone", true)]
    [InlineData("Users/someone/Documents", true)]
    [InlineData("Users/someone/Downloads", true)]
    [InlineData("Downloads", true)]
    [InlineData("Users/someone/Downloads/Game", false)]
    [InlineData("Games/Switch", false)]
    public void PersonalFolders_AreRecognisedOnAnyDrive(string relative, bool personal)
    {
        var root = Path.GetPathRoot(_dir)!;
        LibraryImport.IsPersonalFolder(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))).Should().Be(personal);
    }

    [Fact]
    public void AFolderOfOtherFilesWithOneGame_IsNotMovedWhole()
    {
        Write("Stuff/movie.mkv", 200_000);
        Write("Stuff/game.vpk", 1_000);
        Write("Game/game.vpk", 200_000);
        Write("Game/readme.txt", 1_000);

        var plan = PlanAll(Import());

        // The folder of other files stays; the game in it is added on its own.
        plan.Should().NotContain(i => i.Source.EndsWith("Stuff"));
        plan.Should().Contain(i => i.Source.EndsWith(Path.Combine("Stuff", "game.vpk")) && i.WillChange);
        plan.Should().Contain(i => i.Source.EndsWith("Game") && i.WillChange);
    }

    [Fact]
    public void AFolderThatHoldsAProtectedOne_IsBrokenDown()
    {
        var roms = Path.Combine(_dir, "Lib", "Roms", "Vita");
        var game = Write("Lib/Roms/Vita/game.vpk", 1_000);
        var import = Import();
        import.Protected = [roms];

        var plan = PlanAll(import);

        plan.Should().ContainSingle().Which.Source.Should().Be(game);
        import.IsProtected(Path.Combine(_dir, "Lib")).Should().BeTrue();
        import.IsProtected(Path.Combine(roms, "Other")).Should().BeFalse();
    }

    [Fact]
    public void OneTitleIdAmongManyFiles_DoesNotMakeTheFolderThatConsoles()
    {
        var owners = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase) { ["PCSE"] = typeof(ImportSafetyTests) };
        Write("Downloads2/PCSE00880.vpk", 10);
        foreach (var name in new[] { "a.txt", "b.pdf", "c.zip", "d.exe" }) Write("Downloads2/" + name, 10);
        Write("ux0/app/PCSE00880/eboot.bin", 10);
        Write("ux0/app/PCSE01179/eboot.bin", 10);

        ConsoleDetector.FromFolderNames(Path.Combine(_dir, "Downloads2"), owners).Should().BeNull();
        ConsoleDetector.FromFolderNames(Path.Combine(_dir, "ux0", "app"), owners).Should().Be(typeof(ImportSafetyTests));
    }

    [Fact]
    public void SqlServerMdfFiles_AreNotSaturnImages()
    {
        var saturn = new RomManagerShared.SegaSaturn.Parsers.SegaSaturnRomParser();
        var extensions = new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(ImportSafetyTests)] = ["mdf"] };
        var sql = Write("db.mdf", 0x2000);
        var image = Path.Combine(_dir, "game.mdf");
        File.WriteAllBytes(image, [.. "SEGA SEGASATURN "u8, .. new byte[0x200]]);
        ConsoleDetector.HeaderCheck check = (_, path, header) => saturn.CanParse(path, header);

        ConsoleDetector.Rank([sql], extensions, check).Should().BeEmpty();
        ConsoleDetector.Rank([image], extensions, check).Should().ContainSingle();
    }

    [Fact]
    public void MovingAPersonalFolder_IsRefusedAtTheLastStep()
    {
        var root = Path.GetPathRoot(_dir)!;
        var item = new ImportItem(Path.Combine(root, "Users", "nobody-here", "Documents"), true, [],
            new ConsoleDescriptor(typeof(ImportSafetyTests), "Vita", "PS Vita"), Path.Combine(_dir, "PS Vita", "Documents"), null);

        var result = LibraryImport.Execute([item], ImportMode.Move, null, TestContext.Current.CancellationToken);

        result.Failed.Should().ContainSingle().Which.Error.Should().Contain("personal files");
    }

    [Fact]
    public void EachConsolesFolder_PrefersTheRomsDrive_AndKeepsWhatIsAlreadyIn()
    {
        var a = Directory.CreateDirectory(Path.Combine(_dir, "A")).FullName;
        var b = Path.Combine(_dir, "B");
        var inB = Path.Combine(b, "x", "game.vpk");

        AvaloniaUI.ViewModels.ConsoleViewModelBase.TargetFor(inB, [a, b], sameDriveOnly: false).Should().Be(b);
        AvaloniaUI.ViewModels.ConsoleViewModelBase.TargetFor(Path.Combine(_dir, "loose.vpk"), [b, a], sameDriveOnly: true).Should().Be(a);
        AvaloniaUI.ViewModels.ConsoleViewModelBase.TargetFor(inB, [], sameDriveOnly: false).Should().BeNull();
    }
}
