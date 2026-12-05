using RomManagerShared.Base;
namespace RomManagerShared.PSVita;

public interface IPSVitaRom : IFolderLayout
{
    // <title>/sce_sys/param.sfo
    int IFolderLayout.FolderLevelsAboveMarker(string marker) => marker == "param.sfo" ? 2 : 0;

    /// <summary>
    /// Installed layout (ux0, VitaShell, Vita3K): <c>app/&lt;TitleID&gt;</c>, <c>patch/&lt;TitleID&gt;</c>,
    /// <c>addcont/&lt;TitleID&gt;/&lt;DLC label&gt;</c>: the names are how the console finds games, updates and DLC.
    /// A loose dump in any other folder can be renamed.
    /// </summary>
    bool IFolderLayout.KeepsFolderName(string folder) => ((IFolderLayout)this).LayoutPath(folder) is not null;

    string? IFolderLayout.LayoutPath(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        var name = Path.GetFileName(folder);
        var parent = Path.GetDirectoryName(folder);
        var parentName = Path.GetFileName(parent);
        if (Is(parentName, "app") || Is(parentName, "patch")) return Path.Combine(parentName!, name);
        if (Is(Path.GetFileName(Path.GetDirectoryName(parent)), "addcont")) return Path.Combine("addcont", parentName!, name);
        return null;
    }

    /// <summary>app/patch: the title ID; addcont: the DLC label, the end of the content ID (<c>UP9000-PCSA00017_00-LBPDLCSQEXCO0001</c>).</summary>
    string? IFolderLayout.ExpectedFolderName(string folder)
    {
        if (this is not Rom rom || ((IFolderLayout)this).LayoutPath(folder) is not { } layout) return null;
        if (!layout.StartsWith("addcont", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(rom.TitleID) ? null : rom.TitleID;
        return DlcLabel(rom);
    }

    /// <summary>
    /// A DLC folder in <c>&lt;TitleID&gt;/&lt;folder&gt;</c> outside <c>addcont</c> goes to <c>addcont/&lt;TitleID&gt;/&lt;label&gt;</c> next
    /// to that title folder; one nested once too often (<c>addcont/PCSG01102/PCSG01102/&lt;folder&gt;</c>) moves up.
    /// </summary>
    string? IFolderLayout.RepairPath(string folder)
    {
        if (this is not DLC rom || string.IsNullOrWhiteSpace(rom.TitleID) || ((IFolderLayout)this).LayoutPath(folder) is not null)
            return null;
        folder = Path.TrimEndingDirectorySeparator(folder);
        var parent = Path.GetDirectoryName(folder);
        if (!Is(Path.GetFileName(parent), rom.TitleID) || Path.GetDirectoryName(parent) is not { } grand) return null;
        var label = DlcLabel(rom) ?? Path.GetFileName(folder);
        return Is(Path.GetFileName(grand), rom.TitleID) && Is(Path.GetFileName(Path.GetDirectoryName(grand)), "addcont")
            ? Path.Combine(grand, label)
            : Path.Combine(grand, "addcont", rom.TitleID, label);
    }

    /// <summary>app/&lt;TitleID&gt; for a game, patch/&lt;TitleID&gt; for an update, addcont/&lt;TitleID&gt;/&lt;label&gt; for a DLC.</summary>
    string? IFolderLayout.TitleLayoutPath()
    {
        if (this is not Rom rom || string.IsNullOrWhiteSpace(rom.TitleID)) return null;
        return rom switch
        {
            DLC => DlcLabel(rom) is { } label ? Path.Combine("addcont", rom.TitleID, label) : null,
            Update => Path.Combine("patch", rom.TitleID),
            _ => Path.Combine("app", rom.TitleID),
        };
    }

    /// <summary>The title's licenses (NoNpDrm / VitaShell): <c>license/app/&lt;TitleID&gt;</c>, <c>license/addcont/&lt;TitleID&gt;</c>.</summary>
    IEnumerable<string> IFolderLayout.CompanionFolders(string titleId) =>
        [Path.Combine("license", "app", titleId), Path.Combine("license", "addcont", titleId)];

    // The end of the content ID (UP9000-PCSA00017_00-LBPDLCSQEXCO0001): the name of the DLC's folder.
    private static string? DlcLabel(Rom rom)
    {
        var dash = rom.ProductCode?.LastIndexOf('-') ?? -1;
        return dash > 0 && dash < rom.ProductCode!.Length - 1 ? rom.ProductCode[(dash + 1)..] : null;
    }

    private static bool Is(string? name, string expected) => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
}
public class PSVitaGame : Game, IPSVitaRom
{
    public PSVitaGame() : base()
    {
    }
}
public class PSVitaDLC : DLC, IPSVitaRom
{
    public PSVitaDLC() : base()
    {
    }
}
public class PSVitaUpdate : Update, IPSVitaRom
{
    public PSVitaUpdate() : base()
    {
    }
}

public class PSVitaLicense : License
{
    public PSVitaLicense(string path) : base(path)
    {
    }
}