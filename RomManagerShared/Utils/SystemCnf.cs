using System.Text;

namespace RomManagerShared.Utils;

/// <summary>
/// A PlayStation disc's SYSTEM.CNF. PS2 discs boot with <c>BOOT2 = cdrom0:\SLUS_200.90;1</c>, PS1 discs with
/// <c>BOOT = cdrom:\SLUS_005.55;1</c>; that is how the two are told apart.
/// </summary>
public sealed record SystemCnf(string? Boot2, string? Boot)
{
    public bool IsPs2 => Boot2 is not null;
    public bool IsPs1 => Boot2 is null && Boot is not null;

    /// <summary>The boot executable's file name (no device, folder or ";1").</summary>
    public string? Executable => Boot2 ?? Boot;

    public static SystemCnf? Parse(byte[]? data) => data is null ? null : Parse(Encoding.ASCII.GetString(data));

    public static SystemCnf? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        string? boot = null, boot2 = null;
        foreach (var line in text.Split('\n'))
        {
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim();
            var value = FileName(line[(eq + 1)..]);
            if (value.Length == 0) continue;
            if (key.Equals("BOOT2", StringComparison.OrdinalIgnoreCase)) boot2 ??= value;
            else if (key.Equals("BOOT", StringComparison.OrdinalIgnoreCase)) boot ??= value;
        }
        return boot is null && boot2 is null ? null : new SystemCnf(boot2, boot);
    }

    private static string FileName(string value)
    {
        value = value.Trim().Trim('\0');
        value = value[(value.LastIndexOfAny([':', '\\', '/']) + 1)..];
        return value.Split(';')[0].Trim();
    }
}
