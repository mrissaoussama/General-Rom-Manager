using RomManagerShared.Base;
using RomManagerShared.Interfaces;
namespace RomManagerShared.SNES;

public class SNESManager : ConsoleManager<SNESConsole>
{
    public SNESManager(RomParserExecutor<SNESConsole> romParserExecutor) : base(romParserExecutor)
    {
    }
}
