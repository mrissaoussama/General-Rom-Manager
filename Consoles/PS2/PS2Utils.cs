using System.Globalization;
using RomManagerShared.Base;
using RomManagerShared.Utils;
namespace RomManagerShared.PS2;

public static class PS2Utils
{
    /// <summary>Disc images, plus "00".."99" for boot files of extracted games (SLUS_200.90).</summary>
    public static List<string> Extensions { get; } =
        [.. Enumerable.Range(0, 100).Select(n => n.ToString("D2", CultureInfo.InvariantCulture)), "iso", "cso", "zso", "chd"];

    /// <summary>
    /// Region of a boot file name such as <c>SLUS_200.90</c>, or null when the name is not a PS2 serial
    /// (OPL <c>ul.*</c> parts, <c>SOUND.01</c>, …).
    /// </summary>
    public static Region? GetRegionFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(name).TrimStart('.');
        if (extension.Length != 2 || !char.IsAsciiDigit(extension[0]) || !char.IsAsciiDigit(extension[1]))
            return null;
        return PlayStationSerial.TryRegionOf(name);
    }

    public static bool IsPS2TitleIDFile(string filename)
    {
        var extension = Path.GetExtension(filename).TrimStart('.');
        return Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }
}
