using RomManagerShared.Interfaces;

namespace RomManagerShared.PSVita;

[ConsoleInfo("PS Vita", "Sony", "Vita")]
[TitleIdPrefixes("PCSA", "PCSB", "PCSC", "PCSD", "PCSE", "PCSF", "PCSG", "PCSH", "PCSI", "VCAS", "VCJS", "VLAS", "VLJS", "VLJM")]
public class PSVitaConsole : GamingConsole
{
    public PSVitaConsole() { Name = "PS Vita"; }
}
