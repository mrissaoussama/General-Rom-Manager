using RomManagerShared.Base;
using RomManagerShared.Interfaces;
namespace RomManagerShared.WiiU;

/// <summary>Setup loads the title providers (WiiUBrew title database, cached on disk).</summary>
public class NintendoWiiUManager : ConsoleManager<WiiUConsole>
{
    public NintendoWiiUManager(TitleInfoProviderManager<WiiUConsole> titleInfoProviderManager,
        RomParserExecutor<WiiUConsole> romParserExecutor)
        : base(romParserExecutor)
    {
        TitleInfoProviderManager = titleInfoProviderManager;
        RomList = [];
    }
}
