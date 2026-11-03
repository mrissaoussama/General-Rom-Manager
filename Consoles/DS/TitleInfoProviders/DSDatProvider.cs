using RomManagerShared.Base;
using RomManagerShared.Utils.Dat;

namespace RomManagerShared.DS.TitleInfoProviders;

/// <summary>No-Intro "Nintendo - Nintendo DS (Decrypted)" / "(Encrypted)" DATs (not DSi, not Download Play).</summary>
public class DSDatProvider : DatTitleInfoProvider<DSConsole>
{
    protected override bool MatchesDat(string f) => f.Contains("Nintendo DS", StringComparison.OrdinalIgnoreCase)
        && !f.Contains("DSi", StringComparison.OrdinalIgnoreCase)
        && !f.Contains("Download Play", StringComparison.OrdinalIgnoreCase);

    protected override string? LibretroSystem(Rom rom) => "Nintendo - Nintendo DS";
}
