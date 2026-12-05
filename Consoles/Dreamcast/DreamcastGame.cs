using RomManagerShared.Base;
namespace RomManagerShared.Dreamcast;

public interface IDreamcastRom { }
public class DreamcastGame : Game, IDreamcastRom, IMultiDiscRom
{
    [UiProperty(DisplayName = "Disc", Order = 20)]
    public int DiscNumber { get; set; } = 1;
}
