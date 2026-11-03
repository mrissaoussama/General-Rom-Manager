using RomManagerShared.Base;
using RomManagerShared.Interfaces;
namespace RomManagerShared.WiiU.TitleInfoProviders;

public class WiiUWikiBrewTitleInfoProvider : TitleInfoProvider<WiiUConsole>
{
    public override Task LoadTitleDatabaseAsync() => WiiUWikiBrewScraper.EnsureLoadedAsync();

    public override Task<Rom> GetTitleInfo(Rom rom)
    {
        var title = WiiUWikiBrewScraper.Find(rom.TitleID, rom.ProductCode);
        return Task.FromResult(title is null ? rom : WiiUWikiBrewTitleDTO.ToRom(rom, title));
    }
}
