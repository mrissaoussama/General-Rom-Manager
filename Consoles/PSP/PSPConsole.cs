using RomManagerShared.Interfaces;

namespace RomManagerShared.PSP;

[ConsoleInfo("PSP", "Sony", "PSP")]
[TitleIdPrefixes("ULUS", "ULES", "ULJM", "ULJS", "ULAS", "ULKS", "UCUS", "UCES", "UCJS", "UCJM", "UCAS", "UCKS", "NPUH", "NPEH", "NPJH", "NPHH", "NPUG", "NPEG", "NPJG", "NPHG", "NPUZ", "NPEZ", "NPJJ")]
public class PSPConsole : GamingConsole
{
    public PSPConsole() { Name = "PSP"; }
}
