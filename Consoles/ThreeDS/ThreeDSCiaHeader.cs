using System.Buffers.Binary;
using System.Globalization;

namespace RomManagerShared.ThreeDS;

/// <summary>
/// Title ID and version of a CIA from its plain (never encrypted) header and TMD, for CIAs the full parser cannot
/// open (encrypted contents). Layout: header size, type, version, then cert chain, ticket, TMD and meta sizes (LE);
/// each section starts at a 64-byte boundary after the header. TMD: signature type (BE) gives the signature size,
/// then the header has the title ID at +0x4C and the title version at +0x9C (BE).
/// </summary>
public sealed record ThreeDSCiaHeader(string TitleId, ushort Version, ulong SystemVersion)
{
    private const int Alignment = 64;

    public static ThreeDSCiaHeader? TryRead(Stream stream)
    {
        try
        {
            var header = new byte[0x20];
            stream.Position = 0;
            if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length) return null;
            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint certSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x08));
            uint ticketSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x0C));
            uint tmdSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x10));
            // A CIA header is 0x2020 bytes; the sizes are small. Anything else is not a CIA.
            if (headerSize != 0x2020 || certSize is 0 or > 0x10000 || ticketSize is 0 or > 0x10000 || tmdSize is < 0x200 or > 0x100000)
                return null;

            long certPos = Align(headerSize);
            long ticketPos = Align(certPos + certSize);
            long tmdPos = Align(ticketPos + ticketSize);
            if (tmdPos + tmdSize > stream.Length) return null;

            var tmd = new byte[tmdSize];
            stream.Position = tmdPos;
            stream.ReadExactly(tmd);
            int sigSkip = SignatureSkip(BinaryPrimitives.ReadUInt32BigEndian(tmd));
            if (sigSkip < 0 || sigSkip + 0xC4 > tmd.Length) return null;
            var tmdHeader = tmd.AsSpan(sigSkip);
            ulong titleId = BinaryPrimitives.ReadUInt64BigEndian(tmdHeader[0x4C..]);
            ushort version = BinaryPrimitives.ReadUInt16BigEndian(tmdHeader[0x9C..]);
            ulong systemVersion = BinaryPrimitives.ReadUInt64BigEndian(tmdHeader[0x44..]);
            // 3DS titles are 0004xxxx (CTR); DSiWare on 3DS is 00048xxx too.
            if (titleId >> 48 != 0x0004) return null;
            return new ThreeDSCiaHeader(titleId.ToString("X16", CultureInfo.InvariantCulture), version, systemVersion);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ArgumentException)
        {
            return null;
        }
    }

    private static long Align(long value) => (value + Alignment - 1) / Alignment * Alignment;

    /// <summary>Signature type → bytes before the TMD header (signature + padding, after the 4-byte type).</summary>
    private static int SignatureSkip(uint type) => type switch
    {
        0x010000 or 0x010003 => 4 + 0x200 + 0x3C, // RSA-4096
        0x010001 or 0x010004 => 4 + 0x100 + 0x3C, // RSA-2048
        0x010002 or 0x010005 => 4 + 0x3C + 0x40,  // ECDSA
        _ => -1,
    };
}
