using RomManagerShared.Base;
namespace RomManagerShared.PS2;

public interface IPS2Rom : IFolderLayout
{
    // Extracted games: <game>/SLUS_200.90 (the boot ELF sits at the root of the game folder).
    int IFolderLayout.FolderLevelsAboveMarker(string marker) => PS2Utils.GetRegionFile(marker) is not null ? 1 : 0;
}
public class PS2Game : Game, IPS2Rom
{
    public PS2Game() : base()
    {
    }
}
