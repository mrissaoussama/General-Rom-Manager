using System.Buffers.Binary;
using System.Text;
using AwesomeAssertions;
using DiscUtils.Iso9660;
using RomManagerShared.Base;
using RomManagerShared.GameBoyAdvance.Parsers;
using RomManagerShared.Nintendo64.Parsers;
using RomManagerShared.PS1.Parsers;
using RomManagerShared.PS2;
using RomManagerShared.PS2.Parsers;
using RomManagerShared.PS3;
using RomManagerShared.PS3.Parsers;
using RomManagerShared.PSVita;
using RomManagerShared.PSVita.Parsers;
using RomManagerShared.SegaSaturn.Parsers;
using RomManagerShared.SNES.Parsers;
using RomManagerShared.Switch;
using RomManagerShared.ThreeDS;
using RomManagerShared.ThreeDS.Parsers;
using RomManagerShared.Utils;
using RomManagerShared.WiiU.Parsers;
using RomManagerShared.Xbox360;
using RomManagerShared.Xbox360.Parsers;

namespace RomManagerTests;

/// <summary>Parser fixes from the v6 roadmap (phase B), on synthetic files.</summary>
public sealed class ConsoleParserFixesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string relative, byte[] data)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static void Ascii(byte[] target, int offset, string text) => Encoding.ASCII.GetBytes(text).CopyTo(target, offset);

    // ── SNES ─────────────────────────────────────────────────────────────

    private static byte[] SnesRom(int size, int header, string title, byte country, byte mapMode)
    {
        var rom = new byte[size];
        Ascii(rom, header, title.PadRight(21));
        rom[header + 0x15] = mapMode;
        rom[header + 0x19] = country;
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(header + 0x1C), 0x1234);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(header + 0x1E), 0xEDCB);
        BinaryPrimitives.WriteUInt16LittleEndian(rom.AsSpan(header + 0x3C), 0x8000);
        return rom;
    }

    [Theory]
    [InlineData((byte)0x00, Region.Japan)]
    [InlineData((byte)0x02, Region.Europe)]
    [InlineData((byte)0x06, Region.France)]
    [InlineData((byte)0x09, Region.Germany)]
    [InlineData((byte)0x0D, Region.Korea)]
    [InlineData((byte)0x10, Region.Brazil)]
    [InlineData((byte)0x11, Region.Australia)]
    public async Task Snes_MapsEveryDestinationCode(byte country, Region expected)
    {
        var path = Write("game.sfc", SnesRom(0x80000, 0x7FC0, "REGION TEST", country, 0x20));

        var game = (await new SNESRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        game.Regions.Should().Equal(expected);
        game.Path.Should().Be(path);
    }

    [Fact]
    public async Task Snes_Smc_SkipsCopierHeader_AndFindsHiRom()
    {
        var body = SnesRom(0x100000, 0xFFC0, "HIROM GAME", 0x01, 0x21);
        var smc = new byte[512 + body.Length];
        body.CopyTo(smc, 512);
        var path = Write("game.smc", smc);

        var game = (await new SNESRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        game.Titles![0].Value.Should().Be("HIROM GAME");
        game.Regions.Should().Equal(Region.USA);
        SNESMetadataReaderOf(path)!.BankType.Should().Be(RomManagerShared.SNES.SNESMetadata.BankTypeEnum.Hi);
    }

    private static RomManagerShared.SNES.SNESMetadata? SNESMetadataReaderOf(string path) =>
        RomManagerShared.SNES.SNESMetadataReader.GetMetadata(path);

    [Fact]
    public async Task Snes_OddSizeOrTinyFile_ReturnsEmptyWithoutThrowing()
    {
        var odd = Write("odd.sfc", SnesRom(0x8123, 0x7FC0, "ODD SIZE", 0x01, 0x20));
        var tiny = Write("tiny.sfc", new byte[100]);

        (await new SNESRomParser().ProcessFile(odd)).Should().ContainSingle().Which.Titles![0].Value.Should().Be("ODD SIZE");
        (await new SNESRomParser().ProcessFile(tiny)).Should().BeEmpty();
    }

    // ── Sega Saturn ──────────────────────────────────────────────────────

    private static byte[] SaturnHeader(string areas)
    {
        var h = new byte[0x100];
        Ascii(h, 0x00, "SEGA SEGASATURN ");
        Ascii(h, 0x10, "SEGA ENTERPRISES");
        Ascii(h, 0x20, "MK-81009  ");
        Ascii(h, 0x2A, "V1.000");
        Ascii(h, 0x30, "19951117");
        Ascii(h, 0x38, "CD-1/1  ");
        Ascii(h, 0x40, areas.PadRight(10));
        Ascii(h, 0x50, "J".PadRight(16));
        Ascii(h, 0x60, "NIGHTS INTO DREAMS".PadRight(112));
        return h;
    }

    [Fact]
    public async Task Saturn_PlainSectors_ReadsHeader()
    {
        var data = new byte[0x1000];
        SaturnHeader("JTUE").CopyTo(data, 0);
        var path = Write("nights.mdf", data);

        var game = (await new SegaSaturnRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        game.TitleID.Should().Be("MK-81009");
        game.Version.Should().Be("V1.000");
        game.Titles![0].Value.Should().Be("NIGHTS INTO DREAMS");
        game.ReleaseDate.Should().Be(new DateOnly(1995, 11, 17));
        game.Regions.Should().Equal(Region.Japan, Region.Taiwan, Region.USA, Region.Europe);
        game.Path.Should().Be(path);
    }

    [Fact]
    public async Task Saturn_RawSectors_HeaderAfterSync()
    {
        var data = new byte[0x1000];
        SaturnHeader("U").CopyTo(data, 0x10);
        var path = Write("nights-raw.mdf", data);

        var game = (await new SegaSaturnRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        game.TitleID.Should().Be("MK-81009");
        game.Regions.Should().Equal(Region.USA);
    }

    [Fact]
    public async Task Saturn_NoMagic_ReturnsEmpty()
    {
        var path = Write("other.mdf", new byte[0x1000]);
        (await new SegaSaturnRomParser().ProcessFile(path)).Should().BeEmpty();
    }

    // ── PS3 / Vita ───────────────────────────────────────────────────────

    private static byte[] Ps3Sfo(string category, string titleId = "NPUB30001") => SfoTestData.Build(
        ("CATEGORY", category), ("TITLE", "Test Game"), ("TITLE_ID", titleId), ("APP_VER", "01.00"), ("PS3_SYSTEM_VER", "03.5500"));

    [Fact]
    public async Task PS3_DiscLayout_GameFolderIsAbovePs3Game()
    {
        var path = Write(Path.Combine("BLUS30001-Game", "PS3_GAME", "PARAM.SFO"), Ps3Sfo("DG", "BLUS30001"));

        var rom = (await new PS3FolderRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        rom.Should().BeOfType<PS3Game>();
        rom.Path.Should().Be(path);
        RomUtils.GetRomBaseFolder(rom).Should().Be(Path.Combine(_dir, "BLUS30001-Game"));
    }

    [Fact]
    public async Task PS3_HddLayout_GameFolderIsTheTitleFolder()
    {
        var path = Write(Path.Combine("dev_hdd0", "game", "NPUB30001", "PARAM.SFO"), Ps3Sfo("HG"));

        var rom = (await new PS3FolderRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        RomUtils.GetRomBaseFolder(rom).Should().Be(Path.Combine(_dir, "dev_hdd0", "game", "NPUB30001"));
    }

    [Theory]
    [InlineData("GD", typeof(PS3Update))]
    [InlineData("HG", typeof(PS3Game))]
    [InlineData("SD", null)]
    [InlineData("AV", null)]
    public void PS3_Category_SelectsRomType(string category, Type? expected)
    {
        var rom = PS3SFOReader.ParseSFO(Ps3Sfo(category));
        if (expected is null) rom.Should().BeNull();
        else rom.Should().BeOfType(expected);
    }

    [Theory]
    [InlineData("gd", typeof(PSVitaGame))]
    [InlineData("gc", typeof(PSVitaGame))]
    [InlineData("gp", typeof(PSVitaUpdate))]
    [InlineData("ac", typeof(PSVitaDLC))]
    [InlineData("gdc", typeof(PSVitaGame))]   // non-game app (Facebook, WeatherNation)
    [InlineData("gpc", typeof(PSVitaUpdate))] // its patch
    [InlineData("xx", null)]
    public void Vita_Category_SelectsRomType(string category, Type? expected)
    {
        var sfo = SfoTestData.Build(("CATEGORY", category), ("TITLE", "Vita"), ("TITLE_ID", "PCSE00001"), ("PSP2_SYSTEM_VER", 0));
        var rom = PSVitaSFOReader.ParseSFO(sfo);
        if (expected is null) rom.Should().BeNull();
        else rom.Should().BeOfType(expected);
    }

    [Fact]
    public async Task Vita_Folder_PathIsTheMarkerAndBaseFolderIsTheTitle()
    {
        var sfo = SfoTestData.Build(("CATEGORY", "gd"), ("TITLE", "Vita"), ("TITLE_ID", "PCSE00001"), ("PSP2_SYSTEM_VER", 0));
        var path = Write(Path.Combine("PCSE00001", "sce_sys", "param.sfo"), sfo);

        var rom = (await new PSVitaFolderRomParser().ProcessFile(path)).Should().ContainSingle().Subject;

        rom.Path.Should().Be(path);
        RomUtils.GetRomBaseFolder(rom).Should().Be(Path.Combine(_dir, "PCSE00001"));
    }

    // ── PS1 / PS2 ────────────────────────────────────────────────────────

    private string BuildIso(string name, params (string Name, string Content)[] files)
    {
        var builder = new CDBuilder { UseJoliet = false, VolumeIdentifier = "TEST" };
        foreach (var (file, content) in files)
            builder.AddFile(file, Encoding.ASCII.GetBytes(content));
        var path = Path.Combine(_dir, name);
        builder.Build(path);
        return path;
    }

    [Fact]
    public async Task PS2_DiscImage_IsNotAFolderFormat()
    {
        var iso = BuildIso("ps2.iso", ("SYSTEM.CNF", "BOOT2 = cdrom0:\\SLUS_200.90;1\r\n"), ("SLUS_200.90", "elf"));

        var rom = (await new PS2RomParser().ProcessFile(iso)).Should().ContainSingle().Subject;

        rom.IsFolderFormat.Should().BeFalse();
        RomUtils.GetRomBaseFolder(rom).Should().Be(iso);
    }

    [Fact]
    public async Task PS2_ExtractedFolder_BootElfMarksTheGameFolder()
    {
        var boot = Write(Path.Combine("Game", "SLUS_200.90"), [0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 2, 3]);
        Write(Path.Combine("Game", "SOUND.01"), [1, 2, 3]);

        var rom = (await new PS2RomParser().ProcessFile(boot)).Should().ContainSingle().Subject;

        rom.IsFolderFormat.Should().BeTrue();
        RomUtils.GetRomBaseFolder(rom).Should().Be(Path.Combine(_dir, "Game"));
        (await new PS2RomParser().ProcessFile(Path.Combine(_dir, "Game", "SOUND.01"))).Should().BeEmpty();
    }

    [Fact]
    public async Task PS2_SerialNamedFileThatIsNotAnElf_IsIgnored()
    {
        var exe = Write(Path.Combine("Ps1Game", "SLUS_005.55"), Encoding.ASCII.GetBytes("PS-X EXE"));
        (await new PS2RomParser().ProcessFile(exe)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("SLUS_200.90", Region.USA)]
    [InlineData("SLKA_250.01", Region.Korea)]
    [InlineData("SCAJ_200.01", Region.Asia)]
    [InlineData("ul.6B1C1E5A.SLUS_200.90.00", null)]
    [InlineData("SOUND.01", null)]
    public void PS2_RegionOfBootFile(string name, Region? expected) =>
        PS2Utils.GetRegionFile(name).Should().Be(expected);

    [Fact]
    public async Task PS2Parser_RejectsPs1Disc_AndPs1Parser_RejectsPs2Disc()
    {
        var ps1 = BuildIso("ps1.iso", ("SYSTEM.CNF", "BOOT = cdrom:\\SLUS_005.55;1\r\n"), ("SLUS_005.55", "exe"));
        var ps2 = BuildIso("ps2b.iso", ("SYSTEM.CNF", "BOOT2 = cdrom0:\\SLES_500.09;1\r\n"), ("SLES_500.09", "elf"));

        (await new PS2RomParser().ProcessFile(ps1)).Should().BeEmpty();
        (await new PS1DiscParser().ProcessFile(ps2)).Should().BeEmpty();
        (await new PS1DiscParser().ProcessFile(ps1)).Should().ContainSingle().Which.TitleID.Should().Be("SLUS_005.55");
    }

    [Fact]
    public async Task PS1_CueWithUnquotedFileName_ReadsTrack()
    {
        var iso = BuildIso("Game.bin", ("SYSTEM.CNF", "BOOT = cdrom:\\SCES_012.37;1\r\n"), ("SCES_012.37", "exe"));
        var cue = Write("Game.cue", Encoding.ASCII.GetBytes("FILE Game.bin BINARY\r\n  TRACK 01 MODE1/2048\r\n    INDEX 01 00:00:00\r\n"));

        (await new PS1DiscParser().ProcessFile(cue)).Should().ContainSingle().Which.TitleID.Should().Be("SCES_012.37");
        File.Exists(iso).Should().BeTrue();
    }

    // ── N64 / GBA / Nintendo game codes ─────────────────────────────────

    [Fact]
    public async Task N64_GarbageGameCode_HasNoTitleIdButKeepsTitle()
    {
        var rom = new byte[0x1000];
        BinaryPrimitives.WriteUInt32BigEndian(rom, 0x80371240);
        Ascii(rom, 0x20, "HOMEBREW".PadRight(20));
        rom[0x3B] = 0; rom[0x3C] = 0xFF;

        var game = (await new Nintendo64RomParser().ProcessFile(Write("hb.z64", rom))).Should().ContainSingle().Subject;

        game.TitleID.Should().BeNull();
        game.Developer.Should().BeNull();
        game.Titles![0].Value.Should().Be("HOMEBREW");
    }

    [Fact]
    public async Task Gba_GarbageGameCode_FallsBackWithoutTitleId()
    {
        var rom = new byte[0x200];
        rom[0xAC] = 0xFF; rom[0xAD] = 0x01;

        var game = (await new GameBoyAdvanceRomParser().ProcessFile(Write("My Hack.gba", rom))).Should().ContainSingle().Subject;

        game.TitleID.Should().BeNull();
        game.Titles![0].Value.Should().Be("My Hack");
    }

    [Fact]
    public async Task Gba_DutchGameCode_MapsToNetherlands()
    {
        var rom = new byte[0x200];
        Ascii(rom, 0xA0, "POKEMON RUBY");
        Ascii(rom, 0xAC, "AXVH");

        var game = (await new GameBoyAdvanceRomParser().ProcessFile(Write("ruby.gba", rom))).Should().ContainSingle().Subject;

        game.TitleID.Should().Be("AXVH");
        game.Regions.Should().Equal(Region.Netherlands);
        game.Languages.Should().Equal(Language.Dutch);
    }

    [Theory]
    [InlineData('O', false, Region.World)]
    [InlineData('A', false, Region.Asia)]
    [InlineData('A', true, Region.World)]
    [InlineData('H', false, Region.Netherlands)]
    [InlineData('U', false, Region.Australia)]
    public void NintendoGameCode_DestinationLetters(char letter, bool wiiU, Region expected) =>
        NintendoGameCode.Destination(letter, wiiU).Regions[0].Should().Be(expected);

    // ── Switch title IDs ────────────────────────────────────────────────

    [Theory]
    [InlineData("0100000000010000", typeof(SwitchGame))]
    [InlineData("0100000000010800", typeof(SwitchUpdate))]
    [InlineData("0100000000011001", typeof(SwitchDLC))]
    [InlineData("0100000000011800", typeof(SwitchDLC))] // DLC index 0x800, not an update
    [InlineData("01000000000100AB", null)]
    [InlineData("not-an-id", null)]
    public void Switch_TitleIdBits_SelectRomType(string id, Type? expected) =>
        SwitchUtils.GetRomMetadataClass(id).Should().Be(expected);

    [Fact]
    public void Switch_BaseAndUpdateIds_FromDlc()
    {
        SwitchUtils.BaseTitleId("0100ABCD00011FFF").Should().Be("0100ABCD00010000");
        SwitchUtils.UpdateTitleId("0100ABCD00013001").Should().Be("0100ABCD00012800");
        SwitchUtils.BaseTitleId("0100ABCD00013001").Should().Be("0100ABCD00012000");
    }

    // ── 3DS encrypted CIA ───────────────────────────────────────────────

    [Fact]
    public async Task ThreeDS_EncryptedCia_ReadsTitleIdAndVersionFromPlainTmd()
    {
        const int headerSize = 0x2020, certSize = 0xA00, ticketSize = 0x350, tmdSize = 0xB34;
        static long Align(long v) => (v + 63) / 64 * 64;
        long tmdPos = Align(Align(Align(headerSize) + certSize) + ticketSize);
        var cia = new byte[tmdPos + tmdSize + 0x1000];
        BinaryPrimitives.WriteUInt32LittleEndian(cia, headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(cia.AsSpan(0x08), certSize);
        BinaryPrimitives.WriteUInt32LittleEndian(cia.AsSpan(0x0C), ticketSize);
        BinaryPrimitives.WriteUInt32LittleEndian(cia.AsSpan(0x10), tmdSize);
        var tmd = cia.AsSpan((int)tmdPos);
        BinaryPrimitives.WriteUInt32BigEndian(tmd, 0x10004); // RSA-2048: header at 0x140
        BinaryPrimitives.WriteUInt64BigEndian(tmd[(0x140 + 0x4C)..], 0x0004000E00030800);
        BinaryPrimitives.WriteUInt16BigEndian(tmd[(0x140 + 0x9C)..], 1056);
        var path = Write("update.cia", cia);

        var rom = (await new ThreeDSCIAParser().ProcessFile(path)).Should().ContainSingle().Subject;

        rom.TitleID.Should().Be("0004000E00030800");
        rom.Version.Should().Be("1056");
        rom.Path.Should().Be(path);
        using var stream = File.OpenRead(path);
        ThreeDSCiaHeader.TryRead(stream)!.TitleId.Should().Be("0004000E00030800");
    }

    [Fact]
    public void ThreeDS_NotACia_ReturnsNull()
    {
        using var stream = new MemoryStream(new byte[0x4000]);
        ThreeDSCiaHeader.TryRead(stream).Should().BeNull();
    }

    // ── Xbox 360 STFS ───────────────────────────────────────────────────

    private static byte[] Stfs(string magic, uint contentType, uint titleId, string displayName, string titleName)
    {
        var data = new byte[0xB000];
        Ascii(data, 0, magic);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x344), contentType);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0x360), titleId);
        Encoding.BigEndianUnicode.GetBytes(displayName).CopyTo(data, 0x411);
        Encoding.BigEndianUnicode.GetBytes(titleName).CopyTo(data, 0x1691);
        return data;
    }

    [Fact]
    public async Task Xbox360_GamesOnDemand_IsAFolderGameInTheContentFolder()
    {
        var path = Write(Path.Combine("4D5307E6", "00007000", "0123456789ABCDEF0123456789ABCDEF01234567"),
            Stfs("LIVE", Xbox360StfsParser.ContentGamesOnDemand, 0x4D5307E6, "Halo 3", "Halo 3"));

        var rom = (await new Xbox360StfsParser().ProcessFile(path)).Should().ContainSingle().Subject;

        rom.Should().BeOfType<Xbox360Game>();
        rom.TitleID.Should().Be("4D5307E6");
        rom.Titles![0].Value.Should().Be("Halo 3");
        rom.IsFolderFormat.Should().BeTrue();
        RomUtils.GetRomBaseFolder(rom).Should().Be(Path.Combine(_dir, "4D5307E6", "00007000"));
    }

    [Fact]
    public async Task Xbox360_DlcPackage_IsDlcWithItsDisplayName()
    {
        var path = Write(Path.Combine("4D5307E6", "00000002", "dlcpackage"),
            Stfs("LIVE", Xbox360StfsParser.ContentMarketplace, 0x4D5307E6, "Map Pack", "Halo 3"));

        var rom = (await new Xbox360StfsParser().ProcessFile(path)).Should().ContainSingle().Subject;

        rom.Should().BeOfType<Xbox360DLC>();
        rom.Titles![0].Value.Should().Be("Map Pack");
        rom.IsFolderFormat.Should().BeFalse();
    }

    [Fact]
    public async Task Xbox360_Stfs_SniffsMagicAndSkipsOtherFiles()
    {
        var parser = new Xbox360StfsParser();
        parser.Extensions.Should().Contain("");
        parser.CanParse("x", "CON "u8).Should().BeTrue();
        parser.CanParse("x", "PIRS"u8).Should().BeTrue();
        parser.CanParse("x", "Data"u8).Should().BeFalse();

        var save = Write("save", Stfs("CON ", 0x00000001, 0x4D5307E6, "Save", "Halo 3"));
        (await parser.ProcessFile(save)).Should().BeEmpty();
    }

    // ── Wii U ────────────────────────────────────────────────────────────

    [Fact]
    public async Task WiiU_AppXmlNextToTitleTmd_IsLeftToTheTmdParser()
    {
        Write(Path.Combine("Title", "title.tmd"), new byte[0x200]);
        var appXml = Write(Path.Combine("Title", "code", "app.xml"),
            Encoding.UTF8.GetBytes("<app><title_id>0005000010144F00</title_id><title_version>16</title_version></app>"));

        (await new WiiUXmlParser().ProcessFile(appXml)).Should().BeEmpty();
    }
}
