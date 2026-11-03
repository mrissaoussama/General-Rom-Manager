using System.Globalization;
using RomManagerShared.Base;
using RomManagerShared.Utils;
namespace RomManagerShared.Switch;

/// <summary>
/// Switch title IDs: a base game has the low 13 bits clear (…000), its update is base | 0x800, and its DLC are
/// (base | 0x1000) + index, index 1..0xFFF (so a DLC can end in 800 too).
/// </summary>
public static class SwitchUtils
{
    private const ulong LowBits = 0x1FFF;

    public static bool TryParseTitleId(string? titleId, out ulong value)
    {
        value = 0;
        return titleId is { Length: 16 }
            && ulong.TryParse(titleId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    public static string Format(ulong titleId) => titleId.ToString("X16", CultureInfo.InvariantCulture);

    public static Type? GetRomMetadataClass(string titleId)
    {
        if (!TryParseTitleId(titleId, out var id))
        {
            AppLog.Warn($"Unknown title ID format: {titleId}");
            return null;
        }
        ulong low = id & LowBits;
        if (low == 0) return typeof(SwitchGame);
        if (low == 0x800) return typeof(SwitchUpdate);
        if ((low & 0x1000) != 0 && (low & 0xFFF) != 0) return typeof(SwitchDLC);
        AppLog.Warn($"Unknown title ID format: {titleId}");
        return null;
    }

    /// <summary>The base game's title ID for a game, update or DLC ID; null when it is not a title ID.</summary>
    public static string? BaseTitleId(string? titleId) =>
        TryParseTitleId(titleId, out var id) ? Format(id & ~LowBits) : null;

    /// <summary>The update's title ID for a game, update or DLC ID; null when it is not a title ID.</summary>
    public static string? UpdateTitleId(string? titleId) =>
        TryParseTitleId(titleId, out var id) ? Format((id & ~LowBits) | 0x800) : null;
}
