using RomManagerShared.Interfaces;

namespace RomManagerShared.PS3;

[ConsoleInfo("PlayStation 3", "Sony", "PS3")]
[TitleIdPrefixes("BLUS", "BLES", "BLJM", "BLJS", "BLAS", "BLKS", "BCUS", "BCES", "BCJS", "BCJM", "BCAS", "BCKS", "NPUB", "NPEB", "NPJB", "NPHB", "NPKB", "NPUA", "NPEA", "NPJA", "NPHA", "NPKA")]
public class PS3Console : GamingConsole
{
    public PS3Console() { Name = "PS3"; }
}
