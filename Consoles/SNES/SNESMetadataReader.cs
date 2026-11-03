using System.Buffers.Binary;
using System.Text;
using RomManagerShared.Base;
using RomManagerShared.Utils;
namespace RomManagerShared.SNES;

/// <summary>
/// Reads the internal SNES header. The header can sit at LoROM (0x7FC0), HiROM (0xFFC0) or ExHiROM (0x40FFC0);
/// each candidate is scored (checksum + complement, map mode byte, printable title, reset vector) and the best wins.
/// A 512-byte copier header (file size % 1024 == 512, usual for .smc) is skipped. Never throws on odd sizes.
/// </summary>
public static class SNESMetadataReader
{
    private const int HeaderLength = 0x40;
    private static readonly (int Offset, SNESMetadata.BankTypeEnum Bank)[] Candidates =
    [
        (0x7FC0, SNESMetadata.BankTypeEnum.Lo),
        (0xFFC0, SNESMetadata.BankTypeEnum.Hi),
        (0x40FFC0, SNESMetadata.BankTypeEnum.ExHi),
    ];

    /// <summary>The header, or null when no candidate looks like one (file too small or not a SNES rom).</summary>
    public static SNESMetadata? GetMetadata(string path)
    {
        using var stream = FileUtils.OpenRead(path);
        return GetMetadata(stream);
    }

    public static SNESMetadata? GetMetadata(Stream stream)
    {
        long length = stream.Length;
        int copier = length % 1024 == 512 ? 512 : 0;

        SNESMetadata? best = null;
        int bestScore = int.MinValue;
        var buffer = new byte[HeaderLength];
        foreach (var (offset, bank) in Candidates)
        {
            long at = offset + copier;
            if (at + HeaderLength > length) continue;
            stream.Position = at;
            stream.ReadExactly(buffer);
            int score = Score(buffer, bank);
            if (score > bestScore)
            {
                bestScore = score;
                best = Read(buffer, bank);
            }
        }
        // Below this nothing matched: no valid checksum, no plausible map mode, no readable title.
        if (best is null || bestScore < 3) return null;
        best.HasCopierHeader = copier != 0;
        return best;
    }

    private static int Score(ReadOnlySpan<byte> h, SNESMetadata.BankTypeEnum bank)
    {
        int score = 0;
        ushort complement = BinaryPrimitives.ReadUInt16LittleEndian(h[0x1C..]);
        ushort checksum = BinaryPrimitives.ReadUInt16LittleEndian(h[0x1E..]);
        if ((ushort)(checksum ^ complement) == 0xFFFF) score += 4;

        byte mode = h[0x15];
        if ((mode & 0xE0) == 0x20)
        {
            int map = mode & 0x0F;
            bool fits = bank switch
            {
                SNESMetadata.BankTypeEnum.Lo => map is 0x0 or 0x2 or 0x3,
                SNESMetadata.BankTypeEnum.Hi => map is 0x1 or 0xA,
                _ => map == 0x5,
            };
            if (fits) score += 2;
        }

        int printable = 0;
        for (int i = 0; i < 21; i++)
            if (h[i] is >= 0x20 and < 0x7F) printable++;
        if (printable == 21) score += 2;
        else if (printable < 15) score -= 2;

        ushort reset = BinaryPrimitives.ReadUInt16LittleEndian(h[0x3C..]);
        if (reset >= 0x8000) score += 1;
        return score;
    }

    private static SNESMetadata Read(ReadOnlySpan<byte> h, SNESMetadata.BankTypeEnum bank)
    {
        var title = new StringBuilder(21);
        for (int i = 0; i < 21; i++)
            title.Append(h[i] is >= 0x20 and < 0x7F ? (char)h[i] : ' ');
        return new SNESMetadata
        {
            Name = title.ToString().Trim(),
            Layout = h[0x15],
            CartridgeType = h[0x16],
            RomSize = h[0x17],
            RamSize = h[0x18],
            CountryCode = h[0x19],
            LicenseCode = h[0x1A],
            VersionNumber = h[0x1B],
            ChecksumCompliment = BinaryPrimitives.ReadUInt16LittleEndian(h[0x1C..]),
            Checksum = BinaryPrimitives.ReadUInt16LittleEndian(h[0x1E..]),
            BankType = bank,
        };
    }

    /// <summary>Destination code (header byte 0x19) to region.</summary>
    public static Region RegionOf(byte country) => country switch
    {
        0x00 => Region.Japan,
        0x01 => Region.USA,
        0x02 => Region.Europe,
        0x03 => Region.Scandinavia,
        0x04 => Region.Europe,       // Finland
        0x05 => Region.Denmark,
        0x06 => Region.France,
        0x07 => Region.Netherlands,
        0x08 => Region.Spain,
        0x09 => Region.Germany,
        0x0A => Region.Italy,
        0x0B => Region.China,
        0x0C => Region.Asia,         // Indonesia
        0x0D => Region.Korea,
        0x0E => Region.World,        // common / international
        0x0F => Region.Canada,
        0x10 => Region.Brazil,
        0x11 => Region.Australia,
        _ => Region.Unknown,
    };
}
