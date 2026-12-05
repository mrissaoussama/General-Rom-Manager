using System.Text;
using AwesomeAssertions;
using RomManagerShared.Utils;

namespace RomManagerTests;

public class FileMagicTests
{
    private static byte[] Iso(string systemId)
    {
        var h = new byte[FileMagic.HeaderLength];
        h[0x8000] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(h, 0x8001);
        Encoding.ASCII.GetBytes(systemId.PadRight(32)).CopyTo(h, 0x8008);
        return h;
    }

    [Fact]
    public void Packages_AreToldApart()
    {
        byte[] pkg3 = [0x7F, (byte)'P', (byte)'K', (byte)'G', 0, 0];
        byte[] ps4 = [0x7F, (byte)'C', (byte)'N', (byte)'T', 0, 0];

        FileMagic.IsPkg3(pkg3).Should().BeTrue();
        FileMagic.IsPs4Pkg(pkg3).Should().BeFalse();
        FileMagic.IsPs4Pkg(ps4).Should().BeTrue();
        FileMagic.IsPkg3(ps4).Should().BeFalse();
    }

    [Fact]
    public void NintendoDiscs_AreRecognisedByTheirMagic()
    {
        var gc = new byte[0x40];
        gc[0x1C] = 0xC2; gc[0x1D] = 0x33; gc[0x1E] = 0x9F; gc[0x1F] = 0x3D;
        var wii = new byte[0x40];
        wii[0x18] = 0x5D; wii[0x19] = 0x1C; wii[0x1A] = 0x9E; wii[0x1B] = 0xA3;

        FileMagic.IsGameCubeDisc(gc).Should().BeTrue();
        FileMagic.IsWiiDisc(gc).Should().BeFalse();
        FileMagic.IsWiiDisc(wii).Should().BeTrue();
        FileMagic.IsGameCubeDisc(wii).Should().BeFalse();
    }

    [Fact]
    public void IsoSystemId_ReadsThePrimaryVolumeDescriptor()
    {
        FileMagic.IsoSystemId(Iso("PSP GAME")).Should().Be("PSP GAME");
        FileMagic.IsoSystemId(Iso("PLAYSTATION")).Should().Be("PLAYSTATION");
        FileMagic.IsoSystemId(new byte[FileMagic.HeaderLength]).Should().BeNull();
        FileMagic.IsoSystemId([1, 2, 3]).Should().BeNull();
    }

    [Fact]
    public void DiscParsers_RuleOutIsosOfOtherSystems()
    {
        var psp = new RomManagerShared.PSP.Parsers.PSPRomParser();
        var ps1 = new RomManagerShared.PS1.Parsers.PS1DiscParser();
        var gc = new RomManagerShared.GameCube.Parsers.GameCubeDiscParser();

        psp.CanParse("a.iso", Iso("PSP GAME")).Should().BeTrue();
        psp.CanParse("a.iso", Iso("PLAYSTATION")).Should().BeFalse();
        psp.CanParse("a.cso", Iso("PLAYSTATION")).Should().BeTrue(); // containers are checked when opened
        ps1.CanParse("a.iso", Iso("PLAYSTATION")).Should().BeTrue();
        ps1.CanParse("a.iso", Iso("PSP GAME")).Should().BeFalse();
        byte[] raw = [0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 2, 0, 2];
        ps1.CanParse("a.iso", raw).Should().BeTrue(); // raw 2352-byte image: still tried
        ps1.CanParse("a.iso", new byte[100]).Should().BeFalse(); // neither ISO 9660 nor a raw CD
        var gameCube = new byte[0x8800];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(gameCube.AsSpan(0x1C), 0xC2339F3D);
        ps1.CanParse("SSBM ACE Build v2.0.0.iso", gameCube).Should().BeFalse();
        gc.CanParse("SSBM ACE Build v2.0.0.iso", gameCube).Should().BeTrue();
        gc.CanParse("a.iso", Iso("PSP GAME")).Should().BeFalse();
        gc.CanParse("a.rvz", new byte[100]).Should().BeTrue();
    }

    // A PlayStation ISO: PVD "PLAYSTATION", root directory at sector 20 holding SYSTEM.CNF (sector 21).
    private static string PlayStationIso(string cnf)
    {
        var image = new byte[22 * 2048];
        Iso("PLAYSTATION").CopyTo(image, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x8000 + 156 + 2), 20);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(0x8000 + 156 + 10), 2048);
        var name = "SYSTEM.CNF;1"u8.ToArray();
        var record = 20 * 2048;
        image[record] = (byte)(33 + name.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(record + 2), 21);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(record + 10), (uint)cnf.Length);
        image[record + 32] = (byte)name.Length;
        name.CopyTo(image, record + 33);
        Encoding.ASCII.GetBytes(cnf).CopyTo(image, 21 * 2048);
        var path = Path.Combine(Directory.CreateTempSubdirectory("iso").FullName, "game.iso");
        File.WriteAllBytes(path, image);
        return path;
    }

    [Fact]
    public void PlayStationIsos_AreToldApartBySystemCnf()
    {
        var ps1 = new RomManagerShared.PS1.Parsers.PS1DiscParser();
        var ps2 = new RomManagerShared.PS2.Parsers.PS2RomParser();
        var ps2Iso = PlayStationIso(@"BOOT2 = cdrom0:\SLUS_200.90;1" + "\r\n");
        var ps1Iso = PlayStationIso(@"BOOT = cdrom:\SLUS_005.55;1" + "\r\n");
        try
        {
            FileMagic.IsoSystemCnf(ps2Iso, FileMagic.ReadHeader(ps2Iso))!.IsPs2.Should().BeTrue();
            ps2.CanParse(ps2Iso, FileMagic.ReadHeader(ps2Iso)).Should().BeTrue();
            ps1.CanParse(ps2Iso, FileMagic.ReadHeader(ps2Iso)).Should().BeFalse();
            ps1.CanParse(ps1Iso, FileMagic.ReadHeader(ps1Iso)).Should().BeTrue();
            ps2.CanParse(ps1Iso, FileMagic.ReadHeader(ps1Iso)).Should().BeFalse();
            ps2.CanParse("win11.iso", Iso("")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(ps2Iso)!, true);
            Directory.Delete(Path.GetDirectoryName(ps1Iso)!, true);
        }
    }

    [Fact]
    public void XboxImages_AreFoundByTheirXdvdfsHeader_OtherIsosAreNot()
    {
        var dir = Directory.CreateTempSubdirectory("xbox").FullName;
        try
        {
            var xiso = Path.Combine(dir, "game.iso");
            var image = new byte[0x10000 + 2048];
            "MICROSOFT*XBOX*MEDIA"u8.CopyTo(image.AsSpan(0x10000));
            File.WriteAllBytes(xiso, image);
            var linux = Path.Combine(dir, "linux.iso");
            File.WriteAllBytes(linux, Iso("LINUX"));

            FileMagic.XboxDiscKind(xiso).Should().Be(FileMagic.XboxDisc.Extracted);
            FileMagic.XboxDiscKind(linux).Should().Be(FileMagic.XboxDisc.None);
            new RomManagerShared.OriginalXbox.Parsers.OriginalXboxISORomParser().CanParse(linux, Iso("LINUX")).Should().BeFalse();
            new RomManagerShared.Xbox360.Parsers.Xbox360ISORomParser().CanParse(xiso, []).Should().BeTrue();
            new RomManagerShared.PSP.Parsers.PSPRomParser().CanParse(linux, Iso("LINUX")).Should().BeFalse();
        }
        finally { Directory.Delete(dir, true); }
    }
}
