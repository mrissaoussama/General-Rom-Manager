using RomManagerShared.Base;
namespace RomManagerShared.PS3;

public interface IPS3Rom : IFolderLayout
{
    /// <summary>
    /// Disc layout: <c>&lt;game&gt;/PS3_GAME/PARAM.SFO</c> (2 levels). HDD/RPCS3 layout:
    /// <c>dev_hdd0/game/&lt;TitleID&gt;/PARAM.SFO</c> (1 level; 2 would be the folder of every title).
    /// </summary>
    int IFolderLayout.FolderLevelsAboveMarker(string marker)
    {
        if (marker != "param.sfo") return 0;
        var parent = this is Rom { Path: { } path } ? Path.GetFileName(Path.GetDirectoryName(path)) : null;
        return string.Equals(parent, "PS3_GAME", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    /// <summary>HDD/RPCS3 layout <c>game/&lt;TitleID&gt;</c>: the folder name is the title ID. Disc folders can be renamed.</summary>
    bool IFolderLayout.KeepsFolderName(string folder) =>
        string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder))), "game", StringComparison.OrdinalIgnoreCase);
}
public class PS3Game : Game, IPS3Rom
{
    public PS3Game() : base()
    {
    }
}
public class PS3DLC : DLC, IPS3Rom
{
    public PS3DLC() : base()
    {
    }
}
public class PS3Update : Update, IPS3Rom
{
    public PS3Update() : base()
    {
    }
}
