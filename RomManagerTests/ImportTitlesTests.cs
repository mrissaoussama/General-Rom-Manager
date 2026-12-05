using AwesomeAssertions;
using RomManagerShared;
using RomManagerShared.Base;
using RomManagerShared.Base.Library;
using RomManagerShared.PSVita;
using RomManagerShared.PSVita.Parsers;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>"Add to library" with a console stored as title folders (Vita): each title by its param.sfo, into its own named folder.</summary>
public sealed class ImportTitlesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Directory.CreateTempSubdirectory("importtitles").FullName;
    private static readonly ConsoleDescriptor Vita = new(typeof(PSVitaConsole), "PSVita", "PS Vita");
    private readonly RomParserExecutor<PSVitaConsole> _parser = new([new PSVitaFolderRomParser()]);

    public void Dispose() => Directory.Delete(_dir, true);

    private string Src => Path.Combine(_dir, "src");
    private string Library => Path.Combine(_dir, "lib");

    private void Title(string folder, string category, string title, string version, string contentId)
    {
        var sfo = Path.Combine(Src, folder, "sce_sys", "param.sfo");
        Directory.CreateDirectory(Path.GetDirectoryName(sfo)!);
        File.WriteAllBytes(sfo, SfoTestData.Build(("APP_VER", version), ("CATEGORY", category), ("CONTENT_ID", contentId),
            ("PSP2_SYSTEM_VER", 0), ("TITLE", title), ("TITLE_ID", contentId[7..16])));
    }

    private LibraryImport Import() => new([Vita],
        new Dictionary<Type, IReadOnlyCollection<string>> { [typeof(PSVitaConsole)] = ["sfo"] }, claims: (_, path) => _parser.Claims(path))
    {
        FindTitles = (_, folder, picked) => ImportTitles.Find(_parser, folder, picked, Ct),
        TitleFolderName = roms => FileRenamer.GenerateFolderName(roms, FileRenamer.DefaultFolderTemplate),
    };

    private void Layout()
    {
        Title(Path.Combine("app", "PCSE00421"), "gd", "Get Off My Lawn!", "01.00", "UP0001-PCSE00421_00-GAME000000000000");
        Title(Path.Combine("patch", "PCSE00421"), "gp", "Get Off My Lawn!", "01.02", "UP0001-PCSE00421_00-GAME000000000000");
        Title(Path.Combine("addcont", "PCSE00421", "LAWNDLC000000001"), "ac", "Zombie Pack", "01.00", "UP0001-PCSE00421_00-LAWNDLC000000001");
        Directory.CreateDirectory(Path.Combine(Src, "license", "addcont", "PCSE00421", "LAWNDLC000000001"));
        File.WriteAllText(Path.Combine(Src, "license", "addcont", "PCSE00421", "LAWNDLC000000001", "key.rif"), "rif");
    }

    [Fact]
    public void EachTitle_GoesIntoItsOwnNamedFolder_WithItsLayoutAndLicense()
    {
        Layout();

        var plan = Import().Plan([Src], Library, ImportMode.Move, ct: Ct);

        var title = Path.Combine(Library, "PS Vita", "[PCSE00421] Get Off My Lawn! [v01.02] [1 DLC]");
        plan.Where(i => i.WillChange).Select(i => i.Destination).Should().BeEquivalentTo([
            Path.Combine(title, "app", "PCSE00421"),
            Path.Combine(title, "patch", "PCSE00421"),
            Path.Combine(title, "addcont", "PCSE00421", "LAWNDLC000000001"),
            Path.Combine(title, "license", "addcont", "PCSE00421")]);

        LibraryImport.Execute(plan, ImportMode.Move, ct: Ct).Failed.Should().BeEmpty();
        File.Exists(Path.Combine(title, "license", "addcont", "PCSE00421", "LAWNDLC000000001", "key.rif")).Should().BeTrue();
        File.Exists(Path.Combine(title, "patch", "PCSE00421", "sce_sys", "param.sfo")).Should().BeTrue();
    }

    [Fact]
    public void ATitleTheLibraryHasJoinsItsFolder()
    {
        Title(Path.Combine("patch", "PCSE00421"), "gp", "Get Off My Lawn!", "01.02", "UP0001-PCSE00421_00-GAME000000000000");
        var existing = Directory.CreateDirectory(Path.Combine(Library, "PS Vita", "My Lawn [PCSE00421]", "app", "PCSE00421")).Parent!.Parent!.FullName;

        var plan = Import().Plan([Src], Library, ImportMode.Move, ct: Ct);

        plan.Should().ContainSingle(i => i.WillChange).Which.Destination.Should().Be(Path.Combine(existing, "patch", "PCSE00421"));
    }

    [Fact]
    public void ALooseDump_GoesWhereTheConsoleWantsIt()
    {
        Title("Get Off My Lawn (dump)", "gd", "Get Off My Lawn!", "01.00", "UP0001-PCSE00421_00-GAME000000000000");

        var plan = Import().Plan([Src], Library, ImportMode.Move, ct: Ct);

        plan.Should().ContainSingle(i => i.WillChange).Which.Destination.Should().Be(
            Path.Combine(Library, "PS Vita", "[PCSE00421] Get Off My Lawn! [v01.00]", "app", "PCSE00421"));
    }
}
