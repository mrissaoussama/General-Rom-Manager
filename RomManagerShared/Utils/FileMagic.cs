using System.Buffers.Binary;
using System.Text;

namespace RomManagerShared.Utils;

/// <summary>Format checks on a file's first bytes, shared by parsers (<see cref="Base.IContentSniffer"/>) and the console detector.</summary>
public static class FileMagic
{
    /// <summary>Enough for an ISO 9660 primary volume descriptor (sector 16) and every console header used here.</summary>
    public const int HeaderLength = 0x8800;

    public static byte[] ReadHeader(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        var buffer = new byte[Math.Min(HeaderLength, fs.Length)];
        fs.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>PS3/PSP/Vita PSN package (<c>7F 'PKG'</c>).</summary>
    public static bool IsPkg3(ReadOnlySpan<byte> h) => h.Length >= 4 && h[..4].SequenceEqual("\u007FPKG"u8);

    /// <summary>PS4 package (<c>7F 'CNT'</c>).</summary>
    public static bool IsPs4Pkg(ReadOnlySpan<byte> h) => h.Length >= 4 && h[..4].SequenceEqual("\u007FCNT"u8);

    public static bool IsGameCubeDisc(ReadOnlySpan<byte> h) =>
        h.Length >= 0x20 && BinaryPrimitives.ReadUInt32BigEndian(h[0x1C..]) == 0xC2339F3D;

    public static bool IsWiiDisc(ReadOnlySpan<byte> h) =>
        h.Length >= 0x1C && BinaryPrimitives.ReadUInt32BigEndian(h[0x18..]) == 0x5D1C9EA3;

    /// <summary>A raw CD image (2352-byte sectors): each sector starts with the sync pattern 00 FF×10 00.</summary>
    public static bool IsRawCd(ReadOnlySpan<byte> h) =>
        h.Length >= 12 && h[0] == 0 && h[11] == 0 && h[1..11].IndexOfAnyExcept((byte)0xFF) < 0;

    /// <summary>System identifier of a 2048-byte-sector ISO 9660 image ("PSP GAME", "PLAYSTATION"), or null.</summary>
    public static string? IsoSystemId(ReadOnlySpan<byte> h)
    {
        const int pvd = 0x8000;
        if (h.Length < pvd + 40 || h[pvd] != 1 || !h.Slice(pvd + 1, 5).SequenceEqual("CD001"u8)) return null;
        return Encoding.ASCII.GetString(h.Slice(pvd + 8, 32)).TrimEnd(' ', '\0');
    }

    /// <summary>
    /// The SYSTEM.CNF in the root folder of a 2048-byte-sector ISO 9660 image (<paramref name="h"/>: its first
    /// <see cref="HeaderLength"/> bytes), or null when there is none or it cannot be read. It tells PS1 discs
    /// (<c>BOOT</c>) from PS2 discs (<c>BOOT2</c>), which both say "PLAYSTATION".
    /// </summary>
    public static SystemCnf? IsoSystemCnf(string path, ReadOnlySpan<byte> h)
    {
        if (IsoSystemId(h) is null || h.Length < 0x8000 + 190) return null;
        var root = h.Slice(0x8000 + 156, 34);
        long lba = BinaryPrimitives.ReadUInt32LittleEndian(root[2..]);
        int size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(root[10..]), 64 * 1024);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            var dir = ReadAt(fs, lba * 2048, size);
            for (int i = 0; i + 33 < dir.Length;)
            {
                int length = dir[i];
                if (length == 0)
                {
                    i = (i / 2048 + 1) * 2048; // records do not cross sectors
                    continue;
                }
                int nameLength = dir[i + 32];
                if (i + 33 + nameLength > dir.Length) break;
                var name = Encoding.ASCII.GetString(dir, i + 33, nameLength);
                if (name.StartsWith("SYSTEM.CNF", StringComparison.OrdinalIgnoreCase))
                {
                    long fileLba = BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(i + 2));
                    int fileSize = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(i + 10)), 4096);
                    return SystemCnf.Parse(ReadAt(fs, fileLba * 2048, fileSize));
                }
                i += length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Where an Xbox disc image keeps its game (XDVDFS "MICROSOFT*XBOX*MEDIA" at the partition's sector 32).</summary>
    public enum XboxDisc { None, Extracted, Xgd1, Xgd2Or3 }

    private static readonly byte[] XboxMedia = "MICROSOFT*XBOX*MEDIA"u8.ToArray();

    /// <summary>
    /// The kind of Xbox disc image at <paramref name="path"/>: an extracted xiso (game at 0), a full original Xbox
    /// (XGD1) or Xbox 360 (XGD2/XGD3) dump; <see cref="XboxDisc.None"/> for any other image (a Windows or Linux ISO).
    /// </summary>
    public static XboxDisc XboxDiscKind(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            bool At(long offset) => fs.Length >= offset + XboxMedia.Length && ReadAt(fs, offset, XboxMedia.Length).AsSpan().SequenceEqual(XboxMedia);
            if (At(0x10000)) return XboxDisc.Extracted;
            if (At(0x18300000L + 0x10000)) return XboxDisc.Xgd1;
            if (At(0xFD90000L + 0x10000) || At(0x2080000L + 0x10000)) return XboxDisc.Xgd2Or3;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return XboxDisc.None;
    }

    private static byte[] ReadAt(FileStream fs, long offset, int count)
    {
        var buffer = new byte[Math.Max(0, (int)Math.Min(count, Math.Max(0, fs.Length - offset)))];
        fs.Position = offset;
        fs.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>
    /// The header is one of the formats above (a PSN or PS4 package, a GameCube/Wii disc, an ISO 9660 image): a file
    /// in good shape, so a parser that rules it out means another console's file, not a damaged one.
    /// </summary>
    public static bool IsKnownFormat(ReadOnlySpan<byte> h) =>
        IsPkg3(h) || IsPs4Pkg(h) || IsGameCubeDisc(h) || IsWiiDisc(h) || IsoSystemId(h) is not null;

    public static bool HasExtension(string path, params string[] extensions) =>
        extensions.Any(e => path.EndsWith("." + e, StringComparison.OrdinalIgnoreCase));
}
