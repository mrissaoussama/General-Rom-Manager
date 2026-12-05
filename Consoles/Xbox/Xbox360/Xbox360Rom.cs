using RomManagerShared.Base;
namespace RomManagerShared.Xbox360;

public interface IXbox360Rom : IFolderLayout
{
    /// <summary>
    /// Extracted games: <c>&lt;game&gt;/default.xex</c>. Games on Demand: <c>&lt;TitleID&gt;/00007000/&lt;header&gt;</c>
    /// plus <c>&lt;header&gt;.data/</c>; the 00007000 folder holds both.
    /// </summary>
    int IFolderLayout.FolderLevelsAboveMarker(string marker)
    {
        if (marker == "default.xex") return 1;
        var parent = this is Rom { Path: { } path } ? Path.GetFileName(Path.GetDirectoryName(path)) : null;
        return string.Equals(parent, "00007000", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    /// <summary>Games on Demand: the folder is the content-type folder (<c>00007000</c>) under the title ID folder.</summary>
    bool IFolderLayout.KeepsFolderName(string folder) =>
        string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), "00007000", StringComparison.OrdinalIgnoreCase);
}
public class Xbox360Game : Game, IXbox360Rom, IMultiDiscRom
{
    [UiProperty(DisplayName = "Disc", Order = 20)]
    public int DiscNumber { get; set; } = 1;

    public Xbox360Game() : base()
    {
    }
}
public class Xbox360Update : Update, IXbox360Rom
{
    public Xbox360Update() : base()
    {
    }
}
public class Xbox360DLC : DLC, IXbox360Rom
{
    public Xbox360DLC() : base()
    {
    }
}
